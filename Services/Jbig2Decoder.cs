using System.IO;

namespace MirrorFlux.Services;

/// <summary>JBIG2 の2値画像。1画素を1バイト（0=白、1=黒）で持つ。</summary>
internal sealed class Jbig2Bitmap
{
    public Jbig2Bitmap(int width, int height)
    {
        if (width < 0 || height < 0 || (long)width * height > 512L * 1024 * 1024)
        {
            throw new InvalidDataException($"JBIG2 bitmap size {width}x{height} is out of range");
        }
        Width = width;
        Height = height;
        Data = new byte[width * height];
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Data { get; }

    /// <summary>範囲外は0（白）として画素を返す。</summary>
    public int Get(int x, int y) =>
        (uint)x < (uint)Width && (uint)y < (uint)Height ? Data[y * Width + x] : 0;

    public void Fill(byte value) => Array.Fill(Data, value);

    /// <summary>
    /// 別の画像を (x, y) に合成する。op は 0=OR、1=AND、2=XOR、3=XNOR、4=置き換え。
    /// </summary>
    public void Compose(Jbig2Bitmap source, int x, int y, int op)
    {
        int x0 = Math.Max(0, x), y0 = Math.Max(0, y);
        int x1 = Math.Min(Width, x + source.Width), y1 = Math.Min(Height, y + source.Height);
        for (int ty = y0; ty < y1; ty++)
        {
            int dst = ty * Width;
            int src = (ty - y) * source.Width - x;
            for (int tx = x0; tx < x1; tx++)
            {
                byte s = source.Data[src + tx];
                ref byte d = ref Data[dst + tx];
                d = op switch
                {
                    0 => (byte)(d | s),
                    1 => (byte)(d & s),
                    2 => (byte)(d ^ s),
                    3 => (byte)(1 - (d ^ s)),
                    _ => s,
                };
            }
        }
    }
}

/// <summary>
/// JBIG2（ITU-T T.88）の算術符号で書かれたページを2値画像にする。PDF に埋め込まれた形（ファイルヘッダーなし）を読む。
/// 対応するのは、汎用領域・汎用リファイン（記号辞書と文字領域の中で使うもの）・記号辞書（集約・リファインを含む）・文字領域・ページ情報。
/// ハフマン符号・MMR・ハーフトーン・パターン辞書・ページ領域のリファインなど、対応しない形は NotSupportedException にする。
/// </summary>
internal static class Jbig2Decoder
{
    /// <summary>セグメントの見出しと中身。</summary>
    internal sealed record Segment(int Number, int Type, int[] ReferredTo, int DataStart, int DataLength, byte[] Source);

    /// <summary>PDF の JBIG2Decode ストリーム（と JBIG2Globals）を1ページの画像にする。</summary>
    public static Jbig2Bitmap DecodeEmbedded(byte[] data, byte[]? globals, int expectedWidth, int expectedHeight)
    {
        var segments = new List<Segment>();
        if (globals is { Length: > 0 }) segments.AddRange(ReadSegments(globals));
        segments.AddRange(ReadSegments(data));

        var symbolDictionaries = new Dictionary<int, List<Jbig2Bitmap>>();
        Jbig2Bitmap? page = null;
        foreach (var segment in segments)
        {
            switch (segment.Type)
            {
                case 0:
                    symbolDictionaries[segment.Number] = DecodeSymbolDictionary(segment, symbolDictionaries);
                    break;
                case 6:
                case 7:
                    {
                        page ??= NewPage(expectedWidth, expectedHeight, 0);
                        var (info, region) = DecodeTextRegion(segment, symbolDictionaries);
                        page.Compose(region, info.X, info.Y, info.CombinationOperator);
                        break;
                    }
                case 38:
                case 39:
                    {
                        page ??= NewPage(expectedWidth, expectedHeight, 0);
                        var (info, region) = DecodeGenericRegion(segment);
                        page.Compose(region, info.X, info.Y, info.CombinationOperator);
                        break;
                    }
                case 48:
                    page = DecodePageInformation(segment, expectedHeight);
                    break;
                case 49: // ページの終わり
                case 50: // ストライプの終わり
                case 51: // ファイルの終わり
                case 52: // プロファイル
                case 53: // ハフマン表（ハフマン符号を使う領域がなければ使わない）
                case 62: // 拡張
                    break;
                default:
                    throw new NotSupportedException($"JBIG2 segment type {segment.Type} is not supported");
            }
        }

        return page ?? throw new InvalidDataException("JBIG2 stream has no page");
    }

    /// <summary>ストリームのセグメントを順に読む。</summary>
    internal static List<Segment> ReadSegments(byte[] data)
    {
        var result = new List<Segment>();
        int p = 0;
        while (p + 11 <= data.Length)
        {
            int number = ReadInt32(data, p); p += 4;
            byte flags = data[p++];
            int type = flags & 0x3f;
            bool longPageAssociation = (flags & 0x40) != 0;
            int referredCount = data[p] >> 5;
            if (referredCount == 7)
            {
                referredCount = ReadInt32(data, p) & 0x1fffffff;
                p += 4 + (referredCount + 8) / 8;
            }
            else if (referredCount is 5 or 6)
            {
                throw new InvalidDataException("JBIG2 segment has an invalid referred-to count");
            }
            else
            {
                p++;
            }

            int referenceSize = number <= 256 ? 1 : number <= 65536 ? 2 : 4;
            var referred = new int[referredCount];
            for (int i = 0; i < referredCount; i++)
            {
                if (p + referenceSize > data.Length) throw new InvalidDataException("JBIG2 segment header is truncated");
                referred[i] = referenceSize switch
                {
                    1 => data[p],
                    2 => (data[p] << 8) | data[p + 1],
                    _ => ReadInt32(data, p),
                };
                p += referenceSize;
            }

            p += longPageAssociation ? 4 : 1;
            if (p + 4 > data.Length) throw new InvalidDataException("JBIG2 segment header is truncated");
            uint length = (uint)ReadInt32(data, p); p += 4;
            if (length == 0xffffffff)
            {
                throw new NotSupportedException("JBIG2 segment with unknown length is not supported");
            }
            if (p + (long)length > data.Length) throw new InvalidDataException("JBIG2 segment data is truncated");
            result.Add(new Segment(number, type, referred, p, (int)length, data));
            p += (int)length;
        }
        return result;
    }

    /// <summary>
    /// 記号辞書のうち、Windows の PDF エンジンが誤って描くもの（集約・リファインで新しい記号を作る辞書）を含むかを返す。
    /// </summary>
    public static bool HasRefinementAggregateSymbols(byte[] data, byte[]? globals)
    {
        try
        {
            var segments = new List<Segment>();
            if (globals is { Length: > 0 }) segments.AddRange(ReadSegments(globals));
            segments.AddRange(ReadSegments(data));
            foreach (var segment in segments.Where(s => s.Type == 0 && s.DataLength >= 10))
            {
                var d = segment.Source;
                int p = segment.DataStart;
                int flags = (d[p] << 8) | d[p + 1];
                bool huffman = (flags & 1) != 0;
                bool refAgg = (flags & 2) != 0;
                if (!refAgg) continue;
                int template = (flags >> 10) & 3;
                bool refinementTemplate = ((flags >> 12) & 1) != 0;
                p += 2 + (huffman ? 0 : template == 0 ? 8 : 2) + (!refinementTemplate ? 4 : 0);
                if (p + 8 > segment.DataStart + segment.DataLength) continue;
                int newSymbols = ReadInt32(d, p + 4);
                if (newSymbols > 0) return true;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IndexOutOfRangeException)
        {
        }
        return false;
    }

    private static int ReadInt32(byte[] d, int p) => (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3];

    private static Jbig2Bitmap NewPage(int width, int height, byte defaultPixel)
    {
        var page = new Jbig2Bitmap(width, height);
        if (defaultPixel != 0) page.Fill(defaultPixel);
        return page;
    }

    /// <summary>ページ情報（大きさと既定の画素）。高さが未定なら PDF 側の高さを使う。</summary>
    private static Jbig2Bitmap DecodePageInformation(Segment segment, int expectedHeight)
    {
        var d = segment.Source;
        int p = segment.DataStart;
        int width = ReadInt32(d, p);
        int height = ReadInt32(d, p + 4);
        byte flags = d[p + 16];
        if (height == -1) height = expectedHeight;
        if (width <= 0 || height <= 0) throw new InvalidDataException("JBIG2 page size is invalid");
        return NewPage(width, height, (byte)((flags >> 2) & 1));
    }

    /// <summary>領域の共通情報。</summary>
    internal readonly record struct RegionInfo(int Width, int Height, int X, int Y, int CombinationOperator);

    private static RegionInfo ReadRegionInfo(byte[] d, int p) =>
        new(ReadInt32(d, p), ReadInt32(d, p + 4), ReadInt32(d, p + 8), ReadInt32(d, p + 12), d[p + 16] & 7);

    // ここから汎用領域。

    private static (RegionInfo Info, Jbig2Bitmap Bitmap) DecodeGenericRegion(Segment segment)
    {
        var d = segment.Source;
        int p = segment.DataStart;
        int end = p + segment.DataLength;
        var info = ReadRegionInfo(d, p);
        p += 17;
        byte flags = d[p++];
        if ((flags & 1) != 0) throw new NotSupportedException("JBIG2 MMR coding is not supported");
        int template = (flags >> 1) & 3;
        bool typicalPrediction = (flags & 8) != 0;
        if ((flags & 0x10) != 0) throw new NotSupportedException("JBIG2 extended templates are not supported");
        var at = ReadAdaptivePixels(d, ref p, template == 0 ? 4 : 1);
        var decoder = new ArithmeticDecoder(d, p, end);
        var contexts = new byte[1 << GenericContextBits(template)];
        var bitmap = DecodeGenericBitmap(decoder, contexts, info.Width, info.Height, template, typicalPrediction, at);
        return (info, bitmap);
    }

    private static (int X, int Y)[] ReadAdaptivePixels(byte[] d, ref int p, int count)
    {
        var at = new (int X, int Y)[count];
        for (int i = 0; i < count; i++)
        {
            at[i] = ((sbyte)d[p], (sbyte)d[p + 1]);
            p += 2;
        }
        return at;
    }

    private static int GenericContextBits(int template) => template switch { 0 => 16, 1 => 13, _ => 10 };

    // 文脈を作る画素の並び（上位ビットから）。負の x は左、負の y は上。AT は (int.MinValue, 番号) で表す。
    private static readonly (int X, int Y)[][] GenericTemplates =
    [
        [(int.MinValue, 3), (-1, -2), (0, -2), (1, -2), (int.MinValue, 2), (int.MinValue, 1), (-2, -1), (-1, -1), (0, -1), (1, -1), (2, -1), (int.MinValue, 0), (-4, 0), (-3, 0), (-2, 0), (-1, 0)],
        [(-1, -2), (0, -2), (1, -2), (2, -2), (-2, -1), (-1, -1), (0, -1), (1, -1), (2, -1), (int.MinValue, 0), (-3, 0), (-2, 0), (-1, 0)],
        [(-1, -2), (0, -2), (1, -2), (-2, -1), (-1, -1), (0, -1), (1, -1), (int.MinValue, 0), (-2, 0), (-1, 0)],
        [(-3, -1), (-2, -1), (-1, -1), (0, -1), (1, -1), (int.MinValue, 0), (-4, 0), (-3, 0), (-2, 0), (-1, 0)],
    ];

    // 典型予測（TPGDON）の判定ビットに使う文脈。
    private static readonly int[] GenericPredictionContexts = [0x9b25, 0x0795, 0x00e5, 0x0195];

    /// <summary>汎用領域の復号（6.2.5.7）。</summary>
    internal static Jbig2Bitmap DecodeGenericBitmap(
        ArithmeticDecoder decoder, byte[] contexts, int width, int height, int template,
        bool typicalPrediction, (int X, int Y)[] at)
    {
        var bitmap = new Jbig2Bitmap(width, height);
        var pattern = GenericTemplates[template];
        int n = pattern.Length;
        var dx = new int[n];
        var dy = new int[n];
        for (int i = 0; i < n; i++)
        {
            var (x, y) = pattern[i];
            if (x == int.MinValue) (x, y) = at[y];
            dx[i] = x;
            dy[i] = y;
        }

        var data = bitmap.Data;
        int ltp = 0;
        for (int y = 0; y < height; y++)
        {
            if (typicalPrediction)
            {
                ltp ^= decoder.ReadBit(contexts, GenericPredictionContexts[template]);
                if (ltp != 0)
                {
                    if (y > 0) Array.Copy(data, (y - 1) * width, data, y * width, width);
                    continue;
                }
            }

            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                int context = 0;
                for (int i = 0; i < n; i++)
                {
                    int px = x + dx[i], py = y + dy[i];
                    int bit = (uint)px < (uint)width && (uint)py < (uint)height ? data[py * width + px] : 0;
                    context = (context << 1) | bit;
                }
                data[row + x] = (byte)decoder.ReadBit(contexts, context);
            }
        }
        return bitmap;
    }

    // ここから汎用リファイン領域。

    /// <summary>リファイン領域の復号（6.3.5.6）。参照画像の (x - dx, y - dy) が復号する画素に対応する。</summary>
    internal static Jbig2Bitmap DecodeRefinementBitmap(
        ArithmeticDecoder decoder, byte[] contexts, int width, int height, int template,
        Jbig2Bitmap reference, int referenceDx, int referenceDy, bool typicalPrediction, (int X, int Y)[] at)
    {
        var bitmap = new Jbig2Bitmap(width, height);
        int ltp = 0;
        int predictionContext = template == 0 ? 0x0010 : 0x0008;
        for (int y = 0; y < height; y++)
        {
            if (typicalPrediction)
            {
                ltp ^= decoder.ReadBit(contexts, predictionContext);
            }

            for (int x = 0; x < width; x++)
            {
                int rx = x - referenceDx, ry = y - referenceDy;
                if (ltp != 0)
                {
                    int value = reference.Get(rx, ry);
                    bool uniform = true;
                    for (int j = -1; j <= 1 && uniform; j++)
                    {
                        for (int i = -1; i <= 1; i++)
                        {
                            if (reference.Get(rx + i, ry + j) != value) { uniform = false; break; }
                        }
                    }
                    if (uniform)
                    {
                        bitmap.Data[y * width + x] = (byte)value;
                        continue;
                    }
                }

                int context;
                if (template == 0)
                {
                    context = bitmap.Get(x - 1, y)
                        | (bitmap.Get(x + 1, y - 1) << 1)
                        | (bitmap.Get(x, y - 1) << 2)
                        | (bitmap.Get(x + at[0].X, y + at[0].Y) << 3)
                        | (reference.Get(rx + 1, ry + 1) << 4)
                        | (reference.Get(rx, ry + 1) << 5)
                        | (reference.Get(rx - 1, ry + 1) << 6)
                        | (reference.Get(rx + 1, ry) << 7)
                        | (reference.Get(rx, ry) << 8)
                        | (reference.Get(rx - 1, ry) << 9)
                        | (reference.Get(rx + 1, ry - 1) << 10)
                        | (reference.Get(rx, ry - 1) << 11)
                        | (reference.Get(rx + at[1].X, ry + at[1].Y) << 12);
                }
                else
                {
                    context = bitmap.Get(x - 1, y)
                        | (bitmap.Get(x + 1, y - 1) << 1)
                        | (bitmap.Get(x, y - 1) << 2)
                        | (bitmap.Get(x - 1, y - 1) << 3)
                        | (reference.Get(rx + 1, ry + 1) << 4)
                        | (reference.Get(rx, ry + 1) << 5)
                        | (reference.Get(rx + 1, ry) << 6)
                        | (reference.Get(rx, ry) << 7)
                        | (reference.Get(rx - 1, ry) << 8)
                        | (reference.Get(rx, ry - 1) << 9);
                }
                bitmap.Data[y * width + x] = (byte)decoder.ReadBit(contexts, context);
            }
        }
        return bitmap;
    }

    // ここから記号辞書。

    /// <summary>参照先の記号辞書が出力した記号を順につなげる。</summary>
    private static List<Jbig2Bitmap> CollectReferredSymbols(Segment segment, Dictionary<int, List<Jbig2Bitmap>> dictionaries)
    {
        var symbols = new List<Jbig2Bitmap>();
        foreach (int number in segment.ReferredTo)
        {
            if (dictionaries.TryGetValue(number, out var exported)) symbols.AddRange(exported);
        }
        return symbols;
    }

    /// <summary>記号辞書の復号（6.5.5、算術符号のみ）。出力（エクスポート）される記号を返す。</summary>
    private static List<Jbig2Bitmap> DecodeSymbolDictionary(Segment segment, Dictionary<int, List<Jbig2Bitmap>> dictionaries)
    {
        var d = segment.Source;
        int p = segment.DataStart;
        int end = p + segment.DataLength;
        int flags = (d[p] << 8) | d[p + 1];
        p += 2;
        if ((flags & 1) != 0) throw new NotSupportedException("JBIG2 Huffman symbol dictionaries are not supported");
        bool refinementAggregate = (flags & 2) != 0;
        if ((flags & 0x100) != 0) throw new NotSupportedException("JBIG2 retained coding contexts are not supported");
        int template = (flags >> 10) & 3;
        int refinementTemplate = (flags >> 12) & 1;
        var at = ReadAdaptivePixels(d, ref p, template == 0 ? 4 : 1);
        var refinementAt = refinementAggregate && refinementTemplate == 0
            ? ReadAdaptivePixels(d, ref p, 2)
            : [(0, 0), (0, 0)];
        int exportedCount = ReadInt32(d, p);
        int newCount = ReadInt32(d, p + 4);
        p += 8;

        var inputSymbols = CollectReferredSymbols(segment, dictionaries);
        if (newCount < 0 || exportedCount < 0 || newCount > 1_000_000) throw new InvalidDataException("JBIG2 symbol count is invalid");

        var decoder = new ArithmeticDecoder(d, p, end);
        var state = new DecodingState(decoder);
        var genericContexts = new byte[1 << GenericContextBits(template)];
        var refinementContexts = new byte[1 << (refinementTemplate == 0 ? 13 : 10)];
        int codeLength = CeilLog2(inputSymbols.Count + newCount);

        var newSymbols = new List<Jbig2Bitmap>(newCount);
        int height = 0;
        while (newSymbols.Count < newCount)
        {
            int? deltaHeight = state.DecodeInteger(state.IADH);
            height += deltaHeight ?? throw new InvalidDataException("JBIG2 symbol height is out of band");
            int width = 0;
            while (true)
            {
                int? deltaWidth = state.DecodeInteger(state.IADW);
                if (deltaWidth is null) break;
                if (newSymbols.Count >= newCount) throw new InvalidDataException("JBIG2 symbol dictionary has too many symbols");
                width += deltaWidth.Value;
                if (width < 0 || height < 0) throw new InvalidDataException("JBIG2 symbol size is invalid");

                Jbig2Bitmap symbol;
                if (!refinementAggregate)
                {
                    symbol = DecodeGenericBitmap(decoder, genericContexts, width, height, template, false, at);
                }
                else
                {
                    int instances = state.DecodeInteger(state.IAAI) ?? throw new InvalidDataException("JBIG2 aggregate count is out of band");
                    var available = new List<Jbig2Bitmap>(inputSymbols.Count + newSymbols.Count);
                    available.AddRange(inputSymbols);
                    available.AddRange(newSymbols);
                    if (instances > 1)
                    {
                        var parameters = new TextRegionParameters(
                            width, height, instances, StripSize: 1, Refine: true, ReferenceCorner: 1, Transposed: false,
                            CombinationOperator: 0, DefaultPixel: 0, DsOffset: 0, RefinementTemplate: refinementTemplate,
                            RefinementAt: refinementAt, SymbolCodeLength: codeLength);
                        symbol = DecodeTextBitmap(state, refinementContexts, available, parameters);
                    }
                    else
                    {
                        int id = state.DecodeId(codeLength);
                        int rdx = state.DecodeInteger(state.IARDX) ?? throw new InvalidDataException("JBIG2 RDX is out of band");
                        int rdy = state.DecodeInteger(state.IARDY) ?? throw new InvalidDataException("JBIG2 RDY is out of band");
                        if ((uint)id >= (uint)available.Count) throw new InvalidDataException("JBIG2 symbol ID is out of range");
                        symbol = DecodeRefinementBitmap(decoder, refinementContexts, width, height, refinementTemplate,
                            available[id], rdx, rdy, false, refinementAt);
                    }
                }
                newSymbols.Add(symbol);
            }
        }

        // 出力する記号を、交互に続く「出さない／出す」の長さで決める。
        var exported = new List<Jbig2Bitmap>(exportedCount);
        int total = inputSymbols.Count + newSymbols.Count;
        int index = 0;
        bool flag = false;
        while (index < total)
        {
            int run = state.DecodeInteger(state.IAEX) ?? throw new InvalidDataException("JBIG2 export run is out of band");
            if (run < 0 || index + run > total) throw new InvalidDataException("JBIG2 export run is out of range");
            if (flag)
            {
                for (int i = index; i < index + run; i++)
                {
                    exported.Add(i < inputSymbols.Count ? inputSymbols[i] : newSymbols[i - inputSymbols.Count]);
                }
            }
            index += run;
            flag = !flag;
        }
        return exported;
    }

    private static int CeilLog2(int value)
    {
        int bits = 0;
        while ((1L << bits) < value) bits++;
        return bits;
    }

    // ここから文字領域。

    internal readonly record struct TextRegionParameters(
        int Width, int Height, int Instances, int StripSize, bool Refine, int ReferenceCorner, bool Transposed,
        int CombinationOperator, int DefaultPixel, int DsOffset, int RefinementTemplate, (int X, int Y)[] RefinementAt,
        int SymbolCodeLength);

    private static (RegionInfo Info, Jbig2Bitmap Bitmap) DecodeTextRegion(Segment segment, Dictionary<int, List<Jbig2Bitmap>> dictionaries)
    {
        var d = segment.Source;
        int p = segment.DataStart;
        int end = p + segment.DataLength;
        var info = ReadRegionInfo(d, p);
        p += 17;
        int flags = (d[p] << 8) | d[p + 1];
        p += 2;
        if ((flags & 1) != 0) throw new NotSupportedException("JBIG2 Huffman text regions are not supported");
        bool refine = (flags & 2) != 0;
        int logStrips = (flags >> 2) & 3;
        int referenceCorner = (flags >> 4) & 3;
        bool transposed = (flags & 0x40) != 0;
        int combinationOperator = (flags >> 7) & 3;
        int defaultPixel = (flags >> 9) & 1;
        int dsOffset = (flags >> 10) & 0x1f;
        if (dsOffset >= 16) dsOffset -= 32;
        int refinementTemplate = (flags >> 15) & 1;
        var refinementAt = refine && refinementTemplate == 0 ? ReadAdaptivePixels(d, ref p, 2) : [(0, 0), (0, 0)];
        int instances = ReadInt32(d, p);
        p += 4;

        var symbols = CollectReferredSymbols(segment, dictionaries);
        var decoder = new ArithmeticDecoder(d, p, end);
        var state = new DecodingState(decoder);
        var refinementContexts = new byte[1 << (refinementTemplate == 0 ? 13 : 10)];
        var parameters = new TextRegionParameters(
            info.Width, info.Height, instances, 1 << logStrips, refine, referenceCorner, transposed,
            combinationOperator, defaultPixel, dsOffset, refinementTemplate, refinementAt, CeilLog2(symbols.Count));
        return (info, DecodeTextBitmap(state, refinementContexts, symbols, parameters));
    }

    /// <summary>文字領域の復号（6.4.5、算術符号のみ）。</summary>
    internal static Jbig2Bitmap DecodeTextBitmap(
        DecodingState state, byte[] refinementContexts, List<Jbig2Bitmap> symbols, TextRegionParameters p)
    {
        var region = new Jbig2Bitmap(p.Width, p.Height);
        if (p.DefaultPixel != 0) region.Fill(1);

        int stripT = -(state.DecodeInteger(state.IADT) ?? throw new InvalidDataException("JBIG2 strip T is out of band")) * p.StripSize;
        int firstS = 0;
        int count = 0;
        const int TopLeft = 1, TopRight = 3, BottomLeft = 0, BottomRight = 2;
        while (count < p.Instances)
        {
            stripT += (state.DecodeInteger(state.IADT) ?? throw new InvalidDataException("JBIG2 DT is out of band")) * p.StripSize;
            firstS += state.DecodeInteger(state.IAFS) ?? throw new InvalidDataException("JBIG2 first S is out of band");
            int currentS = firstS;
            bool first = true;
            while (true)
            {
                if (!first)
                {
                    int? ids = state.DecodeInteger(state.IADS);
                    if (ids is null) break;
                    currentS += ids.Value + p.DsOffset;
                }
                first = false;
                if (count >= p.Instances) throw new InvalidDataException("JBIG2 text region has too many instances");

                int currentT = p.StripSize == 1 ? 0 : state.DecodeInteger(state.IAIT) ?? throw new InvalidDataException("JBIG2 IT is out of band");
                int t = stripT + currentT;
                int id = state.DecodeId(p.SymbolCodeLength);
                if ((uint)id >= (uint)symbols.Count) throw new InvalidDataException("JBIG2 symbol ID is out of range");
                int ri = p.Refine ? state.DecodeInteger(state.IARI) ?? throw new InvalidDataException("JBIG2 RI is out of band") : 0;

                Jbig2Bitmap symbol = symbols[id];
                if (ri != 0)
                {
                    int rdw = state.DecodeInteger(state.IARDW) ?? throw new InvalidDataException("JBIG2 RDW is out of band");
                    int rdh = state.DecodeInteger(state.IARDH) ?? throw new InvalidDataException("JBIG2 RDH is out of band");
                    int rdx = state.DecodeInteger(state.IARDX) ?? throw new InvalidDataException("JBIG2 RDX is out of band");
                    int rdy = state.DecodeInteger(state.IARDY) ?? throw new InvalidDataException("JBIG2 RDY is out of band");
                    symbol = DecodeRefinementBitmap(state.Decoder, refinementContexts,
                        symbol.Width + rdw, symbol.Height + rdh, p.RefinementTemplate, symbol,
                        (rdw >> 1) + rdx, (rdh >> 1) + rdy, false, p.RefinementAt);
                }

                int w = symbol.Width, h = symbol.Height;
                if (!p.Transposed && p.ReferenceCorner is TopRight or BottomRight) currentS += w - 1;
                else if (p.Transposed && p.ReferenceCorner is BottomLeft or BottomRight) currentS += h - 1;

                int s = currentS;
                int x, y;
                if (!p.Transposed)
                {
                    x = p.ReferenceCorner is TopRight or BottomRight ? s - w + 1 : s;
                    y = p.ReferenceCorner is BottomLeft or BottomRight ? t - h + 1 : t;
                }
                else
                {
                    x = p.ReferenceCorner is TopRight or BottomRight ? t - w + 1 : t;
                    y = p.ReferenceCorner is BottomLeft or BottomRight ? s - h + 1 : s;
                }
                region.Compose(symbol, x, y, p.CombinationOperator);

                if (!p.Transposed && p.ReferenceCorner is TopLeft or BottomLeft) currentS += w - 1;
                else if (p.Transposed && p.ReferenceCorner is TopLeft or TopRight) currentS += h - 1;
                count++;
            }
        }
        return region;
    }

    // ここから算術符号の整数と記号番号。

    /// <summary>1つの算術符号化データで共有する、整数の復号手順ごとの文脈。</summary>
    internal sealed class DecodingState(ArithmeticDecoder decoder)
    {
        public ArithmeticDecoder Decoder { get; } = decoder;
        public readonly byte[] IADH = new byte[512], IADW = new byte[512], IAEX = new byte[512], IAAI = new byte[512];
        public readonly byte[] IADT = new byte[512], IAFS = new byte[512], IADS = new byte[512], IAIT = new byte[512];
        public readonly byte[] IARI = new byte[512], IARDW = new byte[512], IARDH = new byte[512], IARDX = new byte[512], IARDY = new byte[512];
        private byte[]? _iaid;
        private int _iaidLength = -1;

        /// <summary>整数の復号（A.2）。範囲外（OOB）は null。</summary>
        public int? DecodeInteger(byte[] contexts)
        {
            int prev = 1;
            int ReadBits(int length)
            {
                int v = 0;
                for (int i = 0; i < length; i++)
                {
                    int bit = Decoder.ReadBit(contexts, prev);
                    prev = prev < 256 ? (prev << 1) | bit : (((prev << 1) | bit) & 511) | 256;
                    v = (v << 1) | bit;
                }
                return v;
            }

            int sign = ReadBits(1);
            long value = ReadBits(1) == 0 ? ReadBits(2)
                : ReadBits(1) == 0 ? ReadBits(4) + 4L
                : ReadBits(1) == 0 ? ReadBits(6) + 20L
                : ReadBits(1) == 0 ? ReadBits(8) + 84L
                : ReadBits(1) == 0 ? ReadBits(12) + 340L
                : (uint)ReadBits(32) + 4436L;
            if (value > int.MaxValue) throw new InvalidDataException("JBIG2 integer is out of range");
            if (sign == 0) return (int)value;
            return value > 0 ? -(int)value : null;
        }

        /// <summary>記号番号の復号（A.3）。</summary>
        public int DecodeId(int codeLength)
        {
            if (codeLength > 24) throw new NotSupportedException("JBIG2 symbol code length is too long");
            if (_iaid is null || _iaidLength != codeLength)
            {
                _iaid = new byte[1 << (codeLength + 1)];
                _iaidLength = codeLength;
            }
            int prev = 1;
            for (int i = 0; i < codeLength; i++)
            {
                prev = (prev << 1) | Decoder.ReadBit(_iaid, prev);
            }
            return prev - (1 << codeLength);
        }
    }

    /// <summary>MQ 算術復号器（附属書 E）。文脈は「状態番号 × 2 + MPS」を1バイトで持つ。</summary>
    internal sealed class ArithmeticDecoder
    {
        private static readonly ushort[] Qe =
        [
            0x5601, 0x3401, 0x1801, 0x0AC1, 0x0521, 0x0221, 0x5601, 0x5401, 0x4801, 0x3801, 0x3001, 0x2401, 0x1C01, 0x1601,
            0x5601, 0x5401, 0x5101, 0x4801, 0x3801, 0x3401, 0x3001, 0x2801, 0x2401, 0x2201, 0x1C01, 0x1801, 0x1601, 0x1401,
            0x1201, 0x1101, 0x0AC1, 0x09C1, 0x08A1, 0x0521, 0x0441, 0x02A1, 0x0221, 0x0141, 0x0111, 0x0085, 0x0049, 0x0025,
            0x0015, 0x0009, 0x0005, 0x0001, 0x5601,
        ];
        private static readonly byte[] Nmps =
        [
            1, 2, 3, 4, 5, 38, 7, 8, 9, 10, 11, 12, 13, 29, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31,
            32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 45, 46,
        ];
        private static readonly byte[] Nlps =
        [
            1, 6, 9, 12, 29, 33, 6, 14, 14, 14, 17, 18, 20, 21, 14, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 23, 24, 25, 26, 27,
            28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 46,
        ];
        private static readonly byte[] Switch =
        [
            1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0,
        ];

        private readonly byte[] _data;
        private readonly int _end;
        private int _bp;
        private uint _chigh, _clow, _a;
        private int _ct;

        public ArithmeticDecoder(byte[] data, int start, int end)
        {
            _data = data;
            _end = Math.Min(end, data.Length);
            _bp = start;
            _chigh = ByteAt(start);
            _clow = 0;
            ByteIn();
            _chigh = ((_chigh << 7) & 0xffff) | ((_clow >> 9) & 0x7f);
            _clow = (_clow << 7) & 0xffff;
            _ct -= 7;
            _a = 0x8000;
        }

        private uint ByteAt(int position) => position < _end ? _data[position] : 0xffu;

        private void ByteIn()
        {
            if (ByteAt(_bp) == 0xff)
            {
                if (ByteAt(_bp + 1) > 0x8f)
                {
                    _clow += 0xff00;
                    _ct = 8;
                }
                else
                {
                    _bp++;
                    _clow += ByteAt(_bp) << 9;
                    _ct = 7;
                }
            }
            else
            {
                _bp++;
                _clow += ByteAt(_bp) << 8;
                _ct = 8;
            }
            if (_clow > 0xffff)
            {
                _chigh += _clow >> 16;
                _clow &= 0xffff;
            }
        }

        public int ReadBit(byte[] contexts, int position)
        {
            int index = contexts[position] >> 1;
            int mps = contexts[position] & 1;
            uint qe = Qe[index];
            int d;
            uint a = _a - qe;
            if (_chigh < qe)
            {
                if (a < qe)
                {
                    a = qe;
                    d = mps;
                    index = Nmps[index];
                }
                else
                {
                    a = qe;
                    d = 1 ^ mps;
                    if (Switch[index] == 1) mps = d;
                    index = Nlps[index];
                }
            }
            else
            {
                _chigh -= qe;
                if ((a & 0x8000) != 0)
                {
                    _a = a;
                    return mps;
                }
                if (a < qe)
                {
                    d = 1 ^ mps;
                    if (Switch[index] == 1) mps = d;
                    index = Nlps[index];
                }
                else
                {
                    d = mps;
                    index = Nmps[index];
                }
            }

            do
            {
                if (_ct == 0) ByteIn();
                a <<= 1;
                _chigh = ((_chigh << 1) & 0xffff) | ((_clow >> 15) & 1);
                _clow = (_clow << 1) & 0xffff;
                _ct--;
            }
            while ((a & 0x8000) == 0);
            _a = a;
            contexts[position] = (byte)((index << 1) | mps);
            return d;
        }
    }
}

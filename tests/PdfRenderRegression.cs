using System.IO;
using System.Text;
using System.Windows.Media.Imaging;
using MirrorFlux.Services;

/// <summary>
/// PDF の描画を確かめる。合成した JBIG2（集約・リファインで新しい記号を作る記号辞書を含む）を自前で復号できること、
/// それをマスクにしたスキャン形式の PDF を正しく描くこと、対象外の PDF には手を出さないことを調べる。
/// 実ファイルを PNG にする確認用の入口（--pdf-render）も持つ。
/// </summary>
internal static class PdfRenderRegression
{
    private const int PageWidth = 64, PageHeight = 32;

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        // 合成した記号と、ページに置いた結果の期待値。
        var box = Shape(8, 10, (x, y) => x == 0 || y == 0 || x == 7 || y == 9);
        var cross = Shape(12, 10, (x, y) => x == 5 || y == 4);
        var filledBox = Shape(8, 10, (x, y) => box[y, x] == 1 || (x is >= 2 and <= 5 && y is >= 3 and <= 6));
        var aggregate = new byte[10, 16];
        Stamp(aggregate, cross, 0, 0);
        Stamp(aggregate, filledBox, 8, 0);
        var widened = Shape(10, 10, (x, y) => x == 0 || (x >= 1 && x <= 8 && filledBox[y, x - 1] == 1));
        var expected = new byte[PageHeight, PageWidth];
        Stamp(expected, filledBox, 2, 2);
        Stamp(expected, aggregate, 20, 2);
        Stamp(expected, widened, 40, 15);

        byte[] jbig2 = BuildRefinementAggregateStream(box, cross, filledBox, widened);
        var decoded = Jbig2Decoder.DecodeEmbedded(jbig2, null, PageWidth, PageHeight);
        bool same = decoded.Width == PageWidth && decoded.Height == PageHeight;
        for (int y = 0; same && y < PageHeight; y++)
        {
            for (int x = 0; x < PageWidth; x++)
            {
                if (decoded.Get(x, y) != expected[y, x]) { same = false; break; }
            }
        }
        check(same, "JBIG2 decoder reproduces symbols refined and aggregated in a symbol dictionary");
        check(Jbig2Decoder.HasRefinementAggregateSymbols(jbig2, null),
            "JBIG2 detector flags refinement/aggregate dictionaries that create symbols");

        byte[] plainJbig2 = BuildPlainStream(box, cross);
        var plain = Jbig2Decoder.DecodeEmbedded(plainJbig2, null, PageWidth, PageHeight);
        check(plain.Get(2, 2) == 1 && plain.Get(5, 5) == 0 && plain.Get(25, 6) == 1,
            "JBIG2 decoder handles plain generic symbol dictionaries and text regions");
        check(!Jbig2Decoder.HasRefinementAggregateSymbols(plainJbig2, null),
            "JBIG2 detector ignores dictionaries without refinement/aggregate symbols");

        // 背景は灰色、前景は赤。マスクの黒い部分にだけ赤が出る。
        string scannedPdf = Path.Combine(root, "scanned-mrc.pdf");
        File.WriteAllBytes(scannedPdf, BuildMrcPdf(jbig2));
        using (var doc = await WindowsPdfDocument.OpenAsync(scannedPdf))
        {
            check(doc is { PageCount: 1 }, "synthetic scanned PDF opens");
            var (bitmap, _) = await doc!.RenderPageAsync(0, PageWidth * 4, PageHeight * 4);
            check(bitmap is { PixelWidth: PageWidth * 4, PixelHeight: PageHeight * 4 }, "synthetic scanned PDF renders at the requested size");
            if (bitmap is not null)
            {
                // 赤が出るべき点（記号の内側の塗り）と、灰色のままの点（記号の外と、箱の中の穴）。
                bool red = IsColor(bitmap, 4 * 2 + 14, 4 * 2 + 18, 0xff, 0x00, 0x00)
                    && IsColor(bitmap, 4 * 25 + 2, 4 * 6 + 2, 0xff, 0x00, 0x00)
                    && IsColor(bitmap, 4 * 40 + 2, 4 * 20 + 2, 0xff, 0x00, 0x00);
                bool gray = IsColor(bitmap, 4 * 60 + 2, 4 * 4 + 2, 0x80, 0x80, 0x80)
                    && IsColor(bitmap, 4 * 3 + 2, 4 * 4 + 2, 0x80, 0x80, 0x80)
                    && IsColor(bitmap, 4 * 10 + 2, 4 * 28 + 2, 0x80, 0x80, 0x80);
                check(red && gray, "scanned PDF page applies the JBIG2 mask that Windows.Data.Pdf drops");
            }

            // 背景の JPX はページの4倍の画素数で、右下の4分の1だけ青い。ページと同じ大きさに縮めて描いても、
            // 画像全体がページに収まる（左上だけが引き伸ばされない）ことを確かめる。
            var (small, _) = await doc.RenderPageAsync(0, PageWidth, PageHeight);
            check(small is not null
                && IsColor(small, 60, 28, 0x20, 0x40, 0xe0) && IsColor(small, 36, 30, 0x20, 0x40, 0xe0)
                && IsColor(small, 60, 4, 0x80, 0x80, 0x80) && IsColor(small, 10, 28, 0x80, 0x80, 0x80)
                && IsColor(small, 5, 6, 0xff, 0x00, 0x00) && IsColor(small, 40, 20, 0xff, 0x00, 0x00),
                "scanned PDF page keeps whole JPX images when rendering below their resolution");
        }

        // 不具合を起こさない JBIG2 だけの PDF は、これまでどおり Windows の描画に任せる。
        string plainPdf = Path.Combine(root, "scanned-plain.pdf");
        File.WriteAllBytes(plainPdf, BuildMrcPdf(plainJbig2));
        var plainRenderer = ScannedPdfRenderer.TryCreate(plainPdf, 1);
        check(plainRenderer is not null && plainRenderer.TryRender(0, 128, 64, CancellationToken.None) is null,
            "PDFs whose JBIG2 masks Windows handles keep the Windows renderer");
        var mrcRenderer = ScannedPdfRenderer.TryCreate(scannedPdf, 1);
        check(mrcRenderer is not null && mrcRenderer.TryRender(0, 128, 64, CancellationToken.None) is not null,
            "PDFs with affected JBIG2 masks use the scanned-page renderer");
        check(ScannedPdfRenderer.TryCreate(scannedPdf, 2) is null,
            "scanned-page renderer is disabled when its page count disagrees with Windows");
    }

    private static bool IsColor(BitmapSource bitmap, int x, int y, int r, int g, int b)
    {
        var bgra = new FormatConvertedBitmap(bitmap, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        bgra.CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Math.Abs(pixel[2] - r) <= 24 && Math.Abs(pixel[1] - g) <= 24 && Math.Abs(pixel[0] - b) <= 24;
    }

    private static byte[,] Shape(int width, int height, Func<int, int, bool> on)
    {
        var shape = new byte[height, width];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++) shape[y, x] = on(x, y) ? (byte)1 : (byte)0;
        }
        return shape;
    }

    private static void Stamp(byte[,] target, byte[,] shape, int left, int top)
    {
        for (int y = 0; y < shape.GetLength(0); y++)
        {
            for (int x = 0; x < shape.GetLength(1); x++)
            {
                int tx = left + x, ty = top + y;
                if (ty < target.GetLength(0) && tx < target.GetLength(1)) target[ty, tx] |= shape[y, x];
            }
        }
    }

    // ここから合成の JBIG2。

    private static readonly sbyte[] DefaultGenericAt = [3, -1, -3, -1, 2, -2, -2, -2];
    private static readonly sbyte[] DefaultRefinementAt = [-1, -1, -1, -1];

    /// <summary>
    /// 辞書1（汎用符号の箱と十字）、辞書2（辞書1を参照し、箱をリファインした記号と、十字と新しい記号を集約した記号を作る）、
    /// 文字領域（辞書2の記号を置き、1つはさらにリファインする）のページ。
    /// </summary>
    private static byte[] BuildRefinementAggregateStream(byte[,] box, byte[,] cross, byte[,] filledBox, byte[,] widened)
    {
        var output = new MemoryStream();
        WriteSegment(output, 0, 48, [], PageInformation());

        var dictionary1 = new Jbig2TestEncoder();
        EncodeGenericHeightClass(dictionary1, [box, cross]);
        dictionary1.Integer("IAEX", 0);
        dictionary1.Integer("IAEX", 2);
        WriteSegment(output, 1, 0, [], SymbolDictionaryHeader(0x0000, refinementAt: false, exported: 2, created: 2, dictionary1.Finish()));

        // 辞書2: 入力は [箱, 十字]、新しい記号は [塗った箱, 集約]。記号番号は2ビット。
        var dictionary2 = new Jbig2TestEncoder();
        dictionary2.Integer("IADH", 10);
        dictionary2.Integer("IADW", 8);
        dictionary2.Integer("IAAI", 1);
        dictionary2.Id(0, 2);
        dictionary2.Integer("IARDX", 0);
        dictionary2.Integer("IARDY", 0);
        dictionary2.Refinement(filledBox, box, 0, 0);
        dictionary2.Integer("IADW", 8);
        dictionary2.Integer("IAAI", 2);
        dictionary2.Integer("IADT", 0);
        dictionary2.Integer("IADT", 0);
        dictionary2.Integer("IAFS", 0);
        dictionary2.Id(1, 2);
        dictionary2.Integer("IARI", 0);
        dictionary2.Integer("IADS", 8 - 11);
        dictionary2.Id(2, 2);
        dictionary2.Integer("IARI", 0);
        dictionary2.Integer("IADS", null);
        dictionary2.Integer("IADW", null);
        dictionary2.Integer("IAEX", 2);
        dictionary2.Integer("IAEX", 2);
        WriteSegment(output, 2, 0, [1], SymbolDictionaryHeader(0x0002, refinementAt: true, exported: 2, created: 2, dictionary2.Finish()));

        // 文字領域: 記号は [塗った箱, 集約]（1ビット）。T=2 の行に2つ、T=15 の行にリファインした1つ。
        var text = new Jbig2TestEncoder();
        text.Integer("IADT", 0);
        text.Integer("IADT", 2);
        text.Integer("IAFS", 2);
        text.Id(0, 1);
        text.Integer("IARI", 0);
        text.Integer("IADS", 20 - (2 + 8 - 1));
        text.Id(1, 1);
        text.Integer("IARI", 0);
        text.Integer("IADS", null);
        text.Integer("IADT", 13);
        text.Integer("IAFS", 40 - 2);
        text.Id(0, 1);
        text.Integer("IARI", 1);
        text.Integer("IARDW", 2);
        text.Integer("IARDH", 0);
        text.Integer("IARDX", 0);
        text.Integer("IARDY", 0);
        text.Refinement(widened, filledBox, 1, 0);
        text.Integer("IADS", null);
        WriteSegment(output, 3, 6, [2], TextRegionHeader(0x0012, refinementAt: true, instances: 3, text.Finish()));
        WriteSegment(output, 4, 49, [], []);
        return output.ToArray();
    }

    /// <summary>集約・リファインのない辞書と文字領域だけのページ（Windows でも正しく描ける形）。</summary>
    private static byte[] BuildPlainStream(byte[,] box, byte[,] cross)
    {
        var output = new MemoryStream();
        WriteSegment(output, 0, 48, [], PageInformation());
        var dictionary = new Jbig2TestEncoder();
        EncodeGenericHeightClass(dictionary, [box, cross]);
        dictionary.Integer("IAEX", 0);
        dictionary.Integer("IAEX", 2);
        WriteSegment(output, 1, 0, [], SymbolDictionaryHeader(0x0000, refinementAt: false, exported: 2, created: 2, dictionary.Finish()));
        var text = new Jbig2TestEncoder();
        text.Integer("IADT", 0);
        text.Integer("IADT", 2);
        text.Integer("IAFS", 2);
        text.Id(0, 1);
        text.Integer("IADS", 20 - (2 + 8 - 1));
        text.Id(1, 1);
        text.Integer("IADS", null);
        WriteSegment(output, 2, 6, [1], TextRegionHeader(0x0010, refinementAt: false, instances: 2, text.Finish()));
        WriteSegment(output, 3, 49, [], []);
        return output.ToArray();
    }

    private static void EncodeGenericHeightClass(Jbig2TestEncoder encoder, byte[][,] symbols)
    {
        encoder.Integer("IADH", symbols[0].GetLength(0));
        int width = 0;
        foreach (var symbol in symbols)
        {
            encoder.Integer("IADW", symbol.GetLength(1) - width);
            width = symbol.GetLength(1);
            encoder.Generic(symbol);
        }
        encoder.Integer("IADW", null);
    }

    private static byte[] PageInformation()
    {
        var data = new MemoryStream();
        WriteInt(data, PageWidth);
        WriteInt(data, PageHeight);
        WriteInt(data, 0);
        WriteInt(data, 0);
        data.WriteByte(0);
        data.WriteByte(0);
        data.WriteByte(0);
        return data.ToArray();
    }

    private static byte[] SymbolDictionaryHeader(int flags, bool refinementAt, int exported, int created, byte[] coded)
    {
        var data = new MemoryStream();
        data.WriteByte((byte)(flags >> 8));
        data.WriteByte((byte)flags);
        foreach (var v in DefaultGenericAt) data.WriteByte((byte)v);
        if (refinementAt) foreach (var v in DefaultRefinementAt) data.WriteByte((byte)v);
        WriteInt(data, exported);
        WriteInt(data, created);
        data.Write(coded);
        return data.ToArray();
    }

    private static byte[] TextRegionHeader(int flags, bool refinementAt, int instances, byte[] coded)
    {
        var data = new MemoryStream();
        WriteInt(data, PageWidth);
        WriteInt(data, PageHeight);
        WriteInt(data, 0);
        WriteInt(data, 0);
        data.WriteByte(0);
        data.WriteByte((byte)(flags >> 8));
        data.WriteByte((byte)flags);
        if (refinementAt) foreach (var v in DefaultRefinementAt) data.WriteByte((byte)v);
        WriteInt(data, instances);
        data.Write(coded);
        return data.ToArray();
    }

    private static void WriteSegment(Stream output, int number, int type, int[] referred, byte[] data)
    {
        WriteInt(output, number);
        output.WriteByte((byte)type);
        output.WriteByte((byte)(referred.Length << 5));
        foreach (int r in referred) output.WriteByte((byte)r);
        output.WriteByte(1);
        WriteInt(output, data.Length);
        output.Write(data);
    }

    private static void WriteInt(Stream output, int value)
    {
        output.WriteByte((byte)(value >> 24));
        output.WriteByte((byte)(value >> 16));
        output.WriteByte((byte)(value >> 8));
        output.WriteByte((byte)value);
    }

    /// <summary>
    /// JBIG2 の算術符号化（T.88 附属書 E の符号器）と、整数・記号番号・汎用領域（テンプレート0）・リファイン（テンプレート0）の符号化。
    /// 文脈の作り方は復号器と同じ並びにする。
    /// </summary>
    private sealed class Jbig2TestEncoder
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

        private readonly Dictionary<string, byte[]> _contexts = new();
        private readonly byte[] _generic = new byte[1 << 16];
        private readonly byte[] _refinement = new byte[1 << 13];
        private readonly List<byte> _output = new();
        private uint _a = 0x8000, _c;
        private int _ct = 12, _b, _bp = -1;

        private byte[] Contexts(string name, int size)
        {
            if (!_contexts.TryGetValue(name, out var contexts) || contexts.Length != size)
            {
                contexts = new byte[size];
                _contexts[name] = contexts;
            }
            return contexts;
        }

        public void Bit(byte[] contexts, int position, int bit)
        {
            int index = contexts[position] >> 1;
            int mps = contexts[position] & 1;
            uint qe = Qe[index];
            _a -= qe;
            if (bit != mps)
            {
                if (_a < qe) _c += qe;
                else _a = qe;
                if (index is 0 or 6 or 14) mps = 1 - mps;
                index = Nlps[index];
                Renormalize();
            }
            else if ((_a & 0x8000) == 0)
            {
                if (_a < qe) _a = qe;
                else _c += qe;
                index = Nmps[index];
                Renormalize();
            }
            else
            {
                _c += qe;
            }
            contexts[position] = (byte)((index << 1) | mps);
        }

        private void Renormalize()
        {
            do
            {
                _a <<= 1;
                _c <<= 1;
                if (--_ct == 0) ByteOut();
            }
            while ((_a & 0x8000) == 0);
        }

        private void Emit()
        {
            if (_bp >= 0) _output.Add((byte)_b);
            _bp++;
        }

        private void ByteOut()
        {
            if (_b == 0xff)
            {
                Emit();
                _b = (int)(_c >> 20);
                _c &= 0xfffff;
                _ct = 7;
                return;
            }
            if (_c >= 0x8000000)
            {
                _b++;
                if (_b == 0xff)
                {
                    _c &= 0x7ffffff;
                    Emit();
                    _b = (int)(_c >> 20);
                    _c &= 0xfffff;
                    _ct = 7;
                    return;
                }
            }
            Emit();
            _b = (int)(_c >> 19);
            _c &= 0x7ffff;
            _ct = 8;
        }

        public byte[] Finish()
        {
            uint temp = _c + _a;
            _c |= 0xffff;
            if (_c >= temp) _c -= 0x8000;
            _c <<= _ct;
            ByteOut();
            _c <<= _ct;
            ByteOut();
            Emit();
            if (_b != 0xff) _output.Add(0xff);
            _output.Add(0xac);
            return _output.ToArray();
        }

        /// <summary>整数（A.2）を符号化する。null は範囲外（OOB）。</summary>
        public void Integer(string procedure, int? value)
        {
            var contexts = Contexts(procedure, 512);
            int prev = 1;
            void Bits(long v, int length)
            {
                for (int i = length - 1; i >= 0; i--)
                {
                    int bit = (int)((v >> i) & 1);
                    Bit(contexts, prev, bit);
                    prev = prev < 256 ? (prev << 1) | bit : (((prev << 1) | bit) & 511) | 256;
                }
            }

            if (value is null)
            {
                Bits(1, 1);
                Bits(0, 1);
                Bits(0, 2);
                return;
            }
            long magnitude = Math.Abs((long)value.Value);
            Bits(value.Value < 0 ? 1 : 0, 1);
            if (magnitude < 4) { Bits(0, 1); Bits(magnitude, 2); }
            else if (magnitude < 20) { Bits(0b10, 2); Bits(magnitude - 4, 4); }
            else if (magnitude < 84) { Bits(0b110, 3); Bits(magnitude - 20, 6); }
            else if (magnitude < 340) { Bits(0b1110, 4); Bits(magnitude - 84, 8); }
            else if (magnitude < 4436) { Bits(0b11110, 5); Bits(magnitude - 340, 12); }
            else { Bits(0b11111, 5); Bits(magnitude - 4436, 32); }
        }

        /// <summary>記号番号（A.3）を符号化する。</summary>
        public void Id(int value, int codeLength)
        {
            var contexts = Contexts("IAID", 1 << (codeLength + 1));
            int prev = 1;
            for (int i = codeLength - 1; i >= 0; i--)
            {
                int bit = (value >> i) & 1;
                Bit(contexts, prev, bit);
                prev = (prev << 1) | bit;
            }
        }

        private static int Pixel(byte[,] bitmap, int x, int y) =>
            (uint)x < (uint)bitmap.GetLength(1) && (uint)y < (uint)bitmap.GetLength(0) ? bitmap[y, x] : 0;

        /// <summary>汎用領域（テンプレート0、既定の AT、典型予測なし）。</summary>
        public void Generic(byte[,] bitmap)
        {
            (int X, int Y)[] pattern =
            [
                (-2, -2), (-1, -2), (0, -2), (1, -2), (2, -2), (-3, -1), (-2, -1), (-1, -1), (0, -1), (1, -1), (2, -1), (3, -1),
                (-4, 0), (-3, 0), (-2, 0), (-1, 0),
            ];
            for (int y = 0; y < bitmap.GetLength(0); y++)
            {
                for (int x = 0; x < bitmap.GetLength(1); x++)
                {
                    int context = 0;
                    foreach (var (dx, dy) in pattern) context = (context << 1) | Pixel(bitmap, x + dx, y + dy);
                    Bit(_generic, context, bitmap[y, x]);
                }
            }
        }

        /// <summary>リファイン（テンプレート0、AT は (-1,-1)、典型予測なし）。参照の (x - dx, y - dy) が対応する。</summary>
        public void Refinement(byte[,] bitmap, byte[,] reference, int dx, int dy)
        {
            for (int y = 0; y < bitmap.GetLength(0); y++)
            {
                for (int x = 0; x < bitmap.GetLength(1); x++)
                {
                    int rx = x - dx, ry = y - dy;
                    int context = Pixel(bitmap, x - 1, y)
                        | (Pixel(bitmap, x + 1, y - 1) << 1)
                        | (Pixel(bitmap, x, y - 1) << 2)
                        | (Pixel(bitmap, x - 1, y - 1) << 3)
                        | (Pixel(reference, rx + 1, ry + 1) << 4)
                        | (Pixel(reference, rx, ry + 1) << 5)
                        | (Pixel(reference, rx - 1, ry + 1) << 6)
                        | (Pixel(reference, rx + 1, ry) << 7)
                        | (Pixel(reference, rx, ry) << 8)
                        | (Pixel(reference, rx - 1, ry) << 9)
                        | (Pixel(reference, rx + 1, ry - 1) << 10)
                        | (Pixel(reference, rx, ry - 1) << 11)
                        | (Pixel(reference, rx - 1, ry - 1) << 12);
                    Bit(_refinement, context, bitmap[y, x]);
                }
            }
        }
    }

    // ここから合成の PDF。

    /// <summary>灰色の背景 JPX に、JBIG2 のマスクで切り抜いた赤い前景 JPX（ページの2倍の画素）を重ねる1ページの PDF。</summary>
    private static byte[] BuildMrcPdf(byte[] jbig2)
    {
        byte[] background = ImageLoadingRegression.Fixture("background.jp2");
        byte[] foreground = ImageLoadingRegression.Fixture("foreground.jp2");
        var objects = new List<byte[]>
        {
            Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth} {PageHeight}] /Contents 4 0 R /Resources << /XObject << /Bg 5 0 R /Fg 6 0 R >> >> >>"),
            StreamObject("", Ascii($"q {PageWidth} 0 0 {PageHeight} 0 0 cm /Bg Do /Fg Do Q 3 Tr BT /F1 9 Tf (hidden) Tj ET")),
            StreamObject($"/Type /XObject /Subtype /Image /Width {PageWidth * 4} /Height {PageHeight * 4} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /JPXDecode", background),
            StreamObject($"/Type /XObject /Subtype /Image /Width {PageWidth * 2} /Height {PageHeight * 2} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /JPXDecode /Mask 7 0 R", foreground),
            StreamObject($"/Type /XObject /Subtype /Image /Width {PageWidth} /Height {PageHeight} /ImageMask true /Filter /JBIG2Decode", jbig2),
        };

        var pdf = new MemoryStream();
        pdf.Write(Ascii("%PDF-1.5\n%\xe2\xe3\xcf\xd3\n"));
        var offsets = new List<long>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Position);
            pdf.Write(Ascii($"{i + 1} 0 obj\n"));
            pdf.Write(objects[i]);
            pdf.Write(Ascii("\nendobj\n"));
        }
        long xref = pdf.Position;
        var table = new StringBuilder($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets) table.Append($"{offset:D10} 00000 n \n");
        table.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        pdf.Write(Ascii(table.ToString()));
        return pdf.ToArray();
    }

    private static byte[] StreamObject(string dictionary, byte[] data)
    {
        var output = new MemoryStream();
        output.Write(Ascii($"<< {dictionary} /Length {data.Length} >>\nstream\n"));
        output.Write(data);
        output.Write(Ascii("\nendstream"));
        return output.ToArray();
    }

    private static byte[] Ascii(string text) => Encoding.Latin1.GetBytes(text);

    // ここから実ファイルの確認用。

    /// <summary>指定の PDF の先頭ページを PNG にし、白以外の画素の割合を表示する。元の PDF は読むだけにする。</summary>
    public static async Task ProbeAsync(string pdfPath, string outputDirectory, int pages)
    {
        Directory.CreateDirectory(outputDirectory);
        using var doc = await WindowsPdfDocument.OpenAsync(pdfPath) ?? throw new Exception("open failed");
        Console.WriteLine($"pages={doc.PageCount} password={doc.IsPasswordProtected}");
        var scanned = ScannedPdfRenderer.TryCreate(pdfPath, doc.PageCount);
        uint height = uint.TryParse(Environment.GetEnvironmentVariable("MF_PDF_PROBE_HEIGHT"), out var h) ? h : 1200;
        for (uint i = 0; i < Math.Min((uint)pages, doc.PageCount); i++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (bmp, size) = await doc.RenderPageAsync(i, 0, height);
            if (bmp is null)
            {
                Console.WriteLine($"page {i + 1}: render failed ({sw.ElapsedMilliseconds} ms)");
                continue;
            }
            string png = Path.Combine(outputDirectory, $"page{i + 1:D3}.png");
            using (var fs = File.Create(png))
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                enc.Save(fs);
            }
            bool own = scanned?.TryRender(i, 8, 8, CancellationToken.None) is not null;
            Console.WriteLine($"page {i + 1}: {(own ? "scanned" : "windows")} {bmp.PixelWidth}x{bmp.PixelHeight} ink={InkRatio(bmp):P2} {sw.ElapsedMilliseconds} ms -> {png}");
        }
    }

    /// <summary>白（各色 250 以上）でない画素の割合を返す。</summary>
    internal static double InkRatio(BitmapSource bitmap)
    {
        var bgra = new FormatConvertedBitmap(bitmap, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int stride = bgra.PixelWidth * 4;
        var pixels = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(pixels, stride, 0);
        long ink = 0;
        for (int p = 0; p < pixels.Length; p += 4)
        {
            if (pixels[p] < 250 || pixels[p + 1] < 250 || pixels[p + 2] < 250) ink++;
        }
        return ink / (double)(pixels.Length / 4);
    }
}

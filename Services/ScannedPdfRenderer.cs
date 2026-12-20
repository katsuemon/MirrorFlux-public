using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Iris.Imaging;

namespace MirrorFlux.Services;

/// <summary>
/// Windows.Data.Pdf が JBIG2 のマスクを捨てて描いてしまうスキャン PDF のページを、自前で描く。
/// 対象は「JPX/JPEG の画像を JBIG2 のマスクで切り抜いて重ねるだけ」のページ（MRC 形式のスキャン）で、
/// 不具合を起こす記号辞書（集約・リファインで新しい記号を作るもの）をマスクに含むときに限る。
/// それ以外のページや、読めない・対応しない形を含むページは null を返し、呼び出し側は Windows の描画を使う。
/// </summary>
internal sealed class ScannedPdfRenderer
{
    // ファイル全体を読んで索引を作るので、大きすぎるファイルは対象にしない。
    private const long MaximumFileSize = 512L * 1024 * 1024;

    private readonly PdfMiniReader _reader;
    private readonly List<PdfMiniReader.PageEntry> _pages;
    private readonly Dictionary<int, PagePlan?> _plans = new();
    private readonly object _gate = new();

    private ScannedPdfRenderer(PdfMiniReader reader, List<PdfMiniReader.PageEntry> pages)
    {
        _reader = reader;
        _pages = pages;
    }

    /// <summary>
    /// JBIG2 を含む PDF なら、ページの一覧を読んで描画の準備をする。対象外なら null。
    /// ページ数が Windows の数え方と違うときは、ページの対応がずれるので使わない。
    /// </summary>
    public static ScannedPdfRenderer? TryCreate(string filePath, uint expectedPageCount)
    {
        try
        {
            var reader = PdfMiniReader.TryOpen(filePath, MaximumFileSize);
            if (reader is null) return null;
            var pages = reader.ReadPages();
            if (pages.Count != expectedPageCount) return null;
            return new ScannedPdfRenderer(reader, pages);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or NotSupportedException or FormatException or IndexOutOfRangeException or ArgumentException
            or InvalidCastException or KeyNotFoundException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// 自前で描くべきページなら、指定の大きさ（ピクセル）で描いた画像を返す。対象外や失敗なら null。
    /// </summary>
    public BitmapSource? TryRender(uint pageIndex, int width, int height, CancellationToken cancellationToken)
    {
        if (pageIndex >= _pages.Count || width <= 0 || height <= 0 || (long)width * height > 64L * 1024 * 1024) return null;
        try
        {
            PagePlan? plan;
            lock (_gate)
            {
                if (!_plans.TryGetValue((int)pageIndex, out plan))
                {
                    plan = BuildPlan(_pages[(int)pageIndex]);
                    _plans[(int)pageIndex] = plan;
                }
            }
            return plan is null ? null : Render(plan, width, height, cancellationToken);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // ページ送りで取り消された描画は、失敗として覚えない（次に開いたときにまた自前で描く）。
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"ScannedPdfRenderer: page {pageIndex + 1}: {ex.Message}");
            lock (_gate) _plans[(int)pageIndex] = null;
            return null;
        }
    }

    /// <summary>ページで行う画像の描画1回分。Matrix はユーザー空間への変換（a b c d e f）。</summary>
    private sealed record ImageDraw(PdfMiniReader.PdfStream Image, double[] Matrix, PdfMiniReader.PdfStream? Mask);

    private sealed record PagePlan(double[] MediaBox, List<ImageDraw> Draws);

    /// <summary>
    /// ページの内容が自前で描ける形かを調べ、描く画像の一覧を作る。
    /// 対応しない命令・画像の形があるか、不具合の起きる JBIG2 を含まないときは null。
    /// </summary>
    private PagePlan? BuildPlan(PdfMiniReader.PageEntry page)
    {
        if (page.Rotate % 360 != 0) return null;
        var box = page.MediaBox;
        if (box.Length != 4 || box[2] <= box[0] || box[3] <= box[1]) return null;
        if (page.CropBox is { } crop && crop.Where((v, i) => Math.Abs(v - box[i]) > 0.5).Any()) return null;

        byte[] content = _reader.ReadContents(page.Dictionary);
        var xobjects = _reader.Resolve(page.Resources is null ? null : PdfMiniReader.Get(page.Resources, "XObject")) as Dictionary<string, object?>;

        var draws = new List<ImageDraw>();
        var stack = new Stack<double[]>();
        double[] ctm = [1, 0, 0, 1, 0, 0];
        int textMode = 0;
        var operands = new List<object?>();
        var parser = new PdfMiniReader.Parser(content, 0);
        bool needsFallback = false;
        while (true)
        {
            object? token = parser.ReadObject(allowOperators: true);
            if (token is PdfMiniReader.EndOfData) break;
            if (token is not PdfMiniReader.Operator op)
            {
                operands.Add(token);
                continue;
            }

            switch (op.Name)
            {
                case "q":
                    stack.Push(ctm);
                    break;
                case "Q":
                    if (stack.Count > 0) ctm = stack.Pop();
                    break;
                case "cm":
                    if (operands.Count != 6) return null;
                    ctm = Multiply(operands.Select(PdfMiniReader.ToDouble).ToArray(), ctm);
                    break;
                case "Tr":
                    if (operands.Count != 1) return null;
                    textMode = (int)PdfMiniReader.ToDouble(operands[0]);
                    break;
                case "Tj":
                case "TJ":
                case "'":
                case "\"":
                    // 見えない文字（検索用の透明テキスト）だけを許す。
                    if (textMode != 3) return null;
                    break;
                case "Do":
                    {
                        if (operands.Count != 1 || operands[0] is not PdfMiniReader.Name name || xobjects is null) return null;
                        if (_reader.Resolve(PdfMiniReader.Get(xobjects, name.Value)) is not PdfMiniReader.PdfStream image) return null;
                        var draw = CheckImage(image, ctm);
                        if (draw is null) return null;
                        draws.Add(draw);
                        if (draw.Mask is not null && !needsFallback)
                        {
                            byte[] maskData = _reader.ReadRawStream(draw.Mask);
                            needsFallback = Jbig2Decoder.HasRefinementAggregateSymbols(maskData, ReadGlobals(draw.Mask));
                        }
                        break;
                    }
                case "BT": case "ET": case "Tf": case "Tm": case "Td": case "TD": case "T*": case "Tz": case "Tc":
                case "Tw": case "TL": case "Ts": case "BDC": case "BMC": case "EMC": case "MP": case "DP":
                case "w": case "J": case "j": case "M": case "d": case "ri": case "i":
                case "g": case "G": case "rg": case "RG": case "k": case "K": case "cs": case "CS":
                case "sc": case "SC": case "scn": case "SCN":
                    break;
                default:
                    return null;
            }
            operands.Clear();
        }

        return needsFallback && draws.Count > 0 ? new PagePlan(box, draws) : null;
    }

    /// <summary>描ける画像か（JPX/JPEG の RGB・グレー、マスクは JBIG2 の ImageMask だけ）を調べる。</summary>
    private ImageDraw? CheckImage(PdfMiniReader.PdfStream image, double[] ctm)
    {
        var dict = image.Dictionary;
        if (_reader.Resolve(PdfMiniReader.Get(dict, "Subtype")) is not PdfMiniReader.Name { Value: "Image" }) return null;
        if (_reader.Resolve(PdfMiniReader.Get(dict, "ImageMask")) is true) return null;
        if (PdfMiniReader.Get(dict, "SMask") is not null || PdfMiniReader.Get(dict, "Decode") is not null) return null;
        string? filter = _reader.SingleFilter(dict);
        if (filter is not ("JPXDecode" or "DCTDecode")) return null;
        if (!IsSupportedColorSpace(_reader.Resolve(PdfMiniReader.Get(dict, "ColorSpace")), filter)) return null;
        if (Math.Abs(ctm[1]) > 1e-6 || Math.Abs(ctm[2]) > 1e-6 || ctm[0] <= 0 || ctm[3] <= 0) return null;

        PdfMiniReader.PdfStream? mask = null;
        object? maskEntry = PdfMiniReader.Get(dict, "Mask");
        if (maskEntry is not null)
        {
            if (_reader.Resolve(maskEntry) is not PdfMiniReader.PdfStream m) return null;
            if (_reader.Resolve(PdfMiniReader.Get(m.Dictionary, "ImageMask")) is not true) return null;
            if (_reader.SingleFilter(m.Dictionary) != "JBIG2Decode") return null;
            mask = m;
        }
        return new ImageDraw(image, ctm, mask);
    }

    private bool IsSupportedColorSpace(object? colorSpace, string filter)
    {
        switch (colorSpace)
        {
            case null:
                return filter == "JPXDecode";
            case PdfMiniReader.Name { Value: "DeviceRGB" or "DeviceGray" }:
                return true;
            case List<object?> { Count: 2 } array
                when _reader.Resolve(array[0]) is PdfMiniReader.Name { Value: "ICCBased" }
                && _reader.Resolve(array[1]) is PdfMiniReader.PdfStream profile:
                {
                    double n = PdfMiniReader.ToDouble(_reader.Resolve(PdfMiniReader.Get(profile.Dictionary, "N")));
                    return n is 1 or 3;
                }
            default:
                return false;
        }
    }

    private byte[]? ReadGlobals(PdfMiniReader.PdfStream mask)
    {
        var parms = _reader.Resolve(PdfMiniReader.Get(mask.Dictionary, "DecodeParms"));
        if (parms is List<object?> { Count: > 0 } list) parms = _reader.Resolve(list[0]);
        if (parms is not Dictionary<string, object?> dict) return null;
        return _reader.Resolve(PdfMiniReader.Get(dict, "JBIG2Globals")) is PdfMiniReader.PdfStream globals
            ? _reader.ReadDecodedStream(globals)
            : null;
    }

    private static double[] Multiply(double[] m, double[] n) =>
    [
        m[0] * n[0] + m[1] * n[2],
        m[0] * n[1] + m[1] * n[3],
        m[2] * n[0] + m[3] * n[2],
        m[2] * n[1] + m[3] * n[3],
        m[4] * n[0] + m[5] * n[2] + n[4],
        m[4] * n[1] + m[5] * n[3] + n[5],
    ];

    // ここから描画。

    /// <summary>白地に、各画像を拡大縮小してマスクの割合で重ねる。</summary>
    private BitmapSource Render(PagePlan plan, int width, int height, CancellationToken cancellationToken)
    {
        int stride = width * 4;
        var canvas = new byte[stride * height];
        Array.Fill(canvas, (byte)255);

        var box = plan.MediaBox;
        double scaleX = width / (box[2] - box[0]);
        double scaleY = height / (box[3] - box[1]);
        // 画像とマスクは互いに独立なので並行して読む（大きな JPX の復号が時間の大半を占める）。重ねる順は描画順のまま。
        var layers = new List<(int Left, int Top, int Right, int Bottom, Task<byte[]> Image, Task<byte[]>? Mask)>();
        foreach (var draw in plan.Draws)
        {
            var m = draw.Matrix;
            int left = (int)Math.Round((m[4] - box[0]) * scaleX);
            int right = (int)Math.Round((m[4] + m[0] - box[0]) * scaleX);
            int top = (int)Math.Round((box[3] - (m[5] + m[3])) * scaleY);
            int bottom = (int)Math.Round((box[3] - m[5]) * scaleY);
            int w = right - left, h = bottom - top;
            if (w <= 0 || h <= 0 || (long)w * h > 64L * 1024 * 1024) continue;
            var image = Task.Run(() => DecodeImage(draw.Image, w, h), cancellationToken);
            var mask = draw.Mask is null ? null : Task.Run(() => DecodeMaskCoverage(draw.Mask, w, h), cancellationToken);
            layers.Add((left, top, right, bottom, image, mask));
        }
        var pending = layers.SelectMany(l => l.Mask is null ? new Task[] { l.Image } : [l.Image, l.Mask]).ToArray();
        try
        {
            Task.WaitAll(pending, cancellationToken);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]);
        }

        foreach (var (left, top, right, bottom, imageTask, maskTask) in layers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int w = right - left;
            byte[] rgb = imageTask.Result;
            byte[]? coverage = maskTask?.Result;

            int x0 = Math.Max(0, left), x1 = Math.Min(width, right);
            int y0 = Math.Max(0, top), y1 = Math.Min(height, bottom);
            for (int y = y0; y < y1; y++)
            {
                int src = (y - top) * w;
                int dst = y * stride;
                for (int x = x0; x < x1; x++)
                {
                    int s = src + x - left;
                    int alpha = coverage is null ? 255 : coverage[s];
                    if (alpha == 0) continue;
                    int d = dst + x * 4;
                    int r = rgb[s * 3], g = rgb[s * 3 + 1], b = rgb[s * 3 + 2];
                    if (alpha == 255)
                    {
                        canvas[d] = (byte)b;
                        canvas[d + 1] = (byte)g;
                        canvas[d + 2] = (byte)r;
                    }
                    else
                    {
                        int inverse = 255 - alpha;
                        canvas[d] = (byte)((b * alpha + canvas[d] * inverse + 127) / 255);
                        canvas[d + 1] = (byte)((g * alpha + canvas[d + 1] * inverse + 127) / 255);
                        canvas[d + 2] = (byte)((r * alpha + canvas[d + 2] * inverse + 127) / 255);
                    }
                }
            }
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, canvas, stride);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>JPX・JPEG を必要な大きさまで縮めて読み、RGB の並びで返す。</summary>
    private byte[] DecodeImage(PdfMiniReader.PdfStream image, int width, int height)
    {
        byte[] data = _reader.ReadRawStream(image);
        BitmapSource decoded;
        if (_reader.SingleFilter(image.Dictionary) == "JPXDecode")
        {
            // JPX は Iris の JPEG 2000 デコーダーで常に原寸で読み、下で縮小する。
            // 縮小読み（reduce）は使わない。以前の Magick では縮小した画像の左上だけが残り（1段で1/4の範囲）、ページが崩れた。
            decoded = ImageDecoder.DecodeJpeg2000(data);
            int expectedWidth = (int)PdfMiniReader.ToDouble(_reader.Resolve(PdfMiniReader.Get(image.Dictionary, "Width")));
            int expectedHeight = (int)PdfMiniReader.ToDouble(_reader.Resolve(PdfMiniReader.Get(image.Dictionary, "Height")));
            if (decoded.PixelWidth != expectedWidth || decoded.PixelHeight != expectedHeight)
            {
                // 画像の一部だけが読まれたときに、引き伸ばして誤った絵を出さない。
                throw new InvalidDataException($"decoded image is {decoded.PixelWidth}x{decoded.PixelHeight}, expected {expectedWidth}x{expectedHeight}");
            }
        }
        else
        {
            decoded = DecodeJpeg(data, width, height);
        }

        // CMYK・グレーなどは WPF の変換で RGB にする（埋め込みの色プロファイルは使わない。以前の Magick と同じ扱い）。
        var rgb = new FormatConvertedBitmap(decoded, PixelFormats.Rgb24, null, 0);
        int sourceWidth = rgb.PixelWidth, sourceHeight = rgb.PixelHeight, stride = sourceWidth * 3;
        var pixels = new byte[checked(stride * sourceHeight)];
        rgb.CopyPixels(pixels, stride, 0);
        return ResizeRgb(pixels, sourceWidth, sourceHeight, width, height);
    }

    /// <summary>
    /// JPEG を Windows のコーデックで読む。描く大きさより大きい画像は、デコーダーの縮小読み（DCT の段階縮小と面積平均）で
    /// 描く大きさにして読み、大きなスキャン画像でも速くする。小さい画像は原寸で読む。
    /// </summary>
    internal static BitmapSource DecodeJpeg(byte[] data, int width, int height)
    {
        var frame = BitmapDecoder.Create(new MemoryStream(data, false), BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None).Frames[0];
        bool shrink = frame.PixelWidth >= width && frame.PixelHeight >= height;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.StreamSource = new MemoryStream(data, false);
        if (shrink) { bitmap.DecodePixelWidth = width; bitmap.DecodePixelHeight = height; }
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>
    /// RGB の画素を指定の大きさにする。縦横とも縮めるときは面積の平均（細かい網点もならされる）、
    /// それ以外は双線形補間で引き伸ばす。縦横比は保たない（PDF の描画領域に合わせる）。
    /// </summary>
    internal static byte[] ResizeRgb(byte[] source, int sourceWidth, int sourceHeight, int width, int height)
    {
        if (sourceWidth == width && sourceHeight == height) return source;
        var result = new byte[checked(width * height * 3)];
        if (sourceWidth <= 0 || sourceHeight <= 0 || width <= 0 || height <= 0) return result;
        if (sourceWidth >= width && sourceHeight >= height)
        {
            var columnOf = new int[sourceWidth];
            var columnCount = new int[width];
            for (int x = 0; x < sourceWidth; x++)
            {
                int c = (int)((long)x * width / sourceWidth);
                columnOf[x] = c;
                columnCount[c]++;
            }
            var sums = new long[width * 3];
            int row = 0, rowCount = 0;
            for (int y = 0; y <= sourceHeight; y++)
            {
                int target = y < sourceHeight ? (int)((long)y * height / sourceHeight) : height;
                if (target != row)
                {
                    // 1行分たまったら平均を書き出す。
                    for (int c = 0; c < width; c++)
                    {
                        long count = (long)columnCount[c] * rowCount;
                        for (int k = 0; k < 3; k++)
                        {
                            result[(row * width + c) * 3 + k] = (byte)((sums[c * 3 + k] + count / 2) / count);
                            sums[c * 3 + k] = 0;
                        }
                    }
                    row = target;
                    rowCount = 0;
                }
                if (y == sourceHeight) break;
                int s = y * sourceWidth * 3;
                for (int x = 0; x < sourceWidth; x++, s += 3)
                {
                    int d = columnOf[x] * 3;
                    sums[d] += source[s];
                    sums[d + 1] += source[s + 1];
                    sums[d + 2] += source[s + 2];
                }
                rowCount++;
            }
            return result;
        }

        for (int y = 0; y < height; y++)
        {
            double fy = Math.Clamp((y + 0.5) * sourceHeight / height - 0.5, 0, sourceHeight - 1);
            int y0 = (int)fy, y1 = Math.Min(y0 + 1, sourceHeight - 1);
            double wy = fy - y0;
            for (int x = 0; x < width; x++)
            {
                double fx = Math.Clamp((x + 0.5) * sourceWidth / width - 0.5, 0, sourceWidth - 1);
                int x0 = (int)fx, x1 = Math.Min(x0 + 1, sourceWidth - 1);
                double wx = fx - x0;
                int a = (y0 * sourceWidth + x0) * 3, b = (y0 * sourceWidth + x1) * 3;
                int c = (y1 * sourceWidth + x0) * 3, e = (y1 * sourceWidth + x1) * 3;
                int d = (y * width + x) * 3;
                for (int k = 0; k < 3; k++)
                {
                    double top = source[a + k] + (source[b + k] - source[a + k]) * wx;
                    double bottom = source[c + k] + (source[e + k] - source[c + k]) * wx;
                    result[d + k] = (byte)Math.Clamp(Math.Round(top + (bottom - top) * wy), 0, 255);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// JBIG2 のマスクを復号し、描く大きさでの「塗る割合」（0〜255）にする。
    /// JBIG2 の黒（1）は PDF のサンプル値0で、明示マスクではそこに画像を塗る。
    /// </summary>
    private byte[] DecodeMaskCoverage(PdfMiniReader.PdfStream mask, int width, int height)
    {
        var dict = mask.Dictionary;
        int maskWidth = (int)PdfMiniReader.ToDouble(_reader.Resolve(PdfMiniReader.Get(dict, "Width")));
        int maskHeight = (int)PdfMiniReader.ToDouble(_reader.Resolve(PdfMiniReader.Get(dict, "Height")));
        bool invert = _reader.Resolve(PdfMiniReader.Get(dict, "Decode")) is List<object?> { Count: 2 } decode
            && PdfMiniReader.ToDouble(_reader.Resolve(decode[0])) > 0.5;
        var page = Jbig2Decoder.DecodeEmbedded(_reader.ReadRawStream(mask), ReadGlobals(mask), maskWidth, maskHeight);
        return ScaleCoverage(page, maskWidth, maskHeight, invert, width, height);
    }

    /// <summary>2値画像を、面積の平均（縮小時）か最近傍（拡大時）で割合の画像にする。</summary>
    internal static byte[] ScaleCoverage(Jbig2Bitmap bitmap, int sourceWidth, int sourceHeight, bool invert, int width, int height)
    {
        var result = new byte[width * height];
        if (sourceWidth <= 0 || sourceHeight <= 0) return result;
        int on = invert ? 0 : 1;
        if (sourceWidth >= width && sourceHeight >= height)
        {
            var columnOf = new int[sourceWidth];
            var columnCount = new int[width];
            for (int x = 0; x < sourceWidth; x++)
            {
                int c = (int)((long)x * width / sourceWidth);
                columnOf[x] = c;
                columnCount[c]++;
            }
            var sums = new int[width];
            int sourceY = 0;
            for (int y = 0; y < height; y++)
            {
                int nextY = (int)((long)(y + 1) * sourceHeight / height);
                int rows = nextY - sourceY;
                Array.Clear(sums);
                for (; sourceY < nextY; sourceY++)
                {
                    for (int x = 0; x < sourceWidth; x++)
                    {
                        if (bitmap.Get(x, sourceY) == on) sums[columnOf[x]]++;
                    }
                }
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    int area = columnCount[x] * rows;
                    result[row + x] = area == 0 ? (byte)0 : (byte)((sums[x] * 255 + area / 2) / area);
                }
            }
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                int sy = (int)((long)y * sourceHeight / height);
                for (int x = 0; x < width; x++)
                {
                    int sx = (int)((long)x * sourceWidth / width);
                    result[y * width + x] = bitmap.Get(sx, sy) == on ? (byte)255 : (byte)0;
                }
            }
        }
        return result;
    }
}

/// <summary>
/// スキャン PDF の描画に要る分だけを読む、小さな PDF の読み取り。
/// 相互参照表には頼らず、ファイルを走査して「番号 世代 obj」の位置を集める（後に出たものを優先）。
/// 圧縮オブジェクト（ObjStm）は、要るときに展開して探す。暗号化された PDF は扱わない。
/// </summary>
internal sealed class PdfMiniReader
{
    internal sealed record Name(string Value);
    internal sealed record Reference(int Number, int Generation);
    internal sealed record Operator(string Name);
    internal sealed record PdfStream(Dictionary<string, object?> Dictionary, long DataOffset, byte[]? Inline = null);
    internal sealed class EndOfData { public static readonly EndOfData Instance = new(); }

    internal sealed record PageEntry(
        Dictionary<string, object?> Dictionary, Dictionary<string, object?>? Resources, double[] MediaBox,
        double[]? CropBox, int Rotate);

    private readonly string _path;
    private readonly long _fileLength;
    private readonly Dictionary<int, long> _offsets;
    private readonly List<int> _objectStreams;
    private readonly Reference? _root;
    private Dictionary<int, (int Stream, int Index)>? _compressed;
    private readonly Dictionary<int, object?> _cache = new();

    private PdfMiniReader(string path, long fileLength, Dictionary<int, long> offsets, List<int> objectStreams, Reference? root)
    {
        _path = path;
        _fileLength = fileLength;
        _offsets = offsets;
        _objectStreams = objectStreams;
        _root = root;
    }

    /// <summary>JBIG2 を含み、暗号化されていない PDF なら索引を作って返す。</summary>
    public static PdfMiniReader? TryOpen(string path, long maximumSize)
    {
        byte[] bytes;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (stream.Length > maximumSize) return null;
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }

        var span = bytes.AsSpan();
        if (span.IndexOf("JBIG2Decode"u8) < 0 || span.IndexOf("/Encrypt"u8) >= 0) return null;

        var offsets = new Dictionary<int, long>();
        var objectStreams = new List<int>();
        int position = 0;
        while (true)
        {
            int found = span[position..].IndexOf("obj"u8);
            if (found < 0) break;
            int at = position + found;
            position = at + 3;
            if (at + 3 < bytes.Length && !IsDelimiterOrSpace(bytes[at + 3])) continue;
            if (!TryReadObjectHeader(bytes, at, out int number, out int start)) continue;
            offsets[number] = start;
            int lookahead = Math.Min(bytes.Length, at + 512);
            if (span[at..lookahead].IndexOf("/ObjStm"u8) >= 0) objectStreams.Add(number);
        }

        // /Root の参照は、通常の trailer と相互参照ストリームのどちらにもある。最後に出たものを使う。
        Reference? root = null;
        position = 0;
        while (true)
        {
            int found = span[position..].IndexOf("/Root"u8);
            if (found < 0) break;
            int at = position + found + 5;
            position = at;
            var parser = new Parser(bytes, at);
            try
            {
                if (parser.ReadObject(allowOperators: false) is Reference r) root = r;
            }
            catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException or FormatException)
            {
            }
        }

        return root is null ? null : new PdfMiniReader(path, bytes.LongLength, offsets, objectStreams, root);
    }

    /// <summary>「番号 世代 obj」の obj の位置から、番号と番号の開始位置を読む。</summary>
    private static bool TryReadObjectHeader(byte[] bytes, int objAt, out int number, out int start)
    {
        number = 0;
        start = 0;
        int p = objAt - 1;
        if (p < 0 || !IsSpace(bytes[p])) return false;
        while (p >= 0 && IsSpace(bytes[p])) p--;
        int genEnd = p;
        while (p >= 0 && bytes[p] is >= (byte)'0' and <= (byte)'9') p--;
        if (p == genEnd || p < 0 || !IsSpace(bytes[p])) return false;
        while (p >= 0 && IsSpace(bytes[p])) p--;
        int numEnd = p;
        while (p >= 0 && bytes[p] is >= (byte)'0' and <= (byte)'9') p--;
        if (p == numEnd || numEnd - p > 10) return false;
        if (p >= 0 && !IsDelimiterOrSpace(bytes[p])) return false;
        long value = 0;
        for (int i = p + 1; i <= numEnd; i++) value = value * 10 + (bytes[i] - '0');
        if (value > int.MaxValue) return false;
        number = (int)value;
        start = p + 1;
        return true;
    }

    internal static bool IsSpace(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;
    internal static bool IsDelimiter(byte b) => b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';
    internal static bool IsDelimiterOrSpace(byte b) => IsSpace(b) || IsDelimiter(b);

    public static object? Get(Dictionary<string, object?> dict, string key) => dict.TryGetValue(key, out var value) ? value : null;

    public static double ToDouble(object? value) => value switch
    {
        long l => l,
        double d => d,
        int i => i,
        _ => throw new InvalidDataException("number expected"),
    };

    /// <summary>参照ならたどって中身を返す。それ以外はそのまま。</summary>
    public object? Resolve(object? value)
    {
        for (int depth = 0; value is Reference reference && depth < 16; depth++)
        {
            value = ReadObject(reference.Number);
        }
        return value;
    }

    private object? ReadObject(int number)
    {
        // ページの画像とマスクを並行して読むので、索引とキャッシュの更新を1つずつにする。
        lock (_cache)
        {
            return ReadObjectLocked(number);
        }
    }

    private object? ReadObjectLocked(int number)
    {
        if (_cache.TryGetValue(number, out var cached)) return cached;
        _cache[number] = null; // 循環参照の防止
        object? value = null;
        if (_offsets.TryGetValue(number, out long offset))
        {
            value = ReadDirectObject(offset);
        }
        else
        {
            _compressed ??= IndexObjectStreams();
            if (_compressed.TryGetValue(number, out var location)) value = ReadCompressedObject(location.Stream, location.Index);
        }
        _cache[number] = value;
        return value;
    }

    private object? ReadDirectObject(long offset)
    {
        for (int size = 64 * 1024; ; size *= 4)
        {
            byte[] chunk = ReadRange(offset, (int)Math.Min(size, _fileLength - offset));
            try
            {
                var parser = new Parser(chunk, 0);
                parser.ReadObject(false);
                parser.ReadObject(false);
                if (parser.ReadObject(true) is not Operator { Name: "obj" }) throw new InvalidDataException("obj expected");
                object? value = parser.ReadObject(false);
                if (value is Dictionary<string, object?> dict)
                {
                    int afterDict = parser.Position;
                    if (parser.ReadObject(true) is Operator { Name: "stream" })
                    {
                        int p = parser.Position;
                        if (p < chunk.Length && chunk[p] == '\r') p++;
                        if (p < chunk.Length && chunk[p] == '\n') p++;
                        return new PdfStream(dict, offset + p);
                    }
                    parser.Position = afterDict;
                }
                return value;
            }
            catch (IndexOutOfRangeException) when (size < 16 * 1024 * 1024 && offset + size < _fileLength)
            {
            }
        }
    }

    private Dictionary<int, (int Stream, int Index)> IndexObjectStreams()
    {
        var result = new Dictionary<int, (int, int)>();
        foreach (int streamNumber in _objectStreams)
        {
            if (Resolve(new Reference(streamNumber, 0)) is not PdfStream stream) continue;
            int count = (int)ToDouble(Resolve(Get(stream.Dictionary, "N")));
            var data = ReadDecodedStream(stream);
            var parser = new Parser(data, 0);
            for (int i = 0; i < count; i++)
            {
                int number = (int)ToDouble(parser.ReadObject(false));
                parser.ReadObject(false);
                result.TryAdd(number, (streamNumber, i));
            }
        }
        return result;
    }

    private object? ReadCompressedObject(int streamNumber, int index)
    {
        if (Resolve(new Reference(streamNumber, 0)) is not PdfStream stream) return null;
        int first = (int)ToDouble(Resolve(Get(stream.Dictionary, "First")));
        var data = ReadDecodedStream(stream);
        var parser = new Parser(data, 0);
        int offset = 0;
        for (int i = 0; i <= index; i++)
        {
            parser.ReadObject(false);
            offset = (int)ToDouble(parser.ReadObject(false));
        }
        return new Parser(data, first + offset).ReadObject(false);
    }

    private byte[] ReadRange(long offset, int length)
    {
        if (offset < 0 || length < 0 || offset + length > _fileLength) throw new InvalidDataException("range is outside the file");
        var buffer = new byte[length];
        using var handle = File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int read = 0;
        while (read < length)
        {
            int n = RandomAccess.Read(handle, buffer.AsSpan(read), offset + read);
            if (n <= 0) throw new InvalidDataException("file is truncated");
            read += n;
        }
        return buffer;
    }

    /// <summary>ストリームの中身を、フィルターをかけたまま読む。</summary>
    public byte[] ReadRawStream(PdfStream stream)
    {
        if (stream.Inline is not null) return stream.Inline;
        long length = (long)ToDouble(Resolve(Get(stream.Dictionary, "Length")));
        if (length < 0 || length > int.MaxValue) throw new InvalidDataException("stream length is invalid");
        return ReadRange(stream.DataOffset, (int)length);
    }

    /// <summary>フィルターが1つだけならその名前、なければ空文字、2つ以上なら null。</summary>
    public string? SingleFilter(Dictionary<string, object?> dict)
    {
        return Resolve(Get(dict, "Filter")) switch
        {
            null => string.Empty,
            Name name => name.Value,
            List<object?> { Count: 0 } => string.Empty,
            List<object?> { Count: 1 } list when Resolve(list[0]) is Name name => name.Value,
            _ => null,
        };
    }

    /// <summary>フィルターなしか FlateDecode（予測なし）のストリームを展開する。</summary>
    public byte[] ReadDecodedStream(PdfStream stream)
    {
        byte[] raw = ReadRawStream(stream);
        string? filter = SingleFilter(stream.Dictionary);
        if (filter == string.Empty) return raw;
        if (filter != "FlateDecode") throw new NotSupportedException($"filter {filter} is not supported");
        var parms = Resolve(Get(stream.Dictionary, "DecodeParms"));
        if (parms is List<object?> { Count: > 0 } list) parms = Resolve(list[0]);
        if (parms is Dictionary<string, object?> p && Resolve(Get(p, "Predictor")) is { } predictor && ToDouble(predictor) > 1)
        {
            throw new NotSupportedException("predictors are not supported");
        }
        using var input = new MemoryStream(raw);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>ページの内容ストリーム（1つまたは配列）を展開してつなげる。</summary>
    public byte[] ReadContents(Dictionary<string, object?> page)
    {
        var contents = Resolve(Get(page, "Contents"));
        var parts = contents switch
        {
            PdfStream single => [single],
            List<object?> list => list.Select(Resolve).OfType<PdfStream>().ToList(),
            null => [],
            _ => throw new InvalidDataException("invalid Contents"),
        };
        using var output = new MemoryStream();
        foreach (var part in parts)
        {
            output.Write(ReadDecodedStream(part));
            output.WriteByte((byte)'\n');
        }
        return output.ToArray();
    }

    /// <summary>ページツリーをたどり、継承される属性を合わせてページを順に並べる。</summary>
    public List<PageEntry> ReadPages()
    {
        var pages = new List<PageEntry>();
        if (Resolve(_root) is not Dictionary<string, object?> catalog) throw new InvalidDataException("catalog not found");
        var visited = new HashSet<Dictionary<string, object?>>(ReferenceEqualityComparer.Instance);
        void Walk(object? node, Dictionary<string, object?>? resources, double[]? mediaBox, double[]? cropBox, int rotate, int depth)
        {
            if (depth > 64 || Resolve(node) is not Dictionary<string, object?> dict || !visited.Add(dict)) return;
            if (Resolve(Get(dict, "Resources")) is Dictionary<string, object?> r) resources = r;
            mediaBox = ReadBox(Get(dict, "MediaBox")) ?? mediaBox;
            cropBox = ReadBox(Get(dict, "CropBox")) ?? cropBox;
            if (Resolve(Get(dict, "Rotate")) is { } rot) rotate = (int)ToDouble(rot);
            if (Resolve(Get(dict, "Kids")) is List<object?> kids)
            {
                foreach (var kid in kids) Walk(kid, resources, mediaBox, cropBox, rotate, depth + 1);
            }
            else
            {
                pages.Add(new PageEntry(dict, resources, mediaBox ?? [0, 0, 612, 792], cropBox, ((rotate % 360) + 360) % 360));
            }
        }
        Walk(Get(catalog, "Pages"), null, null, null, 0, 0);
        return pages;
    }

    private double[]? ReadBox(object? value)
    {
        if (Resolve(value) is not List<object?> { Count: 4 } list) return null;
        var v = list.Select(item => ToDouble(Resolve(item))).ToArray();
        return [Math.Min(v[0], v[2]), Math.Min(v[1], v[3]), Math.Max(v[0], v[2]), Math.Max(v[1], v[3])];
    }

    /// <summary>PDF のオブジェクトと内容ストリームの字句を読む。</summary>
    internal sealed class Parser(byte[] data, int position)
    {
        public int Position { get; set; } = position;

        private void SkipSpaceAndComments()
        {
            while (Position < data.Length)
            {
                byte b = data[Position];
                if (IsSpace(b)) Position++;
                else if (b == '%')
                {
                    while (Position < data.Length && data[Position] is not (10 or 13)) Position++;
                }
                else break;
            }
        }

        /// <summary>次のオブジェクトを読む。allowOperators なら演算子（キーワード）を Operator で返す。</summary>
        public object? ReadObject(bool allowOperators)
        {
            SkipSpaceAndComments();
            if (Position >= data.Length) return EndOfData.Instance;
            byte b = data[Position];
            switch (b)
            {
                case (byte)'/':
                    return ReadName();
                case (byte)'(':
                    return ReadLiteralString();
                case (byte)'[':
                    {
                        Position++;
                        var list = new List<object?>();
                        while (true)
                        {
                            SkipSpaceAndComments();
                            if (Position >= data.Length) throw new IndexOutOfRangeException("unterminated array");
                            if (data[Position] == ']') { Position++; return list; }
                            list.Add(ReadObject(false));
                        }
                    }
                case (byte)'<':
                    if (Position + 1 < data.Length && data[Position + 1] == '<')
                    {
                        Position += 2;
                        var dict = new Dictionary<string, object?>();
                        while (true)
                        {
                            SkipSpaceAndComments();
                            if (Position + 1 >= data.Length) throw new IndexOutOfRangeException("unterminated dictionary");
                            if (data[Position] == '>' && data[Position + 1] == '>') { Position += 2; return dict; }
                            if (ReadObject(false) is not Name key) throw new InvalidDataException("dictionary key expected");
                            dict[key.Value] = ReadObject(false);
                        }
                    }
                    return ReadHexString();
                case (byte)']':
                case (byte)'>':
                case (byte)')':
                case (byte)'{':
                case (byte)'}':
                    Position++;
                    if (allowOperators) return new Operator(((char)b).ToString());
                    throw new InvalidDataException($"unexpected '{(char)b}'");
            }

            if (b is (byte)'+' or (byte)'-' or (byte)'.' or >= (byte)'0' and <= (byte)'9')
            {
                object number = ReadNumber();
                if (number is long first)
                {
                    int save = Position;
                    SkipSpaceAndComments();
                    if (Position < data.Length && data[Position] is >= (byte)'0' and <= (byte)'9')
                    {
                        object second = ReadNumber();
                        SkipSpaceAndComments();
                        if (second is long gen && Position < data.Length && data[Position] == 'R'
                            && (Position + 1 >= data.Length || IsDelimiterOrSpace(data[Position + 1])))
                        {
                            Position++;
                            return new Reference((int)first, (int)gen);
                        }
                    }
                    Position = save;
                }
                return number;
            }

            int start = Position;
            while (Position < data.Length && !IsDelimiterOrSpace(data[Position])) Position++;
            string word = Encoding.ASCII.GetString(data, start, Position - start);
            switch (word)
            {
                case "true": return true;
                case "false": return false;
                case "null": return null;
            }
            if (word == "BI") throw new NotSupportedException("inline images are not supported");
            if (allowOperators) return new Operator(word);
            throw new InvalidDataException($"unexpected keyword '{word}'");
        }

        private object ReadNumber()
        {
            int start = Position;
            Position++;
            while (Position < data.Length && data[Position] is (byte)'.' or >= (byte)'0' and <= (byte)'9') Position++;
            string text = Encoding.ASCII.GetString(data, start, Position - start);
            if (text.Contains('.'))
            {
                if (text.StartsWith("--", StringComparison.Ordinal)) text = text[1..];
                return double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : 0.0;
            }
            return long.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out long l) ? l : 0L;
        }

        private Name ReadName()
        {
            Position++;
            var builder = new StringBuilder();
            while (Position < data.Length && !IsDelimiterOrSpace(data[Position]))
            {
                byte c = data[Position++];
                if (c == '#' && Position + 1 < data.Length && Uri.IsHexDigit((char)data[Position]) && Uri.IsHexDigit((char)data[Position + 1]))
                {
                    c = Convert.ToByte(Encoding.ASCII.GetString(data, Position, 2), 16);
                    Position += 2;
                }
                builder.Append((char)c);
            }
            return new Name(builder.ToString());
        }

        private byte[] ReadLiteralString()
        {
            Position++;
            var output = new List<byte>();
            int depth = 1;
            while (true)
            {
                if (Position >= data.Length) throw new IndexOutOfRangeException("unterminated string");
                byte c = data[Position++];
                if (c == '\\')
                {
                    if (Position >= data.Length) throw new IndexOutOfRangeException("unterminated string");
                    byte e = data[Position++];
                    switch (e)
                    {
                        case (byte)'n': output.Add(10); break;
                        case (byte)'r': output.Add(13); break;
                        case (byte)'t': output.Add(9); break;
                        case (byte)'b': output.Add(8); break;
                        case (byte)'f': output.Add(12); break;
                        case 13:
                            if (Position < data.Length && data[Position] == 10) Position++;
                            break;
                        case 10:
                            break;
                        case >= (byte)'0' and <= (byte)'7':
                            {
                                int value = e - '0';
                                for (int i = 0; i < 2 && Position < data.Length && data[Position] is >= (byte)'0' and <= (byte)'7'; i++)
                                {
                                    value = value * 8 + (data[Position++] - '0');
                                }
                                output.Add((byte)value);
                                break;
                            }
                        default:
                            output.Add(e);
                            break;
                    }
                }
                else if (c == '(')
                {
                    depth++;
                    output.Add(c);
                }
                else if (c == ')')
                {
                    if (--depth == 0) return output.ToArray();
                    output.Add(c);
                }
                else
                {
                    output.Add(c);
                }
            }
        }

        private byte[] ReadHexString()
        {
            Position++;
            var output = new List<byte>();
            int high = -1;
            while (true)
            {
                if (Position >= data.Length) throw new IndexOutOfRangeException("unterminated hex string");
                byte c = data[Position++];
                if (c == '>') break;
                int v = c switch
                {
                    >= (byte)'0' and <= (byte)'9' => c - '0',
                    >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
                    >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
                    _ => -1,
                };
                if (v < 0) continue;
                if (high < 0) high = v;
                else { output.Add((byte)((high << 4) | v)); high = -1; }
            }
            if (high >= 0) output.Add((byte)(high << 4));
            return output.ToArray();
        }
    }
}

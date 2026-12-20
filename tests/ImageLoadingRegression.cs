using System.Buffers.Binary;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MirrorFlux.Services;

/// <summary>
/// 画像の読み込み（Iris の ImageLoading 経由）を確かめる。形式ごとに既知の画素を書き出し、ImageFileDecoder で読み戻す。
/// </summary>
internal static class ImageLoadingRegression
{
    private const int Width = 64, Height = 64;

    internal static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Iris", name));

    internal static void Run(Action<bool, string> check) => OnSta(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "mf-imageloading-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            byte[] rgb = Pattern();
            foreach (string extension in new[] { ".png", ".bmp", ".tif", ".webp" })
                check(Decodes(directory, "sample" + extension, Fixture("pattern" + extension), rgb, 0),
                    $"ImageLoading reads {extension} with exact pixels");
            check(Decodes(directory, "sample.exr", Fixture("pattern.exr"), rgb, 1), "ImageLoading reads EXR");
            check(Decodes(directory, "sample.dds", Dds(rgb), rgb, 0), "ImageLoading reads DDS with correct orientation");
            // PSD は LayerRendering の保存済み合成画像（無圧縮・RLE）。
            check(Decodes(directory, "raw.psd", Psd(rgb, rle: false), rgb, 0), "ImageLoading reads the merged image of a raw PSD through LayerRendering");
            check(Decodes(directory, "rle.psd", Psd(rgb, rle: true), rgb, 0), "ImageLoading reads the merged image of an RLE PSD through LayerRendering");
            FlattenedPsd(directory, check);
            // Windows のコーデックで読めない中身は Iris で読み直す（JP2 を .bmp の名前で置く）。
            check(Decodes(directory, "fallback.bmp", Fixture("pattern.jp2"), rgb, 0),
                "Images Windows codecs reject fall back to Iris");

            // HEVC を内蔵の経路で復号できないことと Windows 経由の結果を確かめる。
            foreach (string name in new[] { "hevc-grid.heif", "hevc-clap.heif" })
            {
                string path = Path.Combine(directory, name); File.WriteAllBytes(path, Fixture(name));
                bool rejected = false;
                try { Iris.Imaging.ImageDecoder.Decode(path); }
                catch (NotSupportedException) { rejected = true; }
                check(rejected, $"No bundled HEVC decoder for {name}");
                BitmapSource? windows = null;
                try { using var stream = File.OpenRead(path); windows = Iris.Imaging.ImageDecoder.FromStream(stream); }
                catch (Exception ex) when (ex is NotSupportedException or FileFormatException or System.Runtime.InteropServices.COMException or InvalidDataException or EndOfStreamException) { }
                if (windows != null)
                {
                    var routed = ImageFileDecoder.Decode(path);
                    check(routed.IsFrozen && routed.PixelWidth == windows.PixelWidth && routed.PixelHeight == windows.PixelHeight && MaxDifference(routed, windows) == 0,
                        $"HEVC {name} uses the Windows codec's pixels");
                }
                else
                {
                    bool explained = false;
                    try { ImageFileDecoder.Decode(path); }
                    catch (NotSupportedException ex) { explained = ex.Message == ImageFileDecoder.WindowsCodecMessage; }
                    check(explained, $"HEVC {name} requires Windows codecs");
                }
            }
            CheckBooks(directory, check);

            // XPM の色名は X.Org rgb 1.1.1 の値で読む（以前の表で外れていた名前を含む）。
            var xpmNames = new (string Name, uint Rgb)[]
            {
                ("forestgreen", 0x228b22), ("maroon", 0xb03060), ("webmaroon", 0x800000), ("cyan", 0x00ffff),
                ("gray1", 0x030303), ("grey50", 0x7f7f7f), ("gray100", 0xffffff), ("DarkSlateGray", 0x2f4f4f),
            };
            foreach (var (name, expectedRgb) in xpmNames)
                check(XpmPixel(name) == (0xff000000u | expectedRgb), $"XPM color name {name} uses the X.Org rgb value");

            PaintFormats(directory, rgb, check);
            RetroFormats(directory, check);

            // 読めないファイルは例外で伝わり、AVIF は AV1 コーデックの案内になる。
            string broken = Path.Combine(directory, "broken.png"); File.WriteAllText(broken, "not an image");
            bool brokenRejected = false;
            try { ImageFileDecoder.Decode(broken); } catch (InvalidDataException) { brokenRejected = true; }
            check(brokenRejected, "Unreadable images report InvalidDataException after the Iris fallback");
            string avif = Path.Combine(directory, "broken.avif"); File.WriteAllText(avif, "not an image");
            bool avifExplained = false;
            try { ImageFileDecoder.Decode(avif); }
            catch (NotSupportedException ex) { avifExplained = ex.Message == ImageFileDecoder.AvifCodecMessage; }
            check(avifExplained, "AVIF that Windows cannot decode explains the AV1 codec requirement");

            // スキャン PDF の画素の縮小・拡大。
            byte[] two = [10, 20, 30, 30, 40, 50, 50, 60, 70, 70, 80, 90];
            check(ScannedPdfRenderer.ResizeRgb(two, 2, 2, 1, 1).SequenceEqual(new byte[] { 40, 50, 60 }), "scanned PDF downscale averages the covered pixels");
            byte[] up = ScannedPdfRenderer.ResizeRgb([0, 0, 0, 200, 100, 50], 2, 1, 4, 1);
            check(up.Length == 12 && up[0] == 0 && up[9] == 200 && up[3] > 0 && up[3] < up[6] && up[6] < 200, "scanned PDF upscale interpolates between pixels");
            byte[] jpeg = Jpeg(64, 32);
            var reduced = ScannedPdfRenderer.DecodeJpeg(jpeg, 16, 8);
            var full = ScannedPdfRenderer.DecodeJpeg(jpeg, 128, 64);
            check(reduced.PixelWidth == 16 && reduced.PixelHeight == 8 && full.PixelWidth == 64 && full.PixelHeight == 32,
                "scanned PDF JPEG is read reduced when drawn smaller and at full size otherwise");
        }
        finally { Directory.Delete(directory, true); }
    });

    /// <summary>--image-native-probe: 各形式の読み込み結果を JSON に書く（Iris 読み込み部の確認用）。</summary>
    internal static void Probe(string reportPath) => OnSta(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "mf-imageloading-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            byte[] rgb = Pattern();
            var results = new List<object>();
            foreach (var (name, data) in new (string, Func<byte[]>)[] {
                ("sample.png", () => Fixture("pattern.png")),
                ("sample.tif", () => Fixture("pattern.tif")),
                ("sample.webp", () => Fixture("pattern.webp")),
                ("sample.exr", () => Fixture("pattern.exr")),
                ("sample.jp2.bmp", () => Fixture("pattern.jp2")),
                ("sample.dds", () => Dds(rgb)), ("sample.j2k.bmp", () => Fixture("pattern.j2k")), ("sample.psd", () => Psd(rgb, true)) })
            {
                try { results.Add(new { file = name, exact = Decodes(directory, name, data(), rgb, 1) }); }
                catch (Exception ex) { results.Add(new { file = name, exact = false, error = ex.Message }); }
            }
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new { decoder = "Iris", results },
                new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Image loading probe recorded " + results.Count + " files: " + reportPath);
        }
        finally { Directory.Delete(directory, true); }
    });

    /// <summary>
    /// --image-decode: 実ファイル（フォルダーなら中の画像すべて）を ImageFileDecoder で画面に出さずに読み、
    /// 形式ごとの成功数と失敗の理由を出力する。
    /// </summary>
    internal static void DecodeFiles(string path, string? reportPath) => OnSta(() =>
    {
        var files = File.Exists(path) ? [path] : Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
            .Where(f => MirrorFlux.Controls.GraphicViewerControl.IsRasterExtension(Path.GetExtension(f))).ToList();
        var results = new List<object>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (string file in files)
        {
            var started = watch.Elapsed;
            try
            {
                var bitmap = ImageFileDecoder.Decode(file);
                results.Add(new { file, ok = true, width = bitmap.PixelWidth, height = bitmap.PixelHeight, format = bitmap.Format.ToString(), ms = (int)(watch.Elapsed - started).TotalMilliseconds });
            }
            catch (Exception ex) { results.Add(new { file, ok = false, error = ex.GetType().Name + ": " + ex.Message, ms = (int)(watch.Elapsed - started).TotalMilliseconds }); }
        }
        foreach (var group in files.Zip(results).GroupBy(p => Path.GetExtension(p.First).ToLowerInvariant()))
        {
            int ok = group.Count(p => ((dynamic)p.Second).ok);
            Console.WriteLine($"{group.Key}: {ok}/{group.Count()} decoded");
            foreach (var reason in group.Where(p => !((dynamic)p.Second).ok).GroupBy(p => (string)((dynamic)p.Second).error).Take(10))
                Console.WriteLine($"  {reason.Count()} x {reason.Key}");
        }
        Console.WriteLine($"{files.Count} files in {watch.Elapsed.TotalSeconds:F1} s");
        if (reportPath != null) File.WriteAllText(reportPath, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    });

    /// <summary>ファイルに書いて ImageFileDecoder で読み、大きさと画素（許容差 tolerance）を比べる。</summary>
    private static void CheckBooks(string directory, Action<bool, string> check)
    {
        string path = Path.Combine(directory, "book.epub");
        using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
        {
            void Add(string name, byte[] data)
            {
                using var output = zip.CreateEntry(name).Open();
                output.Write(data);
            }
            Add("META-INF/container.xml", """<container><rootfile full-path="O/content.opf"/></container>"""u8.ToArray());
            Add("O/content.opf", """<package><manifest><item id="p" href="pages/page.xhtml" media-type="application/xhtml+xml"/><item id="q" href="2.png" media-type="image/png"/></manifest><spine><itemref idref="p"/><itemref idref="q"/></spine></package>"""u8.ToArray());
            Add("O/pages/page.xhtml", """<img src="https://example.org/unused.png"/><image xlink:href="../10%20test.png#part"/>"""u8.ToArray());
            foreach (string name in new[] { "O/10 test.png", "O/2.png", "O/1.png" }) Add(name, Fixture("pattern.png"));
        }
        var book = ImageBook.Open(path);
        check(book.Count == 2 && book[0] == "O/10 test.png" && book[1] == "O/2.png", "EPUB follows spine, relative paths and embedded images");
        check(book.Decode(0, CancellationToken.None).PixelWidth == Width, "EPUB decodes the selected page");
        string seven = Path.ChangeExtension(path, ".cb7");
        using (var output = File.Create(seven))
        using (var writer = new SharpCompress.Writers.SevenZip.SevenZipWriter(output, new SharpCompress.Writers.SevenZip.SevenZipWriterOptions()))
            writer.Write("page.png", new MemoryStream(Fixture("pattern.png")), DateTime.Now);
        var sevenBook = ImageBook.Open(seven);
        check(sevenBook.Count == 1 && sevenBook.Decode(0, CancellationToken.None).PixelWidth == Width, "CB7 opens a 7-Zip page");
        string comic = Path.ChangeExtension(path, ".cbz");
        File.Move(path, comic);
        book = ImageBook.Open(comic);
        check(book.Count == 3 && book[1] == "O/2.png" && book[2] == "O/10 test.png", "CBZ pages follow natural image order");
    }

    private static bool Decodes(string directory, string name, byte[] data, byte[] expected, int tolerance)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, data);
        var bitmap = ImageFileDecoder.Decode(path);
        File.Delete(path);
        return Same(bitmap, expected, tolerance, name);
    }

    /// <summary>同じ大きさの2画像の、BGRA の各成分の差の最大値。</summary>
    private static int MaxDifference(BitmapSource a, BitmapSource b)
    {
        byte[] Pixels(BitmapSource s)
        {
            var converted = new FormatConvertedBitmap(s, PixelFormats.Bgra32, null, 0);
            var data = new byte[s.PixelWidth * s.PixelHeight * 4];
            converted.CopyPixels(data, s.PixelWidth * 4, 0);
            return data;
        }
        return Pixels(a).Zip(Pixels(b)).Max(p => Math.Abs(p.First - p.Second));
    }

    /// <summary>色名1つで塗った 1×1 の XPM を Iris で読み、その画素を 0xAARRGGBB で返す。</summary>
    private static uint XpmPixel(string colorName)
    {
        string xpm = "/* XPM */\nstatic char *x[] = {\n\"1 1 1 1\",\n\"a c " + colorName + "\",\n\"a\"\n};\n";
        var bitmap = Iris.Imaging.FreeImageReader.Decode(Encoding.ASCII.GetBytes(xpm));
        var pixel = new byte[4];
        new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(pixel, 4, 0);
        return BinaryPrimitives.ReadUInt32LittleEndian(pixel);
    }

    /// <summary>手で組んだ TIM・TIM2・MKI・PIC2・Q4・X68000 PIC を、拡張子から ImageFileDecoder で読む。</summary>
    /// <summary>CLIP STUDIO PAINT の保存済み画像と、壊れた CLIP・SAI・SAI2 の扱い。SAI・SAI2 の実ファイルの画素は確認していない。</summary>
    private static void PaintFormats(string directory, byte[] rgb, Action<bool, string> check)
    {
        check(Decodes(directory, "sample.clip", Clip(directory, Fixture("pattern.png")), rgb, 0),
            "ImageLoading reads the flattened canvas stored in a CLIP STUDIO PAINT file");
        foreach (string name in new[] { "broken.clip", "broken.sai", "broken.sai2" })
        {
            string path = Path.Combine(directory, name);
            File.WriteAllText(path, "not an image");
            bool rejected = false;
            try { ImageFileDecoder.Decode(path); } catch (InvalidDataException) { rejected = true; }
            check(rejected, $"{name} reports InvalidDataException");
        }
    }

    private static byte[] Clip(string directory, byte[] png)
    {
        string path = Path.Combine(directory, "clip-canvas.sqlite");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE CanvasPreview(ImageWidth INTEGER, ImageHeight INTEGER, ImageData BLOB);" +
                "INSERT INTO CanvasPreview VALUES($width, $height, $png)";
            command.Parameters.AddWithValue("$width", Width);
            command.Parameters.AddWithValue("$height", Height);
            command.Parameters.AddWithValue("$png", png);
            command.ExecuteNonQuery();
        }
        byte[] database = File.ReadAllBytes(path);
        using var output = new MemoryStream();
        output.Write("CSFCHUNK"u8);
        output.Write(new byte[16]);
        output.Write("CHNKSQLi"u8);
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(length, (ulong)database.Length);
        output.Write(length);
        output.Write(database);
        return output.ToArray();
    }

    private static void RetroFormats(string directory, Action<bool, string> check)
    {
        static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", ""));
        void Reads(string name, byte[] data, int width, int height, params uint[] first)
        {
            string path = Path.Combine(directory, name);
            File.WriteAllBytes(path, data);
            var bitmap = ImageFileDecoder.Decode(path);
            File.Delete(path);
            var pixels = new uint[bitmap.PixelWidth * bitmap.PixelHeight];
            new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
            check(bitmap.PixelWidth == width && bitmap.PixelHeight == height && bitmap.IsFrozen && pixels.Take(first.Length).SequenceEqual(first),
                $"Images read {name}");
        }

        // TIM は 16 ビット 2×1（赤・青）、TIM2 は 24 ビット 2×1。
        Reads("direct.tim", Hex("10000000 02000000 10000000 00000000 0200 0100 1F00 007C"), 2, 1, 0xFFFF0000, 0xFF0000FF);
        byte[] tim2 = Hex("54494D32 0400 0100 0000000000000000 36000000 00000000 06000000 3000 0000 00 01 00 02 0200 0100" + new string('0', 48) + "010203 040506");
        Reads("direct.tm2", tim2, 2, 1, 0xFF010203, 0xFF040506);
        Reads("direct.tim2", tim2, 2, 1, 0xFF010203, 0xFF040506);

        // MKI は左上の 2 ドットだけ色 1・2。パレットは緑・赤・青の順。
        var mki = new byte[1096 + 3];
        Encoding.ASCII.GetBytes("MAKI01A ").CopyTo(mki, 0);
        mki[44] = 2; mki[45] = 0x80; mki[46] = 1; mki[47] = 0x90;
        mki[48 + 3 + 1] = 0xFF; mki[48 + 6] = 0xFF;
        mki[96] = 0x80; mki[1096] = 0x80; mki[1098] = 0x12;
        Reads("corner.mki", mki, 640, 400, 0xFFFF0000, 0xFF00FF00, 0xFF000000);

        // PIC2 は無圧縮 24 ビット 2×1。.pic の名前でも署名で見分ける。
        var pic2 = new byte[96 + 28 + 26 + 6 + 8];
        Encoding.ASCII.GetBytes("P2DT").CopyTo(pic2, 0);
        Hex("1A00 0000 0001 00000000 0000007C 0018 0001 0001 0002 0001 00000000" +
            "5032424D 00000020 0000 0002 0001 0000 0000 00000000 00000000 010203 040506").CopyTo(pic2, 96);
        Reads("raw.p2", pic2, 2, 1, 0xFF010203, 0xFF040506);
        Reads("raw.pic", pic2, 2, 1, 0xFF010203, 0xFF040506);

        // Q4 は全面が色 8（パレットの 8 番目）の 640×400。連続は 16・0・色・個数÷17・余り。
        var q4 = new MemoryStream();
        q4.Write(new byte[11]); q4.Write(Encoding.ASCII.GetBytes("MAJYO"));
        void Chunk(int words, IEnumerable<int> values)
        {
            // 3 ビットから 5 ビットへ広げ、値をそのまま（+2）並べて 0 で終える。
            string bits = "0010001" + string.Concat(values.Select(v => Convert.ToString(v + 2, 2).PadLeft(5, '0'))) + "00000";
            bits = bits.PadRight((bits.Length + 7) / 8 * 8, '0');
            q4.Write([(byte)(bits.Length / 8), (byte)(bits.Length / 8 >> 8), 0, 0, (byte)words, (byte)(words >> 8)]);
            for (int i = 0; i < bits.Length; i += 8) q4.WriteByte(Convert.ToByte(bits.Substring(i, 8), 2));
        }
        Chunk(48, Enumerable.Range(0, 96).Select(i => i == 49 ? 15 : i == 51 ? 8 : 0));
        for (int part = 0; part < 10; part++)
            Chunk(12800, Enumerable.Repeat(new[] { 16, 0, 8, 5, 15 }, 256).SelectMany(v => v));
        Reads("solid.q4", q4.ToArray(), 640, 400, 0xFFFF8800, 0xFFFF8800);

        // X68000 の PIC は画面のドット比に引き伸ばさず、記録されたドットのまま表示する。
        // 100×1 の全面が初期色：長さ 101 の連続だけ。
        Reads("square.pic", Hex("504943 1A 00 0000 0010 0064 0001 FA 60 00 00"), 100, 1, 0xFF000000);
    }

    /// <summary>画像の大きさと画素（許容差 tolerance）を比べる。</summary>
    private static bool Same(BitmapSource bitmap, byte[] expected, int tolerance, string name = "")
    {
        if (bitmap.PixelWidth != Width || bitmap.PixelHeight != Height || !bitmap.IsFrozen) return false;
        var rgb = new FormatConvertedBitmap(bitmap, PixelFormats.Rgb24, null, 0);
        var actual = new byte[Width * Height * 3];
        rgb.CopyPixels(actual, Width * 3, 0);
        int worst = actual.Zip(expected).Max(p => Math.Abs(p.First - p.Second));
        if (worst > tolerance) Console.WriteLine($"  {name}: {bitmap.Format} worst difference {worst}");
        return worst <= tolerance;
    }

    /// <summary>画素ごとに違う色の 64×64 の RGB（FreeImage の JP2 書き出しは縦横とも 64 画素以上が要る）。上下・左右の取り違えがわかる。</summary>
    private static byte[] Pattern()
    {
        var rgb = new byte[Width * Height * 3];
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int i = (y * Width + x) * 3;
                rgb[i] = (byte)(x * 30); rgb[i + 1] = (byte)(y * 40); rgb[i + 2] = (byte)((x + y) * 10 + 5);
            }
        return rgb;
    }

    /// <summary>無圧縮 32 ビット（A8R8G8B8）の DDS。</summary>
    private static byte[] Dds(byte[] rgb)
    {
        var data = new byte[128 + Width * Height * 4];
        Encoding.ASCII.GetBytes("DDS ").CopyTo(data, 0);
        void Put(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);
        Put(4, 124); Put(8, 0x100F); Put(12, Height); Put(16, Width); Put(20, Width * 4);
        Put(76, 32); Put(80, 0x41); Put(88, 32); Put(92, 0x00FF0000); Put(96, 0x0000FF00); Put(100, 0x000000FF); Put(104, 0xFF000000);
        Put(108, 0x1000);
        for (int p = 0; p < Width * Height; p++)
        {
            int d = 128 + p * 4;
            data[d] = rgb[p * 3 + 2]; data[d + 1] = rgb[p * 3 + 1]; data[d + 2] = rgb[p * 3]; data[d + 3] = 255;
        }
        return data;
    }

    /// <summary>レイヤーのない PSD の判定と、CMYK の色（ICC があればその変換）を確かめる。</summary>
    private static void FlattenedPsd(string directory, Action<bool, string> check)
    {
        string path = Path.Combine(directory, "flat.psd");
        byte[] Pixel()
        {
            var bitmap = ImageFileDecoder.Decode(path);
            var pixel = new byte[4];
            new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), pixel, 8, 0);
            return [pixel[2], pixel[1], pixel[0], pixel[3]];
        }
        bool HasNoLayers()
        {
            try { LayerRendering.PsdLayerDocument.OpenAsync(path).GetAwaiter().GetResult(); return false; }
            catch (LayerRendering.NoLayersException) { return true; }
            catch (NotSupportedException) { return false; }
        }

        foreach (bool section in new[] { false, true })
        {
            File.WriteAllBytes(path, FlatPsd(3, [143, 82, 21], section));
            check(Pixel().SequenceEqual(new byte[] { 143, 82, 21, 255 }) && HasNoLayers(),
                $"Flattened RGB PSD shows its stored image (empty layer section: {section})");
            File.WriteAllBytes(path, FlatPsd(4, [255, 255, 255, 255], section));
            check(Pixel().SequenceEqual(new byte[] { 255, 255, 255, 255 }) && HasNoLayers(),
                $"Flattened CMYK PSD keeps bare paper white (empty layer section: {section})");
        }
        File.WriteAllBytes(path, FlatPsd(3, [143, 82, 21], true, depth: 16));
        check(HasNoLayers(), "Flattened 16-bit PSD has no layers");
        File.WriteAllBytes(path, FlatPsd(3, [143, 82, 21], true, depth: 16, block: "Lr16"));
        check(!HasNoLayers(), "16-bit PSD with an Lr16 block is not reported as flattened");

        // Windows 付属の CMYK の ICC を埋め込み、その ICC を WPF で直接使った色と比べる。
        string profile = Path.Combine(Environment.SystemDirectory, @"spool\drivers\color\RSWOP.icm");
        if (!File.Exists(profile)) { Console.WriteLine("  CMYK profile check skipped: RSWOP.icm not found"); return; }
        foreach (byte[] inks in new byte[][] { [255, 0, 0, 0], [0, 255, 0, 0], [0, 0, 255, 0], [0, 0, 0, 255], [90, 40, 160, 30] })
        {
            var source = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Cmyk32, null, inks, 4);
            var expected = new byte[4];
            new ColorConvertedBitmap(source, new ColorContext(new Uri(profile)), new ColorContext(PixelFormats.Bgra32), PixelFormats.Bgra32)
                .CopyPixels(expected, 4, 0);
            File.WriteAllBytes(path, FlatPsd(4, [.. inks.Select(v => (byte)(255 - v))], true, File.ReadAllBytes(profile)));
            byte[] actual = Pixel();
            byte[] plain = [.. inks.Take(3).Select(v => (byte)((255 - v) * (255 - inks[3]) / 255))];
            int error = Enumerable.Range(0, 3).Max(c => Math.Abs(actual[c] - expected[2 - c]));
            int shift = Enumerable.Range(0, 3).Max(c => Math.Abs(actual[c] - plain[c]));
            if (error > 2 || shift < 10) Console.WriteLine($"  CMYK {string.Join(",", inks)}: {string.Join(",", actual)} error {error} shift {shift}");
            check(error <= 2 && shift >= 10, $"CMYK PSD uses its ICC profile for inks {string.Join(",", inks)}");
        }
    }

    /// <summary>全面が同じ値の 2×2 の統合 PSD。空のレイヤー領域、ICC、追加情報のブロックを選んで付ける。</summary>
    private static byte[] FlatPsd(int mode, byte[] stored, bool emptySection, byte[]? profile = null, int depth = 8, string? block = null)
    {
        var output = new MemoryStream();
        void U16(int value) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)value); output.Write(b); }
        void U32(int value) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, (uint)value); output.Write(b); }
        output.Write("8BPS"u8); U16(1); output.Write(new byte[6]);
        U16(stored.Length); U32(2); U32(2); U16(depth); U16(mode); U32(0);
        if (profile == null) U32(0);
        else
        {
            int padded = profile.Length + (profile.Length & 1);
            U32(12 + padded); output.Write("8BIM"u8); U16(1039); U16(0); U32(profile.Length);
            output.Write(profile); output.Write(new byte[padded - profile.Length]);
        }
        if (emptySection)
        {
            U32(block == null ? 8 : 24); U32(0); U32(0);
            if (block != null) { output.Write("8BIM"u8); output.Write(Encoding.ASCII.GetBytes(block)); U32(4); U32(0); }
        }
        else U32(0);
        U16(0);
        foreach (byte value in stored) output.Write(Enumerable.Repeat(value, 4 * depth / 8).ToArray());
        return output.ToArray();
    }

    /// <summary>レイヤーなし・RGB 8 ビットの PSD。合成画像は無圧縮か RLE（PackBits のリテラル）。</summary>
    private static byte[] Psd(byte[] rgb, bool rle)
    {
        var output = new MemoryStream();
        void U16(int value) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)value); output.Write(b); }
        void U32(int value) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, (uint)value); output.Write(b); }
        output.Write(Encoding.ASCII.GetBytes("8BPS")); U16(1); output.Write(new byte[6]);
        U16(3); U32(Height); U32(Width); U16(8); U16(3);
        U32(0); U32(0); U32(0);
        U16(rle ? 1 : 0);
        if (rle)
        {
            // 各行は「長さ-1」の見出し1バイトと Width バイトのリテラル。
            for (int i = 0; i < 3 * Height; i++) U16(Width + 1);
            for (int c = 0; c < 3; c++)
                for (int y = 0; y < Height; y++)
                {
                    output.WriteByte(Width - 1);
                    for (int x = 0; x < Width; x++) output.WriteByte(rgb[(y * Width + x) * 3 + c]);
                }
        }
        else
        {
            for (int c = 0; c < 3; c++)
                for (int p = 0; p < Width * Height; p++) output.WriteByte(rgb[p * 3 + c]);
        }
        return output.ToArray();
    }

    /// <summary>WPF で作る灰色の JPEG。</summary>
    private static byte[] Jpeg(int width, int height)
    {
        var pixels = Enumerable.Repeat((byte)0x80, width * height * 3).ToArray();
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb24, null, pixels, width * 3);
        var encoder = new JpegBitmapEncoder { QualityLevel = 95 };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}

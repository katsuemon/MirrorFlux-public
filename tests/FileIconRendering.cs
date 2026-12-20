using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using MirrorFlux.Services;

/// <summary>
/// ファイル一覧のアイコンを、一覧と同じ設定（12×12 DIP、線幅 1.1、Stretch=Uniform、角丸の線）で
/// 100/125/150/200% の DPI に描く。音符は、玉が閉じた楕円で、枠からはみ出さず、左右の音符が同じ形であることを確かめる。
/// outputDirectory を渡すと、確認用に拡大した見本を PNG で書き出す。
/// </summary>
internal static class FileIconRendering
{
    private static readonly double[] Scales = [1.0, 1.25, 1.5, 2.0];
    private static readonly string[] Names = ["song.vgm", "song.vgz", "song.s98", "song.nsf", "song.spc", "song.mdx", "song.mp3", "song.flac", "readme.txt", "folder"];

    public static void Run(Action<bool, string> check, string? outputDirectory = null)
    {
        Exception? failure = null;
        var results = new List<(bool Ok, string Name)>();
        var thread = new Thread(() =>
        {
            try { Render(results, outputDirectory); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new Exception("File icon rendering failed", failure);
        foreach (var (ok, name) in results) check(ok, name);
    }

    private static void Render(List<(bool, string)> results, string? outputDirectory)
    {
        // 再生できる音楽ファイルは、チップチューンも一般の音声ファイルも同じ音符アイコン。再生できないもの（.ogg）とテキストは違う。
        var music = FileIconService.GetIcon("song.vgm", false, false);
        foreach (string name in new[] { "song.mp3", "SONG.WAV", "song.flac", "song.m4a", "song.wma", "song.aac", "song.nsf", "song.mdx" })
        {
            var icon = FileIconService.GetIcon(name, false, false);
            results.Add((ReferenceEquals(icon.Geometry, music.Geometry) && ReferenceEquals(icon.Brush, music.Brush), $"File icon: {name} uses the music note icon"));
        }
        foreach (string name in new[] { "song.ogg", "readme.txt" })
            results.Add((!ReferenceEquals(FileIconService.GetIcon(name, false, false).Geometry, music.Geometry), $"File icon: {name} does not use the music note icon"));
        // 形そのものの検査。音符は2つの玉（閉じた楕円）と2本の符尾、2本の連桁で、16×16 の枠に収まる。
        var bounds = music.Geometry.GetRenderBounds(new Pen(Brushes.Black, 1.1) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round });
        results.Add((bounds.Left >= 0 && bounds.Top >= 0 && bounds.Right <= 16 && bounds.Bottom <= 16,
            $"File icon: music note stays inside the 16x16 frame ({bounds.Left:0.##},{bounds.Top:0.##})-({bounds.Right:0.##},{bounds.Bottom:0.##})"));
        var flat = music.Geometry.GetFlattenedPathGeometry();
        var heads = flat.Figures.Where(f => f.IsClosed).Select(f => new PathGeometry([f]).Bounds).ToList();
        results.Add((heads.Count == 2 && heads.All(h => h.Width > h.Height && h.Height >= 2.5) &&
            Math.Abs(heads[0].Width - heads[1].Width) < 0.01 && Math.Abs(heads[0].Height - heads[1].Height) < 0.01 &&
            Math.Abs(heads[0].Bottom - heads[1].Bottom) < 3.5,
            $"File icon: music note has two closed, equal note heads ({string.Join(" / ", heads.Select(h => $"{h.Width:0.##}x{h.Height:0.##}@{h.Left:0.##},{h.Top:0.##}"))})"));
        // 玉の右端に符尾がつながっている（離れていない・玉の中を通らない）。
        var stems = flat.Figures.Where(f => !f.IsClosed).ToList();
        var stemPoints = stems.SelectMany(f => new[] { f.StartPoint }.Concat(f.Segments.OfType<PolyLineSegment>().SelectMany(s => s.Points))).ToList();
        results.Add((stems.Count >= 1 && heads.All(h => stemPoints.Any(p =>
                Math.Abs(p.X - h.Right) < 0.3 && Math.Abs(p.Y - (h.Top + h.Height / 2)) < 0.3)),
            "File icon: music note stems start at the right edge of each note head"));
        results.Add((music.Brush is SolidColorBrush, "File icon: music note uses the IconMusic theme brush"));

        // 一覧と同じ設定で各 DPI に描き、音符が描けて、色がにじみすぎず、アイコンの枠からはみ出さないことを確かめる。
        var sheetRows = new List<BitmapSource>();
        foreach (double scale in Scales)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Black };
            foreach (string name in Names)
            {
                var (geometry, brush) = FileIconService.GetIcon(name, name == "folder", false);
                var path = new System.Windows.Shapes.Path
                {
                    Data = geometry, Stroke = brush, StrokeThickness = 1.1,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                    Fill = Brushes.Transparent, Width = 12, Height = 12, Stretch = Stretch.Uniform, SnapsToDevicePixels = true,
                };
                row.Children.Add(new Border { Width = 20, Height = 20, Padding = new Thickness(4), Child = path });
            }
            VisualTreeHelper.SetRootDpi(row, new DpiScale(scale, scale));
            row.Measure(new Size(double.PositiveInfinity, 20));
            row.Arrange(new Rect(row.DesiredSize));
            row.UpdateLayout();
            int width = (int)Math.Ceiling(row.ActualWidth * scale), height = (int)Math.Ceiling(20 * scale);
            var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(row);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);

            // 最初の音符（song.vgm）の枠内で、緑の線のある画素を数え、外側に色がないことを確かめる。
            int cell = (int)Math.Round(20 * scale), inset = (int)Math.Round(4 * scale) - 1, size = (int)Math.Ceiling(12 * scale) + 2;
            int lit = 0, outside = 0;
            for (int y = 0; y < cell && y < height; y++)
                for (int x = 0; x < cell; x++)
                {
                    int o = (y * width + x) * 4;
                    bool on = pixels[o + 1] > 64;
                    bool inside = x >= inset && x < inset + size && y >= inset && y < inset + size;
                    if (on && inside) lit++;
                    if (on && !inside) outside++;
                }
            results.Add((lit > 12 * scale * 3 && outside == 0, $"File icon: music note renders inside its 12x12 box at {scale:P0} ({lit} lit px, {outside} outside)"));
            sheetRows.Add(Magnify(bitmap, (int)Math.Round(8 / scale)));
        }

        if (outputDirectory == null) return;
        Directory.CreateDirectory(outputDirectory);
        for (int i = 0; i < sheetRows.Count; i++)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(sheetRows[i]));
            using var stream = File.Create(System.IO.Path.Combine(outputDirectory, $"file-icons-{Scales[i] * 100:0}.png"));
            encoder.Save(stream);
        }
    }

    /// <summary>画素を引き伸ばして（にじませずに）拡大する。見本の確認用。</summary>
    private static BitmapSource Magnify(BitmapSource source, int factor)
    {
        var scaled = new TransformedBitmap(source, new ScaleTransform(factor, factor));
        var image = new System.Windows.Controls.Image { Source = scaled, Stretch = Stretch.None };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        image.Measure(new Size(scaled.PixelWidth, scaled.PixelHeight));
        image.Arrange(new Rect(0, 0, scaled.PixelWidth, scaled.PixelHeight));
        var target = new RenderTargetBitmap(scaled.PixelWidth, scaled.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        target.Render(image);
        return target;
    }
}

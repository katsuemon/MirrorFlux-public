using System.Globalization;
using MirrorFlux.Services;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
namespace MirrorFlux.Controls;

/// <summary>
/// テキストビューア右端のミニマップ。文書全体の縮小表示、表示中の範囲、検索結果の印を描き、
/// クリックやドラッグでその位置へ移動させる。
/// </summary>
public sealed class TextMinimap : FrameworkElement
{
    private DrawingGroup? _content;
    private Size _contentSize;
    private double _contentCount;
    public void RefreshContent() { _content = null; InvalidateVisual(); }
    public Func<int>? Count { get; set; }
    public Func<int, string>? ReadLine { get; set; }
    public Func<(double Top, double Span)>? Viewport { get; set; }
    public Action<double>? Navigate { get; set; }
    public IReadOnlyList<double> Markers { get; set; } = [];
    /// <summary>組版した文書（Markdown表示）の縮図。設定している間は、行数・内容・検索の印の代わりにこれを描く。</summary>
    internal MinimapPage? Page { get; private set; }
    internal void SetPage(MinimapPage? page) { Page = page; RefreshContent(); }
    private double MapRows => Page?.Rows ?? Count?.Invoke() ?? 0;
    public TextMinimap() { Width = 100; ClipToBounds = true; Cursor = Cursors.Hand; }
    /// <summary>縮小表示、表示範囲の枠、検索結果の印の順に描く。</summary>
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        // 背景を塗り、1行を3ピクセルとした地図の高さと描く行数を決める。
        dc.DrawRectangle(ThemeBrushes.Get("TextMinimapBackground", this), null, new Rect(RenderSize));
        double count = MapRows;
        if (count <= 0 || ActualHeight <= 0) return;
        var ink = ThemeBrushes.Get("MutedText", this);
        var typeface = new Typeface("Consolas");
        double mapHeight = Math.Min(ActualHeight, count * 3.0);
        int rows = (int)Math.Min(count, Math.Max(1, (int)(ActualHeight / 3)));
        // 縮小表示は重いので、大きさか行数が変わったときだけ作り直す。行が多いときは間引き、各行は110文字までにする。
        if (_content == null || _contentSize != RenderSize || _contentCount != count)
        {
          _content = new DrawingGroup(); _contentSize = RenderSize; _contentCount = count;
          using var content = _content.Open();
          if (Page != null) DrawPage(content, Page, mapHeight, ink, typeface);
          else
          for (int y = 0; y < rows; y++)
          {
            int index = (int)Math.Min(count - 1, Math.Floor(y * count / rows));
            string line = ReadLine?.Invoke(index) ?? "";
            if (line.Length > 110) line = line[..110];
            var text = new FormattedText(line.Replace('\t', ' '), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, 2.4, ink, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            content.DrawText(text, new Point(3, y * 3));
          }
        }
        dc.DrawDrawing(_content);
        // 表示中の範囲を半透明の塗りと枠で示す。枠は最低5ピクセルの高さにする。
        var viewport = Viewport?.Invoke() ?? (0.0, 1.0);
        double top = Math.Clamp(viewport.Item1, 0, 1) * mapHeight;
        double height = Math.Clamp(viewport.Item2 * mapHeight, 5, Math.Max(5, mapHeight));
        var accent = ThemeBrushes.Get("HighlightText", this);
        dc.PushOpacity(0.23); dc.DrawRectangle(accent, null, new Rect(0, Math.Min(top, Math.Max(0, mapHeight - height)), ActualWidth, height)); dc.Pop();
        dc.DrawRectangle(null, new Pen(accent, 1), new Rect(0.5, Math.Min(top, Math.Max(0, mapHeight - height)) + 0.5, Math.Max(0, ActualWidth - 1), Math.Max(0, height - 1)));
        // 検索結果の位置を右端に小さな印で描く。
        if (Page == null) foreach (double position in Markers)
            dc.DrawRectangle(ViewerPalette.Get(this, "SearchBackground"), null, new Rect(Math.Max(0, ActualWidth - 5), Math.Clamp(position, 0, 1) * mapHeight, 4, 2));
    }
    /// <summary>組版した行を実際の位置に描く。地図に収まらない長さなら、3ピクセルの1段に同じ高さの行だけを残して間引く。</summary>
    private void DrawPage(DrawingContext content, MinimapPage page, double mapHeight, Brush ink, Typeface typeface)
    {
        bool packed = page.Rows * 3 > mapHeight;
        var used = new Dictionary<int, double>();
        foreach (var line in page.Lines)
        {
            double y = line.Position * mapHeight;
            if (packed)
            {
                int slot = (int)(y / 3);
                if (used.TryGetValue(slot, out double taken) && Math.Abs(taken - line.Position) > 1e-7) continue;
                used[slot] = line.Position; y = slot * 3;
            }
            var text = new FormattedText(line.Text.Replace('\t', ' '), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, 2.4 * (packed ? 1 : line.Scale), ink, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            content.DrawText(text, new Point(3 + line.Left * 2.4, y));
        }
    }
    /// <summary>マウスの縦位置を地図上の割合に直して移動先として知らせる。</summary>
    private void Seek(MouseEventArgs e) { double height = Math.Min(ActualHeight, Math.Max(1, MapRows) * 3.0); if (height > 0) Navigate?.Invoke(Math.Clamp(e.GetPosition(this).Y / height, 0, 1)); }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { CaptureMouse(); Seek(e); e.Handled = true; }
    protected override void OnMouseMove(MouseEventArgs e) { if (IsMouseCaptured) Seek(e); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { ReleaseMouseCapture(); e.Handled = true; }
}

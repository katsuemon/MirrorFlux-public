using System.Windows;
using System.Windows.Media;
using System.Globalization;

using MirrorFlux.Services;

namespace MirrorFlux.Controls;

/// <summary>
/// サウンドビューアで音源コアや外部機器（NanoDrive など）の名前を短く表示する部品。
/// カウンター類と同じ左端の目印と2行の見出しを使う。
/// </summary>
public sealed class MusicCoreDisplay : FrameworkElement
{
    private string _text = "—";
    public string LabelLine1 { get; set; } = "SOUND";
    public string LabelLine2 { get; set; } = "CORE";
    public FontFamily FontFamily { get; } = new("Consolas, BIZ UDGothic, MS Gothic");
    public double FontSize => 14;
    public string Text { get => _text; set { _text = value ?? "—"; InvalidateVisual(); } }
    public MusicCoreDisplay() { SnapsToDevicePixels = true; Focusable = false; }
    /// <summary>値を書き始められる位置。見出しの2行のうち長いほうの右端から6ピクセル右。</summary>
    internal double ValueStart => 9 + Math.Max(MusicDisplayDrawing.TextWidth(LabelLine1, 8.5), MusicDisplayDrawing.TextWidth(LabelLine2, 8.5)) + 6;
    protected override Size MeasureOverride(Size availableSize) => new(114,19);
    /// <summary>目印と見出しを左に描き、値を右寄せで描く。</summary>
    protected override void OnRender(DrawingContext dc)
    {
        if(ActualWidth<=0 || ActualHeight<=0) return;
        // 左端の目印と2行の見出しを描く。
        var highlight=ThemeBrushes.Get("HighlightText", this);
        var muted=ThemeBrushes.Get("MutedText", this);
        dc.DrawRectangle(highlight,null,new Rect(0,0,4,18.67));
        MusicDisplayDrawing.TextAt(dc,LabelLine1,9,.5,8.5,muted);
        MusicDisplayDrawing.TextAt(dc,LabelLine2,9,9.5,8.5,muted);
        // 値は見出しの文字の6ピクセル右から書ける。見出しの位置は上のカウンター類と揃えたまま、「soundchip」が縮めずに入る幅にする。
        // 入りきらないときは文字を縮め（最小9）、それでも長ければ末尾を省略する。
        double start=ValueStart;
        double available=Math.Max(1,ActualWidth-start);
        var text = FitValue(available, highlight, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        text.MaxTextWidth = available;
        text.MaxLineCount = 1;
        text.Trimming = TextTrimming.CharacterEllipsis;
        // 右寄せ、上下中央に描く。
        dc.DrawText(text,new Point(Math.Max(start,ActualWidth-text.WidthIncludingTrailingWhitespace),
            Math.Max(0,(ActualHeight-text.Height)/2)));
    }

    /// <summary>値の文字を、幅に入る大きさ（14から最小9まで）で作る。最小でも入らないときは、はみ出したまま返す。</summary>
    internal FormattedText FitValue(double available, Brush brush, double pixelsPerDip)
    {
        var typeface = new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        FormattedText Create(double size) => new(_text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, size, brush, pixelsPerDip);
        double fontSize = FontSize;
        var text = Create(fontSize);
        if (text.WidthIncludingTrailingWhitespace <= available || available <= 10) return text;
        // 比例で縮めても、文字幅の丸めでわずかにはみ出すことがある。入るまで0.25ずつ縮める。
        fontSize = Math.Max(9.0, fontSize * (available / text.WidthIncludingTrailingWhitespace));
        text = Create(fontSize);
        while (text.WidthIncludingTrailingWhitespace > available && fontSize > 9.0)
        {
            fontSize = Math.Max(9.0, fontSize - 0.25);
            text = Create(fontSize);
        }
        return text;
    }
}

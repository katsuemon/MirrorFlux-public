using System.IO;
using System.Windows;
using System.Windows.Controls;
using MirrorFlux.Controls;
using MirrorFlux.Services.Music;

internal static class FmCoreDisplayRegression
{
    internal static void Run()
    {
        Exception? failure = null;
        var thread = new Thread(() => {
            try {
                var viewer = new MusicPlayerControl(MirrorFlux.Services.Music.MusicPlaybackService.Instance, bindings: MirrorFlux.Input.ViewerFunctionBindings.CreateDefaults());
                foreach (var (core, device) in new[]{("ymfm","—"),("—","ND6 ND8"),("ymfm + mf_chips","ND6 ND7 ND8"),("soundchip","ND6 ND7 ND8"),("—","—")}) {
                    viewer.RenderSnapshot(new MusicPlaybackSnapshot { SoundCoreName = core, ExtDeviceName = device,
                        SoundSourceDisplay = "YM2151 + OKIM6258 + SegaPCM + K054539 + YM2612 + SN76489 + YM2203 + YM2608" });
                    viewer.Measure(new Size(1100,720)); viewer.Arrange(new Rect(0,0,1100,720)); viewer.UpdateLayout();
                    var label=(MusicCoreDisplay)viewer.FindName("SoundCoreText");
                    var loop=(FrameworkElement)viewer.FindName("LoopCountSevenSegment");
                    var gd3=(MarqueeTextBlock)viewer.FindName("Gd3TrackTitleText");
                    if(label.FontSize!=gd3.FontSize || label.FontFamily.Source!=gd3.FontFamily.Source)
                        throw new Exception("SOUND CORE typography must match GD3 content");
                    var labelTop=label.TranslatePoint(new Point(0,0),viewer);
                    var loopBottom=loop.TranslatePoint(new Point(0,loop.ActualHeight),viewer);
                    if(label.Text!=core || labelTop.Y<loopBottom.Y || label.ActualWidth<=0)
                        throw new Exception("SOUND CORE label must follow the loop counter without overlap");
                    // 見出しはSOUND CORE。見出しの位置と欄の幅は上のLOOP COUNTSと同じ。
                    // 値は見出しの文字のすぐ右から書けるので、「soundchip」が縮めずに入る（以前の固定の49からでは入らなかった）。
                    var loopLeft=loop.TranslatePoint(new Point(0,0),viewer);
                    var soundchip=new System.Windows.Media.FormattedText("soundchip",System.Globalization.CultureInfo.InvariantCulture,FlowDirection.LeftToRight,
                        new System.Windows.Media.Typeface(label.FontFamily,FontStyles.Normal,FontWeights.Normal,FontStretches.Normal),label.FontSize,
                        System.Windows.Media.Brushes.White,1.0);
                    if(label.LabelLine1!="SOUND" || label.LabelLine2!="CORE" || Math.Abs(labelTop.X-loopLeft.X)>0.5 ||
                        Math.Abs(label.ActualWidth-loop.ActualWidth)>0.5 ||
                        soundchip.WidthIncludingTrailingWhitespace>label.ActualWidth-label.ValueStart || label.ValueStart<=30)
                        throw new Exception($"SOUND CORE heading must align with LOOP COUNTS and fit 'soundchip' (left {labelTop.X} vs {loopLeft.X}, width {label.ActualWidth}, value start {label.ValueStart})");
                    // 目で確かめるため、欄のまわりを DPI ごとに一時フォルダーへ画像で書き出す（「soundchip」の場合だけ）。
                    if (core == "soundchip")
                        foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
                        {
                            var area = new Rect(labelTop.X - 340, labelTop.Y - 30, label.ActualWidth + 350, 80);
                            var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(1100 * scale), (int)Math.Ceiling(720 * scale),
                                96 * scale, 96 * scale, System.Windows.Media.PixelFormats.Pbgra32);
                            image.Render(viewer);
                            var crop = new System.Windows.Media.Imaging.CroppedBitmap(image, new Int32Rect((int)(area.X * scale), (int)(area.Y * scale), (int)(area.Width * scale), (int)(area.Height * scale)));
                            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(crop));
                            using var file = File.Create(Path.Combine(Path.GetTempPath(), $"mf-sound-core-{scale * 100:0}.png")); encoder.Save(file);
                        }
                    // EXT DEVICE欄はSOUND COREの1段下に常に置き、CONTROLLERの見出しと重ならない。
                    var ext=(MusicCoreDisplay)viewer.FindName("ExtDeviceText");
                    var controller=(FrameworkElement)viewer.FindName("ControllerGraphicsText");
                    var extTop=ext.TranslatePoint(new Point(0,0),viewer);
                    var extBottom=ext.TranslatePoint(new Point(0,ext.ActualHeight),viewer);
                    var labelBottom=label.TranslatePoint(new Point(0,label.ActualHeight),viewer);
                    var controllerTop=controller.TranslatePoint(new Point(0,0),viewer);
                    if(ext.Text!=device || ext.LabelLine1!="EXT" || ext.LabelLine2!="DEVICE" || ext.Visibility!=Visibility.Visible ||
                        Math.Abs(ext.ActualWidth-loop.ActualWidth)>0.5 || Math.Abs(extTop.Y-labelTop.Y-27)>0.5 ||
                        extTop.Y<labelBottom.Y || extBottom.Y>controllerTop.Y)
                        throw new Exception("EXT DEVICE row must sit one row below SOUND CORE without overlapping CONTROLLER");
                    // 左の曲情報（ファイルの種類・音源）の行が、右の欄と横に重ならない。
                    foreach(var name in new[]{"Gd3FileTypeRow","Gd3SoundSourceRow"})
                    {
                        var row=(FrameworkElement)viewer.FindName(name);
                        double right=row.TranslatePoint(new Point(row.ActualWidth,0),viewer).X;
                        if(right>labelTop.X-1 || right>extTop.X-1)
                            throw new Exception($"{name} must stop left of SOUND CORE and EXT DEVICE (right {right} vs {labelTop.X}, {extTop.X})");
                    }
                    // 縮めた値が、丸めによるはみ出しで省略されずに欄に入る。
                    foreach(var field in new[]{label,ext})
                        foreach(double ppd in new[]{1.0,1.25,1.5,1.75,2.0})
                        {
                            double available=field.ActualWidth-field.ValueStart;
                            double needed=field.FitValue(available,System.Windows.Media.Brushes.White,ppd).WidthIncludingTrailingWhitespace;
                            if(needed>available)
                                throw new Exception($"'{field.Text}' must fit without trimming at {ppd*96} DPI (needs {needed}, has {available})");
                        }
                }
            } catch(Exception e) { failure=e; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if(failure!=null) throw failure;
        Console.WriteLine("PASS SOUND CORE heading aligns with LOOP COUNTS and the value fits soundchip");
        Console.WriteLine("PASS SOUND CORE and EXT DEVICE values fit untrimmed and the song rows stop before them");
        Console.WriteLine("PASS EXT DEVICE row stays below SOUND CORE and above CONTROLLER");
    }
}

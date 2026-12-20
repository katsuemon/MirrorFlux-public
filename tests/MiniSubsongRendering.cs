using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MirrorFlux.Controls;
using MirrorFlux.Services.Music;
internal static class MiniSubsongRendering
{
    /// <summary>
    /// VGM と HES/NSF（2桁・3桁の曲番号）、再生中と一時停止中で、上段の時間表示と
    /// 一時停止・停止・拡大ボタンの座標が変わらないこと、曲番号の7セグが時間と同じ高さに並ぶことを確かめる。
    /// </summary>
    private static void VerifyHeaderAlignment()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
          try
          {
            foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
            {
                string? reference = null;
                foreach (var (format, count) in new[] { ("VGM", 1), ("HES", 12), ("NSF", 12), ("HES", 256) })
                foreach (bool paused in new[] { false, true })
                {
                    var player = new RecordingMusicPlayer { Snapshot = new() { FormatName = format, IsPlaying = true, IsPaused = paused, TrackCount = count, CurrentTime = TimeSpan.FromSeconds(54), TotalTime = TimeSpan.FromSeconds(156) } };
                    var mini = new MiniPlayerControl(player);
                    VisualTreeHelper.SetRootDpi(mini, new DpiScale(scale, scale)); mini.RenderSnapshot(player.Snapshot);
                    mini.Measure(new Size(323, 120)); mini.Arrange(new Rect(0, 0, 323, 120)); mini.UpdateLayout();
                    Point At(string name) => ((FrameworkElement)mini.FindName(name)).TranslatePoint(new Point(), mini);
                    string layout = string.Join(" ", new[] { "SevenSegmentTime", "PauseButton", "StopButton", "ExpandButton" }.Select(name => $"{name}=({At(name).X:0.##},{At(name).Y:0.##})"));
                    reference ??= layout;
                    if (layout != reference) throw new Exception($"Mini header moved for {format} {count} paused={paused} at {scale}: {layout} / VGM {reference}");
                    var expand = (FrameworkElement)mini.FindName("ExpandButton");
                    var title = (FrameworkElement)mini.FindName("TitleText");
                    var keyboard = (FrameworkElement)mini.FindName("KeyboardDisplay");
                    double keyboardRight = At("KeyboardDisplay").X + keyboard.ActualWidth;
                    if (At("ExpandButton").X + expand.ActualWidth > keyboardRight + .5) throw new Exception($"Expand button is clipped for {format} {count} at {scale}");
                    if (Math.Abs(At("TitleText").X + title.ActualWidth - keyboardRight) > .5) throw new Exception($"Title right edge does not match the keyboard for {format} {count} at {scale}");
                    var time = (MusicSevenSegmentDisplay)mini.FindName("SevenSegmentTime");
                    string expectedTime = count > 1 ? "00:54" : "00:54 / 02:36";
                    if (time.Text != expectedTime) throw new Exception($"Mini time text for {format} {count}: {time.Text}");
                    if (count > 1)
                    {
                        var digits = (FrameworkElement)mini.FindName("SubsongText");
                        double timeRight = At("SevenSegmentTime").X + time.ActualWidth;
                        if (Math.Abs(At("SubsongText").Y - At("SevenSegmentTime").Y) > .01 || At("SubsongText").X < timeRight - .5 || At("SubsongText").X + digits.ActualWidth > At("PreviousTrackButton").X + .5)
                            throw new Exception($"Subsong digits are not between time and track buttons for {format} {count} at {scale}: time right={timeRight}, digits={At("SubsongText")}, prev={At("PreviousTrackButton")}");
                    }
                }
            }
            Console.WriteLine("PASS mini header: time and pause/stop/expand buttons stay put across VGM/HES/NSF at 100/125/150/200 percent");
          }
          catch (Exception ex) { failure = ex; }
        }); thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join(); if (failure != null) throw failure;
    }
    public static void Run()
    {
        VerifyHeaderAlignment();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var player = new RecordingMusicPlayer { Snapshot = new() { FormatName = "HES", IsPlaying = true, TrackIndex = 255, TrackCount = 256, CurrentTime = TimeSpan.FromSeconds(754), TotalTime = TimeSpan.FromSeconds(2756) } };
                var mini = new MiniPlayerControl(player);
                var bindings = new MirrorFlux.Input.KeyBindingService();
                bindings.ApplyBindings(MirrorFlux.Input.SoundBarCommands.CreateDefaults());
                bool DispatchShortcut(Key key, ModifierKeys modifiers, bool repeat) =>
                    bindings.TryResolve(key, modifiers, out var command) && mini.ExecuteCommand(command.Command, repeat);
                const ModifierKeys ctrl = ModifierKeys.Control;
                if (DispatchShortcut(Key.Space, ModifierKeys.None, false) || DispatchShortcut(Key.P, ModifierKeys.None, false))
                    throw new Exception("Plain filer keys were intercepted");
                DispatchShortcut(Key.P, ctrl, false);
                DispatchShortcut(Key.P, ctrl, true);
                if (!player.IsPaused) throw new Exception("Holding pause should toggle only once");
                DispatchShortcut(Key.P, ctrl, false);
                DispatchShortcut(Key.Right, ctrl | ModifierKeys.Shift, false);
                if (player.Snapshot.CurrentTime.TotalSeconds != 759) throw new Exception("Five-second seek failed");
                DispatchShortcut(Key.Left, ctrl | ModifierKeys.Shift, false);
                if (player.Snapshot.CurrentTime.TotalSeconds != 754) throw new Exception("Backward seek failed");
                DispatchShortcut(Key.Right, ctrl, false);
                if (player.Snapshot.TrackIndex != 0) throw new Exception("Next subsong should wrap");
                DispatchShortcut(Key.Left, ctrl, false);
                if (player.Snapshot.TrackIndex != 255) throw new Exception("Previous subsong should wrap");
                int expanded = 0;
                mini.ExpandRequested += () => expanded++;
                DispatchShortcut(Key.M, ctrl, false);
                DispatchShortcut(Key.S, ctrl, false);
                if (expanded != 1 || player.IsPlaying || DispatchShortcut(Key.P, ctrl, false))
                    throw new Exception("Expand, stop or inactive shortcut handling failed");
                player.Snapshot = player.Snapshot with { IsPlaying = true, CurrentTime = TimeSpan.FromSeconds(754) };
                foreach (double scale in new[] { 1.0, 1.25 })
                {
                    player.Snapshot = player.Snapshot with { TrackIndex = 255 };
                    VisualTreeHelper.SetRootDpi(mini, new DpiScale(scale, scale)); mini.RenderSnapshot(player.Snapshot);
                    mini.Measure(new Size(323, 120)); mini.Arrange(new Rect(0, 0, 323, 120)); mini.UpdateLayout();
                    var digits = (MusicSevenSegmentDisplay)mini.FindName("SubsongText");
                    var time = (FrameworkElement)mini.FindName("SevenSegmentTime");
                    var trackButtons = (FrameworkElement)mini.FindName("TrackButtonsPanel");
                    var pause = (FrameworkElement)mini.FindName("PauseButton");
                    double edge = time.TranslatePoint(new Point(time.ActualWidth, 0), mini).X;
                    double digitsLeft = digits.TranslatePoint(new Point(), mini).X;
                    if (digits.Text != "100/100" || digits.DigitHeight != ((MusicSevenSegmentDisplay)time).DigitHeight || digits.DigitWidth != ((MusicSevenSegmentDisplay)time).DigitWidth || edge > digitsLeft + .5 || digits.ActualWidth < 60.5) throw new Exception($"Subsong digits collide with time or shrink: text={digits.Text}, edge={edge}, digits={digitsLeft}, h={digits.DigitHeight}/{((MusicSevenSegmentDisplay)time).DigitHeight}, w={digits.DigitWidth}/{((MusicSevenSegmentDisplay)time).DigitWidth}");
                    double timeX = time.TranslatePoint(new Point(), mini).X;
                    double digitsX = digits.TranslatePoint(new Point(), mini).X;
                    if (trackButtons.Visibility != Visibility.Visible || Math.Abs(trackButtons.TranslatePoint(new Point(trackButtons.ActualWidth, 0), mini).X - pause.TranslatePoint(new Point(), mini).X) > .5) throw new Exception("Track buttons are not attached to the right controls");
                    var next = (Button)mini.FindName("NextTrackButton"); next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (digits.Text != "001/100") throw new Exception($"Seven-segment song selection does not wrap: {digits.Text}");
                    player.Snapshot = player.Snapshot with { IsPaused = true };
                    mini.RenderSnapshot(player.Snapshot); mini.Measure(new Size(323, 120)); mini.Arrange(new Rect(0, 0, 323, 120)); mini.UpdateLayout();
                    if (Math.Abs(time.TranslatePoint(new Point(), mini).X - timeX) > .5 || Math.Abs(digits.TranslatePoint(new Point(), mini).X - digitsX) > .5) throw new Exception("Pause shifts the mini header layout");
                    mini.RenderSnapshot(player.Snapshot with { TrackIndex = 255 });
                    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(323 * scale), (int)Math.Ceiling(120 * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32); bitmap.Render(mini);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var output = File.Create(Path.Combine(Environment.CurrentDirectory, ".dotnet", $"mini-subsong-{(int)(96*scale)}.png")); encoder.Save(output);
                }
                Console.WriteLine("PASS HES/NSF 3-digit seven-segment subsongs: selection and non-overlap at 100/125 percent");
            }
            catch (Exception ex) { failure = ex; }
        }); thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join(); if (failure != null) throw failure;
    }
    private sealed class RecordingMusicPlayer : IMusicPlaybackService
    {
        public int VolumePercent { get; set; } = 50;
        public int PlayCalls { get; private set; }
        public int SelectedTrack { get; private set; } = -1;
        public MusicPlaybackSnapshot Snapshot { get; set; } = new() { IsPlaying = true };
        public string? CurrentFilePath => null;
        public bool IsPlaying => Snapshot.IsPlaying;
        public bool IsPaused => Snapshot.IsPaused;
        public event Action? PlaybackStarted { add { } remove { } }
        public event Action? PlaybackStopped { add { } remove { } }
        public event Action? PlaybackPaused { add { } remove { } }
        public event Action? PlaybackResumed { add { } remove { } }
        public bool CanPlay(string filePath) => true;
        public bool Play(string filePath) { PlayCalls++; return true; }
        public bool SelectTrack(int index)
        {
            if (index < 0 || index >= Snapshot.TrackCount) return false;
            SelectedTrack = index;
            Snapshot = Snapshot with { TrackIndex = index, CurrentTime = TimeSpan.Zero };
            return true;
        }
        public void TogglePause() => Snapshot = Snapshot with { IsPaused = !Snapshot.IsPaused };
        public void Stop() => Snapshot = Snapshot with { IsPlaying = false };
        public bool Seek(TimeSpan position) { Snapshot = Snapshot with { CurrentTime = position }; return true; }
        public MusicPlaybackSnapshot GetSnapshot() => Snapshot;
    }
}

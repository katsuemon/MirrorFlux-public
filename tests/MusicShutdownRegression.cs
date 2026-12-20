using System.IO;
using MirrorFlux.Services.Music;

/// <summary>
/// アプリ終了時の再生停止を確かめる。鳴っている・一時停止中のエンジンを必ず止め、ほかのエンジンの後始末が例外を出しても
/// 残さないこと、終了後に曲送りのタイマーなどから再生を頼まれても鳴らさず例外も出さないこと、
/// 終了の配線（メインウィンドウを閉じたらアプリを終える・閉じた時点で再生を止める）が残っていることを確かめる。
/// </summary>
internal static class MusicShutdownRegression
{
    public static void Run(string repositoryRoot, Action<bool, string> check)
    {
        var deviceCount = AudioOutput.DeviceCount;
        AudioOutput.DeviceCount = () => 1;
        try { RunCore(repositoryRoot, check); }
        finally { AudioOutput.DeviceCount = deviceCount; }
    }

    private static void RunCore(string repositoryRoot, Action<bool, string> check)
    {
        // 登録順で前にあるエンジンの後始末が例外を出しても、後ろで鳴っているエンジンを止める。
        var failing = new ShutdownBackend(".fail-a") { ThrowOnDispose = true };
        var playing = new ShutdownBackend(".play-b");
        var service = new MusicPlaybackService([failing, playing]);
        check(service.Play("song.play-b") && playing.IsPlaying, "Music shutdown: test track starts");
        service.Dispose();
        check(!playing.IsPlaying && playing.Disposed && failing.DisposeCalls == 1,
            "Music shutdown: the playing engine stops even if another engine fails to close");

        // 一時停止中の曲も止める。
        var paused = new ShutdownBackend(".pause");
        service = new MusicPlaybackService([paused]);
        service.Play("song.pause");
        service.TogglePause();
        service.Dispose();
        check(!paused.IsPlaying && !paused.IsPaused && paused.StopCalls >= 1, "Music shutdown: a paused track is stopped too");

        // 鳴っているエンジンの停止が例外を出しても、後始末は続ける。
        var throwingStop = new ShutdownBackend(".stop-fail") { ThrowOnStop = true };
        var other = new ShutdownBackend(".other");
        service = new MusicPlaybackService([throwingStop, other]);
        service.Play("song.stop-fail");
        Exception? error = null;
        try { service.Dispose(); } catch (Exception ex) { error = ex; }
        check(error == null && other.Disposed, "Music shutdown: a failing stop does not abort the shutdown");

        // 終了後に曲送り（サウンドビューアの全曲再生・リピート）から再生を頼まれても鳴らさず、例外も出さない。
        var late = new ShutdownBackend(".late");
        service = new MusicPlaybackService([late]);
        service.Dispose();
        bool started = true;
        error = null;
        try { started = service.Play("next.late"); } catch (Exception ex) { error = ex; }
        check(error == null && !started && late.PlayCalls == 0 && service.LastError != null && service.IsDisposed,
            "Music shutdown: playback requested after shutdown is refused without an exception");
        service.Dispose();
        check(late.DisposeCalls == 1, "Music shutdown: a second shutdown does nothing");

        // 終了の配線。メインウィンドウを閉じたら（ほかのウィンドウが残っていても）アプリを終え、閉じた時点で再生を止める。
        string appXaml = File.ReadAllText(Path.Combine(repositoryRoot, "App.xaml"));
        string appCode = File.ReadAllText(Path.Combine(repositoryRoot, "App.xaml.cs"));
        string mainWindow = File.ReadAllText(Path.Combine(repositoryRoot, "Views", "MainWindow.xaml.cs"));
        check(appXaml.Contains("ShutdownMode=\"OnMainWindowClose\""), "Music shutdown: the app exits when the main window closes");
        int closed = mainWindow.IndexOf("private void Window_Closed", StringComparison.Ordinal);
        int stop = closed < 0 ? -1 : mainWindow.IndexOf("StopPlaybackForExit();", closed, StringComparison.Ordinal);
        int save = closed < 0 ? -1 : mainWindow.IndexOf("SaveSettings(", closed, StringComparison.Ordinal);
        check(stop > 0 && save > stop, "Music shutdown: the main window stops playback before saving settings");
        check(appCode.Contains("MusicPlaybackService.Instance.Dispose()") && appCode.Contains("CleanupTempFiles"),
            "Music shutdown: App.Exit still stops playback and cleans temporary files");
    }

    private sealed class ShutdownBackend(string extension) : IMusicPlaybackBackend
    {
        public bool ThrowOnDispose { get; init; }
        public bool ThrowOnStop { get; init; }
        public int PlayCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public bool Disposed => DisposeCalls > 0;
        public string FormatName => extension;
        public IReadOnlyCollection<string> SupportedExtensions { get; } = [extension];
        public string? CurrentFilePath { get; private set; }
        public bool IsPlaying { get; private set; }
        public bool IsPaused { get; private set; }
        public event Action? PlaybackStarted;
        public event Action? PlaybackStopped;
        public event Action? PlaybackPaused;
        public event Action? PlaybackResumed;
        public void SetOutputGain(float gain) { }
        public bool Play(string path) { PlayCalls++; CurrentFilePath = path; IsPlaying = true; IsPaused = false; PlaybackStarted?.Invoke(); return true; }
        public void Stop()
        {
            StopCalls++;
            IsPlaying = false; IsPaused = false; CurrentFilePath = null;
            PlaybackStopped?.Invoke();
            if (ThrowOnStop) throw new InvalidOperationException("stop failed");
        }
        public void TogglePause()
        {
            IsPaused = !IsPaused;
            if (IsPaused) PlaybackPaused?.Invoke(); else PlaybackResumed?.Invoke();
        }
        public MusicPlaybackSnapshot GetSnapshot() => new() { FormatName = extension, IsPlaying = IsPlaying, IsPaused = IsPaused };
        public void Dispose()
        {
            DisposeCalls++;
            if (ThrowOnDispose) throw new InvalidOperationException("dispose failed");
            Stop();
        }
    }
}

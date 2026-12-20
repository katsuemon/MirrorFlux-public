using System.IO;
using System.Reflection;
using System.Windows.Threading;
using MirrorFlux.Controls;
using MirrorFlux.Services;
using MirrorFlux.ViewModels;

/// <summary>
/// スリープ対策を確かめる。長い処理の間は自動スリープを止めること、フォルダー監視がエラーや復帰で作り直されること、
/// 動画がスリープ前に一時停止されること。
/// </summary>
internal static class SleepResilienceRegression
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        // 自動スリープの抑止は呼び出しを数え、すべて外れたら解除する。
        using (var outer = KeepAwake.Acquire("test outer"))
        {
            using (KeepAwake.Acquire("test inner")) check(KeepAwake.IsActive, "Keep-awake is active while held");
            check(KeepAwake.IsActive, "Keep-awake stays active until every holder releases");
        }
        check(!KeepAwake.IsActive, "Keep-awake is released after the last holder");

        // ファイル操作・外部実行の順番待ちの間だけ抑止する。
        string ini = Path.Combine(root, "sleep.ini");
        File.WriteAllText(ini, "[keys.file]\n");
        var vm = new MainViewModel(new SettingsStore(ini));
        bool activeInside = false;
        await vm.RunFileOperationAsync(() => { activeInside = KeepAwake.IsActive; return Task.CompletedTask; });
        check(activeInside && !KeepAwake.IsActive, "File operations keep the PC awake only while running");

        // フォルダー監視：エラーのあとと復帰（Restart）で監視を作り直す。動画：スリープ前に再生予約を取り消す。
        string folder = Directory.CreateDirectory(Path.Combine(root, "sleep watch")).FullName;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var pane = new FilePaneViewModel("左");
                pane.LoadAsync(folder).GetAwaiter().GetResult();
                using var monitor = new PaneDirectoryMonitor(pane, Dispatcher.CurrentDispatcher);
                var first = monitor.Watcher;
                check(first is { EnableRaisingEvents: true }, "Folder watcher starts for a real folder");
                typeof(FileSystemWatcher).GetMethod("OnError", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(first, [new ErrorEventArgs(new IOException("simulated network loss"))]);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                var second = monitor.Watcher;
                check(second != null && !ReferenceEquals(first, second) && second.EnableRaisingEvents, "A watcher error rebuilds the folder watcher");
                monitor.Restart();
                check(monitor.Watcher != null && !ReferenceEquals(second, monitor.Watcher) && monitor.Watcher.EnableRaisingEvents, "Resume rebuilds the folder watcher");

                // 読み込み中（開けたら再生する予約がある状態）でスリープに入った場合。
                string clip = Path.Combine(folder, "pending.mp4");
                File.WriteAllBytes(clip, new byte[64]);
                var video = new VideoViewerControl([], 50);
                check(!video.PauseForSuspend(), "A closed video viewer has nothing to pause");
                check(video.Load(clip), "Video viewer starts loading the clip");
                bool paused = video.PauseForSuspend();
                bool stillPending = (bool)typeof(VideoViewerControl).GetField("_playWhenOpened", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(video)!;
                check(paused && !stillPending && !video.IsPlaying && !video.PauseForSuspend(), "Sleep cancels pending video playback once and leaves it paused");
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure != null) throw failure;
    }
}

using System.IO;
using MirrorFlux.Services.Vgm;

namespace MirrorFlux.Services.Music;

/// <summary>
/// いま使っている再生エンジンを持つ。
/// サウンドバーとサウンドビューアは同じ再生を途切れさせずに共有する。
/// </summary>
public sealed class MusicPlaybackService : IMusicPlaybackService, IDisposable
{
    private static readonly Lazy<MusicPlaybackService> Shared = new(() => new([new VgmPlaybackBackend(), new GmePlaybackBackend(), new MdxPlaybackBackend(), new AudioFilePlaybackBackend()], new SettingsStore().Load().Settings.MasterVolumePercent));
    public static MusicPlaybackService Instance => Shared.Value;
    private readonly List<IMusicPlaybackBackend> _backends = [];
    private IMusicPlaybackBackend? _active;
    private bool _disposed;
    private float _masterGain;
    private float _fadeGain = 1f;
    public int VolumePercent
    {
        get => (int)MathF.Round(_masterGain * 100);
        set
        {
            _masterGain = Math.Clamp(value, 0, 100) / 100f;
            _active?.SetOutputGain(_masterGain * _fadeGain);
        }
    }
    public MusicPlaybackService(IEnumerable<IMusicPlaybackBackend> backends, int masterVolumePercent = 50)
    {
        _masterGain = Math.Clamp(masterVolumePercent, 0, 100) / 100f;
        foreach (var backend in backends) RegisterBackend(backend);
    }

    public string? CurrentFilePath => _active?.CurrentFilePath;
    public bool IsPlaying => _active?.IsPlaying ?? false;
    public bool IsPaused => _active?.IsPaused ?? false;
    public bool CanSeek => _active?.CanSeek ?? false;
    public event Action? PlaybackStarted;
    public event Action? PlaybackStopped;
    public event Action? PlaybackPaused;
    public event Action? PlaybackResumed;

    /// <summary>
    /// 再生エンジンを登録する。
    /// 同じ拡張子を扱うエンジンは重ねて登録できない。
    /// </summary>
    public void RegisterBackend(IMusicPlaybackBackend backend)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(backend);
        if (_backends.Any(b => b.SupportedExtensions.Intersect(backend.SupportedExtensions, StringComparer.OrdinalIgnoreCase).Any()))
            throw new ArgumentException("A decoder is already registered for this extension.", nameof(backend));
        _backends.Add(backend);
        // 再生中のエンジンからの通知だけを外へ伝える。
        backend.PlaybackStarted += () => { if (ReferenceEquals(_active, backend)) PlaybackStarted?.Invoke(); };
        backend.PlaybackStopped += () => { if (ReferenceEquals(_active, backend)) PlaybackStopped?.Invoke(); };
        backend.PlaybackPaused += () => { if (ReferenceEquals(_active, backend)) PlaybackPaused?.Invoke(); };
        backend.PlaybackResumed += () => { if (ReferenceEquals(_active, backend)) PlaybackResumed?.Invoke(); };
    }

    private IMusicPlaybackBackend? FindBackend(string path) => _backends.FirstOrDefault(b =>
        b.SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase));
    public bool CanPlay(string filePath) => !_disposed && FindBackend(filePath) != null;
    public bool CanOpenFullViewer(string filePath) => !_disposed && FindBackend(filePath) is { SupportsFullViewer: true };
    /// <summary>
    /// 直前の Play が失敗した理由（例:「音声出力デバイスがありません」）。
    /// 成功時・理由不明なら null。
    /// </summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// 拡張子に合うエンジンで再生を始める。
    /// 別のエンジンが鳴っていれば止めてから切り替える。
    /// </summary>
    public bool Play(string filePath)
    {
        // 終了処理で閉じた後は鳴らさない。終了確認や保存エラーの表示中に動く曲送りのタイマーなどから呼ばれても、
        // 例外で異常終了させず、再生しなかったことだけを返す。
        if (_disposed)
        {
            LastError = "アプリケーションの終了中のため再生しません";
            return false;
        }
        LastError = null;
        var backend = FindBackend(filePath);
        if (backend == null) return false;
        // 実機出力を持たない形式は、音声出力デバイスがなければ開く前に断る。
        if (!backend.CanPlayWithoutAudioDevice && !AudioOutput.HasDevice)
        {
            LastError = AudioOutput.NoDeviceMessage;
            return false;
        }
        // エンジンを切り替え、全体音量を設定して再生する。失敗したら理由を残す。
        if (!ReferenceEquals(_active, backend)) _active?.Stop();
        _active = backend;
        _fadeGain = 1f;
        backend.SetOutputGain(_masterGain);
        bool started = backend.Play(filePath);
        if (!started)
            LastError = backend.LastError ?? (!backend.CanPlayWithoutAudioDevice && !AudioOutput.HasDevice ? AudioOutput.NoDeviceMessage : null);
        return started;
    }
    public void SetFadeGain(float gain)
    {
        _fadeGain = Math.Clamp(gain, 0f, 1f);
        _active?.SetOutputGain(_masterGain * _fadeGain);
    }
    public void TogglePause() => _active?.TogglePause();
    public bool SetChannelMuted(MusicChannelSnapshot channel, bool muted) => _active?.SetChannelMuted(channel, muted) ?? false;
    /// <summary>
    /// トラックを切り替える。
    /// フェード中だった音量は元に戻す。
    /// </summary>
    public bool SelectTrack(int index)
    {
        _fadeGain = 1f;
        _active?.SetOutputGain(_masterGain);
        return _active?.SelectTrack(index) ?? false;
    }
    public bool Seek(TimeSpan position) => _active?.Seek(position) ?? false;
    public void Stop() => _active?.Stop();
    public MusicPlaybackSnapshot GetSnapshot() => _active?.GetSnapshot() ?? new();
    /// <summary>
    /// 終了時に呼ぶ。以後は再生を始めない。鳴っているエンジンを最初に止め、残りのエンジンも1つずつ閉じる。
    /// 1つのエンジンの後始末が例外を出しても、ほかのエンジン（鳴っているものを含む）を閉じずに残さない。
    /// 以前は登録順に閉じるだけで、前のエンジンが例外を出すと後ろのエンジンが鳴ったまま残ることがあった。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var active = _active;
        if (active != null) CloseQuietly(active.Stop);
        foreach (var backend in _backends) CloseQuietly(backend.Dispose);
        _active = null;
    }

    /// <summary>後始末を1つ実行し、例外は記録だけして続ける。</summary>
    private static void CloseQuietly(Action close)
    {
        try { close(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Music] shutdown: {ex}"); }
    }

    /// <summary>終了処理で閉じたか。</summary>
    public bool IsDisposed => _disposed;
}

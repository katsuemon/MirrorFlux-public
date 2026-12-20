using System.Runtime.InteropServices;

namespace MirrorFlux.Services;

/// <summary>
/// 長い処理の間だけ、Windows が操作のないことを理由に自動でスリープへ入らないようにする（電源要求 PowerRequestSystemRequired）。
/// ふたを閉じる・手動でスリープするなどの操作は妨げない。呼び出しを数え、すべて終わったら要求を外す。
/// 要求はハンドルに結び付くので、呼び出したスレッドと外すスレッドが違ってもよい。
/// </summary>
public static class KeepAwake
{
    private const int PowerRequestSystemRequired = 1;
    private const uint PowerRequestContextVersion = 0;
    private const uint PowerRequestContextSimpleString = 0x1;
    private static readonly object Sync = new();
    private static IntPtr _request;
    private static int _count;

    /// <summary>今、自動スリープを止めているか（テスト用）。</summary>
    internal static bool IsActive { get { lock (Sync) return _count > 0; } }

    /// <summary>自動スリープを止める。返したオブジェクトを Dispose すると、この分の要求を外す。</summary>
    public static IDisposable Acquire(string reason)
    {
        lock (Sync)
        {
            if (_count++ == 0)
            {
                try
                {
                    if (_request == IntPtr.Zero || _request == new IntPtr(-1))
                    {
                        var context = new ReasonContext { Version = PowerRequestContextVersion, Flags = PowerRequestContextSimpleString, SimpleReasonString = reason };
                        _request = PowerCreateRequest(ref context);
                    }
                    if (_request != IntPtr.Zero && _request != new IntPtr(-1)) PowerSetRequest(_request, PowerRequestSystemRequired);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
            }
        }
        return new Release();
    }

    private sealed class Release : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            lock (Sync)
            {
                if (--_count > 0 || _request == IntPtr.Zero || _request == new IntPtr(-1)) return;
                try { PowerClearRequest(_request, PowerRequestSystemRequired); }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string SimpleReasonString;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(IntPtr handle, int requestType);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(IntPtr handle, int requestType);
}

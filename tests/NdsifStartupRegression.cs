using System.Text;
using MirrorFlux.Services.Hardware;

namespace MirrorFlux.Tests;
internal static class NdsifStartupRegression
{
    internal static void Run(Action<bool, string> check)
    {
        ushort tx = 10;
        using var cold = new Port(3);
        string? name = NdsifStartupProbe.ReadName(cold, ref tx, true, 10);
        check(name == "NanoDrive 8" && cold.Requests == 3 && tx == 13, "Cold USB startup retries lost GET_INFO on same open port");
        check(cold.Commands.All(c => c == 2) && cold.IsOpen, "Startup probing never resets board or closes port");
        using var warm = new Port(1); tx = 20;
        check(NdsifStartupProbe.ReadName(warm, ref tx, true, 10) == "NanoDrive 8" && warm.Requests == 1, "Ready board does not incur retry delay");
        using var silent = new Port(99); tx = 30;
        check(NdsifStartupProbe.ReadName(silent, ref tx, true, 10) == null && silent.Requests == 3, "Silent USB probe has bounded retries");
        using var other = new Port(99); tx = 40;
        check(NdsifStartupProbe.ReadName(other, ref tx, false, 10) == null && other.Requests == 1, "Unrelated COM port is not retried");
        using var noise = new Port(1) { Noise = true }; tx = 50;
        check(NdsifStartupProbe.ReadName(noise, ref tx, true, 10) == "NanoDrive 8", "Startup ignores boot text, stale transaction and malformed info");
        using var broken = new Port(1) { Broken = true }; tx = 60;
        bool failed = false;
        try { NdsifStartupProbe.ReadName(broken, ref tx, true, 10); } catch (System.IO.IOException) { failed = true; }
        check(failed && broken.Requests == 1, "Disconnected transport is surfaced instead of repeatedly writing");
    }
    private sealed class Port(int readyOn) : INdsifPort
    {
        private readonly Queue<byte> _rx = new();
        public string PortName => "TEST";
        public bool IsOpen { get; private set; } = true;
        public bool Noise, Broken;
        public int Requests;
        public List<byte> Commands = [];
        public void Write(byte[] buffer, int offset, int count)
        {
            Requests++;
            if (Broken) throw new System.IO.IOException("Disconnected");
            if (!NdsifProtocol.TryParseFrame(buffer.AsSpan(offset, count), out var request)) throw new Exception("Invalid request");
            Commands.Add(request.CommandId);
            if (Requests < readyOn) return;
            byte[] name = Encoding.UTF8.GetBytes("NanoDrive 8");
            byte[] info = [0, (byte)name.Length, .. name];
            if (Noise)
            {
                Add([.. Encoding.ASCII.GetBytes("boot log"), 0]);
                Add(NdsifProtocol.BuildFramedPacket(2, 2, (ushort)(request.TransactionId - 1), info));
                Add(NdsifProtocol.BuildFramedPacket(2, 2, request.TransactionId, [0, 40, 1]));
            }
            Add(NdsifProtocol.BuildFramedPacket(2, 2, request.TransactionId, info));
        }
        private void Add(byte[] bytes) { foreach (byte b in bytes) _rx.Enqueue(b); }
        public int ReadByte()
        {
            if (_rx.Count > 0) return _rx.Dequeue();
            Thread.Sleep(1); throw new TimeoutException();
        }
        public void Dispose() => IsOpen = false;
    }
}

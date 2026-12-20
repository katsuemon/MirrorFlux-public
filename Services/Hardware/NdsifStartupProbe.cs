using System.Text;

namespace MirrorFlux.Services.Hardware;

/// <summary>起動直後に問い合わせが失われても、同じポートを維持して機種名を確認する。</summary>
internal static class NdsifStartupProbe
{
    internal static string? ReadName(INdsifPort port, ref ushort transaction, bool usb, int responseTimeoutMs = 1000)
    {
        // USB基板だけ起動待ちを再試行する。通常のCOMは長く待たない。
        int attempts = usb ? 3 : 1;
        var frame = new List<byte>(270);
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            ushort id = transaction++;
            byte[] request = NdsifProtocol.BuildFramedPacket(1, 2, id, []);
            port.Write(request, 0, request.Length);
            long until = Environment.TickCount64 + responseTimeoutMs;
            while (Environment.TickCount64 < until)
            {
                int next;
                try { next = port.ReadByte(); }
                catch (TimeoutException) { continue; }
                if (next < 0) continue;
                if (next != 0)
                {
                    if (frame.Count < 269) frame.Add((byte)next); else frame.Clear();
                    continue;
                }
                if (frame.Count == 0) continue;
                bool valid = NdsifProtocol.TryParseFrame(frame.ToArray(), out var reply);
                frame.Clear();
                if (!valid || reply.MessageType != 2 || reply.CommandId != 2 || reply.TransactionId != id) continue;
                if (reply.Payload.Length < 3 || reply.Payload[0] != 0 || reply.Payload[1] == 0 ||
                    reply.Payload.Length < 2 + reply.Payload[1]) continue;
                string name = Encoding.UTF8.GetString(reply.Payload, 2, reply.Payload[1]);
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            if (attempt + 1 < attempts)
                System.Diagnostics.Debug.WriteLine($"[NDSIF] {port.PortName}: waiting for startup, GET_INFO retry {attempt + 2}/{attempts}");
        }
        return null;
    }
}

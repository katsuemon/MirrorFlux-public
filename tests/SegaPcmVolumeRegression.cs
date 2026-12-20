using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using MirrorFlux.Services.Vgm;

internal static class SegaPcmVolumeRegression
{
    static void Put(byte[] b, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), value);
    static byte[] Score(ushort? volume = null)
    {
        byte[] header = new byte[288]; "Vgm "u8.CopyTo(header);
        Put(header, 8, 0x171); Put(header, 0x34, 288 - 0x34);
        Put(header, 0x30, 4000000); Put(header, 0x38, 8000000);
        if (volume.HasValue)
        {
            Put(header, 0xbc, 256 - 0xbc); Put(header, 256, 12); Put(header, 264, 4);
            header[268] = 1; header[269] = 4;
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(271), volume.Value);
        }
        var commands = new List<byte> { 0x67, 0x66, 0x80, 8, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        commands.AddRange(Enumerable.Range(0, 256).Select(i => (byte)(i % 32 < 16 ? 0x90 : 0x70)));
        void W(int address, byte value) => commands.AddRange([0xc0, (byte)address, (byte)(address >> 8), value]);
        W(2, 32); W(3, 32); W(4, 0); W(5, 0); W(6, 0); W(7, 128); W(0x84, 0); W(0x85, 0); W(0x86, 0);
        commands.AddRange([0x61, 0xff, 0x7f, 0x66]);
        byte[] data = [..header, ..commands]; Put(data, 4, (uint)data.Length - 4); return data;
    }
    static int Peak(byte[] data)
    {
        using var player = new IndependentVgmWaveProvider(VgmFile.Load(data)!);
        byte[] output = new byte[16000 * 4]; player.Read(output, 0, output.Length);
        return Enumerable.Range(1000, 15000).Max(i => Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(i * 4))));
    }
    internal static void Run(string? archive = null, string? outputDirectory = null)
    {
        // 8-bit sample +/-16 * channel volume 32 = +/-512 native PCM.
        // VGMPlay's SegaPCM/FM balance is 0x180/0x100; FM uses gain 2 here.
        foreach (var (volume, expected) in new (ushort?, int)[] { (null, 768), (0x180, 768), (0x8100, 768), (0x8080, 384), (0, 0) })
        {
            int peak = Peak(Score(volume));
            if (peak != expected) throw new Exception($"SegaPCM volume {volume:X4}: peak {peak}, expected {expected}");
            Console.WriteLine($"PASS SegaPCM volume {volume:X4}: peak {peak}");
        }
        if (archive == null) return;
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".vgz", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".vgm", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = entry.Open(); using var data = new MemoryStream(); stream.CopyTo(data);
            if (outputDirectory != null && entry.Name.Contains("Maximum Power", StringComparison.OrdinalIgnoreCase))
                ExportStems(data.ToArray(), outputDirectory);
            using var player = new IndependentVgmWaveProvider(VgmFile.Load(data.ToArray(), entry.Name)!);
            byte[] buffer = new byte[1024 * 4]; int peak = 0, clips = 0; long samples = 0; double energy = 0;
            for (int block = 0; block < 30 * 44100 / 1024; block++)
            {
                int read = player.Read(buffer, 0, buffer.Length); if (read == 0) break;
                for (int i = 0; i < read; i += 2)
                { int v = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i)); peak = Math.Max(peak, Math.Abs(v)); if (v is -32768 or 32767) clips++; energy += (double)v*v; samples++; }
            }
            Console.WriteLine($"AUDIT {entry.Name}: first 30s peak={peak}, rms={Math.Sqrt(energy/Math.Max(1,samples)):F1}, clipped={clips}/{samples}");
        }
    }
    static void ExportStems(byte[] data, string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (string stem in new[] { "fm", "pcm" })
        {
            using var player = new IndependentVgmWaveProvider(VgmFile.Load(data)!);
            string mute = stem == "fm" ? "SegaPCM" : "YM2151";
            if (!player.SetChannelMuted(new() { Id = mute + ":MIX", ChipName = mute }, true))
                throw new Exception("Could not isolate " + stem);
            using var writer = new NAudio.Wave.WaveFileWriter(Path.Combine(directory, stem + ".wav"), player.WaveFormat);
            byte[] buffer = new byte[1024 * 4];
            for (int i = 0; i < 30 * 44100 / 1024; i++)
            { int count = player.Read(buffer, 0, buffer.Length); if (count == 0) break; writer.Write(buffer, 0, count); }
        }
    }

}

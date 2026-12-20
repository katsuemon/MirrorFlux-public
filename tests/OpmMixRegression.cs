using System.IO;
using System.IO.Compression;
using MirrorFlux.Services.Vgm;
using NAudio.Wave;

internal static class OpmMixRegression
{
    internal static void VerifyYm2203Volume()
    {
        byte[] Score(bool psg, ushort? absolute)
        {
            byte[] header = new byte[288]; "Vgm "u8.CopyTo(header);
            void Put(int offset, uint value) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(offset), value);
            Put(8, 0x171); Put(0x34, 288 - 0x34); Put(0x44, 4000000);
            if (absolute is ushort value)
            {
                Put(0xbc, 256 - 0xbc); Put(256, 12); Put(264, 4); header[268] = 1; header[269] = 6;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(271), value);
            }
            var commands = new List<byte>();
            void W(byte r, byte v) => commands.AddRange([0x55,r,v]);
            if (psg) { W(7,0x3e); W(0,254); W(1,0); W(8,15); }
            else
            {
                W(0xb0,7);
                foreach (byte slot in new byte[] {0,4,8,12})
                { W((byte)(0x30+slot),1); W((byte)(0x40+slot),0x28); W((byte)(0x50+slot),31); W((byte)(0x80+slot),15); }
                W(0xa4,0x22); W(0xa0,0x69); W(0x28,0xf0);
            }
            commands.AddRange([0x61,0xff,0x7f,0x66]);
            byte[] data = [..header,..commands];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4),(uint)data.Length-4);
            return data;
        }
        double Rms(bool psg, ushort? absolute)
        {
            using var player = new IndependentVgmWaveProvider(VgmFile.Load(Score(psg,absolute))!);
            byte[] output = new byte[16000*4]; player.Read(output,0,output.Length);
            var values = Enumerable.Range(1000,15000).Select(i => (double)System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(i*4))).ToArray();
            double mean = values.Average(); return Math.Sqrt(values.Average(v => (v-mean)*(v-mean)));
        }
        double fm = Rms(false,null), psg = Rms(true,null);
        double fmRatio = Rms(false,0x60)/fm, psgRatio = Rms(true,0x60)/psg;
        if (Math.Abs(fmRatio-.375)>.002 || Math.Abs(psgRatio-1)>.002)
            throw new Exception($"YM2203 absolute FM 0x60: FM ratio={fmRatio:F4}, PSG ratio={psgRatio:F4}");
        if (Math.Abs(Rms(false,0x100)/fm-1)>.002 || Math.Abs(Rms(true,0x100)/psg-1)>.002)
            throw new Exception("YM2203 absolute 0x100 must retain the default FM/PSG balance");
        Console.WriteLine($"PASS YM2203 absolute volume: FM 0x60 ratio={fmRatio:F4}, PSG unchanged={psgRatio:F4}; 0x100 matches default");
    }

    internal static void Audit(string archive, string prefix, string directory)
    {
        Directory.CreateDirectory(directory);
        using var zip = ZipFile.OpenRead(archive);
        var entry = zip.Entries.First(e => e.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        using var stream = entry.Open(); using var memory = new MemoryStream(); stream.CopyTo(memory);
        var file = VgmFile.Load(memory.ToArray(), entry.Name)!;
        var program = IndependentVgmProgram.Parse(file);
        Console.WriteLine(entry.Name + " devices: " + string.Join(", ",program.Devices.Select(d => $"{d.Name} volume={d.Volume}")) + $" gain={program.Gain}");
        foreach (string part in new[] { "mix", "fm", "pcm" })
        {
            byte[] data = (byte[])file.RawData.Clone();
            foreach (var command in program.Commands)
            {
                if (part == "pcm" && command.Type == 6 && command.Code is 0x55 or 0xa5 && command.Address == 0x28)
                    data[command.Offset + 2] &= 15;
                if (part == "fm" && command.Type == 6 && command.Code is 0x55 or 0xa5 && command.Address is >= 8 and <= 10)
                    data[command.Offset + 2] = 0;
                if (part == "pcm" && command.Type == 3 && command.Code is 0x54 or 0xa4 && command.Address == 8)
                    data[command.Offset + 2] &= 7;
                if (part == "fm" && command.Type == 24 && command.Code == 0xb8 && command.Address == 0)
                    data[command.Offset + 2] = 0x78;
                if (part == "fm" && command.Type == 28 && command.Code == 0xd4 && command.Address < 0x180 && (command.Address & 15) <= 1)
                    data[command.Offset + 3] = 0;
            }
            File.WriteAllBytes(Path.Combine(directory, part + ".vgm"), data);
            using var player = new IndependentVgmWaveProvider(VgmFile.Load(data)!);
            using var writer = new WaveFileWriter(Path.Combine(directory, part + "-current.wav"), player.WaveFormat);
            byte[] buffer = new byte[4096];
            var meters = new Dictionary<string, List<double>>();
            for (int i=0; i<30*44100/1024; i++)
            {
                int count = player.Read(buffer, 0, buffer.Length); if(count == 0) break; writer.Write(buffer,0,count);
                if (part == "mix") foreach (var ch in player.GetSnapshot().MusicChannels.Where(c => c.IsKeyOn))
                { if (!meters.TryGetValue(ch.Id, out var values)) meters[ch.Id] = values = []; values.Add(ch.Level); }
            }
            foreach (var (id, levels) in meters.Where(m => m.Key.StartsWith("YM2151")))
                Console.WriteLine($"METER {id}: active mean={levels.Average():F4} max={levels.Max():F4}");
        }
    }
}

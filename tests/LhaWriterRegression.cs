using System.IO;
using System.Text;
using MirrorFlux.Models;
using MirrorFlux.Services;

internal static class LhaWriterRegression
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        string area = Directory.CreateDirectory(Path.Combine(root, "lha-writer")).FullName;
        string archive = Path.Combine(area, "日本語.lzh");
        var random = new byte[65537]; new Random(42).NextBytes(random);
        var files = new Dictionary<string, byte[]>
        {
            ["日本語/表とソ.txt"] = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("compression日本語\n", 40000))),
            ["random.bin"] = random, ["empty.txt"] = [], ["zeros.bin"] = new byte[40000],
            [new string('a', 222)] = [1, 2, 3],
            ["nested/" + new string('b', 240) + "/long.txt"] = [9, 8, 7]
        };
        LhaArchiveWriter.Write(archive, files);
        // Optional independent interoperability audit; no dependency on 7-Zip for normal tests.
        string? sevenZip = Environment.GetEnvironmentVariable("MF_TEST_7ZIP");
        if (!string.IsNullOrEmpty(sevenZip))
        {
            var start = new System.Diagnostics.ProcessStartInfo(sevenZip) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            start.ArgumentList.Add("t"); start.ArgumentList.Add(archive);
            using var process = System.Diagnostics.Process.Start(start)!;
            string output = process.StandardOutput.ReadToEnd(); string error = process.StandardError.ReadToEnd(); process.WaitForExit();
            check(process.ExitCode == 0, "Independent 7-Zip LHA verification: " + (process.ExitCode == 0 ? "all entries and CRCs valid" : output + error));
        }
        var decoded = ArchiveService.ReadArchiveEntryPrefixes(archive, files.Keys.ToArray(), 2_000_000);
        foreach (var (name, bytes) in files)
            check(decoded.TryGetValue(name.Replace('/', '\\'), out var actual) && actual.SequenceEqual(bytes),
                "BSD LHA encoder interoperates with Hst decoder: " + name);
        check(new FileInfo(archive).Length < files.Sum(f => f.Value.Length) / 2, "LH5 compresses repetitive data rather than merely storing it");
        string source = Path.Combine(area, "追加.txt"); File.WriteAllText(source, "added");
        var entry = new FileEntry(source, Path.GetFileName(source), false, false, new FileInfo(source).Length, DateTime.Now);
        var result = await ArchiveService.AddEntriesToArchiveAsync(archive, "日本語", [entry],
            _ => Task.FromResult(new ConflictResolution(ConflictAction.Overwrite, false)), (_, _) => { });
        check(result.CopiedCount == 1 && ArchiveService.ReadArchiveFilePaths(archive).Any(p => p.EndsWith("日本語\\追加.txt")),
            "LHA update retains existing Japanese names and adds Japanese entries");
        await ArchiveService.CreateArchiveDirectoryAsync(archive, "日本語", "空フォルダー", (_, _) => { });
        check(ArchiveService.ReadArchiveFilePaths(archive).Any(p => p.EndsWith("空フォルダー\\.empty")), "LHA creates Japanese empty folders");
        byte[] before = File.ReadAllBytes(archive);
        string unsupported = Path.Combine(area, "unsupported-😀.txt"); File.WriteAllText(unsupported, "data");
        bool rejected = false;
        var failedLogs = new List<string>();
        try
        {
            await ArchiveService.AddEntriesToArchiveAsync(archive, "", [new(unsupported, Path.GetFileName(unsupported), false, false, 4, DateTime.Now)],
                _ => Task.FromResult(new ConflictResolution(ConflictAction.Overwrite, false)), (_, operation) => failedLogs.Add(operation));
        }
        catch (IOException) { rejected = true; }
        check(!failedLogs.Contains("COPY"), "Failed LHA update emits no successful COPY log");
        check(rejected && before.SequenceEqual(File.ReadAllBytes(archive)) && !Directory.EnumerateFiles(area, "*.tmp.*").Any(),
            "Unrepresentable LHA names fail without replacing the archive or leaving temporary files");

        // 終端の 0 の後ろを 512 バイト単位まで 0 で埋めた古い LZH も開ける。
        // 以前は LHA リーダーが埋め草を次のヘッダーとして読み「Invalid header size」で開けなかった。
        string padded = Path.Combine(area, "padded.lzh");
        byte[] plain = File.ReadAllBytes(archive);
        File.WriteAllBytes(padded, [.. plain, .. new byte[512 - plain.Length % 512 + 48]]);
        var paddedNames = ArchiveService.ReadArchiveFilePaths(padded);
        var paddedData = ArchiveService.ReadArchiveEntryPrefixes(padded, ["random.bin"], 2_000_000);
        check(paddedNames.Count() == ArchiveService.ReadArchiveFilePaths(archive).Count() &&
            paddedData.TryGetValue("random.bin", out var paddedRandom) && paddedRandom.SequenceEqual(random),
            "LHA with zero padding after the end marker lists and extracts entries");

        // レベル 1 ヘッダー（MS-DOS の LHA 2.x 形式）で、終端の後ろに 0 の埋め草がある LZH。
        string level1 = Path.Combine(area, "LEVEL1.LZH");
        byte[] body = Encoding.ASCII.GetBytes("level one stored data");
        File.WriteAllBytes(level1, [.. Level1Stored("README.DOC", body), 0, .. new byte[48]]);
        var level1Data = ArchiveService.ReadArchiveEntryPrefixes(level1, ["README.DOC"], 1000);
        check(ArchiveService.ReadArchiveFilePaths(level1).Count() == 1 &&
            level1Data.TryGetValue("README.DOC", out var level1Body) && level1Body.SequenceEqual(body),
            "Level-1 LHA with zero padding after the end marker opens");

        // 終端を探す処理は、埋め草がなければ全体を、たどれないファイルでも全体を返す（切り落とさない）。
        using (var stream = File.OpenRead(padded))
            check(LhaInputStream.FindArchiveEnd(stream) == plain.Length, "LHA end marker is found before the padding");
        using (var stream = File.OpenRead(archive))
            check(LhaInputStream.FindArchiveEnd(stream) == plain.Length, "LHA without padding is kept whole");
        using (var stream = new MemoryStream(Encoding.ASCII.GetBytes("not an lha archive at all, just text")))
            check(LhaInputStream.FindArchiveEnd(stream) == stream.Length, "Unparsable data is kept whole");
    }

    /// <summary>無圧縮（-lh0-）の1項目だけのレベル 1 ヘッダーの LZH を作る（終端の 0 は含まない）。</summary>
    private static byte[] Level1Stored(string name, byte[] data)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(name);
        var header = new List<byte>();
        header.AddRange("-lh0-"u8.ToArray());
        header.AddRange(BitConverter.GetBytes((uint)data.Length));   // 圧縮サイズ（拡張ヘッダーなし）
        header.AddRange(BitConverter.GetBytes((uint)data.Length));   // 元のサイズ
        header.AddRange(BitConverter.GetBytes(0x1B01B4A7u));         // MS-DOS 日時（1993/08/01）
        header.Add(0x20);                                            // 属性
        header.Add(1);                                               // ヘッダーレベル
        header.Add((byte)nameBytes.Length);
        header.AddRange(nameBytes);
        header.AddRange(BitConverter.GetBytes(Crc16(data)));
        header.Add((byte)'M');                                       // OS ID（MS-DOS）
        header.AddRange([0, 0]);                                     // 次の拡張ヘッダーなし
        byte checksum = (byte)header.Sum(b => b);
        return [(byte)header.Count, checksum, .. header, .. data];
    }

    /// <summary>LHA が使う CRC-16（多項式 0xA001）。</summary>
    private static ushort Crc16(byte[] data)
    {
        ushort crc = 0;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
        }
        return crc;
    }
}

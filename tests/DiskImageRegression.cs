using System.Buffers.Binary;
using System.IO;
using System.Text;
using MirrorFlux.Models;
using MirrorFlux.Services;

/// <summary>
/// フロッピーディスクイメージ（D88・DIM・XDF・HDM）の一覧と取り出しを、手で組んだイメージで確かめる。
/// </summary>
internal static class DiskImageRegression
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        string area = Directory.CreateDirectory(Path.Combine(root, "disk-images")).FullName;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sjis = Encoding.GetEncoding(932);
        byte[] big = new byte[2500]; new Random(7).NextBytes(big);
        byte[] fat = MakeFat(sjis, big, true);
        string Save(string name, byte[] data) { string path = Path.Combine(area, name); File.WriteAllBytes(path, data); return path; }
        static string[] Names(string path, string folder = "") =>
            ArchiveService.ReadArchiveEntries(path, folder).Where(e => !e.IsParent).Select(e => e.Name).ToArray();
        static async Task<bool> Fails(Func<Task> action)
        {
            try { await action(); return false; } catch (InvalidDataException) { return true; }
        }

        // 同じ内容を4種類の入れ物に入れ、どれでも同じように読めること。
        byte[] blankBoot = MakeFat(sjis, big, false);
        foreach (string path in new[]
        {
            Save("raw.xdf", fat), Save("raw.hdm", fat), Save("old.xdf", blankBoot),
            Save("disk.dim", MakeDim(fat)), Save("disk.d88", MakeD88("FAT", FatSectors(fat))), Save("old.d88", MakeD88("", FatSectors(blankBoot)))
        })
        {
            string label = Path.GetFileName(path);
            check(Names(path).SequenceEqual(new[] { "日本語.TXT", "longhumanname.x", "WIN95.TXT", "SUB" }),
                $"{label} lists the root with Japanese and Human68k long names: {string.Join(",", Names(path))}");
            check((await ArchiveService.ExtractArchiveEntryBytesAsync(path, "SUB\\BIG.BIN")).SequenceEqual(big), $"{label} follows the FAT12 chain in a folder");
            check((await ArchiveService.ExtractArchiveEntryBytesAsync(path, "日本語.TXT")).SequenceEqual("hello"u8.ToArray()), $"{label} cuts the file at its recorded size");
            check(ArchiveService.ReadArchiveEntries(path, "").Single(e => e.Name == "日本語.TXT").LastWriteTime == new DateTime(1991, 2, 3, 4, 5, 6),
                $"{label} reads the DOS timestamp");
        }

        // 2HS: FAT は1部だけで、先頭以外のセクター番号は9を足した値。位置の記録は上位バイト先。
        byte[] wide = MakeWide(fat);
        var shifted = Enumerable.Range(0, 1440).ToDictionary(i => (i / 9, i == 0 ? 1 : i % 9 + 10), i => wide[(i * 1024)..((i + 1) * 1024)]);
        foreach (string path in new[] { Save("2hs.d88", MakeD88("2HS", shifted)), Save("2hs.xdf", wide), Save("2hs.dim", MakeDim(wide, 1, 9)),
            Save("2hs-noboot.xdf", [.. new byte[1024], .. wide[1024..]]) })
            check(Names(path).Contains("日本語.TXT") && (await ArchiveService.ExtractArchiveEntryBytesAsync(path, "SUB\\BIG.BIN")).SequenceEqual(big),
                $"{Path.GetFileName(path)} reads the 9-sector format with a single FAT");

        // ハードディスク。SASI は256バイト単位で1区画、SCSI は1024バイト単位で複数の区画。
        string sasi = Save("sasi.hdf", MakeHard(big, 0x400, 256, 5000)), scsi = Save("scsi.hds", MakeHard(big, 0x800, 1024, 5000, 2000));
        check(Names(sasi).SequenceEqual(new[] { "SUB", "LOST" }) && Names(sasi, "LOST").Length == 0 &&
            (await ArchiveService.ExtractArchiveEntryBytesAsync(sasi, "SUB\\BIG.BIN")).SequenceEqual(big),
            "HDF with one partition reads FAT16 files and does not follow a broken folder: " + string.Join(",", Names(sasi)));
        check(Names(scsi).SequenceEqual(new[] { "Partition1", "Partition2" }) &&
            (await ArchiveService.ExtractArchiveEntryBytesAsync(scsi, "Partition1\\SUB\\BIG.BIN")).SequenceEqual(big) &&
            (await ArchiveService.ExtractArchiveEntryBytesAsync(scsi, "Partition2\\SUB\\BIG.BIN")).SequenceEqual(big),
            "HDS lists each partition and reads FAT16 and FAT12 in one image: " + string.Join(",", Names(scsi)));
        check(!ArchiveService.CanModifyArchive(sasi, out _), "Hard disk images refuse edits");
        check(await Fails(() => Task.Run(() => Names(Save("empty.hdf", new byte[8192])))), "An HDF without a partition table is an error");
        File.Delete(scsi);
        check(!File.Exists(scsi), "Hard disk images are not left open after reading");

        string xdf = Path.Combine(area, "raw.xdf"), output = Path.Combine(area, "out");
        var selected = ArchiveService.ReadArchiveEntries(xdf, "").Where(e => !e.IsParent).ToArray();
        var result = await ArchiveService.ExtractEntriesAsync(xdf, selected, output,
            _ => Task.FromResult(new ConflictResolution(ConflictAction.Overwrite, false)), (_, _) => { });
        check(result.CopiedCount == 4 && File.ReadAllBytes(Path.Combine(output, "SUB", "BIG.BIN")).SequenceEqual(big) &&
            File.GetLastWriteTime(Path.Combine(output, "日本語.TXT")) == new DateTime(1991, 2, 3, 4, 5, 6), "XDF files and folders copy out with their timestamps");
        check(!ArchiveService.CanModifyArchive(xdf, out string? reason) && reason!.Contains("読み取り専用"), "Disk images refuse edits");

        // N88-BASIC の 2D。使ったセクター数で長さが決まり、記号は全角に替わること。
        var basic = MakeN88();
        string n88 = Save("basic.d88", MakeD88("BASIC", basic));
        var program = await ArchiveService.ExtractArchiveEntryBytesAsync(n88, "DEMO？.BAS");
        check(Names(n88).SequenceEqual(new[] { "DEMO？.BAS", "DATA" }), "N88-BASIC lists files and skips deleted entries: " + string.Join(",", Names(n88)));
        check(program.Length == 10 * 256 && program[0] == 1 && program[8 * 256] == 9 && program[9 * 256] == 10, "N88-BASIC follows clusters across tracks");

        // 1つの D88 に複数のディスク。読めないディスクも一覧に残すこと。
        byte[] blank = MakeD88("", new() { [(0, 1)] = new byte[256] });
        string multi = Save("multi.d88", [.. MakeD88("SYSTEM", FatSectors(fat)), .. MakeD88("BASIC", basic), .. blank]);
        check(Names(multi).SequenceEqual(new[] { "DISK1 SYSTEM", "DISK2 BASIC", "DISK3（読み取れない形式）" }), "D88 with several disks lists a folder for each: " + string.Join(",", Names(multi)));
        check((await ArchiveService.ExtractArchiveEntryBytesAsync(multi, "DISK1 SYSTEM\\SUB\\BIG.BIN")).SequenceEqual(big), "D88 with several disks reads a nested file");

        // 読めないもの・壊れたものは、空や途中までの内容ではなくエラーにすること。
        check(await Fails(() => Task.Run(() => Names(Save("blank.d88", blank)))), "An image without a known file system is an error");
        check(await Fails(() => Task.Run(() => Names(Save("filled.xdf", Enumerable.Repeat((byte)0xFF, 1024 * 1232).ToArray())))), "An image filled with 0xFF is not an empty FAT disk");
        check(await Fails(() => Task.Run(() => Names(Save("not.dim", new byte[4096])))), "A DIM without its header is an error");
        var holes = FatSectors(fat);
        holes.Remove((1, 6));
        check(await Fails(() => ArchiveService.ExtractArchiveEntryBytesAsync(Save("holes.d88", MakeD88("", holes)), "SUB\\BIG.BIN")),
            "A file on an unrecorded sector is an error");
        var random = new Random(1);
        for (int i = 0; i < 200; i++)
        {
            byte[] broken = (byte[])(i % 2 == 0 ? File.ReadAllBytes(multi) : fat).Clone();
            for (int n = 0; n < 40; n++) broken[random.Next(i % 2 == 0 ? broken.Length : 12000)] = (byte)random.Next(256);
            string path = Save(i % 2 == 0 ? "broken.d88" : "broken.xdf", broken[..random.Next(3000, broken.Length)]);
            try { foreach (var item in DiskImageReader.Read(path)) try { item.Read(); } catch (InvalidDataException) { } }
            catch (InvalidDataException) { }
        }
        check(true, "Damaged images never fail with an unexpected error");
    }

    /// <summary>フォルダー以下の実際のイメージをすべて開き、読めた数と失敗の理由を出す。</summary>
    public static void Audit(string listFile)
    {
        int opened = 0, files = 0, badFiles = 0;
        var failures = new Dictionary<string, int>();
        foreach (string path in File.ReadLines(listFile).Where(line => line.Length > 0))
        {
            try
            {
                var items = DiskImageReader.Read(path);
                opened++;
                int bad = 0;
                foreach (var item in items.Where(item => !item.IsDirectory))
                {
                    files++;
                    try { if (item.Read().Length != item.Size) throw new Exception("size mismatch: " + path); }
                    catch (InvalidDataException) { bad++; }
                }
                badFiles += bad;
                Console.WriteLine($"OK\t{items.Count}\t{bad}\t{Path.GetFileName(path)}\t{string.Join(" | ", items.Take(8).Select(item => item.Key))}");
            }
            catch (Exception ex)
            {
                string reason = ex.GetType().Name + ": " + ex.Message;
                failures[reason] = failures.GetValueOrDefault(reason) + 1;
                Console.WriteLine($"NG\t{Path.GetFileName(path)}\t{reason}");
            }
        }
        Console.WriteLine($"TOTAL opened={opened} files={files} unreadable-files={badFiles}");
        foreach (var (reason, count) in failures) Console.WriteLine($"TOTAL {count} {reason}");
    }

    /// <summary>2HD（1024バイト×8セクター×154トラック）のイメージ。withBoot が false なら先頭の記録を空にする。</summary>
    private static byte[] MakeFat(Encoding sjis, byte[] big, bool withBoot)
    {
        var disk = new byte[1024 * 1232];
        if (withBoot)
        {
            "X68IPL30"u8.CopyTo(disk.AsSpan(3));
            byte[] record = [0x00, 0x04, 1, 1, 0, 2, 0xC0, 0, 0xD0, 0x04, 0xFE, 2, 0, 8, 0, 2, 0];
            record.CopyTo(disk, 0x0B);
        }
        // クラスター2: 日本語.TXT、3: SUB、4→6→5: BIG.BIN。
        var table = new int[8];
        table[0] = 0xFFE; table[1] = 0xFFF; table[2] = 0xFFF; table[3] = 0xFFF; table[4] = 6; table[6] = 5; table[5] = 0xFFF;
        for (int copy = 0; copy < 2; copy++)
            for (int i = 0; i < table.Length; i++)
            {
                int at = 1024 * (1 + copy * 2) + i * 3 / 2;
                int old = disk[at] | disk[at + 1] << 8, value = (i & 1) == 0 ? old & 0xF000 | table[i] : old & 0x000F | table[i] << 4;
                disk[at] = (byte)value; disk[at + 1] = (byte)(value >> 8);
            }
        const int root = 1024 * 5, data = 1024 * 11;
        void Entry(int at, byte[] name, byte attribute, byte[] extra, int cluster, int size)
        {
            name.CopyTo(disk, at); disk[at + 11] = attribute; extra.CopyTo(disk, at + 12);
            BinaryPrimitives.WriteUInt16LittleEndian(disk.AsSpan(at + 0x16), 4 << 11 | 5 << 5 | 3);
            BinaryPrimitives.WriteUInt16LittleEndian(disk.AsSpan(at + 0x18), 11 << 9 | 2 << 5 | 3);
            BinaryPrimitives.WriteUInt16LittleEndian(disk.AsSpan(at + 0x1A), (ushort)cluster);
            BinaryPrimitives.WriteInt32LittleEndian(disk.AsSpan(at + 0x1C), size);
        }
        Entry(root, "VOLUME     "u8.ToArray(), 0x08, [], 0, 0);
        Entry(root + 32, sjis.GetBytes("日本語  TXT"), 0x20, [], 2, 5);
        Entry(root + 64, "longhumax  "u8.ToArray(), 0x20, "nname"u8.ToArray(), 0, 0);
        Entry(root + 96, [0xE5, .. "ELETED TXT"u8], 0x20, [], 2, 5);
        Entry(root + 128, "WIN95   TXT"u8.ToArray(), 0x20, [0x18, 0x55, 0x21, 0x43, 0x22, 0x22], 0, 0);
        Entry(root + 160, "SUB        "u8.ToArray(), 0x10, [], 3, 0);
        "hello"u8.CopyTo(disk.AsSpan(data));
        Entry(data + 1024, ".          "u8.ToArray(), 0x10, [], 3, 0);
        Entry(data + 1024 + 32, "..         "u8.ToArray(), 0x10, [], 0, 0);
        Entry(data + 1024 + 64, "BIG     BIN"u8.ToArray(), 0x20, [], 4, big.Length);
        big.AsSpan(0, 1024).CopyTo(disk.AsSpan(data + 1024 * 2));
        big.AsSpan(1024, 1024).CopyTo(disk.AsSpan(data + 1024 * 4));
        big.AsSpan(2048).CopyTo(disk.AsSpan(data + 1024 * 3));
        return disk;
    }

    private static Dictionary<(int Track, int Number), byte[]> FatSectors(byte[] disk) =>
        Enumerable.Range(0, disk.Length / 1024).ToDictionary(i => (i / 8, i % 8 + 1), i => disk[(i * 1024)..((i + 1) * 1024)]);

    /// <summary>X68000 のハードディスク。区画ごとのクラスター数を受け取り、4085以上なら FAT16（上位バイト先）で作る。</summary>
    private static byte[] MakeHard(byte[] big, int table, int unit, params int[] sizes)
    {
        const int sector = 1024, fatSectors = 12, rootSectors = 16;
        var disk = new List<byte>(new byte[32 * 1024]);
        "X68K"u8.CopyTo(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(disk)[table..]);
        for (int p = 0; p < sizes.Length; p++)
        {
            int total = 1 + fatSectors * 2 + rootSectors + sizes[p];
            var part = new byte[total * sector];
            byte[] boot = [0x60, 0x24, .. "SHARP/KG    1.00"u8, 4, 0, 1, 2, 0, 1, 2, 0];
            boot.CopyTo(part, 0);
            // 大きさは、1つ目の区画を4バイトの欄、2つ目を2バイトの欄に書いて両方を確かめる。
            if (p == 0) BinaryPrimitives.WriteInt32BigEndian(part.AsSpan(0x1E), total);
            else BinaryPrimitives.WriteUInt16BigEndian(part.AsSpan(0x1A), (ushort)total);
            part[0x1C] = 0xF7; part[0x1D] = fatSectors;
            bool wide = sizes[p] >= 4085;
            int[] next = [wide ? 0xF7FF : 0xFF7, 0xFFFF, 0xFFFF, 5, 0xFFFF, 6, 4, 0xFFFF];
            // クラスター2: SUB、3→5→6→4 の順に続くファイル（3だけ離れ、5と6は連続）、7: フォルダーではないデータ。
            for (int i = 0; i < next.Length; i++)
            {
                if (wide) { BinaryPrimitives.WriteUInt16BigEndian(part.AsSpan(sector + i * 2), (ushort)next[i]); continue; }
                int at = sector + i * 3 / 2, old = part[at] | part[at + 1] << 8, value = next[i] & 0xFFF;
                value = (i & 1) == 0 ? old & 0xF000 | value : old & 0x000F | value << 4;
                part[at] = (byte)value; part[at + 1] = (byte)(value >> 8);
            }
            const int root = (1 + fatSectors * 2) * sector, data = root + rootSectors * sector;
            void Entry(int at, string name, byte attribute, int cluster, int size)
            {
                Encoding.ASCII.GetBytes(name).CopyTo(part, at); part[at + 11] = attribute;
                BinaryPrimitives.WriteUInt16LittleEndian(part.AsSpan(at + 0x1A), (ushort)cluster);
                BinaryPrimitives.WriteInt32LittleEndian(part.AsSpan(at + 0x1C), size);
            }
            Entry(root, "SUB        ", 0x10, 2, 0);
            Entry(root + 32, "LOST       ", 0x10, 7, 0);
            Entry(data, ".          ", 0x10, 2, 0);
            Entry(data + 32, "..         ", 0x10, 0, 0);
            Entry(data + 64, "BIG     BIN", 0x20, 3, big.Length);
            big.AsSpan(0, sector).CopyTo(part.AsSpan(data + sector));
            big.AsSpan(sector, sector).CopyTo(part.AsSpan(data + sector * 3));
            big.AsSpan(sector * 2).CopyTo(part.AsSpan(data + sector * 4));
            "GARBAGE DATA THAT LOOKS LIKE A NAME"u8.CopyTo(part.AsSpan(data + sector * 5));

            var slot = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(disk).Slice(table + 16 + p * 16, 16);
            "Human68k"u8.CopyTo(slot);
            BinaryPrimitives.WriteInt32BigEndian(slot[8..], disk.Count / unit | (p == 0 ? 0 : 0x02000000));
            BinaryPrimitives.WriteInt32BigEndian(slot[12..], part.Length / unit);
            disk.AddRange(part);
        }
        return [.. disk];
    }

    /// <summary>使っていないトラックを省いた DIM。途中のトラック1本も省いて、後ろの位置がずれないことを確かめる。</summary>
    private static byte[] MakeDim(byte[] disk, byte type = 0, int sectors = 8)
    {
        var header = new byte[256];
        header[0] = type;
        "DIFC HEADER  "u8.CopyTo(header.AsSpan(0xAB));
        var tracks = new List<byte>();
        int size = sectors * 1024;
        foreach (int track in new[] { 0, 1, 5 }) { header[1 + track] = 1; tracks.AddRange(disk[(track * size)..((track + 1) * size)]); }
        return [.. header, .. tracks];
    }

    /// <summary>2HD の中身を 2HS（9セクター×160トラック、FAT は3セクターで1部だけ）の並びに置き直す。</summary>
    private static byte[] MakeWide(byte[] disk)
    {
        var wide = new byte[1024 * 1440];
        byte[] boot = [0x60, 0x1E, .. "9SCFMT IPL v1.02"u8, 4, 0, 1, 3, 0, 1, 0, 0xC0, 5, 0xA0, 0xFB, 1];
        boot.CopyTo(wide, 0);
        disk.AsSpan(1024, 2048).CopyTo(wide.AsSpan(1024));
        wide[1024] = 0xFB;
        // 一覧は5番目から4番目のセクターへ動く。データも1つずつ前へ詰める。
        disk.AsSpan(1024 * 5).CopyTo(wide.AsSpan(1024 * 4));
        return wide;
    }

    private static byte[] MakeD88(string name, Dictionary<(int Track, int Number), byte[]> sectors)
    {
        var header = new byte[0x2B0];
        Encoding.ASCII.GetBytes(name).CopyTo(header, 0);
        var body = new List<byte>();
        foreach (var track in sectors.GroupBy(sector => sector.Key.Track).OrderBy(group => group.Key))
        {
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x20 + track.Key * 4), header.Length + body.Count);
            // セクターの並びは番号順とは限らないので、逆順に置く。
            foreach (var ((_, number), data) in track.OrderByDescending(sector => sector.Key.Number))
            {
                var id = new byte[16];
                id[0] = (byte)(track.Key / 2); id[1] = (byte)(track.Key & 1); id[2] = (byte)number; id[3] = (byte)(data.Length == 1024 ? 3 : 1);
                id[4] = (byte)track.Count();
                BinaryPrimitives.WriteUInt16LittleEndian(id.AsSpan(14), (ushort)data.Length);
                body.AddRange(id); body.AddRange(data);
            }
        }
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x1C), header.Length + body.Count);
        return [.. header, .. body];
    }

    /// <summary>N88-BASIC の 2D（256バイト×16セクター×80トラック）。</summary>
    private static Dictionary<(int Track, int Number), byte[]> MakeN88()
    {
        var sectors = new Dictionary<(int Track, int Number), byte[]>();
        for (int track = 0; track < 80; track++)
            for (int number = 1; number <= 16; number++) sectors[(track, number)] = new byte[256];
        var table = new byte[256];
        table.AsSpan().Fill(0xFF);
        // クラスター73（トラック36の後半）→ 90（トラック45の前半）の先頭2セクター。
        table[74] = table[75] = 0xFE; table[73] = 90; table[90] = 0xC2; table[2] = 0xC1;
        for (int copy = 14; copy <= 16; copy++) sectors[(37, copy)] = table;
        for (int i = 0; i < 8; i++) sectors[(36, 9 + i)][0] = (byte)(i + 1);
        sectors[(45, 1)][0] = 9; sectors[(45, 2)][0] = 10;
        var directory = sectors[(37, 1)];
        directory.AsSpan().Fill(0xFF);
        void Entry(int index, byte[] name, byte attribute, byte cluster)
        {
            name.CopyTo(directory, index * 16); directory[index * 16 + 9] = attribute; directory[index * 16 + 10] = cluster;
        }
        Entry(0, "DEMO? BAS"u8.ToArray(), 0x80, 73);
        Entry(1, [0, .. "ELETEBAS"u8], 0x80, 2);
        Entry(2, "DATA     "u8.ToArray(), 0, 2);
        return sectors;
    }
}

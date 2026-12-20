using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace MirrorFlux.Services;

/// <summary>
/// フロッピーディスクイメージ（D88・DIM・XDF・HDM）と X68000 のハードディスクイメージ（HDF・HDS）の中のファイルを読む。
/// 読み取り専用で、イメージには書き込まない。管理方式は FAT12（MS-DOS・Human68k）、Human68k の FAT16、N88-BASIC に対応する。
/// </summary>
internal static class DiskImageReader
{
    /// <summary>
    /// イメージ内の1項目。Key は「\」区切り。日時の記録がなければ Time は DateTime.MinValue。
    /// Read は中身を返し、途中のセクターが読めなければ InvalidDataException を投げる。
    /// </summary>
    internal sealed record Item(string Key, bool IsDirectory, long Size, DateTime Time, Func<byte[]> Read);

    internal static readonly string[] Extensions = [".d88", ".dim", ".xdf", ".hdm", ".hdf", ".hds"];

    // 複数枚をつないだ D88 でも届かない大きさ。違う種類のファイルを丸ごとメモリへ読まないための上限。
    private const long MaxImageSize = 256L * 1024 * 1024;
    private const int MaxFolderDepth = 32;

    internal static bool IsDiskImageExtension(string? extension) =>
        extension != null && Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// イメージの全項目を返す。D88 に複数のディスクが、ハードディスクに複数の区画があれば、それぞれのフォルダーに分ける。
    /// どのディスクも読み取れる管理方式でなければ InvalidDataException を投げる。
    /// </summary>
    internal static List<Item> Read(string path)
    {
        bool hard = Path.GetExtension(path).ToLowerInvariant() is ".hdf" or ".hds";
        List<Disk> disks = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".hdf" or ".hds" => Partition.Parse(path),
            ".d88" => SectorDisk.ParseD88(ReadFile(path)),
            ".dim" => [RawDisk.ParseDim(ReadFile(path))],
            _ => [new RawDisk(ReadFile(path))]
        };

        var volumes = disks.Select(disk => FatVolume.TryRead(disk) ?? N88Volume.TryRead(disk)).ToList();
        if (volumes.All(volume => volume == null))
            throw new InvalidDataException("読み取れるファイルの管理情報がないディスクイメージです（対応: MS-DOS・Human68k・N88-BASIC）");
        if (volumes.Count == 1) return volumes[0]!;

        var items = new List<Item>();
        for (int i = 0; i < volumes.Count; i++)
        {
            string folder = hard ? $"Partition{i + 1}" : $"DISK{i + 1} {CleanName(disks[i].Name)}".TrimEnd();
            if (volumes[i] == null) folder += "（読み取れない形式）";
            items.Add(new Item(folder, true, 0, DateTime.MinValue, () => []));
            if (volumes[i] is { } volume)
                items.AddRange(volume.Select(item => item with { Key = folder + "\\" + item.Key }));
        }
        return items;
    }

    private static byte[] ReadFile(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (input.Length > MaxImageSize) throw new InvalidDataException("ディスクイメージとしては大きすぎます");
        var image = new byte[input.Length];
        input.ReadExactly(image);
        return image;
    }

    /// <summary>
    /// CP932 の名前を読む。Windows のファイル名やフォルダーの区切りとして使えない記号は全角に、制御文字は「_」に替える。
    /// </summary>
    private static string CleanName(ReadOnlySpan<byte> bytes)
    {
        var name = new StringBuilder();
        foreach (char c in ArchiveService.GetLhaEncoding().GetString(bytes))
            name.Append(char.IsControl(c) || c == '�' ? '_' : "\\/:*?\"<>|".Contains(c) ? (char)(c + 0xFEE0) : c);
        return name.ToString().TrimEnd(' ', '.');
    }

    /// <summary>名前と拡張子をつなぐ。両方とも空なら空を返す。</summary>
    private static string JoinName(ReadOnlySpan<byte> stem, ReadOnlySpan<byte> extension)
    {
        string name = CleanName(stem), suffix = CleanName(extension);
        return suffix.Length == 0 ? name : name + "." + suffix;
    }

    private static int U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static long U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    /// <summary>1トラックの形。管理情報に大きさの記録がないディスクを標準の形式と照らすのに使う。</summary>
    private readonly record struct Geometry(int SectorSize, int SectorsPerTrack, int Tracks);

    /// <summary>セクター単位で読めるディスク1枚。トラックは「シリンダー×2＋面」、セクター番号は1から数える。</summary>
    private abstract class Disk
    {
        public byte[] Name { get; protected init; } = [];
        /// <summary>先頭のセクター。なければ空。</summary>
        public abstract byte[] Boot { get; }
        public abstract Geometry? Shape { get; }
        public abstract byte[]? Sector(int track, int number);
        /// <summary>先頭から数えたセクターを読む。記録がなければ null。</summary>
        public abstract byte[]? Linear(int index, int size, int sectorsPerTrack, int heads);
        /// <summary>続いたセクターをまとめて読む。1つでも記録がなければ null。</summary>
        public virtual byte[]? Run(int index, int count, int size, int sectorsPerTrack, int heads)
        {
            var data = new byte[count * size];
            for (int i = 0; i < count; i++)
            {
                if (Linear(index + i, size, sectorsPerTrack, heads) is not { } sector) return null;
                sector.CopyTo(data, i * size);
            }
            return data;
        }
    }

    /// <summary>
    /// ハードディスクの1区画。大きいので全体は読まず、必要な範囲だけをそのつどファイルから読む。
    /// 一覧を表示している間もイメージを開いたままにしない。
    /// </summary>
    private sealed class Partition : Disk
    {
        private readonly string _path;
        private readonly long _start, _length;

        private Partition(string path, long start, long length) => (_path, _start, _length) = (path, start, length);

        public override byte[] Boot => ReadRange(0, 256) ?? [];
        public override Geometry? Shape => null;
        public override byte[]? Sector(int track, int number) => null;
        public override byte[]? Linear(int index, int size, int sectorsPerTrack, int heads) => ReadRange((long)index * size, size);
        public override byte[]? Run(int index, int count, int size, int sectorsPerTrack, int heads) =>
            ReadRange((long)index * size, (long)count * size);

        private byte[]? ReadRange(long offset, long count)
        {
            if (offset < 0 || offset + count > _length || count > Array.MaxLength) return null;
            using var input = Open(_path);
            return ReadAt(input, _start + offset, (int)count);
        }

        private static FileStream Open(string path) =>
            new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);

        private static byte[]? ReadAt(FileStream input, long offset, int count)
        {
            if (offset + count > input.Length) return null;
            var data = new byte[count];
            input.Position = offset;
            input.ReadExactly(data);
            return data;
        }

        /// <summary>
        /// 区画の表を読む。SASI は 0x400 に256バイト単位、SCSI は 0x800 に1024バイト単位で置く。
        /// 1項目は16バイトで、名前8バイト、開始位置（最上位バイトは状態）、大きさの順。
        /// </summary>
        public static List<Disk> Parse(string path)
        {
            using var input = Open(path);
            foreach (var (table, unit) in new[] { (0x400, 256), (0x800, 1024) })
            {
                if (ReadAt(input, table, 256) is not { } data || !data.AsSpan(0, 4).SequenceEqual("X68K"u8)) continue;
                var partitions = new List<Disk>();
                for (int at = 16; at < 256 && data[at] != 0; at += 16)
                {
                    long start = (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at + 8)) & 0xFFFFFF) * unit;
                    long length = (long)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at + 12)) * unit;
                    if (start > 0 && start < input.Length && length > 0)
                        partitions.Add(new Partition(path, start, Math.Min(length, input.Length - start)));
                }
                if (partitions.Count > 0) return partitions;
            }
            throw new InvalidDataException("X68000 のハードディスクの Partition がないイメージです");
        }
    }

    /// <summary>セクターを先頭から順に並べただけのイメージ（XDF・HDM と、展開した DIM）。</summary>
    private sealed class RawDisk(byte[] data, Geometry? shape = null) : Disk
    {
        public override byte[] Boot => data.Length >= 512 ? data[..512] : [];

        public override Geometry? Shape => shape ?? data.Length switch
        {
            1024 * 8 * 154 => new(1024, 8, 154),
            512 * 15 * 160 => new(512, 15, 160),
            // 1024バイト×9セクターも同じ大きさ。FAT の始まる位置で見分ける。
            512 * 18 * 160 => data[1024] >= 0xF0 && data[1025] == 0xFF && data[1026] == 0xFF ? new(1024, 9, 160) : new(512, 18, 160),
            512 * 9 * 160 => new(512, 9, 160),
            512 * 8 * 160 => new(512, 8, 160),
            _ => null
        };

        public override byte[]? Sector(int track, int number) =>
            Shape is { } s && number >= 1 && number <= s.SectorsPerTrack
                ? Linear(track * s.SectorsPerTrack + number - 1, s.SectorSize, s.SectorsPerTrack, 2) : null;

        public override byte[]? Linear(int index, int size, int sectorsPerTrack, int heads)
        {
            long start = (long)index * size;
            return index >= 0 && start + size <= data.Length ? data.AsSpan((int)start, size).ToArray() : null;
        }

        /// <summary>
        /// DIM を展開する。256バイトのヘッダーに形式とトラックごとの有無があり、記録を省いたトラックは 0xE5 で埋める。
        /// </summary>
        public static RawDisk ParseDim(byte[] image)
        {
            const int headerSize = 256, trackFlags = 170;
            if (image.Length <= headerSize || !image.AsSpan(0xAB, 11).SequenceEqual("DIFC HEADER"u8))
                throw new InvalidDataException("DIM のヘッダーがありません");
            Geometry shape = image[0] switch
            {
                0 => new(1024, 8, 154),
                1 or 3 => new(1024, 9, 160),
                2 => new(512, 15, 160),
                9 => new(512, 18, 160),
                17 => new(256, 26, 154),
                _ => throw new InvalidDataException($"対応していない DIM の形式です（{image[0]}）")
            };
            int trackSize = shape.SectorSize * shape.SectorsPerTrack, source = headerSize;
            var data = new byte[trackSize * trackFlags];
            data.AsSpan().Fill(0xE5);
            for (int track = 0; track < trackFlags && source < image.Length; track++)
            {
                if (image[1 + track] == 0) continue;
                int length = Math.Min(trackSize, image.Length - source);
                image.AsSpan(source, length).CopyTo(data.AsSpan(track * trackSize));
                source += length;
            }
            return new RawDisk(data, shape);
        }
    }

    /// <summary>セクターごとに番号と長さを持つイメージ（D88）。</summary>
    private sealed class SectorDisk : Disk
    {
        private const int HeaderSize = 0x2B0, SectorHeaderSize = 16, MaxTracks = 164;
        private readonly Dictionary<(int Track, int Number), byte[]> _sectors = [];

        public override byte[] Boot => Sector(0, 1) ?? [];
        public override Geometry? Shape { get; }
        public override byte[]? Sector(int track, int number) => _sectors.GetValueOrDefault((track, number));

        public override byte[]? Linear(int index, int size, int sectorsPerTrack, int heads)
        {
            int track = index / sectorsPerTrack;
            if (heads == 1) track *= 2;
            return FindSector(track, index % sectorsPerTrack + 1) is { } data && data.Length == size ? data : null;
        }

        /// <summary>番号の順でセクターを探す。2HS は先頭以外のセクターに9を足した番号を付けるので、なければそちらを見る。</summary>
        private byte[]? FindSector(int track, int number) =>
            Sector(track, number) ?? (number <= 9 ? Sector(track, number + 9) : null);

        private SectorDisk(ReadOnlySpan<byte> disk)
        {
            int nameEnd = disk[..17].IndexOf((byte)0);
            Name = disk[..(nameEnd < 0 ? 17 : nameEnd)].ToArray();

            // トラック表の数はヘッダーの大きさで変わる（0x2A0 なら160本）。最初のトラックの位置から先は表ではない。
            int tableEnd = HeaderSize;
            for (int track = 0; track < MaxTracks && 0x20 + track * 4 < tableEnd; track++)
            {
                long offset = U32(disk, 0x20 + track * 4);
                if (offset == 0 || offset >= disk.Length) continue;
                if (offset >= 0x24 && offset < tableEnd) tableEnd = (int)offset;
                ReadTrack(disk, track, (int)offset);
            }
            // コピー防止で離れた番号のセクターが混ざることがあるので、1から続いている分だけを数える。
            int sectors = 0;
            while (FindSector(0, sectors + 1) != null) sectors++;
            int tracks = _sectors.Keys.Select(key => key.Track + 1).DefaultIfEmpty().Max();
            if (Sector(0, 1) is { } boot) Shape = new(boot.Length, sectors, tracks);
        }

        private void ReadTrack(ReadOnlySpan<byte> disk, int track, int position)
        {
            int count = 1;
            for (int i = 0; i < count && position + SectorHeaderSize <= disk.Length; i++)
            {
                // セクター数はどのセクターのヘッダーにも同じ値が入るので、最初のものを使う。
                if (i == 0) count = U16(disk, position + 4);
                int number = disk[position + 2], length = U16(disk, position + 14);
                position += SectorHeaderSize;
                if (position + length > disk.Length) return;
                // コピー防止で同じ番号が2つあるときは先に出たほうを使う。
                if (length > 0) _sectors.TryAdd((track, number), disk.Slice(position, length).ToArray());
                position += length;
            }
        }

        /// <summary>D88 を読む。1つのファイルに複数のディスクが続いていることがある。</summary>
        public static List<Disk> ParseD88(byte[] image)
        {
            var disks = new List<Disk>();
            int start = 0;
            while (image.Length - start >= HeaderSize)
            {
                // 大きさの値がおかしい、または末尾が欠けているときは残り全部を1枚として扱う。
                long size = U32(image, start + 0x1C);
                int remaining = image.Length - start;
                if (size < HeaderSize || size > remaining)
                {
                    if (disks.Count > 0 && size == 0) break;
                    size = remaining;
                }
                disks.Add(new SectorDisk(image.AsSpan(start, (int)size)));
                start += (int)size;
            }
            if (disks.Count == 0) throw new InvalidDataException("D88 のヘッダーがありません");
            return disks;
        }
    }

    /// <summary>FAT12 のディスク（MS-DOS・Human68k）と、Human68k のハードディスクの区画（FAT12・FAT16）。</summary>
    private sealed class FatVolume
    {
        // この数以上のクラスターがあれば、番号を16ビットで記録する。
        private const int Fat16Clusters = 4085;
        private const int EndOfChain = -1;

        private sealed record Layout(int SectorSize, int ClusterSectors, int Reserved, int Fats, int RootEntries,
            int TotalSectors, int FatSectors, int SectorsPerTrack, int Heads)
        {
            public int RootStart => Reserved + Fats * FatSectors;
            public int RootSectors => (RootEntries * 32 + SectorSize - 1) / SectorSize;
            public int DataStart => RootStart + RootSectors;
            public int Clusters => (TotalSectors - DataStart) / ClusterSectors;
            public int ClusterSize => SectorSize * ClusterSectors;
        }

        private readonly Disk _disk;
        private readonly Layout _layout;
        private readonly byte[] _fat;
        private readonly List<Item> _items = [];
        private readonly HashSet<int> _folders = [];

        private FatVolume(Disk disk, Layout layout, byte[] fat)
        {
            _disk = disk;
            _layout = layout;
            _fat = fat;
        }

        /// <summary>FAT として読めれば項目を返し、違えば null を返す。</summary>
        public static List<Item>? TryRead(Disk disk)
        {
            // 先頭のセクターの記録を優先し、なければディスクの形から標準の値を使う。
            bool hard = disk is Partition;
            foreach (var layout in hard ? [FromHardBoot(disk)] : new[] { FromBoot(disk), FromHumanBoot(disk), FromShape(disk) })
            {
                if (layout == null || layout.Clusters < 1 || layout.Clusters >= (hard ? 0xFFF5 : Fat16Clusters)) continue;
                for (int copy = 0; copy < layout.Fats; copy++)
                {
                    byte[]? fat = ReadSectors(disk, layout, layout.Reserved + copy * layout.FatSectors, layout.FatSectors);
                    // 全体が 0xFF のものは、FAT ではなく何も書かれていない領域。
                    if (fat == null || fat[0] < 0xF0 || fat[1] != 0xFF || fat[2] != 0xFF || !fat.AsSpan().ContainsAnyExcept((byte)0xFF)) continue;
                    byte[]? root = ReadSectors(disk, layout, layout.RootStart, layout.RootSectors);
                    if (root == null) continue;
                    var volume = new FatVolume(disk, layout, fat);
                    volume.ReadFolder(root, "", 0);
                    return volume._items;
                }
            }
            return null;
        }

        private static Layout? FromBoot(Disk disk)
        {
            byte[] boot = disk.Boot;
            if (boot.Length < 0x1C) return null;
            var layout = new Layout(U16(boot, 0x0B), boot[0x0D], U16(boot, 0x0E), boot[0x10], U16(boot, 0x11),
                U16(boot, 0x13), U16(boot, 0x16), U16(boot, 0x18), U16(boot, 0x1A));
            return IsValid(layout) ? layout : null;
        }

        /// <summary>
        /// Human68k 独自の記録。0x12 から、2バイトの値を上位バイト先で並べる。
        /// FAT が1部だけの形式（1024バイト×9セクターの 2HS など）は、これがないと一覧の位置が分からない。
        /// </summary>
        private static Layout? FromHumanBoot(Disk disk)
        {
            byte[] boot = disk.Boot;
            if (boot.Length < 0x1E || boot[0] != 0x60 || disk.Shape is not { } shape) return null;
            int Big(int offset) => BinaryPrimitives.ReadUInt16BigEndian(boot.AsSpan(offset));
            var layout = new Layout(Big(0x12), boot[0x14], Big(0x16), boot[0x1D], Big(0x18), Big(0x1A), boot[0x15], shape.SectorsPerTrack, 2);
            return IsValid(layout) ? layout : null;
        }

        /// <summary>
        /// ハードディスクの区画の先頭にある記録。0x12 から上位バイト先で並び、大きい区画のセクター数は 0x1E の4バイトに入る。
        /// </summary>
        private static Layout? FromHardBoot(Disk disk)
        {
            byte[] boot = disk.Boot;
            if (boot.Length < 0x22 || boot[0] != 0x60) return null;
            int Big(int offset) => BinaryPrimitives.ReadUInt16BigEndian(boot.AsSpan(offset));
            long total = Big(0x1A) != 0 ? Big(0x1A) : BinaryPrimitives.ReadUInt32BigEndian(boot.AsSpan(0x1E));
            if (total > int.MaxValue) return null;
            var layout = new Layout(Big(0x12), boot[0x14], Big(0x16), boot[0x15], Big(0x18), (int)total, boot[0x1D], 1, 1);
            return layout.SectorSize is 256 or 512 or 1024 or 2048 && int.IsPow2(layout.ClusterSectors) && layout.Reserved >= 1 &&
                layout.Fats is 1 or 2 && layout.RootEntries >= 1 && layout.FatSectors >= 1 && layout.TotalSectors > layout.DataStart
                ? layout : null;
        }

        private static bool IsValid(Layout layout) => layout.SectorSize is 256 or 512 or 1024 or 2048 &&
                int.IsPow2(layout.ClusterSectors) && layout.Reserved is >= 1 and <= 64 && layout.Fats is 1 or 2 &&
                layout.RootEntries is >= 1 and <= 1024 && layout.FatSectors is >= 1 and <= 32 &&
                layout.SectorsPerTrack is >= 1 and <= 36 && layout.Heads is 1 or 2 && layout.TotalSectors > layout.DataStart;

        private static Layout? FromShape(Disk disk) => disk.Shape switch
        {
            (1024, 8, _) => new(1024, 1, 1, 2, 192, 1232, 2, 8, 2),
            // FAT が2部の 2HDE と1部だけの 2HS がある。FAT の先頭の値で見分ける。
            (1024, 9, _) => new(1024, 1, 1, disk.Linear(1, 1024, 9, 2) is [0xFB, ..] ? 1 : 2, 192, 1440, 3, 9, 2),
            (512, 15, _) => new(512, 1, 1, 2, 224, 2400, 7, 15, 2),
            (512, 18, _) => new(512, 1, 1, 2, 224, 2880, 9, 18, 2),
            (512, 9, > 90) => new(512, 2, 1, 2, 112, 1440, 3, 9, 2),
            (512, 8, > 90) => new(512, 2, 1, 2, 112, 1280, 2, 8, 2),
            (512, 9, _) => new(512, 2, 1, 2, 112, 720, 2, 9, 2),
            (512, 8, _) => new(512, 2, 1, 2, 112, 640, 1, 8, 2),
            _ => null
        };

        private static byte[]? ReadSectors(Disk disk, Layout layout, int start, int count) =>
            disk.Run(start, count, layout.SectorSize, layout.SectorsPerTrack, layout.Heads);

        /// <summary>
        /// 次のクラスター番号を読む。終端の値と、表の外は EndOfChain にする。
        /// FAT12 は MS-DOS と同じ詰め方、Human68k の FAT16 は上位バイトが先。
        /// </summary>
        private int Next(int cluster)
        {
            bool wide = _layout.Clusters >= Fat16Clusters;
            int offset = wide ? cluster * 2 : cluster * 3 / 2;
            if (offset + 1 >= _fat.Length) return EndOfChain;
            if (wide)
            {
                int value = BinaryPrimitives.ReadUInt16BigEndian(_fat.AsSpan(offset));
                return value >= 0xFFF8 ? EndOfChain : value;
            }
            int pair = U16(_fat, offset), next = (cluster & 1) == 0 ? pair & 0xFFF : pair >> 4;
            return next >= 0xFF8 ? EndOfChain : next;
        }

        /// <summary>クラスターのつながりをたどって読む。size が null なら終端まで、そうでなければ size バイトを返す。</summary>
        private byte[] ReadChain(int cluster, long? size)
        {
            if (size > Array.MaxLength) throw new InvalidDataException("ディスクイメージ内のファイルが大きすぎます");
            var data = new MemoryStream();
            for (int count = 0; size == null || data.Length < size;)
            {
                if (size == null && cluster == EndOfChain) break;
                // 番号が続いているクラスターは1回で読む。
                int first = cluster, run = 0;
                do
                {
                    if (cluster < 2 || cluster >= _layout.Clusters + 2 || ++count > _layout.Clusters)
                        throw new InvalidDataException("ディスクイメージ内のファイルのつながりが壊れています");
                    run++;
                    cluster = Next(cluster);
                }
                while (cluster == first + run && (size == null || data.Length + (long)run * _layout.ClusterSize < size));
                data.Write(ReadSectors(_disk, _layout, _layout.DataStart + (first - 2) * _layout.ClusterSectors, run * _layout.ClusterSectors)
                    ?? throw new InvalidDataException("ディスクイメージに記録されていないセクターがあります"));
            }
            if (size != null) data.SetLength(size.Value);
            return data.ToArray();
        }

        private void ReadFolder(byte[] directory, string prefix, int depth)
        {
            for (int offset = 0; offset + 32 <= directory.Length; offset += 32)
            {
                // 0 で始まる項目より後ろは使っていない。削除済み・自分と親のフォルダー・ボリューム名と長い名前の項目は飛ばす。
                byte[] entry = directory[offset..(offset + 32)];
                if (entry[0] == 0) break;
                byte attribute = entry[11];
                if (entry[0] is 0xE5 or (byte)'.' || (attribute & 0x08) != 0) continue;
                if (entry[0] == 0x05) entry[0] = 0xE5;
                if (entry.AsSpan(0, 11).ContainsAnyInRange((byte)0, (byte)0x1F) && entry[0] != 0xE5) continue;

                string name = ReadName(entry);
                if (name.Length == 0) continue;
                string key = prefix + name;
                int cluster = U16(entry, 0x1A);
                long size = U32(entry, 0x1C);
                DateTime time = ReadTime(U16(entry, 0x18), U16(entry, 0x16));
                if ((attribute & 0x10) == 0)
                {
                    // ディスクに入りきらない大きさの項目は、管理情報ではないデータを読んだもの。
                    if (size > (long)_layout.Clusters * _layout.ClusterSize) continue;
                    _items.Add(new Item(key, false, size, time, () => ReadChain(cluster, size)));
                    continue;
                }
                _items.Add(new Item(key, true, 0, time, () => []));
                if (depth >= MaxFolderDepth || !_folders.Add(cluster)) continue;
                byte[] child;
                // 壊れたフォルダーは空として見せ、ほかの項目は読めるようにする。
                try { child = ReadChain(cluster, null); } catch (InvalidDataException) { continue; }
                // フォルダーの中身は必ず自分自身「.」で始まる。違えば壊れた項目が別のデータを指しているので、たどらない。
                if (child.AsSpan().StartsWith(".          "u8)) ReadFolder(child, key + "\\", depth + 1);
            }
        }

        /// <summary>
        /// 名前を読む。Human68k は8文字を超える分（最大10文字）を予約領域の 0x0C から続ける。
        /// Windows も同じ場所を別の目的に使うが、その値は 0x0C が空白より小さいので見分けられる。
        /// </summary>
        private static string ReadName(byte[] entry)
        {
            ReadOnlySpan<byte> stem = entry.AsSpan(0, 8), extra = entry.AsSpan(12, 10);
            int length = extra.IndexOf((byte)0) is int end and >= 0 ? end : extra.Length;
            bool extended = entry[7] != ' ' && length > 0 && !extra[..length].ContainsAnyInRange((byte)0, (byte)0x20) &&
                !extra[length..].ContainsAnyExcept((byte)0);
            return JoinName(extended ? [.. stem, .. extra[..length]] : stem.TrimEnd((byte)' '), entry.AsSpan(8, 3));
        }

        private static DateTime ReadTime(int date, int time)
        {
            try
            {
                return date == 0 ? DateTime.MinValue : new DateTime(1980 + (date >> 9), (date >> 5) & 15, date & 31,
                    time >> 11, (time >> 5) & 63, Math.Min((time & 31) * 2, 59), DateTimeKind.Local);
            }
            catch (ArgumentOutOfRangeException) { return DateTime.MinValue; }
        }
    }

    /// <summary>
    /// N88-BASIC のディスク。1項目16バイトの一覧と、1バイトずつのつながりの表（3部）を決まったトラックに持つ。
    /// 大きさは256バイト単位でしか記録されず、日時はない。
    /// </summary>
    private static class N88Volume
    {
        private const int SectorSize = 256;

        /// <summary>管理トラック、1トラックのセクター数、クラスターのセクター数と数、一覧の最後のセクター、表の最初のセクター。</summary>
        private sealed record Layout(int ManagedTrack, int TrackSectors, int ClusterSectors, int Clusters, int DirectoryEnd, int TableStart);

        private static readonly Layout[] Layouts =
        [
            new(37, 16, 8, 160, 12, 14),   // 2D
            new(80, 16, 16, 160, 12, 14),  // 2DD
            new(70, 26, 26, 154, 22, 24)   // 2HD
        ];

        /// <summary>N88-BASIC として読めれば項目を返し、違えば null を返す。</summary>
        public static List<Item>? TryRead(Disk disk)
        {
            foreach (var layout in Layouts)
                for (int copy = 0; copy < 3; copy++)
                    if (disk.Sector(layout.ManagedTrack, layout.TableStart + copy) is { Length: SectorSize } table && IsTable(table, layout))
                        return ReadDirectory(disk, layout, table);
            return null;
        }

        /// <summary>管理トラック自身が予約済みで、ほかの値もすべてあり得るものか。</summary>
        private static bool IsTable(byte[] table, Layout layout)
        {
            int perTrack = layout.TrackSectors / layout.ClusterSectors;
            for (int i = 0; i < perTrack; i++)
                if (table[layout.ManagedTrack * perTrack + i] != 0xFE) return false;
            return table.Take(layout.Clusters).All(value => value < layout.Clusters || value >= 0xFE ||
                value >= 0xC0 && value <= 0xC0 + layout.ClusterSectors);
        }

        private static List<Item> ReadDirectory(Disk disk, Layout layout, byte[] table)
        {
            var items = new List<Item>();
            for (int number = 1; number <= layout.DirectoryEnd; number++)
            {
                if (disk.Sector(layout.ManagedTrack, number) is not { Length: SectorSize } sector) continue;
                for (int offset = 0; offset < SectorSize; offset += 16)
                {
                    // 先頭が 0xFF なら以後は未使用、0 なら削除済み。
                    if (sector[offset] == 0xFF) return items;
                    if (sector[offset] == 0) continue;
                    string name = JoinName(sector.AsSpan(offset, 6).TrimEnd((byte)' '), sector.AsSpan(offset + 6, 3).TrimEnd((byte)' '));
                    var chain = ReadChain(table, sector[offset + 10], layout);
                    if (name.Length == 0 || chain == null) continue;
                    items.Add(new Item(name, false, (long)chain.Count * SectorSize, DateTime.MinValue, () => ReadSectors(disk, chain)));
                }
            }
            return items;
        }

        /// <summary>使っているセクターを順に並べる。最後のクラスターの値が、そこで使ったセクター数（0xC0 を足した値）になる。</summary>
        private static List<(int Track, int Number)>? ReadChain(byte[] table, int cluster, Layout layout)
        {
            var sectors = new List<(int, int)>();
            for (int count = 0; count <= layout.Clusters; count++)
            {
                if (cluster >= layout.Clusters) return null;
                int next = table[cluster];
                bool last = next >= 0xC0;
                if (next >= 0xFE) return null;
                int first = cluster * layout.ClusterSectors, used = last ? next - 0xC0 : layout.ClusterSectors;
                for (int i = 0; i < used; i++)
                    sectors.Add(((first + i) / layout.TrackSectors, (first + i) % layout.TrackSectors + 1));
                if (last) return sectors;
                cluster = next;
            }
            return null;
        }

        private static byte[] ReadSectors(Disk disk, List<(int Track, int Number)> sectors)
        {
            var data = new byte[sectors.Count * SectorSize];
            for (int i = 0; i < sectors.Count; i++)
            {
                if (disk.Sector(sectors[i].Track, sectors[i].Number) is not { Length: SectorSize } sector)
                    throw new InvalidDataException("ディスクイメージに記録されていないセクターがあります");
                sector.CopyTo(data, i * SectorSize);
            }
            return data;
        }
    }
}

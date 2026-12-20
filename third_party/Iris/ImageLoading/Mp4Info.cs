using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Iris.Imaging;

/// <summary>One track of an MP4 / QuickTime file: codec, size and the bytes of all its samples.</summary>
public sealed record Mp4Track(string Handler, string Codec, double Seconds, long Bytes, long Samples)
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int Channels { get; init; }
    public int SampleRate { get; init; }
    public int BitDepth { get; init; }
    public string? Chroma { get; init; }
    public int Primaries { get; init; }
    public int Transfer { get; init; }
    public int Matrix { get; init; }
    public bool? FullRange { get; init; }
    public bool HasMasteringDisplay { get; init; }
    public int MaxCll { get; init; }
    public int MaxFall { get; init; }
    public bool DolbyVision { get; init; }
    public int Rotation { get; init; }
    public string? Language { get; init; }
    public string? Name { get; init; }
    public string? Profile { get; init; }
    /// <summary>Codec profile and level, e.g. "High L4.1".</summary>
    public string? CodecProfile { get; init; }
    /// <summary>Pixel aspect ratio such as "10:11" when it is not square.</summary>
    public string? PixelAspect { get; init; }

    /// <summary>Bits per second from the sample sizes; 0 when unknown.</summary>
    public double Bitrate => Seconds > 0 && Bytes > 0 ? Bytes * 8 / Seconds : 0;

    public double FrameRate => Seconds > 0 && Samples > 0 ? Samples / Seconds : 0;
}

/// <summary>Tracks, duration, tags and writing software read from the boxes of an MP4 / MOV / M4V / 3GP file.</summary>
public sealed record Mp4Info(double Seconds, IReadOnlyList<Mp4Track> Tracks, string? Encoder, ReadOnlyMemory<byte> Xmp)
{
    private const long MaxSizeTable = 64L * 1024 * 1024;

    public DateTime? Created { get; init; }
    public string? Brand { get; init; }
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    public static bool IsMp4Extension(string extension) =>
        extension.ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" or ".3gp" or ".3g2" or ".m4a" or ".qt";

    public static Mp4Info? Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
        return Read(file);
    }

    public static Mp4Info? Read(Stream file)
    {
        var state = new State();
        bool found = false;
        foreach (var (type, start, end) in Boxes(file, 0, file.Length).ToList())
        {
            if (type == "moov") { found = true; Moov(file, start, end, state); }
            else if (type == "uuid" && end - start > 16) Uuid(file, start, end, state);
            else if (type == "ftyp" && end - start >= 4) state.Brand = Encoding.Latin1.GetString(ReadBytes(file, start, start + 4)).Trim();
        }
        if (!found) return null;
        string? encoder = state.Tags.GetValueOrDefault("encoder") ?? state.Tags.GetValueOrDefault("software");
        return new Mp4Info(state.Seconds, state.Tracks, encoder, state.Xmp)
        {
            Created = state.Created, Brand = state.Brand, Tags = state.Tags,
        };
    }

    private sealed class State
    {
        public double Seconds;
        public DateTime? Created;
        public string? Brand;
        public readonly List<Mp4Track> Tracks = [];
        public readonly Dictionary<string, string> Tags = new(StringComparer.Ordinal);
        public readonly List<string> Keys = [];
        public byte[] Xmp = [];
    }

    private static readonly byte[] XmpUuid = Convert.FromHexString("BE7ACFCB97A942E89C71999491E3AFAC");

    private static IEnumerable<(string Type, long Start, long End)> Boxes(Stream file, long start, long end)
    {
        long position = start;
        var header = new byte[16];
        for (int count = 0; count < 100_000 && position + 8 <= end; count++)
        {
            file.Position = position;
            file.ReadExactly(header, 0, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            string type = Encoding.Latin1.GetString(header, 4, 4);
            long body = position + 8;
            if (size == 1)
            {
                if (position + 16 > end) yield break;
                file.ReadExactly(header, 8, 8);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                body = position + 16;
            }
            else if (size == 0) size = end - position;
            if (size < body - position || position + size > end) yield break;
            yield return (type, body, position + size);
            position += size;
        }
    }

    private static byte[] ReadBytes(Stream file, long start, long end, int max = 4 * 1024 * 1024)
    {
        long length = Math.Min(end - start, max);
        if (length <= 0) return [];
        var data = new byte[length];
        file.Position = start;
        file.ReadExactly(data);
        return data;
    }

    private static readonly DateTime Epoch1904 = new(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime? Mac(ulong seconds) =>
        seconds is > 0 and < 200UL * 365 * 86400 ? Epoch1904.AddSeconds(seconds) : null;

    private static void Moov(Stream file, long start, long end, State state)
    {
        foreach (var (type, body, stop) in Boxes(file, start, end).ToList())
        {
            switch (type)
            {
                case "mvhd":
                    var header = ReadBytes(file, body, stop, 32);
                    if (header.Length >= 20 && header[0] == 0)
                    {
                        state.Created = Mac(BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4)));
                        state.Seconds = Ratio(BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16)), BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(12)));
                    }
                    else if (header.Length >= 32 && header[0] == 1)
                    {
                        state.Created = Mac(BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(4)));
                        state.Seconds = Ratio((long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(24)), BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20)));
                    }
                    break;
                case "trak":
                    if (Track(file, body, stop) is { } track) state.Tracks.Add(track);
                    break;
                case "udta":
                    Metadata(file, body, stop, state, 0);
                    break;
                case "meta":
                    Metadata(file, MetaBody(file, body, stop), stop, state, 0);
                    break;
                case "uuid":
                    Uuid(file, body, stop, state);
                    break;
            }
        }
    }

    /// <summary>MP4 'meta' is a full box (4 more bytes); QuickTime's is not.</summary>
    private static long MetaBody(Stream file, long body, long stop)
    {
        var peek = ReadBytes(file, body, Math.Min(stop, body + 8), 8);
        return peek.Length == 8 && peek.AsSpan(4, 4).SequenceEqual("hdlr"u8) ? body : body + 4;
    }

    private static void Uuid(Stream file, long start, long end, State state)
    {
        var id = ReadBytes(file, start, Math.Min(end, start + 16));
        if (id.AsSpan().SequenceEqual(XmpUuid)) state.Xmp = ReadBytes(file, start + 16, end);
    }

    private static readonly Dictionary<string, string> TagNames = new(StringComparer.Ordinal)
    {
        ["©too"] = "encoder", ["©swr"] = "software", ["©enc"] = "encoder", ["©nam"] = "title",
        ["©day"] = "date", ["©ART"] = "artist", ["©cmt"] = "comment", ["©des"] = "comment",
        ["©xyz"] = "location", ["©mak"] = "make", ["©mod"] = "model", ["©cpy"] = "copyright",
        ["desc"] = "comment", ["cprt"] = "copyright",
        ["com.apple.quicktime.make"] = "make", ["com.apple.quicktime.model"] = "model",
        ["com.apple.quicktime.software"] = "software", ["com.apple.quicktime.creationdate"] = "date",
        ["com.apple.quicktime.location.ISO6709"] = "location", ["com.apple.quicktime.title"] = "title",
        ["com.apple.quicktime.description"] = "comment", ["com.android.version"] = "android",
        ["com.android.manufacturer"] = "make", ["com.android.model"] = "model",
    };

    private static void Metadata(Stream file, long start, long end, State state, int depth)
    {
        if (depth > 4) return;
        foreach (var (type, body, stop) in Boxes(file, start, end).ToList())
        {
            if (type == "meta") Metadata(file, MetaBody(file, body, stop), stop, state, depth + 1);
            else if (type is "ilst" or "udta") Metadata(file, body, stop, state, depth + 1);
            else if (type == "XMP_") state.Xmp = ReadBytes(file, body, stop);
            else if (type == "keys") Keys(file, body, stop, state);
            else
            {
                string? name = null;
                var raw = Encoding.Latin1.GetBytes(type);
                int index = BinaryPrimitives.ReadInt32BigEndian(raw);
                if (index >= 1 && index <= state.Keys.Count) name = state.Keys[index - 1];
                name ??= type;
                if (TagNames.TryGetValue(name, out var tag) && !state.Tags.ContainsKey(tag) && Text(file, body, stop) is { } value)
                    state.Tags[tag] = value;
            }
        }
    }

    private static void Keys(Stream file, long start, long end, State state)
    {
        var data = ReadBytes(file, start, end, 64 * 1024);
        if (data.Length < 8) return;
        int count = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4));
        int p = 8;
        for (int i = 0; i < count && p + 8 <= data.Length; i++)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p));
            if (size < 8 || p + size > data.Length) break;
            state.Keys.Add(Encoding.UTF8.GetString(data, p + 8, size - 8));
            p += size;
        }
    }

    private static string? Text(Stream file, long start, long end)
    {
        var data = ReadBytes(file, start, end, 4096);
        ReadOnlySpan<byte> text;
        if (data.Length >= 16 && data.AsSpan(4, 4).SequenceEqual("data"u8))
        {
            int kind = (int)(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8)) & 0xFFFFFF);
            if (kind is not (1 or 2 or 0)) return null;
            text = data.AsSpan(16);
        }
        else if (data.Length >= 4)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(data);
            text = data.AsSpan(4, Math.Min(length, data.Length - 4));
        }
        else return null;
        string value = Encoding.UTF8.GetString(text).Trim('\0', ' ');
        return value.Length == 0 || value.Length > 300 ? null : value;
    }

    private static double Ratio(long duration, long timescale) => timescale > 0 ? duration / (double)timescale : 0;

    private static string? Language(ushort packed)
    {
        if (packed is 0 or 0x7FFF || packed < 0x400) return null;
        var chars = new[] { (char)(((packed >> 10) & 31) + 0x60), (char)(((packed >> 5) & 31) + 0x60), (char)((packed & 31) + 0x60) };
        string code = new(chars);
        return code is "und" ? null : code;
    }

    private static string? Join(string? a, string? b) => a is null && b is null ? null : string.Join(" ", new[] { a, b }.Where(part => part is not null));

    private static Mp4Track? Track(Stream file, long start, long end)
    {
        string handler = "", codec = "";
        double seconds = 0;
        long bytes = 0, samples = 0;
        int width = 0, height = 0, channels = 0, rate = 0, rotation = 0, depth = 0, primaries = 0, transfer = 0, matrix = 0, maxCll = 0, maxFall = 0;
        bool? fullRange = null;
        bool mastering = false, dolby = false;
        string? language = null, name = null, chroma = null, profile = null, codecProfile = null, pixelAspect = null;

        void SampleEntry(long entryStart, long entryEnd)
        {
            long children = handler == "vide" ? entryStart + 86 : entryStart + 36;
            if (handler == "soun")
            {
                var head = ReadBytes(file, entryStart, entryEnd, 40);
                if (head.Length >= 18) children += BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(16)) switch { 1 => 16, 2 => 36, _ => 0 };
            }
            if (children >= entryEnd) return;
            foreach (var (type, body, stop) in Boxes(file, children, entryEnd).ToList())
            {
                var data = ReadBytes(file, body, stop, 64);
                switch (type)
                {
                    case "colr" when data.Length >= 11 && data.AsSpan(0, 4).SequenceEqual("nclx"u8):
                    case "colr" when data.Length >= 10 && data.AsSpan(0, 4).SequenceEqual("nclc"u8):
                        primaries = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
                        transfer = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
                        matrix = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(8));
                        if (data.Length >= 11 && data.AsSpan(0, 4).SequenceEqual("nclx"u8)) fullRange = (data[10] & 0x80) != 0;
                        break;
                    case "hvcC" when data.Length >= 19:
                        codecProfile = Join((data[1] & 0x1F) switch { 1 => "Main", 2 => "Main 10", 3 => "Main Still", 4 => "RExt", _ => null }, data[12] > 0 ? $"L{data[12] / 30.0:0.#}" : null);
                        chroma = (data[16] & 3) switch { 0 => "4:0:0", 1 => "4:2:0", 2 => "4:2:2", _ => "4:4:4" };
                        depth = (data[17] & 7) + 8;
                        break;
                    case "avcC" when data.Length >= 4:
                        codecProfile = Join(data[1] switch { 66 => "Baseline", 77 => "Main", 88 => "Extended", 100 => "High", 110 => "High 10", 122 => "High 4:2:2", 244 => "High 4:4:4", _ => null }, data[3] > 0 ? $"L{data[3] / 10.0:0.#}" : null);
                        depth = data[1] is 110 or 122 or 244 ? 0 : 8;
                        break;
                    case "av1C" when data.Length >= 3:
                        codecProfile = Join((data[1] >> 5) switch { 0 => "Main", 1 => "High", 2 => "Professional", _ => null }, null);
                        depth = (data[2] & 0x40) == 0 ? 8 : (data[2] & 0x20) != 0 ? 12 : 10;
                        chroma = (data[2] & 0x18) switch { 0x18 => "4:2:0", 0x10 => "4:2:2", 0x00 => "4:4:4", _ => null };
                        break;
                    case "vpcC" when data.Length >= 7:
                        depth = data[6] >> 4;
                        break;
                    case "pasp" when data.Length >= 8:
                        uint h = BinaryPrimitives.ReadUInt32BigEndian(data), v = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4));
                        if (h > 0 && v > 0 && h != v) pixelAspect = $"{h}:{v}";
                        break;
                    case "mdcv":
                        mastering = true;
                        break;
                    case "clli" when data.Length >= 4:
                        maxCll = BinaryPrimitives.ReadUInt16BigEndian(data);
                        maxFall = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2));
                        break;
                    case "dvcC" or "dvvC" or "dvwC":
                        dolby = true;
                        if (data.Length >= 4) profile = $"Dolby Vision プロファイル {(data[2] >> 1) & 0x7F}";
                        break;
                }
            }
        }

        void Walk(long from, long to, int level)
        {
            if (level > 6) return;
            foreach (var (type, body, stop) in Boxes(file, from, to).ToList())
            {
                switch (type)
                {
                    case "mdia": case "minf": case "stbl":
                        Walk(body, stop, level + 1);
                        break;
                    case "tkhd":
                        var tkhd = ReadBytes(file, body, stop, 96);
                        int matrixAt = tkhd.Length > 0 && tkhd[0] == 1 ? 52 : 40;
                        if (tkhd.Length >= matrixAt + 36)
                        {
                            int a = BinaryPrimitives.ReadInt32BigEndian(tkhd.AsSpan(matrixAt));
                            int b = BinaryPrimitives.ReadInt32BigEndian(tkhd.AsSpan(matrixAt + 4));
                            rotation = (a, b) switch
                            {
                                (0, > 0) => 90,
                                (< 0, 0) => 180,
                                (0, < 0) => 270,
                                _ => 0,
                            };
                        }
                        break;
                    case "mdhd":
                        var header = ReadBytes(file, body, stop, 40);
                        if (header.Length >= 22 && header[0] == 0)
                        {
                            seconds = Ratio(BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16)), BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(12)));
                            language = Language(BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(20)));
                        }
                        else if (header.Length >= 34 && header[0] == 1)
                        {
                            seconds = Ratio((long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(24)), BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20)));
                            language = Language(BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(32)));
                        }
                        break;
                    case "hdlr":
                        var hdlr = ReadBytes(file, body, stop, 256);
                        if (hdlr.Length >= 12) handler = Encoding.Latin1.GetString(hdlr, 8, 4);
                        if (hdlr.Length > 24)
                        {
                            var label = hdlr.AsSpan(24);
                            if (label.Length > 0 && label[0] == label.Length - 1) label = label[1..];
                            string text = Encoding.UTF8.GetString(label).Trim('\0', ' ');
                            if (text.Length > 0 && !text.EndsWith("Handler", StringComparison.OrdinalIgnoreCase)) name = text;
                        }
                        break;
                    case "stsd":
                        var entry = ReadBytes(file, body, stop, 64);
                        if (entry.Length >= 16)
                        {
                            codec = Encoding.Latin1.GetString(entry, 12, 4);
                            long entryStart = body + 8;
                            long entryEnd = Math.Min(stop, entryStart + BinaryPrimitives.ReadUInt32BigEndian(entry.AsSpan(8)));
                            if (handler == "vide" && entry.Length >= 16 + 28)
                            {
                                width = BinaryPrimitives.ReadUInt16BigEndian(entry.AsSpan(16 + 24));
                                height = BinaryPrimitives.ReadUInt16BigEndian(entry.AsSpan(16 + 26));
                            }
                            else if (handler == "soun" && entry.Length >= 16 + 28)
                            {
                                channels = BinaryPrimitives.ReadUInt16BigEndian(entry.AsSpan(16 + 16));
                                rate = BinaryPrimitives.ReadUInt16BigEndian(entry.AsSpan(16 + 24));
                            }
                            if (handler is "vide" or "soun") SampleEntry(entryStart, entryEnd);
                        }
                        break;
                    case "stsz":
                        var sizes = ReadBytes(file, body, Math.Min(stop, body + 12), 12);
                        if (sizes.Length < 12) break;
                        uint uniform = BinaryPrimitives.ReadUInt32BigEndian(sizes.AsSpan(4));
                        samples = BinaryPrimitives.ReadUInt32BigEndian(sizes.AsSpan(8));
                        if (uniform != 0) bytes = uniform * samples;
                        else if (samples * 4 <= Math.Min(stop - body - 12, MaxSizeTable))
                        {
                            file.Position = body + 12;
                            var buffer = new byte[64 * 1024];
                            long left = samples * 4;
                            while (left > 0)
                            {
                                int read = (int)Math.Min(buffer.Length, left);
                                file.ReadExactly(buffer, 0, read);
                                for (int i = 0; i < read; i += 4) bytes += BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(i));
                                left -= read;
                            }
                        }
                        break;
                }
            }
        }

        Walk(start, end, 0);
        if (handler.Length == 0) return null;
        return new Mp4Track(handler, codec, seconds, bytes, samples)
        {
            Width = width, Height = height, Channels = channels, SampleRate = rate, BitDepth = depth, Chroma = chroma,
            Primaries = primaries, Transfer = transfer, Matrix = matrix, FullRange = fullRange, HasMasteringDisplay = mastering,
            MaxCll = maxCll, MaxFall = maxFall, DolbyVision = dolby, Rotation = rotation, Language = language, Name = name,
            Profile = profile, CodecProfile = codecProfile, PixelAspect = pixelAspect,
        };
    }
}

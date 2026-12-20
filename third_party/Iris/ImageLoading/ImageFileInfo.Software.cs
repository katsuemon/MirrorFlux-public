using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Iris.Imaging;

public sealed partial record ImageFileInfo
{
    private const int MaxMetadataBytes = 4 * 1024 * 1024;
    private const int PngTailBytes = 256 * 1024;

    /// <summary>The application that wrote this file: EXIF/PNG Software, else the last XMP history agent.</summary>
    public string? Software { get; init; }

    /// <summary>XMP CreatorTool: the application the document was first created with.</summary>
    public string? CreatorTool { get; init; }

    /// <summary>The software shown and filtered on: <see cref="Software"/>, else <see cref="CreatorTool"/>.</summary>
    public string? Application => Software ?? CreatorTool;

    /// <summary>Software name with its version and platform removed, e.g. "Adobe Photoshop".</summary>
    public static string SoftwareFamily(string software)
    {
        var words = software.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int count = 0;
        foreach (var word in words)
        {
            if (char.IsDigit(word[0]) || word[0] == '(' || word is "CC" ||
                (word.Length > 1 && word[0] is 'v' or 'V' or 'r' or 'R' && char.IsDigit(word[1])) ||
                (word.Length > 2 && word.StartsWith("CS", StringComparison.Ordinal) && char.IsDigit(word[2])) || word == "CS")
                break;
            count++;
        }
        return count == 0 ? software : string.Join(' ', words, 0, count);
    }

    private static ImageFileInfo WithExif(ImageFileInfo info, ReadOnlySpan<byte> tiff)
    {
        if (TiffText(tiff, 305) is not { } software) return info;
        // Phones write only the OS version ("26.0.1"): name it by the maker.
        if (Regex.IsMatch(software, @"^[0-9][0-9.]*$") && TiffText(tiff, 271) is { } make)
            software = make.Equals("Apple", StringComparison.OrdinalIgnoreCase) ? $"iOS {software}" : $"{make} {software}";
        return info with { Software = software };
    }

    private static ImageFileInfo WithSoftware(ImageFileInfo info, string? text) =>
        Clean(text) is { } software ? info with { Software = software } : info;

    private static ImageFileInfo WithXmp(ImageFileInfo info, ReadOnlySpan<byte> xmp)
    {
        if (xmp.Length == 0) return info;
        string text = Encoding.UTF8.GetString(xmp);
        string? creator = XmpValues(text, "CreatorTool").FirstOrDefault();
        string? agent = XmpValues(text, "softwareAgent").LastOrDefault();
        return info with
        {
            CreatorTool = info.CreatorTool ?? creator,
            Software = info.Software ?? (agent != creator ? agent : null),
        };
    }

    private static IEnumerable<string> XmpValues(string xmp, string name)
    {
        foreach (Match match in Regex.Matches(xmp,
            $@"(?:\b\w+:)?{name}\s*=\s*(?:""([^""]*)""|'([^']*)')|<(?:\w+:)?{name}>\s*([^<]*?)\s*</", RegexOptions.CultureInvariant))
        {
            string raw = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
            if (Clean(WebUtility.HtmlDecode(raw)) is { } value) yield return value;
        }
    }

    /// <summary>"Adobe Photoshop 22.5 (Windows)": EXIF and XMP stop at the minor version.</summary>
    private static readonly Regex PhotoshopVersion = new(@"^(Adobe Photoshop )(\d+)\.(\d+)(?![\d.])", RegexOptions.CultureInvariant);

    /// <summary>Adds the patch number, only when the version Photoshop stored is the same release.</summary>
    private static string? WithPatch(string? software, (int Major, int Minor, int Patch) full) => software is null ? null :
        PhotoshopVersion.Replace(software, match => match.Groups[2].Value == full.Major.ToString() && match.Groups[3].Value == full.Minor.ToString()
            ? $"{match.Value}.{full.Patch}" : match.Value);

    /// <summary>psVersion of the "cinf" block, which follows the layers. Only block headers are read, not the layers.</summary>
    private static (int Major, int Minor, int Patch)? ReadCompositorVersion(Stream file, bool large)
    {
        long Length() => large ? (long)U32(file) << 32 | U32(file) : U32(file);
        if (file.Length - file.Position < 8) return null;
        long length = Length(), end = file.Position + length;
        if (length < 8 || end > file.Length) return null;
        length = Length();
        if (length < 0 || length > end - file.Position - 4) return null;
        file.Position += length;
        length = U32(file);
        if (length > end - file.Position) return null;
        file.Position += length;
        for (int block = 0; block < 256 && end - file.Position >= 12; block++)
        {
            if (U32(file) is not (0x3842494d or 0x38423634)) return null;
            uint key = U32(file);
            length = U32(file);
            // Some PSB blocks have 8-byte lengths; the first half is zero and no block signature follows it.
            if (large && length == 0 && end - file.Position >= 4)
            {
                uint low = U32(file);
                if (low is 0x3842494d or 0x38423634) file.Position -= 4;
                else length = low;
            }
            if (length > end - file.Position) return null;
            if (key == 0x63696e66)
            {
                if (length > 65536) return null;
                var data = new byte[length];
                file.ReadExactly(data);
                int at = data.AsSpan().IndexOf("psVersion"u8);
                if (at < 0) return null;
                var version = data.AsSpan(at);
                int major = Number(version, "majorlong"u8), minor = Number(version, "minorlong"u8), patch = Number(version, "fixlong"u8);
                return major < 0 || minor < 0 || patch is < 0 or > 999 ? null : (major, minor, patch);
            }
            file.Position = Math.Min(end, file.Position + (length + 3 & ~3L));
        }
        return null;

        static int Number(ReadOnlySpan<byte> data, ReadOnlySpan<byte> name)
        {
            int at = data.IndexOf(name);
            return at < 0 || data.Length - at - name.Length < 4 ? -1 : BinaryPrimitives.ReadInt32BigEndian(data[(at + name.Length)..]);
        }
    }

    private static string? Clean(string? text)
    {
        if (text is null) return null;
        var builder = new StringBuilder(text.Length);
        foreach (char c in text)
            if (!char.IsControl(c)) builder.Append(c);
        string value = builder.ToString().Trim();
        if (value.Length > 200) value = value[..200];
        return value.Length == 0 ? null : value;
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        if (end >= 0) bytes = bytes[..end];
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }

    private static ushort Get16(ReadOnlySpan<byte> s, bool le) =>
        le ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);

    private static uint Get32(ReadOnlySpan<byte> s, bool le) =>
        le ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s);

    private static bool TiffOrder(ReadOnlySpan<byte> header, out bool le)
    {
        le = header[0] == 'I' && header[1] == 'I';
        return (le || (header[0] == 'M' && header[1] == 'M')) && Get16(header[2..], le) == 42;
    }

    /// <summary>An ASCII value from IFD0 of an in-memory TIFF structure (EXIF).</summary>
    private static string? TiffText(ReadOnlySpan<byte> tiff, ushort wanted)
    {
        if (tiff.Length < 8 || !TiffOrder(tiff, out bool le)) return null;
        uint offset = Get32(tiff[4..], le);
        if (offset > tiff.Length - 2) return null;
        int count = Get16(tiff[(int)offset..], le);
        for (int i = 0, p = (int)offset + 2; i < count && p <= tiff.Length - 12; i++, p += 12)
        {
            if (Get16(tiff[p..], le) != wanted || Get16(tiff[(p + 2)..], le) is not (1 or 2 or 7)) continue;
            uint length = Get32(tiff[(p + 4)..], le);
            uint position = length <= 4 ? (uint)(p + 8) : Get32(tiff[(p + 8)..], le);
            if (length == 0 || position > tiff.Length || length > tiff.Length - position) return null;
            return Clean(DecodeText(tiff.Slice((int)position, (int)length)));
        }
        return null;
    }

    private static void ReadTiffSoftware(Stream file, ref ImageFileInfo info)
    {
        file.Position = 0;
        Span<byte> header = stackalloc byte[8];
        file.ReadExactly(header);
        if (!TiffOrder(header, out bool le)) return;
        uint offset = Get32(header[4..], le);
        if (offset > file.Length - 2) return;
        file.Position = offset;
        Span<byte> countBytes = stackalloc byte[2];
        file.ReadExactly(countBytes);
        int count = Get16(countBytes, le);
        if (count == 0 || offset + 2 + count * 12L > file.Length) return;
        var entries = new byte[count * 12];
        file.ReadExactly(entries);
        for (int p = 0; p < entries.Length; p += 12)
        {
            ushort tag = Get16(entries.AsSpan(p), le);
            if (tag is not (305 or 700)) continue;
            uint length = Get32(entries.AsSpan(p + 4), le);
            if (length == 0 || length > MaxMetadataBytes) continue;
            byte[] value;
            if (length <= 4) value = entries.AsSpan(p + 8, (int)length).ToArray();
            else
            {
                uint position = Get32(entries.AsSpan(p + 8), le);
                if (position > file.Length || length > file.Length - position) continue;
                value = new byte[length];
                file.Position = position;
                file.ReadExactly(value);
            }
            info = tag == 305 ? WithSoftware(info, DecodeText(value)) : WithXmp(info, value);
        }
    }

    private static void ReadWebPSoftware(Stream file, ref ImageFileInfo info)
    {
        file.Position = 12;
        Span<byte> header = stackalloc byte[8];
        for (int i = 0; i < 100_000 && file.Position + 8 <= file.Length; i++)
        {
            file.ReadExactly(header);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            long next = file.Position + size + (size & 1);
            bool exif = header[..4].SequenceEqual("EXIF"u8), xmp = header[..4].SequenceEqual("XMP "u8);
            if ((exif || xmp) && size <= MaxMetadataBytes && file.Position + size <= file.Length)
            {
                var data = new byte[size];
                file.ReadExactly(data);
                if (xmp) info = WithXmp(info, data);
                else info = WithExif(info, data.AsSpan().StartsWith("Exif\0\0"u8) ? data.AsSpan(6) : data);
            }
            file.Position = next;
        }
    }

    private const uint PngText = 0x74455874, PngZText = 0x7A545874, PngIText = 0x69545874, PngExif = 0x65584966;

    private static bool IsPngMetadata(uint kind) => kind is PngText or PngZText or PngIText or PngExif;

    private static ImageFileInfo ReadPngMetadata(ImageFileInfo info, uint kind, ReadOnlySpan<byte> data)
    {
        if (kind == PngExif) return WithExif(info, data);
        int zero = data.IndexOf((byte)0);
        if (zero is < 1 or > 79) return info;
        string keyword = Encoding.Latin1.GetString(data[..zero]);
        bool software = keyword.Equals("Software", StringComparison.OrdinalIgnoreCase);
        bool xmp = keyword == "XML:com.adobe.xmp";
        if (!software && !xmp) return info;
        var rest = data[(zero + 1)..];
        byte[]? text = null;
        bool utf8 = false;
        if (kind == PngText) text = rest.ToArray();
        else if (kind == PngZText) text = rest.Length > 1 ? Inflate(rest[1..]) : null;
        else
        {
            if (rest.Length < 2) return info;
            bool compressed = rest[0] == 1;
            var tail = rest[2..];
            for (int skip = 0; skip < 2; skip++)
            {
                int end = tail.IndexOf((byte)0);
                if (end < 0) return info;
                tail = tail[(end + 1)..];
            }
            text = compressed ? Inflate(tail) : tail.ToArray();
            utf8 = true;
        }
        if (text is null) return info;
        if (xmp) return WithXmp(info, text);
        return WithSoftware(info, utf8 ? Encoding.UTF8.GetString(text) : DecodeText(text));
    }

    private static byte[]? Inflate(ReadOnlySpan<byte> data)
    {
        try
        {
            using var input = new ZLibStream(new MemoryStream(data.ToArray()), CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                if (output.Length + read > MaxMetadataBytes) return null;
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
        catch (InvalidDataException) { return null; }
    }

    private const int SniffHead = 2 * 1024 * 1024, SniffTail = 512 * 1024;

    /// <summary>
    /// Formats without a simple metadata table (GIF, PDF/AI, EPS, SVG, HEIF, JPEG XR): an XMP packet in the start or end
    /// of the file, else the creator line those formats carry.
    /// </summary>
    private static void ReadSniffedSoftware(Stream file, string format, ref ImageFileInfo info)
    {
        var latin1 = Encoding.Latin1;
        int headLength = (int)Math.Min(file.Length, SniffHead);
        var head = new byte[headLength];
        file.Position = 0;
        file.ReadExactly(head);
        string text = latin1.GetString(head);
        if (file.Length > headLength)
        {
            long start = Math.Max(headLength, file.Length - SniffTail);
            var tail = new byte[file.Length - start];
            file.Position = start;
            file.ReadExactly(tail);
            text += latin1.GetString(tail);
        }

        int begin = text.IndexOf("<x:xmpmeta", StringComparison.Ordinal);
        if (begin >= 0)
        {
            int end = text.IndexOf("</x:xmpmeta>", begin, StringComparison.Ordinal);
            if (end > begin) info = WithXmp(info, latin1.GetBytes(text[begin..(end + 12)]));
        }
        if (info.Software is null && format is "HEIC" or "HEIF" or "AVIF")
        {
            for (int at = 0, tries = 0; tries < 8 && at < head.Length; tries++)
            {
                int exif = head.AsSpan(at).IndexOf("Exif\0\0"u8);
                if (exif < 0) break;
                at += exif + 6;
                info = WithExif(info, head.AsSpan(at));
                if (info.Software is not null) break;
            }
        }
        if (info.Application is not null) return;

        string? found = format switch
        {
            "PDF" or "AI" => Regex.Match(text, @"/Creator\s*\(([^)\\]{1,200})\)") is { Success: true } m ? m.Groups[1].Value : null,
            "EPS" or "PS" => Regex.Match(text, @"%%Creator:\s*([^\r\n]{1,200})") is { Success: true } m ? m.Groups[1].Value.Trim('(', ')', ' ') : null,
            "SVG" => SvgGenerator(Encoding.UTF8.GetString(head)),
            _ => null,
        };
        if (format != "SVG" && found is not null) found = Encoding.UTF8.GetString(latin1.GetBytes(found));
        if (Clean(found) is { } creator) info = info with { CreatorTool = creator };
    }

    private static string? SvgGenerator(string svg)
    {
        if (Regex.Match(svg, @"<!--\s*Generator:\s*([^,>]+?)\s*(?:,|-->)") is { Success: true } generator) return generator.Groups[1].Value;
        if (Regex.Match(svg, @"inkscape:version=""([0-9.]+)") is { Success: true } inkscape) return "Inkscape " + inkscape.Groups[1].Value;
        if (Regex.Match(svg, @"<!--\s*Created with ([^>]+?)\s*(?:\(|-->)") is { Success: true } created) return created.Groups[1].Value;
        return null;
    }

    private static void ReadMp4Software(Stream file, ref ImageFileInfo info)
    {
        if (Mp4Info.Read(file) is not { } mp4) return;
        if (!mp4.Xmp.IsEmpty) info = WithXmp(info, mp4.Xmp.Span);
        if (info.Software is null && Clean(mp4.Encoder) is { } encoder) info = info with { Software = encoder };
    }

    private static void ReadClipSoftware(Stream file, ref ImageFileInfo info)
    {
        string? version = null;
        try { version = ClipStudioReader.ReadFormatVersion(file); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException) { }
        info = info with { Software = version is null ? "CLIP STUDIO PAINT" : $"CLIP STUDIO PAINT（形式 {version}）" };
    }

    /// <summary>Text chunks after the image data: looks for them in the end of the file instead of walking every IDAT chunk.</summary>
    private static void ReadPngTail(Stream file, ref ImageFileInfo info)
    {
        long start = Math.Max(0, file.Length - PngTailBytes);
        if (start >= file.Position) start = file.Position;
        var tail = new byte[file.Length - start];
        file.Position = start;
        file.ReadExactly(tail);
        for (int i = 4; i + 8 <= tail.Length; i++)
        {
            uint kind = BinaryPrimitives.ReadUInt32BigEndian(tail.AsSpan(i));
            if (!IsPngMetadata(kind)) continue;
            uint size = BinaryPrimitives.ReadUInt32BigEndian(tail.AsSpan(i - 4));
            if (size > tail.Length - i - 8) continue;
            info = ReadPngMetadata(info, kind, tail.AsSpan(i + 4, (int)size));
            i += 7 + (int)size;
        }
    }
}

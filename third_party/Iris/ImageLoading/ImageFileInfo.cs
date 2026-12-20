using System.Buffers.Binary;
using System.IO;

namespace Iris.Imaging;

public sealed partial record ImageFileInfo(string Format, long? Bytes = null, string? ColorMode = null,
    int? BitsPerChannel = null, double? DpiX = null, double? DpiY = null)
{
    public EmbeddedColorProfile Profile { get; init; } = EmbeddedColorProfile.Unknown;

    public static ImageFileInfo Read(string path) =>
        Read(path, () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    public static ImageFileInfo Read(string path, Func<Stream> open)
    {
        string extension = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        var info = new ImageFileInfo(extension switch { "JPG" => "JPEG", "TIF" => "TIFF", _ => extension });
        try
        {
            using var file = open();
            info = info with { Bytes = file.Length };
            switch (info.Format)
            {
                case "PSD": case "PSB": ReadPhotoshop(file, ref info); break;
                case "JPEG": ReadJpeg(file, ref info); break;
                case "HEIC": case "HEIF": case "AVIF":
                    info = info with { Profile = HeifProfile.Read(file) };
                    ReadSniffedSoftware(file, info.Format, ref info);
                    break;
                case "TIFF": info = info with { Profile = ContainerProfiles.Tiff(file) }; ReadTiffSoftware(file, ref info); break;
                case "WEBP": info = info with { Profile = ContainerProfiles.WebP(file) }; ReadWebPSoftware(file, ref info); break;
                case "BMP": info = info with { Profile = ContainerProfiles.Bmp(file) }; break;
                case "PNG": ReadPng(file, ref info); break;
                case "MP4": case "M4V": case "MOV": case "QT": case "3GP": case "3G2": ReadMp4Software(file, ref info); break;
                case "CLIP": ReadClipSoftware(file, ref info); break;
                case "GIF": case "PDF": case "AI": case "EPS": case "PS": case "SVG": case "JXR": case "WDP": case "HDP":
                    ReadSniffedSoftware(file, info.Format, ref info); break;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return info;
    }

    private static ushort U16(Stream file)
    {
        Span<byte> bytes = stackalloc byte[2];
        file.ReadExactly(bytes);
        return BinaryPrimitives.ReadUInt16BigEndian(bytes);
    }

    private static uint U32(Stream file)
    {
        Span<byte> bytes = stackalloc byte[4];
        file.ReadExactly(bytes);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    private static void ReadPhotoshop(Stream file, ref ImageFileInfo info)
    {
        if (U32(file) != 0x38425053) return;
        int version = U16(file);
        if (version is not (1 or 2)) return;
        file.Position = 22;
        int depth = U16(file);
        string? mode = U16(file) switch { 0 => "Bitmap", 1 => "グレー", 2 => "インデックス", 3 => "RGB", 4 => "CMYK",
            7 => "マルチチャンネル", 8 => "ダブルトーン", 9 => "Lab", _ => null };
        info = info with { Format = version == 1 ? "PSD" : "PSB", ColorMode = mode, BitsPerChannel = depth };
        file.Seek(U32(file), SeekOrigin.Current);
        uint length = U32(file);
        long end = file.Position + length;
        if (end > file.Length) return;
        for (int block = 0; block < 512 && file.Position + 12 <= end; block++)
        {
            if (U32(file) != 0x3842494d) return;
            int id = U16(file), name = file.ReadByte();
            file.Seek(name + ((name + 1) & 1), SeekOrigin.Current);
            uint size = U32(file);
            if (size > end - file.Position) return;
            long next = file.Position + size + (size & 1);
            if (next > end) return;
            if (id == 1039 && size > 0) info = info with { Profile = EmbeddedColorProfile.Read(file, size) };
            if (id is 1058 or 1060 && size is > 0 and <= MaxMetadataBytes)
            {
                var data = new byte[size];
                file.ReadExactly(data);
                info = id == 1058 ? WithExif(info, data) : WithXmp(info, data);
            }
            if (id == 1005 && size >= 16)
            {
                double x = U32(file) / 65536d;
                file.Seek(4, SeekOrigin.Current);
                info = WithDpi(info, x, U32(file) / 65536d);
            }
            file.Position = next;
        }
        if (file.Position != end) return;
        if (info.Profile.Presence == ProfilePresence.Unknown) info = info with { Profile = EmbeddedColorProfile.None };
        if (PhotoshopVersion.IsMatch(info.Application ?? "") && ReadCompositorVersion(file, version == 2) is { } full)
            info = info with { Software = WithPatch(info.Software, full), CreatorTool = WithPatch(info.CreatorTool, full) };
    }

    private static void ReadPng(Stream file, ref ImageFileInfo info)
    {
        if (U32(file) != 0x89504e47 || U32(file) != 0x0d0a1a0a) return;
        bool declaresSrgb = false;
        for (int i = 0; i < 256; i++)
        {
            uint size = U32(file), kind = U32(file);
            long end = file.Position + size + 4;
            if (end > file.Length) return;
            if (kind == 0x49444154)
            {
                if (info.Profile.Presence == ProfilePresence.Unknown)
                    info = info with { Profile = new(ProfilePresence.None, DeclaresSrgb: declaresSrgb) };
                if (info.Application is null) ReadPngTail(file, ref info);
                return;
            }
            if (IsPngMetadata(kind) && size <= MaxMetadataBytes)
            {
                var data = new byte[size];
                file.ReadExactly(data);
                info = ReadPngMetadata(info, kind, data);
            }
            if (kind == 0x69434350)
                info = info with { Profile = size > EmbeddedColorProfile.MaxBytes ? EmbeddedColorProfile.Unnamed : EmbeddedColorProfile.ReadPng(file, (int)size) };
            if (kind == 0x73524742 && size == 1) declaresSrgb = file.ReadByte() is >= 0 and <= 3;
            if (kind == 0x49484452 && size == 13)
            {
                file.Seek(8, SeekOrigin.Current);
                int depth = file.ReadByte();
                string? mode = file.ReadByte() switch { 0 => "グレー", 2 => "RGB", 3 => "インデックス", 4 => "グレー＋α", 6 => "RGBA", _ => null };
                info = info with { ColorMode = mode, BitsPerChannel = depth };
            }
            if (kind == 0x70485973 && size == 9)
            {
                uint x = U32(file), y = U32(file);
                if (file.ReadByte() == 1) info = WithDpi(info, x * .0254, y * .0254);
            }
            file.Position = end;
        }
    }

    private static ImageFileInfo WithDpi(ImageFileInfo info, double x, double y) =>
        x > 0 && y > 0 && double.IsFinite(x) && double.IsFinite(y) ? info with { DpiX = x, DpiY = y } : info;

    private static void ReadJpeg(Stream file, ref ImageFileInfo info)
    {
        if (U16(file) != 0xffd8) return;
        Span<byte> jfif = stackalloc byte[12];
        bool exifResolution = false;
        var profileParts = new JpegProfileParts();
        Span<byte> app2 = stackalloc byte[14];
        for (int i = 0; i < 512 && file.ReadByte() == 0xff; i++)
        {
            int marker;
            do { marker = file.ReadByte(); } while (marker == 0xff && file.Position < 16 * 1024 * 1024);
            if (marker is 0xda or 0xd9)
            {
                info = info with { Profile = profileParts.Finish() };
                return;
            }
            if (marker is -1 or 0xff) break;
            int size = U16(file) - 2;
            long end = file.Position + size;
            if (size < 0 || end > file.Length) break;
            if (marker == 0xe0 && size >= 14 && !exifResolution)
            {
                file.ReadExactly(jfif);
                if (jfif[..5].SequenceEqual("JFIF\0"u8) && jfif[7] is 1 or 2)
                {
                    double factor = jfif[7] == 1 ? 1 : 2.54;
                    info = WithDpi(info, BinaryPrimitives.ReadUInt16BigEndian(jfif[8..]) * factor, BinaryPrimitives.ReadUInt16BigEndian(jfif[10..]) * factor);
                }
            }
            else if (marker == 0xe2 && size >= 14)
            {
                file.ReadExactly(app2);
                if (app2[..12].SequenceEqual("ICC_PROFILE\0"u8))
                {
                    info = info with { Profile = EmbeddedColorProfile.Unnamed };
                    profileParts.Add(file, app2[12], app2[13], size-14);
                }
            }
            else if (marker == 0xe1 && size >= 14)
            {
                byte[] segment = new byte[size];
                file.ReadExactly(segment);
                if (segment.AsSpan(0,6).SequenceEqual("Exif\0\0"u8))
                {
                    info = WithExif(info, segment.AsSpan(6));
                    if (ExifDpi(segment[6..]) is {} dpi)
                    {
                        info = WithDpi(info, dpi.X, dpi.Y);
                        exifResolution = true;
                    }
                }
                else if (segment.AsSpan().StartsWith("http://ns.adobe.com/xap/1.0/\0"u8))
                    info = WithXmp(info, segment.AsSpan(29));
            }
            else if (marker is >= 0xc0 and <= 0xcf && marker is not (0xc4 or 0xc8 or 0xcc) && size >= 6)
            {
                int depth = file.ReadByte();
                file.Seek(4, SeekOrigin.Current);
                int components = file.ReadByte();
                info = info with { BitsPerChannel = depth, ColorMode = components == 1 ? "グレー" : $"{components} ch" };
            }
            file.Position = end;
        }
    }

    private static (double X, double Y)? ExifDpi(byte[] tiff)
    {
        if (tiff.Length < 8) return null;
        bool le = tiff.AsSpan(0,2).SequenceEqual("II"u8);
        if (!le && !tiff.AsSpan(0,2).SequenceEqual("MM"u8)) return null;
        ushort Short(int p) => le ? BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(p)) : BinaryPrimitives.ReadUInt16BigEndian(tiff.AsSpan(p));
        uint Long(int p) => le ? BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(p)) : BinaryPrimitives.ReadUInt32BigEndian(tiff.AsSpan(p));
        uint offset = Long(4);
        if (Short(2) != 42 || offset > tiff.Length - 2) return null;
        int count = Short((int)offset), unit = 2;
        double x = 0, y = 0;
        for (int i=0, p=(int)offset+2; i<count && p<=tiff.Length-12; i++,p+=12)
        {
            ushort tag = Short(p), type = Short(p+2);
            if (Long(p+4) != 1) continue;
            if (tag == 296 && type == 3) unit = Short(p+8);
            if (tag is not (282 or 283) || type != 5) continue;
            uint pos = Long(p+8);
            if (pos > tiff.Length-8) continue;
            double denominator = Long((int)pos+4);
            if (denominator == 0) continue;
            double value = Long((int)pos) / denominator;
            if (tag == 282) x = value; else y = value;
        }
        if (x <= 0 || y <= 0 || unit is not (2 or 3)) return null;
        double factor = unit == 2 ? 1 : 2.54;
        return (x*factor,y*factor);
    }
}
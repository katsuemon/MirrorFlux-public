using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static class TgaReader
{
    public static BitmapSource? TryDecode(ReadOnlySpan<byte> file)
    {
        if (file.Length < 18) return null;
        int type = file[2], depth = file[16], descriptor = file[17];
        if (type is not (1 or 2 or 3 or 9 or 10 or 11) || (descriptor & 0xc0) != 0) return null;
        bool indexed = type is 1 or 9, grayscale = type is 3 or 11, rle = type >= 9;
        if (file[1] != (indexed ? 1 : 0) || ((indexed || grayscale) ? depth != 8 : depth is not (15 or 16 or 24 or 32)))
            return null;
        int paletteFirst = ReadUInt16LittleEndian(file[3..]);
        int paletteSize = ReadUInt16LittleEndian(file[5..]), paletteDepth = file[7];
        if (indexed)
        {
            if (paletteFirst != 0 || paletteSize is < 1 or > 256 || paletteDepth is not (16 or 24 or 32)) return null;
        }
        else if (paletteFirst != 0 || paletteSize != 0 || paletteDepth != 0) return null;

        int width = ReadUInt16LittleEndian(file[12..]), height = ReadUInt16LittleEndian(file[14..]);
        if (width == 0 || height == 0 || (long)width * height > Array.MaxLength / 4) return null;
        int offset = 18 + file[0], entryBytes = (paletteDepth + 7) / 8;
        bool footer = file.Length >= 26 && file.EndsWith("TRUEVISION-XFILE.\0"u8);
        if (footer)
        {
            var trailer = file[^26..];
            file = file[..^26];
            int limit = file.Length;
            for (int field = 0; field < 8; field += 4)
            {
                uint metadata = ReadUInt32LittleEndian(trailer[field..]);
                if (metadata > file.Length) return null;
                if (metadata != 0) limit = Math.Min(limit, (int)metadata);
            }
            file = file[..limit];
        }
        int start = offset + paletteSize * entryBytes;
        if (start > file.Length) return null;
        var data = file[start..];
        int count = width * height, pixelBytes = (depth + 7) / 8;
        if (rle)
        {
            if (!ContainsPackets(data, count, pixelBytes, footer)) return null;
        }
        else
        {
            long required = (long)count * pixelBytes;
            if (required > data.Length || !footer && required != data.Length) return null;
        }

        var palette = new uint[paletteSize];
        for (int i = 0; i < paletteSize; i++)
            palette[i] = PackedRaster.ReadBgr(file[(offset + i * entryBytes)..], paletteDepth);

        bool right = (descriptor & 16) != 0, top = (descriptor & 32) != 0;
        var pixels = new uint[count];
        int x = 0, y = top ? 0 : height - 1, remaining = count;
        while (remaining > 0)
        {
            int length = remaining;
            bool repeat = false;
            if (rle)
            {
                repeat = (data[0] & 128) != 0;
                length = (data[0] & 127) + 1;
                data = data[1..];
            }
            uint color = 0;
            for (int i = 0; i < length; i++)
            {
                if (i == 0 || !repeat)
                {
                    if (indexed)
                    {
                        if (data[0] >= palette.Length) return null;
                        color = palette[data[0]];
                    }
                    else color = grayscale ? 0xff000000u | data[0] * 0x010101u : PackedRaster.ReadBgr(data, depth);
                    data = data[pixelBytes..];
                }
                pixels[y * width + (right ? width - 1 - x : x)] = color;
                if (++x == width) { x = 0; y += top ? 1 : -1; }
            }
            remaining -= length;
        }
        return PackedRaster.Freeze(width, height, pixels);
    }

    private static bool ContainsPackets(ReadOnlySpan<byte> data, int remaining, int pixelBytes, bool allowTrailing)
    {
        while (remaining > 0 && !data.IsEmpty)
        {
            int length = (data[0] & 127) + 1;
            int size = 1 + ((data[0] & 128) != 0 ? 1 : length) * pixelBytes;
            if (length > remaining || size > data.Length) return false;
            remaining -= length;
            data = data[size..];
        }
        return remaining == 0 && (allowTrailing || data.IsEmpty);
    }
}

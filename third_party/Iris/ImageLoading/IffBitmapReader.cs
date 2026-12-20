using LayerRendering;
using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static class IffBitmapReader
{
    public static BitmapSource? TryDecode(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12 || !file.StartsWith("FORM"u8)) return null;
        uint size = ReadUInt32BigEndian(file[4..]);
        bool chunky = file.Slice(8, 4).SequenceEqual("PBM "u8);
        if (size < 4 || size > file.Length - 8 || !chunky && !file.Slice(8, 4).SequenceEqual("ILBM"u8)) return null;
        var chunks = file.Slice(12, (int)size - 4);
        ReadOnlySpan<byte> header = default, colors = default, body = default;
        uint mode = 0;
        while (chunks.Length >= 8)
        {
            var id = chunks[..4];
            uint length = ReadUInt32BigEndian(chunks[4..]);
            long padded = length + (length & 1L);
            if (padded > chunks.Length - 8) return null;
            var value = chunks.Slice(8, (int)length);
            if (id.SequenceEqual("BMHD"u8)) header = value;
            else if (id.SequenceEqual("CMAP"u8)) colors = value;
            else if (id.SequenceEqual("CAMG"u8) && value.Length >= 4) mode = ReadUInt32BigEndian(value);
            else if (id.SequenceEqual("BODY"u8)) { body = value; break; }
            chunks = chunks[(8 + (int)padded)..];
        }
        if (header.Length < 20 || body.IsEmpty) return null;
        int width = ReadUInt16BigEndian(header), height = ReadUInt16BigEndian(header[2..]);
        int depth = header[8], masking = header[9], compression = header[10], key = ReadUInt16BigEndian(header[12..]);
        if (width == 0 || height == 0 || (long)width * height > Array.MaxLength / 4 ||
            depth is not (>= 1 and <= 8 or 24) || chunky && depth != 8 || masking > 3 ||
            chunky && masking == 1 || compression > 1) return null;
        bool ham = !chunky && (mode & 0x800) != 0 && depth is 6 or 8;
        bool halfBright = !chunky && (mode & 0x80) != 0 && depth == 6;
        int colorBytes = chunky ? (width + 1) & ~1 : (width + 15) / 16 * 2;
        int planeCount = chunky ? 1 : depth + (masking == 1 ? 1 : 0);
        int rowBytes = colorBytes * planeCount;
        if ((long)rowBytes * height > body.Length * (compression == 1 ? 64L : 1L)) return null;
        uint[] palette = new uint[256];
        for (int i = 0; i < palette.Length; i++)
        {
            int offset = i * 3;
            palette[i] = 0xff000000u | (offset + 3 <= colors.Length
                ? (uint)(colors[offset] << 16 | colors[offset + 1] << 8 | colors[offset + 2])
                : (uint)i * 0x010101u);
        }
        if (halfBright)
            for (int i = 0; i < 32; i++) palette[i + 32] = 0xff000000u | (palette[i] >> 1 & 0x7f7f7fu);
        var buffer = compression == 1 ? new byte[rowBytes] : [];
        var pixels = new uint[width * height];
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row;
            if (compression == 1)
            {
                int consumed = PackBits.DecodePrefix(body, buffer);
                body = body[consumed..];
                row = buffer;
            }
            else { row = body[..rowBytes]; body = body[rowBytes..]; }
            uint previous = palette[0];
            for (int x = 0; x < width; x++)
            {
                int index = 0, bit = 128 >> (x & 7);
                if (chunky) index = row[x];
                else
                {
                    int pos = x >> 3;
                    for (int plane = 0; plane < depth; plane++, pos += colorBytes)
                        if ((row[pos] & bit) != 0) index |= 1 << plane;
                }
                uint color;
                if (depth == 24) color = 0xff000000u | (uint)((index & 255) << 16 | index & 0xff00 | index >> 16);
                else if (ham) color = Modify(previous, index, depth, palette);
                else color = palette[index];
                previous = color;
                bool transparent = masking is 2 or 3 && index == key ||
                    masking == 1 && (row[colorBytes * depth + (x >> 3)] & bit) == 0;
                pixels[y * width + x] = transparent ? color & 0xffffffu : color;
            }
        }
        if (masking == 3) ApplyLasso(pixels, width, height);
        return PackedRaster.Freeze(width, height, pixels);
    }

    private static void ApplyLasso(uint[] pixels, int width, int height)
    {
        var edges = new Queue<int>();
        void Visit(int index)
        {
            if ((pixels[index] >> 24) != 0) return;
            pixels[index] |= 0x80000000u;
            edges.Enqueue(index);
        }
        for (int x = 0; x < width; x++) { Visit(x); Visit(pixels.Length - width + x); }
        for (int y = 1; y < height - 1; y++) { Visit(y * width); Visit((y + 1) * width - 1); }
        while (edges.TryDequeue(out int i))
        {
            int x = i % width;
            if (x > 0) Visit(i - 1);
            if (x + 1 < width) Visit(i + 1);
            if (i >= width) Visit(i - width);
            if (i < pixels.Length - width) Visit(i + width);
        }
        for (int i = 0; i < pixels.Length; i++)
        {
            if ((pixels[i] >> 24) == 128) pixels[i] &= 0xffffffu;
            else pixels[i] |= 0xff000000u;
        }
    }

    private static uint Modify(uint previous, int index, int depth, uint[] palette)
    {
        int bits = depth - 2, operation = index >> bits, level = index & ((1 << bits) - 1);
        if (operation == 0) return palette[level];
        int shift = operation switch { 1 => 0, 2 => 16, _ => 8 };
        uint mask = bits == 4 ? 255u : 252u;
        uint value = (uint)(bits == 4 ? level * 17 : level << 2);
        return (previous & ~(mask << shift)) | (value << shift);
    }
}

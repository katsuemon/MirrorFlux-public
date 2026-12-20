using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static class BmpReader
{
    public static BitmapSource? TryDecode(ReadOnlySpan<byte> file)
    {
        if (file.Length < 26 || !file.StartsWith("BM"u8)) return null;
        int start = ReadInt32LittleEndian(file[10..]);
        if (start < 14 || start > file.Length) return null;
        return ReadDib(file[14..], start - 14, false);
    }

    public static BitmapSource? TryDecodeIcon(ReadOnlySpan<byte> header, int directoryColors) =>
        ReadDib(header, 0, true, directoryColors);

    private static BitmapSource? ReadDib(ReadOnlySpan<byte> header, int start, bool icon, int directoryColors = 0)
    {
        if (header.Length < 12) return null;
        int size = ReadInt32LittleEndian(header);
        if (size is not (12 or 16 or 40 or 52 or 56 or 64 or 108 or 124) || size > header.Length) return null;

        bool core = size == 12;
        int width = core ? ReadUInt16LittleEndian(header[4..]) : ReadInt32LittleEndian(header[4..]);
        int signedHeight = core ? ReadUInt16LittleEndian(header[6..]) : ReadInt32LittleEndian(header[8..]);
        if (icon)
        {
            if ((signedHeight & 1) != 0) return null;
            signedHeight /= 2;
        }
        int planes = ReadUInt16LittleEndian(header[(core ? 8 : 12)..]);
        int depth = ReadUInt16LittleEndian(header[(core ? 10 : 14)..]);
        int compression = size < 20 ? 0 : ReadInt32LittleEndian(header[16..]);
        if (planes != 1 || width <= 0 || signedHeight == 0 || signedHeight == int.MinValue ||
            depth is not (1 or 2 or 4 or 8 or 16 or 24 or 32)) return null;
        bool huffman = size == 64 && depth == 1 && compression == 3 && signedHeight > 0;
        bool rle24 = size == 64 && depth == 24 && compression == 4 && signedHeight > 0;
        if (size == 64 && compression > 2 && !huffman && !rle24) return null;
        bool rle = compression is 1 or 2 || rle24;
        if (compression != 0 && !huffman && !rle24 && !(compression is 3 or 6 && depth is 16 or 32) &&
            !(compression == 1 && depth == 8 && signedHeight > 0) &&
            !(compression == 2 && depth == 4 && signedHeight > 0)) return null;

        int paletteStart = size;
        bool bitfields = !huffman && compression is (3 or 6);
        uint red = 0, green = 0, blue = 0, alpha = 0;
        bool rgb565 = false, customMasks = false;
        if (bitfields)
        {
            bool hasAlphaField = size >= 56 || compression == 6;
            int maskEnd = hasAlphaField ? 56 : 52;
            if (core || size != 40 && size < maskEnd || header.Length < maskEnd) return null;
            paletteStart = Math.Max(size, maskEnd);
            red = ReadUInt32LittleEndian(header[40..]);
            green = ReadUInt32LittleEndian(header[44..]);
            blue = ReadUInt32LittleEndian(header[48..]);
            if (hasAlphaField) alpha = ReadUInt32LittleEndian(header[52..]);
            if (!Contiguous(red) || !Contiguous(green) || !Contiguous(blue) ||
                alpha != 0 && !Contiguous(alpha) || compression == 6 && alpha == 0 ||
                (red & green | red & blue | green & blue | alpha & (red | green | blue)) != 0 ||
                depth == 16 && (red | green | blue | alpha) > ushort.MaxValue) return null;
            rgb565 = (red, green, blue) == (0xf800u, 0x07e0u, 0x001fu);
            customMasks = depth == 16 ? alpha != 0 || !rgb565 && (red, green, blue) != (0x7c00u, 0x03e0u, 0x001fu)
                : (red, green, blue) != (0xff0000u, 0xff00u, 0xffu) || alpha is not (0 or 0xff000000);
        }

        int count = size < 36 || !icon && depth > 8 ? 0 : ReadInt32LittleEndian(header[32..]);
        if (depth <= 8 && count == 0)
            count = icon && directoryColors != 0 ? directoryColors : 1 << depth;
        if (count < 0 || depth <= 8 && count > 1 << depth) return null;
        int entrySize = core ? 3 : 4;
        if (count > (header.Length - paletteStart) / entrySize) return null;
        int endOfTable = paletteStart + count * entrySize;
        if (icon) start = endOfTable;
        if (start < endOfTable || start > header.Length) return null;
        uint[] palette = [];
        if (depth <= 8)
        {
            palette = new uint[count];
            for (int index = 0; index < count; index++)
                palette[index] = PackedRaster.ReadBgr(header[(paletteStart + index * entrySize)..], 24);
        }

        int height = Math.Abs(signedHeight);
        var data = header[start..];
        long rowBytes = (((long)width * depth + 31) / 32) * 4;
        if ((long)width * height > Array.MaxLength / 4) return null;
        if (huffman)
        {
            rowBytes = (width + 7) / 8;
            var indices = new byte[rowBytes * height];
            if (!TiffFax.Decode(data, indices, width, height, 3, 0)) return null;
            data = indices;
        }
        if (!rle && rowBytes * height > data.Length) return null;
        var pixels = new uint[width * height];
        if (rle)
        {
            pixels.AsSpan().Fill(rle24 ? 0xff000000u : palette[0]);
            if (!ReadRle(data, pixels, palette, width, height, depth)) return null;
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                int sourceY = signedHeight < 0 ? y : height - 1 - y;
                var row = data.Slice(sourceY * (int)rowBytes, (int)rowBytes);
                for (int x = 0; x < width; x++)
                {
                    uint color;
                    if (depth <= 8)
                    {
                        int perByte = 8 / depth;
                        int index = (row[x / perByte] >> (8 - depth - x % perByte * depth)) & ((1 << depth) - 1);
                        if (index >= palette.Length) return null;
                        color = palette[index];
                    }
                    else if (customMasks)
                    {
                        uint value = depth == 16 ? ReadUInt16LittleEndian(row[(x * 2)..]) : ReadUInt32LittleEndian(row[(x * 4)..]);
                        uint opacity = alpha == 0 ? 255u : PackedRaster.Channel(value, alpha);
                        color = (opacity << 24) | (uint)(PackedRaster.Channel(value, red) << 16 |
                            PackedRaster.Channel(value, green) << 8 | PackedRaster.Channel(value, blue));
                    }
                    else if (depth == 16) color = PackedRaster.From16(ReadUInt16LittleEndian(row[(x * 2)..]), rgb565);
                    else color = PackedRaster.ReadBgr(row[(x * (depth / 8))..], depth);
                    pixels[y * width + x] = color;
                }
            }
        }
        return PackedRaster.Freeze(width, height, pixels);
    }

    private static bool Contiguous(uint mask)
    {
        if (mask == 0) return false;
        uint bits = mask >> System.Numerics.BitOperations.TrailingZeroCount(mask);
        return (bits & (bits + 1)) == 0;
    }

    private static bool ReadRle(ReadOnlySpan<byte> data, uint[] pixels, uint[] palette, int width, int height, int depth)
    {
        int x = 0, y = height - 1;
        while (data.Length >= 2)
        {
            var packet = data;
            int count = data[0], value = data[1];
            data = data[2..];
            if (count == 0 && value == 1) return true;
            if (y < 0) return false;
            if (count == 0 && value == 0) { x = 0; y--; continue; }
            if (count == 0 && value == 2)
            {
                if (data.Length < 2 || data[0] > width - x || data[1] > y) return false;
                x += data[0];
                y -= data[1];
                data = data[2..];
                continue;
            }
            bool literal = count == 0;
            if (literal) count = value;
            int encodedBytes = literal ? ((count * depth + 7) / 8 + 1) & ~1 : depth == 24 ? 2 : 0;
            if (count > width - x || encodedBytes > data.Length) return false;
            for (int i = 0; i < count; i++)
            {
                if (depth == 24)
                {
                    var bgr = literal ? data[(i * 3)..] : packet[1..];
                    pixels[y * width + x++] = PackedRaster.ReadBgr(bgr, 24);
                    continue;
                }
                int index = literal ? data[i * depth / 8] : value;
                if (depth == 4) index = (index >> ((i & 1) == 0 ? 4 : 0)) & 15;
                if (index >= palette.Length) return false;
                pixels[y * width + x++] = palette[index];
            }
            data = data[encodedBytes..];
        }
        return y < 0 || y == 0 && x == width;
    }
}

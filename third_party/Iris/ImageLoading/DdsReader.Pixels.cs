using System.Buffers.Binary;
using System.IO;
using static Iris.Imaging.PackedRaster;

namespace Iris.Imaging;

internal static partial class DdsReader
{
    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);

    internal static (int Width, int Height, byte[] Pixels) DecodePixels(byte[] data, CancellationToken token, int maxPixels = int.MaxValue)
    {
        if (data.Length < 128 || !data.AsSpan(0, 4).SequenceEqual("DDS "u8) || U32(data, 4) != 124 || U32(data, 76) != 32)
            throw new InvalidDataException("DDSのヘッダーが不正です。");
        int height = checked((int)U32(data, 12)), width = checked((int)U32(data, 16));
        if (height == 0 || width == 0 || (long)width * height > maxPixels) throw new InvalidDataException("DDSの画像サイズが不正です。");
        uint flags = U32(data, 80);
        int format = 0, offset = 128;
        int bits = checked((int)U32(data, 88));
        uint red = U32(data, 92), green = U32(data, 96), blue = U32(data, 100), alpha = U32(data, 104);
        if ((flags & 0x40) == 0 && (flags & 4) != 0)
        {
            var code = data.AsSpan(84, 4);
            if (code.SequenceEqual("DX10"u8))
            {
                if (data.Length < 148) throw new EndOfStreamException();
                offset = 148;
                uint dxgi = U32(data,128);
                if (dxgi is 28 or 29 or 87 or 88 or 91 or 93)
                {
                    bool rgba=dxgi is 28 or 29;
                    bool opaque=dxgi is 88 or 93;
                    bits=32; flags=opaque ? 0x40u : 0x41u;
                    red=rgba ? 0xffu : 0xff0000u; green=0xff00;
                    blue=rgba ? 0xff0000u : 0xffu; alpha=opaque ? 0 : 0xff000000;
                }
                else format = dxgi switch { 71 or 72 => 1, 74 or 75 => 2, 77 or 78 => 3, 80 => 4, 83 => 5, _ => -1 };
            }
            else if (code.SequenceEqual("DXT1"u8)) format = 1;
            else if (code.SequenceEqual("DXT3"u8)) format = 2;
            else if (code.SequenceEqual("DXT5"u8)) format = 3;
            else if (code.SequenceEqual("ATI1"u8) || code.SequenceEqual("BC4U"u8)) format = 4;
            else if (code.SequenceEqual("ATI2"u8) || code.SequenceEqual("BC5U"u8)) format = 5;
            else throw new NotSupportedException("Unsupported DDS FourCC");
            if (format < 0) throw new NotSupportedException("Unsupported DDS DXGI format");
        }
        else if ((flags & (0x40 | 0x20000 | 2)) == 0 || bits is not (1 or 4 or 8 or 16 or 24 or 32))
            throw new NotSupportedException("Unsupported DDS pixel format");
        bool gray = (flags & 0x20000) != 0 || (bits <= 8 && (red|green|blue)==0 && (flags&2)==0);
        if (gray)
        {
            if(red==0) red=(1u<<bits)-1;
            green=blue=red;
        }

        int stride = checked(width * 4);
        byte[] pixels;
        if (format == 0)
        {
            int row = checked((int)(((long)width*bits+7)/8));
            int pitch = (U32(data, 8) & 8) != 0 ? checked((int)U32(data, 20)) : row;
            if (pitch < row || (long)pitch * height > data.Length - offset) throw new InvalidDataException("DDSの行サイズが不正です。");
            pixels = new byte[checked(stride * height)];
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0, src = offset + y * pitch; x < width; x++)
                {
                    uint color = 0;
                    if (bits<8)
                        color=(uint)(data[src+x/(8/bits)] >> (8-bits-(x%(8/bits))*bits)) & ((1u<<bits)-1);
                    else
                        for (int i = 0; i < bits / 8; i++) color |= (uint)data[src++] << (8 * i);
                    int dst = y * stride + 4 * x;
                    pixels[dst] = Channel(color, blue);
                    pixels[dst + 1] = Channel(color, green);
                    pixels[dst + 2] = Channel(color, red);
                    pixels[dst + 3] = (flags & 3) == 0 || alpha == 0 ? (byte)255 : Channel(color, alpha);
                }
            }
        }
        else
        {
            int blockBytes = format is 1 or 4 ? 8 : 16;
            int columns = (width - 1) / 4 + 1, rows = (height - 1) / 4 + 1;
            if ((long)columns * rows * blockBytes > data.Length - offset) throw new EndOfStreamException();
            pixels = new byte[checked(stride * height)];
            Span<uint> tile = stackalloc uint[16];
            for (int by = 0; by < rows; by++)
            {
                token.ThrowIfCancellationRequested();
                for (int bx = 0; bx < columns; bx++, offset += blockBytes)
                {
                    DecodeBlock(data.AsSpan(offset, blockBytes), format, tile);
                    for (int y = 0; y < Math.Min(4, height - by * 4); y++)
                        for (int x = 0; x < Math.Min(4, width - bx * 4); x++)
                            BinaryPrimitives.WriteUInt32LittleEndian(pixels.AsSpan((by * 4 + y) * stride + (bx * 4 + x) * 4), tile[y * 4 + x]);
                }
            }
        }
        return (width, height, pixels);
    }

    private static uint Rgb565(int word)
    {
        int r = word >> 11, g = word >> 5 & 63, b = word & 31;
        return (uint)(((r << 3 | r >> 2) << 16) | ((g << 2 | g >> 4) << 8) | (b << 3 | b >> 2));
    }

    private static uint Mix(uint a, uint b, int weight, int divisor)
    {
        uint rgb = 0;
        for (int shift = 0; shift <= 16; shift += 8)
        {
            uint component = (((a >> shift) & 255) * (uint)weight + ((b >> shift) & 255)) / (uint)divisor;
            rgb |= component << shift;
        }
        return rgb;
    }

    private static void DecodeBlock(ReadOnlySpan<byte> block, int format, Span<uint> tile)
    {
        if (format >= 4)
        {
            tile.Fill(0xff000000);
            ApplyComponent(block, tile, 16);
            if (format == 5) ApplyComponent(block[8..], tile, 8);
            return;
        }
        var rgb = format == 1 ? block : block[8..];
        int a = BinaryPrimitives.ReadUInt16LittleEndian(rgb), b = BinaryPrimitives.ReadUInt16LittleEndian(rgb[2..]);
        Span<uint> palette = stackalloc uint[4];
        palette[0] = Rgb565(a);
        palette[1] = Rgb565(b);
        if (format == 1 && a <= b)
        {
            palette[2] = Mix(palette[0], palette[1], 1, 2);
            palette[3] = 0;
        }
        else
        {
            palette[2] = Mix(palette[0], palette[1], 2, 3);
            palette[3] = Mix(palette[1], palette[0], 2, 3);
        }
        uint indices = U32(rgb, 4);
        ulong alphas = format == 2 ? BinaryPrimitives.ReadUInt64LittleEndian(block) : 0;
        for (int i = 0; i < 16; i++)
        {
            int index = (int)(indices >> (2 * i) & 3);
            uint alpha = format == 2 ? (uint)((alphas >> (4 * i) & 15) * 17) :
                format == 1 && a <= b && index == 3 ? 0u : 255u;
            tile[i] = palette[index] | (alpha << 24);
        }
        if (format == 3) ApplyComponent(block, tile, 24);
    }

    private static void ApplyComponent(ReadOnlySpan<byte> block, Span<uint> tile, int shift)
    {
        Span<int> values = stackalloc int[8];
        values[0] = block[0]; values[1] = block[1];
        int divisor = values[0] > values[1] ? 7 : 5;
        for (int i = 1; i < divisor; i++)
            values[i + 1] = ((divisor - i) * values[0] + i * values[1]) / divisor;
        if (divisor == 5) { values[6] = 0; values[7] = 255; }
        ulong indices = BinaryPrimitives.ReadUInt64LittleEndian(block) >> 16;
        for (int i = 0; i < 16; i++)
        {
            tile[i] = (tile[i] & ~(255u << shift)) | ((uint)values[(int)(indices & 7)] << shift);
            indices >>= 3;
        }
    }
}

using System.IO;
using System.IO.Compression;
using System.Windows.Media.Imaging;
using LayerRendering;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal sealed class PngReader(bool stretchGray16 = true)
{
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly (int X, int Y, int Dx, int Dy)[] Adam7 =
        [(0,0,8,8), (4,0,8,8), (0,4,4,8), (2,0,4,4), (0,2,2,4), (1,0,2,2), (0,1,1,2)];

    private int width, height, depth, type, channels;
    private bool interlaced, intrapixel;
    private int transparentGray = -1, transparentRed = -1, transparentGreen = -1, transparentBlue = -1;
    private uint[] palette = [];
    private byte[]? gamma8;
    private ushort[]? gamma16;
    private int gammaShift;
    private uint minGray = 255, maxGray;

    public static BitmapSource? TryDecode(ReadOnlyMemory<byte> bytes, bool stretchGray16 = true)
    {
        if (!bytes.Span.StartsWith(Signature)) return null;
        return new PngReader(stretchGray16).Read(bytes[Signature.Length..], false, default);
    }

    internal static BitmapSource? DecodeEmbedded(ReadOnlyMemory<byte> chunks, ReadOnlyMemory<byte> globalPalette) =>
        new PngReader().Read(chunks, true, globalPalette);

    private BitmapSource? Read(ReadOnlyMemory<byte> bytes, bool embedded, ReadOnlyMemory<byte> globalPalette)
    {
        int offset = 0, firstData = -1, lastData = -1;
        bool srgb = false;
        uint gamma = 0;
        while (offset <= bytes.Length - 12)
        {
            int length = ReadInt32BigEndian(bytes.Span.Slice(offset));
            if (length < 0 || length > bytes.Length - offset - 12) return null;
            var name = bytes.Span.Slice(offset + 4, 4);
            var body = bytes.Span.Slice(offset + 8, length);
            if (LayerPng.ChunkChecksum(name, body) != ReadUInt32BigEndian(bytes.Span.Slice(offset + 8 + length))) return null;
            if (name.SequenceEqual("IHDR"u8))
            {
                if (offset != 0 || length != 13 || !ReadHeader(body, embedded)) return null;
                if (!globalPalette.IsEmpty) SetPalette(globalPalette.Span);
            }
            else if (channels == 0) return null;
            else if (name.SequenceEqual("IDAT"u8))
            {
                if (firstData < 0) firstData = offset;
                else if (offset != lastData) return null;
                lastData = offset + length + 12;
            }
            else if (name.SequenceEqual("IEND"u8))
            {
                if (length != 0 || firstData < 0 || type == 3 && palette.Length == 0) return null;
                ConfigureGamma(srgb ? 45455 : gamma);
                using var chunks = new DataStream(bytes, firstData, lastData);
                using var inflated = new ZLibStream(chunks, CompressionMode.Decompress);
                return DecodePixels(inflated);
            }
            else if (name.SequenceEqual("PLTE"u8))
            {
                if (firstData >= 0 || length > 768 || length % 3 != 0 || length == 0 && globalPalette.IsEmpty) return null;
                if (globalPalette.IsEmpty) SetPalette(body);
            }
            else if (name.SequenceEqual("tRNS"u8))
            {
                if (firstData >= 0 || globalPalette.IsEmpty && !ReadTransparency(body)) return null;
            }
            else if (name.SequenceEqual("gAMA"u8) && length == 4) gamma = ReadUInt32BigEndian(body);
            else if (name.SequenceEqual("sRGB"u8) && length == 1) srgb = true;
            else if (name.SequenceEqual("sBIT"u8) && depth == 16)
            {
                if (body.Length != channels) return null;
                foreach (byte value in body) if (value is < 1 or > 16) return null;
                int significant = type is 2 or 6 ? Math.Max(body[0], Math.Max(body[1], body[2])) : body[0];
                gammaShift = Math.Min(8, 16 - significant);
            }
            else if ((name[0] & 32) == 0) return null;
            offset += length + 12;
        }
        return null;
    }

    private void SetPalette(ReadOnlySpan<byte> body)
    {
        palette = new uint[body.Length / 3];
        for (int i = 0; i < palette.Length; i++)
            palette[i] = 0xff000000u | (uint)(body[i * 3] << 16 | body[i * 3 + 1] << 8 | body[i * 3 + 2]);
    }

    private bool ReadHeader(ReadOnlySpan<byte> body, bool embedded)
    {
        width = ReadInt32BigEndian(body);
        height = ReadInt32BigEndian(body[4..]);
        depth = body[8]; type = body[9]; interlaced = body[12] == 1;
        intrapixel = embedded && body[11] == 64 && type is 2 or 6;
        if (width <= 0 || height <= 0 || (long)width * height > Array.MaxLength / 4 ||
            body[10] != 0 || body[11] != 0 && !intrapixel || body[12] > 1) return false;
        channels = type switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        return type switch
        {
            0 => depth is 1 or 2 or 4 or 8 or 16,
            3 => depth is 1 or 2 or 4 or 8,
            2 or 4 or 6 => depth is 8 or 16,
            _ => false
        };
    }

    private bool ReadTransparency(ReadOnlySpan<byte> body)
    {
        if (type == 3 && !body.IsEmpty && body.Length <= palette.Length)
        {
            for (int i = 0; i < body.Length; i++)
                palette[i] = (palette[i] & 0xffffffu) | (uint)body[i] << 24;
            return true;
        }
        if (type == 0 && body.Length == 2)
        {
            transparentGray = ReadUInt16BigEndian(body);
            return true;
        }
        if (type != 2 || body.Length != 6) return false;
        transparentRed = ReadUInt16BigEndian(body);
        transparentGreen = ReadUInt16BigEndian(body[2..]);
        transparentBlue = ReadUInt16BigEndian(body[4..]);
        return true;
    }

    private void ConfigureGamma(uint gamma)
    {
        if (gamma == 0 || Math.Abs(gamma * 0.000022 - 1) <= 0.05) return;
        double exponent = Math.Round(10000000000.0 / (gamma * 2.2)) / 100000;
        if (depth == 16)
        {
            int maximum = 65535 >> gammaShift;
            gamma16 = new ushort[maximum + 1];
            for (int i = 0; i <= maximum; i++)
                gamma16[i] = (ushort)Math.Round(65535 * Math.Pow((double)i / maximum, exponent));
        }
        else
        {
            gamma8 = new byte[256];
            for (int i = 0; i < gamma8.Length; i++)
                gamma8[i] = (byte)Math.Round(255 * Math.Pow(i / 255.0, exponent));
            for (int i = 0; i < palette.Length; i++)
            {
                uint c = palette[i];
                palette[i] = (c & 0xff000000u) | (uint)(gamma8[(byte)(c >> 16)] << 16 |
                    gamma8[(byte)(c >> 8)] << 8 | gamma8[(byte)c]);
            }
        }
    }

    private BitmapSource DecodePixels(Stream input)
    {
        var pixels = new uint[width * height];
        if (interlaced)
        {
            foreach (var (x, y, dx, dy) in Adam7) ReadPass(input, pixels, x, y, dx, dy);
        }
        else ReadPass(input, pixels, 0, 0, 1, 1);
        if (input.ReadByte() != -1) throw new InvalidDataException("Unexpected PNG scanline data.");
        if (stretchGray16 && type == 0 && depth == 16 && transparentGray < 0)
            PackedRaster.StretchGray16(pixels, minGray, maxGray);
        return PackedRaster.Freeze(width, height, pixels);
    }

    private void ReadPass(Stream input, uint[] pixels, int x0, int y0, int dx, int dy)
    {
        if (x0 >= width || y0 >= height) return;
        int columns = (width - 1 - x0) / dx + 1;
        int rowBytes = checked((int)(((long)columns * depth * channels + 7) / 8));
        int filterStride = (depth * channels + 7) / 8;
        var row = new byte[rowBytes];
        var previous = new byte[rowBytes];
        for (int y = y0; y < height; y += dy)
        {
            int filter = input.ReadByte();
            if (filter is < 0 or > 4) throw new InvalidDataException("Unknown PNG row filter.");
            input.ReadExactly(row);
            Unfilter(filter, row, previous, filterStride);
            int start = y * width + x0;
            if (dx == 1 && depth == 8 && type is 2 or 6 && !intrapixel && gamma8 == null && transparentRed < 0)
                PackedRaster.ReadRgb8(row, pixels.AsSpan(start, columns), type == 6);
            else
                for (int i = 0; i < columns; i++) pixels[start + i * dx] = Pixel(row, i);
            (previous, row) = (row, previous);
        }
    }

    internal static void Unfilter(int filter, Span<byte> row, ReadOnlySpan<byte> previous, int stride)
    {
        if (filter == 0) return;
        for (int i = 0; i < row.Length; i++)
        {
            int left = i >= stride ? row[i - stride] : 0, above = previous[i];
            int adjustment = filter switch
            {
                1 => left, 2 => above, 3 => (left + above) / 2,
                _ => Paeth(left, above, i >= stride ? previous[i - stride] : 0)
            };
            row[i] = (byte)(row[i] + adjustment);
        }
    }

    private static int Paeth(int left, int above, int corner)
    {
        int dl = Math.Abs(above - corner), da = Math.Abs(left - corner);
        int dc = Math.Abs(left + above - 2 * corner);
        return dl <= da && dl <= dc ? left : da <= dc ? above : corner;
    }

    private uint Pixel(ReadOnlySpan<byte> row, int x)
    {
        int first;
        if (depth < 8)
        {
            int perByte = 8 / depth;
            first = (row[x / perByte] >> (8 - depth - x % perByte * depth)) & ((1 << depth) - 1);
        }
        else
        {
            row = row[(x * channels * (depth / 8))..];
            first = Sample(row, 0);
        }
        if (type == 3)
        {
            if (first >= palette.Length) throw new InvalidDataException("Unknown PNG palette entry.");
            return palette[first];
        }
        if (stretchGray16 && type == 0 && depth == 16 && transparentGray < 0)
        {
            uint sample = gamma16 == null ? (uint)first : gamma16[first >> gammaShift];
            minGray = Math.Min(minGray, sample);
            maxGray = Math.Max(maxGray, sample);
            return sample;
        }
        int red = ColorByte(first), green = red, blue = red, alpha = 255;
        if (type is 2 or 6)
        {
            int g = Sample(row, 1), b = Sample(row, 2);
            if (intrapixel)
            {
                int mask = (1 << depth) - 1;
                first = (first + g) & mask;
                b = (b + g) & mask;
                red = ColorByte(first);
            }
            green = ColorByte(g); blue = ColorByte(b);
            if (type == 6) alpha = ToByte(Sample(row, 3));
            else if (first == transparentRed && g == transparentGreen && b == transparentBlue) alpha = 0;
        }
        else if (type == 4) alpha = ToByte(Sample(row, 1));
        else if ((depth == 16 ? first : red) == transparentGray) alpha = 0;
        return (uint)(alpha << 24 | red << 16 | green << 8 | blue);
    }

    private int Sample(ReadOnlySpan<byte> row, int channel) => depth == 16 ? ReadUInt16BigEndian(row[(channel * 2)..]) : row[channel];
    private int ToByte(int sample) => depth == 16 ? (sample + 128) / 257 : sample;
    private int ColorByte(int sample)
    {
        if (depth == 16) return ToByte(gamma16 == null ? sample : gamma16[sample >> gammaShift]);
        int value = depth == 8 ? sample : sample * 255 / ((1 << depth) - 1);
        return gamma8 == null ? value : gamma8[value];
    }

    private sealed class DataStream(ReadOnlyMemory<byte> bytes, int start, int end) : Stream
    {
        private int next = start, position, available;
        public override int Read(Span<byte> destination)
        {
            while (available == 0 && next < end)
            {
                available = ReadInt32BigEndian(bytes.Span.Slice(next));
                position = next + 8;
                next += 12 + available;
            }
            int take = Math.Min(available, destination.Length);
            bytes.Span.Slice(position, take).CopyTo(destination);
            available -= take;
            position += take;
            return take;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

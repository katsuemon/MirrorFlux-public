using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static partial class JpegXrReader
{
    private enum PixelLayout
    {
        BlackWhite = 5, Gray8 = 8, Bgr555, Bgr565, Gray16, Bgr24, Rgb24, Bgr32, Bgra32, Pbgra32, GrayFloat,
        RgbaFloat = 25, PrgbaFloat, RgbFloat, Cmyk32
    }

    private enum SampleDepth { WhiteOne, Byte, Unsigned16, Float = 7, Rgb555, Rgb565 = 10, BlackOne = 15 }

    private static bool HasAlpha(PixelLayout format) =>
        format is PixelLayout.Bgra32 or PixelLayout.Pbgra32 or PixelLayout.RgbaFloat or PixelLayout.PrgbaFloat;

    private static bool IsGray(PixelLayout format) =>
        format is PixelLayout.BlackWhite or PixelLayout.Gray8 or PixelLayout.Gray16 or PixelLayout.GrayFloat;

    public static BitmapSource? TryDecode(ReadOnlySpan<byte> file)
    {
        if (!file.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0xbc, 1])) return null;
        if (file.Length < 8) return null;
        int directory = ReadInt32LittleEndian(file[4..]);
        if (directory < 8 || directory > file.Length - 2) return null;
        int entries = ReadUInt16LittleEndian(file[directory..]);
        if (entries > (file.Length - directory - 2) / 12) return null;
        int width = 0, height = 0, color = 0, length = 0, alpha = 0, alphaLength = 0;
        PixelLayout format = 0;
        int orientation = 0;
        for (int i = 0; i < entries; i++)
        {
            var field = file[(directory + 2 + i * 12)..];
            int tag = ReadUInt16LittleEndian(field), type = ReadUInt16LittleEndian(field[2..]);
            int count = ReadInt32LittleEndian(field[4..]), value = ReadInt32LittleEndian(field[8..]);
            if (tag == 0xbc01)
            {
                if (type != 1 || count != 16 || value < 0 || value > file.Length - 16) return null;
                var guid = file.Slice(value, 16);
                if (!guid[..15].SequenceEqual((ReadOnlySpan<byte>)[0x24,0xc3,0xdd,0x6f,3,0x4e,0xfe,0x4b,0xb1,0x85,0x3d,0x77,0x76,0x8d,0xc9])) return null;
                format = (PixelLayout)guid[15];
            }
            if (tag == 0xbc02 && count == 1 && type is 1 or 3 or 4)
            {
                int direction = type switch { 1 => value & 255, 3 => value & 65535, _ => value };
                orientation = (uint)direction <= 7 ? direction : 0;
            }
            if (count != 1 || type is not (3 or 4)) continue;
            if (type == 3) value &= 65535;
            switch (tag)
            {
                case 0xbc80: width = value; break;
                case 0xbc81: height = value; break;
                case 0xbcc0: color = value; break;
                case 0xbcc1: length = value; break;
                case 0xbcc2: alpha = value; break;
                case 0xbcc3: alphaLength = value; break;
            }
        }
        if (width < 1 || height < 1 || (long)width * height > Array.MaxLength / 4 ||
            !Enum.IsDefined(format) || color < 8 || length <= 0 || color > file.Length - length ||
            alpha < 0 || alphaLength < 0 || alpha > file.Length - alphaLength ||
            (alpha != 0) != (alphaLength != 0) || alpha != 0 && !HasAlpha(format)) return null;
        uint[]? pixels = null;
        if (alpha != 0)
        {
            var alphaFormat = format is PixelLayout.RgbaFloat or PixelLayout.PrgbaFloat ? PixelLayout.GrayFloat : PixelLayout.Gray8;
            if (!ReadStream(file.Slice(alpha, alphaLength), width, height, alphaFormat, true, ref pixels)) return null;
        }
        if (!ReadStream(file.Slice(color, length), width, height, format, false, ref pixels)) return null;
        if (format == PixelLayout.GrayFloat)
            FloatRasterReader.StretchGray(pixels!);
        if (format == PixelLayout.Gray16)
        {
            uint minimum = 255, maximum = 0;
            foreach (uint sample in pixels!)
            {
                minimum = Math.Min(minimum, sample);
                maximum = Math.Max(maximum, sample);
            }
            PackedRaster.StretchGray16(pixels, minimum, maximum);
        }
        if (orientation != 0) pixels = Orient(pixels!, orientation, ref width, ref height);
        if (format == PixelLayout.Cmyk32)
        {
            var cmyk = BitmapSource.Create(width, height, 96, 96, PixelFormats.Cmyk32, null, pixels!, checked(width * 4));
            var converted = new FormatConvertedBitmap(cmyk, PixelFormats.Bgra32, null, 0);
            converted.Freeze();
            return converted;
        }
        return PackedRaster.Freeze(width, height, pixels!);
    }

    private static uint[] Orient(uint[] pixels, int direction, ref int width, ref int height)
    {
        bool rotate = (direction & 4) != 0;
        int outputWidth = rotate ? height : width, outputHeight = rotate ? width : height;
        var output = new uint[pixels.Length];
        for (int y = 0; y < height; y++)
        {
            int x0 = rotate ? height - 1 - y : 0, y0 = rotate ? 0 : y;
            if ((direction & 2) != 0) x0 = outputWidth - 1 - x0;
            if ((direction & 1) != 0) y0 = outputHeight - 1 - y0;
            int step = rotate ? ((direction & 1) == 0 ? outputWidth : -outputWidth) : ((direction & 2) == 0 ? 1 : -1);
            int dest = y0 * outputWidth + x0;
            for (int x = 0; x < width; x++, dest += step) output[dest] = pixels[y * width + x];
        }
        width = outputWidth;
        height = outputHeight;
        return output;
    }

    private ref struct Bits(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> data = bytes;
        private long position;
        public int Read(int count)
        {
            if (position + count > (long)data.Length * 8) throw new EndOfStreamException();
            int value = 0;
            while (count > 0)
            {
                int available = 8 - (int)(position & 7), take = Math.Min(available, count);
                value = (value << take) | ((data[(int)(position >> 3)] >> (available - take)) & ((1 << take) - 1));
                position += take;
                count -= take;
            }
            return value;
        }
        public void Align() => position = (position + 7) & ~7L;
        public int BytePosition => checked((int)(position / 8));
        public int Offset(bool forPacket = false)
        {
            int high = Read(8);
            if (high < 251) return high * 256 + Read(8);
            if (high >= 253) return forPacket ? -1 : 0;
            if (high == 252 && Read(32) != 0) throw new OverflowException();
            int offset = Read(32);
            return offset >= 0 ? offset : throw new OverflowException();
        }
    }

    private static bool ReadStream(ReadOnlySpan<byte> data, int width, int height, PixelLayout format, bool alphaOnly,
        ref uint[]? pixels)
    {
        bool separateAlpha = pixels != null;
        if (!data.StartsWith("WMPHOTO\0"u8)) return false;
        data = data[8..];
        var bits = new Bits(data);
        int version = bits.Read(8);
        if ((version >> 4) != 1) return false;
        bool hardTiles = (version & 8) != 0;
        bool tiled = bits.Read(1) != 0, frequency = bits.Read(1) != 0;
        bits.Read(3);
        bool indexed = bits.Read(1) != 0;
        int overlap = bits.Read(2);
        if (overlap == 3) return false;
        bool shortHeader = bits.Read(1) != 0;
        bits.Read(1);
        bool window = bits.Read(1) != 0, trim = bits.Read(1) != 0;
        bits.Read(1);
        bool packRgb = bits.Read(1) != 0;
        bool premultiplied = bits.Read(1) != 0;
        bool interleaved = bits.Read(1) != 0;
        if ((interleaved || separateAlpha) != HasAlpha(format) || interleaved && separateAlpha) return false;
        if (premultiplied && format is not (PixelLayout.Pbgra32 or PixelLayout.PrgbaFloat)) return false;
        int output = bits.Read(4);
        var depth = (SampleDepth)bits.Read(4);
        var expectedDepth = format switch
        {
            PixelLayout.Bgr555 => SampleDepth.Rgb555,
            PixelLayout.Bgr565 => SampleDepth.Rgb565,
            PixelLayout.Gray16 => SampleDepth.Unsigned16,
            PixelLayout.GrayFloat or PixelLayout.RgbFloat or PixelLayout.RgbaFloat or PixelLayout.PrgbaFloat => SampleDepth.Float,
            PixelLayout.BlackWhite => depth == SampleDepth.BlackOne ? SampleDepth.BlackOne : SampleDepth.WhiteOne,
            _ => SampleDepth.Byte
        };
        if (output != (IsGray(format) ? 0 : format == PixelLayout.Cmyk32 ? 4 : 7) || depth != expectedDepth) return false;
        int dimensionBits = shortHeader ? 16 : 32;
        if (bits.Read(dimensionBits) != width - 1 || bits.Read(dimensionBits) != height - 1) return false;
        int columns = tiled ? bits.Read(12) + 1 : 1, rows = tiled ? bits.Read(12) + 1 : 1;
        int[] xs = ReadTileStarts(ref bits, columns, shortHeader), ys = ReadTileStarts(ref bits, rows, shortHeader);
        int top = 0, left = 0, bottom = 0, right = 0;
        if (window) { top = bits.Read(6); left = bits.Read(6); bottom = bits.Read(6); right = bits.Read(6); }
        int extendedWidth = checked(width + left + right), extendedHeight = checked(height + top + bottom);
        if (window && ((extendedWidth | extendedHeight) & 15) != 0) return false;
        xs[^1] = (extendedWidth - 1) / 16 + 1;
        ys[^1] = (extendedHeight - 1) / 16 + 1;
        if (xs[^1] <= xs[^2] || ys[^1] <= ys[^2]) return false;
        var primary = ReadPlane(ref bits, depth, packRgb);
        if (primary == null || IsGray(format) && primary.Components != 1 || (format == PixelLayout.Cmyk32) != (primary.Components == 4)) return false;
        var extra = interleaved ? ReadPlane(ref bits, depth, false) : null;
        if (interleaved && extra?.Components != 1) return false;
        if (columns * rows > data.Length / 4) return false;
        int tiles = columns * rows;
        int bands = frequency ? 4 - primary.Discard : 1;
        if (extra != null && extra.Discard < primary.Discard) return false;
        int[] offsets = new int[checked(tiles * bands)];
        if (indexed)
        {
            if (bits.Read(16) != 1) return false;
            for (int i = 0; i < offsets.Length; i++) offsets[i] = bits.Offset(forPacket: true);
        }
        else if (offsets.Length != 1) return false;
        int skip = bits.Offset();
        int start = checked(bits.BytePosition + skip);
        int mbWidth = xs[^1], mbHeight = ys[^1];
        if (start > data.Length || (long)mbWidth * mbHeight > (long)(data.Length - start) * 8) return false;
        bool useGrid = overlap != 0 || primary.HasLowpass || primary.Subsampled;
        if (useGrid)
        {
            if ((long)mbWidth * mbHeight * 256 > Array.MaxLength / 4) return false;
            primary.AllocateGrid(mbWidth * mbHeight);
            extra?.AllocateGrid(mbWidth * mbHeight);
        }
        data = data[start..];
        var lengths = new int[offsets.Length];
        int end = data.Length;
        foreach (int i in Enumerable.Range(0, offsets.Length).OrderByDescending(i => offsets[i]))
        {
            if (offsets[i] < 0)
            {
                if (bands != 4 || i % bands != 3) return false;
                continue;
            }
            if (offsets[i] >= end) return false;
            lengths[i] = end - offsets[i];
            end = offsets[i];
        }
        for (int tile = 0; tile < tiles; tile++)
        {
            int index = tile * bands;
            var packet = Packet(data.Slice(offsets[index], lengths[index]));
            var lpPacket = bands >= 2 ? Packet(data.Slice(offsets[index + 1], lengths[index + 1])) : default;
            ref Bits low = ref (frequency ? ref lpPacket : ref packet);
            var hpPacket = bands >= 3 ? Packet(data.Slice(offsets[index + 2], lengths[index + 2])) : default;
            ref Bits high = ref (frequency ? ref hpPacket : ref packet);
            bool hasFlexPacket = bands == 4 && offsets[index + 3] >= 0;
            var flexPacket = hasFlexPacket ? Packet(data.Slice(offsets[index + 3], lengths[index + 3])) : default;
            ref Bits flex = ref (frequency ? ref flexPacket : ref packet);
            int trimBits = frequency && !hasFlexPacket ? 15 : trim ? flex.Read(4) : 0;
            int tx = tile % columns, ty = tile / columns, tileWidth = xs[tx + 1] - xs[tx];
            primary.StartTile(ref packet, tileWidth);
            primary.StartLowpassTile(ref low, tileWidth);
            primary.StartHighpassTile(ref high, tileWidth);
            extra?.StartTile(ref packet, tileWidth);
            extra?.StartLowpassTile(ref low, tileWidth);
            extra?.StartHighpassTile(ref high, tileWidth);
            pixels ??= new uint[checked(width * height)];
            for (int y = ys[ty]; y < ys[ty + 1]; y++)
            for (int x = xs[tx]; x < xs[tx + 1]; x++)
            {
                int mb = y * mbWidth + x;
                int localX = x - xs[tx], localY = y - ys[ty];
                primary.ReadMacroblock(ref packet, ref low, ref high, ref flex, localX, localY, mb, mbWidth, trimBits);
                extra?.ReadMacroblock(ref packet, ref low, ref high, ref flex, localX, localY, mb, mbWidth, trimBits);
                if (useGrid) continue;
                int x0 = x * 16 - left, y0 = y * 16 - top;
                for (int j = Math.Max(0, -y0); j < Math.Min(16, height - y0); j++)
                for (int i = Math.Max(0, -x0); i < Math.Min(16, width - x0); i++)
                {
                    int pos = (y0 + j) * width + x0 + i;
                    int sample = (j * 16) + i;
                    pixels[pos] = Compose(primary, extra, sample, format, alphaOnly, separateAlpha, pixels[pos]);
                }
            }
        }
        if (useGrid)
        {
            primary.ReconstructGrid(xs, ys, hardTiles, overlap);
            extra?.ReconstructGrid(xs, ys, hardTiles, overlap);
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int pos = y * width + x, sample = (top + y) * (mbWidth * 16) + left + x;
                pixels![pos] = Compose(primary, extra, sample, format, alphaOnly, separateAlpha, pixels[pos]);
            }
        }
        return true;
    }

    private static Bits Packet(ReadOnlySpan<byte> data)
    {
        var packet = new Bits(data);
        if (packet.Read(24) != 1) throw new InvalidDataException("Invalid JPEG XR tile start");
        packet.Read(8);
        return packet;
    }

    private static uint Compose(Plane primary, Plane? extra, int sample, PixelLayout format, bool alphaOnly, bool separateAlpha, uint saved)
    {
        if (alphaOnly || format is PixelLayout.GrayFloat or PixelLayout.Gray16) return primary.GraySample(sample);
        uint alpha = extra?.GraySample(sample) ?? (separateAlpha ? saved : primary.Opaque);
        return primary.Color(sample, format, alpha);
    }

    private static int[] ReadTileStarts(ref Bits bits, int count, bool shortHeader)
    {
        var starts = new int[count + 1];
        for (int i = 1; i < count; i++)
        {
            int size = bits.Read(shortHeader ? 8 : 16);
            if (size == 0) throw new InvalidDataException("JPEG XR tile has zero size");
            starts[i] = checked(starts[i - 1] + size);
        }
        return starts;
    }

    private static Plane? ReadPlane(ref Bits bits, SampleDepth depth, bool packRgb)
    {
        int color = bits.Read(3);
        bool scaled = bits.Read(1) != 0;
        int bands = bits.Read(4);
        if (bands > 3 || color > 4) return null;
        if (color is >= 1 and <= 3) bits.Read(8);
        int shift = depth == SampleDepth.Unsigned16 ? bits.Read(8) : 0;
        if (shift > 15) return null;
        int mantissa = depth == SampleDepth.Float ? bits.Read(8) : 0;
        if (mantissa > 23) return null;
        int bias = depth == SampleDepth.Float ? (sbyte)bits.Read(8) : 0;
        var plane = new Plane(color switch { 0 => 1, 4 => 4, _ => 3 }, scaled, bands, color, depth, shift, packRgb, mantissa, bias);
        plane.ReadDcHeader(ref bits);
        plane.ReadLowpassHeader(ref bits);
        plane.ReadHighpassHeader(ref bits);
        bits.Align();
        return plane;
    }
}

using System.Globalization;
using System.Text;
using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static class FloatRasterReader
{
    public static BitmapSource? TryDecode(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith("#?RADIANCE"u8) || data.StartsWith("#?RGBE"u8))
            return ReadRadiance(data);
        if (data.Length >= 3 && data[0] == 'P' && data[1] is (byte)'f' or (byte)'F' && data[2] is 10 or 13)
            return ReadPfm(data);
        return null;
    }

    private static bool ReadLine(ref ReadOnlySpan<byte> data, out string line)
    {
        int end = data.IndexOf((byte)'\n');
        line = "";
        if (end < 0) return false;
        line = Encoding.ASCII.GetString(data[..end]).Trim();
        data = data[(end + 1)..];
        return true;
    }

    private static bool ValidSize(int width, int height) =>
        width > 0 && height > 0 && (long)width * height <= Array.MaxLength / 4;

    private static BitmapSource? ReadPfm(ReadOnlySpan<byte> data)
    {
        if (!ReadLine(ref data, out string magic) || magic is not ("PF" or "Pf")) return null;
        if (!ReadLine(ref data, out string dimensions)) return null;
        string[] fields = dimensions.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 2 || !int.TryParse(fields[0], out int width) || !int.TryParse(fields[1], out int height) ||
            !ValidSize(width, height) || !ReadLine(ref data, out string resolution) ||
            !float.TryParse(resolution, NumberStyles.Float, CultureInfo.InvariantCulture, out float scale) ||
            !float.IsFinite(scale) || scale == 0) return null;
        bool rgb = magic == "PF";
        int count = width * height;
        if ((long)count * (rgb ? 12 : 4) > data.Length) return null;
        var pixels = new uint[count];
        bool little = scale < 0;
        for (int i = 0; i < count; i++)
        {
            float first = ReadSample(ref data, little);
            if (rgb)
            {
                float green = ReadSample(ref data, little);
                float blue = ReadSample(ref data, little);
                pixels[i] = Pack(first, green, blue);
            }
            else pixels[i] = BitConverter.SingleToUInt32Bits(first);
        }
        if (!rgb) StretchGray(pixels);
        return PackedRaster.Freeze(width, height, pixels);
    }

    internal static void StretchGray(Span<uint> pixels, bool useFiniteRange = false)
    {
        double min = useFiniteRange ? double.PositiveInfinity : 255;
        double max = useFiniteRange ? double.NegativeInfinity : 0;
        foreach (uint sample in pixels)
        {
            double value = BitConverter.UInt32BitsToSingle(sample);
            if (useFiniteRange && !double.IsFinite(value)) continue;
            if (value < min) min = value;
            if (value > max) max = value;
        }
        foreach (ref uint pixel in pixels)
        {
            double value = BitConverter.UInt32BitsToSingle(pixel);
            double stretched = value;
            if (max != min && (!useFiniteRange || double.IsFinite(value))) stretched = (value - min) * 255 / (max - min);
            byte gray = double.IsNaN(stretched) ? (byte)0 : (byte)Math.Clamp(Math.Floor(stretched + 0.5), 0, 255);
            pixel = 0xff000000u | gray * 0x010101u;
        }
    }

    private static float ReadSample(ref ReadOnlySpan<byte> data, bool little)
    {
        float value = little ? ReadSingleLittleEndian(data) : ReadSingleBigEndian(data);
        data = data[4..];
        return value;
    }

    private static uint Pack(float red, float green, float blue) =>
        0xff000000u | ((uint)Sample(red) << 16) | ((uint)Sample(green) << 8) | Sample(blue);

    internal static byte Sample(float value) => (byte)Math.Clamp(MathF.Round(value * 255), 0, 255);

    private static BitmapSource? ReadRadiance(ReadOnlySpan<byte> data)
    {
        if (!ReadLine(ref data, out string magic) || magic is not ("#?RADIANCE" or "#?RGBE")) return null;
        while (true)
        {
            if (!ReadLine(ref data, out string header)) return null;
            if (header.Length == 0) break;
            if (header.StartsWith("FORMAT=", StringComparison.Ordinal) && header != "FORMAT=32-bit_rle_rgbe")
                return null;
        }
        if (!ReadLine(ref data, out string dimensions)) return null;
        string[] fields = dimensions.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 4 || !Axis(fields[0]) || !Axis(fields[2]) || fields[0][1] == fields[2][1] ||
            !int.TryParse(fields[1], out int rows) || !int.TryParse(fields[3], out int length) ||
            !ValidSize(length, rows) || rows * 4L > data.Length) return null;
        bool vertical = fields[0][1] == 'Y';
        int width = vertical ? length : rows, height = vertical ? rows : length;
        bool reverseRows = fields[0][0] == (vertical ? '+' : '-');
        bool reverseLine = fields[2][0] == (vertical ? '-' : '+');
        var pixels = new uint[width * height];
        var scan = new uint[length];
        for (int row = 0; row < rows; row++)
        {
            if (!ReadRadianceRow(ref data, scan)) return null;
            int first = reverseRows ? rows - 1 - row : row;
            for (int i = 0; i < length; i++)
            {
                int next = reverseLine ? length - 1 - i : i;
                uint value = scan[i];
                int exponent = (int)(value >> 24);
                float factor = exponent == 0 ? 0 : MathF.ScaleB(1f, exponent - 136);
                pixels[vertical ? first * width + next : next * width + first] =
                    Pack((byte)value * factor, (byte)(value >> 8) * factor, (byte)(value >> 16) * factor);
            }
        }
        return PackedRaster.Freeze(width, height, pixels);
    }

    private static bool Axis(string axis) =>
        axis.Length == 2 && axis[0] is '+' or '-' && axis[1] is 'X' or 'Y';

    private static bool ReadRadianceRow(ref ReadOnlySpan<byte> data, Span<uint> scan)
    {
        if (data.Length < 4) return false;
        if (scan.Length is >= 8 and <= 32767 && data[0] == 2 && data[1] == 2 && data[2] < 128)
        {
            if (ReadUInt16BigEndian(data[2..]) != scan.Length) return false;
            data = data[4..];
            scan.Clear();
            for (int shift = 0; shift < 32; shift += 8)
            {
                int x = 0;
                while (x < scan.Length)
                {
                    if (data.IsEmpty) return false;
                    int code = data[0], count = code > 128 ? code - 128 : code;
                    int size = code > 128 ? 1 : count;
                    if (count == 0 || count > scan.Length - x || size >= data.Length) return false;
                    for (int i = 0; i < count; i++) scan[x++] |= (uint)data[code > 128 ? 1 : i + 1] << shift;
                    data = data[(1 + size)..];
                }
            }
            return true;
        }
        int shiftCount = 0, written = 0;
        while (written < scan.Length)
        {
            if (data.Length < 4) return false;
            uint value = ReadUInt32LittleEndian(data);
            data = data[4..];
            if ((value & 0xffffff) != 0x010101)
            {
                scan[written++] = value;
                shiftCount = 0;
                continue;
            }
            if (written == 0 || shiftCount > 24) return false;
            long count = (long)(value >> 24) << shiftCount;
            if (count > scan.Length - written) return false;
            scan.Slice(written, (int)count).Fill(scan[written - 1]);
            written += (int)count;
            shiftCount += 8;
        }
        return true;
    }
}

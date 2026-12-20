using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static class NetpbmReader
{
    public static BitmapSource? TryDecode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 3 || data[0] != 'P' || data[1] < '1' || data[1] > '6' ||
            !WhiteSpace(data[2]) && data[2] != '#') return null;
        int kind = data[1] - '0';
        data = data[2..];
        bool mono = kind is 1 or 4, rgb = kind is 3 or 6, raw = kind >= 4;
        int width = Number(ref data), height = Number(ref data), max = mono ? 1 : Number(ref data);
        if (width <= 0 || height <= 0 || (long)width * height > Array.MaxLength / 4 || max is < 1 or > 65535)
            return null;
        int count = width * height, channels = rgb ? 3 : 1;
        long rowBytes = mono && raw ? ((long)width + 7) / 8 : (long)width * channels * (raw && max > 255 ? 2 : 1);
        if (raw)
        {
            if (data.StartsWith("#"u8)) SkipComment(ref data);
            if (data.IsEmpty || !WhiteSpace(data[0])) return null;
            data = data[1..];
        }
        if (rowBytes * height > data.Length) return null;
        var pixels = new uint[count];
        if (kind == 4)
        {
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                    pixels[y * width + x] = (data[x / 8] & (128 >> (x % 8))) == 0 ? uint.MaxValue : 0xff000000u;
                data = data[(int)rowBytes..];
            }
        }
        else
        {
            bool gray16 = !rgb && max > 255;
            uint minValue = 255, maxValue = 0;
            for (int i = 0; i < count; i++)
            {
                uint pixel = 0;
                for (int ch = 0; ch < channels; ch++)
                {
                    int sample;
                    if (raw)
                    {
                        sample = max > 255 ? ReadUInt16BigEndian(data) : data[0];
                        data = data[(max > 255 ? 2 : 1)..];
                    }
                    else if (mono)
                    {
                        SkipSeparators(ref data);
                        if (data.IsEmpty) return null;
                        sample = data[0] - '0';
                        data = data[1..];
                    }
                    else sample = Number(ref data);
                    if ((uint)sample > max) return null;
                    if (gray16)
                    {
                        pixel = (uint)sample * 65535u / (uint)max;
                        minValue = Math.Min(minValue, pixel);
                        maxValue = Math.Max(maxValue, pixel);
                    }
                    else pixel = (pixel << 8) | (uint)((mono ? 1 - sample : sample) * 255 / max);
                }
                pixels[i] = gray16 ? pixel : 0xff000000u | (rgb ? pixel : pixel * 0x010101u);
            }
            if (gray16) PackedRaster.StretchGray16(pixels, minValue, maxValue);
        }
        return PackedRaster.Freeze(width, height, pixels);
    }

    private static int Number(ref ReadOnlySpan<byte> data)
    {
        SkipSeparators(ref data);
        int i = 0, number = 0;
        while (i < data.Length && data[i] is >= (byte)'0' and <= (byte)'9')
        {
            int digit = data[i++] - '0';
            if (number > (int.MaxValue - digit) / 10) return -1;
            number = number * 10 + digit;
        }
        data = data[i..];
        return i == 0 ? -1 : number;
    }

    private static void SkipSeparators(ref ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            if (WhiteSpace(data[0])) data = data[1..];
            else if (data[0] == '#') SkipComment(ref data);
            else break;
        }
    }

    private static void SkipComment(ref ReadOnlySpan<byte> data)
    {
        int end = data.IndexOfAny((byte)'\n', (byte)'\r');
        data = end < 0 ? default : data[end..];
    }

    private static bool WhiteSpace(byte value) => value == ' ' || value is >= 9 and <= 13;
}

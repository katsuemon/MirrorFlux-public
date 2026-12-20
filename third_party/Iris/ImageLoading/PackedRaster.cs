using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static partial class PackedRaster
{
    public static uint ReadBgr(ReadOnlySpan<byte> source, int depth)
    {
        if (depth <= 16) return From16(BinaryPrimitives.ReadUInt16LittleEndian(source), false);
        return depth == 32 ? BinaryPrimitives.ReadUInt32LittleEndian(source)
            : 0xff000000u | (uint)(source[2] << 16 | source[1] << 8 | source[0]);
    }

    public static uint From16(int value, bool rgb565)
    {
        int greenBits = rgb565 ? 6 : 5;
        int blue = (value & 31) * 255 / 31;
        int greenMask = (1 << greenBits) - 1;
        int green = ((value >> 5) & greenMask) * 255 / greenMask;
        int red = ((value >> (5 + greenBits)) & 31) * 255 / 31;
        return 0xff000000u | (uint)(red << 16 | green << 8 | blue);
    }

    public static uint FromRgba32(uint rgba) =>
        (rgba & 0xff00ff00u) | ((rgba >> 16) & 255) | ((rgba & 255) << 16);

    public static void ReadRgb8(ReadOnlySpan<byte> row, Span<uint> target, bool hasAlpha)
    {
        if (hasAlpha)
        {
            var rgba = MemoryMarshal.Cast<byte, uint>(row);
            for (int i = 0; i < target.Length; i++)
                target[i] = FromRgba32(rgba[i]);
        }
        else
        {
            for (int i = 0; i < target.Length; i++)
                target[i] = 0xff000000u | (uint)(row[i * 3] << 16 | row[i * 3 + 1] << 8 | row[i * 3 + 2]);
        }
    }

    public static void StretchGray16(Span<uint> pixels, uint minValue, uint maxValue)
    {
        uint range = maxValue - minValue;
        foreach (ref uint pixel in pixels)
        {
            uint level = range == 0 ? minValue : ((pixel - minValue) * 255 + range / 2) / range;
            pixel = 0xff000000u | level * 0x010101u;
        }
    }

    public static BitmapSource Freeze(int width, int height, uint[] pixels)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, checked(width * 4));
        bitmap.Freeze();
        return bitmap;
    }
}

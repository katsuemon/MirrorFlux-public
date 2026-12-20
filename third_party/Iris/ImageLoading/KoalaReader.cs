using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static class KoalaReader
{
    private static ReadOnlySpan<uint> Palette => [
        0xff000000, 0xffffffff, 0xffaa1111, 0xff0ccccc, 0xffdd33dd, 0xff00bb00, 0xff0000cc, 0xffffff8c,
        0xffcc7722, 0xff884400, 0xffff9988, 0xff5c5c5c, 0xffaaaaaa, 0xff8cffb2, 0xff2794ff, 0xffc4c4c4
    ];

    public static BitmapSource? TryDecode(ReadOnlySpan<byte> data)
    {
        if (data.Length != 10003 || data[0] != 0 || data[1] != 0x60) return null;
        const int width = 320, height = 200;
        var pixels = new uint[width * height];
        Span<uint> colors = stackalloc uint[4];
        colors[0] = Palette[data[10002] & 15];
        for (int cell = 0; cell < 1000; cell++)
        {
            byte screen = data[8002 + cell];
            colors[1] = Palette[screen >> 4];
            colors[2] = Palette[screen & 15];
            colors[3] = Palette[data[9002 + cell] & 15];
            int start = (cell / 40 * width + cell % 40) * 8;
            for (int row = 0; row < 8; row++)
            {
                int bits = data[2 + cell * 8 + row], dest = start + row * width;
                for (int shift = 6; shift >= 0; shift -= 2)
                {
                    uint color = colors[(bits >> shift) & 3];
                    pixels[dest++] = color;
                    pixels[dest++] = color;
                }
            }
        }
        return PackedRaster.Freeze(width, height, pixels);
    }
}

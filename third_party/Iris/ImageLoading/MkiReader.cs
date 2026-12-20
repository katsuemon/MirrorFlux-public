using System.IO;
using System.Windows.Media.Imaging;
using static Iris.Imaging.RetroImage;

namespace Iris.Imaging;

// Maki-chan v1 (MAKI01A / MAKI01B): always a full 640x400, 16-color screen with two pixels per byte.
internal static class MkiReader
{
    private const int Width = 640, Height = 400, Stride = Width / 2;
    private const int PaletteStart = 48, FlagStart = 96, DataStart = 1096;

    public static bool IsMki(ReadOnlySpan<byte> data) =>
        data.StartsWith("MAKI01A "u8) || data.StartsWith("MAKI01B "u8);

    public static BitmapSource Decode(byte[] data, CancellationToken token = default)
    {
        if (!IsMki(data)) throw new NotSupportedException("MKI形式（MAKI01）ではありません。");
        if (data.Length < DataStart) throw Truncated();

        var palette = new int[16];
        for (int i = 0; i < palette.Length; i++)
        {
            int p = PaletteStart + i * 3;
            palette[i] = data[p + 1] << 16 | data[p] << 8 | data[p + 2];
        }
        ExpandNibblePalette(palette);

        // One bit per block of 4x4 bytes says whether a 16-bit map of its changed bytes follows.
        var flags = new MsbBitReader(data, FlagStart);
        var maps = new int[Stride / 4 * (Height / 4)];
        int next = DataStart;
        for (int i = 0; i < maps.Length; i++)
        {
            if (flags.ReadBit() == 0) continue;
            maps[i] = ReadBE16(data, next);
            next += 2;
        }

        // Changed bytes are XORed with the line two (A) or four (B) above.
        int distance = data[6] == 'A' ? 2 : 4;
        var screen = new byte[Stride * Height];
        for (int y = 0; y < Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < Stride; x++)
            {
                int value = y >= distance ? screen[(y - distance) * Stride + x] : 0;
                int map = maps[y / 4 * (Stride / 4) + x / 4];
                if ((map >> (15 - (y & 3) * 4 - (x & 3)) & 1) != 0)
                {
                    if (next >= data.Length) throw Truncated();
                    value ^= data[next++];
                }
                screen[y * Stride + x] = (byte)value;
            }
        }
        return Create(Width, Height, (x, y) => palette[screen[y * Stride + (x >> 1)] >> ((x & 1) == 0 ? 4 : 0) & 15]);
    }
}

using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static Iris.Imaging.RetroImage;

namespace Iris.Imaging;

// PlayStation TIM and PlayStation 2 TIM2. The signature decides, because TIM2 data also appears in .tim files.
// Files holding several pictures, palettes or mipmap levels show the first one.
internal static class TimReader
{
    public static BitmapSource Decode(byte[] data, CancellationToken token = default)
    {
        if (data.AsSpan().StartsWith("TIM2"u8)) return DecodeTim2(data, token);
        if (data.Length >= 8 && ReadLE32(data, 0) == 0x10) return DecodeTim(data, token);
        throw new NotSupportedException("PlayStationのTIM、またはPlayStation 2のTIM2ではありません。");
    }

    private static BitmapSource DecodeTim(byte[] data, CancellationToken token)
    {
        int flags = ReadLE32(data, 4), mode = flags & 7;
        if ((flags & ~15) != 0 || mode > 3) throw new NotSupportedException("このTIMの画素形式には対応していません。");
        int p = 8;
        uint[]? palette = mode < 2 ? GrayPalette(mode == 0 ? 16 : 256) : null;
        if ((flags & 8) != 0)
        {
            int size = BlockSize(data, p);
            if (palette is not null)
            {
                int count = Math.Min(palette.Length, Math.Min(ReadLE16(data, p + 8) * ReadLE16(data, p + 10), (size - 12) / 2));
                Array.Fill(palette, 0xFF000000);
                // Palette entry 0x0000 is the hardware's fully transparent color.
                for (int i = 0; i < count; i++)
                {
                    int word = ReadLE16(data, p + 12 + i * 2);
                    palette[i] = word == 0 ? 0 : Color16(word);
                }
            }
            p += size;
        }

        BlockSize(data, p);
        int stride = ReadLE16(data, p + 8) * 2, height = ReadLE16(data, p + 10);
        int width = mode switch { 0 => stride * 2, 1 => stride, 2 => stride / 2, _ => stride / 3 };
        CheckSize(width, height);
        int start = p + 12;
        if (start + (long)stride * height > data.Length) throw Truncated();
        return Create(width, height, token, (x, y) =>
        {
            int row = start + y * stride;
            return mode switch
            {
                0 => palette![data[row + (x >> 1)] >> ((x & 1) * 4) & 15],
                1 => palette![data[row + x]],
                2 => Color16(ReadLE16(data, row + x * 2)),
                _ => Color24(data, row + x * 3),
            };
        });
    }

    private static int BlockSize(byte[] data, int offset)
    {
        int size = ReadLE32(data, offset);
        if (size < 12 || offset + 12 > data.Length || size > data.Length - offset) throw Truncated();
        return size;
    }

    private static BitmapSource DecodeTim2(byte[] data, CancellationToken token)
    {
        if (data.Length < 16) throw Truncated();
        if (ReadLE16(data, 6) == 0) throw new InvalidDataException("TIM2に画像がありません。");
        int picture = data[5] == 0 ? 16 : 128;
        if (picture + 48 > data.Length) throw Truncated();
        long imageSize = (uint)ReadLE32(data, picture + 8);
        int headerSize = ReadLE16(data, picture + 12), colors = ReadLE16(data, picture + 14);
        int clutType = data[picture + 18], type = data[picture + 19];
        int width = ReadLE16(data, picture + 20), height = ReadLE16(data, picture + 22);
        int bits = type switch
        {
            1 => 16, 2 => 24, 3 => 32, 4 => 4, 5 => 8,
            _ => throw new NotSupportedException("このTIM2の画素形式には対応していません。"),
        };
        CheckSize(width, height);
        if (headerSize < 48) throw new InvalidDataException("TIM2のヘッダーが不正です。");
        int start = picture + headerSize;
        long length = ((long)width * height * bits + 7) / 8;
        if (start + length > data.Length) throw Truncated();

        uint[]? palette = null;
        if (bits <= 8)
        {
            palette = GrayPalette(1 << bits);
            if (colors > 0) ReadClut(data, start + imageSize, colors, clutType, bits, palette);
        }

        // Alpha that is zero everywhere means the field was left unused, not an invisible picture.
        bool opaque = palette is not null && palette.All(c => c >> 24 == 0);
        if (bits == 32)
        {
            opaque = true;
            for (int i = 0; i < width * height && opaque; i++) opaque = data[start + i * 4 + 3] == 0;
        }
        uint force = opaque ? 0xFF000000 : 0;
        return Create(width, height, token, (x, y) =>
        {
            int i = y * width + x;
            return force | bits switch
            {
                4 => palette![data[start + (i >> 1)] >> ((i & 1) * 4) & 15],
                8 => palette![data[start + i]],
                16 => Color16(ReadLE16(data, start + i * 2)),
                24 => Color24(data, start + i * 3),
                _ => Color32(data, start + i * 4),
            };
        });
    }

    private static void ReadClut(byte[] data, long offset, int colors, int clutType, int bits, uint[] palette)
    {
        int size = (clutType & 0x3F) switch
        {
            1 => 2, 2 => 3, 3 => 4,
            _ => throw new NotSupportedException("このTIM2のパレット形式には対応していません。"),
        };
        if (offset + (long)colors * size > data.Length) throw Truncated();
        // CSM1 palettes keep the GS memory layout, where entries 8-15 and 16-23 of every 32 trade places.
        // 16-color palettes use it only when several are combined into one block (flag 0x40).
        bool swizzled = (clutType & 0xC0) == (bits == 8 ? 0 : 0x40);
        Array.Fill(palette, 0xFF000000);
        for (int i = 0; i < palette.Length; i++)
        {
            int entry = i;
            if (swizzled && colors > 16)
                entry = (i & 0x18) switch { 8 => i + 8, 16 => i - 8, _ => i };
            if (entry >= colors) continue;
            int p = (int)offset + entry * size;
            palette[i] = size switch { 2 => Color16(ReadLE16(data, p)), 3 => Color24(data, p), _ => Color32(data, p) };
        }
    }

    private static uint[] GrayPalette(int count) =>
        [.. Enumerable.Range(0, count).Select(i => 0xFF000000 | (uint)(i * 255 / (count - 1)) * 0x010101)];

    private static uint Color16(int word)
    {
        static uint Channel(int value) => (uint)(value << 3 | value >> 2);
        return 0xFF000000 | Channel(word & 31) << 16 | Channel(word >> 5 & 31) << 8 | Channel(word >> 10 & 31);
    }

    private static uint Color24(byte[] data, int p) =>
        0xFF000000 | (uint)data[p] << 16 | (uint)data[p + 1] << 8 | data[p + 2];

    // The GS treats alpha 0x80 as fully opaque.
    private static uint Color32(byte[] data, int p) =>
        (uint)Math.Min(255, (data[p + 3] * 255 + 64) / 128) << 24 | Color24(data, p) & 0xFFFFFF;

    private static BitmapSource Create(int width, int height, CancellationToken token, Func<int, int, uint> argbAt)
    {
        var pixels = new uint[width * height];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++) pixels[y * width + x] = argbAt(x, y);
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }
}

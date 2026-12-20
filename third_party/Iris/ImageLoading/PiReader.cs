using System.IO;
using System.Text;
using System.Windows.Media.Imaging;
using static Iris.Imaging.RetroImage;

namespace Iris.Imaging;

internal static class PiReader
{
    public static bool IsPi(ReadOnlySpan<byte> data) => data.Length >= 18 && data.StartsWith("Pi"u8);

    public static BitmapSource Decode(byte[] data, CancellationToken token = default)
    {
        if (!IsPi(data)) throw new NotSupportedException("Pi形式ではありません。");
        int c = SkipPast(data, SkipPast(data, 2, 0x1A), 0x00);
        if (c + 10 > data.Length) throw Truncated();
        int mode = data[c];
        int aspectX = data[c + 1], aspectY = data[c + 2];
        int depth = data[c + 3];
        if (depth != 4 && depth != 8) throw new NotSupportedException($"{depth}ビットのPi画像には対応していません。");
        string machine = Encoding.ASCII.GetString(data, c + 4, 4);
        int p = c + 10 + ReadBE16(data, c + 8);
        int width = ReadBE16(data, p), height = ReadBE16(data, p + 2);
        CheckSize(width, height);
        int colors = 1 << depth;
        int start = p + 4;
        int[] palette;
        if ((mode & 0x80) == 0)
        {
            if (start + colors * 3 > data.Length) throw Truncated();
            palette = new int[colors];
            for (int i = 0; i < colors; i++)
                palette[i] = data[start + i * 3] << 16 | data[start + i * 3 + 1] << 8 | data[start + i * 3 + 2];
            if (depth == 4) ExpandNibblePalette(palette);
            start += colors * 3;
        }
        else palette = DefaultPalette(colors);

        var table = new byte[colors * colors];
        for (int i = 0; i < colors; i++)
            for (int k = 0; k < colors; k++)
                table[i * colors + k] = (byte)((i - k) & (colors - 1));

        var bits = new MsbBitReader(data, start);
        int prefix = width * 2;
        int end = prefix + width * height;
        var pixels = new byte[end];

        byte ReadColor(byte previous)
        {
            int rank;
            if (bits.ReadBit() == 1) rank = bits.ReadBit();
            else
            {
                int count = 1;
                while (count < depth - 1 && bits.ReadBit() == 1) count++;
                rank = (1 << count) | bits.ReadBits(count);
            }
            int row = previous * colors;
            byte color = table[row + rank];
            Array.Copy(table, row, table, row + 1, rank);
            table[row] = color;
            return color;
        }

        byte first = ReadColor(0);
        byte second = ReadColor(first);
        for (int i = 0; i < prefix; i++) pixels[i] = (i & 1) == 0 ? first : second;

        int last = -1;
        int pos = prefix;
        while (pos < end)
        {
            token.ThrowIfCancellationRequested();
            int position = bits.ReadBits(2);
            if (position == 3) position += bits.ReadBit();
            if (position == last)
            {
                do
                {
                    pixels[pos] = ReadColor(pixels[pos - 1]);
                    if (pos + 1 < end) pixels[pos + 1] = ReadColor(pixels[pos]);
                    pos += 2;
                } while (pos < end && bits.ReadBit() == 1);
                last = -1;
                continue;
            }
            int ones = 0;
            while (bits.ReadBit() == 1)
                if (++ones > 30) throw new InvalidDataException("Piの圧縮データが不正です。");
            long length = (1L << ones) + bits.ReadBits(ones);
            int distance = position switch
            {
                0 => pixels[pos - 2] == pixels[pos - 1] ? 2 : 4,
                1 => width,
                2 => width * 2,
                3 => width - 1,
                _ => width + 1,
            };
            int stop = (int)Math.Min(end, pos + length * 2);
            for (; pos < stop; pos++)
            {
                int source = pos - distance;
                pixels[pos] = pixels[source < 0 ? source & 1 : source];
            }
            last = position;
        }

        int scale = machine != "X68K" && aspectX == 2 && aspectY == 1 ? 2 : 1;
        return Create(width, height, (x, y) => palette[pixels[prefix + y * width + x]], scaleY: scale);
    }

    private static int[] DefaultPalette(int colors)
    {
        var palette = new int[colors];
        for (int i = 0; i < colors; i++)
        {
            if (colors == 16)
            {
                int level = i == 8 ? 0x77 : i < 8 ? 0x99 : 0xFF;
                palette[i] = i is 0 or 8 ? (i == 8 ? 0x777777 : 0) :
                    ((i & 2) != 0 ? level << 16 : 0) | ((i & 4) != 0 ? level << 8 : 0) | ((i & 1) != 0 ? level : 0);
            }
            else
                palette[i] = (i >> 2 & 7) * 255 / 7 << 16 | (i >> 5) * 255 / 7 << 8 | (i & 3) * 85;
        }
        return palette;
    }
}

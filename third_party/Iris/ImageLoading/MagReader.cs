using System.IO;
using System.Windows.Media.Imaging;
using static Iris.Imaging.RetroImage;

namespace Iris.Imaging;

internal static class MagReader
{
    private static readonly int[] CopyX = [0, 2, 4, 8, 0, 2, 0, 2, 4, 0, 2, 4, 0, 2, 4, 0];
    private static readonly int[] CopyY = [0, 0, 0, 0, 1, 1, 2, 2, 2, 4, 4, 4, 8, 8, 8, 16];

    public static bool IsMag(ReadOnlySpan<byte> data) => data.StartsWith("MAKI02  "u8);

    public static BitmapSource Decode(byte[] data, CancellationToken token = default)
    {
        if (!IsMag(data)) throw new NotSupportedException("MAG形式（MAKI02）ではありません。");
        int h = SkipPast(data, 8, 0x1A);
        if (h + 32 > data.Length || data[h] != 0) throw Truncated();
        int machine = data[h + 1];
        int mode = data[h + 3];
        int left = ReadLE16(data, h + 4), top = ReadLE16(data, h + 6);
        int right = ReadLE16(data, h + 8), bottom = ReadLE16(data, h + 10);
        long flagA = h + (long)(uint)ReadLE32(data, h + 12);
        long flagB = h + (long)(uint)ReadLE32(data, h + 16);
        long colorStart = h + (long)(uint)ReadLE32(data, h + 24);
        if (flagA >= data.Length || flagB > data.Length || colorStart > data.Length) throw Truncated();
        if (right < left || bottom < top) throw new InvalidDataException("画像の範囲が不正です。");

        bool full = (mode & 0x80) != 0;
        int colors = full ? 256 : 16;
        if (h + 32 + colors * 3 > data.Length) throw Truncated();
        var palette = new int[colors];
        for (int i = 0; i < colors; i++)
        {
            int p = h + 32 + i * 3;
            palette[i] = data[p + 1] << 16 | data[p] << 8 | data[p + 2];
        }
        if (!full) ExpandNibblePalette(palette);

        int startX = left & (full ? ~3 : ~7);
        int width = right + 1 - startX;
        int height = bottom - top + 1;
        CheckSize(width, height);
        int bytesPerLine = full ? width : (width + 1) >> 1;
        int stride = (bytesPerLine + 3) & ~3;
        int groups = stride >> 2;
        var buffer = new byte[(long)stride * height];
        var deltas = new byte[groups];
        var bits = new MsbBitReader(data, (int)flagA);
        int d = (int)flagB, c = (int)colorStart;

        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = y * stride;
            for (int g = 0; g < groups; g++)
            {
                if (bits.ReadBit() == 1)
                {
                    if (d >= data.Length) throw Truncated();
                    deltas[g] ^= data[d++];
                }
                for (int half = 0; half < 2; half++)
                {
                    int code = half == 0 ? deltas[g] >> 4 : deltas[g] & 15;
                    int x = g * 4 + half * 2;
                    for (int k = 0; k < 2; k++)
                    {
                        if (code == 0)
                        {
                            if (c >= data.Length) throw Truncated();
                            buffer[row + x + k] = data[c++];
                        }
                        else
                        {
                            int sy = y - CopyY[code], sx = x + k - CopyX[code];
                            if (sy < 0 || sx < 0) throw new InvalidDataException("MAGの圧縮データが不正です。");
                            buffer[row + x + k] = buffer[sy * stride + sx];
                        }
                    }
                }
            }
        }

        int offset = left - startX;
        int outWidth = right - left + 1;
        int scale = (mode & 1) != 0 && machine != 0x68 && machine != 0x03 ? 2 : 1;
        return Create(outWidth, height, (x, y) =>
        {
            int sx = x + offset;
            int index = full ? buffer[y * stride + sx]
                : (sx & 1) == 0 ? buffer[y * stride + (sx >> 1)] >> 4 : buffer[y * stride + (sx >> 1)] & 15;
            return palette[index];
        }, scaleY: scale);
    }
}

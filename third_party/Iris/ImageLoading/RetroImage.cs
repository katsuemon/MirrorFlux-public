using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal sealed class MsbBitReader(byte[] data, int offset)
{
    private int _position = offset;
    private int _bit;

    public int ReadBit()
    {
        if (_position >= data.Length) throw new InvalidDataException("画像データが途中で終わっています。");
        int value = (data[_position] >> (7 - _bit)) & 1;
        if (++_bit == 8) { _bit = 0; _position++; }
        return value;
    }

    public int ReadBits(int count)
    {
        int value = 0;
        for (int i = 0; i < count; i++) value = (value << 1) | ReadBit();
        return value;
    }
}

internal static class RetroImage
{
    public static int ReadBE16(byte[] data, int offset) =>
        offset + 2 <= data.Length ? data[offset] << 8 | data[offset + 1] : throw Truncated();

    public static int ReadLE16(byte[] data, int offset) =>
        offset + 2 <= data.Length ? data[offset] | data[offset + 1] << 8 : throw Truncated();

    public static int ReadLE32(byte[] data, int offset) =>
        offset + 4 <= data.Length ? data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24 : throw Truncated();

    public static InvalidDataException Truncated() => new("画像データが壊れているか、途中で終わっています。");

    public static int SkipPast(byte[] data, int start, byte value)
    {
        int index = Array.IndexOf(data, value, start);
        if (index < 0) throw Truncated();
        return index + 1;
    }

    public static void ExpandNibblePalette(int[] palette)
    {
        if (palette.Any(c => (c & 0x0F0F0F) != 0)) return;
        for (int i = 0; i < palette.Length; i++) palette[i] |= palette[i] >> 4 & 0x0F0F0F;
    }

    public static void CheckSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 64L * 1024 * 1024)
            throw new InvalidDataException("画像の大きさが不正です。");
    }

    public static BitmapSource Create(int width, int height, Func<int, int, int> rgbAt, double scaleX = 1, double scaleY = 1)
    {
        int outWidth = Math.Max(1, (int)Math.Round(width * scaleX));
        int outHeight = Math.Max(1, (int)Math.Round(height * scaleY));
        CheckSize(outWidth, outHeight);
        var pixels = new byte[(long)outWidth * outHeight * 4];
        for (int y = 0; y < outHeight; y++)
        {
            int sy = (int)((long)y * height / outHeight);
            for (int x = 0; x < outWidth; x++)
            {
                int rgb = rgbAt((int)((long)x * width / outWidth), sy);
                int p = (y * outWidth + x) * 4;
                pixels[p] = (byte)rgb;
                pixels[p + 1] = (byte)(rgb >> 8);
                pixels[p + 2] = (byte)(rgb >> 16);
                pixels[p + 3] = 255;
            }
        }
        var bitmap = BitmapSource.Create(outWidth, outHeight, 96, 96, PixelFormats.Bgra32, null, pixels, outWidth * 4);
        bitmap.Freeze();
        return bitmap;
    }
}

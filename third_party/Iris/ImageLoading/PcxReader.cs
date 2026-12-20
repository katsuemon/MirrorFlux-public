using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static class PcxReader
{
    public static BitmapSource? TryDecode(ReadOnlySpan<byte> file)
    {
        if (file.Length < 128 || file[0] != 10 || file[1] is not (0 or 2 or 3 or 4 or 5) || file[2] > 1) return null;
        int depth = file[3], planes = file[65], pitch = ReadUInt16LittleEndian(file[66..]);
        if (!(depth == 1 && planes is >= 1 and <= 4 || depth == 8 && planes is 1 or 3)) return null;
        int width = ReadUInt16LittleEndian(file[8..]) - ReadUInt16LittleEndian(file[4..]) + 1;
        int height = ReadUInt16LittleEndian(file[10..]) - ReadUInt16LittleEndian(file[6..]) + 1;
        if (width <= 0 || height <= 0 || (long)width*height > Array.MaxLength/4 || pitch < (width*depth+7)/8) return null;
        var data = file[128..];
        uint[] palette = [];
        if (depth == 1)
        {
            if (planes == 1) palette = [0xff000000u,uint.MaxValue];
            else palette = ReadPalette(file[16..],1<<planes);
        }
        int stride = planes*pitch;
        bool rle = file[2] == 1;
        if (!rle && (long)stride*height > data.Length || rle && (long)data.Length*63 < (long)stride*height) return null;
        var pixels = new uint[width*height];
        var decoded = rle ? new byte[stride] : [];
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row;
            if (rle)
            {
                int written = 0;
                while (written < stride)
                {
                    if (data.IsEmpty) return null;
                    byte value = data[0];
                    data = data[1..];
                    int run = 1;
                    if (value >= 192)
                    {
                        run = value & 63;
                        if (run == 0 || run > stride-written || data.IsEmpty) return null;
                        value = data[0]; data = data[1..];
                    }
                    decoded.AsSpan(written,run).Fill(value);
                    written += run;
                }
                row = decoded;
            }
            else { row = data[..stride]; data = data[stride..]; }
            var dest = pixels.AsSpan(y*width,width);
            for (int x = 0; x < width; x++)
            {
                if (depth == 8)
                    dest[x] = planes == 1 ? row[x] : 0xff000000u|(uint)(row[x]<<16|row[pitch+x]<<8|row[2*pitch+x]);
                else
                {
                    int index = 0, shift = 7-(x&7);
                    for (int p = 0; p < planes; p++) index |= ((row[p*pitch+x/8]>>shift)&1)<<p;
                    dest[x] = palette[index];
                }
            }
        }
        if (depth == 8 && planes == 1)
        {
            palette = data.Length >= 769 && data[^769] == 12 ? ReadPalette(data[^768..],256)
                : Enumerable.Range(0,256).Select(i => 0xff000000u|(uint)i*0x010101u).ToArray();
            for (int i = 0; i < pixels.Length; i++) pixels[i] = palette[pixels[i]];
        }
        return PackedRaster.Freeze(width,height,pixels);
    }

    private static uint[] ReadPalette(ReadOnlySpan<byte> colors, int count)
    {
        var table = new uint[count];
        for (int i = 0; i < count; i++) table[i] = 0xff000000u|(uint)(colors[i*3]<<16|colors[i*3+1]<<8|colors[i*3+2]);
        return table;
    }
}

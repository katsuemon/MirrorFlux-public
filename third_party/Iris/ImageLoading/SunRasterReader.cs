using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static class SunRasterReader
{
    public static BitmapSource? TryDecode(ReadOnlySpan<byte> file)
    {
        if (file.Length < 32 || ReadUInt32BigEndian(file) != 0x59a66a95) return null;
        int width = ReadInt32BigEndian(file[4..]), height = ReadInt32BigEndian(file[8..]), depth = ReadInt32BigEndian(file[12..]);
        int length = ReadInt32BigEndian(file[16..]), type = ReadInt32BigEndian(file[20..]);
        int map = ReadInt32BigEndian(file[24..]), mapBytes = ReadInt32BigEndian(file[28..]);
        if (width <= 0 || height <= 0 || (long)width*height > Array.MaxLength/4 || depth is not (1 or 8 or 24 or 32) ||
            type is < 0 or > 3 || map is < 0 or > 2 || mapBytes < 0 || mapBytes > file.Length-32 ||
            length < 0 || map == 0 && mapBytes != 0) return null;
        var colors = file.Slice(32,mapBytes);
        var data = file[(32+mapBytes)..];
        if (length > data.Length) return null;
        if (length != 0) data = data[..length];
        uint[] palette = [];
        if (depth <= 8)
        {
            int count = 1 << depth;
            palette = new uint[count];
            for (int i = 0; i < count; i++) palette[i] = 0xff000000u | (uint)(i*255/(count-1))*0x010101u;
            if (map == 1)
            {
                int entries = mapBytes/3;
                if (entries == 0 || entries > count || entries*3 != mapBytes) return null;
                for (int i = 0; i < entries; i++)
                    palette[i] = 0xff000000u | (uint)(colors[i]<<16|colors[entries+i]<<8|colors[2*entries+i]);
            }
        }
        int stride = checked((int)(((long)width*depth+15)/16*2));
        if (type != 2 && (long)stride*height > data.Length || type == 2 && (long)data.Length*256 < (long)stride*height) return null;
        var pixels = new uint[width*height];
        var decoded = type == 2 ? new byte[stride] : [];
        int pending = 0;
        byte repeated = 0;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row;
            if (type == 2)
            {
                int written = 0;
                while (written < stride)
                {
                    if (pending == 0)
                    {
                        if (data.IsEmpty) return null;
                        repeated = data[0]; data = data[1..]; pending = 1;
                        if (repeated == 128)
                        {
                            if (data.IsEmpty) return null;
                            pending = data[0]+1; data = data[1..];
                            if (pending > 1)
                            {
                                if (data.IsEmpty) return null;
                                repeated = data[0]; data = data[1..];
                            }
                        }
                    }
                    int take = Math.Min(stride-written,pending);
                    decoded.AsSpan(written,take).Fill(repeated);
                    written += take; pending -= take;
                }
                row = decoded;
            }
            else { row = data[..stride]; data = data[stride..]; }
            var dest = pixels.AsSpan(y*width,width);
            for (int x = 0; x < width; x++)
            {
                if (depth == 1) dest[x] = palette[(row[x/8]>>(7-(x&7)))&1];
                else if (depth == 8) dest[x] = palette[row[x]];
                else
                {
                    int p = x*(depth/8);
                    int alpha = depth == 32 ? row[p++] : 255;
                    int first = row[p], middle = row[p+1], last = row[p+2];
                    dest[x] = (uint)(alpha<<24|middle<<8|(type == 3 ? first<<16|last : last<<16|first));
                }
            }
        }
        return PackedRaster.Freeze(width,height,pixels);
    }
}

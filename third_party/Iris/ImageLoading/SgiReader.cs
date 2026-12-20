using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static class SgiReader
{
    public static BitmapSource? TryDecode(ReadOnlySpan<byte> file)
    {
        if (file.Length < 512 || ReadUInt16BigEndian(file) != 474) return null;
        int storage = file[2], bytes = file[3], dimensions = ReadUInt16BigEndian(file[4..]);
        int width = ReadUInt16BigEndian(file[6..]), height = ReadUInt16BigEndian(file[8..]);
        int channels = ReadUInt16BigEndian(file[10..]);
        if (storage > 1 || bytes is not (1 or 2) || dimensions is < 1 or > 3 || channels is < 1 or > 4 ||
            width == 0 || height == 0 || (long)width * height > Array.MaxLength / 4 ||
            ReadUInt32BigEndian(file[104..]) != 0) return null;
        int rows = channels * height, stride = width * bytes;
        int start = 512 + (storage == 1 ? rows * 8 : 0);
        if (start > file.Length || storage == 0 && (long)rows * stride > file.Length - start) return null;
        var pixels = new uint[width * height];
        var buffer = storage == 1 ? new byte[stride] : [];
        for (int channel = 0; channel < channels; channel++)
        {
            int shift = channels <= 2 ? 24 : channel == 3 ? 24 : 16 - channel * 8;
            for (int row = 0; row < height; row++)
            {
                int index = channel * height + row;
                ReadOnlySpan<byte> samples;
                if (storage == 1)
                {
                    uint offset = ReadUInt32BigEndian(file[(512 + index * 4)..]);
                    uint size = ReadUInt32BigEndian(file[(512 + (rows + index) * 4)..]);
                    if (offset < start || offset > file.Length || size > file.Length - offset ||
                        !Expand(file.Slice((int)offset, (int)size), buffer, bytes)) return null;
                    samples = buffer;
                }
                else samples = file.Slice(start + index * stride, stride);
                var dest = pixels.AsSpan((height - 1 - row) * width, width);
                for (int x = 0; x < width; x++)
                {
                    uint value = bytes == 1 ? samples[x] : (uint)(ReadUInt16BigEndian(samples[(x * 2)..]) + 128) / 257;
                    if (channel == 0)
                        dest[x] = (channels is 1 or 3 ? 0xff000000u : 0u) |
                            (channels <= 2 ? value * 0x010101u : value << 16);
                    else dest[x] |= value << shift;
                }
            }
        }
        return PackedRaster.Freeze(width, height, pixels);
    }

    private static bool Expand(ReadOnlySpan<byte> source, Span<byte> dest, int bytes)
    {
        while (source.Length >= bytes)
        {
            int control = source[bytes - 1], count = control & 127;
            source = source[bytes..];
            if (count == 0) return dest.IsEmpty;
            int length = count * bytes;
            if (length > dest.Length) return false;
            if ((control & 128) != 0)
            {
                if (source.Length < length) return false;
                source[..length].CopyTo(dest);
                source = source[length..];
            }
            else
            {
                if (source.Length < bytes) return false;
                if (bytes == 1) dest[..length].Fill(source[0]);
                else for (int i = 0; i < length; i += 2) source[..2].CopyTo(dest[i..]);
                source = source[bytes..];
            }
            dest = dest[length..];
        }
        return false;
    }
}

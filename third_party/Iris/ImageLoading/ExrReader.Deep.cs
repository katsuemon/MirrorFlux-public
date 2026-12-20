using System.Buffers.Binary;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static partial class ExrReader
{
    private static BitmapSource? ReadDeepScanlines(BinaryReader reader, byte[] file, int minX, int minY, int maxX, int maxY,
        int compression, List<Channel> channels, bool multipart, int firstChunks, long otherChunks, CancellationToken token)
    {
        if (compression is < 0 or > 2 || channels.Any(c => c.XSampling != 1 || c.YSampling != 1) ||
            !channels.Any(c => c.Name == "Z")) return null;
        var rgba = new Channel[4];
        foreach (var channel in channels)
            if (channel.Component is >= 0 and < 4) rgba[channel.Component] = channel;
        bool depthAndAlpha = channels.Count == 2 && rgba[3] != null;
        if (!depthAndAlpha && rgba.Any(c => c == null)) return null;

        int width = checked(maxX - minX + 1), height = checked(maxY - minY + 1), stride = checked(width * 4);
        long table = reader.BaseStream.Position, firstData = checked(table + ((long)height + otherChunks) * 8);
        if (width <= 0 || height <= 0 || firstChunks != height || firstData > file.Length)
            throw new InvalidDataException("Invalid deep OpenEXR chunk table");
        int bytesPerSample = channels.Sum(c => c.Size);
        var pixels = new byte[checked(height * stride)];
        var seen = new bool[height];
        var channelOffsets = new int[4];
        Span<float> color = stackalloc float[4];
        for (int entry = 0; entry < height; entry++)
        {
            token.ThrowIfCancellationRequested();
            long position = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan((int)table + entry * 8));
            if (position < firstData || position > file.Length - 28 - (multipart ? 4 : 0))
                throw new InvalidDataException("Invalid deep OpenEXR chunk offset");
            reader.BaseStream.Position = position;
            if (multipart && reader.ReadInt32() != 0) throw new InvalidDataException("Incorrect deep OpenEXR part");
            int y = checked(reader.ReadInt32() - minY);
            if ((uint)y >= (uint)height || seen[y]) throw new InvalidDataException("Invalid deep OpenEXR row");
            seen[y] = true;
            int countBytes = checked((int)reader.ReadUInt64()), packedBytes = checked((int)reader.ReadUInt64());
            int unpacked = checked((int)reader.ReadUInt64()), start = (int)reader.BaseStream.Position;
            if ((long)start + countBytes + packedBytes > file.Length || countBytes > stride || packedBytes > unpacked)
                throw new InvalidDataException("Invalid deep OpenEXR block lengths");
            var counts = Block(start, countBytes, stride);
            int total = BinaryPrimitives.ReadInt32LittleEndian(counts[^4..]);
            if (total < 0 || (long)total * bytesPerSample != unpacked)
                throw new InvalidDataException("Deep OpenEXR sample count disagrees with block size");
            int offset = 0;
            foreach (var channel in channels)
            {
                if (channel.Component is >= 0 and < 4) channelOffsets[channel.Component] = offset;
                offset += total * channel.Size;
            }
            var samples = Block(start + countBytes, packedBytes, unpacked);
            int index = 0;
            for (int x = 0; x < width; x++)
            {
                int end = BinaryPrimitives.ReadInt32LittleEndian(counts.Slice(x * 4, 4));
                if (end < index || end > total) throw new InvalidDataException("Invalid deep OpenEXR sample range");
                if (depthAndAlpha)
                {
                    pixels[y * stride + x * 4 + 3] = 255;
                    index = end;
                    continue;
                }
                color.Clear();
                for (int i = index; i < end && color[3] < 1; i++)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    float weight = 1 - color[3];
                    for (int c = 0; c < 4; c++)
                    {
                        var channel = rgba[c];
                        var value = samples[(channelOffsets[c] + i * channel.Size)..];
                        float sample = channel.Type switch
                        {
                            0 => BinaryPrimitives.ReadUInt32LittleEndian(value),
                            1 => (float)BinaryPrimitives.ReadHalfLittleEndian(value),
                            _ => BinaryPrimitives.ReadSingleLittleEndian(value)
                        };
                        color[c] += weight * sample;
                    }
                }
                index = end;
                for (int c = 0; c < 4; c++)
                    pixels[y * stride + x * 4 + c] = (byte)Math.Clamp(Math.Round(color[c] * 255), 0, 255);
            }
        }
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        source.Freeze();
        return source;

        ReadOnlySpan<byte> Block(int start, int packed, int size) =>
            packed == size ? file.AsSpan(start, size) : Expand(file, start, packed, size, compression);
    }
}

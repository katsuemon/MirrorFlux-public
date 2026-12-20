using System.IO;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal sealed partial class TiffReader
{
    private bool pixarLittle;

    private bool ReadPixarOrder(BlockDirectory directory, int columns, int bands, int blockWidth, int blockHeight, bool tiled)
    {
        pixarLittle = little;
        Span<byte> probe = stackalloc byte[256];
        for (int i = 0; i < directory.Count; i++)
        {
            if (!directory.TryGet(i, out int offset, out int size)) return false;
            var source = BlockBytes(ref offset, size);
            using var zip = Inflate(source, offset, size);
            int y = i / columns % bands * blockHeight;
            int rows = tiled ? blockHeight : Math.Min(blockHeight, height - y);
            long rowSamples = (long)blockWidth * (separate ? 1 : samples);
            if (rowSamples > Array.MaxLength / 2 || rowSamples * rows > Array.MaxLength / (depth / 8)) return false;
            long remaining = 2 * rowSamples * rows;
            while (remaining > 0)
            {
                var bytes = probe[..(int)Math.Min(probe.Length, remaining)];
                zip.ReadExactly(bytes);
                for (int j = 0; j < bytes.Length; j += 2)
                {
                    bool lowFirst = bytes[j + 1] < 8, highFirst = bytes[j] < 8;
                    if (lowFirst == highFirst) continue;
                    pixarLittle = lowFirst;
                    return true;
                }
                remaining -= bytes.Length;
            }
        }
        return true;
    }

    private bool ExpandPixarLog(Stream stream, Span<byte> output, int columns, int rows)
    {
        int channels = separate ? 1 : samples;
        int rowSamples = checked(columns * channels);
        int bytesPerSample = depth / 8;
        if ((long)rowSamples * bytesPerSample * rows != output.Length) return false;

        var row = new byte[checked(2 * rowSamples)];
        Span<int> previous = stackalloc int[channels];
        for (int y = 0; y < rows; y++)
        {
            stream.ReadExactly(row);
            previous.Clear();
            for (int i = 0; i < rowSamples;)
            {
                for (int c = 0; c < channels; c++, i++)
                {
                    var word = row.AsSpan(i * 2);
                    int delta = pixarLittle ? ReadUInt16LittleEndian(word) : ReadUInt16BigEndian(word);
                    int code = (previous[c] + delta) & 2047;
                    previous[c] = code;
                    if (depth == 8) output[i] = PixarLevels.Bytes[code];
                    else if (depth == 16)
                    {
                        var target = output[(i * 2)..];
                        if (little) WriteUInt16LittleEndian(target, PixarLevels.Words[code]);
                        else WriteUInt16BigEndian(target, PixarLevels.Words[code]);
                    }
                    else
                    {
                        var target = output[(i * 4)..];
                        if (little) WriteSingleLittleEndian(target, PixarLevels.Floats[code]);
                        else WriteSingleBigEndian(target, PixarLevels.Floats[code]);
                    }
                }
            }
            output = output[(rowSamples * bytesPerSample)..];
        }
        return true;
    }

    private static class PixarLevels
    {
        internal static readonly byte[] Bytes = new byte[2048];
        internal static readonly ushort[] Words = new ushort[2048];
        internal static readonly float[] Floats = new float[2048];

        static PixarLevels()
        {
            const int linearCodes = 250, whiteCode = 1250;
            double linearStep = Math.Exp(1d - (double)whiteCode / linearCodes) / linearCodes;
            for (int i = 0; i < Floats.Length; i++)
            {
                float value = (float)(i < linearCodes ? i * linearStep : Math.Exp((double)(i - whiteCode) / linearCodes));
                Floats[i] = value;
                Bytes[i] = (byte)Math.Min(255d, (double)value * 255 + 0.5);
                Words[i] = (ushort)Math.Min(65535d, (double)value * 65535 + 0.5);
            }
        }
    }
}

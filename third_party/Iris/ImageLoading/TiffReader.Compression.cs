using System.IO;
using System.IO.Compression;
using LayerRendering;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal sealed partial class TiffReader
{
    private static readonly byte[] BitReversal = Enumerable.Range(0,256).Select(v =>
    {
        int r = 0;
        for (int i = 0; i < 8; i++) r = (r<<1) | ((v>>i)&1);
        return (byte)r;
    }).ToArray();

    private bool Expand(int offset, int size, Span<byte> output, int columns, int rows)
    {
        byte[] source = BlockBytes(ref offset, size);
        var data = source.AsSpan(offset,size);
        switch (compression)
        {
            case 1:
                if (data.Length < output.Length) return false;
                data[..output.Length].CopyTo(output);
                return true;
            case 32766: case 32809:
                return DecodeGrayRuns(data,output,columns,rows,depth);
            case 2: case 3: case 4: case 32771:
                return TiffFax.Decode(data,output,columns,rows,compression,Scalar(compression == 3 ? 292 : 293,0));
            case 32773:
                PackBits.Decode(data,output);
                return true;
            case 5:
                return DecodeLzw(data,output);
            case 32909:
                using (var zip = Inflate(source, offset, size))
                    return ExpandPixarLog(zip, output, columns, rows);
            case 8: case 32946:
                using (var zip = Inflate(source, offset, size))
                {
                    zip.ReadExactly(output);
                    return true;
                }
            default: return false;
        }
    }

    private byte[] BlockBytes(ref int offset, int size)
    {
        if (!reversed) return file;
        var ordered = new byte[size];
        for (int i = 0; i < size; i++) ordered[i] = BitReversal[file[offset + i]];
        offset = 0;
        return ordered;
    }

    private static ZLibStream Inflate(byte[] data, int offset, int size) =>
        new(new MemoryStream(data, offset, size, writable: false), CompressionMode.Decompress);

    private static bool DecodeGrayRuns(ReadOnlySpan<byte> data, Span<byte> output, int width, int rows, int depth)
    {
        int stride = output.Length / rows;
        for (int y = 0; y < rows; y++)
        {
            var row = output.Slice(y * stride, stride);
            if (depth == 4)
            {
                if (!DecodeThunderRow(ref data, row, width)) return false;
            }
            else if (!DecodeNextRow(ref data, row, width)) return false;
        }
        return true;
    }

    private static bool DecodeThunderRow(ref ReadOnlySpan<byte> data, Span<byte> row, int width)
    {
        int x = 0, value = 0;
        row.Clear();
        while (x < width)
        {
            if (data.IsEmpty) return false;
            int code = data[0], mode = code >> 6;
            data = data[1..];
            if (mode is 0 or 3)
            {
                int count = mode == 0 ? code : 1;
                if (mode == 3) value = code & 15;
                if (count > width - x) return false;
                for (int end = x + count; x < end; x++)
                    row[x / 2] |= (byte)(value << ((1 - (x & 1)) * 4));
                continue;
            }
            int bits = mode + 1, modulus = 1 << bits;
            for (int shift = 6 - bits; shift >= 0; shift -= bits)
            {
                int delta = (code >> shift) & (modulus - 1);
                if (delta == modulus / 2) continue;
                if (x == width) return false;
                value = (value + (delta < modulus / 2 ? delta : delta - modulus)) & 15;
                row[x / 2] |= (byte)(value << ((1 - (x & 1)) * 4));
                x++;
            }
        }
        return true;
    }

    private static bool DecodeNextRow(ref ReadOnlySpan<byte> data, Span<byte> row, int width)
    {
        if (data.IsEmpty) return false;
        if (data[0] is 0 or 64)
        {
            int start = 0, length = row.Length;
            if (data[0] == 64)
            {
                if (data.Length < 5) return false;
                start = ReadUInt16BigEndian(data[1..]);
                length = ReadUInt16BigEndian(data[3..]);
                if (length > row.Length - start) return false;
                row.Fill(255);
                data = data[4..];
            }
            data = data[1..];
            if (length > data.Length) return false;
            data[..length].CopyTo(row[start..]);
            data = data[length..];
            return true;
        }
        row.Clear();
        for (int x = 0; x < width;)
        {
            if (data.IsEmpty) return false;
            int count = data[0] & 63, color = data[0] >> 6;
            if (count > width - x) return false;
            data = data[1..];
            for (int end = x + count; x < end; x++)
                row[x / 4] |= (byte)(color << ((3 - (x & 3)) * 2));
        }
        return true;
    }

    private static bool DecodeLzw(ReadOnlySpan<byte> data, Span<byte> output)
    {
        Span<ushort> prefix = stackalloc ushort[4096];
        Span<byte> suffix = stackalloc byte[4096], stack = stackalloc byte[4096];
        int next = 258, previous = -1, width = 9, count = 0, pos = 0, available = 0, bits = 0;
        byte first = 0;
        while (count < output.Length)
        {
            while (available < width)
            {
                if (pos == data.Length) return false;
                bits = (bits<<8) | data[pos++];
                available += 8;
            }
            available -= width;
            int code = (bits>>available)&((1<<width)-1);
            if (code == 256) { width = 9; next = 258; previous = -1; continue; }
            if (code == 257 || code > next || previous < 0 && code >= 256) return false;
            int entry = code, length = 0;
            if (code == next) { stack[length++] = first; entry = previous; }
            while (entry >= 258) { stack[length++] = suffix[entry]; entry = prefix[entry]; }
            stack[length++] = first = (byte)entry;
            if (length > output.Length-count) return false;
            while (length > 0) output[count++] = stack[--length];
            if (previous >= 0 && next < 4096)
            {
                prefix[next] = (ushort)previous;
                suffix[next++] = first;
                if (width < 12 && next == (1<<width)-1) width++;
            }
            previous = code;
        }
        return true;
    }

    private void UndoPrediction(Span<byte> row, int channels, byte[] scratch)
    {
        if (predictor == 1) return;
        if (predictor == 3)
        {
            for (int i = channels; i < row.Length; i++) row[i] += row[i-channels];
            row.CopyTo(scratch);
            int bytesPerSample = depth / 8;
            int n = row.Length / bytesPerSample;
            for (int i = 0; i < n; i++)
            for (int b = 0; b < bytesPerSample; b++)
                row[i * bytesPerSample + (little ? bytesPerSample - 1 - b : b)] = scratch[b*n+i];
            return;
        }
        int bytes = depth/8, step = bytes*channels;
        for (int i = step; i < row.Length; i += bytes)
        {
            if (bytes == 1) row[i] += row[i-step];
            else if (bytes == 2)
            {
                ushort value = (ushort)(U16(row[i..]) + U16(row[(i-step)..]));
                if (little) WriteUInt16LittleEndian(row[i..],value); else WriteUInt16BigEndian(row[i..],value);
            }
            else
            {
                uint value = U32(row[i..]) + U32(row[(i-step)..]);
                if (little) WriteUInt32LittleEndian(row[i..],value); else WriteUInt32BigEndian(row[i..],value);
            }
        }
    }
}

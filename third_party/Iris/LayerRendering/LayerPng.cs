using System.Buffers.Binary;
using System.IO.Compression;

namespace LayerRendering;

public static class LayerPng
{
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(value =>
    {
        uint crc = (uint)value;
        for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
        return crc;
    }).ToArray();

    public static void Write(Stream output, ReadOnlySpan<byte> rgba, int width, int height, double dpiX, double dpiY, ReadOnlySpan<byte> profile)
    {
        if (width < 1 || height < 1 || rgba.Length != checked(width * height * 4)) throw new ArgumentException("Invalid RGBA dimensions");
        output.Write(new byte[]{137,80,78,71,13,10,26,10});
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 6;
        Chunk(output, "IHDR"u8, header);
        if (!profile.IsEmpty)
        {
            using var payload = new MemoryStream();
            payload.Write("ICC\0\0"u8);
            using (var zip = new ZLibStream(payload, CompressionLevel.Fastest, true)) zip.Write(profile);
            Chunk(output, "iCCP"u8, payload.GetBuffer().AsSpan(0,(int)payload.Length));
        }
        byte[] density = new byte[9];
        BinaryPrimitives.WriteUInt32BigEndian(density, (uint)Math.Round(dpiX / .0254));
        BinaryPrimitives.WriteUInt32BigEndian(density.AsSpan(4), (uint)Math.Round(dpiY / .0254));
        density[8] = 1;
        Chunk(output, "pHYs"u8, density);
        using var compressed = new MemoryStream();
        using (var zip = new ZLibStream(compressed, CompressionLevel.Fastest, true))
        {
            for (int y = 0; y < height; y++)
            {
                zip.WriteByte(0);
                zip.Write(rgba.Slice(y * width * 4, width * 4));
                if(compressed.Length >= 65536) FlushData(output, compressed);
            }
        }
        FlushData(output, compressed);
        Chunk(output, "IEND"u8, []);
    }

    private static void FlushData(Stream output, MemoryStream buffer)
    {
        if(buffer.Length == 0) return;
        Chunk(output, "IDAT"u8, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        buffer.SetLength(0);
    }

    private static void Chunk(Stream stream, ReadOnlySpan<byte> name, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        stream.Write(word);
        stream.Write(name);
        stream.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(word, ChunkChecksum(name, data));
        stream.Write(word);
    }

    public static uint ChunkChecksum(ReadOnlySpan<byte> name, ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in name) crc = CrcTable[(byte)(crc ^ b)] ^ (crc >> 8);
        foreach (byte b in data) crc = CrcTable[(byte)(crc ^ b)] ^ (crc >> 8);
        return ~crc;
    }
}

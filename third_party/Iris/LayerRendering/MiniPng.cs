using System.Buffers.Binary;
using System.IO.Compression;

namespace LayerRendering;

/// <summary>Small PNG reader for 8-bit, non-interlaced grey / RGB / grey+alpha / RGBA images (CLIP STUDIO previews).</summary>
internal static class MiniPng
{
    public static (byte[] Rgba, int Width, int Height) Decode(byte[] png)
    {
        if (png.Length < 33 || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) throw new InvalidDataException("PNG ではありません。");
        int width = 0, height = 0, colorType = 0, channels = 0;
        using var idat = new MemoryStream();
        int position = 8;
        while (position + 12 <= png.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(position, 4));
            if (length < 0 || position + 12 + length > png.Length) break;
            var type = png.AsSpan(position + 4, 4);
            var body = png.AsSpan(position + 8, length);
            if (type.SequenceEqual("IHDR"u8))
            {
                width = BinaryPrimitives.ReadInt32BigEndian(body);
                height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                colorType = body[9];
                if (body[8] != 8 || body[12] != 0) throw new NotSupportedException("この PNG の形式には対応していません。");
                channels = colorType switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => throw new NotSupportedException("この PNG の色形式には対応していません。") };
            }
            else if (type.SequenceEqual("IDAT"u8)) idat.Write(body);
            else if (type.SequenceEqual("IEND"u8)) break;
            position += 12 + length;
        }
        if (width <= 0 || height <= 0 || (long)width * height > 1L << 28) throw new InvalidDataException("PNG の大きさが正しくありません。");
        int stride = width * channels;
        var raw = new byte[(stride + 1) * height];
        idat.Position = 0;
        using (var inflater = new ZLibStream(idat, CompressionMode.Decompress))
        {
            int read = 0, n;
            while (read < raw.Length && (n = inflater.Read(raw, read, raw.Length - read)) > 0) read += n;
        }
        var previous = new byte[stride];
        var current = new byte[stride];
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int filter = raw[y * (stride + 1)];
            Buffer.BlockCopy(raw, y * (stride + 1) + 1, current, 0, stride);
            for (int i = 0; i < stride; i++)
            {
                int a = i >= channels ? current[i - channels] : 0, b = previous[i], c = i >= channels ? previous[i - channels] : 0;
                current[i] = filter switch
                {
                    1 => (byte)(current[i] + a),
                    2 => (byte)(current[i] + b),
                    3 => (byte)(current[i] + (a + b) / 2),
                    4 => (byte)(current[i] + Paeth(a, b, c)),
                    _ => current[i]
                };
            }
            for (int x = 0; x < width; x++)
            {
                int s = x * channels, d = (y * width + x) * 4;
                switch (channels)
                {
                    case 1: rgba[d] = rgba[d + 1] = rgba[d + 2] = current[s]; rgba[d + 3] = 255; break;
                    case 2: rgba[d] = rgba[d + 1] = rgba[d + 2] = current[s]; rgba[d + 3] = current[s + 1]; break;
                    case 3: rgba[d] = current[s]; rgba[d + 1] = current[s + 1]; rgba[d + 2] = current[s + 2]; rgba[d + 3] = 255; break;
                    default: Buffer.BlockCopy(current, s, rgba, d, 4); break;
                }
            }
            (previous, current) = (current, previous);
        }
        return (rgba, width, height);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}

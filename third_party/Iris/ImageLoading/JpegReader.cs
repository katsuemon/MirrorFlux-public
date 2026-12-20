using System.IO;
using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal sealed partial class JpegReader(CancellationToken token, bool? tiffRgb = null, int expectedChannels = 0, bool interpolateChroma = false)
{
    private sealed class Component(int id, int horizontal, int vertical, int quantizer)
    {
        public readonly int Id = id, H = horizontal, V = vertical, Quantizer = quantizer;
        public int BlocksWide, BlocksHigh, Columns, Rows, Predictor;
        public int[]? Scale;
        public bool Accurate;
        public int BlockWidth = 8, BlockHeight = 8;
        public Huffman? Dc, Ac;
        public int DcSelector, AcSelector, DcContext;
        public short[] Coefficients = [];
        public byte[] Samples = [];
        public readonly int[] Precision = Enumerable.Repeat(-1, 64).ToArray();
    }

    private readonly int[][] scales = new int[4][];
    private readonly Huffman?[,] codes = new Huffman[2,4];
    private Component[] components = [];
    private int width, height, maxH, maxV, mcuColumns, mcuRows, restart, adobe = -1;
    private bool progressive, arithmetic, jfif, subtractGreen;
    private byte[]? dcConditions, acConditions;

    public static BitmapSource? TryDecode(ReadOnlySpan<byte> file, CancellationToken token = default, bool interpolateChroma = false)
    {
        if (file.Length < 4 || file[0] != 255 || file[1] != 216) return null;
        return new JpegReader(token, interpolateChroma: interpolateChroma).Read(file);
    }

    internal static BitmapSource? DecodeTiff(ReadOnlySpan<byte> file, bool rgb)
    {
        if (file.Length < 4 || file[0] != 255 || file[1] != 216) return null;
        return new JpegReader(default, rgb).Read(file);
    }

    private BitmapSource? Read(ReadOnlySpan<byte> file) => ReadSamples(file) ? Render() : null;

    internal sealed record TiffRaster(int Width, int Height, (byte[] Samples, int Stride)[] Channels);

    internal static TiffRaster? DecodeTiffSamples(ReadOnlySpan<byte> file, int channels)
    {
        if (!file.StartsWith((ReadOnlySpan<byte>)[255,216])) return null;
        var reader = new JpegReader(default, true, channels);
        if (!reader.ReadSamples(file)) return null;
        var planes = reader.components.Select(c => (c.Samples, c.BlocksWide * c.BlockWidth)).ToArray();
        return new(reader.width, reader.height, planes);
    }

    private bool ReadSamples(ReadOnlySpan<byte> file)
    {
        int pos = 2;
        while (pos < file.Length)
        {
            if (file[pos++] != 255) return false;
            while (pos < file.Length && file[pos] == 255) pos++;
            if (pos == file.Length) return false;
            int marker = file[pos++];
            if (marker == 0xd9)
            {
                if (components.Length == 0 || components.Any(c => c.Precision[0] < 0)) return false;
                if (progressive) FinishProgressive();
                return true;
            }
            if (file.Length - pos < 2) return false;
            int length = ReadUInt16BigEndian(file[pos..]);
            if (length < 2 || length > file.Length - pos) return false;
            var body = file.Slice(pos + 2, length - 2);
            pos += length;
            switch (marker)
            {
                case 0xc0: case 0xc1: case 0xc2: case 0xc9: case 0xca:
                    arithmetic = marker is 0xc9 or 0xca;
                    if (components.Length != 0 || !ReadFrame(body, marker is 0xc2 or 0xca)) return false;
                    break;
                case 0xcc:
                    if (!ReadConditions(body)) return false;
                    break;
                case 0xdb:
                    if (!ReadQuantizers(body)) return false;
                    break;
                case 0xc4:
                    if (!ReadCodes(body)) return false;
                    break;
                case 0xda:
                    if (!ReadScan(body, file, ref pos)) return false;
                    if (tiffRgb.HasValue)
                        while (pos < file.Length - 2 && file[pos] == 0) pos++;
                    break;
                case 0xf8:
                    if (components.Length < 3 || body.Length != 22 ||
                        !body[..4].SequenceEqual((ReadOnlySpan<byte>)[13,0,255,3]) ||
                        body[4] != components[1].Id || body[5] != components[0].Id || body[6] != components[2].Id ||
                        !body[7..].SequenceEqual((ReadOnlySpan<byte>)[128,0,0,0,0, 0,0,1,0,0, 0,0,1,0,0])) return false;
                    subtractGreen = true;
                    break;
                case 0xdd:
                    if (body.Length != 2) return false;
                    restart = ReadUInt16BigEndian(body);
                    break;
                case 0xe0:
                    jfif |= body.StartsWith("JFIF\0"u8);
                    break;
                case 0xee:
                    if (body.Length >= 12 && body.StartsWith("Adobe"u8)) adobe = body[11];
                    break;
                case >= 0xe1 and <= 0xef: case 0xfe: break;
                default: return false;
            }
        }
        return false;
    }

    private bool ReadFrame(ReadOnlySpan<byte> body, bool progressiveFrame)
    {
        if (body.Length < 6 || body[0] != 8) return false;
        height = ReadUInt16BigEndian(body[1..]); width = ReadUInt16BigEndian(body[3..]);
        int count = body[5];
        if (width == 0 || height == 0 || (long)width * height > Array.MaxLength / 4 ||
            (expectedChannels != 0 ? count != expectedChannels : count is not (1 or 3 or 4)) || body.Length != 6 + 3 * count) return false;
        progressive = progressiveFrame;
        components = new Component[count];
        for (int i = 0; i < count; i++)
        {
            int p = 6 + 3 * i, h = body[p+1] >> 4, v = body[p+1] & 15;
            if (h is < 1 or > 4 || v is < 1 or > 4 || body[p+2] > 3) return false;
            for (int j = 0; j < i; j++) if (components[j].Id == body[p]) return false;
            maxH = Math.Max(maxH, h); maxV = Math.Max(maxV, v);
            components[i] = new(body[p], h, v, body[p+2]) { Accurate = tiffRgb.HasValue || interpolateChroma };
        }
        mcuColumns = (width + maxH * 8 - 1) / (maxH * 8);
        mcuRows = (height + maxV * 8 - 1) / (maxV * 8);
        foreach (var c in components)
        {
            if (expectedChannels != 0 && (c.H != maxH || c.V != maxV)) return false;
            if (tiffRgb == false && count == 3)
            {
                if (maxH % (2 * c.H) == 0) c.BlockWidth = 16;
                if (maxV % (2 * c.V) == 0) c.BlockHeight = 16;
            }
            c.BlocksWide = mcuColumns * c.H; c.BlocksHigh = mcuRows * c.V;
            c.Columns = (width * c.H + maxH * 8 - 1) / (maxH * 8);
            c.Rows = (height * c.V + maxV * 8 - 1) / (maxV * 8);
        }
        return true;
    }

    private bool ReadQuantizers(ReadOnlySpan<byte> body)
    {
        while (!body.IsEmpty)
        {
            int table = body[0] & 15, precision = body[0] >> 4, size = precision + 1;
            if (table > 3 || precision > 1 || body.Length < 1 + size * 64) return false;
            var scale = new int[64]; body = body[1..];
            for (int i = 0; i < 64; i++)
            {
                int value = precision == 0 ? body[i] : ReadUInt16BigEndian(body[(2*i)..]);
                if (value == 0) return false;
                int k = Zigzag[i];
                scale[k] = tiffRgb.HasValue || interpolateChroma ? value : (int)(((long)value * AanScale[k] + 2048) >> 12);
            }
            scales[table] = scale;
            body = body[(size * 64)..];
        }
        return true;
    }

    private bool ReadCodes(ReadOnlySpan<byte> body)
    {
        while (!body.IsEmpty)
        {
            if (body.Length < 17 || (body[0] >> 4) > 1 || (body[0] & 15) > 3) return false;
            int n = 0;
            foreach (byte count in body[1..17]) n += count;
            if (n is < 1 or > 256 || body.Length < 17 + n) return false;
            codes[body[0] >> 4, body[0] & 15] = new Huffman(body[1..17], body.Slice(17, n));
            body = body[(17+n)..];
        }
        return true;
    }

    private static InvalidDataException Invalid() => new("Invalid JPEG scan data.");
}

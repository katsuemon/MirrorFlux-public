using System.IO;

namespace Iris.Imaging;

internal sealed class WebpLosslessReader(ReadOnlyMemory<byte> payload, CancellationToken token)
{
    private int position, available;
    private uint buffer;

    private int Bits(int count)
    {
        while (available < count)
        {
            if (position == payload.Length) throw new EndOfStreamException();
            buffer |= (uint)payload.Span[position++] << available;
            available += 8;
        }
        int value = (int)(buffer & ((1u << count) - 1));
        buffer >>= count;
        available -= count;
        return value;
    }

    private sealed class Prefix
    {
        private readonly int[] count = new int[16];
        private readonly int[] symbols;
        public Prefix(byte[] lengths)
        {
            for (int i = 0; i < lengths.Length; i++)
                if (lengths[i] != 0) count[lengths[i]]++;
            symbols = new int[count.Sum()];
            if (symbols.Length == 0) throw Invalid();
            int space = 1, offset = 0;
            Span<int> starts = stackalloc int[16];
            for (int len = 1; len < 16; len++)
            {
                space = 2 * space - count[len];
                if (space < 0) throw Invalid();
                starts[len] = offset;
                offset += count[len];
            }
            if (space != 0 && symbols.Length != 1) throw Invalid();
            for (int i = 0; i < lengths.Length; i++)
                if (lengths[i] != 0) symbols[starts[lengths[i]]++] = i;
        }
        public int Read(WebpLosslessReader r)
        {
            if (symbols.Length == 1) return symbols[0];
            int index = 0, offset = 0;
            for (int n = 1; n < 16; n++)
            {
                index = 2 * index + r.Bits(1);
                if (index < count[n]) return symbols[offset + index];
                index -= count[n];
                offset += count[n];
            }
            throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new("WebPの可逆圧縮データが不正です。");

    private Prefix ReadTree(int alphabet)
    {
        var lengths = new byte[alphabet];
        if (Bits(1) != 0)
        {
            int size = Bits(1) + 1;
            for (int i = 0; i < size; i++)
            {
                int value = Bits(i == 0 ? 1 + 7 * Bits(1) : 8);
                if (value >= alphabet) throw Invalid();
                lengths[value] = 1;
            }
            return new(lengths);
        }
        ReadOnlySpan<byte> order = [17,18,0,1,2,3,4,5,16,6,7,8,9,10,11,12,13,14,15];
        int n = 4 + Bits(4);
        var codes = new byte[19];
        for (int i = 0; i < n; i++) codes[order[i]] = (byte)Bits(3);
        var tree = new Prefix(codes);
        int limit = Bits(1) == 0 ? alphabet : 2 + Bits(2 + 2 * Bits(3));
        if (limit > alphabet) throw Invalid();
        byte previous = 8;
        for (int pos = 0; pos < alphabet && limit-- > 0;)
        {
            int symbol = tree.Read(this);
            if (symbol < 16)
            {
                lengths[pos++] = (byte)symbol;
                if (symbol != 0) previous = (byte)symbol;
                continue;
            }
            int run = symbol switch { 16 => 3 + Bits(2), 17 => 3 + Bits(3), _ => 11 + Bits(7) };
            if (run > alphabet - pos) throw Invalid();
            if (symbol == 16) Array.Fill(lengths, previous, pos, run);
            pos += run;
        }
        return new(lengths);
    }

    private static readonly (int X, int Y)[] Neighborhood =
        (from y in Enumerable.Range(0, 8) from x in Enumerable.Range(-7, 16)
         where y > 0 || x > 0 orderby x*x+y*y, Math.Abs(x), x descending select (x,y)).ToArray();

    private int Length(int code)
    {
        if (code < 4) return code + 1;
        int extra = (code - 2) / 2;
        return ((2 + (code & 1)) << extra) + Bits(extra) + 1;
    }

    private static int Tiles(int size, int bits) => ((size - 1) >> bits) + 1;

    private uint[] Image(int width, int height, bool main)
    {
        int cacheBits = 0;
        if (Bits(1) != 0)
        {
            cacheBits = Bits(4);
            if (cacheBits is < 1 or > 11) throw Invalid();
        }
        uint[] cache = cacheBits == 0 ? [] : new uint[1 << cacheBits];
        int blockBits = 0, columns = 0, groupCount = 1;
        uint[] groups = [];
        if (main && Bits(1) != 0)
        {
            blockBits = 2 + Bits(3);
            columns = Tiles(width, blockBits);
            groups = Image(columns, Tiles(height, blockBits), false);
            groupCount = (int)groups.Max(p => (p >> 8) & 65535) + 1;
        }
        var trees = new Prefix[groupCount][];
        for (int i = 0; i < groupCount; i++)
        {
            token.ThrowIfCancellationRequested();
            trees[i] = [ReadTree(280 + cache.Length), ReadTree(256), ReadTree(256), ReadTree(256), ReadTree(40)];
        }
        var pixels = new uint[checked(width * height)];
        int pos = 0, nextCheck = 0;
        void Store(uint value)
        {
            pixels[pos++] = value;
            if (cacheBits != 0) cache[unchecked(value * 0x1e35a7bd) >> (32 - cacheBits)] = value;
        }
        while (pos < pixels.Length)
        {
            if (pos >= nextCheck) { token.ThrowIfCancellationRequested(); nextCheck = pos + 4096; }
            int group = groups.Length == 0 ? 0 : (int)((groups[((pos / width) >> blockBits) * columns + ((pos % width) >> blockBits)] >> 8) & 65535);
            var tree = trees[group];
            int symbol = tree[0].Read(this);
            if (symbol < 256)
            {
                int red = tree[1].Read(this), blue = tree[2].Read(this), alpha = tree[3].Read(this);
                Store((uint)(alpha << 24 | red << 16 | symbol << 8 | blue));
            }
            else if (symbol >= 280) Store(cache[symbol - 280]);
            else
            {
                int length = Length(symbol - 256), code = Length(tree[4].Read(this));
                int distance = code > 120 ? code - 120 : Math.Max(1, Neighborhood[code-1].X + width * Neighborhood[code-1].Y);
                if (distance > pos || length > pixels.Length - pos) throw Invalid();
                while (length-- > 0) Store(pixels[pos - distance]);
            }
        }
        return pixels;
    }

    private sealed record Transform(int Type, int Width, int Bits, uint[] Data);

    public (int Width, int Height, uint[] Pixels) Decode(int maxPixels = int.MaxValue)
    {
        if (Bits(8) != 47) throw Invalid();
        int width = Bits(14) + 1, height = Bits(14) + 1;
        Bits(1);
        if (Bits(3) != 0 || (long)width * height > maxPixels) throw Invalid();
        return (width,height,DecodePixels(width,height));
    }

    internal uint[] DecodePixels(int width,int height)
    {
        int codedWidth = width;
        var transforms = new Stack<Transform>();
        while (Bits(1) != 0)
        {
            int type = Bits(2);
            if (transforms.Any(t => t.Type == type)) throw Invalid();
            int bits = 0;
            uint[] data = [];
            if (type < 2)
            {
                bits = 2 + Bits(3);
                data = Image(Tiles(codedWidth, bits), Tiles(height, bits), false);
            }
            if (type == 3)
            {
                int colors = Bits(8) + 1;
                bits = colors <= 2 ? 3 : colors <= 4 ? 2 : colors <= 16 ? 1 : 0;
                data = Image(colors, 1, false);
                for (int i = 1; i < colors; i++) data[i] = Add(data[i], data[i - 1]);
            }
            transforms.Push(new(type, codedWidth, bits, data));
            if (type == 3) codedWidth = Tiles(codedWidth, bits);
        }
        var pixels = Image(codedWidth, height, true);
        foreach (var t in transforms) pixels = Undo(t, pixels, height);
        return pixels;
    }

    private static uint Add(uint a, uint b) =>
        (((a & 0xff00ff) + (b & 0xff00ff)) & 0xff00ff) |
        ((((a >> 8 & 0xff00ff) + (b >> 8 & 0xff00ff)) & 0xff00ff) << 8);

    private uint[] Undo(Transform t, uint[] pixels, int height)
    {
        int columns = Tiles(t.Width, t.Bits);
        var output = t.Type == 3 ? new uint[checked(t.Width * height)] : pixels;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < t.Width; x++)
            {
                int i = y*t.Width + x;
                if (t.Type == 3)
                {
                    int bundle = 1 << t.Bits, n = 8 / bundle;
                    uint packed = pixels[y*columns + (x >> t.Bits)] >> 8;
                    int color = (int)((packed >> (n * (x % bundle))) & ((1u << n) - 1));
                    output[i] = color < t.Data.Length ? t.Data[color] : 0;
                    continue;
                }
                uint value = pixels[i];
                if (t.Type == 0)
                {
                    uint pred = y == 0 ? (x == 0 ? 0xff000000 : pixels[i-1]) :
                        x == 0 ? pixels[i-t.Width] :
                        Predict((byte)(t.Data[(y >> t.Bits)*columns+(x >> t.Bits)] >> 8),
                            pixels[i-1], pixels[i-t.Width], pixels[i-t.Width-1], pixels[i-t.Width+1]);
                    pixels[i] = Add(value, pred);
                }
                else
                {
                    int green = (byte)(value >> 8);
                    int red = (byte)(value >> 16), blue = (byte)value;
                    if (t.Type == 2) { red += green; blue += green; }
                    else
                    {
                        uint coefficients = t.Data[(y >> t.Bits)*columns+(x >> t.Bits)];
                        red += ((sbyte)coefficients * (sbyte)green) >> 5;
                        blue += ((sbyte)(coefficients >> 8) * (sbyte)green) >> 5;
                        blue += ((sbyte)(coefficients >> 16) * (sbyte)red) >> 5;
                    }
                    pixels[i] = (value & 0xff00ff00) | (uint)((byte)red << 16 | (byte)blue);
                }
            }
        }
        return output;
    }

    private static uint Predict(int mode, uint left, uint top, uint diagonal, uint right)
    {
        if (mode <= 4) return mode switch { 0 => 0xff000000, 1 => left, 2 => top, 3 => right, _ => diagonal };
        uint predicted = 0;
        int delta = 0;
        for (int shift = 0; shift < 32; shift += 8)
        {
            int l = (byte)(left >> shift), t = (byte)(top >> shift), d = (byte)(diagonal >> shift), r = (byte)(right >> shift);
            int avg = (l + t) / 2;
            if (mode == 11) { delta += Math.Abs(t - d) - Math.Abs(l - d); continue; }
            int v = mode switch
            {
                5 => ((l + r) / 2 + t) / 2, 6 => (l + d) / 2, 7 => avg, 8 => (d + t) / 2,
                9 => (t + r) / 2, 10 => ((l + d) / 2 + (t + r) / 2) / 2,
                12 => Math.Clamp(l+t-d, 0, 255), 13 => Math.Clamp(avg + (avg-d)/2, 0, 255), _ => throw Invalid()
            };
            predicted |= (uint)v << shift;
        }
        return mode == 11 ? (delta < 0 ? left : top) : predicted;
    }
}

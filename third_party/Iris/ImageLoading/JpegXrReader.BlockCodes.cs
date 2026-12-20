using System.IO;

namespace Iris.Imaging;

internal static partial class JpegXrReader
{
    private sealed class Codebook
    {
        private readonly short[] tree = new short[512];

        public Codebook(string codes)
        {
            int symbol = 0;
            foreach (string code in codes.Split(' '))
            {
                int node = 1;
                foreach (char bit in code) node = 2 * node + bit - '0';
                tree[node] = (short)(++symbol);
            }
        }

        public int Read(ref Bits input)
        {
            int node = 1;
            while (tree[node] == 0)
            {
                node = node * 2 + input.Read(1);
                if (node >= tree.Length) throw new InvalidDataException("Invalid JPEG XR VLC");
            }
            return tree[node] - 1;
        }
    }

    private static readonly Codebook[] FirstCodes =
    [
        new("00001 000001 0000000 0000001 00100 010 00101 1 00110 0001 00111 011"),
        new("0010 00010 000000 000001 0011 010 00011 11 011 100 00001 101"),
        new("11 001 0000000 0000001 00001 010 0000010 011 100 101 0000011 0001"),
        new("001 11 0000000 00001 00010 010 0000001 011 00011 100 000001 101"),
        new("010 1 0000001 0001 0000010 011 00000000 0010 0000011 0011 00000001 00001")
    ];
    private static readonly Codebook[] IndexCodes =
    [
        new("1 00000 001 00001 01 0001"), new("01 0000 10 0001 11 001"),
        new("0000 0001 01 10 11 001"), new("00000 00001 01 1 0001 001")
    ];
    private static readonly sbyte[][] FirstDeltas =
    [
        [1,1,1,1,1,0,0,-1,2,1,0,0], [2,2,-1,-1,-1,0,-2,-1,0,0,-2,-1],
        [-1,1,0,2,0,0,0,0,-2,0,1,1], [0,1,0,1,-2,0,-1,-1,-2,-1,-2,-2]
    ];
    private static readonly sbyte[][] IndexDeltas = [[-1,1,1,1,0,1], [-2,0,0,2,0,0], [-1,-1,0,1,-2,0]];

    private sealed class IndexModel(Codebook[] codes, sbyte[][] deltas)
    {
        private int table = 1, low, high;
        public int Read(ref Bits input)
        {
            int symbol = codes[table].Read(ref input);
            low += deltas[Math.Max(0, table - 1)][symbol];
            high += deltas[Math.Min(table, deltas.Length - 1)][symbol];
            return symbol;
        }

        public void Adapt()
        {
            if (low < -8 && table > 0) table--;
            else if (high > 8 && table + 1 < codes.Length) table++;
            else
            {
                low = Math.Clamp(low, -64, 64);
                high = Math.Clamp(high, -64, 64);
                return;
            }
            low = high = 0;
        }
    }

    private sealed class BlockCodes
    {
        private readonly IndexModel[] first = [new(FirstCodes, FirstDeltas), new(FirstCodes, FirstDeltas)];
        private readonly IndexModel[] next = Enumerable.Range(0, 4).Select(_ => new IndexModel(IndexCodes, IndexDeltas)).ToArray();
        private readonly LevelCode[] levels = [new(), new()];

        public void Adapt()
        {
            foreach (var model in first) model.Adapt();
            foreach (var model in next) model.Adapt();
            foreach (var level in levels) level.Adapt();
        }

        public int Read(ref Bits input, int component, scoped Span<int> coefficients, int[] scan, int[] totals, int firstPosition = 1)
        {
            int chroma = component == 0 ? 0 : 1;
            int index = first[chroma].Read(ref input);
            int continuation = index >> 2, context = (index & 1) & continuation;
            int level = SignedLevel(ref input, (index & 2) != 0, context);
            int position = firstPosition + ((index & 1) == 0 ? Run(ref input, 15 - firstPosition) : 0);
            int count = 0;
            while (true)
            {
                if (position >= 16) throw new InvalidDataException("JPEG XR block run exceeds 15 coefficients");
                coefficients[scan.Length == 0 ? position - firstPosition : scan[position]] = level;
                if (scan.Length != 0 && ++totals[position] > totals[position - 1] && position > 1)
                {
                    (totals[position], totals[position - 1]) = (totals[position - 1], totals[position]);
                    (scan[position], scan[position - 1]) = (scan[position - 1], scan[position]);
                }
                count++;
                if (continuation == 0) return count;
                position++;
                if (continuation == 2) position += Run(ref input, 15 - position);
                index = position switch
                {
                    < 14 => next[2 * chroma + context].Read(ref input),
                    14 => input.Read(1) == 0 ? 0 : input.Read(1) == 0 ? 2 : 1 + 2 * input.Read(1),
                    15 => input.Read(1),
                    _ => throw new InvalidDataException("Invalid JPEG XR coefficient location")
                };
                continuation = index >> 1;
                context &= continuation;
                level = SignedLevel(ref input, (index & 1) != 0, context);
            }
        }

        private int SignedLevel(ref Bits input, bool extended, int context)
        {
            int sign = input.Read(1);
            int magnitude = extended ? levels[context].ReadHigh(ref input) + 1 : 1;
            return sign == 0 ? magnitude : -magnitude;
        }

        private static int Run(ref Bits bits, int maximum)
        {
            if (maximum < 1) throw new InvalidDataException("Invalid JPEG XR zero run");
            if (maximum < 5)
            {
                int length = 1;
                while (length < maximum && bits.Read(1) == 0) length++;
                return length;
            }
            int index = 0;
            while (index < 3 && bits.Read(1) == 0) index++;
            if (index == 3) index += bits.Read(1);
            int group = maximum <= 6 ? 2 : maximum <= 10 ? 1 : 0;
            ReadOnlySpan<byte> bases = [1,2,3,5,7, 1,2,3,5,7, 1,2,3,4,5];
            ReadOnlySpan<byte> sizes = [0,0,1,1,3, 0,0,1,1,2, 0,0,0,0,1];
            int slot = group * 5 + index;
            return bases[slot] + bits.Read(sizes[slot]);
        }
    }
}

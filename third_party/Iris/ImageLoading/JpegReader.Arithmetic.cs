namespace Iris.Imaging;

internal sealed partial class JpegReader
{
    private bool ReadConditions(ReadOnlySpan<byte> data)
    {
        if ((data.Length & 1) != 0) return false;
        for (int i = 0; i < data.Length; i += 2)
        {
            int id = data[i] & 15, value = data[i + 1];
            switch (data[i] >> 4)
            {
                case 0 when (value & 15) <= (value >> 4):
                    (dcConditions ??= Enumerable.Repeat((byte)0x10, 16).ToArray())[id] = (byte)value;
                    break;
                case 1 when value <= 63:
                    (acConditions ??= Enumerable.Repeat((byte)5, 16).ToArray())[id] = (byte)value;
                    break;
                default: return false;
            }
        }
        return true;
    }

    private ref struct ArithmeticScan
    {
        private readonly ReadOnlySpan<byte> source;
        private readonly byte[][] dc, ac;
        private readonly byte[]? dcConditions, acConditions;
        private int position, interval, code, buffer, available;

        internal ArithmeticScan(ReadOnlySpan<byte> source, int start, Component[] scan, JpegReader reader)
        {
            this.source = source;
            position = start;
            dc = new byte[16][];
            ac = new byte[16][];
            dcConditions = reader.dcConditions;
            acConditions = reader.acConditions;
            foreach (var component in scan)
            {
                dc[component.DcSelector] ??= new byte[49];
                ac[component.AcSelector] ??= new byte[245];
            }
            ResetCode();
        }

        private void ResetCode()
        {
            available = 0;
            interval = 65536;
            code = (ReadByte() << 8) | ReadByte();
        }

        private int ReadByte()
        {
            if (position >= source.Length) throw Invalid();
            int value = source[position];
            if (value != 255) { position++; return value; }
            if (position + 1 >= source.Length) throw Invalid();
            if (source[position + 1] != 0) return 0;
            position += 2;
            return 255;
        }

        internal int FindMarker()
        {
            while (position < source.Length - 1)
            {
                if (source[position] != 255) position++;
                else if (source[position + 1] == 0) position += 2;
                else return position;
            }
            throw Invalid();
        }

        internal void Restart(int number)
        {
            FindMarker();
            do { position++; } while (position < source.Length && source[position] == 255);
            if (position == source.Length || source[position++] != 0xd0 + (number & 7)) throw Invalid();
            foreach (var table in dc) if (table != null) Array.Clear(table);
            foreach (var table in ac) if (table != null) Array.Clear(table);
            ResetCode();
        }

        private int Decision(ref byte state)
        {
            uint transition = ProbabilityStates[state & 127];
            int qe = (ushort)transition, mps = state >> 7;
            int split = interval - qe;
            bool upper = code >= split;
            if (!upper && split >= 32768)
            {
                interval = split;
                return mps;
            }
            bool lessProbable = upper == (split >= qe);
            if (upper) code -= split;
            interval = upper ? qe : split;
            state = (byte)((state & 128) ^ (byte)(transition >> (lessProbable ? 24 : 16)));
            while (interval < 32768)
            {
                if (available == 0) { buffer = ReadByte(); available = 8; }
                interval <<= 1;
                code = (code << 1) | ((buffer >> --available) & 1);
            }
            return lessProbable ? mps ^ 1 : mps;
        }

        private int FixedBit()
        {
            byte state = 0;
            return Decision(ref state);
        }

        private int Magnitude(byte[] bins, int first, int second, int third)
        {
            if (Decision(ref bins[first]) == 0) return 1;
            if (Decision(ref bins[second]) == 0) return 2;
            int top = 2, index = third;
            while (Decision(ref bins[index]) != 0)
            {
                if (top >= 16384) throw Invalid();
                top <<= 1;
                index++;
            }
            int magnitude = top;
            for (int bit = top >> 1; bit != 0; bit >>= 1)
                if (Decision(ref bins[index + 14]) != 0) magnitude |= bit;
            return magnitude + 1;
        }

        internal void ReadBlock(Component component, scoped Span<short> block, int first, int last, int high, int low)
        {
            if (first == 0)
            {
                if (high != 0) block[0] |= (short)(FixedBit() << low);
                else
                {
                    var bins = dc[component.DcSelector];
                    int context = component.DcContext;
                    component.DcContext = 0;
                    if (Decision(ref bins[context]) != 0)
                    {
                        int sign = Decision(ref bins[context + 1]);
                        int value = Magnitude(bins, context + 2 + sign, 20, 21);
                        int condition = dcConditions?[component.DcSelector] ?? 0x10;
                        if (value > ((1 << (condition & 15)) >> 1))
                            component.DcContext = 4 + sign * 4 + (value > (1 << (condition >> 4)) ? 8 : 0);
                        component.Predictor += sign == 0 ? value : -value;
                    }
                    block[0] = checked((short)(component.Predictor << low));
                }
            }
            if (last == 0) return;
            var acBins = ac[component.AcSelector];
            int k = Math.Max(1, first), previousEnd = k - 1, step = 1 << low;
            if (high != 0)
            {
                previousEnd = last;
                while (previousEnd >= k && block[Zigzag[previousEnd]] == 0) previousEnd--;
            }
            while (k <= last)
            {
                if (k > previousEnd && Decision(ref acBins[3 * (k - 1)]) != 0) break;
                while (true)
                {
                    int context = 3 * (k - 1);
                    ref short coefficient = ref block[Zigzag[k]];
                    if (high != 0 && coefficient != 0)
                    {
                        if (Decision(ref acBins[context + 2]) != 0)
                            coefficient = checked((short)(coefficient + (coefficient > 0 ? step : -step)));
                        break;
                    }
                    if (Decision(ref acBins[context + 1]) != 0)
                    {
                        int sign = FixedBit(), value = 1;
                        if (high == 0)
                        {
                            int split = acConditions?[component.AcSelector] ?? 5;
                            value = Magnitude(acBins, context + 2, context + 2, k <= split ? 189 : 217);
                        }
                        coefficient = checked((short)((sign == 0 ? value : -value) * step));
                        break;
                    }
                    if (++k > last) throw Invalid();
                }
                k++;
            }
        }
    }

    private static ReadOnlySpan<uint> ProbabilityStates => [
        0x81015a1d, 0x0e022586, 0x10031114, 0x1204080b, 0x140503d8, 0x170601da, 0x190700e5,
        0x1c08006f, 0x1e090036, 0x210a001a, 0x230b000d, 0x090c0006, 0x0a0d0003, 0x0c0d0001,
        0x8f0f5a7f, 0x24103f25, 0x26112cf2, 0x2712207c, 0x281317b9, 0x2a141182, 0x2b150cef,
        0x2d1609a1, 0x2e17072f, 0x3018055c, 0x31190406, 0x331a0303, 0x341b0240, 0x361c01b1,
        0x381d0144, 0x391e00f5, 0x3b1f00b7, 0x3c20008a, 0x3e210068, 0x3f22004e, 0x2023003b,
        0x2109002c, 0xa5255ae1, 0x4026484c, 0x41273a0d, 0x43282ef1, 0x4429261f, 0x452a1f33,
        0x462b19a8, 0x482c1518, 0x492d1177, 0x4a2e0e74, 0x4b2f0bfb, 0x4d3009f8, 0x4e310861,
        0x4f320706, 0x303305cd, 0x323404de, 0x3235040f, 0x33360363, 0x343702d4, 0x3538025c,
        0x363901f8, 0x373a01a4, 0x383b0160, 0x393c0125, 0x3a3d00f6, 0x3b3e00cb, 0x3d3f00ab,
        0x3d20008f, 0xc1415b12, 0x50424d04, 0x5143412c, 0x524437d8, 0x53452fe8, 0x5446293c,
        0x56472379, 0x57481edf, 0x57491aa9, 0x484a174e, 0x484b1424, 0x4a4c119c, 0x4a4d0f6b,
        0x4b4e0d51, 0x4d4f0bb6, 0x4d300a40, 0xd0515832, 0x58524d1c, 0x5953438e, 0x5a543bdd,
        0x5b5534ee, 0x5c562eae, 0x5d57299a, 0x56472516, 0xd8595570, 0x5f5a4ca9, 0x605b44d9,
        0x615c3e22, 0x635d3824, 0x635e32b4, 0x5d562e17, 0xdf6056a8, 0x65614f46, 0x666247e5,
        0x676341cf, 0x68643c3d, 0x635d375e, 0x69665231, 0x6a674c0f, 0x6b684639, 0x6763415e,
        0xe96a5627, 0x6c6b50e7, 0x6d674b85, 0x6e6d5597, 0x6f6b504f, 0xee6f5a10, 0x706d5522,
        0xf06f59eb,
    ];
}

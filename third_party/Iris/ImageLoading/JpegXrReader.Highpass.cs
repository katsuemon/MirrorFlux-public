using System.Numerics;

namespace Iris.Imaging;

internal static partial class JpegXrReader
{
    private static readonly Codebook[] GroupCodes = [new("1 01 001 0000 0001"), new("1 000 001 010 011")];
    private static readonly Codebook[] ColorGroupCodes =
    [
        new("010 00000 0010 00001 00010 1 011 00011 0011"),
        new("1 001 010 0001 000001 011 00001 0000000 0000001")
    ];
    private static readonly sbyte[] GroupDeltas = [0, -1, 0, 1, 1];
    private static readonly sbyte[] ColorGroupDeltas = [2, 2, 1, 1, -1, -2, -2, -2, -3];

    private sealed class PatternCode(Codebook[] codes, sbyte[] deltas)
    {
        private int table, discriminant;
        public int Read(ref Bits input)
        {
            int index = codes[table].Read(ref input);
            discriminant += deltas[index];
            return index;
        }
        public void Adapt()
        {
            if (table == 0 && discriminant > 8 || table == 1 && discriminant < -8)
            {
                table ^= 1;
                discriminant = 0;
            }
            else discriminant = Math.Clamp(discriminant, -64, 64);
        }
    }

    private sealed class PatternPredictor
    {
        private int state, ones = -4, zeros = 4;
        public int Apply(int mask, int initial, int blockCount)
        {
            if (state == 0)
            {
                mask ^= initial;
                mask ^= (mask << 1) & 2;
                if (blockCount == 16)
                {
                    mask ^= (mask << 3) & 16;
                    mask ^= (mask << 1) & 32;
                    mask ^= (mask & 0x33) << 2;
                    mask ^= (mask & 0xcc) << 6;
                    mask ^= (mask & 0x3300) << 2;
                }
                else
                    for (int row = 0; row < blockCount - 2; row += 2)
                        mask ^= (mask & (3 << row)) << 2;
            }
            else if (state == 2) mask ^= (1 << blockCount) - 1;
            int count = BitOperations.PopCount((uint)mask) * (16 / blockCount);
            ones = Math.Clamp(ones + count - 3, -16, 15);
            zeros = Math.Clamp(zeros + 13 - count, -16, 15);
            state = ones < 0 && ones < zeros ? 1 : zeros < 0 || ones < 0 ? 2 : 0;
            return mask;
        }
    }

    private sealed partial class Plane
    {
        private bool hpUniform, useLpQp;
        private int[][] hpQuant = [];
        private int[][]? highBlocks;
        private BlockCodes? hpCodes;
        private RefinementModel hpY = new(0), hpUv = new(0);
        private PatternCode? groupCode, blockCode;
        private PatternPredictor patternY = new(), patternUv = new();
        private int[] patterns = [], scanH = [], scanV = [], totalsH = [], totalsV = [];

        public void ReadHighpassHeader(ref Bits bits)
        {
            if (!HasHighpass) return;
            bits.Read(1);
            hpUniform = bits.Read(1) != 0;
            if (hpUniform) hpQuant = ReadQuantizerSets(ref bits, 1);
        }

        public void StartHighpassTile(ref Bits bits, int columns)
        {
            if (!HasHighpass) return;
            if (!hpUniform)
            {
                useLpQp = bits.Read(1) != 0;
                if (useLpQp) hpQuant = lpQuant;
                else hpQuant = ReadQuantizerSets(ref bits, bits.Read(4) + 1);
            }
            hpCodes = new();
            hpY = new(0);
            hpUv = new(0);
            groupCode = new(GroupCodes, GroupDeltas);
            blockCode = Components != 3 ? new(GroupCodes, GroupDeltas) : new(ColorGroupCodes, ColorGroupDeltas);
            patternY = new();
            patternUv = new();
            patterns = new int[checked(columns * Components)];
            scanH = [0,4,1,5,8,2,9,6,12,3,10,13,7,14,11,15];
            scanV = [0,1,2,5,4,3,6,9,8,7,12,15,13,10,11,14];
            totalsH = new int[16];
            totalsV = new int[16];
        }

        private static int RefineMask(ref Bits bits, int count)
        {
            if (count == 1) return 1 << bits.Read(2);
            if (count == 3) return 15 ^ (1 << bits.Read(2));
            if (count != 2) return count == 4 ? 15 : 0;
            int pair = bits.Read(2);
            ReadOnlySpan<byte> pairs = [3,5,6,9,10,12];
            return pairs[pair < 2 ? pair : 2 * pair - 2 + bits.Read(1)];
        }

        private static int Ternary(ref Bits bits) => bits.Read(1) != 0 ? 0 : 2 - bits.Read(1);

        private void ReadPatterns(ref Bits input, scoped Span<int> masks, int x, int y)
        {
            masks.Clear();
            if (Components == 4)
            {
                for (int c = 0; c < Components; c++)
                    ReadPatternGroups(ref input, masks.Slice(c, 1));
            }
            else ReadPatternGroups(ref input, masks);
            for (int c = 0; c < Components; c++)
            {
                int slot = x * Components + c;
                int blockCount = BlocksX(c) * BlocksY(c);
                int leftBit = blockCount == 16 ? 5 : 1, topBit = blockCount == 16 ? 10 : blockCount - 2;
                int initial = x != 0 ? (patterns[slot - Components] >> leftBit) & 1 :
                    y != 0 ? (patterns[slot] >> topBit) & 1 : 1;
                patterns[slot] = masks[c] = (c == 0 ? patternY : patternUv).Apply(masks[c], initial, blockCount);
            }
        }

        private void ReadPatternGroups(ref Bits input, scoped Span<int> masks)
        {
            int groups = RefineMask(ref input, groupCode!.Read(ref input));
            ReadOnlySpan<byte> sizes = [0,2,1,2,2,0], offsets = [0,4,2,8,12,1];
            ReadOnlySpan<byte> patternsByCode = [0,15,3,12,1,2,4,8,5,6,9,10,7,11,13,14];
            for (int g = 0; g < 4; g++)
            {
                if ((groups & (1 << g)) == 0) continue;
                int index = blockCode!.Read(ref input) + 1, color = 0;
                if (index >= 6)
                {
                    color = 1 + Ternary(ref input);
                    if (index == 9) index += Ternary(ref input);
                    index -= 6;
                }
                masks[0] |= patternsByCode[offsets[index] + input.Read(sizes[index])] << (4 * g);
                for (int c = 1; c < masks.Length; c++)
                {
                    if ((color & (1 << (c - 1))) == 0) continue;
                    if (colorFormat == 1) masks[c] |= 1 << g;
                    else if (colorFormat == 2)
                    {
                        ReadOnlySpan<byte> shifts = [0,1,4,5];
                        masks[c] |= shifts[Ternary(ref input) + 1] << shifts[g];
                    }
                    else
                    {
                        int n = input.Read(1) != 0 ? 1 : input.Read(1) != 0 ? 2 : 3 + input.Read(1);
                        masks[c] |= RefineMask(ref input, n) << (4 * g);
                    }
                }
            }
        }

        private void ReadHighpass(ref Bits input, ref Bits flex, int x, int y, int mb, int mbWidth, int qp, int mode, int trim)
        {
            Span<int> masks = stackalloc int[Components];
            ReadPatterns(ref input, masks, x, y);
            if (x % 16 == 0)
                for (int i = 1; i < 16; i++) totalsH[i] = totalsV[i] = 34 - i * 2;
            ReadOnlySpan<byte> order = [0,1,4,5,2,3,6,7,8,9,12,13,10,11,14,15];
            int yCount = 0, uvCount = 0;
            for (int c = 0; c < Components; c++)
            {
                int blocksX = BlocksX(c), blocksY = BlocksY(c), blocksWide = mbWidth * blocksX;
                int blockCount = blocksX * blocksY, mbStart = mb / mbWidth * blocksY * blocksWide + mb % mbWidth * blocksX;
                int bits = (c == 0 ? hpY : hpUv).Bits, step = Step(hpQuant[qp][c], true);
                int tail = Discard == 0 ? Math.Max(0, bits - trim) : 0;
                var plane = highBlocks![c];
                for (int b = 0; b < blockCount; b++)
                {
                    int index = blockCount == 16 ? order[b] : b;
                    int bx = index % blocksX, by = index / blocksX, start = (mbStart + by * blocksWide + bx) * 16;
                    var values = plane.AsSpan(start, 16);
                    if ((masks[c] & (1 << b)) != 0)
                    {
                        int count = hpCodes!.Read(ref input, c, values, mode == 1 ? scanV : scanH, mode == 1 ? totalsV : totalsH);
                        if (c == 0) yCount += count;
                        else uvCount += count;
                    }
                    for (int n = 1; n < 16; n++)
                    {
                        int k = (n % 4) * 4 + n / 4, value = values[k];
                        int refine = flex.Read(tail) << trim;
                        if (value < 0 || value == 0 && refine != 0 && flex.Read(1) != 0) refine = -refine;
                        values[k] = checked((value * (1 << bits) + refine) * step);
                    }
                    int distance = mode == 0 && bx > 0 ? 1 : mode == 1 && by > 0 ? blocksWide : 0;
                    if (distance != 0)
                    {
                        int offset = mode == 0 ? 4 : 1;
                        for (int i = 1; i <= 3; i++)
                            values[i * offset] = checked(values[i * offset] + plane[start - distance * 16 + i * offset]);
                    }
                }
            }
            hpY.Update(yCount);
            if (Components > 1) hpUv.Update(colorFormat switch { 1 => uvCount * 2, 2 => uvCount, 4 => uvCount * 5 >> 4, _ => uvCount >> 1 });
            if (x % 16 == 0 || x == qpRow.Length - 1)
            {
                hpCodes!.Adapt();
                groupCode!.Adapt();
                blockCode!.Adapt();
            }
        }
    }
}

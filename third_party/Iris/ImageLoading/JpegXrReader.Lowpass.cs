using System.IO;
using System.Numerics;

namespace Iris.Imaging;

internal static partial class JpegXrReader
{
    private sealed partial class Plane
    {
        private int dcMode;
        private int[][]? firstLevel;
        private int[][] lpQuant = [];
        private bool lpUniform;
        private RefinementModel lpY = new(4), lpUv = new(4);
        private BlockCodes? lpCodes;
        private int[] scan = [], totals = [], prediction = [], qpRow = [];
        private int zeroCount, fullCount;

        public void ReadLowpassHeader(ref Bits bits)
        {
            if (!HasLowpass) return;
            bits.Read(1);
            lpUniform = bits.Read(1) != 0;
            if (lpUniform) lpQuant = ReadQuantizerSets(ref bits, 1);
        }

        private int[][] ReadQuantizerSets(ref Bits bits, int count)
        {
            var sets = new int[count][];
            for (int i = 0; i < count; i++)
            {
                sets[i] = new int[Components];
                ReadQuantizers(ref bits, sets[i]);
            }
            return sets;
        }

        public void StartLowpassTile(ref Bits bits, int columns)
        {
            if (!HasLowpass) return;
            if (!lpUniform)
            {
                if (bits.Read(1) != 0) lpQuant = [quant];
                else lpQuant = ReadQuantizerSets(ref bits, bits.Read(4) + 1);
            }
            lpCodes = new();
            lpY = new(4);
            lpUv = new(4);
            scan = [0,4,1,5,8,2,9,6,12,3,10,13,7,14,11,15];
            totals = new int[16];
            qpRow = new int[columns];
            prediction = new int[checked(columns * Components * 16)];
            zeroCount = fullCount = 1;
        }

        public void ReadMacroblock(ref Bits dc, ref Bits low, ref Bits high, ref Bits flex, int x, int y, int mb, int mbWidth, int trim)
        {
            int qp = HasLowpass ? ReadQpIndex(ref low, lpQuant.Length) : 0;
            int hpQp = !HasHighpass ? 0 : useLpQp ? qp : ReadQpIndex(ref high, hpQuant.Length);
            DecodeBlock(ref dc, x, y, mb);
            if (!HasLowpass) return;
            if (x % 16 == 0)
                for (int i = 1; i < 16; i++) totals[i] = 34 - i * 2;
            int pattern = ReadLowpassPattern(ref low);
            int chromaCount = 0;
            long horizontal = 0, vertical = 0;
            Span<int> all = stackalloc int[16 * Components];
            all.Clear();
            for (int channel = 0; channel < Components; channel++)
            {
                if (channel == 1 && Subsampled)
                {
                    chromaCount = ReadChromaLowpass(ref low, (pattern & 2) != 0, all[16..]);
                    break;
                }
                var coefficients = all.Slice(channel * 16, 16);
                int nonzero = (pattern & (1 << channel)) == 0 ? 0 :
                    lpCodes!.Read(ref low, channel, coefficients, scan, totals);
                int refinement = (channel == 0 ? lpY : lpUv).Bits;
                if (refinement > 0)
                    for (int i = 1; i < 16; i++)
                        RefineLowpass(ref low, ref coefficients[(i % 4) * 4 + i / 4], refinement);
                if (channel == 0) lpY.Update(nonzero * 12);
                else chromaCount += nonzero;
            }

            Span<int> values = stackalloc int[16];
            for (int channel = 0; channel < Components; channel++)
            {
                int blocksX = BlocksX(channel), blocksY = BlocksY(channel), count = blocksX * blocksY;
                var coefficients = all.Slice(channel * 16, count);
                PredictLowpass(coefficients, x, channel, qp, blocksX);
                if (HasHighpass && channel < 3)
                {
                    int terms = channel == 0 ? 3 : 1;
                    for (int i = 1; i <= terms; i++)
                    {
                        horizontal += Math.Abs((long)coefficients[i]);
                        vertical += Math.Abs((long)coefficients[i * blocksX]);
                    }
                    if (count == 8)
                    {
                        horizontal += Math.Abs((long)coefficients[5]);
                        vertical += Math.Abs((long)coefficients[6]);
                    }
                }
                coefficients[0] = grid![channel][mb];
                int step = Step(lpQuant[qp][channel], channel == 0);
                for (int i = 1; i < count; i++) coefficients[i] = checked(coefficients[i] * step);
                if (count == 16) InverseTransform(coefficients, values);
                else InverseChroma(coefficients, values);
                int stride = mbWidth * blocksX, start = mb / mbWidth * blocksY * stride + mb % mbWidth * blocksX;
                for (int j = 0; j < blocksY; j++)
                    values.Slice(j * blocksX, blocksX).CopyTo(firstLevel![channel].AsSpan(start + j * stride));
            }
            qpRow[x] = qp;
            if (Components > 1) lpUv.Update(chromaCount * (colorFormat switch { 1 => 37, 2 => 18, 4 => 4, _ => 6 }));
            if (x % 16 == 0 || x == qpRow.Length - 1) lpCodes!.Adapt();
            if (HasHighpass)
            {
                int mode = 4 * horizontal < vertical ? 0 : 4 * vertical < horizontal ? 1 : 2;
                ReadHighpass(ref high, ref flex, x, y, mb, mbWidth, hpQp, mode, trim);
            }
        }

        private static void RefineLowpass(ref Bits input, scoped ref int value, int bits)
        {
            int magnitude = checked(Math.Abs(value) * (1 << bits) + input.Read(bits));
            value = value < 0 || value == 0 && magnitude != 0 && input.Read(1) != 0 ? -magnitude : magnitude;
        }

        private int ReadChromaLowpass(ref Bits input, bool coded, scoped Span<int> coefficients)
        {
            ReadOnlySpan<byte> transpose = [0,2,1,3,4,6,5,7];
            ReadOnlySpan<byte> order = colorFormat == 1 ? [1,2,3] : [4,1,2,3,5,6,7];
            int nonzero = 0;
            if (coded)
            {
                Span<int> packed = stackalloc int[14];
                packed.Clear();
                nonzero = lpCodes!.Read(ref input, 1, packed, [], [], 16 - order.Length * 2);
                for (int i = 0; i < order.Length; i++)
                {
                    int k = transpose[order[i]];
                    coefficients[k] = packed[2 * i];
                    coefficients[16 + k] = packed[2 * i + 1];
                }
            }
            if (lpUv.Bits > 0)
                for (int i = 1; i <= order.Length; i++)
                {
                    RefineLowpass(ref input, ref coefficients[transpose[i]], lpUv.Bits);
                    RefineLowpass(ref input, ref coefficients[16 + transpose[i]], lpUv.Bits);
                }
            return nonzero;
        }

        private void PredictLowpass(Span<int> coefficients, int x, int channel, int qp, int blocksX)
        {
            int slot = (x * Components + channel) * 16;
            if (dcMode == 0 && qpRow[x - 1] == qp)
            {
                int left = slot - Components * 16;
                for (int i = blocksX; i < coefficients.Length; i += blocksX)
                    coefficients[i] = checked(coefficients[i] + prediction[left + i]);
            }
            else if (dcMode == 1)
            {
                if (qpRow[x] == qp)
                {
                    if (coefficients.Length == 8)
                    {
                        coefficients[1] = checked(coefficients[1] + prediction[slot + 5]);
                        coefficients[4] = checked(coefficients[4] + prediction[slot + 4]);
                    }
                    else
                        for (int i = 1; i < blocksX; i++)
                            coefficients[i] = checked(coefficients[i] + prediction[slot + i]);
                }
                if (coefficients.Length == 8) coefficients[5] = checked(coefficients[5] + coefficients[1]);
            }
            coefficients.CopyTo(prediction.AsSpan(slot));
        }

        private static int ReadQpIndex(ref Bits bits, int count)
        {
            if (count == 1 || bits.Read(1) == 0) return 0;
            int qp = 1 + bits.Read(1 + BitOperations.Log2((uint)(count - 1)));
            return qp < count ? qp : throw new InvalidDataException("Invalid JPEG XR quantizer index");
        }

        private int ReadLowpassPattern(ref Bits input)
        {
            if (Components != 3)
            {
                int flags = 0;
                for (int c = 0; c < Components; c++) flags |= input.Read(1) << c;
                return flags;
            }
            int maximum = Subsampled ? 3 : 7;
            int pattern;
            if (zeroCount <= 0 || fullCount < 0)
            {
                pattern = 0;
                if (input.Read(1) != 0)
                {
                    if (Subsampled) pattern = input.Read(1) == 0 ? 1 : 2 + input.Read(1);
                    else
                    {
                        int prefix = input.Read(2);
                        pattern = prefix == 0 ? 1 : prefix * 2 + input.Read(1);
                    }
                }
                if (fullCount < zeroCount) pattern = maximum - pattern;
            }
            else pattern = input.Read(Subsampled ? 2 : 3);
            zeroCount = Math.Clamp(zeroCount + (pattern == 0 ? -3 : 1), -8, 7);
            fullCount = Math.Clamp(fullCount + (pattern == maximum ? -3 : 1), -8, 7);
            return pattern;
        }
    }
}

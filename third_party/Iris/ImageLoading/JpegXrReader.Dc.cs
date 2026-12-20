using System.IO;

namespace Iris.Imaging;

internal static partial class JpegXrReader
{
    private sealed class LevelCode
    {
        private int table, discriminant;

        public int ReadHigh(ref Bits input)
        {
            int symbol;
            if (table == 0 && input.Read(1) == 1) symbol = 1 + input.Read(1);
            else
            {
                int zeros = 0, limit = table == 0 ? 3 : 5;
                while (zeros < limit && input.Read(1) == 0) zeros++;
                symbol = zeros == limit ? 5 + input.Read(1) : table == 1 || zeros == 0 ? zeros : zeros + 2;
            }
            discriminant += symbol == 0 ? 1 : symbol == 1 ? 0 : -1;
            if (symbol == 6)
            {
                int n = 4 + input.Read(4);
                if (n == 19 && (n += input.Read(2)) == 22) n += input.Read(3);
                return 1 + (1 << n) + input.Read(n);
            }
            else
            {
                ReadOnlySpan<byte> bases = [1, 2, 3, 5, 9, 13];
                return bases[symbol] + input.Read(symbol < 2 ? 0 : symbol == 2 ? 1 : 2);
            }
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

    private sealed class RefinementModel(int initialBits)
    {
        public int Bits { get; private set; } = initialBits;
        private int state;

        public void Update(int weightedLevels)
        {
            int delta = (weightedLevels - 70) >> 2;
            if (delta <= -8) state += Math.Max(-16, delta + 4);
            else if (delta >= 8) state += Math.Min(15, delta - 4);
            if (state < -8)
            {
                if (Bits > 0) { Bits--; state = 0; }
                else state = -8;
            }
            else if (state > 8)
            {
                if (Bits < 15) { Bits++; state = 0; }
                else state = 8;
            }
        }
    }

    private sealed partial class Plane(int components, bool scaled, int discard, int colorFormat, SampleDepth depth, int shift, bool packRgb, int mantissa, int exponentBias)
    {
        public int Components => components;
        public bool Subsampled => colorFormat is 1 or 2;
        private int BlocksX(int channel) => channel > 0 && Subsampled ? 2 : 4;
        private int BlocksY(int channel) => channel > 0 && colorFormat == 1 ? 2 : 4;
        public int Discard => discard;
        public bool HasLowpass => discard < 3;
        private bool HasHighpass => discard < 2;
        private readonly int[] quant = new int[components], diagonal = new int[components];
        private int[][]? grid;
        private int[][] block = Enumerable.Range(0, components).Select(_ => new int[256]).ToArray();
        private RefinementModel luma = new(8), chroma = new(8);
        private LevelCode levelY = new(), levelUv = new();
        private int[] row = [];
        private bool imageQuantizers;

        public void ReadDcHeader(ref Bits bits)
        {
            imageQuantizers = bits.Read(1) != 0;
            if (imageQuantizers) ReadQuantizers(ref bits, quant);
        }

        private void ReadQuantizers(ref Bits bits, int[] target)
        {
            int mode = components == 1 ? 0 : bits.Read(2);
            if (mode == 3) throw new InvalidDataException("Invalid JPEG XR quantizer mode");
            int qp = 0;
            for (int c = 0; c < components; c++)
            {
                if (c == 0 || mode == 2 || mode == 1 && c == 1) qp = bits.Read(8);
                target[c] = qp;
            }
        }

        private int Step(int qp, bool lumaScale)
        {
            if (qp == 0) return 1;
            if (scaled)
                return (qp < 16 ? qp : 16 + qp % 16) << (Math.Max(0, qp / 16 - 1) + (lumaScale ? 1 : 0));
            if (qp < 32) return (qp + 3) / 4;
            if (qp < 48) return (17 + qp % 16) / 2;
            return (16 + qp % 16) << (qp / 16 - 3);
        }

        public void StartTile(ref Bits bits, int columns)
        {
            if (!imageQuantizers) ReadQuantizers(ref bits, quant);
            row = new int[checked(columns * components)];
            luma = new(8);
            chroma = new(8);
            levelY = new();
            levelUv = new();
        }

        private static int ColorFlags(ref Bits bits)
        {
            if (bits.Read(1) != 0) return bits.Read(1) * 4;
            if (bits.Read(1) != 0) return 5 + bits.Read(1) * 2;
            if (bits.Read(1) != 0) return 1;
            if (bits.Read(1) != 0) return 3;
            return bits.Read(1) == 0 ? 6 : 2;
        }

        public void DecodeBlock(ref Bits bits, int x, int y, int mb)
        {
            int flags = components == 3 ? ColorFlags(ref bits) : 0, lumaCount = 0, chromaCount = 0;
            int pos = x * components, mode = x == 0 ? (y == 0 ? 3 : 1) : 0;
            if (x > 0 && y > 0)
            {
                long horizontal = 0, vertical = 0;
                for (int c = 0; c < Math.Min(components, 3); c++)
                {
                    int weight = c == 0 && components >= 3 ? colorFormat switch { 1 => 8, 2 => 4, _ => 2 } : 1;
                    horizontal += weight * Math.Abs((long)diagonal[c] - row[pos - components + c]);
                    vertical += weight * Math.Abs((long)diagonal[c] - row[pos + c]);
                }
                mode = horizontal * 4 < vertical ? 1 : vertical * 4 < horizontal ? 0 : 2;
            }
            dcMode = mode;
            for (int c = 0; c < components; c++)
            {
                int top = row[pos + c], left = x == 0 ? 0 : row[pos - components + c];
                int rounding = c > 0 && Subsampled ? 1 : 0;
                int prediction = mode switch { 0 => left, 1 => top, 2 => (int)(((long)left + top + rounding) >> 1), _ => 0 };
                var model = c == 0 ? luma : chroma;
                bool coded = components == 3 ? (flags & (4 >> c)) != 0 : bits.Read(1) != 0;
                int high = 0;
                if (coded)
                {
                    high = (c == 0 || components != 3 ? levelY : levelUv).ReadHigh(ref bits);
                    if (c == 0) lumaCount++;
                    else chromaCount++;
                }
                int magnitude = checked((int)(((long)high << model.Bits) + bits.Read(model.Bits)));
                int residual = magnitude != 0 && bits.Read(1) != 0 ? -magnitude : magnitude;
                int dc = checked(prediction + residual);
                diagonal[c] = top;
                row[pos + c] = dc;
                int coefficient = checked(dc * Step(quant[c], c == 0));
                if (grid == null) Reconstruct(coefficient, c > 0 && scaled, block[c]);
                else grid[c][mb] = coefficient;
            }
            bool adapt = x % 16 == 0 || pos + components == row.Length;
            luma.Update(lumaCount * 240);
            if (components > 1) chroma.Update(chromaCount * (components == 4 ? 80 : 120));
            if (adapt) { levelY.Adapt(); levelUv.Adapt(); }
        }

        public void AllocateGrid(int length)
        {
            grid = Enumerable.Range(0, components).Select(_ => new int[length]).ToArray();
            if (HasHighpass) highBlocks = Enumerable.Range(0, components).Select(c => new int[checked(length * BlocksX(c) * BlocksY(c) * 16)]).ToArray();
            if (HasLowpass) firstLevel = Enumerable.Range(0, components).Select(c => new int[checked(length * BlocksX(c) * BlocksY(c))]).ToArray();
        }

        public void ReconstructGrid(int[] xs, int[] ys, bool hardTiles, int overlap)
        {
            int width = xs[^1], height = ys[^1];
            for (int c = 0; c < components; c++)
            {
                bool subsampled = c > 0 && Subsampled;
                int blocksX = BlocksX(c), blocksY = BlocksY(c);
                var first = firstLevel?[c] ?? (subsampled ? ExpandChromaDc(grid![c], width, height, blocksY)
                    : ExpandGrid(grid![c], width, height));
                if (c > 0 && scaled)
                    for (int i = 0; i < first.Length; i++) first[i] = checked(first[i] * 2);
                if (overlap == 2) Filter(first, blocksX, blocksY, subsampled);
                block[c] = ExpandGrid(first, width * blocksX, height * blocksY, highBlocks?[c]);
                if (highBlocks != null) highBlocks[c] = [];
                if (overlap != 0) Filter(block[c], blocksX * 4, blocksY * 4);
                if (subsampled)
                    block[c] = UpsampleChroma(block[c], width * 8, height * blocksY * 4, colorFormat == 1);
            }
            grid = null;
            firstLevel = null;

            void Filter(int[] plane, int scaleX, int scaleY, bool chromaFilter = false)
            {
                Action<int[], int, int, int, int, int> region = chromaFilter ? FilterChromaRegion : FilterRegion;
                if (!hardTiles) region(plane, width * scaleX, 0, 0, width * scaleX, height * scaleY);
                else
                    for (int y = 0; y < ys.Length - 1; y++)
                    for (int x = 0; x < xs.Length - 1; x++)
                        region(plane, width * scaleX, xs[x] * scaleX, ys[y] * scaleY, xs[x + 1] * scaleX, ys[y + 1] * scaleY);
            }
        }

        private static int[] ExpandGrid(int[] values, int width, int height, int[]? high = null)
        {
            int stride = width * 4;
            var result = high ?? new int[checked(stride * height * 4)];
            int lineGroup = checked(stride * 4);
            int[] scratch = high == null ? [] : new int[lineGroup];
            Span<int> samples = stackalloc int[16];
            for (int y = 0; y < height; y++)
            {
                var destination = high == null ? result.AsSpan(y * lineGroup, lineGroup) : scratch.AsSpan();
                for (int x = 0; x < width; x++)
                {
                    int index = y * width + x;
                    if (high == null) InverseDc(values[index], samples);
                    else
                    {
                        var coefficients = high.AsSpan(index * 16, 16);
                        coefficients[0] = values[index];
                        InverseTransform(coefficients, samples);
                    }
                    for (int j = 0; j < 4; j++)
                        samples.Slice(j * 4, 4).CopyTo(destination[(x * 4 + j * stride)..]);
                }
                if (high != null) destination.CopyTo(result.AsSpan(y * lineGroup));
            }
            return result;
        }

        private static void Reconstruct(int dc, bool doubleChroma, int[] pixels)
        {
            Span<int> blocks = stackalloc int[16], samples = stackalloc int[16];
            InverseDc(dc, blocks);
            for (int b = 0; b < blocks.Length; b++)
            {
                InverseDc(doubleChroma ? checked(blocks[b] * 2) : blocks[b], samples);
                int pos = (b / 4) * 64 + (b % 4) * 4;
                for (int y = 0; y < 4; y++)
                    samples.Slice(y * 4, 4).CopyTo(pixels.AsSpan(pos + 16 * y, 4));
            }
        }

        private static void InverseDc(int dc, Span<int> result)
        {
            int low = dc >> 1, high = dc - low;
            ReadOnlySpan<byte> positions = [0,3,12,15, 1,2,13,14, 4,7,8,11, 5,6,9,10];
            for (int group = 0; group < 4; group++)
            {
                int value = group == 0 ? low : high, half = value >> 1;
                int i = group * 4;
                result[positions[i]] = value - half;
                result[positions[i + 1]] = result[positions[i + 2]] = result[positions[i + 3]] = half;
            }
        }

    }
}

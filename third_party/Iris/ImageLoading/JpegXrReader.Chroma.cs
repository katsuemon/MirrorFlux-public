namespace Iris.Imaging;

internal static partial class JpegXrReader
{
    private static void InverseChroma(ReadOnlySpan<int> input, Span<int> values)
    {
        input.CopyTo(values);
        if (input.Length == 8)
        {
            values[0] -= (values[4] + 1) >> 1;
            values[4] += values[0];
            Butterfly(ref values[4], ref values[6], ref values[5], ref values[7], 0);
            (values[5], values[6]) = (values[6], values[5]);
        }
        Butterfly(ref values[0], ref values[1], ref values[2], ref values[3], 0);
        (values[1], values[2]) = (values[2], values[1]);
    }

    private static int[] ExpandChromaDc(int[] dc, int width, int height, int blocksY)
    {
        int stride = width * 2;
        var output = new int[checked(stride * height * blocksY)];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int value = dc[y * width + x], half = value >> 1;
            int start = y * blocksY * stride + x * 2;
            for (int j = 0; j < blocksY; j += 2)
            {
                int pos = start + j * stride;
                output[pos] = value - half;
                output[pos + 1] = output[pos + stride] = output[pos + stride + 1] = half;
            }
        }
        return output;
    }

    private static int[] UpsampleChroma(int[] samples, int width, int height, bool vertical)
    {
        if (vertical)
        {
            var rows = new int[checked(width * height * 2)];
            for (int y = 0; y < height; y++)
            {
                int start = y * width, after = Math.Min(height - 1, y + 1) * width;
                for (int x = 0; x < width; x++)
                {
                    int value = samples[start + x];
                    rows[2 * start + x] = value;
                    rows[2 * start + width + x] = Average(value, samples[after + x]);
                }
            }
            samples = rows;
            height *= 2;
        }
        var pixels = new int[checked(width * height * 2)];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int pos = y * width + x, value = samples[pos];
            pixels[2 * pos] = value;
            pixels[2 * pos + 1] = Average(value, samples[x == width - 1 ? pos : pos + 1]);
        }
        return pixels;
    }

    private static void FilterChromaRegion(int[] pixels, int stride, int left, int top, int right, int bottom)
    {
        AdjustCorners(top, -1);
        AdjustCorners(bottom - 1, -1);
        for (int x = left + 1; x < right - 1; x += 2)
        {
            int a = top * stride + x, b = (bottom - 1) * stride + x;
            ChromaEdge(ref pixels[a], ref pixels[a + 1]);
            ChromaEdge(ref pixels[b], ref pixels[b + 1]);
        }
        for (int y = top + 1; y < bottom - 1; y += 2)
        {
            int row = y * stride;
            ChromaEdge(ref pixels[row + left], ref pixels[row + left + stride]);
            ChromaEdge(ref pixels[row + right - 1], ref pixels[row + right - 1 + stride]);
            for (int x = left + 1; x < right - 1; x += 2)
            {
                int p = row + x;
                ref int a = ref pixels[p], b = ref pixels[p + 1], c = ref pixels[p + stride], d = ref pixels[p + stride + 1];
                a += d;
                b += c;
                d -= (a + 1) >> 1;
                c -= (b + 1) >> 1;
                ChromaEdge(ref a, ref b);
                d += (a + 1) >> 1;
                c += (b + 1) >> 1;
                a -= d;
                b -= c;
            }
        }
        AdjustCorners(top, 1);
        AdjustCorners(bottom - 1, 1);

        void AdjustCorners(int y, int sign)
        {
            int row = y * stride;
            if (right - left == 2)
            {
                pixels[row + left] = 0;
                return;
            }
            pixels[row + left] += sign * pixels[row + left + 1];
            pixels[row + right - 1] += sign * pixels[row + right - 2];
        }
    }

    private static void ChromaEdge(ref int a, ref int b)
    {
        b += (a + 2) >> 2;
        a += ((b + 1) >> 1) + (b >> 5) + (b >> 9) + (b >> 13);
        b += (a + 2) >> 2;
    }

    private static int Average(int sample, int neighbor) => (int)(((long)sample + neighbor + 1) >> 1);
}

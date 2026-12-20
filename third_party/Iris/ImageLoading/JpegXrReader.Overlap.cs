namespace Iris.Imaging;

internal static partial class JpegXrReader
{
    private static void FilterRegion(int[] pixels, int stride, int left, int top, int right, int bottom)
    {
        Span<int> block = stackalloc int[16];
        for (int y = top + 2; y < bottom - 2; y += 4)
        for (int x = left + 2; x < right - 2; x += 4)
        {
            int pos = y * stride + x;
            for (int j = 0; j < 4; j++) pixels.AsSpan(pos + j * stride, 4).CopyTo(block[(j * 4)..]);
            FilterBlock(block);
            for (int j = 0; j < 4; j++) block.Slice(j * 4, 4).CopyTo(pixels.AsSpan(pos + j * stride));
        }
        for (int side = 0; side < 2; side++)
        {
            int edgeX = side == 0 ? left : right - 2;
            int edgeY = side == 0 ? top : bottom - 2;
            for (int k = 0; k < 2; k++)
            {
                for (int y = top + 2; y < bottom - 2; y += 4)
                {
                    int p = y * stride + edgeX + k;
                    Edge(ref pixels[p], ref pixels[p + stride], ref pixels[p + stride * 2], ref pixels[p + stride * 3]);
                }
                for (int x = left + 2; x < right - 2; x += 4)
                {
                    int p = (edgeY + k) * stride + x;
                    Edge(ref pixels[p], ref pixels[p + 1], ref pixels[p + 2], ref pixels[p + 3]);
                }
            }
            for (int end = 0; end < 2; end++)
            {
                int p = (end == 0 ? top : bottom - 2) * stride + edgeX;
                Edge(ref pixels[p], ref pixels[p + 1], ref pixels[p + stride], ref pixels[p + stride + 1]);
            }
        }
    }

    private static void Edge(ref int a, ref int b, ref int c, ref int d)
    {
        a += d;
        b += c;
        d -= (a + 1) >> 1;
        c -= (b + 1) >> 1;
        InverseScale(ref a, ref d);
        InverseScale(ref b, ref c);
        a += (d * 3 + 4) >> 3;
        b += (c * 3 + 4) >> 3;
        d -= a >> 1;
        c -= b >> 1;
        a += d;
        b += c;
        d = -d;
        c = -c;
        Rotate(ref c, ref d);
        d += (a + 1) >> 1;
        c += (b + 1) >> 1;
        a -= d;
        b -= c;
    }

    private static void InverseScale(ref int a, ref int b)
    {
        a += b;
        b = (a >> 1) - b;
        a += (b * 3) >> 3;
        b += (a * 3) >> 4;
        b += a >> 7;
        b -= a >> 10;
    }

    private static void Rotate(ref int a, ref int b)
    {
        a -= (b + 1) >> 1;
        b += (a + 1) >> 1;
    }

    private static void FilterBlock(Span<int> v)
    {
        ReadOnlySpan<byte> origins = [0, 1, 4, 5];
        foreach (int i in origins)
        {
            ref int a = ref v[i], b = ref v[i ^ 3], c = ref v[i ^ 12], d = ref v[i ^ 15];
            a += d;
            b -= c;
            int half = (a - b) >> 1, previous = c;
            c = half - d;
            d = half - previous;
            a -= d;
            b += c;
        }
        Rotate(ref v[13], ref v[12]);
        Rotate(ref v[9], ref v[8]);
        Rotate(ref v[7], ref v[3]);
        Rotate(ref v[6], ref v[2]);

        v[15] += v[10];
        v[14] -= v[11];
        int h1 = v[15] >> 1, h2 = v[14] >> 1;
        v[10] -= h1;
        v[11] += h2;
        v[10] -= (v[11] * 3 + 6) >> 3;
        v[11] += (v[10] * 3 + 2) >> 2;
        v[10] -= (v[11] * 3 + 4) >> 3;
        v[11] -= h2;
        v[10] += h1;
        v[14] += v[11];
        v[15] -= v[10];

        foreach (int i in origins)
        {
            ref int a = ref v[i], b = ref v[i ^ 3], c = ref v[i ^ 12], d = ref v[i ^ 15];
            InverseScale(ref a, ref d);
            b -= c;
            a += (d * 3 + 4) >> 3;
            d -= b >> 1;
            int t = ((a - b) >> 1) - c;
            c = d;
            d = t;
            a -= d;
            b += c;
        }
    }
}

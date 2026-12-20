namespace Iris.Imaging;

internal static partial class JpegXrReader
{
    private static void InverseTransform(ReadOnlySpan<int> coefficients, Span<int> result)
    {
        ReadOnlySpan<byte> order = [0,8,4,13,2,15,3,14,1,12,5,9,7,11,6,10];
        for (int i = 0; i < 16; i++) result[order[i]] = coefficients[i];
        Butterfly(ref result[0], ref result[1], ref result[4], ref result[5], 1);
        InverseOdd(ref result[2], ref result[3], ref result[6], ref result[7]);
        InverseOdd(ref result[8], ref result[12], ref result[9], ref result[13]);

        ref int a = ref result[10], b = ref result[11], c = ref result[14], d = ref result[15];
        d += a;
        c -= b;
        int h1 = d >> 1, h2 = c >> 1;
        a -= h1;
        b += h2;
        a -= (b * 3 + 3) >> 3;
        b += (a * 3 + 3) >> 2;
        a -= (b * 3 + 4) >> 3;
        b -= h2;
        a += h1;
        c += b;
        d -= a;
        b = -b;
        c = -c;
        ReadOnlySpan<byte> origins = [0, 1, 4, 5];
        foreach (int i in origins)
            Butterfly(ref result[i], ref result[i ^ 3], ref result[i ^ 12], ref result[i ^ 15], 0);
    }

    private static void Butterfly(ref int a, ref int b, ref int c, ref int d, int rounding)
    {
        a += d;
        b -= c;
        int half = (a - b + rounding) >> 1, previous = c;
        c = half - d;
        d = half - previous;
        a -= d;
        b += c;
    }

    private static void InverseOdd(ref int a, ref int b, ref int c, ref int d)
    {
        b += d;
        a -= c;
        d -= b >> 1;
        c += (a + 1) >> 1;
        a -= (3 * b + 4) >> 3;
        b += (3 * a + 4) >> 3;
        c -= (3 * d + 4) >> 3;
        d += (3 * c + 4) >> 3;
        c -= (b + 1) >> 1;
        d = ((a + 1) >> 1) - d;
        b += c;
        a -= d;
    }
}

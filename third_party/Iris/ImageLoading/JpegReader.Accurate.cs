namespace Iris.Imaging;

internal sealed partial class JpegReader
{
    private static void AccurateBlock(Component c, ReadOnlySpan<short> coefficients, int blockX, int blockY)
    {
        if (c.BlockWidth != 8 || c.BlockHeight != 8)
        {
            ScaledBlock(c,coefficients,blockX,blockY);
            return;
        }
        Span<long> values = stackalloc long[64];
        for (int k = 0; k < values.Length; k++) values[k] = (long)coefficients[k]*c.Scale![k];
        for (int i = 0; i < 8; i++) AccurateLine(values,i,8,11);
        int stride = c.BlocksWide*8, location = blockY*8*stride + blockX*8;
        for (int y = 0; y < 8; y++)
        {
            AccurateLine(values,y*8,1,18);
            for (int x = 0; x < 8; x++) c.Samples[location+y*stride+x] = (byte)Math.Clamp(values[y*8+x]+128,0,255);
        }
    }

    private static readonly short[] Basis16 =
    [
        8192, 11529, 11363, 11086, 10703, 10217, 9632, 8956,
        8192, 11086, 9633, 7350, 4433, 1136, -2260, -5461,
        8192, 10217, 6437, 1136, -4433, -8955, -11363, -11086,
        8192, 8956, 2260, -5461, -10703, -11086, -6436, 1137,
        8192, 7350, -2260, -10217, -10703, -3363, 6436, 11529,
        8192, 5461, -6437, -11529, -4433, 7349, 11363, 3363,
        8192, 3363, -9633, -8955, 4433, 11529, 2260, -10217,
        8192, 1136, -11363, -3363, 10703, 5461, -9632, -7350,
        8192, -1136, -11363, 3363, 10703, -5461, -9632, 7350,
        8192, -3363, -9633, 8955, 4433, -11529, 2260, 10217,
        8192, -5461, -6437, 11529, -4433, -7349, 11363, -3363,
        8192, -7350, -2260, 10217, -10703, 3363, 6436, -11529,
        8192, -8956, 2260, 5461, -10703, 11086, -6436, -1137,
        8192, -10217, 6437, -1136, -4433, 8955, -11363, 11086,
        8192, -11086, 9633, -7350, 4433, -1136, -2260, 5461,
        8192, -11529, 11363, -11086, 10703, -10217, 9632, -8956,
    ];

    private static void ScaledBlock(Component c, ReadOnlySpan<short> coefficients, int blockX, int blockY)
    {
        Span<long> intermediate = stackalloc long[16*8], line = stackalloc long[8];
        for (int x = 0; x < 8; x++)
        {
            for (int k = 0; k < 8; k++) line[k] = (long)coefficients[k*8+x]*c.Scale![k*8+x];
            if (c.BlockHeight == 8)
            {
                AccurateLine(line,0,1,11);
                for (int y = 0; y < 8; y++) intermediate[y*8+x] = line[y];
            }
            else
                for (int y = 0; y < 16; y++) intermediate[y*8+x] = Interpolate(line,y,11);
        }
        int stride = c.BlocksWide*c.BlockWidth, location = blockY*c.BlockHeight*stride+blockX*c.BlockWidth;
        for (int y = 0; y < c.BlockHeight; y++)
        {
            var row = intermediate.Slice(y*8,8);
            if (c.BlockWidth == 8) AccurateLine(row,0,1,18);
            for (int x = 0; x < c.BlockWidth; x++)
            {
                long value = c.BlockWidth == 8 ? row[x] : Interpolate(row,x,18);
                c.Samples[location+y*stride+x] = (byte)Math.Clamp(value+128,0,255);
            }
        }
    }

    private static long Interpolate(ReadOnlySpan<long> line, int sample, int shift)
    {
        long sum = 1L << (shift-1);
        for (int k = 0; k < 8; k++) sum += line[k]*Basis16[sample*8+k];
        return sum >> shift;
    }

    private static void AccurateLine(Span<long> values, int offset, int stride, int shift)
    {
        long a = values[offset], b = values[offset+stride], c = values[offset+2*stride], d = values[offset+3*stride];
        long e = values[offset+4*stride], f = values[offset+5*stride], g = values[offset+6*stride], h = values[offset+7*stride];
        long round = 1L << (shift-1);
        long even = (c+g)*4433;
        long evenC = even+c*6270, evenG = even-g*15137;
        long sum = ((a+e)<<13)+round, diff = ((a-e)<<13)+round;
        long e0 = sum+evenC, e3 = sum-evenC, e1 = diff+evenG, e2 = diff-evenG;
        long hb = (h+b)*-7373, fd = (f+d)*-20995, hd = h+d, fb = f+b;
        long odd = (hd+fb)*9633, hdTerm = odd-hd*16069, fbTerm = odd-fb*3196;
        long o3 = h*2446+hb+hdTerm, o2 = f*16819+fd+fbTerm;
        long o1 = d*25172+fd+hdTerm, o0 = b*12299+hb+fbTerm;
        values[offset] = (e0+o0)>>shift; values[offset+7*stride] = (e0-o0)>>shift;
        values[offset+stride] = (e1+o1)>>shift; values[offset+6*stride] = (e1-o1)>>shift;
        values[offset+2*stride] = (e2+o2)>>shift; values[offset+5*stride] = (e2-o2)>>shift;
        values[offset+3*stride] = (e3+o3)>>shift; values[offset+4*stride] = (e3-o3)>>shift;
    }
}

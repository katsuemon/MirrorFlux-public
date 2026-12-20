using System.IO;

namespace Iris.Imaging;

internal sealed partial class WebpVp8Reader
{
    private sealed class BoolReader(byte[] bytes, int start, int end)
    {
        private int pos = start + 1, range = 255, value = start < end ? bytes[start] : 0, available = 1;
        public int Bit(int probability = 128)
        {
            int split = 1 + ((range - 1) * probability >> 8);
            int threshold = split << (available - 1);
            int bit = value >= threshold ? 1 : 0;
            if (bit != 0) { value -= threshold; range -= split; } else range = split;
            while (range < 128)
            {
                range *= 2;
                if (--available == 0)
                {
                    if (pos > end) throw new EndOfStreamException("VP8 partition ended early");
                    value = (value << 8) | (pos < end ? bytes[pos] : 0);
                    pos++;
                    available = 8;
                }
            }
            return bit;
        }
        public int Number(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++) v = 2*v + Bit();
            return v;
        }
        public int Signed(int n) { int v = Number(n); return Bit() == 0 ? v : -v; }
        public int Optional(int n) => Bit() == 0 ? 0 : Signed(n);
    }

    private readonly int width, height, columns, rows;
    private readonly byte[] yPlane, uPlane, vPlane;
    private readonly byte[] probabilities = Vp8Tables.Coefficients.ToArray();
    private readonly int[] q = new int[4], strength = new int[4], segmentProbs = [255,255,255];
    private readonly int[,] scales = new int[4,6];
    private readonly Filter[] filters;
    private bool useSegments, absoluteSegments = true, simpleFilter;
    private int filterLevel, sharpness, refDelta, subDelta, skipProb = -1;
    private readonly BoolReader modes;
    private readonly BoolReader[] residual;
    private readonly record struct Filter(int Level, bool Inner);

    private WebpVp8Reader(byte[] data, int maxPixels)
    {
        if (data.Length < 10 || (data[0] & 1) != 0 || (data[0] >> 1 & 7) > 3 ||
            !data.AsSpan(3,3).SequenceEqual(new byte[] { 157,1,42 })) throw new InvalidDataException("Invalid WebP key frame");
        int tag = data[0] | data[1]<<8 | data[2]<<16;
        int end = 10 + (tag >> 5);
        if (end > data.Length) throw new EndOfStreamException();
        width = (data[6] | data[7]<<8) & 16383;
        height = (data[8] | data[9]<<8) & 16383;
        if (width == 0 || height == 0 || (long)width * height > maxPixels) throw new InvalidDataException("Invalid WebP dimensions");
        columns = (width + 15)/16;
        rows = (height + 15)/16;
        modes = new(data,10,end);
        modes.Number(2);
        if (modes.Bit() != 0)
        {
            useSegments = modes.Bit() != 0;
            if (modes.Bit() != 0)
            {
                absoluteSegments = modes.Bit() != 0;
                for (int i=0;i<4;i++) q[i] = modes.Optional(7);
                for (int i=0;i<4;i++) strength[i] = modes.Optional(6);
            }
            if (useSegments)
                for (int i=0;i<3;i++) if (modes.Bit()!=0) segmentProbs[i]=modes.Number(8);
        }
        else absoluteSegments = false;
        simpleFilter = modes.Bit()!=0;
        filterLevel = modes.Number(6);
        sharpness = modes.Number(3);
        if (modes.Bit()!=0 && modes.Bit()!=0)
        {
            refDelta = modes.Optional(6);
            for(int i=1;i<4;i++) modes.Optional(6);
            subDelta = modes.Optional(6);
            for(int i=1;i<4;i++) modes.Optional(6);
        }
        int count = 1 << modes.Number(2);
        residual = new BoolReader[count];
        int pos = end + 3*(count-1);
        for (int i=0;i<count;i++)
        {
            if (pos > data.Length) throw new EndOfStreamException();
            int n = i == count-1 ? data.Length-pos : data[end+3*i] | data[end+3*i+1]<<8 | data[end+3*i+2]<<16;
            if (n > data.Length-pos) throw new EndOfStreamException();
            residual[i] = new(data,pos,pos+n);
            pos += n;
        }
        int baseQ = modes.Number(7);
        int yDc=modes.Optional(4), y2Dc=modes.Optional(4), y2Ac=modes.Optional(4), uvDc=modes.Optional(4), uvAc=modes.Optional(4);
        for (int i=0;i<4;i++)
        {
            int quant = q[i] + (absoluteSegments ? 0 : baseQ);
            int Dc(int d) => Vp8Tables.Dc[Math.Clamp(quant+d,0,127)];
            int Ac(int d) => Vp8Tables.Ac[Math.Clamp(quant+d,0,127)];
            scales[i,0]=Dc(yDc); scales[i,1]=Ac(0);
            scales[i,2]=2*Dc(y2Dc); scales[i,3]=Math.Max(8,Ac(y2Ac)*155/100);
            scales[i,4]=Math.Min(132,Dc(uvDc)); scales[i,5]=Ac(uvAc);
        }
        modes.Bit();
        for (int i=0;i<probabilities.Length;i++)
            if (modes.Bit(Vp8Tables.Updates[i])!=0) probabilities[i]=(byte)modes.Number(8);
        if (modes.Bit()!=0) skipProb=modes.Number(8);
        yPlane=new byte[checked(rows*columns*256)];
        uPlane=new byte[yPlane.Length/4]; vPlane=new byte[uPlane.Length];
        filters=new Filter[rows*columns];
    }

    internal static (int Width,int Height,uint[] Pixels) Decode(byte[] data,CancellationToken token,int maxPixels = int.MaxValue)
    {
        var frame = new WebpVp8Reader(data, maxPixels);
        frame.Reconstruct(token);
        frame.FilterPlanes(token);
        return (frame.width,frame.height,frame.ToRgb(token));
    }

    private int SmallMode(int up, int left)
    {
        var p=Vp8Tables.SubModes.Slice((up*10+left)*9,9);
        if (modes.Bit(p[0])==0) return 0;
        if (modes.Bit(p[1])==0) return 1;
        if (modes.Bit(p[2])==0) return 2;
        if (modes.Bit(p[3])==0) return modes.Bit(p[4])==0 ? 3 : 5+modes.Bit(p[5]);
        if (modes.Bit(p[6])==0) return 4;
        return modes.Bit(p[7])==0 ? 7 : 8+modes.Bit(p[8]);
    }

    private static ReadOnlySpan<byte> Band => [0,1,2,3,6,4,5,6,6,6,6,6,6,6,6,7];
    private static ReadOnlySpan<byte> Zigzag => [0,1,4,8,5,2,3,6,9,12,13,10,7,11,14,15];
    private static readonly byte[][] Category = [[159],[165,145],[173,148,140],[176,155,140,135],[180,157,141,134,130],[254,254,243,230,196,177,153,140,133,130,129]];

    private int Block(BoolReader r,int kind,int context,int dc,int ac,Span<int> coeff)
    {
        int start = kind==0 ? 1 : 0;
        bool afterZero=false;
        for (int n=start;n<16;n++)
        {
            var p=probabilities.AsSpan(((kind*8+Band[n])*3+context)*11,11);
            if (!afterZero && r.Bit(p[0])==0) return n==start ? 0 : 1;
            if (r.Bit(p[1])==0) { afterZero=true; context=0; continue; }
            afterZero=false;
            int v;
            if (r.Bit(p[2])==0) v=1;
            else if (r.Bit(p[3])==0) v=r.Bit(p[4])==0 ? 2 : 3+r.Bit(p[5]);
            else
            {
                int cat=r.Bit(p[6])==0 ? r.Bit(p[7]) : r.Bit(p[8])==0 ? 2+r.Bit(p[9]) : 4+r.Bit(p[10]);
                int extra=0;
                foreach(byte prob in Category[cat]) extra=2*extra+r.Bit(prob);
                v=3+(1<<(cat+1))+extra;
            }
            context=Math.Min(2,v);
            coeff[Zigzag[n]]=(r.Bit()==0 ? v : -v)*(n==0 ? dc : ac);
        }
        return 1;
    }

    private void Reconstruct(CancellationToken token)
    {
        var topModes=new byte[columns*4];
        var topNz=new int[columns*9];
        Span<int> leftNz=stackalloc int[9], block=stackalloc int[16], y2=stackalloc int[16];
        Span<byte> leftModes=stackalloc byte[4], smallModes=stackalloc byte[16];
        for (int my=0;my<rows;my++)
        {
            leftModes.Clear(); leftNz.Clear();
            var bits=residual[my & (residual.Length-1)];
            for(int mx=0;mx<columns;mx++)
            {
                token.ThrowIfCancellationRequested();
                int seg=useSegments ? (modes.Bit(segmentProbs[0])==0 ? modes.Bit(segmentProbs[1]) : 2+modes.Bit(segmentProbs[2])) : 0;
                bool skip=skipProb>=0 && modes.Bit(skipProb)!=0;
                bool small=modes.Bit(145)==0;
                int ym=0;
                if(small)
                {
                    for(int j=0;j<16;j++)
                    {
                        int a=4*mx+(j&3), b=j/4;
                        topModes[a]=leftModes[b]=smallModes[j]=(byte)SmallMode(topModes[a],leftModes[b]);
                    }
                }
                else
                {
                    ym=modes.Bit(156)==0 ? modes.Bit(163) : 2+modes.Bit(128);
                    byte mapped=ym switch { 0=>0,1=>2,2=>3,_=>1 };
                    leftModes.Fill(mapped);
                    topModes.AsSpan(4*mx,4).Fill(mapped);
                }
                int uv=modes.Bit(142)==0 ? 0 : modes.Bit(114)==0 ? 1 : 2+modes.Bit(183);
                var above=topNz.AsSpan(mx*9,9);
                bool any=false;
                y2.Clear();
                if (!small)
                {
                    int nz=skip ? 0 : Block(bits,1,above[8]+leftNz[8],scales[seg,2],scales[seg,3],y2);
                    above[8]=leftNz[8]=nz;
                    any=nz!=0;
                    Walsh(y2);
                    PredictSquare(yPlane,columns*16,mx*16,my*16,16,ym);
                }
                PredictSquare(uPlane,columns*8,mx*8,my*8,8,uv);
                PredictSquare(vPlane,columns*8,mx*8,my*8,8,uv);
                for(int j=0;j<24;j++)
                {
                    bool luma=j<16;
                    int bx=luma ? j%4 : (j-16)%2, by=luma ? j/4 : (j%4)/2;
                    int offset=luma ? 0 : j<20 ? 4 : 6;
                    int size=luma ? 16 : 8, stride=columns*size, x=mx*size+4*bx, y=my*size+4*by;
                    byte[] plane=luma ? yPlane : j<20 ? uPlane : vPlane;
                    block.Clear();
                    if (luma && !small) block[0]=y2[j];
                    int nz=skip ? 0 : Block(bits,luma ? (small ? 3 : 0) : 2,above[offset+bx]+leftNz[offset+by],
                        scales[seg,luma ? 0 : 4],scales[seg,luma ? 1 : 5],block);
                    above[offset+bx]=leftNz[offset+by]=nz;
                    any |= nz!=0;
                    if (luma && small) PredictFour(plane,stride,x,y,smallModes[j]);
                    if (nz!=0 || block[0]!=0) AddTransform(plane,stride,x,y,block);
                }
                int level=Math.Clamp(strength[seg]+(absoluteSegments ? 0 : filterLevel),0,63);
                filters[my*columns+mx]=new(Math.Clamp(level+refDelta+(small ? subDelta : 0),0,63),small || any);
            }
        }
    }
}

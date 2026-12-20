using System.IO;
using System.Numerics;

namespace Iris.Imaging;

internal static partial class Jpeg2000Reader
{
    private sealed class MqDecoder
    {
        private static ReadOnlySpan<ushort> Q => [0x5601,0x3401,0x1801,0x0ac1,0x0521,0x0221,0x5601,0x5401,0x4801,0x3801,
            0x3001,0x2401,0x1c01,0x1601,0x5601,0x5401,0x5101,0x4801,0x3801,0x3401,0x3001,0x2801,0x2401,0x2201,
            0x1c01,0x1801,0x1601,0x1401,0x1201,0x1101,0x0ac1,0x09c1,0x08a1,0x0521,0x0441,0x02a1,0x0221,0x0141,
            0x0111,0x0085,0x0049,0x0025,0x0015,0x0009,0x0005,0x0001,0x5601];
        private static ReadOnlySpan<byte> Mps => [1,2,3,4,5,38,7,8,9,10,11,12,13,29,15,16,17,18,19,20,21,22,
            23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,44,45,45,46];
        private static ReadOnlySpan<byte> Lps => [1,6,9,12,29,33,6,14,14,14,17,18,20,21,14,14,15,16,17,18,19,19,20,
            21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,46];
        private readonly byte[] input,states=new byte[19],mps=new byte[19];
        private int pos, end, remaining, range;
        private uint code;
        public MqDecoder(byte[] input)
        {
            this.input = input;
            ResetContexts();
        }
        public void ResetContexts()
        {
            Array.Clear(states);
            Array.Clear(mps);
            states[0]=4; states[17]=3; states[18]=46;
        }
        public void Start(int offset, int limit)
        {
            pos = offset; end = limit; range = 0x8000;
            code=(uint)At(pos)<<16;
            Refill();
            code<<=7; remaining-=7;
        }
        private int At(int i)=>i<end ? input[i] : 255;
        private void Refill()
        {
            bool ff=At(pos)==255;
            int next=At(pos+1);
            if(ff && next>143) { code+=0xff00; remaining=8; return; }
            pos++;
            remaining=ff ? 7 : 8;
            code+=(uint)next<<(16-remaining);
        }
        public int Bit(int ctx)
        {
            int state=states[ctx], q=Q[state], symbol=mps[ctx];
            range-=q;
            bool least;
            if((code>>16)<q)
            {
                least=range>=q; range=q;
            }
            else
            {
                code-=(uint)q<<16;
                if(range>=0x8000) return symbol;
                least=range<q;
            }
            if(least)
            {
                symbol^=1;
                if(state is 0 or 6 or 14) mps[ctx]^=1;
                states[ctx]=Lps[state];
            }
            else states[ctx]=Mps[state];
            do
            {
                if(remaining==0) Refill();
                range<<=1;code<<=1;remaining--;
            }while(range<0x8000);
            return symbol;
        }
    }

    private static void DecodeBlock<T>(Codeblock block,int band,int highestBit,int style,int roiShift,bool reversible,float scale,int[] output,int stride,int origin,CancellationToken token)
        where T : IBinaryInteger<T>
    {
        int w=block.Width,h=block.Height,pitch=w+2;
        var bytes = block.Data.GetBuffer();
        var mq = new MqDecoder(bytes);
        bool raw = false, causal = (style & 8) != 0;
        int segment = -1, rawPos = 0, rawEnd = 0, rawByte = 0, rawBits = 0;
        int RawBit()
        {
            if (rawBits == 0)
            {
                rawBits = rawByte == 255 ? 7 : 8;
                rawByte = rawPos < rawEnd ? bytes[rawPos++] : 255;
            }
            return (rawByte >> --rawBits) & 1;
        }
        bool OmitSouth(int p) => causal && (p / pitch) % 4 == 0;
        var sign=new sbyte[(w+2)*(h+2)];
        var magnitude=new T[sign.Length];
        var visited=new bool[sign.Length];
        var refined=new bool[sign.Length];
        int Context(int p)
        {
            bool omit = OmitSouth(p);
            int H=Math.Abs(sign[p-1])+Math.Abs(sign[p+1]), V=Math.Abs(sign[p-pitch])+(omit ? 0 : Math.Abs(sign[p+pitch]));
            int D=Math.Abs(sign[p-pitch-1])+Math.Abs(sign[p-pitch+1])+(omit ? 0 : Math.Abs(sign[p+pitch-1])+Math.Abs(sign[p+pitch+1]));
            if(band==3)
            {
                int hv=Math.Min(2,H+V);
                return D switch {0=>hv,1=>3+hv,2=>hv==0 ? 6 : 7,_=>8};
            }
            if(band==1) (H,V)=(V,H);
            return H switch {0=>V==0 ? Math.Min(2,D) : V+2,1=>V!=0 ? 7 : D!=0 ? 6 : 5,_=>8};
        }
        void Significant(int p,int plane)
        {
            int H=Math.Sign(sign[p-1]+sign[p+1]), V=Math.Sign(sign[p-pitch]+(OmitSouth(p) ? 0 : sign[p+pitch]));
            bool invert=H<0 || H==0 && V<0;
            if(invert){H=-H;V=-V;}
            int ctx=H==0 ? Math.Abs(V) : 3+V;
            bool neg = raw ? RawBit() != 0 : (mq.Bit(9+ctx)!=0)^invert;
            sign[p]=(sbyte)(neg ? -1 : 1);
            magnitude[p]=T.CreateChecked(3) << plane;
        }
        int bit=highestBit;
        int passCount = Math.Min(block.Passes, 1 + 3 * bit);
        for(int pass=0;pass<passCount;pass++)
        {
            token.ThrowIfCancellationRequested();
            int phase=(pass+2)%3;
            int nextSegment = SegmentAt(pass, style).Segment;
            if (nextSegment != segment)
            {
                segment = nextSegment;
                int offset = segment == 0 ? 0 : block.SegmentEnds![segment-1];
                int end = block.SegmentEnds?[segment] ?? checked((int)block.Data.Length);
                raw = (style & 1) != 0 && pass >= 10 && phase != 2;
                if (raw) { rawPos = offset; rawEnd = end; rawByte = rawBits = 0; }
                else mq.Start(offset, end);
            }
            if(pass!=0 && phase==0) bit--;
            for(int y=0;y<h;y+=4)
                for(int x=0;x<w;x++)
                {
                    int p=(y+1)*pitch+x+1, rows=Math.Min(4,h-y), row=0;
                    if(phase==2 && rows==4)
                    {
                        bool run=true;
                        for(int k=0;k<4 && run;k++){int j=p+k*pitch;run=sign[j]==0 && !visited[j] && Context(j)==0;}
                        if(run)
                        {
                            if(mq.Bit(17)==0) continue;
                            row=2*mq.Bit(18)+mq.Bit(18);
                            Significant(p+row*pitch,bit);
                            row++;
                        }
                    }
                    for(;row<rows;row++)
                    {
                        int j=p+row*pitch;
                        if(visited[j]) continue;
                        if(phase==1)
                        {
                            if(sign[j]==0) continue;
                            int ctx=refined[j] ? 16 : Context(j)!=0 ? 15 : 14;
                            T delta = T.One << bit;
                            magnitude[j] = (raw ? RawBit() : mq.Bit(ctx)) != 0 ? magnitude[j] + delta : magnitude[j] - delta;
                            refined[j]=true;
                        }
                        else if(sign[j]==0)
                        {
                            int ctx=Context(j);
                            if(phase==0 && ctx==0) continue;
                            if(phase==0) visited[j]=true;
                            if((raw ? RawBit() : mq.Bit(ctx))!=0) Significant(j,bit);
                        }
                    }
                }
            if (phase == 2)
            {
                if ((style & 32) != 0 && (mq.Bit(18) << 3 | mq.Bit(18) << 2 | mq.Bit(18) << 1 | mq.Bit(18)) != 10)
                    throw new InvalidDataException("Invalid JPEG 2000 segmentation symbol");
                Array.Clear(visited);
            }
            if ((style & 2) != 0) mq.ResetContexts();
        }
        bool hasRoi = roiShift > 0 && roiShift <= highestBit + 1;
        T threshold = hasRoi ? T.One << roiShift : T.Zero;
        for(int y=0;y<h;y++)
            for(int x=0;x<w;x++)
            {
                int p=(y+1)*pitch+x+1;
                T coefficient = magnitude[p];
                if (hasRoi && coefficient >= threshold) coefficient >>= roiShift;
                uint value = uint.CreateChecked(coefficient);
                output[origin+(block.Y+y)*stride+block.X+x]=reversible ? sign[p]*(int)(value>>1) : BitConverter.SingleToInt32Bits(sign[p]*value*scale);
            }
    }
}

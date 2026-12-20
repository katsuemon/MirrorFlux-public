using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Iris.Imaging;

internal static partial class ExrReader
{
    private readonly record struct DwaRule(string Name,int Scheme,int Component,int Type,bool IgnoreCase);
    private static readonly float[] Cosines = Enumerable.Range(0,64).Select(i =>
    {
        int k=i%8, angle=k==0 ? 4 : ((2*(i/8)+1)*k)%32;
        if(angle>16) angle=32-angle;
        bool negative=angle>8;
        if(negative) angle=16-angle;
        return (negative ? -.5f : .5f)*MathF.Cos(angle*3.14159f/16);
    }).ToArray();
    private static readonly int[] Zigzag = Enumerable.Range(0,64).OrderBy(i=>i/8+i%8)
        .ThenBy(i=>(i/8+i%8)%2==0 ? -i/8 : i/8).ToArray();

    private static void InverseDctLine(float[] src,float[] dst,int offset,int step)
    {
        float Read(int k)=>src[offset+k*step];
        for(int x=0;x<4;x++)
        {
            int p=8*x;
            float pair=Cosines[p]*(Read(0)+(x is 0 or 3 ? Read(4) : -Read(4)));
            float even=pair+(Cosines[p+2]*Read(2)+Cosines[p+6]*Read(6));
            float odd=Cosines[p+1]*Read(1)+Cosines[p+3]*Read(3)+Cosines[p+5]*Read(5)+Cosines[p+7]*Read(7);
            dst[offset+x*step]=even+odd;
            dst[offset+(7-x)*step]=even-odd;
        }
    }

    private static byte[] Inflate(byte[] data,int offset,int packed,int size)
    {
        if(packed==0 && size==0) return [];
        using var input=new MemoryStream(data,offset,packed,false);
        using var zip=new ZLibStream(input,CompressionMode.Decompress);
        var result=new byte[size];
        zip.ReadExactly(result);
        if(zip.ReadByte()>=0) throw new InvalidDataException("Unexpected OpenEXR compressed data");
        return result;
    }

    private static byte[] UnpackRuns(byte[] packed,int size)
    {
        var result=new byte[size];
        int pos=0,dst=0;
        while(pos<packed.Length)
        {
            int control=(sbyte)packed[pos++], count=control<0 ? -control : control+1;
            if(count>size-dst) throw new InvalidDataException("Invalid OpenEXR run length");
            if(control<0) { packed.AsSpan(pos,count).CopyTo(result.AsSpan(dst)); pos+=count; }
            else result.AsSpan(dst,count).Fill(packed[pos++]);
            dst+=count;
        }
        if(dst!=size) throw new EndOfStreamException();
        return result;
    }

    private static void ReadDwa(byte[] input,int offset,int packed,int width,int height,List<Channel> channels,byte[] output,SampledChunk? layout,CancellationToken token)
    {
        if(packed<88) throw new EndOfStreamException();
        int[] fields=new int[11];
        for(int i=0;i<fields.Length;i++) fields[i]=checked((int)BinaryPrimitives.ReadUInt64LittleEndian(input.AsSpan(offset+8*i)));
        int version=fields[0], pos=offset+88, end=checked(offset+packed);
        if(version>2) throw new NotSupportedException();
        var rules=new List<DwaRule>();
        if(version==2)
        {
            int limit=pos+BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(pos)); pos+=2;
            if(limit>end || limit<pos) throw new InvalidDataException("Invalid DWA rule length");
            while(pos<limit)
            {
                int n=Array.IndexOf(input,(byte)0,pos,limit-pos);
                if(n<0 || limit-n<3) throw new InvalidDataException("Incomplete DWA channel rule");
                string name=Encoding.UTF8.GetString(input,pos,n-pos);
                byte flags=input[n+1];
                rules.Add(new(name,(flags>>2)&3,(flags>>4)-1,input[n+2],(flags&1)!=0));
                pos=n+3;
            }
        }

        int stride = layout == null ? output.Length / height : 0;
        int PlaneWidth(int c) => width / channels[c].XSampling;
        int PlaneHeight(int c) => layout?.Rows(c) ?? height;
        int[] schemes=new int[channels.Count], channelOffsets=new int[channels.Count];
        var groups=new Dictionary<string,int[]>();
        int channelOffset=0,dctCount=0,rawSize=0,rleSize=0;
        for(int c=0;c<channels.Count;c++)
        {
            var ch=channels[c];
            channelOffsets[c]=channelOffset;
            if (layout == null) channelOffset+=width*ch.Size;
            int dot=ch.Name.LastIndexOf('.');
            string suffix=ch.Name[(dot+1)..], prefix=ch.Name[..(dot+1)];
            int scheme=0, component=-1;
            if(version==2)
            {
                foreach(var rule in rules)
                    if(rule.Type==ch.Type && string.Equals(suffix,rule.Name,rule.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    {
                        scheme = rule.Scheme;
                        if (rule.Component >= 0) component = rule.Component;
                    }
            }
            else
            {
                string name=suffix.ToUpperInvariant();
                component=name switch {"R" or "RED"=>0,"G" or "GREEN"=>1,"B" or "BLUE"=>2,_=>-1};
                if(ch.Type!=0 && (component>=0 || name is "Y" or "RY" or "BY")) scheme=1;
                if(name=="A") scheme=2;
            }
            schemes[c]=scheme;
            if(scheme==1)
            {
                if(ch.Type==0) throw new NotSupportedException();
                dctCount=checked(dctCount+((PlaneWidth(c)+7)/8)*((PlaneHeight(c)+7)/8));
                if(component>=0)
                {
                    if(component>2) throw new NotSupportedException();
                    if(!groups.TryGetValue(prefix,out var group)) groups[prefix]=group=[-1,-1,-1];
                    group[component]=c;
                }
            }
            else if(scheme==0) rawSize=checked(rawSize+PlaneWidth(c)*PlaneHeight(c)*ch.Size);
            else if(scheme==2) rleSize=checked(rleSize+PlaneWidth(c)*PlaneHeight(c)*ch.Size);
            else throw new NotSupportedException();
        }
        if((long)pos+fields[2]+fields[3]+fields[4]+fields[5]!=end || fields[1]!=rawSize || fields[7]!=rleSize ||
           fields[9]!=dctCount || fields[8]>64L*fields[9] || fields[6]>2L*rleSize)
            throw new InvalidDataException("Invalid OpenEXR DWA stream sizes");
        byte[] raw=Inflate(input,pos,fields[2],fields[1]);
        pos+=fields[2];
        ushort[] ac;
        if(fields[8]==0) ac=[];
        else if(fields[10]==0 && fields[3]>=20) ac=DecodeHuffman(input.AsSpan(pos,fields[3]),fields[8],token);
        else if(fields[10]==1)
        {
            byte[] bytes=Inflate(input,pos,fields[3],checked(fields[8]*2));
            ac=new ushort[fields[8]];
            for(int i=0;i<ac.Length;i++) ac[i]=BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2*i));
        }
        else throw new NotSupportedException();
        pos+=fields[3];
        byte[] dcPacked=Inflate(input,pos,fields[4],checked(2*fields[9]));
        for(int i=1;i<dcPacked.Length;i++) dcPacked[i]=(byte)(dcPacked[i-1]+dcPacked[i]-128);
        pos+=fields[4];
        byte[] rle=UnpackRuns(Inflate(input,pos,fields[5],fields[6]),rleSize);
        int rawPos=0,rlePos=0,acPos=0,dcPos=0;
        var complete=new bool[channels.Count];
        void DecodeGroup(int[] group)
        {
            int samples = PlaneWidth(group[0]), rows = PlaneHeight(group[0]);
            int blockColumns = (samples + 7) / 8, blocks = checked(blockColumns * ((rows + 7) / 8));
            var planes=group.Select(_=>new float[64]).ToArray();
            var coeff=new float[64];
            var intermediate=new float[64];
            for(int block=0;block<blocks;block++)
            {
                token.ThrowIfCancellationRequested();
                for(int c=0;c<group.Length;c++)
                {
                    int dc=dcPos+c*blocks+block;
                    Array.Clear(coeff);
                    coeff[0]=(float)BitConverter.UInt16BitsToHalf((ushort)(dcPacked[dc]+(dcPacked[dc+fields[9]]<<8)));
                    int idx=1;
                    while(idx<64)
                    {
                        if(acPos>=ac.Length) throw new EndOfStreamException();
                        int v=ac[acPos++];
                        if((v>>8)==255) {int run=v&255;idx=run==0 ? 64 : idx+run;}
                        else coeff[Zigzag[idx++]]=(float)BitConverter.UInt16BitsToHalf((ushort)v);
                    }
                    if(idx!=64) throw new InvalidDataException("Invalid DWA coefficient run");
                    for(int row=0;row<8;row++) InverseDctLine(coeff,intermediate,row*8,1);
                    for(int col=0;col<8;col++) InverseDctLine(intermediate,planes[c],col,8);
                }
                int left=(block%blockColumns)*8,top=(block/blockColumns)*8;
                for(int y=0;y<8 && y+top<rows;y++)
                    for(int x=0;x<8 && x+left<samples;x++)
                    {
                        int i=y*8+x;
                        float l=planes[0][i],u=group.Length==3 ? planes[1][i] : 0,v=group.Length==3 ? planes[2][i] : 0;
                        for(int j=0;j<group.Length;j++)
                        {
                            int c=group[j];
                            var ch=channels[c];
                            float sample=j switch {0=>l+1.5747f*v,1=>l-.1873f*u-.4682f*v,_=>l+1.8556f*u};
                            Half h=(Half)sample;
                            if(group.Length==3 || !ch.Linear)
                            {
                                double a=Math.Abs((double)h);
                                h=Half.IsFinite(h) ? (Half)Math.CopySign(a<=1 ? Math.Pow(a,2.2) : Math.Exp(2.2*(a-1)),(double)h) : (Half)0;
                            }
                            var dest=output.AsSpan((layout?.Offset(c,top+y) ?? (top+y)*stride+channelOffsets[c]) + (left+x)*ch.Size);
                            if(ch.Type==1) BinaryPrimitives.WriteHalfLittleEndian(dest,h);
                            else BinaryPrimitives.WriteSingleLittleEndian(dest,(float)h);
                        }
                    }
            }
            dcPos+=group.Length*blocks;
            foreach(int c in group) complete[c]=true;
        }
        foreach (var entry in groups.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            int[] group = entry.Value;
            if (group.All(c => c >= 0) && group.All(c => channels[c].XSampling == channels[group[0]].XSampling &&
                    channels[c].YSampling == channels[group[0]].YSampling))
                DecodeGroup(group);
        }
        for(int c=0;c<channels.Count;c++)
        {
            if(complete[c]) continue;
            if(schemes[c]==1) {DecodeGroup([c]);continue;}
            int size=channels[c].Size, samples=PlaneWidth(c), rows=PlaneHeight(c);
            for(int y=0;y<rows;y++)
            {
                int dst=layout?.Offset(c,y) ?? y*stride+channelOffsets[c];
                if(schemes[c]==0) {raw.AsSpan(rawPos,samples*size).CopyTo(output.AsSpan(dst));rawPos+=samples*size;}
                else for(int x=0;x<samples;x++)
                    for(int b=0;b<size;b++) output[dst+x*size+b]=rle[rlePos+b*samples*rows+y*samples+x];
            }
            if(schemes[c]==2) rlePos+=samples*rows*size;
        }
        if(acPos!=ac.Length || dcPos!=fields[9]) throw new InvalidDataException("Extra DWA coefficients");
    }
}

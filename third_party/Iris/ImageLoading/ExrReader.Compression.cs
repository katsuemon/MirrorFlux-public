using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace Iris.Imaging;

internal static partial class ExrReader
{
    private static byte[] ReconstructChunk(byte[] input,int position,int packed,int width,int rows,List<Channel> channels,int method,SampledChunk? layout,CancellationToken token)
    {
        int stride=layout == null ? checked(width*channels.Sum(c=>c.Size)) : 0;
        byte[] output=new byte[layout?.Length ?? checked(rows*stride)];
        if(method is 8 or 9)
        {
            ReadDwa(input,position,packed,width,rows,channels,output,layout,token);
            return output;
        }
        if(method==5)
        {
            using var src=new MemoryStream(input,position,packed,false);
            using var zip=new ZLibStream(src,CompressionMode.Decompress);
            byte[] planes=new byte[checked(width*4)];
            int dst=0;
            for(int y=0;y<rows;y++)
            {
                token.ThrowIfCancellationRequested();
                foreach(var channel in channels)
                {
                    if (layout != null && (layout.StartY + y) % channel.YSampling != 0) continue;
                    int samples = width / channel.XSampling;
                    int n=channel.Type==2 ? 3 : channel.Size;
                    zip.ReadExactly(planes.AsSpan(0,samples*n));
                    uint sum=0;
                    for(int x=0;x<samples;x++,dst+=channel.Size)
                    {
                        uint delta=0;
                        for(int i=0;i<n;i++) delta=(delta<<8)|planes[i*samples+x];
                        sum+=channel.Type==2 ? delta<<8 : delta;
                        if(channel.Size==2) BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(dst),(ushort)sum);
                        else BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(dst),sum);
                    }
                }
            }
            if(zip.ReadByte()!=-1) throw new InvalidDataException("Unexpected PXR24 data");
            return output;
        }
        var source=input.AsSpan(position,packed);
        if(method==4)
        {
            ReadPiz(source,output,width,rows,channels,layout,token);
            return output;
        }
        int channelPos=0;
        Span<ushort> block=stackalloc ushort[16];
        for (int index = 0; index < channels.Count; index++)
        {
            var channel = channels[index];
            int samples = width / channel.XSampling;
            int height = layout?.Rows(index) ?? rows;
            if(channel.Type!=1)
            {
                int bytes=samples*channel.Size;
                for(int y=0;y<height;y++)
                {
                    if(source.Length<bytes) throw new EndOfStreamException();
                    source[..bytes].CopyTo(output.AsSpan(layout?.Offset(index,y) ?? y*stride+channelPos));
                    source=source[bytes..];
                }
            }
            else
            {
                for(int y=0;y<height;y+=4)
                {
                    token.ThrowIfCancellationRequested();
                    for(int x=0;x<samples;x+=4)
                    {
                        if(source.Length<3) throw new EndOfStreamException();
                        block[0]=BinaryPrimitives.ReadUInt16BigEndian(source);
                        int shift=source[2]>>2;
                        if(shift>=13) { block.Fill(block[0]); source=source[3..]; }
                        else
                        {
                            if(source.Length<14) throw new EndOfStreamException();
                            for(int j=0;j<15;j++)
                            {
                                int bit=22+j*6, byteIndex=bit/8;
                                int pair=(source[byteIndex]<<8)|(byteIndex<13 ? source[byteIndex+1] : 0);
                                int delta=((pair>>(10-bit%8))&63)-32;
                                int dest=j<3 ? 4*(j+1) : 1+(j-3)/4+4*((j-3)%4);
                                block[dest]=(ushort)(block[j<3 ? dest-4 : dest-1]+(delta<<shift));
                            }
                            source=source[14..];
                        }
                        for(int j=0;j<4 && y+j<height;j++)
                            for(int i=0;i<4 && x+i<samples;i++)
                            {
                                ushort v=block[j*4+i];
                                ushort half=(ushort)((v&0x8000)!=0 ? v^0x8000 : ~v);
                                if(channel.Linear)
                                {
                                    float t=(float)BitConverter.UInt16BitsToHalf(half);
                                    half=t>0 && float.IsFinite(t) ? BitConverter.HalfToUInt16Bits((Half)(8*Math.Log(t))) : (ushort)0;
                                }
                                BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan((layout?.Offset(index,y+j) ?? (y+j)*stride+channelPos)+2*(x+i)),half);
                            }
                    }
                }
            }
            if (layout == null) channelPos+=width*channel.Size;
        }
        if(!source.IsEmpty) throw new InvalidDataException("Unexpected B44 data");
        return output;
    }

    private ref struct MsbBits
    {
        private readonly ReadOnlySpan<byte> bytes;
        private readonly long length;
        public MsbBits(ReadOnlySpan<byte> bytes,long length) { this.bytes=bytes; this.length=length; }
        private long position;
        public int Take(int n)
        {
            if(n>length-position) throw new EndOfStreamException();
            int v=0;
            while(n>0)
            {
                int bit=(int)(position&7), take=Math.Min(8-bit,n);
                v=(v<<take)|((bytes[(int)(position>>3)]>>(8-bit-take))&((1<<take)-1));
                position+=take; n-=take;
            }
            return v;
        }
        public bool Done => position==length;
    }

    private static void ReadPiz(ReadOnlySpan<byte> data,byte[] output,int width,int height,List<Channel> channels,SampledChunk? layout,CancellationToken token)
    {
        if(data.Length<8) throw new EndOfStreamException();
        int first=BinaryPrimitives.ReadUInt16LittleEndian(data), last=BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        if(last>=8192) throw new InvalidDataException("Invalid PIZ range bitmap");
        int length=Math.Max(0,last-first+1);
        if(length>data.Length-8) throw new EndOfStreamException();
        var values=new List<ushort>{0};
        for(int i=0;i<length;i++)
        {
            int bits=data[4+i];
            for(int b=0;b<8;b++)
            {
                int v=(i+first)*8+b;
                if(v!=0 && (bits&(1<<b))!=0) values.Add((ushort)v);
            }
        }
        int size=BinaryPrimitives.ReadInt32LittleEndian(data[(length+4)..]);
        data=data[(length+8)..];
        if(size!=data.Length || size<20) throw new InvalidDataException("Invalid PIZ Huffman length");
        var words=DecodeHuffman(data,output.Length/2,token);
        int stride=output.Length/height, wordPos=0, channelPos=0;
        for (int c = 0; c < channels.Count; c++)
        {
            var channel = channels[c];
            int samples = width / channel.XSampling;
            int sampleRows = layout?.Rows(c) ?? height;
            int components=channel.Size/2;
            var plane=words.AsSpan(wordPos,samples*sampleRows*components);
            for(int word=0;word<components && sampleRows>0;word++) InvertWavelet(plane,samples,sampleRows,components,word,values.Count<=16384);
            for(int y=0;y<sampleRows;y++)
            {
                token.ThrowIfCancellationRequested();
                int dst=layout?.Offset(c,y) ?? y*stride+channelPos;
                foreach(int index in plane.Slice(y*samples*components,samples*components))
                {
                    if(index>=values.Count) throw new InvalidDataException("Invalid PIZ sample");
                    BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(dst),values[index]); dst+=2;
                }
            }
            wordPos+=plane.Length; if (layout == null) channelPos+=width*channel.Size;
        }
    }

    private static ushort[] DecodeHuffman(ReadOnlySpan<byte> data,int count,CancellationToken token)
    {
        int lo=BinaryPrimitives.ReadInt32LittleEndian(data),hi=BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        int tableBytes=BinaryPrimitives.ReadInt32LittleEndian(data[8..]);
        uint bits=BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        if(lo<0 || hi<lo || hi>65536 || tableBytes<0 || tableBytes>data.Length-20 || bits>8L*(data.Length-20-tableBytes))
            throw new InvalidDataException("Invalid PIZ Huffman table");
        var lens=new byte[hi-lo+1];
        var table=new MsbBits(data.Slice(20,tableBytes),8L*tableBytes);
        var sizes=new int[59];
        for(int i=0;i<lens.Length;)
        {
            int n=table.Take(6);
            if(n>=59)
            {
                int run=n==63 ? table.Take(8)+6 : n-57;
                if(run>lens.Length-i) throw new InvalidDataException("Invalid PIZ Huffman lengths");
                i+=run;
            }
            else { lens[i++]=(byte)n; if(n>0)sizes[n]++; }
        }
        var starts=new ulong[59];
        var offsets=new int[59];
        ulong code=0;
        for(int n=58;n>0;n--)
        {
            starts[n]=code;
            code=(code+(uint)sizes[n])>>1;
            if(n>1) offsets[n-1]=offsets[n]+sizes[n];
        }
        var positions=(int[])offsets.Clone();
        var symbols=new int[lens.Length];
        for(int i=0;i<lens.Length;i++) if(lens[i]!=0) symbols[positions[lens[i]]++]=i+lo;
        var stream=new MsbBits(data[(20+tableBytes)..],bits);
        var result=new ushort[count];
        int pos=0;
        while(!stream.Done)
        {
            if((pos&4095)==0) token.ThrowIfCancellationRequested();
            ulong prefix=0;
            int n=0;
            do
            {
                if(++n>58) throw new InvalidDataException("Invalid PIZ Huffman code");
                prefix=(prefix<<1)|(uint)stream.Take(1);
            } while(prefix<starts[n] || prefix-starts[n]>=(uint)sizes[n]);
            int symbol=symbols[offsets[n]+(int)(prefix-starts[n])];
            if(symbol==hi)
            {
                int run=stream.Take(8);
                if(pos==0 || run>result.Length-pos) throw new InvalidDataException("Invalid PIZ Huffman run");
                result.AsSpan(pos,run).Fill(result[pos-1]); pos+=run;
            }
            else
            {
                if(pos==count) throw new InvalidDataException("Too many PIZ samples");
                result[pos++]=(ushort)symbol;
            }
        }
        if(pos!=count) throw new EndOfStreamException();
        return result;
    }

    private static void InvertWavelet(Span<ushort> plane,int width,int height,int components,int channel,bool narrow)
    {
        static void Pair(ref ushort l,ref ushort h,bool narrow)
        {
            int a,b;
            if(narrow){ int d=(short)h; a=(short)l+((d+1)>>1); b=a-d; }
            else { int d=h; b=l-(d>>1); a=d+b-32768; }
            l=(ushort)a; h=(ushort)b;
        }
        int side=Math.Min(width,height), step=1;
        while(step<=side/2) step*=2;
        for(step/=2;step>0;step/=2)
        {
            int group=step*2;
            for(int y=0;y+step<=height;y+=group)
                for(int x=0;x+step<=width;x+=group)
                {
                    int p=(y*width+x)*components+channel, dx=step*components, dy=dx*width;
                    bool down=y+group<=height,right=x+group<=width;
                    if(down) { Pair(ref plane[p],ref plane[p+dy],narrow); if(right) Pair(ref plane[p+dx],ref plane[p+dx+dy],narrow); }
                    if(right) { Pair(ref plane[p],ref plane[p+dx],narrow); if(down) Pair(ref plane[p+dy],ref plane[p+dy+dx],narrow); }
                }
        }
    }
}

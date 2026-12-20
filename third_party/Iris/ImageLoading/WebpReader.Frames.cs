using System.Buffers.Binary;
using System.IO;

namespace Iris.Imaging;

internal static partial class WebpReader
{
    private readonly record struct Chunk(uint Type, long Position, int Length);
    private sealed record Frame(Chunk Image, Chunk? Alpha, int X, int Y, int Width, int Height, int Delay, bool Blend, bool Clear);
    private const uint Vp8 = 0x20385056, Vp8L = 0x4c385056, Alph = 0x48504c41;

    private static IEnumerable<Chunk> Chunks(Stream input,long start,long end)
    {
        byte[] header=new byte[8];
        while(start<end)
        {
            if(end-start<8) throw new EndOfStreamException();
            input.Position=start;
            input.ReadExactly(header);
            int size=checked((int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)));
            long data=input.Position;
            start=data+size+(size&1);
            if(start>end) throw new EndOfStreamException();
            yield return new(BinaryPrimitives.ReadUInt32LittleEndian(header),data,size);
        }
    }

    private static byte[] Read(Stream input,Chunk chunk)
    {
        input.Position=chunk.Position;
        var data=new byte[chunk.Length];
        input.ReadExactly(data);
        return data;
    }

    private static void ApplyAlpha(Chunk chunk,Stream input,int width,int height,uint[] pixels,CancellationToken token)
    {
        byte[] data=Read(input,chunk);
        if(data.Length==0 || (data[0]&3)>1 || (data[0]&0xc0)!=0) throw new InvalidDataException("Invalid WebP alpha header");
        int filter=(data[0]>>2)&3;
        bool compressed=(data[0]&3)==1;
        uint[]? decoded=compressed ? new WebpLosslessReader(data.AsMemory(1),token).DecodePixels(width,height) : null;
        if(!compressed && data.Length-1<pixels.Length) throw new EndOfStreamException();
        for(int y=0;y<height;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<width;x++)
            {
                int i=y*width+x;
                int residual=decoded==null ? data[1+i] : (byte)(decoded[i]>>8);
                int left=x==0 ? 0 : (byte)(pixels[i-1]>>24);
                int top=y==0 ? 0 : (byte)(pixels[i-width]>>24);
                int prediction=filter==0 ? 0 : y==0 ? left : x==0 ? top : filter switch
                {
                    1=>left, 2=>top, _=>Math.Clamp(left+top-(byte)(pixels[i-width-1]>>24),0,255)
                };
                pixels[i]=(pixels[i]&0xffffff)|((uint)(byte)(prediction+residual)<<24);
            }
        }
    }

    private static int U24(ReadOnlySpan<byte> bytes) => bytes[0] | bytes[1]<<8 | bytes[2]<<16;

    private static List<Frame>? ReadFrames(Stream input, bool firstOnly, bool encodedFirst, CancellationToken token,
        out int width, out int height, out byte[]? icc)
    {
        width = height = 0;
        icc = null;
        long start=input.Position;
        Span<byte> header=stackalloc byte[16];
        if(input.Length-start<12) return null;
        input.ReadExactly(header[..12]);
        if(!header[..4].SequenceEqual("RIFF"u8) || !header[8..12].SequenceEqual("WEBP"u8)) return null;
        long end=start+8+BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if(end>input.Length) throw new EndOfStreamException();
        Chunk? stillAlpha=null;
        var frames=new List<Frame>();
        foreach(var chunk in Chunks(input,start+12,end))
        {
            token.ThrowIfCancellationRequested();
            input.Position=chunk.Position;
            switch(chunk.Type)
            {
                case 0x58385056: // VP8X
                    if(chunk.Length!=10) throw new InvalidDataException("Invalid WebP extended header");
                    input.ReadExactly(header[..10]);
                    width=1+U24(header[4..]); height=1+U24(header[7..]);
                    break;
                case 0x50434349 when !encodedFirst: // ICCP
                    icc=Read(input,chunk);
                    break;
                case Alph: stillAlpha=chunk; break;
                case Vp8: case Vp8L:
                    frames.Add(new(chunk,stillAlpha,0,0,width,height,100,false,false));
                    break;
                case 0x464d4e41: // ANMF
                    if(chunk.Length<24) throw new EndOfStreamException();
                    input.ReadExactly(header);
                    int x=2*U24(header), y=2*U24(header[3..]), w=1+U24(header[6..]), h=1+U24(header[9..]);
                    int delay=Math.Max(20,U24(header[12..])), flags=header[15];
                    if(x+w>width || y+h>height) throw new InvalidDataException("WebP frame exceeds canvas");
                    Chunk? image=null, frameAlpha=null;
                    foreach(var sub in Chunks(input,chunk.Position+16,chunk.Position+chunk.Length))
                    {
                        if(sub.Type==Alph) frameAlpha=sub;
                        if(sub.Type is Vp8 or Vp8L) image=sub;
                    }
                    if(image==null) throw new InvalidDataException("Missing WebP animation frame");
                    frames.Add(new(image.Value,frameAlpha,x,y,w,h,delay,(flags&2)==0,(flags&1)!=0));
                    break;
            }
            if(firstOnly && frames.Count!=0) break;
        }
        if(frames.Count==0) throw new InvalidDataException("Missing WebP pixels");
        return frames;
    }

    private static (int Width, int Height, uint[] Pixels) DecodeFrame(Stream input, Frame frame,
        ref int width, ref int height, CancellationToken token, int maxPixels = int.MaxValue)
    {
        if ((long)width * height > maxPixels || (long)frame.Width * frame.Height > maxPixels)
            throw new InvalidDataException("WebP image exceeds the pixel limit");
        var bytes = Read(input,frame.Image);
        var image = frame.Image.Type == Vp8L ? new WebpLosslessReader(bytes,token).Decode(maxPixels) : WebpVp8Reader.Decode(bytes,token,maxPixels);
        if(frame.Alpha is {} mask) ApplyAlpha(mask,input,image.Width,image.Height,image.Pixels,token);
        if (width == 0) { width = image.Width; height = image.Height; }
        if ((frame.Width != 0 && (image.Width != frame.Width || image.Height != frame.Height)) ||
            frame.X+image.Width > width || frame.Y+image.Height > height)
            throw new InvalidDataException("WebPのフレームサイズが一致しません。");
        return image;
    }

    internal static (int Width, int Height, uint[] Pixels) ReadStoredFrame(Stream input, CancellationToken token, int maxPixels)
    {
        var frames = ReadFrames(input, true, true, token, out int width, out int height, out _)
            ?? throw new InvalidDataException("Invalid WebP container");
        return DecodeFrame(input, frames[0], ref width, ref height, token, maxPixels);
    }
}

using System.Buffers.Binary;
using System.IO.Compression;

namespace LayerRendering;

public sealed partial class PsdLayerDocument
{
    public static RenderedLayerImage ReadMerged(string path, CancellationToken token = default)
    {
        using var file = File.OpenRead(path);
        return ReadMerged(file,token);
    }
    public static RenderedLayerImage ReadMerged(Stream file, CancellationToken token = default) =>
        ReadStoredComposite(file,token) ?? throw new InvalidDataException("このPSDには互換画像が保存されていません。");

    public static RenderedLayerImage? ReadStoredComposite(Stream file, CancellationToken token = default)
    {
        var r = new Reader(file);
        if (r.Text(4) != "8BPS") throw new InvalidDataException("Invalid Photoshop signature");
        int version = r.U16();
        if (version is not (1 or 2)) throw new NotSupportedException("Unknown Photoshop version");
        bool large = version == 2;
        r.Skip(6);
        int channels = r.U16(), height = r.I32(), width = r.I32();
        ValidateSize(width,height);
        if (width < 1 || height < 1 || channels is < 1 or > 56) throw new InvalidDataException("Invalid Photoshop dimensions");
        int depth = r.U16(), mode = r.U16();
        if (depth is not (1 or 8 or 16 or 32) || mode is not (0 or 1 or 2 or 3 or 4 or 7 or 8 or 9)) throw new NotSupportedException("Unsupported composite color mode");
        int colors = mode switch
        {
            3 or 9 => 3,
            4 => 4,
            7 when channels >= 3 => Math.Min(4, channels),
            _ => 1
        };
        if (channels < colors) throw new InvalidDataException("Missing color channels");
        var paletteEnd = r.End(r.U32());
        var palette = mode == 2 && paletteEnd-r.Position >= 768 ? r.Bytes(768) : null;
        if (mode == 2 && palette == null) throw new InvalidDataException("Missing indexed palette");
        r.Position = paletteEnd;
        long resourcesEnd = r.End(r.U32());
        double dpiX = 72, dpiY = 72;
        byte[]? profile = null;
        int transparentIndex = -1;
        while (r.Position < resourcesEnd)
        {
            if(r.Text(4) != "8BIM") throw new InvalidDataException("Invalid resource signature");
            int id = r.U16(), name = r.Byte();
            r.Skip(name + ((1 + name) & 1));
            long length = r.U32(), end = r.End(length);
            if (end + (length & 1) > resourcesEnd) throw new InvalidDataException("Invalid resource length");
            if (id == 1057 && length >= 5 && r.U32() == 1 && r.Byte() == 0) return null;
            if(id == 1005 && length >= 16) { dpiX = r.U32()/65536d; r.Skip(4); dpiY = r.U32()/65536d; }
            if(id == 1047 && length == 2) transparentIndex = r.U16();
            if(id == 1039 && length <= 16*1024*1024 && mode is 2 or 3 or 4) profile = r.Bytes((int)length);
            r.Position = end + (length & 1);
        }
        long sectionEnd = r.End(r.Length(large));
        bool transparency = false;
        if(sectionEnd-r.Position >= (large ? 8 : 4))
        {
            long infoLength = r.Length(large);
            if(infoLength >= 2 && sectionEnd-r.Position >= infoLength) transparency = r.I16()<0;
        }
        r.Position = sectionEnd;
        int compression = r.U16();
        if(compression > 3) throw new NotSupportedException("Unsupported composite compression");
        int rowBytes = checked((int)(((long)width*depth+7)/8));
        var row = new byte[rowBytes];
        var reordered = depth == 32 && compression == 3 ? new byte[rowBytes] : [];
        long table = r.Position;
        if(compression == 1) r.Skip(checked((long)channels*height*(large?4:2)));
        long data = r.Position;
        using var zip = compression >= 2 ? new ZLibStream(file,CompressionMode.Decompress,true) : null;
        var pixels = new byte[checked(width*height*4)];
        var inks = mode == 4 ? new byte[pixels.Length] : null;
        byte[] packed = [];
        for(int c=0;c<Math.Min(channels,colors+(transparency?1:0));c++)
        {
            int[]? lengths = null;
            if(compression==1)
            {
                r.Position=table+(long)c*height*(large?4:2);
                lengths=new int[height];
                for(int y=0;y<height;y++) lengths[y]=large?checked((int)r.U32()):r.U16();
                r.Position=data;
            }
            for(int y=0;y<height;y++)
            {
                token.ThrowIfCancellationRequested();
                if(lengths != null)
                {
                    int n=lengths[y];
                    if(n<1 || n>Math.Max(65536L,rowBytes*3L) || n>file.Length-file.Position)throw new InvalidDataException("Invalid RLE length");
                    if(packed.Length<n)packed=new byte[n];
                    r.Read(packed.AsSpan(0,n)); PackBits.Decode(packed.AsSpan(0,n),row);
                }
                else (zip as Stream ?? file).ReadExactly(row);
                if(compression==3)
                {
                    if(depth==16)
                    {
                        int sum=0;
                        for(int i=0;i<row.Length;i+=2){sum+=BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(i));BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(i),(ushort)sum);}
                    }
                    else
                    {
                        for(int i=1;i<row.Length;i++)row[i]+=row[i-1];
                        if(depth==32){for(int i=0;i<width;i++)for(int b=0;b<4;b++)reordered[i*4+b]=row[b*width+i];(reordered,row)=(row,reordered);}
                    }
                }
                for(int x=0,i=y*width*4;x<width;x++,i+=4)
                {
                    byte value=depth switch {1=>(byte)((row[x/8]&(128>>(x%8)))==0?255:0),8=>row[x],16=>(byte)((BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(2*x))+128)/257),_=> (byte)Math.Clamp(Math.Round(BinaryPrimitives.ReadSingleBigEndian(row.AsSpan(4*x))*255),0,255)};
                    if(c==0)pixels[i+3]=255;
                    if(inks != null && c<4)inks[i+c]=(byte)(255-value);
                    if(c==colors)pixels[i+3]=value;
                    else if(mode==7 && c==3)
                    {
                        for(int b=0;b<3;b++) pixels[i+b]=(byte)(pixels[i+b]*(255-value)/255);
                    }
                    else if(mode==4 && c==3)
                    {
                        for(int b=0;b<3;b++) pixels[i+b]=(byte)((pixels[i+b]*value+127)/255);
                    }
                    else if(mode is 3 or 4 or 9 || (mode==7 && colors>=3))pixels[i+c]=value;
                    else if(mode==2){for(int b=0;b<3;b++)pixels[i+b]=palette![value+b*256];if(value==transparentIndex)pixels[i+3]=0;}
                    else pixels[i]=pixels[i+1]=pixels[i+2]=value;
                }
            }
            data=r.Position;
        }
        if (mode == 9)
        {
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int i = y * width * 4; i < (y + 1) * width * 4; i += 4)
                    LabToSrgb(pixels.AsSpan(i, 3));
            }
        }
        if(transparency && mode==3 && channels>colors)
            for(int p=0;p<pixels.Length;p+=4){int a=pixels[p+3];if(a is >0 and <255)for(int k=0;k<3;k++)pixels[p+k]=(byte)Math.Clamp(255-((255-pixels[p+k])*255+a/2)/a,0,255);}
        // Transparent CMYK is stored blended with paper white as well, i.e. with the inks scaled down.
        if(transparency && inks != null && channels>colors)
            for(int p=0;p<inks.Length;p+=4){int a=pixels[p+3];if(a is >0 and <255)for(int k=0;k<4;k++)inks[p+k]=(byte)Math.Min(255,(inks[p+k]*255+a/2)/a);}
        return new RenderedLayerImage(pixels,width,height,(float)(Math.Round((dpiX>0?dpiX:72)/.0254)*.0254),(float)(Math.Round((dpiY>0?dpiY:72)/.0254)*.0254),inks == null ? profile : null)
            { CmykPixels = inks, CmykProfile = inks == null ? null : profile };
    }

    private static void LabToSrgb(Span<byte> pixel)
    {
        static double InverseLab(double t) => t > 6d/29 ? t*t*t : (108d/841) * (t - 4d/29);
        static byte Encode(double v) => (byte)Math.Clamp(Math.Round(255 * (v <= .0031308 ? 12.92*v : 1.055*Math.Pow(v, 1/2.4)-.055)), 0, 255);
        double fy = (pixel[0] * (100d/255) + 16) / 116;
        double x = .96422 * InverseLab(fy + (pixel[1] - 128) / 500d);
        double y = InverseLab(fy);
        double z = .82521 * InverseLab(fy - (pixel[2] - 128) / 200d);
        pixel[0] = Encode(3.1338561*x - 1.6168667*y - .4906146*z);
        pixel[1] = Encode(-.9787684*x + 1.9161415*y + .0334540*z);
        pixel[2] = Encode(.0719453*x - .2289914*y + 1.4052427*z);
    }
}

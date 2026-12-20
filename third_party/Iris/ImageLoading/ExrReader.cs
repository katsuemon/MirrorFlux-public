using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static partial class ExrReader
{
    private sealed record Channel(string Name, int Component, int Type, bool Linear, int XSampling, int YSampling)
    {
        public int Size => Type == 1 ? 2 : 4;
    }

    private sealed class SampledChunk
    {
        private readonly int[][] offsets;
        public int Length { get; }

        public SampledChunk(List<Channel> channels, int width, int rows, int startY)
        {
            var positions = channels.Select(_ => new List<int>()).ToArray();
            for (int y = 0; y < rows; y++)
                for (int i = 0; i < channels.Count; i++)
                {
                    var c = channels[i];
                    if ((startY + y) % c.YSampling != 0) continue;
                    positions[i].Add(Length);
                    Length = checked(Length + width / c.XSampling * c.Size);
                }
            offsets = positions.Select(v => v.ToArray()).ToArray();
            StartY = startY;
        }
        public int StartY { get; }
        public int Rows(int channel) => offsets[channel].Length;
        public int Offset(int channel, int sampledRow) => offsets[channel][sampledRow];
    }

    public static BitmapSource? TryDecode(byte[] data, CancellationToken token)
    {
        using var stream = new MemoryStream(data, false);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != 20000630) throw new InvalidDataException("OpenEXRの識別子が不正です。");
        uint version = reader.ReadUInt32();
        if ((version & ~0x1e00u) != 2) return null;
        bool multipart=(version&0x1000)!=0;
        bool hasDeepData = (version & 0x800) != 0;
        string? partType=null;
        int firstPartChunks=0, levelMode=0;
        bool roundUp=false;
        bool tiled = (version & 0x200) != 0;
        int tileWidth = 0, tileHeight = 0;
        int minX = 0, minY = 0, maxX = -1, maxY = -1, compression = -1;
        float[]? chromaticities = null;
        var channels = new List<Channel>();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string name = Name(reader, stream.Length);
            if (name.Length == 0) break;
            string type = Name(reader, stream.Length);
            int size = reader.ReadInt32();
            long end = stream.Position + size;
            if (size < 0 || end > stream.Length) throw new InvalidDataException("OpenEXRの属性サイズが不正です。");
            if (name=="type" && type=="string" && size<=32) partType=Encoding.ASCII.GetString(reader.ReadBytes(size));
            if (name=="chunkCount" && type=="int" && size==4) firstPartChunks=reader.ReadInt32();
            if (name == "compression" && type == "compression" && size == 1) compression = reader.ReadByte();
            if (name == "dataWindow" && type == "box2i" && size == 16)
            {
                minX = reader.ReadInt32(); minY = reader.ReadInt32();
                maxX = reader.ReadInt32(); maxY = reader.ReadInt32();
            }
            if (name == "chromaticities" && type == "chromaticities" && size == 32)
                chromaticities = Enumerable.Range(0, 8).Select(_ => reader.ReadSingle()).ToArray();
            if (name == "tiles" && type == "tiledesc" && size == 9)
            {
                tileWidth=reader.ReadInt32();
                tileHeight=reader.ReadInt32();
                int levels=reader.ReadByte();
                levelMode=levels&15; roundUp=(levels&16)!=0;
                if(levelMode>2 || levels>18) return null;
            }
            if (name == "channels" && type == "chlist")
            {
                while (true)
                {
                    string channel = Name(reader, end);
                    if (channel.Length == 0) break;
                    if (end - stream.Position < 16) throw new InvalidDataException("OpenEXRのチャンネルが不正です。");
                    int sampleType = reader.ReadInt32();
                    bool linear = (reader.ReadInt32() & 255) != 0;
                    int xs = reader.ReadInt32(), ys = reader.ReadInt32();
                    if (xs <= 0 || ys <= 0 || sampleType is < 0 or > 2) return null;
                    channels.Add(new(channel, channel switch { "B" => 0, "G" => 1, "R" => 2, "A" => 3, "Y" => 4, "RY" => 5, "BY" => 6, _ => -1 }, sampleType, linear, xs, ys));
                }
            }
            stream.Position = end;
        }
        long otherPartChunks=0;
        if(multipart)
        {
            if(partType is not ("scanlineimage" or "tiledimage" or "deepscanline")) return null;
            tiled=partType=="tiledimage";
            while(true)
            {
                string name=Name(reader,stream.Length);
                if(name.Length==0) break;
                int partChunks=-1;
                while(name.Length!=0)
                {
                    string type=Name(reader,stream.Length);
                    int length=reader.ReadInt32();
                    if(length<0 || length>stream.Length-stream.Position) throw new EndOfStreamException();
                    if(name=="chunkCount" && type=="int" && length==4) partChunks=reader.ReadInt32();
                    else stream.Position+=length;
                    name=Name(reader,stream.Length);
                }
                if(partChunks<=0) throw new InvalidDataException("Invalid OpenEXR part count");
                otherPartChunks=checked(otherPartChunks+partChunks);
            }
        }
        if (partType == "deepscanline")
            return hasDeepData ? ReadDeepScanlines(reader, data, minX, minY, maxX, maxY, compression,
                channels, multipart, firstPartChunks, otherPartChunks, token) : null;
        if (hasDeepData && !multipart) return null;
        bool grayscale = channels.Any(ch => ch.Component==4) && channels.All(ch => ch.Component is -1 or 3 or 4);
        bool yca = channels.Any(c => c.Component == 4) && channels.Any(c => c.Component == 5) &&
            channels.Any(c => c.Component == 6) && channels.All(c => c.Component is not (0 or 1 or 2));
        bool rgb = Enumerable.Range(0, 3).All(c => channels.Any(ch => ch.Component == c));
        bool singlePlane = !grayscale && !yca && channels.Count is 1 or 2;
        if (compression is < 0 or > 9 || !(rgb || grayscale || yca || singlePlane)) return null;
        int width = checked(maxX - minX + 1), height = checked(maxY - minY + 1);
        if (width <= 0 || height <= 0) throw new InvalidDataException("OpenEXRの画像サイズが不正です。");
        for (int i = 0; i < channels.Count; i++)
        {
            var channel = channels[i];
            if (rgb && channel.Component >= 4 || singlePlane && channel.Component != 4)
                channels[i] = channel with { Component = -1 };
        }
        bool subsampled = channels.Any(c => c.XSampling != 1 || c.YSampling != 1);
        if (subsampled && (tiled || channels.Any(c =>
            (c.Component >= 0 && (yca && c.Component >= 5 ? c.XSampling != 2 || c.YSampling != 2 : c.XSampling != 1 || c.YSampling != 1)) ||
            minX % c.XSampling != 0 || minY % c.YSampling != 0 ||
            width % c.XSampling != 0 || height % c.YSampling != 0))) return null;
        if (yca && (!subsampled || channels.Where(c => c.Component >= 5).Any(c => c.XSampling != 2 || c.YSampling != 2))) return null;
        int rowsPerChunk = compression switch { 3 or 5 => 16, 4 or 6 or 7 or 8 => 32, 9 => 256, _ => 1 };
        if (!tiled) { tileWidth=width; tileHeight=rowsPerChunk; }
        if (tileWidth<=0 || tileHeight<=0) throw new InvalidDataException("Invalid OpenEXR tile size");
        int columns=(width-1)/tileWidth+1, tileRows=(height-1)/tileHeight+1;
        int chunks=checked(columns*tileRows);
        long firstTable=chunks;
        if(tiled && levelMode!=0)
        {
            static List<int> Sizes(int size,bool up)
            {
                var result=new List<int>{size};
                while(size>1) { size=size/2+(up ? size%2 : 0); result.Add(size); }
                return result;
            }
            var widths=Sizes(width,roundUp);
            var heights=Sizes(height,roundUp);
            long Tiles(int w,int h)=>(long)((w-1)/tileWidth+1)*((h-1)/tileHeight+1);
            firstTable=0;
            if(levelMode==1)
                for(int i=0;i<Math.Max(widths.Count,heights.Count);i++)
                    firstTable+=Tiles(widths[Math.Min(i,widths.Count-1)],heights[Math.Min(i,heights.Count-1)]);
            else
                foreach(int h in heights) foreach(int w in widths) firstTable+=Tiles(w,h);
        }
        if(multipart && firstPartChunks!=firstTable) throw new InvalidDataException("Invalid OpenEXR first part count");
        long tableBytes=checked((firstTable+otherPartChunks)*8);
        if (tableBytes > stream.Length - stream.Position) throw new EndOfStreamException();
        int table = checked((int)stream.Position);
        int bytesPerPixel = channels.Sum(ch => ch.Size);
        int stride = checked(width * 4);
        var pixels = new byte[checked(stride * height)];
        if (singlePlane || channels.All(ch => ch.Component != 3))
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var scalar = singlePlane && channels.Any(c => c.Component == 4) ? new float[checked(width * height)] : null;
        var chroma = yca ? new YcaImage(width, height, chromaticities) : null;
        var seen = new bool[chunks];
        for (int i = 0; i < chunks; i++)
        {
            token.ThrowIfCancellationRequested();
            long offset = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(table + i * 8));
            if (offset < table + tableBytes || offset > stream.Length - 8) throw new InvalidDataException("OpenEXRのオフセットが不正です。");
            stream.Position = offset;
            if(multipart && reader.ReadInt32()!=0) throw new InvalidDataException("Incorrect OpenEXR part number");
            int left=0, y;
            if (tiled)
            {
                int tx=reader.ReadInt32(), ty=reader.ReadInt32();
                if ((uint)tx >= (uint)columns || (uint)ty >= (uint)tileRows || reader.ReadInt32()!=0 || reader.ReadInt32()!=0)
                    throw new InvalidDataException("Invalid OpenEXR tile coordinates");
                left=tx*tileWidth; y=ty*tileHeight;
            }
            else y=checked(reader.ReadInt32()-minY);
            int packed=reader.ReadInt32();
            int index=y/tileHeight*columns+left/tileWidth;
            if ((uint)y >= (uint)height || y%tileHeight!=0 || seen[index] || packed<0 || packed>stream.Length-stream.Position)
                throw new InvalidDataException("Invalid OpenEXR chunk");
            seen[index]=true;
            int rows=Math.Min(tileHeight,height-y), samples=Math.Min(tileWidth,width-left);
            var layout = subsampled ? new SampledChunk(channels, samples, rows, minY + y) : null;
            int expected = layout?.Length ?? checked(rows * samples * bytesPerPixel);
            int position = checked((int)stream.Position);
            ReadOnlySpan<byte> scan;
            try { scan = packed == expected ? data.AsSpan(position, packed) :
                compression >= 4 ? ReconstructChunk(data,position,packed,samples,rows,channels,compression,layout,token) :
                Expand(data, position, packed, expected, compression); }
            catch (NotSupportedException) when (compression is 8 or 9) { return null; }
            for (int row = y; row < y + rows; row++)
            {
                foreach (var ch in channels)
                {
                    if (subsampled && (minY + row) % ch.YSampling != 0) continue;
                    if (chroma != null && ch.Component >= 4)
                        chroma.Read(ch, row, scan);
                    else if (singlePlane ? scalar != null && ch.Component == 4 :
                        ch.Component is >= 0 and <= 3 || grayscale && ch.Component == 4)
                    {
                        int dst = row * stride + left*4 + (ch.Component==4 ? 0 : ch.Component);
                        for (int x = 0; x < samples; x++, dst += 4)
                        {
                            var value = scan[(x * ch.Size)..];
                            float sample = ch.Type switch
                            {
                                0 => BinaryPrimitives.ReadUInt32LittleEndian(value),
                                1 => (float)BinaryPrimitives.ReadHalfLittleEndian(value),
                                _ => BinaryPrimitives.ReadSingleLittleEndian(value)
                            };
                            if (scalar != null)
                            {
                                scalar[dst / 4] = sample;
                                continue;
                            }
                            pixels[dst] = (byte)Math.Clamp(Math.Round(sample * 255), 0, 255);
                            if (ch.Component==4) pixels[dst+1]=pixels[dst+2]=pixels[dst];
                        }
                    }
                    scan = scan[(samples / ch.XSampling * ch.Size)..];
                }
            }
        }
        if (scalar != null) WriteScalarPreview(scalar, pixels, token);
        chroma?.WriteRgb(pixels, token);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bitmap.Freeze();
        return bitmap;
    }

    private static void WriteScalarPreview(float[] values, byte[] pixels, CancellationToken token)
    {
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        for (int i = 0; i < values.Length; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            if (!float.IsFinite(values[i])) continue;
            min = Math.Min(min, values[i]);
            max = Math.Max(max, values[i]);
        }
        for (int i = 0; i < values.Length; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            double value = values[i];
            if (max > min) value = (value - min) * 255 / (max - min);
            byte gray = (byte)Math.Clamp(Math.Floor(value + 0.5), 0, 255);
            pixels[4 * i] = pixels[4 * i + 1] = pixels[4 * i + 2] = gray;
        }
    }

    private static string Name(BinaryReader reader, long end)
    {
        Span<byte> name = stackalloc byte[255];
        for (int i = 0; i <= name.Length && reader.BaseStream.Position < end; i++)
        {
            byte b = reader.ReadByte();
            if (b == 0) return Encoding.UTF8.GetString(name[..i]);
            if (i < name.Length) name[i] = b;
        }
        throw new InvalidDataException("OpenEXRの属性名が不正です。");
    }

    private static byte[] Expand(byte[] data, int position, int packed, int expected, int compression)
    {
        if (packed > expected || compression == 0) throw new InvalidDataException("OpenEXRの圧縮サイズが不正です。");
        var decoded = new byte[expected];
        if (compression == 1)
        {
            var input = data.AsSpan(position, packed);
            int dst = 0;
            while (!input.IsEmpty)
            {
                int code = (sbyte)input[0];
                int count = code < 0 ? -code : code + 1;
                int source = code < 0 ? count : 1;
                if (count > expected - dst || source >= input.Length) throw new InvalidDataException("OpenEXRのRLEが不正です。");
                if (code < 0) input.Slice(1, count).CopyTo(decoded.AsSpan(dst));
                else decoded.AsSpan(dst, count).Fill(input[1]);
                dst += count;
                input = input[(source + 1)..];
            }
            if (dst != expected) throw new EndOfStreamException();
        }
        else
        {
            using var source = new MemoryStream(data, position, packed, false);
            using var zip = new ZLibStream(source, CompressionMode.Decompress);
            zip.ReadExactly(decoded);
            if (zip.ReadByte() >= 0) throw new InvalidDataException("OpenEXRの展開サイズが不正です。");
        }
        for (int i = 1; i < decoded.Length; i++) decoded[i] = (byte)(decoded[i - 1] + decoded[i] - 128);
        var scan = new byte[expected];
        int second = (expected + 1) / 2;
        for (int i = 0; i < expected; i++) scan[i] = decoded[(i >> 1) + ((i & 1) == 0 ? 0 : second)];
        return scan;
    }
}

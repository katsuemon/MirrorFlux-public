using System.IO;
using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal sealed partial class TiffReader(byte[] file, bool little)
{
    private readonly record struct Field(int Type, int Count, int Position);
    private readonly Dictionary<int, Field> fields = [];
    private int width, height, samples, depth, format, photo, compression, predictor;
    private bool separate, reversed;
    private uint[] pixels = [], palette = [];
    private byte[]? inkAlpha;
    private double[]? doubleGray;

    public static BitmapSource? TryDecode(byte[] bytes)
    {
        if (bytes.Length < 8) return null;
        bool little = bytes[0] == 'I' && bytes[1] == 'I';
        if (!little && (bytes[0] != 'M' || bytes[1] != 'M')) return null;
        if (bytes.Length >= 12 && little && bytes.AsSpan(8,4).SequenceEqual((ReadOnlySpan<byte>)[67,82,2,0])) return null;
        var reader = new TiffReader(bytes, little);
        return reader.ReadDirectory() ? reader.ReadImage() : null;
    }

    private ushort U16(ReadOnlySpan<byte> data) => little ? ReadUInt16LittleEndian(data) : ReadUInt16BigEndian(data);
    private uint U32(ReadOnlySpan<byte> data) => little ? ReadUInt32LittleEndian(data) : ReadUInt32BigEndian(data);
    private ulong U64(ReadOnlySpan<byte> data) => little ? ReadUInt64LittleEndian(data) : ReadUInt64BigEndian(data);

    private bool ReadDirectory()
    {
        int version = U16(file.AsSpan(2));
        bool big = version == 43;
        if (version != 42 && !big || big && (file.Length < 16 || U16(file.AsSpan(4)) != 8 || U16(file.AsSpan(6)) != 0))
            return false;
        int pos = checked((int)(big ? U64(file.AsSpan(8)) : U32(file.AsSpan(4))));
        int countBytes = big ? 8 : 2, entryBytes = big ? 20 : 12;
        if (pos < (big ? 16 : 8) || pos > file.Length - countBytes) return false;
        int count = checked((int)(big ? U64(file.AsSpan(pos)) : U16(file.AsSpan(pos))));
        pos += countBytes;
        if (count > (file.Length - pos) / entryBytes) return false;
        for (int i = 0; i < count; i++, pos += entryBytes)
        {
            var entry = file.AsSpan(pos, entryBytes);
            int tag = U16(entry), type = U16(entry[2..]);
            if (tag == 50706) return false;
            if (tag is not (256 or 257 or 258 or 259 or 262 or 266 or 273 or 274 or 277 or 278 or 279 or 284 or
                292 or 293 or 317 or 318 or 320 or 322 or 323 or 324 or 325 or 332 or 339 or 347 or 512 or 513 or 514 or 515 or 519 or 520 or 521 or 529 or 530 or 532)) continue;
            int size = type switch { 1 or 7 => 1, 3 => 2, 4 => 4, 5 or 16 => 8, _ => 0 };
            if (size == 0) return false;
            int n = checked((int)(big ? U64(entry[4..]) : U32(entry[4..])));
            int at = big ? 12 : 8;
            int storage = checked(n * size);
            int start = storage <= (big ? 8 : 4) ? pos+at : checked((int)(big ? U64(entry[at..]) : U32(entry[at..])));
            if (start > file.Length - storage || n == 0 || !fields.TryAdd(tag, new(type, n, start))) return false;
        }
        return true;
    }

    private ulong Value(Field f, int i) => f.Type switch
    {
        1 or 7 => file[f.Position + i],
        3 => U16(file.AsSpan(f.Position + 2*i)),
        4 => U32(file.AsSpan(f.Position + 4*i)),
        _ => U64(file.AsSpan(f.Position + 8*i))
    };

    private int Scalar(int tag, int fallback) => fields.TryGetValue(tag, out var f)
        ? checked((int)Value(f, 0)) : fallback;

    private int Uniform(int tag, int fallback)
    {
        if (!fields.TryGetValue(tag, out var f)) return fallback;
        if (f.Count != 1 && f.Count != samples) return -1;
        int first = checked((int)Value(f,0));
        for (int i = 1; i < f.Count; i++) if (Value(f,i) != (ulong)first) return -1;
        return first;
    }

    private BitmapSource? ReadImage()
    {
        width = Scalar(256,0); height = Scalar(257,0); samples = Scalar(277,1);
        depth = Uniform(258,1); format = Uniform(339,1);
        photo = Scalar(262,-1); compression = Scalar(259,1); predictor = Scalar(317,1);
        int planes = Scalar(284,1), fill = Scalar(266,1);
        if (width < 1 || height < 1 || (long)width*height > Array.MaxLength/4 ||
            samples is < 1 or > ushort.MaxValue || planes is not (1 or 2) || fill is not (1 or 2)) return null;
        separate = planes == 2; reversed = fill == 2;
        if (format == 4 && depth is 1 or 2 or 4 or 8) format = 1;
        bool supported = photo switch
        {
            0 or 1 when format == 4 => depth is 16 or 32,
            2 when format == 4 => samples >= 3 && depth is 16 or 32,
            0 or 1 => samples == 1 && format == 1 && depth is 1 or 2 or 4 or 8 or 16 or 32 ||
                samples >= 2 && depth == 8 && format == 1 || samples == 2 && depth == 16 && format == 1 || samples is 1 or 2 && format == 3 && depth == 32 ||
                samples == 1 && (format == 2 && depth is 8 or 16 or 32 || format == 3 && depth == 64),
            2 => samples >= 3 && depth == 8 && format == 1 ||
                samples is 3 or 4 && (format == 1 && depth == 16 || format == 3 && depth is 16 or 32),
            8 => samples == 3 && format == 1 && depth == 8 && !separate,
            6 => samples == 3 && format == 1 && depth == 8 && (!separate || compression is 6 or 7),
            3 => format == 1 && (depth == 8 || samples == 1 && depth is 1 or 2 or 4),
            5 => samples >= 4 && format == 1 && depth == 8 && Scalar(332,1) == 1,
            _ => false
        };
        bool logImage = photo is 32844 or 32845;
        if (logImage)
        {
            if (!SupportsLogImage()) return null;
        }
        else if (!supported || compression is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 32766 or 32771 or 32773 or 32809 or 32909 or 32946) ||
            !(predictor == 1 || predictor == 2 && format is 1 or 2 or 4 && depth >= 8 ||
              predictor == 3 && format == 3)) return null;
        if (compression == 32909 && !(format == 1 && depth is 8 or 16 || format == 3 && depth == 32)) return null;
        if (compression == 32766 && depth != 2 || compression == 32809 && depth != 4) return null;
        if (compression is 2 or 3 or 4 or 32771 && !(samples == 1 && depth == 1 && photo is 0 or 1 && predictor == 1)) return null;
        if (photo == 3 && !ReadPalette()) return null;
        if (photo == 8 && !ConfigureLabWhite()) return null;

        if (compression is 6 or 7 && (format != 1 || depth != 8 || predictor != 1 || reversed)) return null;
        bool tiled = fields.ContainsKey(324);
        int blockWidth = tiled ? Scalar(322,0) : width;
        int blockHeight = tiled ? Scalar(323,0) : height;
        if (!tiled && fields.TryGetValue(278, out var rows))
            blockHeight = (int)Math.Min((ulong)height, Value(rows,0));
        if (blockWidth <= 0 || blockHeight <= 0) return null;
        if (photo == 6 && (!ConfigureYcbcr(tiled,blockWidth) || compression == 32909 && (horizontal != 1 || vertical != 1))) return null;
        if (compression == 6) return ReadOldJpeg(tiled, blockWidth, blockHeight);
        int columns = (width-1)/blockWidth+1, bands = (height-1)/blockHeight+1;
        int blocks = checked(columns*bands*(separate ? samples : 1));
        var directory = GetBlocks(tiled, blocks);
        if (directory == null) return null;
        if (compression == 32909 && !ReadPixarOrder(directory, columns, bands, blockWidth, blockHeight, tiled)) return null;
        pixels = new uint[width*height];
        if (depth == 64) doubleGray = new double[pixels.Length];
        if (photo == 5 && samples >= 5) inkAlpha = new byte[pixels.Length];
        int channels = separate ? 1 : samples;
        int stride = checked((int)(((long)blockWidth*channels*depth+7)/8));
        byte[] buffer = [], floatRow = predictor == 3 ? new byte[stride] : [];
        for (int i = 0; i < blocks; i++)
        {
            int x = i%columns*blockWidth, y = i/columns%bands*blockHeight;
            int plane = i/(columns*bands), rowCount = tiled ? blockHeight : Math.Min(blockHeight,height-y);
            int expected = logImage || compression == 7 ? 0 : photo == 6
                ? checked(((blockWidth-1)/horizontal+1)*((rowCount-1)/vertical+1)*(horizontal*vertical+2))
                : checked(rowCount*stride);
            if (!directory.TryGet(i, out int offset, out int size, compression == 1 ? expected : 1)) return null;
            if (logImage)
            {
                if (!ReadLogBlock(file.AsSpan(offset, size), x, y, blockWidth, rowCount)) return null;
                continue;
            }
            if (compression == 7)
            {
                if (!ReadJpeg(file.AsSpan(offset,size),x,y,blockWidth,rowCount,plane)) return null;
                continue;
            }
            Span<byte> decoded;
            if (compression == 1 && !reversed && predictor == 1) decoded = file.AsSpan(offset,expected);
            else
            {
                if (buffer.Length < expected) buffer = new byte[expected];
                decoded = buffer.AsSpan(0,expected);
                if (!Expand(offset, size, decoded, blockWidth, rowCount)) return null;
            }
            if (photo == 6)
            {
                StoreYcbcr(decoded,x,y,blockWidth,rowCount);
                continue;
            }
            int visible = Math.Min(blockWidth,width-x);
            for (int row = 0; row < Math.Min(rowCount,height-y); row++)
            {
                var line = decoded.Slice(row*stride,stride);
                UndoPrediction(line,channels,floatRow);
                StoreRow(line,(y+row)*width+x,visible,plane);
            }
        }
        FinishPixels();
        return PackedRaster.Freeze(width,height,pixels);
    }

    private bool ReadJpeg(ReadOnlySpan<byte> data, int x, int y, int columns, int rows, int plane)
    {
        if (!data.StartsWith((ReadOnlySpan<byte>)[255,216])) return false;
        if (fields.TryGetValue(347,out var field))
        {
            if (field.Type is not (1 or 7)) return false;
            var tables = file.AsSpan(field.Position,field.Count);
            if (!tables.StartsWith((ReadOnlySpan<byte>)[255,216]) || !tables.EndsWith((ReadOnlySpan<byte>)[255,217])) return false;
            byte[] joined = new byte[checked(data.Length+tables.Length-4)];
            tables[..^2].CopyTo(joined);
            data[2..].CopyTo(joined.AsSpan(tables.Length-2));
            data = joined;
        }
        int visible = Math.Min(width-x,columns), lines = Math.Min(height-y,rows);
        bool direct = !separate && (photo is 0 or 1 && samples == 1 || photo == 2 && samples == 3 || photo == 6);
        if (!direct) return ReadJpegSamples(data, x, y, visible, lines, plane);
        var image = JpegReader.DecodeTiff(data,photo == 2);
        if (image == null || image.PixelWidth < visible || image.PixelHeight < lines) return false;
        var source = new System.Windows.Int32Rect(0,0,visible,lines);
        image.CopyPixels(source,pixels,width*4,y*width+x);
        if (photo == 0)
            for (int row = 0; row < lines; row++)
            for (int col = 0; col < visible; col++) pixels[(y+row)*width+x+col] ^= 0x00ffffff;
        return true;
    }

    private bool ReadJpegSamples(ReadOnlySpan<byte> data, int x, int y, int visible, int lines, int plane)
    {
        bool singlePlane = separate && plane >= 0;
        var decoded = JpegReader.DecodeTiffSamples(data, singlePlane ? 1 : samples);
        bool chroma = photo == 6 && plane > 0;
        int dx = chroma ? horizontal : 1, dy = chroma ? vertical : 1;
        if (decoded == null || decoded.Width < (visible - 1) / dx + 1 || decoded.Height < (lines - 1) / dy + 1)
            return false;

        if (separate && plane < 0)
        {
            for (int c = 0; c < decoded.Channels.Length; c++)
            {
                var channel = decoded.Channels[c];
                for (int row = 0; row < lines; row++)
                    StoreRow(channel.Samples.AsSpan(row * channel.Stride, visible), (y + row) * width + x, visible, c);
            }
            return true;
        }
        if (decoded.Channels.Length > 1)
        {
            var interleaved = new byte[checked(visible * samples)];
            for (int row = 0; row < lines; row++)
            {
                for (int c = 0; c < samples; c++)
                {
                    var channel = decoded.Channels[c];
                    var values = channel.Samples.AsSpan(row * channel.Stride, visible);
                    for (int col = 0; col < visible; col++) interleaved[col * samples + c] = values[col];
                }
                StoreRow(interleaved, (y + row) * width + x, visible, plane);
            }
            return true;
        }

        var first = decoded.Channels[0];
        for (int row = 0; row < lines; row++)
        {
            var values = first.Samples.AsSpan(row / dy * first.Stride);
            int start = (y + row) * width + x;
            if (dx == 1) StoreRow(values, start, visible, plane);
            else
            {
                int shift = plane == 1 ? 8 : 0;
                for (int col = 0; col < visible; col++) pixels[start + col] |= (uint)values[col / dx] << shift;
            }
        }
        return true;
    }

    private bool ReadPalette()
    {
        int n = 1 << depth;
        if (!fields.TryGetValue(320,out var map) || map.Type != 3 || map.Count != 3*n) return false;
        palette = new uint[n];
        bool eightBit = true;
        for (int i = 0; i < map.Count && eightBit; i++) eightBit = Value(map,i) < 256;
        for (int i = 0; i < n; i++)
        {
            uint Entry(int k) => (uint)Value(map,k) / (eightBit ? 1u : 257u);
            palette[i] = 0xff000000u | Entry(i)<<16 | Entry(i+n)<<8 | Entry(i+2*n);
        }
        return true;
    }
}

using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static partial class HeifProfile
{
    private readonly record struct Extent(long Offset,long Length);

    internal static BitmapSource? TryReadPixels(Stream input, CancellationToken token)
    {
        if(!input.CanSeek || input.Position!=0) return null;
        try { return ReadPrimary(input, token); }
        catch (InvalidDataException) { return null; }
        catch (EndOfStreamException) { return null; }
        catch (OverflowException) { return null; }
    }

    private static BitmapSource? ReadPrimary(Stream input, CancellationToken token)
    {
        foreach(var meta in Boxes(input,0,input.Length))
        {
            if(meta.Type!="meta") continue;
            input.Position=meta.Start;
            if(Number(input,4,meta.End)!=0) return null;
            var children=Boxes(input,meta.Start+4,meta.End).ToList();
            Box? Find(string name)
            {
                foreach(var b in children) if(b.Type==name) return b;
                return null;
            }
            if(Find("pitm") is not {} primary || Find("iprp") is not {} props ||
               Find("iinf") is not {} info || Find("iloc") is not {} loc) return null;
            input.Position=primary.Start;
            uint version=Number(input,4,primary.End)>>24;
            if(version>1) return null;
            uint id=Number(input,version==0 ? 2 : 4,primary.End);
            var types = ReadItemTypes(input, info, token);
            if (types == null || !types.TryGetValue(id, out uint primaryType) || primaryType == Av1Type) return null;
            var links = ReadImageReferences(input, Find("iref"), token);
            if (links == null) return null;
            if (types[id] == GridType && (links.GetValueOrDefault(id)?.Tiles is not {} tiles ||
                tiles.Any(tile => !types.TryGetValue(tile, out uint type) || type == GridType))) return null;
            var needed = new HashSet<uint>();
            var pending = new Stack<uint>();
            pending.Push(id);
            while (pending.TryPop(out uint item))
            {
                token.ThrowIfCancellationRequested();
                if (!needed.Add(item) || links.GetValueOrDefault(item) is not {} related) continue;
                if (related.Tiles != null) foreach (uint child in related.Tiles) pending.Push(child);
                if (related.Auxiliaries != null) foreach (uint aux in related.Auxiliaries) pending.Push(aux);
            }
            var index = ReadPropertyIndex(input, props, needed, token);
            var locations = ReadLocations(input, loc, Find("idat"), needed, token);
            if (index == null || locations == null) return null;
            if (input.Length > Array.MaxLength) return null;
            int wholeLength = (int)input.Length;
            var whole = new Lazy<byte[]>(() => input is MemoryStream memory && memory.TryGetBuffer(out var segment) && segment.Offset == 0
                ? segment.Array! : ReadItemData(input, [new(0, wholeLength)], wholeLength, token));

            Raster? DecodeItem(Stream input, uint item, bool auxiliary, bool tile, Func<int, int, (int, int)>? visible)
            {
                token.ThrowIfCancellationRequested();
                if (!types.TryGetValue(item, out uint type) || !locations.TryGetValue(item, out var ranges) ||
                    index.For(item) is not {} properties) return null;
                var related = links.GetValueOrDefault(item);
                bool grid = type == GridType;
                if (related?.Unsupported == true || grid != (related?.Tiles != null) || tile && grid) return null;
                var raster = ReadRaster(input, properties, ranges, auxiliary, type, related?.Tiles,
                    (tileId, part) => DecodeItem(new MemoryStream(whole.Value, 0, wholeLength, false), tileId, auxiliary, true, part), visible, token);
                if (raster == null) return null;
                uint? alphaId = null;
                if (related?.Auxiliaries is {} auxiliaries)
                {
                    if (auxiliary) return null;
                    foreach (uint auxId in auxiliaries)
                    {
                        if (index.For(auxId) is not {} auxProperties) return null;
                        switch (AuxiliaryType(input, auxProperties))
                        {
                            case Auxiliary.Depth: continue;
                            case Auxiliary.Alpha:
                                if (alphaId.HasValue) return null;
                                alphaId = auxId;
                                var alpha = DecodeItem(input, auxId, true, tile, visible);
                                if (alpha == null) return null;
                                ApplyAlpha(raster, alpha, related.PremultipliedBy == auxId, token);
                                break;
                            default: return null;
                        }
                    }
                }
                return related?.PremultipliedBy is {} prem && prem != alphaId ? null : raster;
            }
            var master = DecodeItem(input, id, false, false, null);
            if (master == null) return null;
            var image = BitmapSource.Create(master.Width, master.Height, 96, 96, PixelFormats.Bgra32,
                null, master.Pixels, checked(master.Width * 4));
            if (master.Icc != null) image = ImageDecoder.ApplyColorProfile(image, master.Icc);
            image.Freeze();
            return image;
        }
        return null;
    }

    private sealed record Raster(int Width, int Height, byte[] Pixels, byte[]? Icc);

    private static Raster? ReadRaster(Stream input, List<Box> assigned, List<Extent> ranges, bool auxiliary, uint itemType,
        List<uint>? tiles, Func<uint, Func<int, int, (int, int)>, Raster?> decodeTile, Func<int, int, (int, int)>? visible,
        CancellationToken token)
    {
        int width=0,height=0; uint format=0;
        Box? config=null, definitions=null, j2kHeader=null;
        var av1Properties = new List<Box>();
        int[]? clap=null;
        var orientation = new Orientation();
        byte[]? icc=null;
        foreach(var prop in assigned)
        {
            input.Position=prop.Start;
            switch(prop.Type)
            {
                case "ispe":
                    if(Number(input,4,prop.End)!=0) return null;
                    width=checked((int)Number(input,4,prop.End));height=checked((int)Number(input,4,prop.End));
                    break;
                case "av1C" when itemType == Av1Type:
                    if (av1Properties.Any(p => p.Type == "av1C")) return null;
                    av1Properties.Add(prop);
                    break;
                case "clap":
                    if (clap != null || prop.End - prop.Start != 32) return null;
                    clap = new int[8];
                    for (int i = 0; i < 8; i++) clap[i] = unchecked((int)Number(input, 4, prop.End));
                    break;
                case "j2kH" when itemType == Jpeg2000Type:
                    if (j2kHeader != null) return null;
                    j2kHeader = prop;
                    break;
                case "uncC" when itemType == UncompressedType:
                    if (config != null) return null;
                    config = prop;
                    uint configVersion = Number(input, 4, prop.End);
                    if (configVersion == 0x1000000 && prop.End - prop.Start == 8)
                        format = Number(input, 4, prop.End);
                    else if (configVersion != 0) return null;
                    break;
                case "cmpd" when itemType == UncompressedType:
                    if (definitions != null) return null;
                    definitions = prop;
                    break;
                case "colr":
                    uint color=Number(input,4,prop.End);
                    if(color is 0x70726f66 or 0x72494343)
                    {
                        long n=prop.End-input.Position;
                        if(n<=0 || n>EmbeddedColorProfile.MaxBytes) return null;
                        icc=new byte[(int)n];input.ReadExactly(icc);
                    }
                    else if(color==0x6e636c78 && itemType==Av1Type) av1Properties.Add(prop);
                    else if(color==0x6e636c78)
                    {
                        if(Number(input,2,prop.End)!=1 || Number(input,2,prop.End)!=13 || Number(input,2,prop.End)!=0) return null;
                    }
                    else return null;
                    break;
                case "pasp":
                    if (prop.End - prop.Start != 8) return null;
                    uint horizontal = Number(input, 4, prop.End);
                    if (horizontal == 0 || horizontal != Number(input, 4, prop.End)) return null;
                    break;
                case "irot":
                case "imir":
                    if (prop.End - prop.Start != 1 || !orientation.Append(prop.Type, Number(input, 1, prop.End))) return null;
                    break;
                case "pixi":
                    if (itemType == Av1Type) av1Properties.Add(prop);
                    break;
                case "auxC" when auxiliary: break;
                default: return null;
            }
        }
        if (width <= 0 || height <= 0 || (long)width * height > Array.MaxLength / 4) return null;
        byte[]? bgra;
        if (tiles != null)
        {
            if (config != null || definitions != null) return null;
            bgra = ReadGrid(input, ranges, width, height, tiles, decodeTile, token, out var tileProfile);
            if (!assigned.Any(p => p.Type == "colr")) icc = tileProfile;
        }
        else if (itemType == Jpeg2000Type)
        {
            if (j2kHeader is not {} header || header.End - header.Start > 16 * 1024 * 1024 ||
                icc != null && (icc.Length < 20 || !icc.AsSpan(16, 4).SequenceEqual("RGB "u8))) return null;
            input.Position = header.Start;
            var properties = new byte[(int)(header.End - header.Start)];
            input.ReadExactly(properties);
            long size = ranges.Sum(range => range.Length);
            if (size < 8 || size > Array.MaxLength) return null;
            var bytes = ReadItemData(input, ranges, (int)size, token);
            bgra = Jpeg2000Reader.DecodeHeifItem(bytes, properties, width, height, token);
        }
        else if (itemType == Av1Type)
        {
            if (!av1Properties.Any(p => p.Type == "av1C")) return null;
            long size = ranges.Sum(range => range.Length);
            if (size <= 0 || size > Array.MaxLength) return null;
            var bytes = ReadItemData(input, ranges, (int)size, token);
            bgra = DecodeAv1Item(input, av1Properties, bytes, width, height, token);
        }
        else
        {
            if (config == null) return null;
            bgra = ReadSamples(input, ranges, width, height, config.Value, definitions, format, token);
        }
        if (bgra == null) return null;
        if (clap != null && (bgra = Crop(bgra, ref width, ref height, clap)) == null) return null;
        bgra = orientation.Apply(bgra, ref width, ref height, token);
        return new(width, height, bgra, icc);
    }

    private static byte[]? ReadSamples(Stream input, List<Extent> ranges, int width, int height,
        Box config, Box? definitions, uint format, CancellationToken token)
    {
        PixelLayout? layout = null;
        if (format == 0 && definitions is {} cmpd)
            layout = ReadLayout(input, config, cmpd);
        if (layout == null && format is not (0x72676233 or 0x72676261 or 0x61626772)) return null;
        int bytesPerPixel=format==0x72676233 ? 3 : 4;
        int count=checked(width*height);
        long size = ranges.Sum(r => r.Length);
        if (size <= 0 || size > Array.MaxLength || layout == null && size != (long)count * bytesPerPixel) return null;
        if (layout != null && size * 8 < (long)count * layout.Components.Sum(c => c.Bits)) return null;
        var samples = ReadItemData(input, ranges, (int)size, token);
        var bgra=new byte[checked(count*4)];
        if (layout != null)
        {
            if (!Unpack(samples, bgra, width, height, layout, token)) return null;
        }
        else for(int i=0;i<count;i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            int p=i*bytesPerPixel,d=i*4;
            if(format==0x61626772)
            {
                bgra[d]=samples[p+1];bgra[d+1]=samples[p+2];bgra[d+2]=samples[p+3];bgra[d+3]=samples[p];
            }
            else
            {
                bgra[d]=samples[p+2];bgra[d+1]=samples[p+1];bgra[d+2]=samples[p];
                bgra[d+3]=bytesPerPixel==3 ? (byte)255 : samples[p+3];
            }
        }
        return bgra;
    }

    private static byte[] ReadItemData(Stream input, List<Extent> ranges, int size, CancellationToken token)
    {
        var samples=new byte[size];
        int dest=0;
        foreach(var range in ranges)
        {
            input.Position=range.Offset;
            int remaining=checked((int)range.Length);
            while(remaining>0)
            {
                token.ThrowIfCancellationRequested();
                int bytes=Math.Min(remaining,65536);
                input.ReadExactly(samples.AsSpan(dest,bytes));
                dest+=bytes;remaining-=bytes;
            }
        }
        return samples;
    }

    private sealed class Orientation
    {
        private int xx = 1, xy, yx, yy = 1;

        public bool Identity => xx == 1 && yy == 1;

        public bool Append(string type, uint value)
        {
            if (type == "irot")
            {
                if (value > 3) return false;
                for (int i = 0; i < value; i++)
                    (xx, xy, yx, yy) = (xy, -xx, yy, -yx);
            }
            else if (value == 0) (xy, yy) = (-xy, -yy);
            else if (value == 1) (xx, yx) = (-xx, -yx);
            else return false;
            return true;
        }

        public byte[] Apply(byte[] pixels, ref int width, ref int height, CancellationToken token)
        {
            if (xx == 1 && yy == 1) return pixels;
            int firstX = xx < 0 || xy < 0 ? width - 1 : 0;
            int firstY = yx < 0 || yy < 0 ? height - 1 : 0;
            int first = firstY * width + firstX;
            int across = xx + yx * width, down = xy + yy * width;
            if (xx == 0) (width, height) = (height, width);
            byte[] result = new byte[pixels.Length];
            var source = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
            var dest = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(result.AsSpan());
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                int p = first + y * down;
                var row = dest.Slice(y * width, width);
                for (int x = 0; x < width; x++, p += across) row[x] = source[p];
            }
            return result;
        }
    }

    private const uint Jpeg2000Type = 0x6a326b31;
    private const uint GridType = 0x67726964;
    private const uint UncompressedType = 0x756e6369;
    private const uint Av1Type = 0x61763031;

    private static byte[]? Crop(byte[] pixels, ref int width, ref int height, int[] clap)
    {
        if (clap[1] <= 0 || clap[3] <= 0 || clap[5] <= 0 || clap[7] <= 0) return null;
        double cropWidth = (double)clap[0] / clap[1], cropHeight = (double)clap[2] / clap[3];
        double centerX = (width - 1) / 2.0 + (double)clap[4] / clap[5];
        double centerY = (height - 1) / 2.0 + (double)clap[6] / clap[7];
        int left = (int)Math.Round(centerX - (cropWidth - 1) / 2), top = (int)Math.Round(centerY - (cropHeight - 1) / 2);
        int w = (int)Math.Round(cropWidth), h = (int)Math.Round(cropHeight);
        if (w <= 0 || h <= 0 || left < 0 || top < 0 || w > width - left || h > height - top) return null;
        if (w == width && h == height) return pixels;
        var result = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            pixels.AsSpan(((top + y) * width + left) * 4, w * 4).CopyTo(result.AsSpan(y * w * 4));
        width = w;
        height = h;
        return result;
    }

    private static Dictionary<uint, uint>? ReadItemTypes(Stream input, Box info, CancellationToken token)
    {
        Dictionary<uint, uint> types = [];
        input.Position = info.Start;
        uint version = Number(input, 4, info.End) >> 24;
        if (version > 1) return null;
        Number(input, version == 0 ? 2 : 4, info.End);
        foreach (var item in Boxes(input, input.Position, info.End))
        {
            token.ThrowIfCancellationRequested();
            if (item.Type != "infe") continue;
            input.Position = item.Start;
            uint v = Number(input, 4, item.End) >> 24;
            if (v is not (2 or 3)) continue;
            uint id = Number(input, v == 2 ? 2 : 4, item.End);
            if (Number(input, 2, item.End) != 0) continue;
            uint type = Number(input, 4, item.End);
            if ((type is GridType or UncompressedType or Jpeg2000Type or Av1Type) && !types.TryAdd(id, type)) return null;
        }
        return types;
    }

    private static Dictionary<uint, List<Extent>>? ReadLocations(Stream input, Box box, Box? idat,
        HashSet<uint> needed, CancellationToken token)
    {
        input.Position=box.Start;
        uint version=Number(input,4,box.End)>>24;
        if(version>2) return null;
        int sizes=(int)Number(input,2,box.End), offsetBytes=sizes>>12, lengthBytes=(sizes>>8)&15;
        int baseBytes=(sizes>>4)&15,indexBytes=version==0 ? 0 : sizes&15;
        if(offsetBytes>8 || lengthBytes>8 || baseBytes>8 || indexBytes>8) return null;
        long Field(int n)
        {
            ulong v=0;
            for(int i=0;i<n;i++) v=v<<8|Number(input,1,box.End);
            return checked((long)v);
        }
        Dictionary<uint, List<Extent>> locations = [];
        int idBytes=version==2 ? 4 : 2;
        uint count=Number(input,idBytes,box.End);
        for(uint i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            uint id=Number(input,idBytes,box.End);
            int method=version==0 ? 0 : (int)(Number(input,2,box.End)&15);
            uint reference=Number(input,2,box.End);
            long basis=Field(baseBytes);
            int n=(int)Number(input,2,box.End);
            if (!needed.Contains(id) || reference != 0 || method > 1 || method == 1 && idat == null)
            {
                long skip=(long)n*(offsetBytes+lengthBytes+indexBytes);
                if(skip>box.End-input.Position) throw new EndOfStreamException();
                input.Position+=skip;continue;
            }
            long start=method==0 ? 0 : idat!.Value.Start, end=method==0 ? input.Length : idat!.Value.End;
            var extents=new List<Extent>(n);
            for(int j=0;j<n;j++)
            {
                Field(indexBytes);
                long at=checked(start+basis+Field(offsetBytes)), length=Field(lengthBytes);
                if(at>end || length>end-at) throw new EndOfStreamException();
                extents.Add(new(at,length==0 ? end-at : length));
            }
            if (!locations.TryAdd(id, extents)) return null;
        }
        return locations;
    }
}

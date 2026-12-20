using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static partial class Jpeg2000Reader
{
    private static int U16(ReadOnlySpan<byte> b)=>BinaryPrimitives.ReadUInt16BigEndian(b);
    private static int I32(ReadOnlySpan<byte> b)=>BinaryPrimitives.ReadInt32BigEndian(b);
    private static int RoundedCoefficient(float value) => (int)Math.Clamp((double)MathF.Round(value), int.MinValue, int.MaxValue);
    private static int HalfRange(int maximum) => (maximum >> 1) + 1;
    private static int Ceil(int n,int d)=>n/d+(n%d==0 ? 0 : 1);

    private static int Ceil(int n, long d) => (int)((n + d - 1) / d);

    private static bool IsPartOneProfile(int id)
    {
        if (id <= 7) return true;
        int family = id >> 8, level = id & 15, sublevel = (id >> 4) & 15;
        return level <= 11 && (family is >= 1 and <= 3 && sublevel == 0 ||
            family is >= 4 and <= 9 && sublevel <= 9);
    }

    private static bool TryBoxSize(ReadOnlySpan<byte> source, out int header, out int length)
    {
        header = 8;
        length = 0;
        if (source.Length < header) return false;
        ulong size = BinaryPrimitives.ReadUInt32BigEndian(source);
        if (size == 1)
        {
            header = 16;
            if (source.Length < header) return false;
            size = BinaryPrimitives.ReadUInt64BigEndian(source[8..]);
        }
        else if (size == 0) size = (uint)source.Length;
        if (size < (uint)header || size > (uint)source.Length) return false;
        length = (int)size;
        return true;
    }

    internal static BitmapSource? TryDecode(byte[] input,CancellationToken token)
    {
        ReadOnlySpan<byte> src=input;
        var layout = new ChannelLayout();
        if(src.Length<4) return null;
        if(U16(src)!=0xff4f)
        {
            if(src.Length<12 || !src.Slice(4,4).SequenceEqual("jP  "u8)) return null;
            ReadOnlySpan<byte> code=default;
            while(!src.IsEmpty)
            {
                if (!TryBoxSize(src, out int header, out int size)) return null;
                var tag=src.Slice(4,4); var body=src[header..size];
                if (tag.SequenceEqual("jp2c"u8))
                {
                    code = body;
                    break;
                }
                if(tag.SequenceEqual("jp2h"u8))
                {
                    while(!body.IsEmpty)
                    {
                        if (!TryBoxSize(body, out int childHeader, out int len)) return null;
                        var kind=body.Slice(4,4);
                        if (!layout.ReadBox(kind, body[childHeader..len])) return null;
                        body=body[len..];
                    }
                }
                src=src[size..];
            }
            src=code;
        }
        var decoded = DecodeCodestream(src, layout, token);
        if (decoded == null) return null;
        var bitmap = BitmapSource.Create(decoded.Width, decoded.Height, 96, 96, PixelFormats.Bgra32, null,
            decoded.Pixels, decoded.Width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private sealed record Decoded(int Width, int Height, byte[] Pixels);

    internal static byte[]? DecodeHeifItem(ReadOnlySpan<byte> item, ReadOnlySpan<byte> properties,
        int width, int height, CancellationToken token)
    {
        if (!TryBoxSize(item, out int offset, out int size) || size != item.Length ||
            !item.Slice(4, 4).SequenceEqual("jp2c"u8)) return null;
        var layout = new ChannelLayout();
        while (!properties.IsEmpty)
        {
            if (!TryBoxSize(properties, out int header, out int length)) return null;
            var kind = properties.Slice(4, 4);
            if (kind.SequenceEqual("colr"u8) || kind.SequenceEqual("j2kL"u8)) return null;
            if (!layout.ReadBox(kind, properties[header..length])) return null;
            properties = properties[length..];
        }
        return DecodeCodestream(item[offset..], layout, token, width, height)?.Pixels;
    }

    private static Decoded? DecodeCodestream(ReadOnlySpan<byte> src, ChannelLayout layout, CancellationToken token,
        int expectedWidth = 0, int expectedHeight = 0)
    {
        if(src.Length<4 || U16(src)!=0xff4f) return null;
        int pos=2, width=0,height=0,components=0;
        int[] precision = [], maxima = [], sampleX = [], sampleY = [], indexBias = [];
        CodingHeader? mainCoding = null;
        MctHeader? mctHeader = null;
        bool hasOutputDepths = false;
        int[]? codedShift = null;
        int tileWidth=0,tileHeight=0,imageLeft=0,imageTop=0,gridLeft=0,gridTop=0;
        List<ProgressionRange>? mainProgression = null;
        PackedHeaderSegments? mainHeaders = null;
        while(pos+2<=src.Length)
        {
            int start=pos,marker=U16(src[pos..]);pos+=2;
            if(marker==0xff90) { pos=start; break; }
            if(marker is >= 0xff30 and <= 0xff3f) continue;
            if(pos+2>src.Length) return null;
            int len=U16(src[pos..]);if(len<2 || len>src.Length-pos) return null;
            var segment=src.Slice(pos+2,len-2);pos+=len;
            switch(marker)
            {
                case 0xff51:
                    if (mainCoding != null || segment.Length < 36) return null;
                    if (U16(segment) == 0x8100) mctHeader = new();
                    else if (!IsPartOneProfile(U16(segment))) return null;
                    width=I32(segment[2..]);height=I32(segment[6..]);components=U16(segment[34..]);
                    imageLeft=I32(segment[10..]); imageTop=I32(segment[14..]);
                    tileWidth=I32(segment[18..]); tileHeight=I32(segment[22..]);
                    gridLeft=I32(segment[26..]); gridTop=I32(segment[30..]);
                    if(imageLeft<0 || imageTop<0 || width<=imageLeft || height<=imageTop ||
                       gridLeft<0 || gridTop<0 || gridLeft>imageLeft || gridTop>imageTop ||
                       imageLeft-gridLeft>=tileWidth || imageTop-gridTop>=tileHeight ||
                       components is < 1 or > 16384 || segment.Length!=36+components*3) return null;
                    mainCoding = new CodingHeader(components);
                    precision = new int[components];
                    maxima = new int[components];
                    sampleX = new int[components];
                    sampleY = new int[components];
                    indexBias = new int[components];
                    for (int c = 0; c < components; c++)
                    {
                        int sampleType = segment[36 + 3 * c];
                        precision[c] = (sampleType & 127) + 1;
                        sampleX[c] = segment[37 + 3 * c];
                        sampleY[c] = segment[38 + 3 * c];
                        if (precision[c] > 31 || sampleX[c] == 0 || sampleY[c] == 0) return null;
                        maxima[c] = (int)((1u << precision[c]) - 1);
                        indexBias[c] = sampleType >= 128 ? 1 << (precision[c] - 1) : 0;
                    }
                    break;
                case 0xff52: case 0xff53: case 0xff5c: case 0xff5d: case 0xff5e:
                    if (mainCoding == null || !mainCoding.Read(marker, segment)) return null;
                    break;
                case 0xff78:
                    if (mctHeader == null || hasOutputDepths) return null;
                    codedShift = Enumerable.Range(0, components)
                        .Select(c => indexBias[c] == 0 ? HalfRange(maxima[c]) : 0).ToArray();
                    if (!MctHeader.ReadDepths(segment, out maxima, out indexBias)) return null;
                    hasOutputDepths = true;
                    break;
                case 0xff74: case 0xff75: case 0xff77:
                    if (mctHeader == null || !mctHeader.Read(marker, segment)) return null;
                    break;
                case 0xff5f:
                    if (mainProgression != null || (mainProgression = ReadProgression(segment, components)) == null) return null;
                    break;
                case 0xff60:
                    mainHeaders ??= new();
                    if (!mainHeaders.Add(segment)) return null;
                    break;
                case 0xff63: case 0xff64: case 0xff55: case 0xff57: case 0xff58: break;
                default: return null;
            }
        }
        if (mainCoding == null || mctHeader != null && !hasOutputDepths) return null;
        int columns=Ceil(width-gridLeft,tileWidth), rows=Ceil(height-gridTop,tileHeight);
        if((long)columns*rows>65535) return null;
        var tileParts=new List<TilePart>[columns*rows];
        byte[]? packedMainHeaders = mainHeaders?.Join();
        if (mainHeaders != null && packedMainHeaders == null) return null;
        int mainHeaderOffset = 0;
        var tileProgression = new List<ProgressionRange>?[tileParts.Length];
        var expectedParts=new int[tileParts.Length];
        var tileCoding = new CodingHeader?[tileParts.Length];
        var tileMct = mctHeader == null ? null : new MctHeader?[tileParts.Length];
        while(src.Length-pos>=2 && U16(src[pos..])==0xff90)
        {
            token.ThrowIfCancellationRequested();
            if(src.Length-pos<14 || U16(src[pos..])!=0xff90 || U16(src[(pos+2)..])!=10) return null;
            int id=U16(src[(pos+4)..]),length=I32(src[(pos+6)..]);
            if(id>=tileParts.Length) return null;
            var list=tileParts[id]??=[];
            int index=src[pos+10], total=src[pos+11];
            if(index!=list.Count || (total!=0 && (index>=total || expectedParts[id]!=0 && expectedParts[id]!=total))) return null;
            if(total!=0) expectedParts[id]=total;
            if(length==0) length=src.Length-2-pos;
            if(length<14 || length>src.Length-pos) return null;
            int end=pos+length;
            pos+=12;
            bool hasProgression = false;
            PackedHeaderSegments? tileHeaders = null;
            while(end-pos>=2 && U16(src[pos..])!=0xff93)
            {
                int marker=U16(src[pos..]);
                if (marker is >= 0xff30 and <= 0xff3f) { pos += 2; continue; }
                if(end-pos<4) return null;
                int size=U16(src[(pos+2)..]);
                if(size<2 || size>end-pos-2) return null;
                if (marker == 0xff61)
                {
                    if (packedMainHeaders != null) return null;
                    tileHeaders ??= new();
                    if (!tileHeaders.Add(src.Slice(pos + 4, size - 2))) return null;
                }
                else if (marker == 0xff5f)
                {
                    var ranges = ReadProgression(src.Slice(pos + 4, size - 2), components);
                    if (ranges == null || hasProgression || index != 0 && tileProgression[id] == null) return null;
                    hasProgression = true;
                    (tileProgression[id] ??= []).AddRange(ranges);
                }
                else if (marker is 0xff74 or 0xff75 or 0xff77)
                {
                    if (tileMct == null || index != 0 ||
                        !(tileMct[id] ??= new()).Read(marker, src.Slice(pos + 4, size - 2))) return null;
                }
                else if (marker is 0xff52 or 0xff53 or 0xff5c or 0xff5d or 0xff5e)
                {
                    if (index != 0 || !(tileCoding[id] ??= new(components)).Read(marker, src.Slice(pos+4,size-2))) return null;
                }
                else if (marker is not (0xff58 or 0xff64)) return null;
                pos+=size+2;
            }
            if(end-pos<2) return null;
            pos+=2;
            ReadOnlyMemory<byte>? header = null;
            if (packedMainHeaders != null)
            {
                if (packedMainHeaders.Length - mainHeaderOffset < 4) return null;
                int headerLength = I32(packedMainHeaders.AsSpan(mainHeaderOffset));
                mainHeaderOffset += 4;
                if (headerLength < 0 || headerLength > packedMainHeaders.Length - mainHeaderOffset) return null;
                header = packedMainHeaders.AsMemory(mainHeaderOffset, headerLength);
                mainHeaderOffset += headerLength;
            }
            else if (tileHeaders != null)
            {
                var chunk = tileHeaders.Join();
                if (chunk == null) return null;
                header = chunk;
            }
            list.Add(new(pos,end,header));
            pos=end;
        }
        if(src.Length-pos<2 || U16(src[pos..])!=0xffd9 || mainHeaderOffset != (packedMainHeaders?.Length ?? 0)) return null;
        var commonCoding = mainCoding.Resolve(components, null);
        int outputCount = maxima.Length;
        var commonTransform = mctHeader?.Resolve(null, sampleX, sampleY, outputCount);
        MctTransform? TileTransform(int id) => tileMct?[id] is {} local
            ? mctHeader!.Resolve(local, sampleX, sampleY, outputCount) : commonTransform;
        int firstTile = Array.FindIndex(tileParts, parts => parts != null);
        if (firstTile < 0) return null;
        var firstTransform = TileTransform(firstTile);
        if (mctHeader != null && firstTransform == null) return null;
        int SourceGrid(int c) => firstTransform?.GridSources[c] ?? c;
        bool differentGrids = Enumerable.Range(1, outputCount - 1).Any(c => sampleX[SourceGrid(c)] != sampleX[SourceGrid(0)] || sampleY[SourceGrid(c)] != sampleY[SourceGrid(0)]);
        if (!layout.Prepare(outputCount, maxima, indexBias, differentGrids)) return null;
        int displayStepX = layout.NativeGrayGrid ? sampleX[SourceGrid(0)] : 1, displayStepY = layout.NativeGrayGrid ? sampleY[SourceGrid(0)] : 1;
        int displayLeft = Ceil(imageLeft, displayStepX), displayTop = Ceil(imageTop, displayStepY);
        int canvasWidth = Ceil(width, displayStepX) - displayLeft, canvasHeight = Ceil(height, displayStepY) - displayTop;
        if (canvasWidth == 0 || canvasHeight == 0 || (long)canvasWidth * canvasHeight > Array.MaxLength / 4) return null;
        if (expectedWidth != 0 && (expectedWidth != canvasWidth || expectedHeight != canvasHeight)) return null;
        bool sampled = layout.SplitFloat || mctHeader != null || components > 4 || layout.IsSycc || Enumerable.Range(0, components).Any(c => sampleX[c] != 1 || sampleY[c] != 1);
        var canvasPlanes = sampled ? new SamplePlane?[outputCount] : null;
        if (canvasPlanes != null)
            foreach (int c in layout.UsedComponents)
                canvasPlanes[c] = new SamplePlane(imageLeft, imageTop, width, height, sampleX[SourceGrid(c)], sampleY[SourceGrid(c)], maxima[c], indexBias[c]);
        var bgra=new byte[checked(canvasWidth*canvasHeight*4)];
        for(int id=0;id<tileParts.Length;id++)
        {
            token.ThrowIfCancellationRequested();
            var list=tileParts[id];
            int gx=gridLeft+(id%columns)*tileWidth,gy=gridTop+(id/columns)*tileHeight;
            int left=Math.Max(imageLeft,gx),top=Math.Max(imageTop,gy);
            int right=(int)Math.Min(width,(long)gx+tileWidth),bottom=(int)Math.Min(height,(long)gy+tileHeight);
            if (list == null)
            {
                if (Enumerable.Range(0, components).Any(c => Ceil(left, sampleX[c]) < Ceil(right, sampleX[c]) &&
                    Ceil(top, sampleY[c]) < Ceil(bottom, sampleY[c]))) return null;
                continue;
            }
            if (expectedParts[id] != 0 && list.Count != expectedParts[id]) return null;
            ReadOnlySpan<byte> data;
            if(list.Count==1) data=src[list[0].Start..list[0].End];
            else
            {
                var buffer=new byte[list.Sum(part=>part.End-part.Start)];
                int copied=0;
                foreach(var part in list)
                {
                    var segment=src[part.Start..part.End];
                    segment.CopyTo(buffer.AsSpan(copied)); copied+=segment.Length;
                }
                data=buffer;
            }
            bool packedHeaders = list.Any(part => part.Header.HasValue);
            ReadOnlyMemory<byte> headers = list[0].Header.GetValueOrDefault();
            if (packedHeaders && list.Count > 1)
            {
                var joined = new byte[list.Sum(part => part.Header.GetValueOrDefault().Length)];
                int offset = 0;
                foreach (var part in list)
                {
                    if (part.Header is not {} fragment) continue;
                    fragment.Span.CopyTo(joined.AsSpan(offset));
                    offset += fragment.Length;
                }
                headers = joined;
            }
            var coding = tileCoding[id] == null ? commonCoding : mainCoding.Resolve(components, tileCoding[id]);
            var transform = id == firstTile ? firstTransform : TileTransform(id);
            if (mctHeader != null && (transform == null || transform.Groups.Length > 0 && coding?.Default.Mct == true) ||
                mctHeader == null && coding?.Default.Transform == 2) return null;
            if (transform != null && !ReferenceEquals(transform, firstTransform))
                for (int c = 0; c < outputCount; c++)
                    if (sampleX[transform.GridSources[c]] != sampleX[SourceGrid(c)] ||
                        sampleY[transform.GridSources[c]] != sampleY[SourceGrid(c)]) return null;
            if (transform is { Groups.Length: 0 }) transform = null;
            if (coding == null || coding.Default.Mct && (!layout.AllowsMct ||
                sampleX[0] != sampleX[1] || sampleX[0] != sampleX[2] || sampleY[0] != sampleY[1] || sampleY[0] != sampleY[2]) ||
                !DecodeTile(data, headers.Span, packedHeaders, left, top, right, bottom, coding, transform, tileProgression[id] ?? mainProgression)) return null;
        }
        if (canvasPlanes != null)
        {
            var values = new int[outputCount];
            for (int row = 0; row < canvasHeight; row++)
            {
                token.ThrowIfCancellationRequested();
                int y = (displayTop + row) * displayStepY;
                foreach (int c in layout.UsedComponents) canvasPlanes[c]!.SelectRow(y);
                int offset = row * canvasWidth * 4;
                for (int col = 0; col < canvasWidth; col++, offset += 4)
                {
                    int x = (displayLeft + col) * displayStepX;
                    foreach (int c in layout.UsedComponents) values[c] = canvasPlanes[c]!.At(x);
                    if (layout.SplitFloat)
                    {
                        uint sign = values[0] == 0 ? 0x80000000u : 0;
                        BinaryPrimitives.WriteUInt32LittleEndian(bgra.AsSpan(offset, 4), sign | (uint)values[1] << 23 | (uint)values[2]);
                    }
                    else layout.WritePixel(values, bgra.AsSpan(offset, 4), maxima);
                }
            }
        }
        if (layout.SplitFloat) FloatRasterReader.StretchGray(MemoryMarshal.Cast<byte, uint>(bgra.AsSpan()), useFiniteRange: true);
        layout.ApplyProfile(bgra, canvasWidth * 4, token);
        return new(canvasWidth, canvasHeight, bgra);

        bool DecodeTile(ReadOnlySpan<byte> data, ReadOnlySpan<byte> headers, bool packedHeaders, int left,int top,int right,int bottom, TileCoding coding, MctTransform? transform, List<ProgressionRange>? ranges)
        {
            int width=right-left,height=bottom-top;
            var bands=Enumerable.Range(0,components).Select(_=>new List<Band>()).ToArray();
            var sites=new List<PacketSite>();
            var (packetCoding, componentCoding, componentQuantization, roiShifts) = coding;
            var (_, style, progression, layers, _) = packetCoding;
            bool mct = packetCoding.Mct;
            int lastLevel = componentCoding.Max(c => c.Levels);
            for (int r = 0; r <= lastLevel; r++)
            {
                for (int c = 0; c < components; c++)
                {
                    var (levels, blockWidth, blockHeight, _, _, precincts) = componentCoding[c];
                    if (r > levels) continue;
                    long step = 1L << (levels - r);
                    int x0=Ceil(Ceil(left,sampleX[c]),step),x1=Ceil(Ceil(right,sampleX[c]),step);
                    int y0=Ceil(Ceil(top,sampleY[c]),step),y1=Ceil(Ceil(bottom,sampleY[c]),step);
                    if(x1==x0 || y1==y0) continue;
                    int precinct=precincts.Length==0 ? 255 : precincts[r];
                    int pw=1<<(precinct&15),ph=1<<(precinct>>4);
                    int px0=x0/pw,px1=Ceil(x1,pw),py0=y0/ph,py1=Ceil(y1,ph);
                    long newSites=(long)(px1-px0)*(py1-py0);
                    if((newSites+sites.Count)*layers>(packedHeaders ? headers.Length : data.Length)) return false;
                    for(int py=py0;py<py1;py++)
                        for(int px=px0;px<px1;px++)
                        {
                            int lx=Ceil(x0,2),ly=Ceil(y0,2);
                            var group=new Band[r==0 ? 1 : 3];
                            for(int k=0;k<group.Length;k++)
                            {
                                int orientation=r==0 ? 0 : k+1;
                                bool highX=(orientation&1)!=0,highY=(orientation&2)!=0;
                                int bandLeft=r==0 ? x0 : highX ? x0/2 : lx;
                                int bandTop=r==0 ? y0 : highY ? y0/2 : ly;
                                int bandRight=r==0 ? x1 : highX ? x1/2 : Ceil(x1,2);
                                int bandBottom=r==0 ? y1 : highY ? y1/2 : Ceil(y1,2);
                                int bw=r==0 ? pw : pw/2, bh=r==0 ? ph : ph/2;
                                int bx=Math.Max(bandLeft,px*bw),by=Math.Max(bandTop,py*bh);
                                int w=(int)Math.Max(0,Math.Min(bandRight,((long)px+1)*bw)-bx);
                                int h=(int)Math.Max(0,Math.Min(bandBottom,((long)py+1)*bh)-by);
                                int destX=(highX ? Ceil(x1,2)-lx : 0)+bx-bandLeft;
                                int destY=(highY ? Ceil(y1,2)-ly : 0)+by-bandTop;
                                var band=new Band(destX,destY,w,h,Math.Min(blockWidth,bw),Math.Min(blockHeight,bh),bx,by,
                                    r==0 ? 0 : 1+(r-1)*3+k);
                                group[k]=band;
                                bands[c].Add(band);
                            }
                            sites.Add(new(sites.Count,r,c,Math.Max(left,(long)px*pw*step*sampleX[c]),Math.Max(top,(long)py*ph*step*sampleY[c]),group));
                        }
                }
            }
            var packets=new PacketBits(packedHeaders ? headers : data);
            var payload = new PacketBits(data);
            var ordered = ranges == null ? PacketsInOrder(sites,progression,layers) :
                PacketsInRanges(sites, ranges, layers, token);
            long packetCount = 0;
            foreach(var (site,layer) in ordered)
            {
                token.ThrowIfCancellationRequested();
                packetCount++;
                int blockStyle = componentCoding[site.Component].BlockStyle;
                packets.Start(!packedHeaders);
                if (packedHeaders && (style & 2) != 0) payload.Start(true);
                var parts=new List<(Codeblock Block,int Segment,int Length)>();
                if(packets.Bit()!=0)
                {
                    foreach(var band in site.Bands)
                    {
                        for(int j=0;j<band.Blocks.Length;j++)
                        {
                            var block=band.Blocks[j];
                            bool first=block.Passes==0;
                            if(first ? !band.Inclusion.Below(ref packets,j,layer+1) : packets.Bit()==0) continue;
                            if(first)
                            {
                                while(!band.Zeroes.Below(ref packets,j,block.ZeroPlanes+1))
                                    if(++block.ZeroPlanes>30 + roiShifts[site.Component]) throw new InvalidDataException("Invalid JPEG 2000 leading planes");
                            }
                            int passes=packets.Passes();
                            while(packets.Bit()!=0)
                                if(++block.LengthBits>30) throw new InvalidDataException("Invalid JPEG 2000 length");
                            while (passes > 0)
                            {
                                var (segment, capacity) = SegmentAt(block.Passes, blockStyle);
                                int added = Math.Min(passes, capacity);
                                int n = block.LengthBits + System.Numerics.BitOperations.Log2((uint)added);
                                if (n > 30) throw new InvalidDataException("Invalid JPEG 2000 segment length");
                                parts.Add((block, segment, packets.Take(n)));
                                block.Passes += added;
                                passes -= added;
                            }
                        }
                    }
                }
                packets.Align((style&4)!=0);
                foreach (var part in parts)
                {
                    part.Block.Data.Write(packedHeaders ? payload.Bytes(part.Length) : packets.Bytes(part.Length));
                    if ((blockStyle & 5) != 0)
                    {
                        var ends = part.Block.SegmentEnds ??= [];
                        int end = checked((int)part.Block.Data.Length);
                        if (ends.Count == part.Segment) ends.Add(end);
                        else ends[part.Segment] = end;
                    }
                }
            }
            if (packetCount != (long)sites.Count * layers) return false;
            if(!packets.Exhausted || packedHeaders && !payload.Exhausted) return false;
            var planes=new int[components][];
            for(int c=0;c<components;c++)
            {
                if (canvasPlanes != null && transform == null && canvasPlanes[c] == null && !(mct && c < 3)) continue;
                int planeLeft = Ceil(left, sampleX[c]), planeTop = Ceil(top, sampleY[c]);
                int planeRight = Ceil(right, sampleX[c]), planeBottom = Ceil(bottom, sampleY[c]);
                int stride = planeRight - planeLeft;
                var plane=new int[checked(stride*(planeBottom-planeTop))];
                planes[c]=plane;
                var (levels, _, _, blockStyle, reversible, _) = componentCoding[c];
                var q = componentQuantization[c];
                var exponents = q.Steps;
                int quantStyle = q.Style;
                foreach(var band in bands[c])
                {
                    int i=band.Index;
                    int index=quantStyle==1 ? 0 : i;
                    int exponent=quantStyle==0 ? exponents[index]>>3 : exponents[index*2]>>3;
                    if(quantStyle==1 && i>0) exponent=Math.Max(0,exponent-(i-1)/3);
                    int mantissa=quantStyle==0 ? 0 : U16(exponents.AsSpan(index*2))&2047;
                    float scale=MathF.ScaleB(1+mantissa/2048f,precision[c]-exponent)*0.5f;
                    foreach(var block in band.Blocks)
                    {
                        int highestBit = q.Guard + exponent + roiShifts[c] - 2 - block.ZeroPlanes;
                        if (block.Passes == 0) continue;
                        int orientation = i == 0 ? 0 : (i - 1) % 3 + 1;
                        int origin = band.Y * stride + band.X;
                        if (highestBit <= 30)
                            DecodeBlock<uint>(block, orientation, highestBit, blockStyle, roiShifts[c], reversible, scale, plane, stride, origin, token);
                        else if (highestBit - roiShifts[c] <= 30)
                            DecodeBlock<System.Numerics.BigInteger>(block, orientation, highestBit, blockStyle, roiShifts[c], reversible, scale, plane, stride, origin, token);
                        else return false;
                    }
                }
                for(int r=1; r<=levels && plane.Length != 0; r++)
                {
                    long step = 1L << (levels - r);
                    int x=Ceil(planeLeft,step),y=Ceil(planeTop,step);
                    int rw=Ceil(planeRight,step)-x,rh=Ceil(planeBottom,step)-y;
                    if(reversible) Wavelet(plane,stride,rw,rh,x&1,y&1,token);
                    else Wavelet97(plane,stride,rw,rh,x&1,y&1,token);
                }
            }
            if (canvasPlanes != null)
            {
                if (transform != null)
                    planes = transform.Apply(planes, componentCoding, maxima, indexBias, layout.UsedComponents, token);
                else if (mct)
                    for (int i = 0; i < planes[0].Length; i++)
                    {
                        if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
                        InvertColorTransform(ref planes[0][i], ref planes[1][i], ref planes[2][i], componentCoding[0].Reversible);
                    }
                foreach (int c in layout.UsedComponents)
                {
                    int grid = SourceGrid(c);
                    int x = Ceil(left, sampleX[grid]), y = Ceil(top, sampleY[grid]);
                    canvasPlanes[c]!.Store(planes[c], x, y, Ceil(right, sampleX[grid]) - x,
                        transform != null || componentCoding[c].Reversible || mct && c < 3,
                        transform == null && codedShift != null ? (long)codedShift[c] + indexBias[c] : HalfRange(maxima[c]), token);
                }
                return true;
            }
            int Unsigned(int value, int c) => (int)Math.Clamp((long)value + HalfRange(maxima[c]), 0, maxima[c]);
            byte Sample(int value, int c) => (byte)((Unsigned(value,c)*255L+maxima[c]/2)/maxima[c]);

            Span<int> samples = stackalloc int[4];
            bool simple = layout.IsSimple(components);
            bool reversibleColor = componentCoding[0].Reversible;
            for(int i=0;i<planes[0].Length;i++)
            {
                int r=planes[0][i],g=components<3 ? r : planes[1][i],b=components<3 ? r : planes[2][i];
                if (mct) InvertColorTransform(ref r, ref g, ref b, reversibleColor);
                else
                {
                    if (!reversibleColor) r = RoundedCoefficient(BitConverter.Int32BitsToSingle(r));
                    if (components < 3) g = b = r;
                    else
                    {
                        if (!componentCoding[1].Reversible) g = RoundedCoefficient(BitConverter.Int32BitsToSingle(g));
                        if (!componentCoding[2].Reversible) b = RoundedCoefficient(BitConverter.Int32BitsToSingle(b));
                    }
                }
                int dst=((top-imageTop+i/width)*canvasWidth+left-imageLeft+i%width)*4;
                if (simple)
                {
                    bgra[dst]=Sample(b,components < 3 ? 0 : 2); bgra[dst+1]=Sample(g,components < 3 ? 0 : 1); bgra[dst+2]=Sample(r,0); bgra[dst+3]=255;
                    continue;
                }
                samples[0] = Unsigned(r, 0);
                if (components >= 3)
                {
                    samples[1] = Unsigned(g, 1);
                    samples[2] = Unsigned(b, 2);
                }
                if (components is 2 or 4)
                {
                    int extra = planes[components - 1][i];
                    if (!componentCoding[^1].Reversible) extra = RoundedCoefficient(BitConverter.Int32BitsToSingle(extra));
                    samples[components - 1] = Unsigned(extra, components - 1);
                }
                layout.WritePixel(samples, bgra.AsSpan(dst,4), maxima);
            }
            return true;
        }
    }

    private static void InvertColorTransform(ref int r, ref int g, ref int b, bool reversible)
    {
        if (reversible)
        {
            int green = checked((int)(r - (((long)g + b) >> 2)));
            r = checked(green + b);
            b = checked(green + g);
            g = green;
        }
        else
        {
            float y = BitConverter.Int32BitsToSingle(r), u = BitConverter.Int32BitsToSingle(g), v = BitConverter.Int32BitsToSingle(b);
            r = RoundedCoefficient(y + 1.402f * v);
            g = RoundedCoefficient(y - 0.34413f * u - 0.71414f * v);
            b = RoundedCoefficient(y + 1.772f * u);
        }
    }

    private sealed record TilePart(int Start, int End, ReadOnlyMemory<byte>? Header);

    private sealed class PackedHeaderSegments
    {
        private readonly SortedDictionary<byte, byte[]> fragments = new();

        public bool Add(ReadOnlySpan<byte> segment) =>
            !segment.IsEmpty && fragments.TryAdd(segment[0], segment[1..].ToArray());

        public byte[]? Join()
        {
            int index = 0;
            foreach (var key in fragments.Keys)
                if (key != index++) return null;
            if (fragments.Count == 1) return fragments[0];
            var result = new byte[fragments.Values.Sum(fragment => fragment.Length)];
            int offset = 0;
            foreach (var fragment in fragments.Values)
            {
                fragment.CopyTo(result, offset);
                offset += fragment.Length;
            }
            return result;
        }
    }

    private sealed record Quantization(int Style, int Guard, byte[] Steps)
    {
        public static Quantization? Parse(ReadOnlySpan<byte> header) =>
            header.IsEmpty || (header[0] & 31) > 2 ? null : new(header[0] & 31, header[0] >> 5, header[1..].ToArray());

        public bool Valid(int levels, bool reversible)
        {
            if (reversible && Style != 0) return false;
            if (Style == 1) return Steps.Length == 2;
            int stepSize = Style == 0 ? 1 : 2;
            int bands = Steps.Length / stepSize;
            return Steps.Length % stepSize == 0 && bands >= 1 + 3 * levels && (bands - 1) % 3 == 0;
        }
    }

    private sealed record PacketSite(int Index,int Resolution,int Component,long X,long Y,Band[] Bands);

    private static IEnumerable<(PacketSite Site,int Layer)> PacketsInOrder(IEnumerable<PacketSite> sites,int order,int layers)
    {
        if(order is 0 or 1)
        {
            foreach(var group in sites.GroupBy(s=>order==0 ? 0 : s.Resolution))
                for(int layer=0;layer<layers;layer++)
                    foreach(var site in group) yield return (site,layer);
            yield break;
        }
        var sorted=order switch
        {
            2=>sites.OrderBy(s=>s.Resolution).ThenBy(s=>s.Y).ThenBy(s=>s.X).ThenBy(s=>s.Component),
            3=>sites.OrderBy(s=>s.Y).ThenBy(s=>s.X).ThenBy(s=>s.Component).ThenBy(s=>s.Resolution),
            _=>sites.OrderBy(s=>s.Component).ThenBy(s=>s.Y).ThenBy(s=>s.X).ThenBy(s=>s.Resolution)
        };
        foreach(var site in sorted)
            for(int layer=0;layer<layers;layer++) yield return (site,layer);
    }

    private static (int Segment, int Remaining) SegmentAt(int pass, int style)
    {
        if ((style & 4) != 0) return (pass, 1);
        if ((style & 1) == 0) return (0, int.MaxValue);
        if (pass < 10) return (0, 10 - pass);
        int group = (pass - 10) / 3, phase = (pass - 10) % 3;
        return phase == 2 ? (2 + 2 * group, 1) : (1 + 2 * group, 2 - phase);
    }

    private sealed class Codeblock(int x,int y,int w,int h)
    {
        public readonly int X=x,Y=y,Width=w,Height=h;
        public int ZeroPlanes,Passes,LengthBits=3;
        public readonly MemoryStream Data=new();
        public List<int>? SegmentEnds;
    }
    private sealed class Band
    {
        public readonly int X,Y,Index;
        public readonly Codeblock[] Blocks;
        public readonly TagTree Inclusion,Zeroes;
        public Band(int planeX,int planeY,int w,int h,int bw,int bh,int originX,int originY,int index)
        {
            X=planeX;Y=planeY;Index=index;
            int firstX=originX%bw,firstY=originY%bh;
            int cols=w==0 ? 0 : Ceil(firstX+w,bw),rows=h==0 ? 0 : Ceil(firstY+h,bh);
            Blocks=new Codeblock[checked(cols*rows)];
            for(int j=0;j<rows;j++)
                for(int i=0;i<cols;i++)
                {
                    int x=i*bw-firstX,y=j*bh-firstY;
                    int l=Math.Max(0,x),t=Math.Max(0,y);
                    Blocks[j*cols+i]=new(l,t,Math.Min(w,x+bw)-l,Math.Min(h,y+bh)-t);
                }
            Inclusion=new(cols,rows);Zeroes=new(cols,rows);
        }
    }

    private sealed class TagTree
    {
        private sealed class Level(int width,int height)
        {
            public int Width=width;
            public int[] Low=new int[width*height], Value=Enumerable.Repeat(int.MaxValue,width*height).ToArray();
        }
        private readonly List<Level> levels=[];
        public TagTree(int w,int h)
        {
            while(w>0 && h>0)
            {
                levels.Add(new(w,h)); if(w==1 && h==1) break;
                w=(w+1)/2;h=(h+1)/2;
            }
        }
        public bool Below(ref PacketBits bits,int leaf,int threshold)
        {
            int x=leaf%levels[0].Width,y=leaf/levels[0].Width,low=0;
            for(int i=levels.Count-1;i>=0;i--)
            {
                var l=levels[i];int index=(y>>i)*l.Width+(x>>i);
                low=Math.Max(low,l.Low[index]);
                while(low<threshold && low<l.Value[index])
                {
                    if(bits.Bit()!=0) l.Value[index]=low;
                    else low++;
                }
                l.Low[index]=low;
                low=Math.Min(l.Value[index],low);
            }
            return levels[0].Value[leaf]<threshold;
        }
    }

    private ref struct PacketBits
    {
        private readonly ReadOnlySpan<byte> src;
        private int pos,left,current;
        public PacketBits(ReadOnlySpan<byte> data) {src=data;}
        public bool Exhausted=>pos==src.Length;
        public void Start(bool allowSop)
        {
            current=0;left=0;
            if(allowSop && src.Length-pos>=6 && U16(src[pos..])==0xff91 && U16(src[(pos+2)..])==4) pos+=6;
        }
        public int Bit()
        {
            if(left==0)
            {
                if(pos>=src.Length) throw new EndOfStreamException();
                left=current==255 ? 7 : 8; current=src[pos++];
            }
            return (current>>--left)&1;
        }
        public int Take(int n) { int v=0;while(n-->0) v=2*v+Bit();return v; }
        public int Passes()
        {
            if(Bit()==0) return 1;if(Bit()==0) return 2;
            int v=Take(2);if(v!=3) return 3+v;
            v=Take(5);return v!=31 ? 6+v : 37+Take(7);
        }
        public void Align(bool endMarker)
        {
            if(current==255) Bytes(1);
            left=0;
            if(endMarker && U16(Bytes(2))!=0xff92) throw new InvalidDataException("Missing JPEG 2000 packet marker");
        }
        public ReadOnlySpan<byte> Bytes(int n)
        {
            if(n>src.Length-pos) throw new EndOfStreamException();
            var bytes=src.Slice(pos,n);pos+=n;return bytes;
        }
    }

    private static void Wavelet97(int[] plane,int stride,int width,int height,int xParity,int yParity,CancellationToken token)
    {
        float[] samples=new float[Math.Max(width,height)];
        void Line(int origin,int step,int count,int parity)
        {
            if(count<2) return;
            int low=(count+1-parity)/2;
            for(int i=0;i<count;i++)
            {
                bool high=(i&1)!=parity;
                int index=(i>>1)+(high ? low : 0);
                samples[i]=BitConverter.Int32BitsToSingle(plane[origin+index*step])*(high ? 1.625732422f : 1.230174105f);
            }
            void Lift(int parity,float weight)
            {
                for(int i=parity;i<count;i+=2)
                {
                    int left=i==0 ? 1 : i-1, right=i+1==count ? i-1 : i+1;
                    samples[i]+=(samples[left]+samples[right])*weight;
                }
            }
            Lift(parity,-0.443506852f);
            Lift(1-parity,-0.882911075f);
            Lift(parity,0.052980118f);
            Lift(1-parity,1.586134342f);
            for(int i=0;i<count;i++) plane[origin+i*step]=BitConverter.SingleToInt32Bits(samples[i]);
        }
        for(int y=0;y<height;y++){token.ThrowIfCancellationRequested();Line(y*stride,1,width,xParity);}
        for(int x=0;x<width;x++) Line(x,stride,height,yParity);
    }

    private static void Wavelet(int[] plane,int stride,int width,int height,int xParity,int yParity,CancellationToken token)
    {
        int[] temp=new int[Math.Max(width,height)];
        void Line(int pos,int step,int n,int parity)
        {
            if(n==0) return;
            if(n==1) { if(parity!=0) plane[pos]/=2; return; }
            int low=(n+1-parity)/2;
            for(int i=0;i<n;i++)
                temp[i]=plane[pos+((i>>1)+((i&1)==parity ? 0 : low))*step];
            long Neighbors(int i)=>(long)temp[i==0 ? 1 : i-1]+temp[i==n-1 ? i-1 : i+1];
            for(int i=parity;i<n;i+=2) temp[i]=checked((int)(temp[i]-((Neighbors(i)+2)>>2)));
            for(int i=1-parity;i<n;i+=2) temp[i]=checked((int)(temp[i]+(Neighbors(i)>>1)));
            for(int i=0;i<n;i++) plane[pos+i*step]=temp[i];
        }
        for(int y=0;y<height;y++){token.ThrowIfCancellationRequested();Line(y*stride,1,width,xParity);}
        for(int x=0;x<width;x++) Line(x,stride,height,yParity);
    }
}

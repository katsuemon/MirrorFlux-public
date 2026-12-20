using System.Buffers.Binary;
using MaskPoint = LayerRendering.VectorMaskRasterizer.Point;

namespace LayerRendering;

public sealed partial class PsdLayerDocument
{
    private sealed record VectorMask(int X, int Y, int W, int H, int Stride, byte Outside, byte[] Pixels)
    {
        public int At(int x, int y) => (uint)(x-X) < (uint)W && (uint)(y-Y) < (uint)H
            ? Pixels[(y-Y)*Stride+x-X] : Outside;
    }

    private VectorMask? RasterizeVectorMask(byte[] data, double[]? bounds, CancellationToken token)
    {
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4));
        if ((flags & 4) != 0) return null;
        bool inverted = (flags & 1) != 0;
        int Word(int pos) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos));
        bool outside = false;
        for (int p=8;p+26<=data.Length;p+=26)
            if (Word(p)==8) outside = Word(p+2)!=0;
        byte OutsideValue() => (byte)((outside ^ inverted) ? 255 : 0);
        if (bounds is null)
            return OutsideValue()==255 ? null : new(0,0,0,0,0,0,[]);

        var rasterizer = new VectorMaskRasterizer(outside);
        MaskPoint Point(int p) => new(
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(p+4))*(Width/16777216d),
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(p))*(Height/16777216d));
        for (int p=8;p+26<=data.Length;p+=26)
        {
            token.ThrowIfCancellationRequested();
            if (Word(p) is not (0 or 3)) continue;
            int count = Word(p+2), nextOp = Word(p+4);
            if (count==0) continue;
            if (count > (data.Length-p-26)/26) throw new InvalidDataException("ベクトルマスクの頂点数が不正です。");
            rasterizer.StartPath(nextOp);
            MaskPoint first=default, firstIn=default, previous=default, previousOut=default;
            for (int i=0;i<count;i++)
            {
                p+=26;
                if (Word(p) is not (1 or 2 or 4 or 5)) throw new InvalidDataException("ベクトルマスクの頂点が不正です。");
                var incoming=Point(p+2); var anchor=Point(p+10);
                if (i==0) { first=anchor; firstIn=incoming; }
                else rasterizer.Cubic(previous,previousOut,incoming,anchor);
                previous=anchor;
                previousOut=Point(p+18);
            }
            // Filled open subpaths have a straight closing edge.
            if (Word(p) is 1 or 2) rasterizer.Cubic(previous,previousOut,firstIn,first);
            else rasterizer.Line(previous,first);
        }
        outside=rasterizer.Outside;
        int left=(int)Math.Clamp(Math.Floor(bounds[0]),0,Width), top=(int)Math.Clamp(Math.Floor(bounds[1]),0,Height);
        int right=(int)Math.Clamp(Math.Ceiling(bounds[0]+bounds[2]),0,Width), bottom=(int)Math.Clamp(Math.Ceiling(bounds[1]+bounds[3]),0,Height);
        int w=right-left,h=bottom-top;
        if (w==0 || h==0) return OutsideValue()==255 ? null : new(0,0,0,0,0,0,[]);
        ValidateSize(w,h);
        var pixels=rasterizer.Rasterize(left,top,w,h,inverted,token);
        return new(left,top,w,h,w,OutsideValue(),pixels);
    }
}

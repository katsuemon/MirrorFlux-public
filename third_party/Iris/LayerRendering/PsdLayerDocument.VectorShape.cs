using System.Buffers.Binary;
namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private double[]? ReadVectorBounds(byte[] data)
    {
        if(data.Length<8 || BinaryPrimitives.ReadUInt32BigEndian(data)!=3)throw new NotSupportedException("ベクトル図形の保存形式が未対応です。");
        var points=new List<(double InX,double InY,double X,double Y,double OutX,double OutY)>();
        double left=double.PositiveInfinity,top=double.PositiveInfinity,right=double.NegativeInfinity,bottom=double.NegativeInfinity;
        bool closed=true;
        void Include(double x,double y){left=Math.Min(left,x);right=Math.Max(right,x);top=Math.Min(top,y);bottom=Math.Max(bottom,y);}
        void Segment((double InX,double InY,double X,double Y,double OutX,double OutY) a,(double InX,double InY,double X,double Y,double OutX,double OutY) b)
        {
            Include(a.X,a.Y);Include(b.X,b.Y);
            double At(double p0,double p1,double p2,double p3,double t){double u=1-t;return u*u*u*p0+3*u*u*t*p1+3*u*t*t*p2+t*t*t*p3;}
            void Extrema(double p0,double p1,double p2,double p3)
            {
                double aa=-p0+3*p1-3*p2+p3,bb=2*(p0-2*p1+p2),cc=p1-p0;
                void Test(double t){if(t>0&&t<1)Include(At(a.X,a.OutX,b.InX,b.X,t),At(a.Y,a.OutY,b.InY,b.Y,t));}
                if(Math.Abs(aa)<1e-12){if(Math.Abs(bb)>1e-12)Test(-cc/bb);return;}
                double disc=bb*bb-4*aa*cc;if(disc<0)return;double root=Math.Sqrt(disc);Test((-bb+root)/(2*aa));Test((-bb-root)/(2*aa));
            }
            Extrema(a.X,a.OutX,b.InX,b.X);Extrema(a.Y,a.OutY,b.InY,b.Y);
        }
        void Finish(){for(int i=1;i<points.Count;i++)Segment(points[i-1],points[i]);if(closed&&points.Count>1)Segment(points[^1],points[0]);points.Clear();}
        for(int p=8;p+26<=data.Length;p+=26)
        {
            int selector=BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p));
            if(selector is 0 or 3){Finish();closed=selector==0;}
            else if(selector is 1 or 2 or 4 or 5)
            {
                double Value(int offset,int dimension)=>BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(p+2+offset))*(double)dimension/16777216d;
                points.Add((Value(4,Width),Value(0,Height),Value(12,Width),Value(8,Height),Value(20,Width),Value(16,Height)));
            }
        }
        Finish();
        double Snap(double v)=>Math.Abs(v-Math.Round(v))<0.0001?Math.Round(v):v;
        return double.IsFinite(left)?[Snap(left),Snap(top),Snap(right-left),Snap(bottom-top)]:null;
    }
}

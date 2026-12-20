namespace LayerRendering;

public sealed partial class PsdLayerDocument
{
    private sealed record GradientStop(double Position, double Midpoint, double[] Color);
    private sealed record GradientOverlay(GradientStop[] Colors, GradientStop[] Alpha, double Smoothness, string Style, string Blend, double Angle, double Scale, double OffsetX, double OffsetY, bool Align, bool Reverse, int Opacity)
    {
        public byte[] Table = Array.Empty<byte>();
    }
    private static GradientOverlay ReadGradient(Dictionary<string, object> effect)
    {
        double Number(Dictionary<string, object> d, string key, double fallback = 0) => Convert.ToDouble(d.GetValueOrDefault(key) ?? fallback);
        if (effect.GetValueOrDefault("Dthr") is true) throw new NotSupportedException("グラデーションのディザは検証中です。");
        if (effect.GetValueOrDefault("Grad") is not Dictionary<string, object> gradient || (gradient.GetValueOrDefault("GrdF") as string) is not ("CstS" or "customStops")) throw new NotSupportedException("ノイズグラデーションは検証中です。");
        GradientStop[] Stops(string key, bool alpha)
        {
            if (gradient.GetValueOrDefault(key) is not List<object> values) throw new InvalidDataException("グラデーションの停止点がありません。");
            return values.Select(value =>
            {
                var stop = (Dictionary<string, object>)value;
                double[] color;
                if (alpha) color = [Number(stop,"Opct",100)*255/100];
                else
                {
                    if (stop.GetValueOrDefault("Clr ") is not Dictionary<string, object> rgb || !rgb.ContainsKey("Rd  ")) throw new NotSupportedException("RGB以外のグラデーションは検証中です。");
                    color = [Number(rgb,"Rd  "),Number(rgb,"Grn "),Number(rgb,"Bl  ")];
                }
                return new GradientStop(Number(stop,"Lctn")/4096,Number(stop,"Mdpn",50)/100,color);
            }).OrderBy(stop=>stop.Position).ToArray();
        }
        string blend = EffectBlendMode(effect);
        string style=(effect.GetValueOrDefault("Type") as string ?? "Lnr ") switch { "Lnr " or "linear"=>"linear", "Rdl " or "radial"=>"radial", "Angl" or "angle"=>"angle", "Rflc" or "reflected"=>"reflected", "Dmnd" or "diamond"=>"diamond", _=>throw new NotSupportedException("グラデーションの種類が未対応です。") };
        var offset=effect.GetValueOrDefault("Ofst") as Dictionary<string,object> ?? new();
        double scale=Number(effect,"Scl ",100)/100;if(scale<=0)throw new InvalidDataException("グラデーションの倍率が不正です。");
        var colors=Stops("Clrs",false);var alpha=Stops("Trns",true);if(colors.Length==0||alpha.Length==0)throw new InvalidDataException("グラデーションが空です。");
        var result = new GradientOverlay(colors,alpha,Math.Clamp(Number(gradient,"Intr",4096)/4096,0,1),style,blend,Number(effect,"Angl",90),scale,Number(offset,"Hrzn")/100,Number(offset,"Vrtc")/100,effect.GetValueOrDefault("Algn") is not false,effect.GetValueOrDefault("Rvrs") is true,(int)Math.Clamp(Math.Round(Number(effect,"Opct",100)*255/100),0,255));
        string interpolation=effect.GetValueOrDefault("gs99") as string ?? effect.GetValueOrDefault("gradientsInterpolationMethod") as string ?? "Gcls";
        if(interpolation is not ("Gcls" or "Perc" or "Smoo" or "Lnr " or "Lnr" or "linear"))throw new NotSupportedException("グラデーション補間方式が未対応です: "+interpolation);
        var working=interpolation=="Gcls"?colors:colors.Select(stop=>stop with { Color=GradientWorkingColor(stop.Color,interpolation) }).ToArray();
        result.Table = new byte[4097*4];
        for(int i=0;i<=4096;i++)
        {
            double[] rgb=[GradientValue(working,i/4096d,0,result.Smoothness),GradientValue(working,i/4096d,1,result.Smoothness),GradientValue(working,i/4096d,2,result.Smoothness)];
            if(interpolation!="Gcls")rgb=GradientDisplayColor(rgb,interpolation);
            for(int c=0;c<3;c++)result.Table[i*4+c]=(byte)Math.Clamp(Math.Floor(rgb[c]+0.5),0,255);
            result.Table[i*4+3]=(byte)Math.Clamp(Math.Floor(GradientValue(alpha,i/4096d,0,0)+0.5),0,255);
        }
        return result;
    }
    private static byte[] ReadGradientMap(byte[] data)
    {
        using var stream=new MemoryStream(data);
        var r=new Reader(stream);
        int version=r.U16();
        if(version is not (1 or 3)) throw new NotSupportedException("グラデーションマップのバージョンが未対応です。");
        bool reverse=r.Byte()!=0; r.Byte();
        string method=version==3?r.Text(4):"Gcls";
        if(method is not ("Perc" or "Gcls" or "Lnr " or "Smoo"))throw new NotSupportedException("グラデーションマップの補間方式が未対応です。");
        r.Skip(r.U32()*2L);
        int count=r.U16();
        if(count==0 || count>(stream.Length-r.Position)/20)throw new InvalidDataException("グラデーションマップの停止点が不正です。");
        var stops=new GradientStop[count];
        for(int i=0;i<count;i++)
        {
            double pos=r.U32()/4096d,mid=r.U32()/100d;
            if(r.U16()!=0)throw new NotSupportedException("RGB以外のグラデーションマップは未対応です。");
            double[] rgb=[r.U16()/257d,r.U16()/257d,r.U16()/257d];
            r.Skip(4);
            stops[i]=new(pos,mid,method=="Gcls"?rgb:GradientWorkingColor(rgb,method));
        }
        int alphaCount=r.U16();
        if(alphaCount>(stream.Length-r.Position)/10)throw new InvalidDataException("グラデーションマップの不透明度の停止点が不正です。");
        var alpha=new GradientStop[alphaCount];
        for(int i=0;i<alphaCount;i++)alpha[i]=new(r.U32()/4096d,r.U32()/100d,[(double)r.U16()]);
        if(r.U16()!=2)throw new InvalidDataException("グラデーションマップの拡張情報が不正です。");
        double smooth=Math.Clamp(r.U16()/4096d,0,1);
        r.U16();
        if(r.U16()!=0)throw new NotSupportedException("ノイズ型のグラデーションマップは未対応です。");
        var table=new byte[256*4];
        for(int i=0;i<256;i++)
        {
            double t=(reverse?255-i:i)/255d;
            var color=new double[3];
            for(int c=0;c<3;c++)color[c]=GradientValue(stops,t,c,smooth);
            if(method!="Gcls")color=GradientDisplayColor(color,method);
            for(int c=0;c<3;c++)table[i*4+c]=AByte(color[c]);
            table[i*4+3]=alphaCount==0?(byte)255:AByte(GradientValue(alpha,t,0,0));
        }
        return table;
    }
    private static double GradientValue(GradientStop[] stops,double position,int channel,double smoothness)
    {
        if(position<=stops[0].Position)return stops[0].Color[channel];
        for(int i=1;i<stops.Length;i++)
        {
            var a=stops[i-1];var b=stops[i];if(position>b.Position)continue;
            double t=b.Position==a.Position?1:(position-a.Position)/(b.Position-a.Position);
            double midpoint=Math.Clamp(a.Midpoint,0.0001,0.9999);
            t=t<midpoint?t/(2*midpoint):0.5+(t-midpoint)/(2*(1-midpoint));
            double before=stops[Math.Max(0,i-2)].Color[channel],after=stops[Math.Min(stops.Length-1,i+1)].Color[channel];
            double m0=(b.Color[channel]-before)/2,m1=(after-a.Color[channel])/2;
            double cubic=(2*t*t*t-3*t*t+1)*a.Color[channel]+(t*t*t-2*t*t+t)*m0+(-2*t*t*t+3*t*t)*b.Color[channel]+(t*t*t-t*t)*m1;
            double linear=a.Color[channel]+(b.Color[channel]-a.Color[channel])*t;
            return Math.Clamp(linear+(cubic-linear)*smoothness,Math.Min(a.Color[channel],b.Color[channel]),Math.Max(a.Color[channel],b.Color[channel]));
        }
        return stops[^1].Color[channel];
    }
    private Func<int,int,int> GradientSampler(Node node,GradientOverlay effect,double padding=0)
    {
        double width=effect.Align?(node.ShapeBounds?[2]??node.W)+2*padding:Width,height=effect.Align?(node.ShapeBounds?[3]??node.H)+2*padding:Height;
        double centerX=(effect.Align?(node.ShapeBounds?[0]??node.X)-padding:0)+width*(0.5+effect.OffsetX),centerY=(effect.Align?(node.ShapeBounds?[1]??node.Y)-padding:0)+height*(0.5+effect.OffsetY);
        double angle=effect.Angle*Math.PI/180,cos=Math.Cos(angle),sin=Math.Sin(angle);
        if(Math.Abs(cos)<1e-12)cos=0;if(Math.Abs(sin)<1e-12)sin=0;
        double length=Math.Max(1,Math.Abs(cos)*width+Math.Abs(sin)*height)*effect.Scale;
        if(effect.Style is "linear" or "reflected")
        {
            length=Math.Min(Math.Abs(cos)<1e-12?double.PositiveInfinity:width/Math.Abs(cos),Math.Abs(sin)<1e-12?double.PositiveInfinity:height/Math.Abs(sin))*effect.Scale;
            if(effect.Scale!=1)
            {
                double dx=Math.Truncate(cos*length/2),dy=Math.Truncate(sin*length/2);
                length=Math.Max(1,2*(dx*cos+dy*sin));centerX=Math.Floor(centerX);centerY=Math.Floor(centerY);
            }
        }
        return (x,y)=>
        {
            double dx=x-centerX,dy=y-centerY,projection=dx*cos-dy*sin;
            double t=effect.Style switch {
                "radial"=>2*Math.Sqrt(dx*dx+dy*dy)/length,
                "angle"=>((angle-Math.Atan2(-dy,dx))/(2*Math.PI)%1+1)%1,
                "reflected"=>2*Math.Abs(projection)/length,
                "diamond"=>2*(Math.Abs(projection)+Math.Abs(dx*sin+dy*cos))/length,
                _=>0.5+projection/length
            };
            int index=Math.Clamp((int)Math.Floor(Math.Clamp(t,0,1)*4096+1e-9),0,4096);
            return (effect.Reverse?4096-index:index)*4;
        };
    }
    private void ApplyGradient(Node node,GradientOverlay effect,Surface target,CancellationToken token)
    {
        var sample=GradientSampler(node,effect);
        for(int y=0;y<target.H;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<target.W;x++)
            {
                int p=(y*target.W+x)*4;if(!HasShapePixel(target,p))continue;
                int tableIndex=sample(target.X+x,target.Y+y),opacity=Mul(effect.Opacity,effect.Table[tableIndex+3]);
                CompositeInterior(target,p,effect.Table.AsSpan(tableIndex,3),opacity,effect.Blend);
            }
        }
    }
}

namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private sealed record StrokeEffect(double Size,string Position,byte R,byte G,byte B,int Opacity,string Blend,GradientOverlay? Gradient = null,PatternOverlay? Pattern = null);
    private static StrokeEffect ReadStroke(Dictionary<string,object> effect)
    {
        string paint=effect.GetValueOrDefault("PntT") as string ?? "SClr";
        GradientOverlay? gradient=paint is "GrFl" or "gradientFill"?ReadGradient(effect):null;
        PatternOverlay? pattern=paint is "Ptrn" or "pattern"?ReadPattern(effect):null;
        if(gradient is null && pattern is null && paint is not ("SClr" or "solidColor"))throw new NotSupportedException("境界線の塗り形式が未対応です。");
        string position=(effect.GetValueOrDefault("Styl") as string ?? "OutF") switch { "OutF" or "outsetFrame"=>"outside", "InsF" or "insetFrame"=>"inside", "CtrF" or "centeredFrame"=>"center", _=>throw new NotSupportedException("境界線の位置が未対応です。") };
        if(effect.GetValueOrDefault("Clr ") is not Dictionary<string,object> color||!color.ContainsKey("Rd  "))throw new NotSupportedException("RGB以外の境界線は検証中です。");
        byte Component(string key)=>(byte)Math.Clamp((int)Math.Round(Convert.ToDouble(color[key])),0,255);
        string blend = EffectBlendMode(effect);
        double size=Convert.ToDouble(effect.GetValueOrDefault("Sz  ") ?? 1d);if(size<0||size>1000)throw new NotSupportedException("境界線の寸法が未対応です。");
        return new(size,position,Component("Rd  "),Component("Grn "),Component("Bl  "),(int)Math.Clamp(Math.Round(Convert.ToDouble(effect.GetValueOrDefault("Opct")??100d)*255/100),0,255),blend,gradient,pattern);
    }
    private Surface ApplyStrokes(Node node,Surface source,byte[] alpha,CancellationToken token)
    {
        var behind=source.Behind?.ToList() ?? new List<Surface>();
        foreach(var effect in node.Strokes.AsEnumerable().Reverse())
        {
            double outer=effect.Position=="inside"?0:effect.Position=="center"?effect.Size/2:effect.Size;
            double inner=effect.Position=="outside"?0:effect.Position=="center"?effect.Size/2:effect.Size;
            int padding=(int)Math.Ceiling(effect.Size)+2,width=source.W+padding*2,height=source.H+padding*2;
            byte[] color=[effect.R,effect.G,effect.B];
            var sample=effect.Gradient is null?null:GradientSampler(node,effect.Gradient,Math.Max(1,outer));
            var pattern=effect.Pattern is null?null:PatternSampler(node,effect.Pattern);
            if(outer>0)
            {
                var mask=EffectMask(alpha,source.W,source.H,padding,outer,0,false,token);
                var surface=new Surface(source.X-padding,source.Y-padding,width,height,new byte[checked(width*height*4)]) { EffectBlend=effect.Blend };
                for(int y=0;y<height;y++)
                {
                    token.ThrowIfCancellationRequested();
                    for(int x=0;x<width;x++)
                    {
                        int p=(y*width+x)*4,a=Mul((int)mask[y*width+x],effect.Opacity);if(a==0)continue;
                        int index=sample?.Invoke(surface.X+x,surface.Y+y)??0;
                        for(int c=0;c<3;c++)surface.Pixels[p+c]=effect.Gradient?.Table[index+c]??pattern?.Invoke(surface.X+x,surface.Y+y,c)??color[c];
                        surface.Pixels[p+3]=(byte)Mul(a,effect.Gradient?.Table[index+3]??pattern?.Invoke(surface.X+x,surface.Y+y,3)??255);
                    }
                }
                behind.Add(surface);
            }
            if(inner>0)
            {
                var mask=EffectMask(alpha,source.W,source.H,padding,inner,0,true,token);
                for(int y=0;y<source.H;y++)
                {
                    token.ThrowIfCancellationRequested();
                    for(int x=0;x<source.W;x++)
                    {
                        int p=(y*source.W+x)*4;if(!HasShapePixel(source,p))continue;
                        int index=sample?.Invoke(source.X+x,source.Y+y)??0;
                        int opacity=Mul(Mul((int)mask[(y+padding)*width+x+padding],effect.Opacity),effect.Gradient?.Table[index+3]??pattern?.Invoke(source.X+x,source.Y+y,3)??255);
                        byte Component(int c)=>effect.Gradient?.Table[index+c]??pattern?.Invoke(source.X+x,source.Y+y,c)??color[c];
                        CompositeInterior(source,p,[Component(0),Component(1),Component(2)],opacity,effect.Blend);
                    }
                }
            }
        }
        return source with { Behind=behind };
    }
}

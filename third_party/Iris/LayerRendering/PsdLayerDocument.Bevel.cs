namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private sealed record BevelEffect(string Style,double Size,double Depth,double Soften,double Angle,double Altitude,bool Global,bool Down,Overlay Highlight,Overlay Shadow,byte[]? Contour,PatternOverlay? Texture,double TextureDepth);
    private static BevelEffect ReadBevel(Dictionary<string,object> effect)
    {
        double N(string key,double fallback=0)=>Convert.ToDouble(effect.GetValueOrDefault(key)??fallback);
        if(effect.GetValueOrDefault("bvlT") is string technique && technique!="SfBL")throw new NotSupportedException("ベベルのハード／ソフトシゼルは検証中です。");
        byte[]? contour=null;
        if(effect.GetValueOrDefault("useShape") is true && effect.GetValueOrDefault("MpgS") is Dictionary<string,object> shape && shape.GetValueOrDefault("Crv ") is List<object> points)
        {
            var knots=points.Cast<Dictionary<string,object>>().ToArray();
            var xs=knots.Select(p=>Convert.ToDouble(p["Hrzn"])).ToArray();
            var ys=knots.Select(p=>Convert.ToDouble(p["Vrtc"])).ToArray();
            if(xs.Length<2 || xs.Zip(xs.Skip(1)).Any(pair=>pair.First>=pair.Second))throw new InvalidDataException("ベベルの輪郭点が不正です。");
            var curveTable=AdjustmentCurve(xs,ys);
            double range=Math.Clamp(N("Inpr",100),1,100);
            contour=Enumerable.Range(0,256).Select(i=>curveTable[AByte(i*100/range)]).ToArray();
        }
        var texture=effect.GetValueOrDefault("useTexture") is true ? ReadPattern(effect) : null;
        double textureDepth=N("textureDepth",100)/100*(effect.GetValueOrDefault("InvT") is true?-1:1);
        if(effect.GetValueOrDefault("TrnS") is Dictionary<string,object> curve && curve.GetValueOrDefault("Crv ") is List<object> pts && pts.Any(p=>p is not Dictionary<string,object> v||Convert.ToDouble(v.GetValueOrDefault("Hrzn"))!=Convert.ToDouble(v.GetValueOrDefault("Vrtc"))))throw new NotSupportedException("ベベルの光沢輪郭は検証中です。");
        string style=effect.GetValueOrDefault("bvlS") as string ?? "InrB";
        if(style is not ("InrB" or "OtrB" or "Embs" or "PlEb"))throw new NotSupportedException("境界線のエンボスは検証中です。");
        Overlay Paint(string prefix)
        {
            if(effect.GetValueOrDefault(prefix+"C") is not Dictionary<string,object> color)throw new NotSupportedException("ベベルの色形式が未対応です。");
            byte C(string key)=>(byte)Math.Clamp(Math.Round(Convert.ToDouble(color[key])),0,255);
            return new(C("Rd  "),C("Grn "),C("Bl  "),(int)Math.Clamp(Math.Round(N(prefix+"O",75)*255/100),0,255),EffectBlendMode(new() { ["Md  "]=effect.GetValueOrDefault(prefix+"M")??"Nrml" }));
        }
        double size=N("blur",5),depth=N("srgR",100),soften=N("Sftn");
        if(size<0||size>1000||depth<0||depth>1000||soften<0||soften>1000)throw new NotSupportedException("ベベルの寸法が上限を超えています。");
        return new(style,size,depth/100,soften,N("lagl",120),N("Lald",30),effect.GetValueOrDefault("uglg") is true,(effect.GetValueOrDefault("bvlD") as string)=="Out ",Paint("hgl"),Paint("sdw"),contour,texture,textureDepth);
    }
    private Surface ApplyBevel(Node node,Surface source,byte[] alpha,CancellationToken token)
    {
        var effect=node.Bevel!;
        int radius=Math.Max(1,(int)Math.Round(effect.Size/(effect.Style is "Embs" or "PlEb"?2:1))),padding=radius+3,width=source.W+padding*2,height=source.H+padding*2;
        var mask=EffectMask(alpha,source.W,source.H,padding,0,radius,false,token);
        var sampleTexture=effect.Texture is null?null:PatternSampler(node,effect.Texture);
        if(effect.Contour is not null || sampleTexture is not null)
        {
            for(int y=0;y<height;y++)
            {
                token.ThrowIfCancellationRequested();
                for(int x=0;x<width;x++)
                {
                    int q=y*width+x;
                    double level=effect.Contour is {} curve?curve[AByte(mask[q])]:mask[q];
                    if(sampleTexture is not null && level>0)
                    {
                        int tx=source.X+x-padding,ty=source.Y+y-padding;
                        double gray=(77*sampleTexture(tx,ty,0)+150*sampleTexture(tx,ty,1)+29*sampleTexture(tx,ty,2))/256d;
                        level+=level*(gray-127.5)*effect.TextureDepth/255;
                    }
                    mask[q]=level;
                }
            }
        }
        if(effect.Soften>0)mask=TentBlur(mask,width,height,Math.Max(1,(int)Math.Round(effect.Soften)),token);
        double angle=(effect.Global?_globalLightAngle:effect.Angle)*Math.PI/180,altitude=(effect.Global?_globalLightAltitude:effect.Altitude)*Math.PI/180;
        double lx=Math.Cos(angle)*Math.Cos(altitude),ly=-Math.Sin(angle)*Math.Cos(altitude),lz=Math.Sin(altitude);
        var highlight=new Surface(source.X-padding,source.Y-padding,width,height,new byte[checked(width*height*4)]) { EffectBlend=effect.Highlight.Blend };
        var shadow=new Surface(highlight.X,highlight.Y,width,height,new byte[highlight.Pixels.Length]) { EffectBlend=effect.Shadow.Blend };
        for(int y=1;y<height-1;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=1;x<width-1;x++)
            {
                int q=y*width+x;double gx=(mask[q-width+1]+2*mask[q+1]+mask[q+width+1]-mask[q-width-1]-2*mask[q-1]-mask[q+width-1])*radius*effect.Depth/2040,gy=(mask[q+width-1]+2*mask[q+width]+mask[q+width+1]-mask[q-width-1]-2*mask[q-width]-mask[q-width+1])*radius*effect.Depth/2040;
                int sx=x-padding,sy=y-padding;bool inside=(uint)sx<(uint)source.W&&(uint)sy<(uint)source.H;int p=inside?(sy*source.W+sx)*4:0,a=inside?alpha[sy*source.W+sx]:0;
                if(effect.Down || effect.Style=="PlEb" && a<128){gx=-gx;gy=-gy;}
                double light=(-gx*lx-gy*ly+lz)/Math.Sqrt(1+gx*gx+gy*gy);
                int hi=RoundedByte(Math.Max(0,light-lz)/Math.Max(1e-12,1-lz)*256),lo=RoundedByte(Math.Max(0,lz-light)/Math.Max(1e-12,lz)*256);
                if(inside && a>0 && effect.Style!="OtrB")
                {
                    if(lo>0)CompositeInterior(source,p,[effect.Shadow.R,effect.Shadow.G,effect.Shadow.B],Mul(lo,effect.Shadow.Opacity),effect.Shadow.Blend);
                    if(hi>0)CompositeInterior(source,p,[effect.Highlight.R,effect.Highlight.G,effect.Highlight.B],Mul(hi,effect.Highlight.Opacity),effect.Highlight.Blend);
                }
                if(effect.Style!="InrB" && a<255)
                {
                    highlight.Pixels[q*4]=effect.Highlight.R;highlight.Pixels[q*4+1]=effect.Highlight.G;highlight.Pixels[q*4+2]=effect.Highlight.B;highlight.Pixels[q*4+3]=(byte)Mul(Mul(hi,effect.Highlight.Opacity),255-a);
                    shadow.Pixels[q*4]=effect.Shadow.R;shadow.Pixels[q*4+1]=effect.Shadow.G;shadow.Pixels[q*4+2]=effect.Shadow.B;shadow.Pixels[q*4+3]=(byte)Mul(Mul(lo,effect.Shadow.Opacity),255-a);
                }
            }
        }
        if(effect.Style=="InrB")return source;
        var behind=source.Behind?.ToList()??new List<Surface>();behind.Add(shadow);behind.Add(highlight);return source with { Behind=behind };
    }
}

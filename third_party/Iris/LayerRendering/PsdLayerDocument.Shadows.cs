namespace LayerRendering;

public sealed partial class PsdLayerDocument
{
    private sealed record Shadow(byte R, byte G, byte B, int Opacity, string Blend, double Angle, bool GlobalAngle, double Distance, double Size, double Spread, bool Conceals, bool Glow = false, double Range = 50, bool Center = false, bool Precise = false, double Noise = 0, byte[]? Contour = null);
    private static Shadow ReadShadow(Dictionary<string, object> effect)
    {
        double Number(string key, double fallback = 0) => Convert.ToDouble(effect.GetValueOrDefault(key) ?? fallback);
        string blend = EffectBlendMode(effect);
        double noise = Math.Clamp(Number("Nose") / 100, 0, 1);
        byte[]? transfer = null;
        if (effect.TryGetValue("TrnS", out var contour) && contour is Dictionary<string, object> curve && curve.GetValueOrDefault("Crv ") is List<object> points)
        {
            var knots = points.Cast<Dictionary<string,object>>().ToArray();
            var x = knots.Select(p => Convert.ToDouble(p["Hrzn"])).ToArray();
            var y = knots.Select(p => Convert.ToDouble(p["Vrtc"])).ToArray();
            if (!x.SequenceEqual(y))
            {
                if (x.Length < 2 || x.Zip(x.Skip(1)).Any(v => v.First > v.Second))
                    throw new InvalidDataException("シャドウの輪郭点が不正です。");
                if (x.Distinct().Count() == x.Length && !knots.Any(p => p.GetValueOrDefault("Cnty") is true))
                    transfer = AdjustmentCurve(x, y);
                else
                {
                    transfer = new byte[256];
                    int left = 0;
                    for (int i=0;i<transfer.Length;i++)
                    {
                        while (left+1 < x.Length && x[left+1] <= i) left++;
                        double t = left+1 == x.Length ? 0 : Math.Clamp((i-x[left]) / Math.Max(double.Epsilon,x[left+1]-x[left]),0,1);
                        transfer[i] = AByte(y[left] + t*(y[Math.Min(left+1,y.Length-1)]-y[left]));
                    }
                }
            }
        }
        if (effect.GetValueOrDefault("Clr ") is not Dictionary<string, object> color) throw new NotSupportedException("シャドウの色形式が未対応です。");
        byte Component(string name) => (byte)Math.Clamp((int)Math.Round(Convert.ToDouble(color[name])), 0, 255);
        double size = Number("blur"), distance = Number("Dstn"), spread = Number("Ckmt");
        if (size < 0 || size > 1000 || distance < 0 || distance > 10000 || spread < 0 || spread > 100) throw new NotSupportedException("シャドウの寸法が上限を超えています。");
        return new(Component("Rd  "), Component("Grn "), Component("Bl  "), (int)Math.Clamp(Math.Round(Number("Opct", 100) * 255 / 100), 0, 255), blend, Number("lagl", 120), effect.GetValueOrDefault("uglg") is true, distance, size, spread, effect.GetValueOrDefault("layerConceals") is not false, Noise:noise, Contour:transfer);
    }
    private static Shadow ReadGlow(Dictionary<string,object> effect)
    {
        string technique=effect.GetValueOrDefault("GlwT") as string ?? "SfBL";
        if(technique is not ("SfBL" or "softMatte" or "PrBL" or "preciseMatte"))throw new NotSupportedException("光彩の精細方式は検証中です。");
        if(effect.ContainsKey("Grad"))throw new NotSupportedException("グラデーション光彩は検証中です。");
        double range=Convert.ToDouble(effect.GetValueOrDefault("Inpr") ?? 50d);
        if(range<=0||range>100)throw new NotSupportedException("光彩の範囲が未対応です。");
        var shadow=ReadShadow(effect);
        return shadow with { Glow=true, Precise=technique is "PrBL" or "preciseMatte", Range=range, Center=(effect.GetValueOrDefault("glwS") as string) is "SrcC" or "centerGlow" };
    }
    private static double[] EffectMask(byte[] alpha,int sourceWidth,int sourceHeight,int padding,double spread,int blur,bool inverse,CancellationToken token)
    {
        int width=sourceWidth+padding*2,height=sourceHeight+padding*2;ValidateSize(width,height);
        var mask=new double[checked(width*height)];if(inverse)Array.Fill(mask,255d);
        for(int y=0;y<sourceHeight;y++)for(int x=0;x<sourceWidth;x++)mask[(y+padding)*width+x+padding]=inverse?255-alpha[y*sourceWidth+x]:alpha[y*sourceWidth+x];
        if(spread>0)
        {
            var expanded=new double[mask.Length];
            int stride=width+1;
            var occupied=new int[checked(stride*(height+1))];
            for(int y=0;y<height;y++)
            {
                token.ThrowIfCancellationRequested(); int count=0;
                for(int x=0;x<width;x++) { if(mask[y*width+x]!=0)count++; occupied[(y+1)*stride+x+1]=occupied[y*stride+x+1]+count; }
            }
            int extent=(int)Math.Ceiling(spread)+1;
            var offsets=new List<(int X,int Y,int Adjustment)>();
            for(int y=-extent;y<=extent;y++)for(int x=-extent;x<=extent;x++)
            {
                int adjustment=(int)((spread-Math.Sqrt((double)x*x+(double)y*y))*255);
                if(adjustment>-255)offsets.Add((x,y,adjustment));
            }
            var ordered=offsets.OrderByDescending(offset=>offset.Adjustment).ToArray();
            Parallel.For(0,height,new ParallelOptions { CancellationToken=token,MaxDegreeOfParallelism=8 },y=>
            {
                for(int x=0;x<width;x++)
                {
                    double maximum=mask[y*width+x];
                    int left=Math.Max(0,x-extent),right=Math.Min(width,x+extent+1),top=Math.Max(0,y-extent),bottom=Math.Min(height,y+extent+1);
                    if(occupied[bottom*stride+right]-occupied[top*stride+right]-occupied[bottom*stride+left]+occupied[top*stride+left]==0)continue;
                    foreach(var offset in ordered)
                    {
                        if(maximum>=255)break;
                        int xx=x+offset.X,yy=y+offset.Y;
                        if((uint)xx>=(uint)width||(uint)yy>=(uint)height)continue;
                        double value=mask[yy*width+xx];if(value==0)continue;
                        maximum=Math.Max(maximum,value+offset.Adjustment);
                    }
                    expanded[y*width+x]=Math.Clamp(maximum,0,255);
                }
            });
            mask=expanded;
        }
        return blur>0?TentBlur(mask,width,height,blur,token):mask;
    }
    private static int EffectAlpha(double value, Shadow effect, int x, int y)
    {
        if (effect.Glow) value = Math.Min(255, value*255/Math.Max(1,Math.Floor(effect.Range*256/100)));
        if (effect.Contour is {} table && value > 0) value = table[AByte(value)];
        if (effect.Noise > 0 && value > 0 && value < 255)
        {
            int grain = DissolveThreshold(x,y) < value ? 255 : 0;
            value += effect.Noise*(grain-value);
        }
        return AByte(value);
    }
    private void ApplyInnerEffects(Node node,Surface source,byte[] alpha,CancellationToken token)
    {
        foreach(var effect in node.InnerEffects.AsEnumerable().Reverse())
        {
            int spread=(int)Math.Round(effect.Size*effect.Spread/100),blur=(int)Math.Round(effect.Size-spread);if(blur>0&&!effect.Precise)blur=Math.Max(2,blur);
            double angle=(effect.GlobalAngle?_globalLightAngle:effect.Angle)*Math.PI/180;
            int dx=(int)Math.Round(-Math.Cos(angle)*effect.Distance),dy=(int)Math.Round(Math.Sin(angle)*effect.Distance);
            int padding=spread+blur+Math.Max(Math.Abs(dx),Math.Abs(dy))+2,width=source.W+padding*2;
            var mask=effect.Precise?PreciseGlowMask(alpha,source.W,source.H,padding,spread,blur,!effect.Center,token):EffectMask(alpha,source.W,source.H,padding,spread,blur,!effect.Center,token);
            byte[] color=[effect.R,effect.G,effect.B];
            for(int y=0;y<source.H;y++)
            {
                token.ThrowIfCancellationRequested();
                for(int x=0;x<source.W;x++)
                {
                    int p=(y*source.W+x)*4;if(!HasShapePixel(source,p))continue;
                    int opacity=Mul(EffectAlpha(mask[(y+padding-dy)*width+x+padding-dx],effect,source.X+x,source.Y+y),effect.Opacity);
                    CompositeInterior(source,p,color,opacity,effect.Blend);
                }
            }
        }
    }
    private Surface ApplyShadows(Node node, Surface source, byte[] alpha, CancellationToken token)
    {
        var surfaces = new List<Surface>();
        foreach (var shadow in node.Shadows.Where(effect=>!effect.Glow).Reverse().Concat(node.Shadows.Where(effect=>effect.Glow).Reverse()))
        {
            int spread = (int)Math.Round(shadow.Size * shadow.Spread / 100);
            int blur = (int)Math.Round(shadow.Size - spread);
            if (blur > 0 && !shadow.Precise) blur = Math.Max(2, blur);
            int padding = spread + blur + 2;
            double angle = (shadow.GlobalAngle ? _globalLightAngle : shadow.Angle) * Math.PI / 180;
            int dx = (int)Math.Round(-Math.Cos(angle) * shadow.Distance), dy = (int)Math.Round(Math.Sin(angle) * shadow.Distance);
            int width = source.W + 2 * padding, height = source.H + 2 * padding;
            ValidateSize(width, height);
            var mask = shadow.Precise?PreciseGlowMask(alpha,source.W,source.H,padding,spread,blur,false,token):EffectMask(alpha,source.W,source.H,padding,spread,blur,false,token);
            int sx = source.X - padding + dx, sy = source.Y - padding + dy;
            var result = new Surface(sx, sy, width, height, new byte[checked(width * height * 4)]) { EffectBlend = shadow.Blend };
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < width; x++)
                {
                    int a = EffectAlpha(mask[y*width+x],shadow,sx+x,sy+y);
                    int ox = sx+x-source.X, oy = sy+y-source.Y;
                    if (shadow.Conceals && node.Fill != 255 && ox>=0 && oy>=0 && ox<source.W && oy<source.H)
                    {
                        int original = alpha[oy*source.W+ox], filled = source.FillShapeAlpha is null?source.Pixels[(oy*source.W+ox)*4+3]:Mul(original,source.Pixels[(oy*source.W+ox)*4+3]);
                        a = filled == 255 ? 0 : (a*(255-original)+(255-filled)/2)/(255-filled);
                    }
                    a = Mul(a,shadow.Opacity);
                    if (a == 0) continue;
                    int p = (y * width + x) * 4;
                    result.Pixels[p]=shadow.R; result.Pixels[p+1]=shadow.G; result.Pixels[p+2]=shadow.B; result.Pixels[p+3]=(byte)a;
                }
            }
            surfaces.Add(result);
        }
        return source with { Behind = surfaces };
    }
    private static double[] TentBlur(double[] input, int width, int height, int radius, CancellationToken token)
    {
        var horizontal = new double[input.Length]; var output = new double[input.Length];
        double total = (double)radius*radius*radius*radius;
        Parallel.For(0,height,new ParallelOptions { CancellationToken=token, MaxDegreeOfParallelism=8 },y=>
        {
            int row=y*width;
            double At(int x)=>(uint)x<(uint)width?input[row+x]:0;
            double sum=0,left=At(0),right=0;
            for(int k=0;k<radius;k++)sum+=At(k)*(radius-k);
            for(int k=1;k<=radius;k++)right+=At(k);
            for(int x=0;x<width;x++)
            {
                horizontal[row+x]=sum;
                sum+=right-left;
                left+=At(x+1)-At(x-radius+1);
                right+=At(x+radius+1)-At(x+1);
            }
        });
        Parallel.For(0,width,new ParallelOptions { CancellationToken=token, MaxDegreeOfParallelism=8 },x=>
        {
            double At(int y)=>(uint)y<(uint)height?horizontal[y*width+x]:0;
            double sum=0,left=At(0),right=0;
            for(int k=0;k<radius;k++)sum+=At(k)*(radius-k);
            for(int k=1;k<=radius;k++)right+=At(k);
            for(int y=0;y<height;y++)
            {
                output[y*width+x]=sum/total;
                sum+=right-left;
                left+=At(y+1)-At(y-radius+1);
                right+=At(y+radius+1)-At(y+1);
            }
        });
        return output;
    }
}

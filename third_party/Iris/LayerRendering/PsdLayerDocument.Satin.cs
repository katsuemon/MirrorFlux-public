namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private sealed record SatinEffect(Shadow Settings,bool Invert);
    private void ApplySatin(Node node,Surface source,byte[] alpha,CancellationToken token)
    {
        foreach(var satin in node.Satins.AsEnumerable().Reverse())
        {
            var effect=satin.Settings;
            int blur=(int)Math.Round(effect.Size);if(blur>0)blur=Math.Max(2,blur);
            double angle=effect.Angle*Math.PI/180;
            int dx=(int)Math.Round(-Math.Cos(angle)*effect.Distance),dy=(int)Math.Round(Math.Sin(angle)*effect.Distance);
            int padding=blur+Math.Max(Math.Abs(dx),Math.Abs(dy))+2,width=source.W+padding*2;
            var mask=EffectMask(alpha,source.W,source.H,padding,0,blur,false,token);
            byte[] color=[effect.R,effect.G,effect.B];
            for(int y=0;y<source.H;y++)
            {
                token.ThrowIfCancellationRequested();
                for(int x=0;x<source.W;x++)
                {
                    int p=(y*source.W+x)*4;if(!HasShapePixel(source,p))continue;
                    double a=mask[(y+padding-dy)*width+x+padding-dx],b=mask[(y+padding+dy)*width+x+padding+dx];
                    double amount=Math.Abs(a-b);if(satin.Invert)amount=255-amount;
                    int opacity=Mul((int)Math.Clamp(Math.Floor(amount+1e-10),0,255),effect.Opacity);
                    CompositeInterior(source,p,color,opacity,effect.Blend);
                }
            }
        }
    }
}

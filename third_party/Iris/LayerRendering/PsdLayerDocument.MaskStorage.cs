namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private static void FeatherMask(byte[] pixels, int width, int height, double sigma, byte outside,
        bool extendLeft, bool extendTop, bool extendRight, bool extendBottom, CancellationToken token)
    {
        var scratch = new byte[pixels.Length];
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 8 };
        int lower = Math.Max(0, (int)Math.Floor((Math.Sqrt(4*sigma*sigma+1)-1)/2));
        double lowVariance = lower*(lower+1)/3d;
        double highVariance = (lower+1)*(lower+2)/3d;
        int widePasses = Math.Clamp((int)Math.Round((sigma*sigma-3*lowVariance)/(highVariance-lowVariance)),0,3);
        double[]? kernel = null;
        if (sigma < 5)
        {
            int radius = (int)Math.Ceiling(sigma*3);
            kernel = Enumerable.Range(-radius,2*radius+1).Select(x=>Math.Exp(-0.5*x*x/(sigma*sigma))).ToArray();
            double sum = kernel.Sum();
            for (int i=0;i<kernel.Length;i++) kernel[i]/=sum;
        }
        void BlurLine(byte[] source, byte[] dest, int start, int length, int stride, int radius, bool extendStart, bool extendEnd)
        {
            int Sample(int pos) => pos<0 ? (extendStart?source[start]:outside)
                : pos>=length ? (extendEnd?source[start+(length-1)*stride]:outside) : source[start+pos*stride];
            if (kernel is not null)
            {
                for (int x=0;x<length;x++)
                {
                    double value=0;
                    for (int i=0;i<kernel.Length;i++) value+=kernel[i]*Sample(x+i-radius);
                    dest[start+x*stride]=AByte(value);
                }
                return;
            }
            int count=2*radius+1, sum=radius*Sample(-1);
            for(int i=0;i<=radius;i++) sum+=Sample(i);
            for(int i=0;i<length;i++)
            {
                dest[start+i*stride]=(byte)((sum+count/2)/count);
                sum+=Sample(i+radius+1)-Sample(i-radius);
            }
        }
        for(int pass=0;pass<(kernel is null?3:1);pass++)
        {
            int radius=kernel?.Length/2 ?? (lower+(pass<widePasses?1:0));
            Parallel.For(0,height,options,y=>BlurLine(pixels,scratch,y*width,width,1,radius,extendLeft,extendRight));
            Parallel.For(0,width,options,x=>BlurLine(scratch,pixels,x,height,width,radius,extendTop,extendBottom));
        }
    }
    private void EnsureMaskLoaded(Node node,CancellationToken token)
    {
        if (node.VectorData is {} data)
        {
            node.VectorCoverage = RasterizeVectorMask(data, node.ShapeBounds, token);
            node.VectorData = null;
        }
        if (node.MaskLoaded) return;
        EnsurePixelMaskLoaded(node, token);
        if (node.VectorCoverage is { Outside: 0 } vector)
        {
            var bounds = node.MaskBounds;
            node.MaskBounds = (Math.Max(vector.X,bounds?.Left ?? 0), Math.Max(vector.Y,bounds?.Top ?? 0),
                Math.Min(vector.X+vector.W,bounds?.Right ?? Width), Math.Min(vector.Y+vector.H,bounds?.Bottom ?? Height));
        }
    }
    private void EnsurePixelMaskLoaded(Node node, CancellationToken token)
    {
        if(node.Mask is null||(node.MaskFlags&2)!=0){node.Mask=null;node.MaskLoaded=true;return;}
        var reader=new Reader(_source!);reader.Position=node.ChannelPosition;
        byte[] mask=node.Mask;
        int maskX=node.MaskX, maskY=node.MaskY, maskWidth=node.MaskW, maskHeight=node.MaskH;
        (int Left,int Top,int Right,int Bottom)? bounds=null;
        foreach(var channel in node.Channels)
        {
            long end=reader.End(channel.Length);
            if(channel.Id==-2 && channel.Length>=2 && node.MaskW>0 && node.MaskH>0 && node.MaskFeather==0 && (long)node.MaskW*node.MaskH<=150_000_000)
            {
                mask=ReadChannel(reader,node.MaskW,node.MaskH,_psb,end,token);
                break;
            }
            if(channel.Id==-2 && channel.Length>=2 && node.MaskW>0 && node.MaskH>0)
            {
                int x=node.MaskX, y=node.MaskY, w=node.MaskW, h=node.MaskH;
                int padding=3*(int)Math.Ceiling(node.MaskFeather);
                // A feather also affects pixels lying just outside the stored rectangle.
                long left=(long)x-padding, top=(long)y-padding, right=(long)x+w+padding, bottom=(long)y+h+padding;
                if (x>=0 && x<Width) left=Math.Max(0,left);
                if (y>=0 && y<Height) top=Math.Max(0,top);
                if ((long)x+w<=Width && (long)x+w>0) right=Math.Min(Width,right);
                if ((long)y+h<=Height && (long)y+h>0) bottom=Math.Min(Height,bottom);
                if ((right-left)*(bottom-top)>150_000_000)
                {
                    left=Math.Max(left,-padding); top=Math.Max(top,-padding);
                    right=Math.Min(right,(long)Width+padding); bottom=Math.Min(bottom,(long)Height+padding);
                }
                int newW=checked((int)Math.Max(0,right-left)), newH=checked((int)Math.Max(0,bottom-top));
                ValidateSize(newW,newH);
                mask=new byte[checked(newW*newH)];
                Array.Fill(mask,(byte)node.MaskDefault);
                int srcX=(int)Math.Clamp(left-x,0,w),srcY=(int)Math.Clamp(top-y,0,h);
                int copyW=Math.Max(0,(int)Math.Clamp(right-x,0,w)-srcX),copyH=Math.Max(0,(int)Math.Clamp(bottom-y,0,h)-srcY);
                if(copyW>0 && copyH>0)
                {
                    var pixels=ReadChannelRegion(reader,w,h,srcX,srcY,copyW,copyH,end,token);
                    for(int row=0;row<copyH;row++)
                        pixels.AsSpan(row*copyW,copyW).CopyTo(mask.AsSpan(checked((int)((y+(long)srcY+row-top)*newW+x+(long)srcX-left)),copyW));
                }
                if(node.MaskFeather>0.001 && mask.Length>0)
                    FeatherMask(mask,newW,newH,node.MaskFeather,(byte)node.MaskDefault,left==0,top==0,right==Width,bottom==Height,token);
                maskX=checked((int)left);maskY=checked((int)top);maskWidth=newW;maskHeight=newH;
                break;
            }
            reader.Position=end;
        }
        if(mask.Length!=checked(maskWidth*maskHeight))throw new InvalidDataException("マスク画像の寸法が不正です。");
        bool inverse=(node.MaskFlags&4)!=0;int outside=inverse?255-node.MaskDefault:node.MaskDefault;
        if(outside==255&&mask.AsSpan().IndexOfAnyExcept(inverse?(byte)0:(byte)255)<0){node.Mask=null;node.MaskLoaded=true;return;}
        if(outside==0 && node.MaskDensity==255)
        {
            int left=maskWidth,top=maskHeight,right=0,bottom=0;byte clear=inverse?(byte)255:(byte)0;
            for(int y=0;y<maskHeight;y++)
            {
                token.ThrowIfCancellationRequested();var row=mask.AsSpan(y*maskWidth,maskWidth);int first=row.IndexOfAnyExcept(clear);
                if(first>=0){left=Math.Min(left,first);top=Math.Min(top,y);right=Math.Max(right,row.LastIndexOfAnyExcept(clear)+1);bottom=y+1;}
            }
            if(right<=left||bottom<=top){left=top=right=bottom=0;}
            bounds=(maskX+left,maskY+top,maskX+right,maskY+bottom);
            int width=right-left,height=bottom-top;
            if(width*(long)height<mask.Length/2)
            {
                var cropped=new byte[checked(width*height)];
                for(int y=0;width>0&&y<height;y++){token.ThrowIfCancellationRequested();mask.AsSpan((y+top)*maskWidth+left,width).CopyTo(cropped.AsSpan(y*width));}
                maskX+=left;maskY+=top;maskWidth=width;maskHeight=height;mask=cropped;
            }
        }
        node.MaskX=maskX;node.MaskY=maskY;node.MaskW=maskWidth;node.MaskH=maskHeight;
        node.MaskBounds=bounds;
        node.Mask=mask;node.MaskLoaded=true;
    }
}

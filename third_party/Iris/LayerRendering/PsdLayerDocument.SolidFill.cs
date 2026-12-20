namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private void LoadGeneratedFill(Node node,Surface? region,CancellationToken token)
    {
        int x0=0,y0=0,x1=Width,y1=Height;
        if(node.MaskBounds is {} bounds){x0=Math.Clamp(bounds.Left,0,Width);y0=Math.Clamp(bounds.Top,0,Height);x1=Math.Clamp(bounds.Right,0,Width);y1=Math.Clamp(bounds.Bottom,0,Height);}
        if(region is not null){x0=Math.Max(x0,region.X);y0=Math.Max(y0,region.Y);x1=Math.Min(x1,region.X+region.W);y1=Math.Min(y1,region.Y+region.H);}
        int width=Math.Max(0,x1-x0),height=Math.Max(0,y1-y0);
        if(node.Loaded&&x0>=node.PixelX&&y0>=node.PixelY&&x1<=node.PixelX+node.PixelW&&y1<=node.PixelY+node.PixelH){_pixelCache.Remove(node);_pixelCache.AddLast(node);return;}
        if(node.Pixels is not null){_pixelCacheBytes-=node.Pixels.LongLength;_pixelCache.Remove(node);node.Pixels=null;}
        node.Loaded=false;
        var pixels=new byte[checked(width*height*4)];var color=node.GeneratedFillColor!;
        for(int y=0;y<height;y++){token.ThrowIfCancellationRequested();for(int x=0;x<width;x++){int p=(y*width+x)*4;pixels[p]=color[0];pixels[p+1]=color[1];pixels[p+2]=color[2];pixels[p+3]=255;}}
        while(_pixelCache.First is not null&&_pixelCacheBytes+pixels.LongLength>256L*1024*1024)
        {
            var old=_pixelCache.First.Value;_pixelCache.RemoveFirst();_pixelCacheBytes-=old.Pixels!.LongLength;old.Pixels=null;old.Loaded=false;
        }
        node.Pixels=pixels;node.PixelX=x0;node.PixelY=y0;node.PixelW=width;node.PixelH=height;node.Loaded=true;node.Opaque=true;
        _pixelCacheBytes+=pixels.LongLength;_pixelCache.AddLast(node);
    }
}

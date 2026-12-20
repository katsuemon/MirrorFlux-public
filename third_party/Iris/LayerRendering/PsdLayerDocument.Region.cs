namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private byte[]? RenderChangedRegion(string key,Dictionary<string,bool> states,CancellationToken token)
    {
        if(_cacheOrder.Count==0)return null;
        string previousKey=_cacheOrder.Last();
        if(!_renderCache.TryGetValue(previousKey,out var previous))return null;
        var changed=new HashSet<string>();
        for(int i=0;i<Layers.Count;i++)if(key[i]!=previousKey[i])changed.Add(Layers[i].Id);
        int left=Width,top=Height,right=0,bottom=0;bool full=false;
        void Visit(Node node,bool unsafeParent)
        {
            bool effects=node.Shadows.Count+node.InnerEffects.Count+node.Strokes.Count+node.Satins.Count>0||node.Bevel is not null;
            if(changed.Contains(node.Id))
            {
                if(unsafeParent||effects||node.Section!=0||node.Adjustment is not null){full=true;return;}
                int x=node.X,y=node.Y,w=node.W,h=node.H;
                if(node.MaskLoaded&&node.MaskBounds is {} mask){x=Math.Max(x,mask.Left);y=Math.Max(y,mask.Top);w=Math.Max(0,Math.Min(node.X+node.W,mask.Right)-x);h=Math.Max(0,Math.Min(node.Y+node.H,mask.Bottom)-y);}
                if(w>0&&h>0){left=Math.Min(left,Math.Clamp(x,0,Width));top=Math.Min(top,Math.Clamp(y,0,Height));right=Math.Max(right,Math.Clamp(x+w,0,Width));bottom=Math.Max(bottom,Math.Clamp(y+h,0,Height));}
            }
            foreach(var child in node.Children)Visit(child,unsafeParent||effects);
        }
        foreach(var node in _roots)Visit(node,false);
        if(full)return null;
        if(right<=left||bottom<=top)return previous;
        int width=right-left,height=bottom-top;
        if((long)width*height>(long)Width*Height/3)return null;
        var region=new Surface(left,top,width,height,new byte[checked(width*height*4)]);
        RenderNodes(_roots,region,states,token);
        token.ThrowIfCancellationRequested();
        var result=(byte[])previous.Clone();
        for(int y=0;y<height;y++)region.Pixels.AsSpan(y*width*4,width*4).CopyTo(result.AsSpan(((y+top)*Width+left)*4,width*4));
        return result;
    }
}

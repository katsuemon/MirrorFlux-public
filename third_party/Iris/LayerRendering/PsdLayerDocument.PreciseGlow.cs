namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private static double[] PreciseGlowMask(byte[] alpha,int sourceWidth,int sourceHeight,int padding,int spread,int blur,bool inverse,CancellationToken token)
    {
        int width=sourceWidth+2*padding,height=sourceHeight+2*padding;ValidateSize(width,height);
        var distance=new double[checked(width*height)];Array.Fill(distance,inverse?0:1e12);
        for(int y=0;y<sourceHeight;y++)for(int x=0;x<sourceWidth;x++)
        {
            int a=inverse?255-alpha[y*sourceWidth+x]:alpha[y*sourceWidth+x];
            distance[(y+padding)*width+x+padding]=a==0?1e12:1-a/255d;
        }
        double diagonal=Math.Sqrt(2),knight=Math.Sqrt(5);
        (int X,int Y,double Weight)[] offsets=[(-1,0,1),(-1,-1,diagonal),(0,-1,1),(1,-1,diagonal),(-2,-1,knight),(2,-1,knight),(-1,-2,knight),(1,-2,knight)];
        for(int pass=0;pass<2;pass++)
        {
            int direction=pass==0?1:-1;
            for(int row=0;row<height;row++)
            {
                token.ThrowIfCancellationRequested();int y=pass==0?row:height-1-row;
                for(int col=0;col<width;col++)
                {
                    int x=pass==0?col:width-1-col,p=y*width+x;double value=distance[p];
                    foreach(var offset in offsets)
                    {
                        int xx=x+direction*offset.X,yy=y+direction*offset.Y;
                        if((uint)xx<(uint)width&&(uint)yy<(uint)height)value=Math.Min(value,distance[yy*width+xx]+offset.Weight);
                    }
                    distance[p]=value;
                }
            }
        }
        Parallel.For(0,height,new ParallelOptions{CancellationToken=token,MaxDegreeOfParallelism=8},y=>
        {
            for(int x=0;x<width;x++){int p=y*width+x;distance[p]=127.5*Math.Clamp(1-(distance[p]-spread)/(blur+1),0,1);}
        });
        return distance;
    }
}

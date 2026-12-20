namespace Iris.Imaging;

internal sealed partial class WebpVp8Reader
{
    private static byte Clip(int v) => (byte)Math.Clamp(v,0,255);
    private static void Walsh(Span<int> block)
    {
        for (int pass=0;pass<2;pass++)
        {
            int step=pass==0 ? 4 : 1;
            for(int i=0;i<4;i++)
            {
                int p=pass==0 ? i : i*4;
                int a=block[p], b=block[p+step], c=block[p+2*step], d=block[p+3*step];
                block[p]=a+d+b+c;
                block[p+step]=a-d+b-c;
                block[p+2*step]=a+d-b-c;
                block[p+3*step]=a-d-b+c;
            }
        }
        for(int i=0;i<16;i++) block[i]=(block[i]+3)>>3;
    }

    private static void AddTransform(byte[] plane,int stride,int x,int y,Span<int> block)
    {
        for (int pass=0;pass<2;pass++)
        {
            int step=pass==0 ? 4 : 1;
            for(int i=0;i<4;i++)
            {
                int p=pass==0 ? i : i*4;
                int a=block[p]+block[p+2*step], b=block[p]-block[p+2*step];
                int u=block[p+step], v=block[p+3*step];
                int c=(u*35468>>16)-v-(v*20091>>16);
                int d=u+(u*20091>>16)+(v*35468>>16);
                block[p]=a+d; block[p+step]=b+c; block[p+2*step]=b-c; block[p+3*step]=a-d;
            }
        }
        for(int j=0;j<16;j++)
        {
            int pos=(y+j/4)*stride+x+(j&3);
            plane[pos]=Clip(plane[pos]+((block[j]+4)>>3));
        }
    }

    private static void PredictSquare(byte[] plane,int stride,int x,int y,int size,int mode)
    {
        int basePos=y*stride+x, dc=128, sum=0, n=0;
        if(mode==0)
        {
            if(y>0){ for(int i=0;i<size;i++) sum+=plane[basePos-stride+i]; n+=size; }
            if(x>0){ for(int i=0;i<size;i++) sum+=plane[basePos+stride*i-1]; n+=size; }
            if(n!=0) dc=(sum+n/2)/n;
        }
        int corner=y==0 ? 127 : x==0 ? 129 : plane[basePos-stride-1];
        for(int j=0;j<size;j++)
        {
            int left=x==0 ? 129 : plane[basePos+j*stride-1];
            for(int i=0;i<size;i++)
            {
                int top=y==0 ? 127 : plane[basePos-stride+i];
                plane[basePos+j*stride+i]=mode switch {0=>(byte)dc,1=>(byte)top,2=>(byte)left,_=>Clip(top+left-corner)};
            }
        }
    }

    private static int Avg(int a,int b)=>(a+b+1)>>1;
    private static int Avg(int a,int b,int c)=>(a+2*b+c+2)>>2;
    private static int Direction(ReadOnlySpan<int> border,int t)
    {
        if(t<0) return Avg(border[4+t], border[5+t], border[6+t]);
        int p=4+t/2;
        return (t&1)==0 ? Avg(border[p],border[p+1]) : Avg(border[p],border[p+1],border[p+2]);
    }

    private static void PredictFour(byte[] plane,int stride,int x,int y,int mode)
    {
        Span<int> edge=stackalloc int[14], transposed=stackalloc int[14];
        int p=y*stride+x;
        edge[4]=y==0 ? 127 : x==0 ? 129 : plane[p-stride-1];
        for(int i=0;i<4;i++)
            edge[3-i]=x==0 ? 129 : plane[p+i*stride-1];
        for(int i=0;i<8;i++)
        {
            int sy=y-1, sx=x+i;
            if((x&15)==12 && i>=4) sy=(y&~15)-1;
            edge[5+i]=sy<0 ? 127 : plane[sy*stride+Math.Min(stride-1,sx)];
        }
        edge[13]=edge[12];
        for(int i=0;i<=8;i++) transposed[i]=edge[8-i];
        transposed[9..].Fill(edge[0]);
        int dc=(4+edge[0]+edge[1]+edge[2]+edge[3]+edge[5]+edge[6]+edge[7]+edge[8])/8;
        for(int j=0;j<4;j++)
            for(int i=0;i<4;i++)
            {
                int a=5+i, b=3-j, d=4+i-j, sw=5+i+j;
                int u=3-Math.Min(3,j+i/2), v=5+i+j/2;
                plane[p+j*stride+i]=mode switch
                {
                    0=>(byte)dc, 1=>Clip(edge[a]+edge[b]-edge[4]),
                    2=>(byte)Avg(edge[a-1],edge[a],edge[a+1]),
                    3=>(byte)Avg(edge[b+1],edge[b],edge[Math.Max(0,b-1)]),
                    4=>(byte)Avg(edge[sw],edge[sw+1],edge[sw+2]),
                    5=>(byte)Avg(edge[d-1],edge[d],edge[d+1]),
                    6=>(byte)Direction(edge,2*i-j),
                    7 when i==3 && j>=2 => (byte)Avg(edge[7+j],edge[8+j],edge[9+j]),
                    7=>(byte)((j&1)==0 ? Avg(edge[v],edge[v+1]) : Avg(edge[v],edge[v+1],edge[v+2])),
                    8=>(byte)Direction(transposed,2*j-i),
                    _=>(byte)((i&1)==0 ? Avg(edge[u],edge[Math.Max(0,u-1)]) : Avg(edge[u],edge[Math.Max(0,u-1)],edge[Math.Max(0,u-2)]))
                };
            }
    }

    private uint[] ToRgb(CancellationToken token)
    {
        var pixels=new uint[checked(width*height)];
        int chromaStride=columns*8, cw=(width+1)/2, ch=(height+1)/2;
        for(int y=0;y<height;y++)
        {
            token.ThrowIfCancellationRequested();
            int cy=y/2, ny=Math.Clamp(cy+((y&1)==0 ? -1 : 1),0,ch-1);
            for(int x=0;x<width;x++)
            {
                int cx=x/2, nx=Math.Clamp(cx+((x&1)==0 ? -1 : 1),0,cw-1);
                int Sample(byte[] plane) => (9*plane[cy*chromaStride+cx]+3*(plane[cy*chromaStride+nx]+plane[ny*chromaStride+cx])+plane[ny*chromaStride+nx]+8)>>4;
                int lum=(yPlane[y*columns*16+x]*19077)>>8, u=Sample(uPlane), v=Sample(vPlane);
                int red=Clip((lum+(26149*v>>8)-14234)>>6);
                int green=Clip((lum-(6419*u>>8)-(13320*v>>8)+8708)>>6);
                int blue=Clip((lum+(33050*u>>8)-17685)>>6);
                pixels[y*width+x]=0xff000000u|(uint)(red<<16|green<<8|blue);
            }
        }
        return pixels;
    }

    private void FilterPlanes(CancellationToken token)
    {
        if(filterLevel==0 && strength.All(s=>s==0) && refDelta==0 && subDelta==0) return;
        for(int my=0;my<rows;my++)
        {
            token.ThrowIfCancellationRequested();
            for(int mx=0;mx<columns;mx++)
            {
                var filter=filters[my*columns+mx];
                if(filter.Level==0) continue;
                int inner=filter.Level;
                if(sharpness!=0) inner=Math.Min(inner>>(sharpness>4?2:1),9-sharpness);
                inner=Math.Max(1,inner);
                int limit=2*filter.Level+inner, hev=filter.Level>=40 ? 2 : filter.Level>=15 ? 1 : 0;
                void Plane(byte[] plane,int n)
                {
                    int stride=columns*n, p=my*n*stride+mx*n;
                    for(int direction=0;direction<2;direction++)
                    {
                        int step=direction==0 ? 1 : stride, along=direction==0 ? stride : 1;
                        if((direction==0 ? mx : my)>0) Edge(plane,p,step,along,n,true,limit+4,inner,hev);
                        if(filter.Inner)
                            for(int d=4;d<n;d+=4) Edge(plane,p+d*step,step,along,n,false,limit,inner,hev);
                    }
                }
                Plane(yPlane,16);
                if(!simpleFilter){ Plane(uPlane,8); Plane(vPlane,8); }
            }
        }
    }

    private void Edge(byte[] plane,int p,int step,int along,int count,bool outer,int limit,int inner,int hev)
    {
        for(int i=0;i<count;i++,p+=along)
        {
            int a=plane[p-step], b=plane[p], a1=plane[p-2*step], b1=plane[p+step];
            if(2*Math.Abs(a-b)+Math.Abs(a1-b1)/2>limit) continue;
            int a2=plane[p-3*step], b2=plane[p+2*step];
            if(!simpleFilter && (Math.Abs(a2-plane[p-4*step])>inner || Math.Abs(a1-a2)>inner || Math.Abs(a-a1)>inner ||
               Math.Abs(b-b1)>inner || Math.Abs(b1-b2)>inner || Math.Abs(b2-plane[p+3*step])>inner)) continue;
            bool high=simpleFilter || Math.Abs(a1-a)>hev || Math.Abs(b1-b)>hev;
            int w=Math.Clamp(3*(b-a)+(high || outer ? Math.Clamp(a1-b1,-128,127) : 0),-128,127);
            if(outer && !high)
            {
                for(int k=0;k<3;k++)
                {
                    int adjustment=((27-9*k)*w+63)>>7;
                    plane[p-step*(k+1)]=Clip(plane[p-step*(k+1)]+adjustment);
                    plane[p+step*k]=Clip(plane[p+step*k]-adjustment);
                }
            }
            else
            {
                int z=Math.Min(127,w+4)>>3;
                plane[p]=Clip(b-z);
                plane[p-step]=Clip(a+(Math.Min(127,w+3)>>3));
                if(!high){ int t=(z+1)>>1; plane[p-2*step]=Clip(a1+t); plane[p+step]=Clip(b1-t); }
            }
        }
    }
}

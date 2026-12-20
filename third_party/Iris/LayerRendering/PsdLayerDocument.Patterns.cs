using System.Text;
namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private sealed record PatternOverlay(string Id, double Scale, double Angle, double X, double Y, bool Align, int Opacity, string Blend);
    private sealed record PatternImage(int W, int H, byte[] Pixels);
    private readonly Dictionary<string,PatternImage> _patterns = new();
    private static PatternOverlay ReadPattern(Dictionary<string,object> effect)
    {
        if(effect.GetValueOrDefault("Ptrn") is not Dictionary<string,object> pattern || pattern.GetValueOrDefault("Idnt") is not string id)throw new InvalidDataException("パターンの識別子がありません。");
        double Number(Dictionary<string,object> d,string key,double fallback=0)=>Convert.ToDouble(d.GetValueOrDefault(key)??fallback);
        var phase=effect.GetValueOrDefault("phase") as Dictionary<string,object> ?? new();
        double scale=Number(effect,"Scl ",100)/100;
        if(!double.IsFinite(scale)||scale<=0)throw new InvalidDataException("パターン倍率が不正です。");
        return new(id.TrimEnd('\0'),scale,Number(effect,"Angl"),Number(phase,"Hrzn"),Number(phase,"Vrtc"),effect.GetValueOrDefault("Algn") is not false,(int)Math.Clamp(Math.Round(Number(effect,"Opct",100)*255/100),0,255),EffectBlendMode(effect));
    }
    private void ReadGlobalPatterns(Reader r,long layerEnd,long sectionEnd,bool psb,CancellationToken token)
    {
        r.Position=layerEnd;
        if(r.Position+4>sectionEnd)return;
        r.Skip(r.U32());
        while(r.Position+12<=sectionEnd)
        {
            token.ThrowIfCancellationRequested();
            string signature=r.Text(4),key=r.Text(4);
            if(signature is not ("8BIM" or "8B64"))throw new InvalidDataException("PSD全体追加情報の署名が不正です。");
            bool big=signature=="8B64" || psb && new[]{"LMsk","Lr16","Lr32","Layr","Mt16","Mt32","Mtrn","Alph","FMsk","lnk2","FEid","FXid","PxSD"}.Contains(key);
            long length=r.Length(big),end=r.End(length);
            if(end>sectionEnd)throw new InvalidDataException("PSD全体追加情報の長さが不正です。");
            if(key is "Patt" or "Pat2" or "Pat3")ReadPatterns(r,end,token);
            r.Position=end;r.Skip((4-length%4)%4);
        }
    }
    private void ReadPatterns(Reader r,long end,CancellationToken token)
    {
        while(r.Position+4<=end)
        {
            long length=r.U32(),patternEnd=r.End(length);
            if(length==0)continue;
            if(patternEnd>end)throw new InvalidDataException("パターン領域が不正です。");
            if(r.U32()!=1)throw new NotSupportedException("パターンのバージョンが未対応です。");
            int mode=r.I32();r.U16();r.U16();
            r.Skip(checked(r.U32()*2L));string id=Encoding.ASCII.GetString(r.Bytes(r.Byte())).TrimEnd('\0');
            if(mode is not (1 or 2 or 3))throw new NotSupportedException("パターンの色モードが未対応です: "+mode);
            var palette=mode==2?r.Bytes(768):null;
            if(palette is not null)r.Skip(4);
            if(r.U32()!=3)throw new NotSupportedException("パターンの配列形式が未対応です。");
            long arrayEnd=r.End(r.U32());if(arrayEnd>patternEnd)throw new InvalidDataException("パターン配列の境界が不正です。");
            int top=r.I32(),left=r.I32(),h=checked(r.I32()-top),w=checked(r.I32()-left);ValidateSize(w,h);if(w==0||h==0)throw new InvalidDataException("パターン画像が空です。");
            int channels=checked(r.I32()+2);if(channels<2||channels>58)throw new InvalidDataException("パターンチャンネル数が不正です。");
            var planes=new Dictionary<int,byte[]>();
            for(int channel=0;channel<channels;channel++)
            {
                token.ThrowIfCancellationRequested();
                if(r.U32()==0)continue;
                long channelEnd=r.End(r.U32());if(channelEnd>arrayEnd)throw new InvalidDataException("パターンチャンネル境界が不正です。");
                if(channelEnd==r.Position)continue;
                int depth=r.I32(),y=r.I32(),x=r.I32(),ch=checked(r.I32()-y),cw=checked(r.I32()-x);
                if(depth!=8||r.U16()!=8)throw new NotSupportedException("8-bit以外のパターンは未対応です。");
                if(x!=left||y!=top||cw!=w||ch!=h)throw new NotSupportedException("部分領域のパターンは検証中です。");
                int compression=r.Byte();var packed=r.Bytes(checked((int)(channelEnd-r.Position)));
                using var data=new MemoryStream();data.WriteByte(0);data.WriteByte((byte)compression);data.Write(packed);data.Position=0;
                planes[channel]=ReadChannel(new Reader(data),w,h,false,data.Length,token);
                r.Position=channelEnd;
            }
            var rgba=new byte[checked(w*h*4)];
            for(int i=0;i<w*h;i++)
            {
                for(int c=0;c<3;c++)
                {
                    byte value=planes.TryGetValue(mode==3?c:0,out var plane)?plane[i]:(byte)0;
                    rgba[i*4+c]=palette is null?value:palette[value*3+c];
                }
                rgba[i*4+3]=planes.TryGetValue(channels-1,out var alpha)?alpha[i]:(byte)255;
            }
            _patterns[id]=new(w,h,rgba);
            r.Position=patternEnd;r.Skip((4-length%4)%4);
        }
    }
    private Func<int,int,int,byte> PatternSampler(Node node,PatternOverlay effect)
    {
        if(!_patterns.TryGetValue(effect.Id,out var pattern))throw new NotSupportedException("PSDにパターン画像がありません: "+effect.Id);
        double angle=effect.Angle*Math.PI/180,cos=Math.Cos(angle),sin=Math.Sin(angle);
        double originX=effect.X,originY=effect.Y;
        int Wrap(int value,int size)=>(value%size+size)%size;
        return (x,y,c)=>
        {
            double dx=x-originX,dy=y-originY;
            double px=(dx*cos-dy*sin)/effect.Scale,py=(dx*sin+dy*cos)/effect.Scale;
            int ix=(int)Math.Floor(px),iy=(int)Math.Floor(py);double fx=px-ix,fy=py-iy;
            double At(int xx,int yy)=>pattern.Pixels[(Wrap(yy,pattern.H)*pattern.W+Wrap(xx,pattern.W))*4+c];
            return (byte)Math.Clamp(Math.Floor(((At(ix,iy)*(1-fx)+At(ix+1,iy)*fx)*(1-fy)+(At(ix,iy+1)*(1-fx)+At(ix+1,iy+1)*fx)*fy)+0.5),0,255);
        };
    }
    private void ApplyPattern(Node node,PatternOverlay effect,Surface target,CancellationToken token)
    {
        var sample=PatternSampler(node,effect);
        for(int y=0;y<target.H;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<target.W;x++)
            {
                int p=(y*target.W+x)*4;if(!HasShapePixel(target,p))continue;
                int opacity=Mul(effect.Opacity,sample(target.X+x,target.Y+y,3));
                CompositeInterior(target,p,[sample(target.X+x,target.Y+y,0),sample(target.X+x,target.Y+y,1),sample(target.X+x,target.Y+y,2)],opacity,effect.Blend);
            }
        }
    }
}

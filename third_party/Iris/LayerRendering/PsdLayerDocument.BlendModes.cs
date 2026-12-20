namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private static class BlendTables
    {
        public static readonly Dictionary<string,byte[]> Values=Load();
        private static Dictionary<string,byte[]> Load()
        {
            var result=new Dictionary<string,byte[]>();
            foreach(string mode in new[]{"hLit","sLit","vLit","lLit","pLit","hMix","smud"})
            {
                using var stream=typeof(PsdLayerDocument).Assembly.GetManifestResourceStream("LayerRendering.BlendTables."+mode+".bin") ?? throw new InvalidOperationException("描画モードの変換表がありません。");
                var table=new byte[65536];stream.ReadExactly(table);result.Add(mode,table);
            }
            foreach(string mode in new[]{"norm","diss","pass","mul ","scrn","over","dark","lite","diff","lddg","div ","idiv","lbrn","fsub","fdiv"})
            {
                var table=new byte[65536];
                for(int b=0;b<256;b++)for(int c=0;c<256;c++)table[b*256+c]=(byte)ScalarBlendColor(b,c,mode);
                result.Add(mode,table);
            }
            return result;
        }
    }
    private static bool SupportedBlend(string blend)=>blend is "norm" or "diss" or "pass" or "mul " or "scrn" or "over" or "dark" or "lite" or "diff" or "lddg" or "div " or "idiv" or "lbrn" or "dkCl" or "lgCl" or "sLit" or "hLit" or "vLit" or "lLit" or "pLit" or "hMix" or "smud" or "fsub" or "fdiv" or "hue " or "sat " or "colr" or "lum ";
    private static int DissolveThreshold(int x,int y)
    {
        uint value=unchecked((uint)x*0x9e3779b9u+(uint)y*0x85ebca6bu+0x27d4eb2du);
        value^=value>>16;value*=0x7feb352du;value^=value>>15;value*=0x846ca68bu;value^=value>>16;
        return (int)(value%255);
    }
    private static bool FillSensitive(string mode)=>mode is "div " or "idiv" or "lddg" or "lbrn" or "vLit" or "lLit" or "hMix" or "diff";
    private static int FilledBlend(int b,int s,string mode,int fill)
    {
        if(fill==255)return BlendColor(b,s,mode);
        if(fill==0)return b;
        return mode switch
        {
            "div "=>Dodge(b,Mul(s,fill)),
            "idiv"=>Burn(b,255-Mul(255-s,fill)),
            "lddg"=>Math.Min(255,b+Mul(s,fill)),
            "lbrn"=>Math.Max(0,b-Mul(255-s,fill)),
            "diff"=>Math.Abs(b-Mul(s,fill)),
            "lLit"=>(int)Math.Clamp(Math.Floor(b+(2*s-256)*fill/255d),0,255),
            "vLit"=>s<128?Burn(b,255-RoundedByte((128-s)*fill/128d)):Dodge(b,RoundedByte((s-128)*fill/127d)),
            "hMix"=>RoundedByte(255d*(b+(s*fill/256)-(fill-1))/(256-fill)),
            _=>BlendColor(b,s,mode)
        };
    }
    private static int RoundedByte(double value)=>(int)Math.Clamp(Math.Floor(value+0.5),0,255);
    private static int Burn(int b,int s)=>b==255?255:s==0?0:Math.Max(0,255-(255*(255-b)+s/2)/s);
    private static int Dodge(int b,int s)=>b==0?0:s==255?255:Math.Min(255,(b*255+(255-s)/2)/(255-s));
    private static int BlendColor(int b,int s,string mode)=>BlendTables.Values.TryGetValue(mode,out var table)?table[b*256+s]:ScalarBlendColor(b,s,mode);
    private static int ScalarBlendColor(int b,int s,string mode)=>mode switch
    {
        "lddg"=>Math.Min(255,b+s), "div "=>Dodge(b,s), "idiv"=>Burn(b,s),"lbrn"=>Math.Max(0,b+s-255),
        "mul "=>Mul(b,s),"scrn"=>255-Mul(255-b,255-s),
        "over"=>b<128?Math.Min(255,(2*b*s+127)/255):Math.Max(0,255-(2*(255-b)*(255-s)+127)/255),
        "hLit"=>s<128?Math.Min(255,(2*b*s+127)/255):Math.Max(0,255-(2*(255-b)*(255-s)+127)/255),
        "sLit"=>RoundedByte(s<128?b-(255-2*s)*b*(255-b)/65025d:b+(2*s-255)*(Math.Sqrt(b/255d)*255-b)/255d),
        "vLit"=>s<128?Burn(b,2*s):Dodge(b,2*s-255),
        "lLit"=>Math.Clamp(b+2*s-255,0,255),"pLit"=>s<128?Math.Min(b,2*s):Math.Max(b,2*s-255),
        "hMix"=>b+s<255?0:255,"smud"=>RoundedByte(b+s-2d*b*s/255),
        "fsub"=>Math.Max(0,b-s),"fdiv"=>b==0?0:s==0?255:Math.Min(255,(b*255+s/2)/s),
        "dark"=>Math.Min(b,s),"lite"=>Math.Max(b,s),"diff"=>Math.Abs(b-s),_=>s
    };
    private static int Lum(ReadOnlySpan<byte> rgb) => (4915*rgb[0]+9667*rgb[1]+1802*rgb[2]+8192)/16384;
    private static void BlendRgb(ReadOnlySpan<byte> b,ReadOnlySpan<byte> s,Span<byte> result,string mode)
    {
        if(mode is "dkCl" or "lgCl")
        {
            int sl=Lum(s),bl=Lum(b);
            ((mode=="lgCl"?sl>bl:sl<bl)?s:b).CopyTo(result);
            return;
        }
        if(mode is not ("hue " or "sat " or "colr" or "lum "))
        {
            for(int c=0;c<3;c++)result[c]=(byte)BlendColor(b[c],s[c],mode);
            return;
        }
        int Sat(ReadOnlySpan<byte> rgb)=>Math.Max(rgb[0],Math.Max(rgb[1],rgb[2]))-Math.Min(rgb[0],Math.Min(rgb[1],rgb[2]));
        Span<int> color=stackalloc int[3];
        var basis=mode is "hue " or "colr"?s:b;
        for(int c=0;c<3;c++)color[c]=basis[c];
        if(mode is "hue " or "sat ")
        {
            int min=Math.Min(color[0],Math.Min(color[1],color[2])),max=Math.Max(color[0],Math.Max(color[1],color[2]));
            int saturation=mode=="hue "?Sat(b):Sat(s),range=max-min;
            for(int c=0;c<3;c++)color[c]=range==0?0:((color[c]-min)*saturation+range/2)/range;
        }
        int lum=mode=="lum "?Lum(s):Lum(b),delta=lum-(4915*color[0]+9667*color[1]+1802*color[2]+8192)/16384;
        for(int c=0;c<3;c++)color[c]+=delta;
        int low=Math.Min(color[0],Math.Min(color[1],color[2])),high=Math.Max(color[0],Math.Max(color[1],color[2]));
        if(low<0)for(int c=0;c<3;c++)color[c]=lum+((color[c]-lum)*lum+(lum-low)/2)/(lum-low);
        if(high>255)for(int c=0;c<3;c++)color[c]=lum+((color[c]-lum)*(255-lum)+(high-lum)/2)/(high-lum);
        for(int c=0;c<3;c++)result[c]=(byte)Math.Clamp(color[c],0,255);
    }
}

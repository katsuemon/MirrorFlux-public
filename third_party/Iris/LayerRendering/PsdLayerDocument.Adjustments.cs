using System.Buffers.Binary;
namespace LayerRendering;

public sealed partial class PsdLayerDocument
{
    private static int AU16(byte[] data,int offset)=>BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset,2));
    private static int AI16(byte[] data,int offset)=>BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(offset,2));
    private static double AF32(byte[] data,int offset)=>BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset,4)));
    private static byte AByte(double value)=>(byte)Math.Clamp(Math.Floor(value+0.5),0,255);
    private static void PrepareAdjustment(Node node)
    {
        byte[] d=node.AdjustmentData!;
        var tables=Enumerable.Range(0,4).Select(_=>Enumerable.Range(0,256).Select(i=>(byte)i).ToArray()).ToArray();
        if(node.Adjustment=="hue2")
        {
            if(d.Length<100||AU16(d,0)!=2)throw new InvalidDataException("色相・彩度データが不正です。");
            if (Enumerable.Range(0,6).Any(i => Enumerable.Range(0,3).Any(c => AI16(d,24+i*14+c*2)!=0)))
            {
                node.HueRanges = new (double,double,double)[360];
                for (int degree=0;degree<360;degree++)
                {
                    double h=0,s=0,l=0;
                    for (int i=0;i<6;i++)
                    {
                        int p=16+i*14, start=AI16(d,p);
                        int Offset(int v)=>(v-start+720)%360;
                        int a=Offset(AI16(d,p+2)), b=Offset(AI16(d,p+4)), end=Offset(AI16(d,p+6)), t=Offset(degree);
                        double weight=t<a?t/(double)a:t<=b?1:t<end?(end-t)/(double)(end-b):0;
                        h+=weight*AI16(d,p+8);s+=weight*AI16(d,p+10);l+=weight*AI16(d,p+12);
                    }
                    node.HueRanges[degree]=(h,s,l);
                }
            }
            if(node.HueRanges is null&&d[2]==0&&AI16(d,10)==0&&AI16(d,12)<=0)
            {
                node.HueTable=new byte[511*256];
                int lightAmount=AByte(Math.Abs(AI16(d,14))*255/100d);
                node.HueGrayTable=Enumerable.Range(0,256).Select(v=>(byte)(Mul(v,255-lightAmount)+(AI16(d,14)>=0?lightAmount:0))).ToArray();
                double saturationFactor=1+AI16(d,12)/100d,lightness=AI16(d,14)/100d;
                for(int sum=0;sum<=510;sum++)for(int value=0;value<256;value++)
                {
                    double gray=sum/2d,v=gray+(value-gray)*saturationFactor;
                    v=lightness>=0?v+(255-v)*lightness:v*(1+lightness);
                    node.HueTable[sum*256+value]=(byte)Math.Clamp(Math.Floor(v+1e-9),0,255);
                }
            }
        }
        if (node.Adjustment=="blwh")
        {
            var settings=PsdDescriptor.ReadAdjustment(d);
            if(settings.GetValueOrDefault("useTint") is true) throw new NotSupportedException("色付けを伴う白黒調整は未対応です。");
            node.BlackWhite=new[]{"Rd  ","Yllw","Grn ","Cyn ","Bl  ","Mgnt"}.Select(k=>Convert.ToInt32(settings[k])).ToArray();
        }
        if (node.Adjustment=="mixr")
        {
            if(d.Length<14 || AU16(d,0)!=1) throw new InvalidDataException("チャンネルミキサーの設定が不正です。");
            int rows=AU16(d,2)!=0?1:3;
            if(d.Length<4+rows*10) throw new InvalidDataException("チャンネルミキサーの係数が不足しています。");
            node.Mixer=Enumerable.Range(0,rows*5).Select(i=>AI16(d,4+i*2)).ToArray();
        }
        if(node.Adjustment=="phfl") node.FilterContributions=PreparePhotoFilter(d);
        if(node.Adjustment=="grdm") node.GradientMap=ReadGradientMap(d);
        if(node.Adjustment=="levl")
        {
            if(d.Length<42||AU16(d,0)!=2)throw new InvalidDataException("レベル補正データが不正です。");
            for(int c=0;c<4;c++)
            {
                int p=2+c*10,lo=AU16(d,p),hi=AU16(d,p+2),outLo=AU16(d,p+4),outHi=AU16(d,p+6);double gamma=AU16(d,p+8)/100d;
                if(hi<=lo||gamma<=0)throw new InvalidDataException("レベル補正の範囲が不正です。");
                for(int i=0;i<256;i++)tables[c][i]=AByte(outLo+(outHi-outLo)*Math.Pow(Math.Clamp((i-lo)/(double)(hi-lo),0,1),1/gamma));
            }
        }
        else if(node.Adjustment=="curv")
        {
            if(d.Length<7||d[0]!=0||AU16(d,1)!=1)throw new NotSupportedException("トーンカーブの形式が未対応です。");
            uint channels=BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(3,4));int p=7;
            for(int c=0;c<32;c++)if((channels&(1u<<c))!=0)
            {
                int count=AU16(d,p);p+=2;if(count<2||count>256)throw new InvalidDataException("トーンカーブの点数が不正です。");
                var x=new double[count];var y=new double[count];
                for(int i=0;i<count;i++){y[i]=AU16(d,p);x[i]=AU16(d,p+2);p+=4;if(i>0&&x[i]<=x[i-1])throw new InvalidDataException("トーンカーブの順序が不正です。");}
                if(c<4)tables[c]=AdjustmentCurve(x,y);
            }
        }
        else if(node.Adjustment=="expA")
        {
            if(d.Length<14||AU16(d,0)!=1)throw new InvalidDataException("露光量データが不正です。");
            double exposure=AF32(d,2),offset=AF32(d,6),gamma=AF32(d,10);
            if(!double.IsFinite(exposure)||!double.IsFinite(offset)||!double.IsFinite(gamma)||gamma<=0)throw new InvalidDataException("露光量の範囲が不正です。");
            for(int i=0;i<256;i++)tables[0][i]=AByte(255*Math.Pow(Math.Max(0,Math.Pow(i/255d,2.2)*Math.Pow(2,exposure)+offset),1/(2.2*gamma)));
        }
        else if(node.Adjustment=="brit")
        {
            if(d.Length<6)throw new InvalidDataException("明るさ補正データが不正です。");
            double brightness=AI16(d,0),contrast=AI16(d,2);bool legacy=true;
            if(node.AdjustmentExtra is {} extra){brightness=Convert.ToDouble(extra.GetValueOrDefault("Brgh")??brightness);contrast=Convert.ToDouble(extra.GetValueOrDefault("Cntr")??contrast);legacy=extra.GetValueOrDefault("useLegacy") is true;}
            for(int i=0;i<256;i++)
            {
                double v=i/255d;
                if(legacy)v=(v-0.5)*(contrast>=0?1/(1-contrast/101):1+contrast/100)+0.5+brightness/255;
                else { v=Math.Pow(v,brightness>=0?1/(1+brightness/100):1-brightness/100);double k=Math.Max(0.01,1+contrast/100);double lo=Math.Pow(v,k),hi=Math.Pow(1-v,k);v=lo/(lo+hi); }
                tables[0][i]=AByte(v*255);
            }
        }
        else if(node.Adjustment=="vibA")node.AdjustmentExtra=PsdDescriptor.ReadAdjustment(d);
        if (node.Adjustment == "blnc" && d.Length >= 19)
        {
            int[] Range(int offset) => Enumerable.Range(0,3).Select(c => (int)AI16(d,offset+c*2)).ToArray();
            int[] shadows=Range(0), midtones=Range(6), highlights=Range(12);
            bool preserve=d[18]!=0;
            int shadowCenter=preserve ? shadows.Max() : 0, highCenter=preserve ? highlights.Min() : 0;
            int midCenter=preserve ? (midtones.Min()+midtones.Max())/2 : 0;
            node.AdjustmentTables=new byte[3][];
            for (int c=0;c<3;c++)
            {
                int black=Math.Max(0,shadowCenter-shadows[c]), white=255-Math.Max(0,highlights[c]-highCenter);
                double stops=(midtones[c]-midCenter)/100d;
                if (!preserve) stops+=(shadows[c]+highlights[c])/200d;
                double gamma=Math.Round(Math.Pow(2,stops)*100,MidpointRounding.AwayFromZero)/100;
                node.AdjustmentTables[c]=Enumerable.Range(0,256)
                    .Select(v=>AByte(255*Math.Pow(Math.Clamp((v-black)/(double)Math.Max(1,white-black),0,1),1/gamma))).ToArray();
            }
        }
        if(node.Adjustment is "levl" or "curv" or "expA" or "brit")
        {
            node.AdjustmentTables=new byte[3][];
            for(int c=0;c<3;c++){node.AdjustmentTables[c]=new byte[256];for(int i=0;i<256;i++)node.AdjustmentTables[c][i]=tables[0][tables[c+1][i]];}
        }
        if(node.Adjustment=="blnc"&&d.Length<19||node.Adjustment=="selc"&&d.Length<84||node.Adjustment=="phfl"&&d.Length<17)throw new InvalidDataException("調整レイヤーのデータが不足しています。");
    }
    private static readonly byte[] PhotoFilterEncoding=Enumerable.Range(0,32769)
        .Select(i=>AByte(DisplayChannel(i/32768d))).ToArray();

    private static double[] PreparePhotoFilter(byte[] data)
    {
        int version = data.Length >= 2 ? AU16(data,0) : 0;
        if (version is not (2 or 3) || data.Length < (version == 3 ? 19 : 17)) throw new InvalidDataException("レンズフィルターの設定が不正です。");
        double[,] toXyz={{.4360747,.3850649,.1430804},{.2225045,.7168786,.0606169},{.0139322,.0971045,.7141733}};
        double[,] toRgb={{3.1338561,-1.6168667,-.4906146},{-.9787684,1.9161415,.033454},{.0719453,-.2289914,1.4052427}};
        double[] transmission=new double[3];
        if (version == 3)
        {
            for (int c=0;c<3;c++)
                transmission[c] = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(2+4*c))/32768d;
        }
        else if(AU16(data,2)==7)
        {
            double fy=(AU16(data,4)/100d+16)/116;
            double InverseLab(double t)=>t>6d/29?t*t*t:(t-16d/116)*108d/841;
            transmission[0]=InverseLab(fy+AI16(data,6)/50000d);
            transmission[1]=InverseLab(fy);
            transmission[2]=InverseLab(fy-AI16(data,8)/20000d);
        }
        else if(AU16(data,2)==0)
        {
            for(int row=0;row<3;row++)
            {
                for(int c=0;c<3;c++) transmission[row]+=toXyz[row,c]*LinearChannel(AU16(data,4+c*2)/257d);
                transmission[row]/=toXyz[row,0]+toXyz[row,1]+toXyz[row,2];
            }
        }
        else throw new NotSupportedException("レンズフィルターの色空間が未対応です。");
        double density=Math.Clamp(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(version == 3 ? 14 : 12))/100d,0,1);
        var lut=new double[9*256];
        for(int dest=0;dest<3;dest++)
            for(int src=0;src<3;src++)
            {
                double coefficient=0;
                for(int k=0;k<3;k++)
                    coefficient+=toRgb[dest,k]*(1-density+density*transmission[k])*toXyz[k,src];
                for(int v=0;v<256;v++)lut[(dest*3+src)*256+v]=coefficient*LinearChannel(v);
            }
        return lut;
    }
    private static byte[] AdjustmentCurve(double[] x,double[] y)
    {
        int n=x.Length;var second=new double[n];var u=new double[n];
        for(int i=1;i<n-1;i++){double s=(x[i]-x[i-1])/(x[i+1]-x[i-1]),p=s*second[i-1]+2;second[i]=(s-1)/p;u[i]=(6*((y[i+1]-y[i])/(x[i+1]-x[i])-(y[i]-y[i-1])/(x[i]-x[i-1]))/(x[i+1]-x[i-1])-s*u[i-1])/p;}
        for(int i=n-2;i>=0;i--)second[i]=second[i]*second[i+1]+u[i];
        var result=new byte[256];int segment=0;
        for(int v=0;v<256;v++)
        {
            if(v<=x[0]){result[v]=AByte(y[0]);continue;}if(v>=x[^1]){result[v]=AByte(y[^1]);continue;}
            while(segment<n-2&&v>x[segment+1])segment++;
            double h=x[segment+1]-x[segment],a=(x[segment+1]-v)/h,b=(v-x[segment])/h;
            result[v]=AByte(a*y[segment]+b*y[segment+1]+((a*a*a-a)*second[segment]+(b*b*b-b)*second[segment+1])*h*h/6);
        }
        return result;
    }
    private static void AdjustColor(Node node,ReadOnlySpan<byte> input,Span<byte> output)
    {
        if(node.AdjustmentTables is {} tables){for(int c=0;c<3;c++)output[c]=tables[c][input[c]];return;}
        if(node.Adjustment=="thrs")
        {
            int gray=Lum(input);
            output.Fill(gray>=node.AdjustmentValue?(byte)255:(byte)0);
            return;
        }
        if(node.BlackWhite is {} bw)
        {
            int r0=input[0],g0=input[1],b0=input[2],hi=Math.Max(r0,Math.Max(g0,b0)),lo=Math.Min(r0,Math.Min(g0,b0)),mid=r0+g0+b0-hi-lo;
            int primary=hi==r0?0:hi==g0?2:4, secondary=lo==b0?1:lo==r0?3:5;
            output.Fill(AByte(lo+((hi-mid)*bw[primary]+(mid-lo)*bw[secondary])/100d));
            return;
        }
        if(node.Mixer is {} mixer)
        {
            for(int c=0;c<3;c++)
            {
                int p=mixer.Length==5?0:c*5;
                output[c]=AByte((mixer[p]*input[0]+mixer[p+1]*input[1]+mixer[p+2]*input[2]+mixer[p+4]*255)/100d);
            }
            return;
        }
        if(node.GradientMap is {} map)
        {
            int gray=(77*input[0]+150*input[1]+29*input[2]+128)>>8;
            int p=gray*4, alpha=map[p+3];
            for(int c=0;c<3;c++)output[c]=(byte)((map[p+c]*alpha+input[c]*(255-alpha)+127)/255);
            return;
        }
        input.CopyTo(output);
        if(node.HueTable is {} hueTable)
        {
            if(input[0]==input[1]&&input[0]==input[2]){output.Fill(node.HueGrayTable![input[0]]);return;}
            int sum=Math.Max(input[0],Math.Max(input[1],input[2]))+Math.Min(input[0],Math.Min(input[1],input[2]));
            for(int c=0;c<3;c++)output[c]=hueTable[sum*256+input[c]];
            return;
        }
        if(node.Adjustment is "nvrt" or "post") {for(int c=0;c<3;c++)output[c]=node.Adjustment=="nvrt"?(byte)(255-input[c]):AByte(Math.Floor(input[c]*node.AdjustmentValue/256d)*255/(node.AdjustmentValue-1));return;}
        var d=node.AdjustmentData!;
        double r=input[0]/255d,g=input[1]/255d,b=input[2]/255d,max=Math.Max(r,Math.Max(g,b)),min=Math.Min(r,Math.Min(g,b)),light=(max+min)/2;
        if(node.Adjustment=="hue2")
        {
            if(node.HueRanges is null&&d[2]==0&&AI16(d,12)==-100&&AI16(d,14)==0)
            {
                byte gray=(byte)((Math.Max(input[0],Math.Max(input[1],input[2]))+Math.Min(input[0],Math.Min(input[1],input[2])))/2);
                output.Fill(gray);return;
            }
            double hue=0,saturation=max==min?0:(max-min)/(1-Math.Abs(2*light-1));
            if(max!=min){hue=max==r?(g-b)/(max-min):max==g?2+(b-r)/(max-min):4+(r-g)/(max-min);hue=(hue*60+360)%360;}
            var range = max!=min && node.HueRanges is {} ranges ? ranges[(int)Math.Round(hue)%360] : default;
            if(d[2]!=0){hue=AI16(d,4);saturation=AI16(d,6)/100d;}
            else {hue=(hue+AI16(d,10)+range.Hue+1080)%360;double sat=Math.Clamp((AI16(d,12)+range.Saturation)/100d,-1,1);saturation=sat>=0?Math.Min(1,saturation/Math.Max(1e-9,1-sat)):saturation*(1+sat);}
            double amount=Math.Clamp((AI16(d,d[2]!=0?8:14)+(d[2]==0?range.Lightness:0))/100d,-1,1);light=amount>=0?light+(1-light)*amount:light*(1+amount);
            double chroma=(1-Math.Abs(2*light-1))*saturation,xx=chroma*(1-Math.Abs(hue/60%2-1)),m=light-chroma/2;
            (double rr,double gg,double bb)=hue switch {<60=>(chroma,xx,0d),<120=>(xx,chroma,0d),<180=>(0d,chroma,xx),<240=>(0d,xx,chroma),<300=>(xx,0d,chroma),_=>(chroma,0d,xx)};
            output[0]=AByte((rr+m)*255);output[1]=AByte((gg+m)*255);output[2]=AByte((bb+m)*255);
        }
        else if(node.Adjustment=="vibA")
        {
            double vibrance=Convert.ToDouble(node.AdjustmentExtra?.GetValueOrDefault("vibrance")??0)/100,saturation=Convert.ToDouble(node.AdjustmentExtra?.GetValueOrDefault("saturation")??0)/100;
            double average=(r+g+b)/3,amount=1+saturation+vibrance*(1-(max-min));
            for(int c=0;c<3;c++)output[c]=AByte(255*(average+(input[c]/255d-average)*amount));
        }
        else if(node.Adjustment=="selc")
        {
            Span<double> weights=stackalloc double[9];double median=r+g+b-max-min;
            weights[0]=r==max?max-median:0;weights[1]=b==min?median-min:0;weights[2]=g==max?max-median:0;weights[3]=r==min?median-min:0;weights[4]=b==max?max-median:0;weights[5]=g==min?median-min:0;weights[6]=Math.Max(0,2*min-1);weights[7]=1-Math.Abs(max+min-1);weights[8]=Math.Max(0,1-2*max);
            for(int c=0;c<3;c++)
            {
                double value=input[c]/255d,delta=0;
                for(int k=0;k<9;k++){int p=4+(k+1)*8;double color=AI16(d,p+c*2)/100d,black=AI16(d,p+6)/100d;double change=(-1-color)*black-color;if(AU16(d,2)==0)change*=1-value;delta+=Math.Clamp(change,-value,1-value)*weights[k];}
                output[c]=AByte(255*(value+delta));
            }
        }
        else if(node.FilterContributions is {} coefficients)
        {
            Span<byte> filtered=stackalloc byte[3];
            for(int c=0;c<3;c++)
            {
                int p=c*768;
                double linear=coefficients[p+input[0]]+coefficients[p+256+input[1]]+coefficients[p+512+input[2]];
                int index=(int)Math.Clamp(Math.Round(linear*32768),0,32768);
                filtered[c]=PhotoFilterEncoding[index];
            }
            if(d[AU16(d,0) == 3 ? 18 : 16]!=0)BlendRgb(filtered,input,output,"lum ");
            else filtered.CopyTo(output);
        }
    }
    private static void ApplyAdjustment(Node node,Surface target,CancellationToken token,bool fullStrength=false)
    {
        Parallel.For(0,target.H,new ParallelOptions{CancellationToken=token,MaxDegreeOfParallelism=8},y=>
        {
            Span<byte> adjusted=stackalloc byte[3];
            Span<byte> blended=stackalloc byte[3];
            for(int x=0;x<target.W;x++)
            {
                int p=(y*target.W+x)*4;if(target.Pixels[p+3]==0)continue;
                int opacity=fullStrength?255:Mul(node.Opacity,Mask(node,target.X+x,target.Y+y));if(opacity==0)continue;
                AdjustColor(node,target.Pixels.AsSpan(p,3),adjusted);
                var backdrop=target.Pixels.AsSpan(p,3);
                if (!fullStrength && FillSensitive(node.Blend) && node.Fill != 255)
                    for(int c=0;c<3;c++) blended[c]=(byte)FilledBlend(backdrop[c],adjusted[c],node.Blend,node.Fill);
                else
                {
                    BlendRgb(backdrop,adjusted,blended,node.Blend);
                    if (!fullStrength) opacity=Mul(opacity,node.Fill);
                }
                for (int c=0;c<3;c++)
                    if (fullStrength || (node.RestrictedChannels & (1<<c))==0)
                        target.Pixels[p+c]=(byte)((target.Pixels[p+c]*(255-opacity)+blended[c]*opacity+127)/255);
            }
        });
    }
}

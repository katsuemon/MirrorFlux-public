namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private static double LinearChannel(double v){v=Math.Clamp(v/255,0,1);return v<=0.04045?v/12.92:Math.Pow((v+0.055)/1.055,2.4);}
    private static double DisplayChannel(double v){v=Math.Clamp(v,0,1);return 255*(v<=0.0031308?12.92*v:1.055*Math.Pow(v,1/2.4)-0.055);}
    private static double[] GradientWorkingColor(double[] rgb,string method)
    {
        double r=LinearChannel(rgb[0]),g=LinearChannel(rgb[1]),b=LinearChannel(rgb[2]);
        if(method is not ("Perc" or "Smoo"))return [r,g,b];
        double l=Math.Cbrt(0.4122214708*r+0.5363325363*g+0.0514459929*b),m=Math.Cbrt(0.2119034982*r+0.6806995451*g+0.1073969566*b),s=Math.Cbrt(0.0883024619*r+0.2817188376*g+0.6299787005*b);
        return [0.2104542553*l+0.7936177850*m-0.0040720468*s,1.9779984951*l-2.4285922050*m+0.4505937099*s,0.0259040371*l+0.7827717662*m-0.8086757660*s];
    }
    private static double[] GradientDisplayColor(double[] color,string method)
    {
        if(method is not ("Perc" or "Smoo"))return [DisplayChannel(color[0]),DisplayChannel(color[1]),DisplayChannel(color[2])];
        double l=color[0]+0.3963377774*color[1]+0.2158037573*color[2],m=color[0]-0.1055613458*color[1]-0.0638541728*color[2],s=color[0]-0.0894841775*color[1]-1.2914855480*color[2];
        l=l*l*l;m=m*m*m;s=s*s*s;
        return [DisplayChannel(4.0767416621*l-3.3077115913*m+0.2309699292*s),DisplayChannel(-1.2684380046*l+2.6097574011*m-0.3413193965*s),DisplayChannel(-0.0041960863*l-0.7034186147*m+1.7076147010*s)];
    }
}

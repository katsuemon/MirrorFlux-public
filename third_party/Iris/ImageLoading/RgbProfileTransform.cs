using System.Buffers.Binary;

namespace Iris.Imaging;

internal sealed class RgbProfileTransform
{
    private readonly double[][] curves;
    private readonly double[,] matrix;
    private RgbProfileTransform(double[][] curves,double[,] matrix) { this.curves=curves; this.matrix=matrix; }

    public static RgbProfileTransform? TryCreate(byte[] profile, bool useIccSrgbPrimaries = false)
    {
        var tags = ReadMatrixTags(profile, "RGB "u8);
        if (tags == null) return null;
        double[,] matrix=new double[3,3];
        double[][] curves=new double[3][];
        ReadOnlySpan<byte> letters="rgb"u8;
        for(int c=0;c<3;c++)
        {
            uint channel=(uint)letters[c]<<24;
            if(!tags.TryGetValue(channel|0x58595a,out var xyz) || xyz.Length<20 || !xyz.Span[..4].SequenceEqual("XYZ "u8) ||
               !tags.TryGetValue(channel|0x545243,out var trc)) return null;
            var curve=Response(trc);
            if(curve==null) return null;
            curves[c]=curve;
            double x=Fixed(xyz.Span,8),y=Fixed(xyz.Span,12),z=Fixed(xyz.Span,16);
            if (useIccSrgbPrimaries)
            {
                matrix[0,c]=3.13427431*x-1.61727402*y-.49073480*z;
                matrix[1,c]=-.97879557*x+1.91616160*y+.03345405*z;
                matrix[2,c]=.07197855*x-.22898989*y+1.40574837*z;
            }
            else
            {
                matrix[0,c]=3.1338561*x-1.6168667*y-.4906146*z;
                matrix[1,c]=-.9787684*x+1.9161415*y+.0334540*z;
                matrix[2,c]=.0719453*x-.2289914*y+1.4052427*z;
            }
        }
        return new(curves,matrix);
    }

    public static byte[]? TryCreateGrayLookup(byte[] profile)
    {
        var tags = ReadMatrixTags(profile, "GRAY"u8);
        if (tags == null || !tags.TryGetValue(0x6b545243, out var trc) || Response(trc) is not {} curve)
            return null;
        return Array.ConvertAll(curve, EncodeSrgb);
    }

    private static Dictionary<uint, ReadOnlyMemory<byte>>? ReadMatrixTags(byte[] profile, ReadOnlySpan<byte> space)
    {
        if (profile.Length < 132 || !profile.AsSpan(16, 4).SequenceEqual(space) ||
            !profile.AsSpan(20, 4).SequenceEqual("XYZ "u8)) return null;
        var tags = ReadTags(profile);
        return tags != null && !tags.Keys.Any(type => type is 0x41324230 or 0x41324231 or 0x41324232 or 0x44324230 or 0x44324231)
            ? tags : null;
    }

    internal static Dictionary<uint, ReadOnlyMemory<byte>>? ReadTags(byte[] profile)
    {
        if (profile.Length < 132 || !profile.AsSpan(36, 4).SequenceEqual("acsp"u8)) return null;
        int count=I32(profile,128);
        if(count<0 || count>(profile.Length-132)/12) return null;
        var tags=new Dictionary<uint,ReadOnlyMemory<byte>>();
        for(int i=0;i<count;i++)
        {
            int p=132+i*12, pos=I32(profile,p+4), size=I32(profile,p+8);
            uint type=(uint)I32(profile,p);
            if(pos<0 || size<0 || size>profile.Length-pos) return null;
            tags[type]=profile.AsMemory(pos,size);
        }
        return tags;
    }

    internal static byte EncodeSrgb(double linear)
    {
        double encoded = linear <= .0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1 / 2.4) - .055;
        return (byte)Math.Clamp((int)Math.Round(encoded * 255), 0, 255);
    }

    private static int I32(ReadOnlySpan<byte> b,int pos)=>BinaryPrimitives.ReadInt32BigEndian(b[pos..]);
    private static double Fixed(ReadOnlySpan<byte> b,int pos)=>I32(b,pos)/65536d;

    private static double[]? Response(ReadOnlyMemory<byte> tag)
    {
        var curve = IccToneCurve.Parse(tag, out _);
        if (curve == null) return null;
        var table = new double[256];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = curve.Evaluate(i / 255d);
            if (!double.IsFinite(table[i])) return null;
        }
        return table;
    }

    public uint Convert(uint pixel)
    {
        double r=curves[0][(byte)(pixel>>16)],g=curves[1][(byte)(pixel>>8)],b=curves[2][(byte)pixel];
        uint result=pixel&0xff000000;
        for(int c=0;c<3;c++)
        {
            double linear=matrix[c,0]*r+matrix[c,1]*g+matrix[c,2]*b;
            result |= (uint)EncodeSrgb(linear) << (16 - c * 8);
        }
        return result;
    }
}

namespace Iris.Imaging;

internal sealed partial class TiffReader
{
    private int horizontal = 2, vertical = 2;
    private readonly int[] luma = new int[256], redCr = new int[256], blueCb = new int[256],
        greenCr = new int[256], greenCb = new int[256];

    private bool ConfigureYcbcr(bool tiled, int columns)
    {
        if (fields.TryGetValue(530,out var subsampling))
        {
            if (subsampling.Count != 2) return false;
            horizontal = checked((int)Value(subsampling,0));
            vertical = checked((int)Value(subsampling,1));
        }
        if (horizontal is not (1 or 2 or 4) || vertical is not (1 or 2 or 4) || predictor != 1) return false;
        if (compression == 7 && !separate) return true;
        if (!separate && tiled && horizontal == 4 && vertical == 4 && width%columns != 0) return false;
        double kr = .299, kg = .587, kb = .114;
        if (fields.TryGetValue(529,out var coefficients))
        {
            if (coefficients.Count != 3 || coefficients.Type != 5) return false;
            kr = Ratio(coefficients,0); kg = Ratio(coefficients,1); kb = Ratio(coefficients,2);
            if (!(kr >= 0 && kr <= 1 && kg > 0 && kg <= 1 && kb >= 0 && kb <= 1)) return false;
        }
        double[] range = [0,255,128,255,128,255];
        if (fields.TryGetValue(532,out var levels))
        {
            if (levels.Count != 6 || levels.Type != 5) return false;
            for (int i = 0; i < 6; i++) range[i] = Ratio(levels,i);
            for (int i = 0; i < 6; i += 2) if (!(range[i+1] > range[i])) return false;
        }
        int Fixed(double value) => checked((int)Math.Floor(value*65536+.5));
        int r = Fixed(2-2*kr), b = Fixed(2-2*kb);
        int gc = -Fixed((2-2*kr)*kr/kg), gb = -Fixed((2-2*kb)*kb/kg);
        for (int i = 0; i < 256; i++)
        {
            luma[i] = checked((int)((i-range[0])*255/(range[1]-range[0])));
            int cb = checked((int)((i-range[2])*127/(range[3]-range[2])));
            int cr = checked((int)((i-range[4])*127/(range[5]-range[4])));
            redCr[i] = checked(cr*r+32768)>>16;
            blueCb[i] = checked(cb*b+32768)>>16;
            greenCr[i] = checked(cr*gc); greenCb[i] = checked(cb*gb+32768);
        }
        return true;
    }

    private double Ratio(Field f, int i)
    {
        var value = file.AsSpan(f.Position+i*8);
        return (double)U32(value)/U32(value[4..]);
    }

    private void StoreYcbcr(ReadOnlySpan<byte> data, int left, int top, int columns, int rows)
    {
        int unit = horizontal*vertical, endX = Math.Min(columns,width-left), endY = Math.Min(rows,height-top);
        for (int y = 0; y < endY; y += vertical)
        for (int x = 0; x < columns; x += horizontal)
        {
            int cb = data[unit], cr = data[unit+1];
            int red = redCr[cr], blue = blueCb[cb], green = (greenCr[cr]+greenCb[cb])>>16;
            for (int dy = 0; dy < Math.Min(vertical,endY-y); dy++)
            for (int dx = 0; dx < Math.Min(horizontal,endX-x); dx++)
            {
                int l = luma[data[dy*horizontal+dx]];
                pixels[(top+y+dy)*width+left+x+dx] = 0xff000000u | (uint)(Math.Clamp(l+red,0,255)<<16 |
                    Math.Clamp(l+green,0,255)<<8 | Math.Clamp(l+blue,0,255));
            }
            data = data[(unit+2)..];
        }
    }
}

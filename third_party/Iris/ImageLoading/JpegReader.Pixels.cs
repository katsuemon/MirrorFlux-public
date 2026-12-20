using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal sealed partial class JpegReader
{
    private static readonly int[] Zigzag =
    [
         0, 1, 8,16, 9, 2, 3,10,17,24,32,25,18,11, 4, 5,
        12,19,26,33,40,48,41,34,27,20,13, 6, 7,14,21,28,
        35,42,49,56,57,50,43,36,29,22,15,23,30,37,44,51,
        58,59,52,45,38,31,39,46,53,60,61,54,47,55,62,63
    ];

    private static double AanFactor(int n) => n == 0 ? 1 : Math.Sqrt(2) * Math.Cos(n * Math.PI / 16);
    private static readonly int[] AanScale = Enumerable.Range(0,64)
        .Select(k => (int)Math.Round(16384 * AanFactor(k / 8) * AanFactor(k % 8))).ToArray();

    private static int Mul(int value, int factor) => (value * factor) >> 8;

    private static void Transform(Span<int> vector, int offset, int stride)
    {
        int a0 = vector[offset], a1 = vector[offset+stride], a2 = vector[offset+2*stride], a3 = vector[offset+3*stride];
        int a4 = vector[offset+4*stride], a5 = vector[offset+5*stride], a6 = vector[offset+6*stride], a7 = vector[offset+7*stride];
        int evenSum = a2+a6, evenDiff = Mul(a2-a6,362) - evenSum;
        int even0 = a0+a4+evenSum, even3 = a0+a4-evenSum;
        int even1 = a0-a4+evenDiff, even2 = a0-a4-evenDiff;
        int sum53 = a5+a3, diff53 = a5-a3, sum17 = a1+a7, diff17 = a1-a7;
        int shared = Mul(diff53+diff17,473);
        int odd7 = sum17+sum53;
        int odd6 = shared - Mul(diff53,669) - odd7;
        int odd5 = Mul(sum17-sum53,362) - odd6;
        int odd4 = Mul(diff17,277) - shared + odd5;
        vector[offset] = even0+odd7; vector[offset+7*stride] = even0-odd7;
        vector[offset+stride] = even1+odd6; vector[offset+6*stride] = even1-odd6;
        vector[offset+2*stride] = even2+odd5; vector[offset+5*stride] = even2-odd5;
        vector[offset+3*stride] = even3-odd4; vector[offset+4*stride] = even3+odd4;
    }

    private static void StoreBlock(Component c, ReadOnlySpan<short> coefficients, int blockX, int blockY)
    {
        if (c.Accurate) { AccurateBlock(c,coefficients,blockX,blockY); return; }
        var scale = c.Scale!;
        int stride = c.BlocksWide * 8;
        int location = blockY * 8 * stride + blockX * 8;
        if (!coefficients[1..].ContainsAnyExcept((short)0))
        {
            byte dc = (byte)Math.Clamp(((coefficients[0] * scale[0] + 16) >> 5) + 128, 0, 255);
            for (int y = 0; y < 8; y++) c.Samples.AsSpan(location + y * stride, 8).Fill(dc);
            return;
        }
        Span<int> values = stackalloc int[64];
        for (int k = 0; k < 64; k++) values[k] = coefficients[k] * scale[k];
        for (int i = 0; i < 8; i++) Transform(values, i, 8);
        for (int y = 0; y < 8; y++)
        {
            int start = y * 8;
            Transform(values, start, 1);
            var target = c.Samples.AsSpan(location + y * stride, 8);
            for (int x = 0; x < 8; x++)
                target[x] = (byte)Math.Clamp(((values[start+x] + 16) >> 5) + 128, 0, 255);
        }
    }

    private void FinishProgressive()
    {
        foreach (var c in components)
        {
            c.Samples = new byte[checked(c.BlocksWide*c.BlocksHigh*c.BlockWidth*c.BlockHeight)];
            for (int y = 0; y < c.Rows; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < c.Columns; x++)
                    StoreBlock(c, c.Coefficients.AsSpan(64*(y*c.BlocksWide+x),64), x, y);
            }
            c.Coefficients = [];
        }
    }

    private BitmapSource Render()
    {
        bool gray = components.Length == 1, four = components.Length == 4;
        bool standardYcc = HasIds(1, 2, 3), wideYcc = HasIds(1, 34, 35);
        bool rgb = tiffRgb ?? (HasIds('R', 'G', 'B') || !standardYcc && !wideYcc && !jfif && adobe == 0);
        int chromaScale = wideYcc ? 2 : 1;
        var pixels = new uint[width * height];
        Span<int> offsets = stackalloc int[4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < components.Length; i++)
            {
                var c = components[i]; offsets[i] = (int)((long)y*c.V*c.BlockHeight/(8*maxV))*c.BlocksWide*c.BlockWidth;
            }
            if (components.Length == 3 && !rgb && components[0].H == maxH &&
                components[1].H == components[2].H && maxH % components[1].H == 0)
            {
                var yRow = components[0].Samples.AsSpan(offsets[0], width);
                var cbRow = components[1].Samples.AsSpan(offsets[1]);
                var crRow = components[2].Samples.AsSpan(offsets[2]);
                if (interpolateChroma && components[0].V == maxV && components[1].V == components[2].V &&
                    maxH / components[1].H is 1 or 2 && (maxV == components[1].V || maxV == 2 * components[1].V))
                {
                    var row = pixels.AsSpan(y * width, width);
                    for (int x = 0; x < width; x++)
                    {
                        ColorOffsets(CenteredChroma(components[1], x, y), CenteredChroma(components[2], x, y),
                            chromaScale, out int red, out int green, out int blue, cbGreen: -22554);
                        int value = yRow[x];
                        row[x] = 0xff000000u | (uint)(Math.Clamp(value + red, 0, 255) << 16 |
                            Math.Clamp(value + green, 0, 255) << 8 | Math.Clamp(value + blue, 0, 255));
                    }
                    continue;
                }
                WriteYcbcrRow(yRow, cbRow, crRow, pixels.AsSpan(y * width, width), 8*maxH / (components[1].H*components[1].BlockWidth), chromaScale);
                continue;
            }
            for (int x = 0; x < width; x++)
            {
                int v0 = Value(0, x, offsets);
                int r = v0, g = v0, b = v0;
                if (!gray)
                {
                    int v1 = Value(1, x, offsets), v2 = Value(2, x, offsets);
                    if (four ? adobe != 2 : rgb)
                    {
                        g = v1; b = v2;
                        if (subtractGreen) { r = (r + g - 128) & 255; b = (b + g - 128) & 255; }
                    }
                    else
                    {
                        ColorOffsets(v1, v2, chromaScale, out int dr, out int dg, out int db);
                        r = Math.Clamp(v0 + dr, 0, 255); g = Math.Clamp(v0 + dg, 0, 255); b = Math.Clamp(v0 + db, 0, 255);
                    }
                    if (four)
                    {
                        int k = Value(3, x, offsets);
                        if (adobe == 2) { r = 255-r; g = 255-g; b = 255-b; }
                        r = r*k/255; g = g*k/255; b = b*k/255;
                    }
                }
                pixels[y*width+x] = 0xff000000u | (uint)(r << 16 | g << 8 | b);
            }
        }
        return PackedRaster.Freeze(width, height, pixels);
    }

    private int CenteredChroma(Component c, int x, int y)
    {
        bool horizontal = maxH == c.H * 2, vertical = maxV == c.V * 2;
        int stride = c.BlocksWide * 8;
        int column = horizontal ? x / 2 : x, row = vertical ? y / 2 : y;
        if (horizontal && width <= 4) return c.Samples[row * stride + column];
        int adjacent = vertical ? Math.Clamp(row + ((y & 1) == 0 ? -1 : 1), 0, (height - 1) / 2) : row;
        int Sample(int i) => c.Samples[row * stride + i] * 3 + c.Samples[adjacent * stride + i];
        if (!horizontal) return (Sample(column) + ((y & 1) == 0 ? 1 : 2)) >> 2;
        int other = Math.Clamp(column + ((x & 1) == 0 ? -1 : 1), 0, (width - 1) / 2);
        int bias = vertical ? ((x & 1) == 0 ? 8 : 7) : ((x & 1) == 0 ? 4 : 8);
        return (3 * Sample(column) + Sample(other) + bias) >> 4;
    }

    private bool HasIds(int a, int b, int c) => components.Length == 3 && components[0].Id == a &&
        components[1].Id == b && components[2].Id == c;

    private static void ColorOffsets(int cb, int cr, int scale, out int red, out int green, out int blue, int cbGreen = -22553)
    {
        cb = (cb - 128) * scale; cr = (cr - 128) * scale;
        red = (91881*cr + 32768) >> 16;
        green = (cbGreen*cb - 46802*cr + 32768) >> 16;
        blue = (116130*cb + 32768) >> 16;
    }

    private static void WriteYcbcrRow(ReadOnlySpan<byte> luma, ReadOnlySpan<byte> cb, ReadOnlySpan<byte> cr,
        Span<uint> target, int repeat, int scale)
    {
        int x = 0;
        for (int chroma = 0; x < target.Length; chroma++)
        {
            ColorOffsets(cb[chroma], cr[chroma], scale, out int red, out int green, out int blue);
            int end = Math.Min(x + repeat, target.Length);
            while (x < end)
            {
                int y = luma[x];
                target[x++] = 0xff000000u | (uint)(Math.Clamp(y+red,0,255) << 16 |
                    Math.Clamp(y+green,0,255) << 8 | Math.Clamp(y+blue,0,255));
            }
        }
    }

    private int Value(int i, int x, ReadOnlySpan<int> offsets)
    {
        var c = components[i];
        return c.Samples[offsets[i] + (int)((long)x*c.H*c.BlockWidth/(maxH*8))];
    }
}

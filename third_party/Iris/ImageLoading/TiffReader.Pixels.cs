namespace Iris.Imaging;

internal sealed partial class TiffReader
{
    private uint Sample(ReadOnlySpan<byte> line, int i) => depth switch
    {
        8 => line[i],
        16 => U16(line[(i*2)..]),
        32 => U32(line[(i*4)..]),
        _ => (uint)(line[i/(8/depth)] >> (8-depth-i%(8/depth)*depth)) & ((1u<<depth)-1)
    };

    private int ToByte(uint value) => format == 3
        ? FloatRasterReader.Sample(depth == 16 ? (float)BitConverter.UInt16BitsToHalf((ushort)value) : BitConverter.UInt32BitsToSingle(value))
        : depth == 16 ? (int)((value+128)/257) : (int)value;

    private void StoreRow(ReadOnlySpan<byte> line, int offset, int count, int plane)
    {
        if (format == 4)
        {
            StoreUntypedRow(line, pixels.AsSpan(offset, count), plane);
            return;
        }
        if (doubleGray != null)
        {
            for (int x = 0; x < count; x++)
                doubleGray[offset + x] = BitConverter.UInt64BitsToDouble(U64(line[(x * 8)..]));
            return;
        }
        if (photo == 3)
        {
            if (samples == 1)
            {
                for (int x = 0; x < count; x++) pixels[offset + x] = palette[Sample(line, x)];
            }
            else if (!separate || plane == 0)
            {
                int step = separate ? 1 : samples;
                for (int x = 0; x < count; x++)
                {
                    int i = x * step;
                    pixels[offset + x] = separate ? line[i] : (uint)(line[i] | line[i + 1] << 8);
                }
            }
            else if (plane == 1)
            {
                for (int x = 0; x < count; x++) pixels[offset + x] |= (uint)line[x] << 8;
            }
            return;
        }
        if (photo == 8)
        {
            for (int x = 0; x < count; x++)
            {
                int i = 3 * x;
                pixels[offset + x] = LabPixel(line[i], (sbyte)line[i + 1], (sbyte)line[i + 2]);
            }
            return;
        }
        if (!separate && depth == 8 && photo == 2 && samples is 3 or 4)
        {
            PackedRaster.ReadRgb8(line,pixels.AsSpan(offset,count),samples == 4);
            return;
        }
        if (depth == 8 && samples == 1 && photo is 0 or 1)
        {
            int invert = photo == 0 ? 255 : 0;
            for (int x = 0; x < count; x++) pixels[offset+x] = 0xff000000u | (uint)(line[x]^invert)*0x010101u;
            return;
        }
        int channels = separate ? 1 : samples;
        int displayChannels = photo switch { 0 or 1 => 2, 5 => 5, _ => 4 };
        if (separate && plane >= displayChannels) return;
        int used = Math.Min(channels, displayChannels);
        for (int x = 0; x < count; x++)
        {
            int pos = offset+x, start = x*channels;
            for (int j = 0; j < used; j++)
            {
                int c = separate ? plane : j;
                uint v = Sample(line,start+j);
                if (photo is 0 or 1)
                {
                    if (depth >= 16)
                    {
                        if (c == 0) pixels[pos] = v;
                        else if (depth == 16) pixels[pos] |= v<<16;
                    }
                    else if (c == 0)
                    {
                        uint mask = (1u<<depth)-1, gray = (photo == 0 ? mask-v : v)*255/mask;
                        pixels[pos] = (pixels[pos]&0xff000000u) | gray*0x010101u;
                        if (samples == 1) pixels[pos] |= 0xff000000u;
                    }
                    else pixels[pos] |= v<<24;
                }
                else if (c == 4) inkAlpha![pos] = (byte)v;
                else
                {
                    int shift = c switch { 0 => 16, 1 => 8, 2 => 0, _ => 24 };
                    pixels[pos] |= (uint)ToByte(v)<<shift;
                    if (samples == 3) pixels[pos] |= 0xff000000u;
                }
            }
        }
    }

    private void StoreUntypedRow(ReadOnlySpan<byte> line, Span<uint> target, int plane)
    {
        if (depth == 16 && samples == 1)
        {
            for (int x = 0; x < target.Length; x++) target[x] = PackedRaster.From16((int)Sample(line, x), true);
            return;
        }
        int channels = separate ? 1 : samples;
        if (separate && plane >= 32 / depth) return;
        for (int x = 0; x < target.Length; x++)
        {
            int i = x * channels;
            uint packed = Sample(line, i);
            if (separate) target[x] |= PackedRaster.FromRgba32(packed << (plane * depth));
            else
            {
                if (depth == 16) packed |= Sample(line, i + 1) << 16;
                target[x] = PackedRaster.FromRgba32(packed);
            }
        }
    }

    private void FinishPixels()
    {
        if (format == 4) return;
        if (photo == 3 && samples > 1)
        {
            foreach (uint entry in pixels)
            {
                int index = (byte)entry;
                palette[index] = (palette[index] & 0x00ffffff) | ((entry >> 8) << 24);
            }
            for (int i = 0; i < pixels.Length; i++) pixels[i] = palette[(byte)pixels[i]];
            return;
        }
        if (photo is 0 or 1 && depth == 8 && samples > 2)
        {
            Span<byte> opacity = stackalloc byte[256];
            foreach (uint pixel in pixels) opacity[(byte)pixel] = (byte)(pixel >> 24);
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = (pixels[i] & 0x00ffffff) | (uint)opacity[(byte)pixels[i]] << 24;
        }
        if (photo is 0 or 1 or 32844 && depth >= 16)
        {
            if (depth == 16 && samples == 1 && format == 1)
            {
                uint min = 255, max = 0;
                foreach (uint v in pixels) { min = Math.Min(min,v); max = Math.Max(max,v); }
                PackedRaster.StretchGray16(pixels,min,max);
            }
            else
            {
                double min = 255, max = 0;
                double Numeric(int i)
                {
                    uint v = pixels[i];
                    if (doubleGray != null) return doubleGray[i];
                    if (format == 2) return depth == 16 ? (short)v : (int)v;
                    return format == 3 ? (double)BitConverter.UInt32BitsToSingle(v) : v;
                }
                for (int i = 0; i < pixels.Length; i++)
                {
                    double n = Numeric(i);
                    if (n < min) min = n;
                    if (n > max) max = n;
                }
                double scale = max == min ? 1 : 255 / (max - min);
                for (int i = 0; i < pixels.Length; i++)
                {
                    double n = Numeric(i);
                    if (max != min)
                        n = doubleGray != null ? (n - min) * scale : (n - min) * 255 / (max - min);
                    uint gray = (byte)Math.Clamp(Math.Floor(n + .5), 0, 255);
                    if (doubleGray != null && photo == 0) gray = 255 - gray;
                    pixels[i] = 0xff000000u | gray*0x010101u;
                }
            }
        }
        if (photo == 6 && separate)
        {
            for (int i = 0; i < pixels.Length; i++)
            {
                uint sample = pixels[i];
                int y = luma[(sample >> 16) & 255], cb = (int)(sample >> 8) & 255, cr = (int)sample & 255;
                int green = (greenCr[cr] + greenCb[cb]) >> 16;
                pixels[i] = 0xff000000u | (uint)(Math.Clamp(y + redCr[cr], 0, 255) << 16 |
                    Math.Clamp(y + green, 0, 255) << 8 | Math.Clamp(y + blueCb[cb], 0, 255));
            }
        }
        if (photo is 6 or 8)
        {
            int orientation = Scalar(274,1);
            if (orientation is 3 or 4 or 7 or 8) Array.Reverse(pixels);
            if (orientation is 2 or 4 or 6 or 8)
                for (int y = 0; y < height; y++) Array.Reverse(pixels,y*width,width);
        }
        if (photo != 5) return;
        for (int i = 0; i < pixels.Length; i++)
        {
            uint ink = pixels[i], k = 255-(ink>>24);
            uint red = (255-((ink>>16)&255))*k/255, green = (255-((ink>>8)&255))*k/255;
            uint blue = (255-(ink&255))*k/255;
            uint alpha = inkAlpha == null ? 255u : inkAlpha[i];
            pixels[i] = alpha<<24 | red<<16 | green<<8 | blue;
        }
    }
}

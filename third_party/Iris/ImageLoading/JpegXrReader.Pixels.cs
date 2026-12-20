namespace Iris.Imaging;

internal static partial class JpegXrReader
{
    private sealed partial class Plane
    {
        private int Display(int v) => Math.Clamp(128 + (scaled ? (v + 3) >> 3 : v), 0, 255);
        public uint Opaque => depth == SampleDepth.Float ? BitConverter.SingleToUInt32Bits(1f) : 255u;

        private uint FloatBits(int value)
        {
            int n = scaled ? (int)(((long)value + 3) >> 3) : value;
            uint mag = (uint)Math.Abs((long)n), unit = 1u << mantissa;
            int exponent = (int)(mag >> mantissa);
            uint fraction = mag & (unit - 1);
            if (exponent != 0) fraction |= unit;
            else exponent = 1;
            exponent += 127 - exponentBias;
            while (fraction != 0 && fraction < unit && exponent > 1)
            {
                fraction <<= 1;
                exponent--;
            }
            if (fraction < unit) exponent = 0;
            return (n < 0 ? 0x80000000u : 0) | (uint)exponent << 23 | ((fraction & (unit - 1)) << (23 - mantissa));
        }

        public uint GraySample(int index)
        {
            int value = block[0][index];
            if (depth == SampleDepth.Float) return FloatBits(value);
            if (depth == SampleDepth.Unsigned16)
            {
                long centered = (32768 >> shift) + (scaled ? ((long)value + 4) >> 3 : value);
                return (uint)Math.Clamp(centered << shift, 0L, 65535L);
            }
            if (depth is SampleDepth.WhiteOne or SampleDepth.BlackOne)
            {
                bool set = (scaled ? ((long)value + 4) >> 3 : value) > 0;
                return set == (depth == SampleDepth.WhiteOne) ? 255u : 0u;
            }
            return (uint)Display(value);
        }
        private int PackedChannel(int coefficient, bool green)
        {
            int bias = depth == SampleDepth.Rgb565 ? 32 : 16;
            int value = (scaled ? (coefficient + 3) >> 3 : coefficient) + bias;
            if (depth == SampleDepth.Rgb565 && !green) value >>= 1;
            int maximum = depth == SampleDepth.Rgb565 && green ? 63 : 31;
            return Math.Clamp(value, 0, maximum) * 255 / maximum;
        }
        public uint Color(int index, PixelLayout format, uint alpha)
        {
            if (format == PixelLayout.Cmyk32)
            {
                int luma = block[0][index], u = block[1][index], vInk = block[2][index];
                int k = block[3][index] + (luma >> 1), m = k - luma - (u >> 1);
                int c = u + m + (vInk >> 1), y = c - vInk;
                return (uint)(Ink(c, 64) | Ink(m, 64) << 8 | Ink(y, 64) << 16 | Ink(k, -64) << 24);
            }
            if (components == 1 && IsGray(format)) return 0xff000000 | GraySample(index) * 0x010101;
            int t = components == 1 ? 0 : -block[1][index], v = components == 1 ? 0 : block[2][index];
            int green = block[0][index] - (t >> 1), red = t + green - ((v + 1) >> 1);
            int blue = v + red;
            if (depth == SampleDepth.Float)
            {
                float a = BitConverter.UInt32BitsToSingle(alpha);
                float r = BitConverter.UInt32BitsToSingle(FloatBits(red));
                float g = BitConverter.UInt32BitsToSingle(FloatBits(green));
                float b = BitConverter.UInt32BitsToSingle(FloatBits(blue));
                if (format == PixelLayout.PrgbaFloat)
                {
                    if (!(a > 0)) return 0;
                    r /= a;
                    g /= a;
                    b /= a;
                }
                return (uint)(FloatRasterReader.Sample(a) << 24 | FloatRasterReader.Sample(r) << 16 |
                    FloatRasterReader.Sample(g) << 8 | FloatRasterReader.Sample(b));
            }
            if (depth is SampleDepth.Rgb555 or SampleDepth.Rgb565)
            {
                if (!packRgb) (red, blue) = (blue, red);
                return 0xff000000 | (uint)(PackedChannel(red, false) << 16 | PackedChannel(green, true) << 8 | PackedChannel(blue, false));
            }
            red = Display(red);
            green = Display(green);
            blue = Display(blue);
            if (format == PixelLayout.Pbgra32 && alpha < 255)
            {
                if (alpha == 0) return 0;
                uint scale = (255u << 16) / alpha;
                red = Straight(red, scale);
                green = Straight(green, scale);
                blue = Straight(blue, scale);
            }
            return (alpha << 24) | (uint)(red << 16 | green << 8 | blue);
        }

        private int Ink(int value, int bias) => Math.Clamp(bias + (scaled ? (value + 3) >> 3 : value), 0, 255);

        private static int Straight(int value, uint scale) => (int)Math.Min(255u, ((uint)value * scale) >> 16);
    }
}

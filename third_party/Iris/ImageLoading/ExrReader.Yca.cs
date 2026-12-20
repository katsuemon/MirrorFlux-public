using System.Buffers.Binary;
using System.IO;
using System.Numerics;

namespace Iris.Imaging;

internal static partial class ExrReader
{
    private sealed class YcaImage(int width, int height, float[]? primaries)
    {
        private readonly Half[] luminance = new Half[checked(width * height)];
        private readonly Half[] redChroma = new Half[checked(width * (height / 2))];
        private readonly Half[] blueChroma = new Half[checked(width * (height / 2))];
        private readonly Vector3 weights = LuminanceWeights(primaries);
        private static readonly float[] taps = [0.002128f, -0.007540f, 0.019597f, -0.043159f,
            0.087929f, -0.186077f, 0.627123f, 0.627123f, -0.186077f, 0.087929f,
            -0.043159f, 0.019597f, -0.007540f, 0.002128f];

        private static Vector3 LuminanceWeights(float[]? xy)
        {
            xy ??= [0.64f,0.33f,0.30f,0.60f,0.15f,0.06f,0.3127f,0.3290f];
            float rx = xy[0] - xy[4], ry = xy[1] - xy[5], gx = xy[2] - xy[4], gy = xy[3] - xy[5];
            float wx = xy[6] - xy[4], wy = xy[7] - xy[5], det = rx * gy - ry * gx;
            float r = (wx * gy - wy * gx) / det, g = (rx * wy - ry * wx) / det;
            var w = new Vector3(r * xy[1], g * xy[3], (1 - r - g) * xy[5]) / xy[7];
            if (!float.IsFinite(w.X) || !float.IsFinite(w.Y) || !float.IsFinite(w.Z) || w.Y == 0)
                throw new InvalidDataException("Invalid OpenEXR chromaticities");
            return w;
        }

        public void Read(Channel channel, int row, ReadOnlySpan<byte> data)
        {
            int step = channel.XSampling;
            Half[] dest = channel.Component switch { 4 => luminance, 5 => redChroma, _ => blueChroma };
            int offset = row / channel.YSampling * width;
            for (int x = 0; x < width; x += step, data = data[channel.Size..])
                dest[offset + x] = channel.Type switch
                {
                    1 => BinaryPrimitives.ReadHalfLittleEndian(data),
                    2 => (Half)BinaryPrimitives.ReadSingleLittleEndian(data),
                    _ => (Half)BinaryPrimitives.ReadUInt32LittleEndian(data)
                };
        }

        private Half Interpolate(Half[] plane, int row, int column, bool horizontal)
        {
            float sum = 0;
            for (int i = 0; i < taps.Length; i++)
            {
                int offset = 2 * i - 13;
                int y = horizontal ? row : Math.Clamp(row + offset, 0, height - 2);
                int x = horizontal ? Math.Clamp(column + offset, 0, width - 2) : column;
                sum += (float)plane[y / 2 * width + x] * taps[i];
            }
            return (Half)sum;
        }

        private static Vector3 RoundToHalf(Vector3 v) => new((float)(Half)v.X, (float)(Half)v.Y, (float)(Half)v.Z);
        private static float Luma(Vector3 rgb, Vector3 w) => rgb.X * w.X + rgb.Y * w.Y + rgb.Z * w.Z;

        private void DecodeRow(int row, Vector3[] rgb)
        {
            int sourceRow = row < 0 ? 0 : row >= height ? height - 2 : row;
            for (int x = 0; x < width; x++)
            {
                int index = sourceRow / 2 * width + x;
                float ry = (float)((row & 1) == 0 ? redChroma[index] : Interpolate(redChroma, row, x, false));
                float by = (float)((row & 1) == 0 ? blueChroma[index] : Interpolate(blueChroma, row, x, false));
                float y = (float)luminance[sourceRow * width + x];
                float r = (ry + 1) * y, b = (by + 1) * y;
                float g = ry == 0 && by == 0 ? y : (y - r * weights.X - b * weights.Z) / weights.Y;
                rgb[x] = RoundToHalf(new(r,g,b));
            }
        }

        private static float Saturation(Vector3 v)
        {
            float hi = Math.Max(v.X, Math.Max(v.Y, v.Z)), lo = Math.Min(v.X, Math.Min(v.Y, v.Z));
            return hi > 0 ? 1 - lo / hi : 0;
        }

        public void WriteRgb(byte[] pixels, CancellationToken token)
        {
            for (int y = 0; y < height; y += 2)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 1; x < width; x += 2)
                {
                    int i = y / 2 * width + x;
                    redChroma[i] = Interpolate(redChroma, y, x, true);
                    blueChroma[i] = Interpolate(blueChroma, y, x, true);
                }
            }
            var before = new Vector3[width];
            var center = new Vector3[width];
            var after = new Vector3[width];
            DecodeRow(-1, before);
            DecodeRow(0, center);
            for (int row = 0; row < height; row++)
            {
                token.ThrowIfCancellationRequested();
                DecodeRow(row + 1, after);
                for (int x = 0; x < width; x++)
                {
                    int left = Math.Max(0, x - 1), right = Math.Min(width - 1, x + 1);
                    float mean = Math.Min(1, (Saturation(before[left]) + Saturation(before[right]) +
                        Saturation(after[left]) + Saturation(after[right])) * 0.25f);
                    var color = center[x];
                    float saturation = Saturation(color), limit = Math.Min(1, 1 - (1 - mean) * 0.25f);
                    if (saturation > mean && saturation > limit)
                    {
                        var peak = new Vector3(Math.Max(color.X, Math.Max(color.Y, color.Z)));
                        var reduced = RoundToHalf(Vector3.Max(Vector3.Zero, peak - (peak - color) * (limit / saturation)));
                        float luma = Luma(reduced, weights);
                        color = luma > 0 ? RoundToHalf(reduced * (Luma(color, weights) / luma)) : reduced;
                    }
                    int dst = (row * width + x) * 4;
                    pixels[dst] = ToByte(color.Z); pixels[dst + 1] = ToByte(color.Y); pixels[dst + 2] = ToByte(color.X);
                }
                (before, center, after) = (center, after, before);
            }
        }

        private static byte ToByte(float v) => (byte)Math.Clamp(Math.Round(v * 255), 0, 255);
    }
}

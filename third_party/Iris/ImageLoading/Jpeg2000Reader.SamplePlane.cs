namespace Iris.Imaging;

internal static partial class Jpeg2000Reader
{
    private sealed class SamplePlane
    {
        private readonly int left, top, dx, dy, width, max, zero;
        private readonly ushort[] samples = [];
        private readonly int[]? wideSamples;
        private int rowOffset;

        public SamplePlane(int x0, int y0, int x1, int y1, int dx, int dy, int max, int zero)
        {
            this.dx = dx;
            this.dy = dy;
            this.max = max;
            this.zero = zero;
            left = Ceil(x0, dx);
            top = Ceil(y0, dy);
            width = Ceil(x1, dx) - left;
            int count = checked(width * (Ceil(y1, dy) - top));
            if (max > ushort.MaxValue) wideSamples = new int[count];
            else samples = new ushort[count];
        }

        public void Store(int[] tile, int x, int y, int stride, bool integers, long levelShift, CancellationToken token)
        {
            int target = (y - top) * width + x - left;
            for (int i = 0; i < tile.Length; i += stride, target += width)
            {
                token.ThrowIfCancellationRequested();
                for (int col = 0; col < stride; col++)
                {
                    int bits = tile[i + col];
                    long value = integers ? bits : (long)MathF.Round(BitConverter.Int32BitsToSingle(bits));
                    int sample = (int)Math.Clamp(value + levelShift, 0, max);
                    if (wideSamples != null) wideSamples[target + col] = sample;
                    else samples[target + col] = (ushort)sample;
                }
            }
        }

        public void SelectRow(int y) => rowOffset = (y / dy - top) * width;

        public int At(int x)
        {
            int column = x / dx - left;
            int index = rowOffset + column;
            if (rowOffset < 0 || column < 0 || width == 0) return zero;
            if (wideSamples != null) return (uint)index < wideSamples.Length ? wideSamples[index] : zero;
            return (uint)index < samples.Length ? samples[index] : zero;
        }
    }
}

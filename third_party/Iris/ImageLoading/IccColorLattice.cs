using System.Buffers.Binary;

namespace Iris.Imaging;

internal sealed class IccColorLattice
{
    private readonly ReadOnlyMemory<byte> samples;
    private readonly int precision;
    private readonly byte[] grid;

    private IccColorLattice(ReadOnlyMemory<byte> samples, int precision, byte[] grid)
    {
        this.samples = samples;
        this.precision = precision;
        this.grid = grid;
    }

    public static IccColorLattice? Parse(ReadOnlyMemory<byte> data, int precision, ReadOnlySpan<byte> grid, out int bytes)
    {
        bytes = 0;
        if (precision is not (1 or 2) || grid.Length is not (1 or 3 or 4)) return null;
        long required = 3 * precision;
        foreach (byte dimension in grid)
        {
            if (dimension < 2) return null;
            required *= dimension;
        }
        if (required > data.Length) return null;
        bytes = (int)required;
        return new(data[..bytes], precision, grid.ToArray());
    }

    private double Sample(int index) => precision == 1 ? samples.Span[index] / 255d :
        BinaryPrimitives.ReadUInt16BigEndian(samples.Span[(index * 2)..]) / 65535d;

    public void Interpolate(ReadOnlySpan<double> input, Span<double> pcs)
    {
        Span<double> fraction = stackalloc double[4];
        int cell = 0;
        for (int i = 0; i < grid.Length; i++)
        {
            double t = Math.Clamp(input[i], 0, 1) * (grid[i] - 1);
            int index = Math.Min((int)t, grid[i] - 2);
            fraction[i] = t - index;
            cell = cell * grid[i] + index;
        }
        int start = 3 * cell;
        if (grid.Length == 1)
        {
            for (int i = 0; i < 3; i++)
            {
                double a = Sample(start + i);
                pcs[i] = a + fraction[0] * (Sample(start + 3 + i) - a);
            }
        }
        else
        {
            var f = fraction.Slice(grid.Length - 3, 3);
            Span<int> stride = stackalloc int[] { 3 * grid[^1] * grid[^2], 3 * grid[^1], 3 };
            for (int i = 1; i < 3; i++)
                for (int j = i; j > 0 && f[j] > f[j-1]; j--)
                {
                    (f[j], f[j-1]) = (f[j-1], f[j]);
                    (stride[j], stride[j-1]) = (stride[j-1], stride[j]);
                }
            for (int i = 0; i < 3; i++)
            {
                double a = Tetrahedron(start + i, stride, f);
                if (grid.Length == 4)
                    a += fraction[0] * (Tetrahedron(start + 3 * grid[1] * grid[2] * grid[3] + i, stride, f) - a);
                pcs[i] = a;
            }
        }
    }

    private double Tetrahedron(int index, ReadOnlySpan<int> stride, ReadOnlySpan<double> fraction)
    {
        double a = Sample(index);
        double b = Sample(index += stride[0]);
        double c = Sample(index += stride[1]);
        double d = Sample(index + stride[2]);
        return a + fraction[0] * (b - a) + fraction[1] * (c - b) + fraction[2] * (d - c);
    }
}

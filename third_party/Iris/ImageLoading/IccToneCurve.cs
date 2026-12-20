using System.Buffers.Binary;

namespace Iris.Imaging;

internal sealed class IccToneCurve
{
    private readonly ReadOnlyMemory<byte> samples;
    private readonly int precision, function;
    private readonly double[] parameters;

    public IccToneCurve(ReadOnlyMemory<byte> samples, int precision)
    {
        this.samples = samples;
        this.precision = precision;
        parameters = [];
        function = -1;
    }

    private IccToneCurve(int function, double[] parameters)
    {
        this.function = function;
        this.parameters = parameters;
    }

    public static IccToneCurve? Parse(ReadOnlyMemory<byte> tag, out int length)
    {
        length = 0;
        var data = tag.Span;
        if (data.Length < 12) return null;
        if (data[..4].SequenceEqual("curv"u8))
        {
            int count = BinaryPrimitives.ReadInt32BigEndian(data[8..]);
            if (count < 0 || count > (data.Length - 12) / 2) return null;
            length = 12 + count * 2;
            return count switch
            {
                0 => new(-1, []),
                1 => new(0, [BinaryPrimitives.ReadUInt16BigEndian(data[12..]) / 256d]),
                _ => new(tag.Slice(12, count * 2), 2)
            };
        }
        if (!data[..4].SequenceEqual("para"u8)) return null;
        int type = BinaryPrimitives.ReadUInt16BigEndian(data[8..]);
        ReadOnlySpan<int> sizes = [1, 3, 4, 5, 7];
        if (type >= sizes.Length || data.Length < 12 + sizes[type] * 4) return null;
        double[] parameters = new double[7];
        for (int i = 0; i < sizes[type]; i++)
            parameters[i] = BinaryPrimitives.ReadInt32BigEndian(data[(12 + i * 4)..]) / 65536d;
        if (parameters[0] < 0 || type is 1 or 2 && parameters[1] == 0) return null;
        length = 12 + sizes[type] * 4;
        return new(type, parameters);
    }

    public double Evaluate(double x)
    {
        x = Math.Clamp(x, 0, 1);
        if (!samples.IsEmpty)
        {
            int count = samples.Length / precision;
            double t = x * (count - 1);
            int index = Math.Min((int)t, count - 2);
            double a = Sample(index);
            return a + (t - index) * (Sample(index + 1) - a);
        }
        var p = parameters;
        return function switch
        {
            -1 => x,
            0 => Math.Pow(x, p[0]),
            1 or 2 => (x >= -p[2] / p[1] ? Math.Pow(Math.Max(0, p[1] * x + p[2]), p[0]) : 0) + p[3],
            _ => x >= p[4] ? Math.Pow(Math.Max(0, p[1] * x + p[2]), p[0]) + p[5] : p[3] * x + p[6]
        };
    }

    private double Sample(int index) => precision == 1 ? samples.Span[index] / 255d :
        BinaryPrimitives.ReadUInt16BigEndian(samples.Span[(index * 2)..]) / 65535d;
}

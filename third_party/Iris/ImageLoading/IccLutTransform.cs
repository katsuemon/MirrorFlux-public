using System.Buffers.Binary;

namespace Iris.Imaging;

internal sealed class IccLutTransform(int channels, bool lab, bool legacyLab,
    IccToneCurve[]? inputCurves, IccColorLattice? lattice, IccToneCurve[]? middleCurves,
    double[]? matrix, IccToneCurve[] outputCurves)
{
    public int Channels => channels;

    public static IccLutTransform? TryCreate(byte[] profile)
    {
        if (profile.Length < 132 || profile[8] is not (2 or 4)) return null;
        var deviceClass = profile.AsSpan(12, 4);
        if (!deviceClass.SequenceEqual("scnr"u8) && !deviceClass.SequenceEqual("mntr"u8) &&
            !deviceClass.SequenceEqual("prtr"u8) && !deviceClass.SequenceEqual("spac"u8)) return null;
        int channels = BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(16)) switch
        {
            0x47524159 => 1, 0x52474220 => 3, 0x434d594b => 4, _ => 0
        };
        var pcs = profile.AsSpan(20, 4);
        bool lab = pcs.SequenceEqual("Lab "u8);
        if (channels == 0 || !lab && !pcs.SequenceEqual("XYZ "u8)) return null;
        var tags = RgbProfileTransform.ReadTags(profile);
        if (tags == null || tags.ContainsKey(0x44324231) || tags.ContainsKey(0x44324230)) return null;
        if (!tags.TryGetValue(0x41324231, out var table) && !tags.TryGetValue(0x41324230, out table)) return null;
        return table.Length >= 4 && table.Span[..4].SequenceEqual("mAB "u8)
            ? ReadMultiStage(table, channels, lab) : ReadLegacy(table, channels, lab);
    }

    private static IccLutTransform? ReadLegacy(ReadOnlyMemory<byte> table, int channels, bool lab)
    {
        var data = table.Span;
        if (data.Length < 48 || data[8] != channels || data[9] != 3 || data[10] < 2) return null;
        int precision = data[..4].SequenceEqual("mft1"u8) ? 1 : data[..4].SequenceEqual("mft2"u8) ? 2 : 0;
        if (precision == 0 || precision == 1 && !lab) return null;
        int header = precision == 1 ? 48 : 52;
        if (data.Length < header) return null;
        for (int i = 0; i < 9; i++)
            if (BinaryPrimitives.ReadInt32BigEndian(data[(12 + i * 4)..]) != (i % 4 == 0 ? 65536 : 0)) return null;
        int inputs = precision == 1 ? 256 : BinaryPrimitives.ReadUInt16BigEndian(data[48..]);
        int outputs = precision == 1 ? 256 : BinaryPrimitives.ReadUInt16BigEndian(data[50..]);
        if (inputs is < 2 or > 4096 || outputs is < 2 or > 4096) return null;
        int inputBytes = inputs * channels * precision;
        int outputBytes = outputs * 3 * precision;
        if (inputBytes + outputBytes > data.Length - header) return null;
        Span<byte> grid = stackalloc byte[channels];
        grid.Fill(data[10]);
        var lattice = IccColorLattice.Parse(table[(header + inputBytes)..], precision, grid, out int bytes);
        if (lattice == null || outputBytes > table.Length - header - inputBytes - bytes) return null;
        IccToneCurve[] Tables(int offset, int count, int entries)
        {
            var result = new IccToneCurve[count];
            for (int i = 0; i < count; i++, offset += entries * precision)
                result[i] = new(table.Slice(offset, entries * precision), precision);
            return result;
        }
        return new(channels, lab, precision == 2, Tables(header, channels, inputs), lattice, null, null,
            Tables(header + inputBytes + bytes, 3, outputs));
    }

    private static IccLutTransform? ReadMultiStage(ReadOnlyMemory<byte> table, int channels, bool lab)
    {
        var data = table.Span;
        if (data.Length < 32 || data[8] != channels || data[9] != 3) return null;
        var offsets = new int[5];
        for (int i = 0; i < offsets.Length; i++)
        {
            int offset = BinaryPrimitives.ReadInt32BigEndian(data[(12 + i * 4)..]);
            if (offset != 0 && (offset < 32 || offset >= data.Length || offset % 4 != 0)) return null;
            offsets[i] = offset;
        }
        var stages = new ReadOnlyMemory<byte>[5];
        for (int i = 0; i < stages.Length; i++)
        {
            int offset = offsets[i];
            if (offset == 0) continue;
            int end = table.Length;
            foreach (int other in offsets)
                if (other > offset && other < end) end = other;
            stages[i] = table[offset..end];
        }
        if (stages[1].IsEmpty != stages[2].IsEmpty || stages[3].IsEmpty != stages[4].IsEmpty) return null;
        var b = ReadCurves(stages[0], 3);
        if (b == null) return null;
        IccToneCurve[]? a = null, m = null;
        IccColorLattice? lattice = null;
        double[]? matrix = null;
        if (!stages[3].IsEmpty)
        {
            var clut = stages[3];
            if (clut.Length < 20) return null;
            lattice = IccColorLattice.Parse(clut[20..], clut.Span[16], clut.Span[..channels], out _);
            a = ReadCurves(stages[4], channels);
            if (lattice == null || a == null) return null;
        }
        else if (channels != 3) return null;
        if (!stages[1].IsEmpty)
        {
            if (stages[1].Length < 48) return null;
            m = ReadCurves(stages[2], 3);
            if (m == null) return null;
            matrix = new double[12];
            for (int i = 0; i < matrix.Length; i++)
                matrix[i] = BinaryPrimitives.ReadInt32BigEndian(stages[1].Span[(i * 4)..]) / 65536d;
        }
        return new(channels, lab, false, a, lattice, m, matrix, b);
    }

    private static IccToneCurve[]? ReadCurves(ReadOnlyMemory<byte> data, int count)
    {
        var result = new IccToneCurve[count];
        for (int i = 0; i < count; i++)
        {
            var curve = IccToneCurve.Parse(data, out int bytes);
            if (curve == null) return null;
            result[i] = curve;
            if (i + 1 < count)
            {
                long padded = ((long)bytes + 3) & ~3L;
                if (padded > data.Length) return null;
                data = data[(int)padded..];
            }
        }
        return result;
    }

    public void WriteSrgb(ReadOnlySpan<double> input, Span<byte> bgra)
    {
        Span<double> pcs = stackalloc double[3];
        if (lattice == null) input[..3].CopyTo(pcs);
        else
        {
            Span<double> shaped = stackalloc double[4];
            for (int i = 0; i < channels; i++) shaped[i] = inputCurves![i].Evaluate(input[i]);
            lattice.Interpolate(shaped, pcs);
        }
        if (matrix != null)
        {
            double c0 = middleCurves![0].Evaluate(pcs[0]), c1 = middleCurves[1].Evaluate(pcs[1]),
                c2 = middleCurves[2].Evaluate(pcs[2]);
            for (int i = 0; i < 3; i++)
                pcs[i] = matrix[i * 3] * c0 + matrix[i * 3 + 1] * c1 + matrix[i * 3 + 2] * c2 + matrix[9 + i];
        }
        for (int i = 0; i < 3; i++) pcs[i] = outputCurves[i].Evaluate(pcs[i]);
        double x, y, z;
        if (lab)
        {
            double scale = legacyLab ? 65535d / 65280 : 1;
            double fy = (100 * scale * pcs[0] + 16) / 116;
            static double Inverse(double t) => t > 6d / 29 ? t * t * t : 108d / 841 * (t - 4d / 29);
            x = .9642 * Inverse(fy + (255 * scale * pcs[1] - 128) / 500);
            y = Inverse(fy);
            z = .8249 * Inverse(fy - (255 * scale * pcs[2] - 128) / 200);
        }
        else
        {
            const double scale = 65535d / 32768;
            x = pcs[0] * scale;
            y = pcs[1] * scale;
            z = pcs[2] * scale;
        }
        bgra[2] = RgbProfileTransform.EncodeSrgb(3.13427431*x - 1.61727402*y - .49073480*z);
        bgra[1] = RgbProfileTransform.EncodeSrgb(-.97879557*x + 1.91616160*y + .03345405*z);
        bgra[0] = RgbProfileTransform.EncodeSrgb(.07197855*x - .22898989*y + 1.40574837*z);
    }
}

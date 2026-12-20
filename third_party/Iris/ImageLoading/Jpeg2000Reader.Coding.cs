namespace Iris.Imaging;

internal static partial class Jpeg2000Reader
{
    private readonly record struct ProgressionRange(int FirstResolution, int EndResolution, int FirstComponent,
        int EndComponent, int EndLayer, int Order);

    private static List<ProgressionRange>? ReadProgression(ReadOnlySpan<byte> data, int components)
    {
        int indexSize = components > 256 ? 2 : 1;
        int recordSize = 5 + 2 * indexSize;
        if (data.IsEmpty || data.Length % recordSize != 0) return null;
        var ranges = new List<ProgressionRange>(data.Length / recordSize);
        while (!data.IsEmpty)
        {
            int first = indexSize == 1 ? data[1] : U16(data[1..]);
            int end = indexSize == 1 ? (data[5] == 0 ? 256 : data[5]) : U16(data[6..]);
            var range = new ProgressionRange(data[0], data[3 + indexSize], first, Math.Min(components, end),
                U16(data[(1 + indexSize)..]), data[recordSize - 1]);
            if (range.FirstResolution >= range.EndResolution || range.EndResolution > 33 ||
                range.FirstComponent >= range.EndComponent ||
                range.EndLayer == 0 || range.Order > 4) return null;
            ranges.Add(range);
            data = data[recordSize..];
        }
        return ranges;
    }

    private static IEnumerable<(PacketSite Site, int Layer)> PacketsInRanges(List<PacketSite> sites,
        List<ProgressionRange> ranges, int layers, CancellationToken token)
    {
        var nextLayer = new int[sites.Count];
        int complete = 0;
        foreach (var range in ranges)
        {
            token.ThrowIfCancellationRequested();
            if (complete == sites.Count) yield break;
            int limit = Math.Min(layers, range.EndLayer);
            var selected = sites.Where(s => nextLayer[s.Index] < limit &&
                s.Resolution >= range.FirstResolution && s.Resolution < range.EndResolution &&
                s.Component >= range.FirstComponent && s.Component < range.EndComponent);
            foreach (var (site, layer) in PacketsInOrder(selected, range.Order, limit))
            {
                if (layer < nextLayer[site.Index]) continue;
                if (++nextLayer[site.Index] == layers) complete++;
                yield return (site, layer);
            }
        }
    }

    private sealed record ComponentCoding(int Levels, int BlockWidth, int BlockHeight, int BlockStyle,
        bool Reversible, byte[] Precincts)
    {
        public static ComponentCoding? Parse(ReadOnlySpan<byte> data, bool precincts)
        {
            if (data.Length < 5 || data[0] > 32 || data[1] > 8 || data[2] > 8 ||
                data[1] + data[2] > 8 || data[3] > 63 || data[4] > 1 ||
                data.Length != 5 + (precincts ? data[0] + 1 : 0)) return null;
            var sizes = data[5..].ToArray();
            if (sizes.Skip(1).Any(p => (p & 15) == 0 || (p >> 4) == 0)) return null;
            return new(data[0], 4 << data[1], 4 << data[2], data[3], data[4] != 0, sizes);
        }
    }

    private sealed record DefaultCoding(ComponentCoding Component, int Style, int Progression, int Layers, byte Transform)
    {
        public bool Mct => Transform == 1;
    }
    private sealed record TileCoding(DefaultCoding Default, ComponentCoding[] Components, Quantization[] Quant, int[] Roi);

    private sealed class CodingHeader(int componentCount)
    {
        private DefaultCoding? defaults;
        private Quantization? defaultQuant;
        private readonly ComponentCoding?[] component = new ComponentCoding?[componentCount];
        private readonly Quantization?[] quant = new Quantization?[componentCount];
        private readonly int?[] roi = new int?[componentCount];

        public bool Read(int marker, ReadOnlySpan<byte> data)
        {
            if (marker == 0xff52)
            {
                if (defaults != null || data.Length < 10 || data[0] > 7 || data[1] > 4 ||
                    U16(data[2..]) == 0 || data[4] > 2) return false;
                var coding = ComponentCoding.Parse(data[5..], (data[0] & 1) != 0);
                if (coding == null) return false;
                defaults = new(coding, data[0], data[1], U16(data[2..]), data[4]);
                return true;
            }
            if (marker == 0xff5c)
            {
                if (defaultQuant != null) return false;
                return (defaultQuant = Quantization.Parse(data)) != null;
            }
            int indexSize = componentCount > 256 ? 2 : 1;
            if (data.Length <= indexSize) return false;
            int c = indexSize == 1 ? data[0] : U16(data);
            if (c >= componentCount) return false;
            data = data[indexSize..];
            switch (marker)
            {
                case 0xff53 when data[0] <= 1 && component[c] == null:
                    return (component[c] = ComponentCoding.Parse(data[1..], data[0] != 0)) != null;
                case 0xff5d when quant[c] == null:
                    return (quant[c] = Quantization.Parse(data)) != null;
                case 0xff5e when data.Length == 2 && data[0] == 0 && roi[c] == null:
                    roi[c] = data[1];
                    return true;
                default:
                    return false;
            }
        }

        public TileCoding? Resolve(int count, CodingHeader? tile)
        {
            if (defaults == null || defaultQuant == null) return null;
            var coding = new ComponentCoding[count];
            var quantization = new Quantization[count];
            var shifts = new int[count];
            for (int c = 0; c < count; c++)
            {
                coding[c] = tile?.component[c] ?? tile?.defaults?.Component ?? component[c] ?? defaults.Component;
                quantization[c] = tile?.quant[c] ?? tile?.defaultQuant ?? quant[c] ?? defaultQuant;
                shifts[c] = tile?.roi[c] ?? roi[c] ?? 0;
                if (!quantization[c].Valid(coding[c].Levels, coding[c].Reversible)) return null;
            }
            var packetCoding = tile?.defaults ?? defaults;
            if (packetCoding.Mct && (count < 3 || coding.Take(3).Any(c => c.Reversible != coding[0].Reversible)))
                return null;
            return new(packetCoding, coding, quantization, shifts);
        }
    }
}

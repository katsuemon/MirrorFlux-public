using System.IO;
using System.Text;

namespace Iris.Imaging;

internal static partial class HeifProfile
{
    private enum Auxiliary { Unknown, Depth, Alpha }

    private sealed class ItemLinks
    {
        public List<uint>? Tiles;
        public HashSet<uint>? Auxiliaries;
        public uint? PremultipliedBy;
        public bool Unsupported;
    }

    private static Dictionary<uint, ItemLinks>? ReadImageReferences(Stream input, Box? refs, CancellationToken token)
    {
        Dictionary<uint, ItemLinks> index = [];
        if (refs is not {} container) return index;
        ItemLinks Links(uint id)
        {
            if (!index.TryGetValue(id, out var links)) index[id] = links = new();
            return links;
        }
        input.Position = container.Start;
        uint header = Number(input, 4, container.End);
        if (header is not (0 or 0x01000000)) return null;
        int idBytes = header == 0 ? 2 : 4;
        foreach (var entry in Boxes(input, input.Position, container.End))
        {
            token.ThrowIfCancellationRequested();
            input.Position = entry.Start;
            uint from = Number(input, idBytes, entry.End);
            int count = (int)Number(input, 2, entry.End);
            if (entry.End - input.Position != count * idBytes) return null;
            if (entry.Type is "cdsc" or "thmb") continue;
            var source = Links(from);
            if (entry.Type == "prem")
            {
                if (source.PremultipliedBy.HasValue || count != 1) source.Unsupported = true;
                else source.PremultipliedBy = Number(input, idBytes, entry.End);
                continue;
            }
            if (entry.Type == "dimg")
            {
                if (source.Tiles != null || count == 0) { source.Unsupported = true; continue; }
                source.Tiles = new(count);
                for (int i = 0; i < count; i++) source.Tiles.Add(Number(input, idBytes, entry.End));
                continue;
            }
            for (int i = 0; i < count; i++)
            {
                uint to = Number(input, idBytes, entry.End);
                var target = Links(to);
                if (entry.Type == "auxl" && from != to)
                {
                    target.Auxiliaries ??= [];
                    if (!target.Auxiliaries.Add(from) || target.Auxiliaries.Count > 64) target.Unsupported = true;
                }
                else source.Unsupported = target.Unsupported = true;
            }
        }
        return index;
    }

    private static Auxiliary AuxiliaryType(Stream input, List<Box> properties)
    {
        var kind = Auxiliary.Unknown;
        foreach (var property in properties)
        {
            if (property.Type != "auxC") continue;
            input.Position = property.Start;
            if (kind != Auxiliary.Unknown || Number(input, 4, property.End) != 0) return Auxiliary.Unknown;
            Span<byte> name = new byte[Math.Min(96L, property.End - input.Position)];
            input.ReadExactly(name);
            int end = name.IndexOf((byte)0);
            if (end < 0) return Auxiliary.Unknown;
            string urn = Encoding.ASCII.GetString(name[..end]);
            kind = urn.StartsWith("urn:com:apple:photo:", StringComparison.Ordinal) ? Auxiliary.Depth : urn switch
            {
                "urn:mpeg:hevc:2015:auxid:1" or "urn:mpeg:avc:2015:auxid:1" or
                "urn:mpeg:mpegB:cicp:systems:auxiliary:alpha" => Auxiliary.Alpha,
                "urn:mpeg:hevc:2015:auxid:2" or "urn:mpeg:mpegB:cicp:systems:auxiliary:depth" => Auxiliary.Depth,
                _ => Auxiliary.Unknown
            };
            if (kind == Auxiliary.Unknown) return kind;
        }
        return kind;
    }

    private static void ApplyAlpha(Raster master, Raster alpha, bool premultiplied, CancellationToken token)
    {
        for (int y = 0; y < master.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = (int)((long)y * alpha.Height / master.Height) * alpha.Width;
            int pixel = y * master.Width * 4;
            for (int x = 0; x < master.Width; x++, pixel += 4)
            {
                // Gray is replicated to RGB by Unpack. An RGB auxiliary supplies its red plane.
                int source = row + (int)((long)x * alpha.Width / master.Width);
                int opacity = alpha.Pixels[source * 4 + 2];
                master.Pixels[pixel + 3] = (byte)opacity;
                if (premultiplied && opacity < 255)
                {
                    for (int c = pixel; c < pixel + 3; c++)
                        master.Pixels[c] = opacity == 0 ? (byte)0 :
                            (byte)Math.Min(255, (master.Pixels[c] * 255 + opacity / 2) / opacity);
                }
            }
        }
    }
}

using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Iris.Imaging;

internal static partial class HeifProfile
{
    private readonly record struct Box(string Type, long Start, long End);

    private static IEnumerable<Box> Boxes(Stream input, long start, long end)
    {
        byte[] header = new byte[8];
        while (start < end)
        {
            if (end - start < 8) throw new EndOfStreamException();
            input.Position = start;
            input.ReadExactly(header);
            string type = Encoding.ASCII.GetString(header, 4, 4);
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size == 1)
            {
                if (end - start < 16) throw new EndOfStreamException();
                input.ReadExactly(header);
                size = BinaryPrimitives.ReadUInt64BigEndian(header);
            }
            if (size == 0) size = (ulong)(end - start);
            if (size > (ulong)(end-start) || size < (ulong)(input.Position-start)) throw new InvalidDataException();
            start += (long)size;
            yield return new(type, input.Position, start);
        }
    }

    private static uint Number(Stream input, int bytes, long end)
    {
        if (bytes > end - input.Position) throw new EndOfStreamException();
        Span<byte> value = stackalloc byte[4];
        value.Clear();
        input.ReadExactly(value[(4-bytes)..]);
        return BinaryPrimitives.ReadUInt32BigEndian(value);
    }

    internal static EmbeddedColorProfile Read(Stream input)
    {
        try
        {
            foreach (var meta in Boxes(input, input.Position, input.Length))
            {
                if (meta.Type != "meta") continue;
                input.Position = meta.Start;
                if (Number(input, 4, meta.End) != 0) return EmbeddedColorProfile.Unknown;
                uint? primary = null;
                Box? properties = null;
                foreach (var child in Boxes(input, meta.Start+4, meta.End))
                {
                    if (child.Type == "iprp") properties = child;
                    if (child.Type != "pitm") continue;
                    input.Position = child.Start;
                    uint version = Number(input, 4, child.End) >> 24;
                    if (version > 1) return EmbeddedColorProfile.Unknown;
                    primary = Number(input, version == 0 ? 2 : 4, child.End);
                }
                if (primary is null) return EmbeddedColorProfile.Unknown;
                if (properties is null) return EmbeddedColorProfile.None;
                return ReadProperties(input, properties.Value, primary.Value);
            }
        }
        catch (InvalidDataException) { }
        catch (EndOfStreamException) { }
        return EmbeddedColorProfile.Unknown;
    }

    private static EmbeddedColorProfile ReadProperties(Stream input, Box container, uint primary)
    {
        var assigned=ReadPropertyIndex(input, container, [primary], default)?.For(primary);
        if(assigned==null) return EmbeddedColorProfile.Unknown;
        foreach(var property in assigned)
        {
            if(property.Type!="colr") continue;
            input.Position = property.Start;
            uint type = Number(input, 4, property.End);
            if (type is 0x70726f66 or 0x72494343)
                return EmbeddedColorProfile.Read(input, property.End-input.Position);
        }
        return EmbeddedColorProfile.None;
    }

    private sealed class PropertyIndex
    {
        public readonly List<Box> Table = [];
        public readonly Dictionary<uint, List<int>> Associations = [];

        public List<Box>? For(uint id)
        {
            List<Box> result = [];
            if (!Associations.TryGetValue(id, out var indices)) return result;
            foreach (int index in indices)
            {
                if (index == 0) continue;
                if (index > Table.Count) return null;
                result.Add(Table[index - 1]);
            }
            return result;
        }
    }

    private static PropertyIndex? ReadPropertyIndex(Stream input, Box container, HashSet<uint> needed, CancellationToken token)
    {
        var index = new PropertyIndex();
        foreach (var box in Boxes(input, container.Start, container.End))
        {
            if (box.Type == "ipco")
            {
                foreach (var property in Boxes(input, box.Start, box.End))
                {
                    index.Table.Add(property);
                }
            }
            else if (box.Type == "ipma")
            {
                input.Position = box.Start;
                uint flags = Number(input, 4, box.End);
                if ((flags >> 24) > 1 || (flags & 0xfffffe) != 0) return null;
                int idBytes = (flags >> 24) == 0 ? 2 : 4;
                int propertyBytes = (flags & 1) == 0 ? 1 : 2;
                uint entries = Number(input, 4, box.End);
                for (uint e = 0; e < entries; e++)
                {
                    token.ThrowIfCancellationRequested();
                    uint id = Number(input, idBytes, box.End);
                    int count = (int)Number(input, 1, box.End);
                    if (!needed.Contains(id))
                    {
                        if (count * propertyBytes > box.End - input.Position) throw new EndOfStreamException();
                        input.Position += count * propertyBytes;
                        continue;
                    }
                    if (!index.Associations.TryGetValue(id, out var associated)) index.Associations[id] = associated = [];
                    for (int i = 0; i < count; i++)
                        associated.Add((int)Number(input, propertyBytes, box.End) & (propertyBytes == 1 ? 127 : 32767));
                }
            }
        }
        return index;
    }
}

namespace Iris.Imaging;

internal sealed partial class TiffReader
{
    private sealed class BlockDirectory(TiffReader reader, Field offsets, Field sizes, int fileLength)
    {
        private int[]? inferred;
        public int Count => offsets.Count;

        public bool TryGet(int index, out int offset, out int length, int minimum = 1)
        {
            offset = 0;
            length = 0;
            ulong start = reader.Value(offsets, index);
            if (start < 8 || start >= (ulong)fileLength) return false;
            offset = (int)start;
            ulong declared = sizes.Count > index ? reader.Value(sizes, index) : 0;
            if (declared >= (ulong)minimum && declared <= (ulong)(fileLength - offset))
            {
                length = (int)declared;
                return true;
            }
            inferred ??= reader.InferBlockLengths(offsets);
            length = inferred[index];
            return length >= minimum;
        }
    }

    private BlockDirectory? GetBlocks(bool tiled, int count)
    {
        if (!fields.TryGetValue(tiled ? 324 : 273, out var offsets) || offsets.Count != count) return null;
        if (fields.TryGetValue(tiled ? 325 : 279, out var sizes) &&
            sizes.Count != count) return null;
        return new(this, offsets, sizes, file.Length);
    }

    private int[] InferBlockLengths(Field offsets)
    {
        var lengths = new int[offsets.Count];
        var regions = new List<(int Start, int End, int Block)>();
        bool big = U16(file.AsSpan(2)) == 43;
        int directory = checked((int)(big ? U64(file.AsSpan(8)) : U32(file.AsSpan(4))));
        int entries = checked((int)(big ? U64(file.AsSpan(directory)) : U16(file.AsSpan(directory))));
        int pos = directory + (big ? 8 : 2), entrySize = big ? 20 : 12, inlineSize = big ? 8 : 4;
        int nextPointer = checked(pos + entries * entrySize);
        if (nextPointer > file.Length - inlineSize) return lengths;
        regions.Add((0, big ? 16 : 8, -1));
        regions.Add((directory, nextPointer + inlineSize, -1));
        ulong next = big ? U64(file.AsSpan(nextPointer)) : U32(file.AsSpan(nextPointer));
        if (next > 0 && next < (ulong)file.Length) regions.Add(((int)next, (int)next + 1, -1));
        for (int i = 0; i < entries; i++, pos += entrySize)
        {
            var entry = file.AsSpan(pos, entrySize);
            int unit = U16(entry[2..]) switch
            {
                1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 or 11 or 13 => 4,
                5 or 10 or 12 or 16 or 17 or 18 => 8, _ => 0
            };
            ulong count = big ? U64(entry[4..]) : U32(entry[4..]);
            if (unit == 0 || count > (ulong)file.Length / (uint)unit) return lengths;
            int bytes = (int)count * unit;
            if (bytes <= inlineSize) continue;
            ulong at = big ? U64(entry[12..]) : U32(entry[8..]);
            if (at > (ulong)(file.Length - bytes)) return lengths;
            regions.Add(((int)at, (int)at + bytes, -1));
        }
        for (int i = 0; i < offsets.Count; i++)
        {
            ulong start = Value(offsets, i);
            if (start >= (ulong)file.Length) return lengths;
            regions.Add(((int)start, 0, i));
        }
        regions.Sort();
        int metadataEnd = 0;
        for (int i = 0; i < regions.Count;)
        {
            int first = i, start = regions[i].Start;
            do { metadataEnd = Math.Max(metadataEnd, regions[i++].End); }
            while (i < regions.Count && regions[i].Start == start);
            if (start < metadataEnd) continue;
            int end = i < regions.Count ? regions[i].Start : file.Length;
            for (int j = first; j < i; j++)
                if (regions[j].Block >= 0) lengths[regions[j].Block] = end - start;
        }
        return lengths;
    }
}

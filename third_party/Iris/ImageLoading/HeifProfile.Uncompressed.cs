using System.IO;

namespace Iris.Imaging;

internal static partial class HeifProfile
{
    private sealed record Component(int Kind, int Bits, int Alignment);
    private sealed record PixelLayout(Component[] Components, int Interleave, bool LittleEndian,
        int PixelSize, int RowAlignment, int TileAlignment, int Columns, int Rows);

    private static PixelLayout? ReadLayout(Stream input, Box config, Box definitions)
    {
        input.Position = definitions.Start;
        uint definitionCount = Number(input, 4, definitions.End);
        if (definitionCount is < 1 or > 256 || definitions.End - input.Position != definitionCount * 2) return null;
        var kinds = new int[definitionCount];
        for (int i = 0; i < kinds.Length; i++) kinds[i] = (int)Number(input, 2, definitions.End);

        input.Position = config.Start;
        if (Number(input, 4, config.End) != 0) return null;
        Number(input, 4, config.End); // The explicit fields describe the layout, including named profiles.
        uint count = Number(input, 4, config.End);
        if (count is < 1 or > 4 || config.End - input.Position != count * 5 + 24) return null;
        var components = new Component[count];
        var used = new HashSet<int>();
        for (int i = 0; i < components.Length; i++)
        {
            uint index = Number(input, 2, config.End);
            int bits = 1 + (int)Number(input, 1, config.End);
            uint format = Number(input, 1, config.End);
            int align = (int)Number(input, 1, config.End);
            if (index >= kinds.Length || bits > 16 || format != 0 || align > 2 || align > 0 && align * 8 < bits) return null;
            int kind = kinds[index];
            if (kind is not (0 or 4 or 5 or 6 or 7) || !used.Add(kind)) return null;
            components[i] = new(kind, bits, align);
        }
        used.Remove(7);
        if (!used.SetEquals([0]) && !used.SetEquals([4, 5, 6])) return null;
        if (Number(input, 1, config.End) != 0) return null;
        int interleave = (int)Number(input, 1, config.End);
        if (interleave is not (0 or 1 or 3) || Number(input, 1, config.End) != 0) return null;
        uint flags = Number(input, 1, config.End);
        if ((flags & 0x7f) != 0) return null;
        bool little = (flags & 0x80) != 0;
        if (little && components.Any(c => c.Alignment == 0 && c.Bits % 8 != 0)) return null;
        uint pixel = Number(input, 4, config.End), row = Number(input, 4, config.End), tile = Number(input, 4, config.End);
        uint columns = Number(input, 4, config.End), rows = Number(input, 4, config.End);
        if (pixel > int.MaxValue || row > int.MaxValue || tile > int.MaxValue ||
            columns >= int.MaxValue || rows >= int.MaxValue || pixel != 0 && interleave != 1 ||
            row != 0 && interleave == 3) return null;
        return new(components, interleave, little, (int)pixel, (int)row, (int)tile, (int)columns + 1, (int)rows + 1);
    }

    private static bool Unpack(byte[] data, byte[] bgra, int width, int height, PixelLayout layout, CancellationToken token)
    {
        if (width % layout.Columns != 0 || height % layout.Rows != 0) return false;
        int tileWidth = width / layout.Columns, tileHeight = height / layout.Rows;
        long bit = 0, limit = (long)data.Length * 8;
        if (layout.Components.All(c => c.Kind != 7))
            for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;

        bool Align(long start, int alignment)
        {
            long bytes = (bit - start + 7) / 8;
            if (alignment > 1) bytes = (bytes + alignment - 1) / alignment * alignment;
            bit = start + bytes * 8;
            return bit <= limit;
        }
        bool ReadComponent(Component c, int dst)
        {
            if (c.Alignment != 0) bit = (bit + 7) & ~7L;
            int bits = c.Alignment > 0 ? c.Alignment * 8 : c.Bits;
            if (limit - bit < bits) return false;
            int value;
            if ((bit & 7) == 0 && bits is 8 or 16)
            {
                int p = (int)(bit >> 3);
                value = bits == 8 ? data[p] : layout.LittleEndian ? data[p] | data[p+1] << 8 : data[p] << 8 | data[p+1];
                bit += bits;
            }
            else
            {
                value = 0;
                for (int n = 0; n < bits; n++, bit++)
                    value = (value << 1) | ((data[(int)(bit >> 3)] >> (7 - (int)(bit & 7))) & 1);
            }
            int max = (1 << c.Bits) - 1;
            byte sample = (byte)(((value & max) * 255 + max / 2) / max);
            switch (c.Kind)
            {
                case 0: bgra[dst] = bgra[dst+1] = bgra[dst+2] = sample; break;
                case 4: bgra[dst+2] = sample; break;
                case 5: bgra[dst+1] = sample; break;
                case 6: bgra[dst] = sample; break;
                case 7: bgra[dst+3] = sample; break;
            }
            return true;
        }
        bool ComponentRow(Component c, int dst)
        {
            token.ThrowIfCancellationRequested();
            long start = bit;
            for (int x = 0; x < tileWidth; x++, dst += 4)
                if (!ReadComponent(c, dst)) return false;
            return Align(start, layout.RowAlignment);
        }

        for (int ty = 0; ty < height; ty += tileHeight)
            for (int tx = 0; tx < width; tx += tileWidth)
            {
                long tileStart = bit;
                int offset = (ty * width + tx) * 4;
                if (layout.Interleave == 0)
                {
                    foreach (var c in layout.Components)
                        for (int y = 0; y < tileHeight; y++)
                            if (!ComponentRow(c, offset + y * width * 4)) return false;
                }
                else for (int y = 0; y < tileHeight; y++)
                {
                    int dst = offset + y * width * 4;
                    if (layout.Interleave == 3)
                    {
                        foreach (var c in layout.Components)
                            if (!ComponentRow(c, dst)) return false;
                        continue;
                    }
                    token.ThrowIfCancellationRequested();
                    long rowStart = bit;
                    for (int x = 0; x < tileWidth; x++, dst += 4)
                    {
                        long start = bit;
                        foreach (var c in layout.Components)
                            if (!ReadComponent(c, dst)) return false;
                        if (layout.PixelSize != 0)
                        {
                            long end = start + (long)layout.PixelSize * 8;
                            if (bit > end || end > limit) return false;
                            bit = end;
                        }
                    }
                    if (!Align(rowStart, layout.RowAlignment)) return false;
                }
                if (!Align(tileStart, layout.TileAlignment)) return false;
            }
        return bit == limit;
    }
}

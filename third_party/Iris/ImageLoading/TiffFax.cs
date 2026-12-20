namespace Iris.Imaging;

internal static class TiffFax
{
    private static readonly short[] White = RunTable("""
        00110101 000111 0111 1000 1011 1100 1110 1111
        10011 10100 00111 01000 001000 000011 110100 110101
        101010 101011 0100111 0001100 0001000 0010111 0000011 0000100
        0101000 0101011 0010011 0100100 0011000 00000010 00000011 00011010
        00011011 00010010 00010011 00010100 00010101 00010110 00010111 00101000
        00101001 00101010 00101011 00101100 00101101 00000100 00000101 00001010
        00001011 01010010 01010011 01010100 01010101 00100100 00100101 01011000
        01011001 01011010 01011011 01001010 01001011 00110010 00110011 00110100
        11011 10010 010111 0110111 00110110 00110111 01100100 01100101
        01101000 01100111 011001100 011001101 011010010 011010011 011010100 011010101
        011010110 011010111 011011000 011011001 011011010 011011011 010011000 010011001
        010011010 011000 010011011 00000001000 00000001100 00000001101 000000010010 000000010011
        000000010100 000000010101 000000010110 000000010111 000000011100 000000011101 000000011110 000000011111
        """);
    private static readonly short[] Black = RunTable("""
        0000110111 010 11 10 011 0011 0010 00011
        000101 000100 0000100 0000101 0000111 00000100 00000111 000011000
        0000010111 0000011000 0000001000 00001100111 00001101000 00001101100 00000110111 00000101000
        00000010111 00000011000 000011001010 000011001011 000011001100 000011001101 000001101000 000001101001
        000001101010 000001101011 000011010010 000011010011 000011010100 000011010101 000011010110 000011010111
        000001101100 000001101101 000011011010 000011011011 000001010100 000001010101 000001010110 000001010111
        000001100100 000001100101 000001010010 000001010011 000000100100 000000110111 000000111000 000000100111
        000000101000 000001011000 000001011001 000000101011 000000101100 000001011010 000001100110 000001100111
        0000001111 000011001000 000011001001 000001011011 000000110011 000000110100 000000110101 0000001101100
        0000001101101 0000001001010 0000001001011 0000001001100 0000001001101 0000001110010 0000001110011 0000001110100
        0000001110101 0000001110110 0000001110111 0000001010010 0000001010011 0000001010100 0000001010101 0000001011010
        0000001011011 0000001100100 0000001100101 00000001000 00000001100 00000001101 000000010010 000000010011
        000000010100 000000010101 000000010110 000000010111 000000011100 000000011101 000000011110 000000011111
        """);

    private static short[] RunTable(string codes)
    {
        var table = new short[1 << 13];
        var words = codes.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            int size = words[i].Length;
            int start = Convert.ToInt32(words[i],2) << (13-size);
            table.AsSpan(start,1 << (13-size)).Fill((short)((i<<4)|size));
        }
        return table;
    }

    private ref struct Bits(ReadOnlySpan<byte> source)
    {
        private readonly ReadOnlySpan<byte> bytes = source;
        private int position, available;
        private uint cache;

        private void Fill(int n)
        {
            while (available < n && position < bytes.Length) { cache = (cache<<8) | bytes[position++]; available += 8; }
        }

        public int Bit()
        {
            Fill(1);
            if (available == 0) return -1;
            return (int)((cache >> --available) & 1);
        }

        public bool EndOfLine()
        {
            int zeros = 0, v;
            while ((v = Bit()) == 0) zeros++;
            return v == 1 && zeros >= 11;
        }

        public void Align(int boundary)
        {
            long consumed = (long)position * 8 - available;
            int padding = (int)(-consumed & (boundary - 1));
            Fill(padding);
            available -= Math.Min(available, padding);
        }

        public int Run(bool black, int limit)
        {
            short[] table = black ? Black : White;
            int total = 0;
            while (true)
            {
                Fill(13);
                int prefix = (int)((available >= 13 ? cache >> (available-13) : cache << (13-available)) & 8191);
                int entry = table[prefix], size = entry & 15, i = entry >> 4;
                if (size == 0 || size > available) return -1;
                available -= size;
                int run = i < 64 ? i : (i-63)*64;
                if (run > limit-total) return -1;
                total += run;
                if (run < 64) return total;
            }
        }
    }

    public static bool Decode(ReadOnlySpan<byte> source, Span<byte> output, int width, int height,
        int compression, int options)
    {
        if (compression == 3 && (options & ~5) != 0 || compression == 4 && options != 0) return false;
        int stride = (width+7)/8;
        var bits = new Bits(source);
        bool mixed = compression == 3 && (options & 1) != 0;
        int[] changes = compression == 4 || mixed ? new int[checked(width+2)] : [];
        if (changes.Length != 0) changes[0] = changes[1] = width;
        output.Clear();
        for (int y = 0; y < height; y++)
        {
            bool oneDimensional = compression != 4;
            if (compression == 3)
            {
                if (!bits.EndOfLine()) return false;
                if (mixed)
                {
                    int mode = bits.Bit();
                    if (mode < 0) return false;
                    oneDimensional = mode == 1;
                }
            }
            var row = output.Slice(y*stride,stride);
            if (oneDimensional)
            {
                int x = 0; bool black = false;
                while (x < width)
                {
                    int run = bits.Run(black,width-x);
                    if (run < 0) return false;
                    if (black) Blacken(row,x,x+run);
                    x += run; black = !black;
                }
            }
            else if (!Decode2D(ref bits,row,width,changes)) return false;
            if (compression is 2 or 32771) bits.Align(compression == 2 ? 8 : 16);
            if (changes.Length != 0)
            {
                int count = 0, previous = 0;
                for (int x = 0; x < width; x++)
                {
                    int value = (row[x/8] >> (7-(x&7))) & 1;
                    if (value != previous) { changes[count++] = x; previous = value; }
                }
                changes[count] = changes[count+1] = width;
            }
        }
        return true;
    }

    private static bool Decode2D(ref Bits bits, scoped Span<byte> row, int width, int[] changes)
    {
        int x = 0, cursor = 0;
        bool black = false, initial = true;
        while (x < width)
        {
            if (!initial) while (changes[cursor] <= x) cursor++;
            initial = false;
            int b1 = cursor;
            if ((b1 & 1) != (black ? 1 : 0)) b1++;
            int zeros = 0, bit;
            while ((bit = bits.Bit()) == 0 && zeros < 6) zeros++;
            if (bit != 1 || zeros > 5) return false;
            if (zeros == 2)
            {
                int first = bits.Run(black,width-x);
                if (first < 0) return false;
                int second = bits.Run(!black,width-x-first);
                if (second < 0 || first+second == 0) return false;
                if (black) Blacken(row,x,x+first); else Blacken(row,x+first,x+first+second);
                x += first+second;
            }
            else if (zeros == 3)
            {
                int end = changes[b1] == width ? width : changes[b1+1];
                if (end <= x) return false;
                if (black) Blacken(row,x,end);
                x = end;
            }
            else
            {
                int delta = 0;
                if (zeros != 0)
                {
                    int sign = bits.Bit();
                    if (sign < 0) return false;
                    delta = (zeros == 1 ? 1 : zeros-2) * (sign == 1 ? 1 : -1);
                }
                int end = changes[b1]+delta;
                if (end < x || end > width) return false;
                if (black) Blacken(row,x,end);
                x = end; black = !black;
            }
        }
        return true;
    }

    private static void Blacken(Span<byte> row, int x, int end)
    {
        while (x < end && (x&7) != 0) { row[x/8] |= (byte)(128>>(x&7)); x++; }
        int whole = (end-x)/8;
        row.Slice(x/8,whole).Fill(255); x += whole*8;
        while (x < end) { row[x/8] |= (byte)(128>>(x&7)); x++; }
    }
}

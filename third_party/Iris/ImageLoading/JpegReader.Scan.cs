namespace Iris.Imaging;

internal sealed partial class JpegReader
{
    private sealed class Huffman
    {
        private readonly int[] limit = new int[17], offset = new int[17];
        private readonly byte[] values;
        private readonly ushort[] prefixes = new ushort[256];
        public Huffman(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> symbols)
        {
            values = symbols.ToArray();
            int code = 0, index = 0;
            for (int len = 1; len <= 16; len++)
            {
                code <<= 1;
                offset[len] = index - code;
                code += counts[len - 1];
                if (code >= 1 << len) throw Invalid();
                limit[len] = code;
                if (len <= 8)
                {
                    for (int h = code - counts[len - 1]; h < code; h++)
                    {
                        int symbol = values[offset[len] + h];
                        prefixes.AsSpan(h << (8 - len), 1 << (8 - len)).Fill((ushort)(symbol << 4 | len));
                    }
                }
                index += counts[len - 1];
            }
        }

        public int Read(ref Bits bits)
        {
            if (bits.TryPeekByte(out int prefix))
            {
                int entry = prefixes[prefix];
                if (entry != 0)
                {
                    bits.Drop(entry & 15);
                    return entry >> 4;
                }
            }
            int code = 0;
            for (int len = 1; len <= 16; len++)
            {
                code = (code << 1) | bits.Read(1);
                if (code < limit[len]) return values[offset[len] + code];
            }
            throw Invalid();
        }
    }

    private ref struct Bits(ReadOnlySpan<byte> source, int start)
    {
        private readonly ReadOnlySpan<byte> bytes = source;
        public int Position = start;
        private int available, buffer;
        public bool TryPeekByte(out int prefix)
        {
            if (available < 8)
            {
                if (Position == bytes.Length || bytes[Position] == 255 &&
                    (Position + 1 == bytes.Length || bytes[Position + 1] != 0))
                {
                    prefix = 0;
                    return false;
                }
                int value = bytes[Position++];
                if (value == 255) Position++;
                buffer = (buffer << 8) | value;
                available += 8;
            }
            prefix = (buffer >> (available - 8)) & 255;
            return true;
        }

        public void Drop(int count) => available -= count;

        public int Read(int count)
        {
            while (available < count)
            {
                if (Position >= bytes.Length) throw Invalid();
                int value = bytes[Position++];
                if (value == 255 && (Position >= bytes.Length || bytes[Position++] != 0)) throw Invalid();
                buffer = (buffer << 8) | value;
                available += 8;
            }
            available -= count;
            return (buffer >> available) & ((1 << count) - 1);
        }
        public int Signed(int size)
        {
            if (size == 0) return 0;
            int n = Read(size);
            return n >= (1 << (size - 1)) ? n : n + 1 - (1 << size);
        }
        public void Restart(int expected)
        {
            available = 0;
            if (Position >= bytes.Length || bytes[Position++] != 255) throw Invalid();
            while (Position < bytes.Length && bytes[Position] == 255) Position++;
            if (Position >= bytes.Length || bytes[Position++] != 0xd0 + (expected & 7)) throw Invalid();
        }
    }

    private bool ReadScan(ReadOnlySpan<byte> header, ReadOnlySpan<byte> data, ref int pos)
    {
        if (header.Length < 6 || components.Length == 0) return false;
        int n = header[0];
        if (n is < 1 or > 4 || n > components.Length || header.Length != n * 2 + 4) return false;
        int first = header[^3], last = header[^2], high = header[^1] >> 4, low = header[^1] & 15;
        if (progressive)
        {
            if (last > 63 || first > last || (first == 0 ? last != 0 : n != 1) ||
                low > 13 || (high != 0 && high != low + 1)) return false;
        }
        else if (first != 0 || last != 63 || high != 0 || low != 0) return false;
        var scan = new Component[n];
        for (int i = 0; i < n; i++)
        {
            int id = header[1+i*2], tables = header[2+i*2];
            var c = Array.Find(components, item => item.Id == id);
            if (c == null || Array.IndexOf(scan, c, 0, i) >= 0 || !arithmetic && ((tables >> 4) > 3 || (tables & 15) > 3))
                return false;
            scan[i] = c;
            c.Predictor = 0;
            c.Scale ??= scales[c.Quantizer];
            if (c.Scale == null) return false;
            c.DcSelector = tables >> 4;
            c.AcSelector = tables & 15;
            c.DcContext = 0;
            if (!arithmetic)
            {
                c.Dc = codes[0, c.DcSelector]; c.Ac = codes[1, c.AcSelector];
                if (first == 0 && high == 0 && c.Dc == null || last > 0 && c.Ac == null) return false;
            }
            for (int k = first; k <= last; k++)
            {
                if (c.Precision[k] != (high == 0 ? -1 : high)) return false;
                c.Precision[k] = low;
            }
            int samples = checked(c.BlocksWide * c.BlocksHigh * 64);
            if (progressive && c.Coefficients.Length == 0) c.Coefficients = new short[samples];
            if (!progressive && c.Samples.Length == 0) c.Samples = new byte[checked(c.BlocksWide*c.BlocksHigh*c.BlockWidth*c.BlockHeight)];
        }
        int columns = n == 1 ? scan[0].Columns : mcuColumns;
        int rows = n == 1 ? scan[0].Rows : mcuRows;
        var bits = new Bits(data, pos);
        var qm = arithmetic ? new ArithmeticScan(data, pos, scan, this) : default;
        int eob = 0, nextRestart = 0, interval = 0;
        Span<short> scratch = stackalloc short[64];
        for (int y = 0; y < rows; y++)
        for (int x = 0; x < columns; x++)
        {
            if (x == 0) token.ThrowIfCancellationRequested();
            if (restart != 0 && interval == restart)
            {
                if (arithmetic) qm.Restart(nextRestart);
                else bits.Restart(nextRestart);
                nextRestart++; interval = 0; eob = 0;
                foreach (var c in scan) { c.Predictor = 0; c.DcContext = 0; }
            }
            foreach (var c in scan)
            {
                int h = n == 1 ? 1 : c.H, v = n == 1 ? 1 : c.V;
                for (int by = 0; by < v; by++)
                for (int bx = 0; bx < h; bx++)
                {
                    int blockX = x*h+bx, blockY = y*v+by;
                    Span<short> block = progressive ? c.Coefficients.AsSpan(64*(blockY*c.BlocksWide+blockX),64) : scratch;
                    if (!progressive) block.Clear();
                    if (arithmetic) qm.ReadBlock(c, block, first, last, high, low);
                    else ReadHuffmanBlock(ref bits, c, block, first, last, high, low, ref eob);
                    if (!progressive) StoreBlock(c, block, blockX, blockY);
                }
            }
            interval++;
        }
        pos = arithmetic ? qm.FindMarker() : bits.Position;
        return true;
    }

    private static void ReadHuffmanBlock(ref Bits bits, Component c, scoped Span<short> block,
        int first, int last, int high, int low, ref int eob)
    {
        if (first == 0)
        {
            if (high == 0)
            {
                int size = c.Dc!.Read(ref bits);
                if (size > 11) throw Invalid();
                c.Predictor += bits.Signed(size);
                block[0] = checked((short)(c.Predictor << low));
            }
            else block[0] |= (short)(bits.Read(1) << low);
        }
        if (last > 0) ReadAc(ref bits, c.Ac!, block, Math.Max(1, first), last, high, low, ref eob);
    }

    private static void ReadAc(ref Bits bits, Huffman table, scoped Span<short> block, int k, int end,
        int high, int low, ref int eob)
    {
        int step = 1 << low;
        if (eob == 0)
        {
            while (k <= end)
            {
                int symbol = table.Read(ref bits), run = symbol >> 4, size = symbol & 15;
                if (size == 0 && run != 15)
                {
                    eob = (1 << run) + bits.Read(run);
                    break;
                }
                if (high == 0)
                {
                    k += run;
                    if (k > end || size > 10) throw Invalid();
                    if (size != 0) block[Zigzag[k]] = checked((short)(bits.Signed(size) << low));
                    k++;
                }
                else
                {
                    if (size > 1) throw Invalid();
                    int value = size == 0 ? 0 : bits.Read(1) != 0 ? step : -step;
                    while (true)
                    {
                        if (k > end) throw Invalid();
                        ref short coefficient = ref block[Zigzag[k++]];
                        if (coefficient != 0) Refine(ref bits, ref coefficient, step);
                        else if (run-- == 0) { coefficient = (short)value; break; }
                    }
                }
            }
        }
        if (eob == 0) return;
        if (high != 0)
            for (; k <= end; k++)
                if (block[Zigzag[k]] != 0) Refine(ref bits, ref block[Zigzag[k]], step);
        eob--;
    }

    private static void Refine(ref Bits bits, scoped ref short coefficient, int step)
    {
        if (bits.Read(1) != 0 && (Math.Abs((int)coefficient) & step) == 0)
            coefficient = checked((short)(coefficient + (coefficient > 0 ? step : -step)));
    }
}

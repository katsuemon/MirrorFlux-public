using System.IO;
using System.Windows.Media.Imaging;
using static Iris.Imaging.RetroImage;

namespace Iris.Imaging;

// Yanagisawa PIC2 (.P2): one or more image blocks stored as P2SF (run lengths), P2SS (arithmetic coding)
// or raw P2BM / P2BI, composed onto one canvas. Both compressed kinds trace color outlines ("chains") downward.
internal static class Pic2Reader
{
    private const int HeaderSize = 124, BlockHeaderSize = 26;
    private const int Margin = 4; // chains and neighbor counters may reach two dots past either edge

    public static bool IsPic2(ReadOnlySpan<byte> data) => data.StartsWith("P2DT"u8);

    public static BitmapSource Decode(byte[] data, CancellationToken token = default)
    {
        if (!IsPic2(data)) throw new NotSupportedException("PIC2形式ではありません。");
        if (data.Length < HeaderSize) throw Truncated();
        int depth = ReadBE16(data, 110), width = ReadBE16(data, 116), height = ReadBE16(data, 118);
        if (depth is < 3 or > 24 || depth % 3 != 0) throw new NotSupportedException($"{depth}ビットのPIC2には対応していません。");

        var blocks = new List<Block>();
        long offset = ReadBE32(data, 106);
        if (offset < HeaderSize) throw new InvalidDataException("PIC2のヘッダーが不正です。");
        while (offset + 8 <= data.Length && data[offset] != 0)
        {
            int p = (int)offset;
            long size = ReadBE32(data, p + 4);
            if (size < BlockHeaderSize) throw new InvalidDataException("PIC2のブロックが不正です。");
            string id = System.Text.Encoding.ASCII.GetString(data, p, 4);
            if (id is "P2SS" or "P2SF" or "P2BM" or "P2BI")
            {
                if (p + BlockHeaderSize > data.Length) throw Truncated();
                long? skipped = (ReadBE16(data, p + 8) & 1) != 0 ? ReadBE32(data, p + 18) : null;
                var block = new Block(id, p + BlockHeaderSize, ReadBE16(data, p + 10), ReadBE16(data, p + 12),
                    ReadBE16(data, p + 14), ReadBE16(data, p + 16), skipped);
                CheckSize(block.Width, block.Height);
                blocks.Add(block);
                width = Math.Max(width, block.X + block.Width);
                height = Math.Max(height, block.Y + block.Height);
            }
            offset += size;
        }
        if (blocks.Count == 0) throw new InvalidDataException("PIC2に表示できる画像がありません。");
        CheckSize(width, height);

        int bits = depth / 3, mask = (1 << bits) - 1;
        var canvas = new int[width * height];
        foreach (var block in blocks)
        {
            LineDecoder lines = block.Id switch
            {
                "P2SF" => new FastLines(data, block, depth),
                "P2SS" => new ArithmeticLines(data, block, depth),
                _ => new RawLines(data, block, depth),
            };
            for (int y = 0; y < block.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                var line = lines.Next();
                int row = (block.Y + y) * width + block.X;
                for (int x = 0; x < block.Width; x++)
                {
                    int color = line[x];
                    if (color == block.Skipped) continue;
                    canvas[row + x] = Widen(color >> bits * 2 & mask, bits) << 16 | Widen(color >> bits & mask, bits) << 8 | Widen(color & mask, bits);
                }
            }
        }
        return Create(width, height, (x, y) => canvas[y * width + x]);
    }

    private static uint ReadBE32(byte[] data, int offset) => (uint)ReadBE16(data, offset) << 16 | (uint)ReadBE16(data, offset + 2);

    private static int Widen(int value, int bits)
    {
        int result = 0;
        for (int shift = 8 - bits; shift > -bits; shift -= bits) result |= shift >= 0 ? value << shift : value >> -shift;
        return result;
    }

    // Colors are kept as R:G:B with equal widths; the file stores some of them as G:R:B.
    private static int SwapRedGreen(int color, int bits)
    {
        int mask = (1 << bits) - 1;
        return (color >> bits & mask) << bits * 2 | (color >> bits * 2 & mask) << bits | color & mask;
    }

    private sealed record Block(string Id, int DataStart, int Width, int Height, int X, int Y, long? Skipped);

    private sealed class BitReader(byte[] data, int position)
    {
        private int _current, _left;

        public int Bit()
        {
            if (_left == 0)
            {
                // Arithmetic decoding looks a few bits ahead of the last symbol.
                if (position >= data.Length + 4) throw Truncated();
                _current = position < data.Length ? data[position] : 0;
                position++;
                _left = 8;
            }
            return _current >> --_left & 1;
        }

        public int Bits(int count)
        {
            int value = 0;
            while (count-- > 0) value = value << 1 | Bit();
            return value;
        }
    }

    private abstract class LineDecoder
    {
        public abstract ReadOnlySpan<int> Next();
    }

    private sealed class RawLines(byte[] data, Block block, int depth) : LineDecoder
    {
        private int _position = block.DataStart;

        public override ReadOnlySpan<int> Next()
        {
            int size = (depth + 7) / 8;
            if (_position + (long)block.Width * size > data.Length) throw Truncated();
            var line = new int[block.Width];
            for (int x = 0; x < line.Length; x++, _position += size)
                line[x] = size switch
                {
                    1 => data[_position],
                    2 => Word(block.Id == "P2BM" ? ReadBE16(data, _position) : ReadLE16(data, _position)),
                    _ => data[_position] << 16 | data[_position + 1] << 8 | data[_position + 2],
                };
            return line;
        }

        private int Word(int value) => depth == 15 ? SwapRedGreen(value >> 1, 5) : value;
    }

    private abstract class ChainLines(Block block) : LineDecoder
    {
        protected readonly int Width = block.Width, Height = block.Height;
        protected int[] Previous = new int[block.Width + Margin * 2], Now = new int[block.Width + Margin * 2], Below = new int[block.Width + Margin * 2];
        // 0: no chain, otherwise how the chain arrived at this dot
        protected int[] Chain = new int[block.Width + Margin * 2], ChainBelow = new int[block.Width + Margin * 2];
        protected int Y;

        public sealed override ReadOnlySpan<int> Next()
        {
            Array.Clear(ChainBelow);
            ReadLine(Y == 0 ? 0 : Previous[Margin + Width - 1]);
            (Previous, Now, Below) = (Now, Below, Previous);
            (Chain, ChainBelow) = (ChainBelow, Chain);
            Y++;
            return Previous.AsSpan(Margin, Width);
        }

        protected abstract void ReadLine(int color);

        protected void Continue(int i, int color, int origin)
        {
            Below[i] = color;
            ChainBelow[i] = origin;
        }
    }

    private sealed class FastLines(byte[] data, Block block, int depth) : ChainLines(block)
    {
        private const int CacheSize = 64, Marker = 1023;
        private readonly BitReader _bits = new(data, block.DataStart);
        private readonly int[] _cache = new int[256 * CacheSize], _head = new int[256];
        private int _run, _chainsOnly;

        protected override void ReadLine(int color)
        {
            if (Y == 0) ReadRun();
            for (int i = Margin; i < Margin + Width; i++)
            {
                if (Chain[i] != 0)
                {
                    color = Now[i];
                    ReadChain(i, color);
                    if (_chainsOnly > 0 && --_chainsOnly == 0) ReadRun();
                }
                else if (_chainsOnly == 0 && --_run < 0)
                {
                    Now[i] = color = ReadColor(color);
                    ReadChain(i, color);
                    ReadRun();
                }
                else Now[i] = color;
            }
        }

        // The marker length means that no new color starts before that many chain dots have passed.
        private void ReadRun()
        {
            int count = 0;
            while (_bits.Bit() == 1)
                if (++count > 30) throw new InvalidDataException("PIC2の圧縮データが不正です。");
            _run = _bits.Bits(count) + (1 << count) - 1;
            if (_run == Marker) _chainsOnly = Marker;
            else if (_run > Marker) _run--;
        }

        private void ReadChain(int i, int color)
        {
            if (_bits.Bit() == 0) return;
            if (_bits.Bit() == 1) { Continue(i, color, 1); return; }
            int side = _bits.Bit() == 1 ? -1 : 1;
            Continue(i + side * (_bits.Bit() == 1 ? 1 : 2), color, 1);
        }

        private int ReadColor(int left)
        {
            int key = SwapRedGreen(left, depth / 3);
            key = depth >= 8 ? key >> depth - 8 : key << 8 - depth;
            if (_bits.Bit() == 1) return _cache[key * CacheSize + (_head[key] + _bits.Bits(6) & CacheSize - 1)];
            _head[key] = _head[key] - 1 & CacheSize - 1;
            return _cache[key * CacheSize + _head[key]] = SwapRedGreen(_bits.Bits(depth), depth / 3);
        }
    }

    private sealed class ArithmeticLines : ChainLines
    {
        private const int Contexts = 128, CacheSize = 32;
        private const int CacheState = 15, CacheIndex = 17, Green = 32, Red = 48, Blue = 64, ChainState = 80;
        private readonly BitReader _bits;
        private readonly int _colorBits, _max;
        private readonly int[] _split = new int[Contexts * 128];
        private readonly int[] _cache = new int[512 * CacheSize], _head = new int[512];
        // How many new colors started close to each dot; selects the probability of another one.
        private int[] _near = new int[0], _nearBelow = new int[0], _nearBelow2 = new int[0];
        private int _range = 0xFFFF, _code;
        private bool _missed = true;

        public ArithmeticLines(byte[] data, Block block, int depth) : base(block)
        {
            _colorBits = depth / 3;
            _max = (1 << _colorBits) - 1;
            for (int i = 0; i < _split.Length; i++)
                _split[i] = Math.Max(1, (i / Contexts + 128) * ReadBE16(data, block.DataStart + i % Contexts * 2) / 256);
            _bits = new BitReader(data, block.DataStart + Contexts * 2);
            _code = _bits.Bits(16);
            _near = new int[Now.Length];
            _nearBelow = new int[Now.Length];
            _nearBelow2 = new int[Now.Length];
        }

        protected override void ReadLine(int color)
        {
            Now[Margin - 1] = color;
            Array.Clear(_nearBelow2);
            for (int i = Margin; i < Margin + Width; i++)
            {
                if (Chain[i] != 0) color = Now[i];
                else if (Decode(_near[i]))
                {
                    _near[i + 1]++;
                    _near[i + 2]++;
                    for (int k = i - 1; k <= i + 1; k++) { _nearBelow[k]++; _nearBelow2[k]++; }
                    Now[i] = color = ReadColor(i);
                }
                else
                {
                    Now[i] = color;
                    continue;
                }
                if (Y < Height - 1) ReadChain(i, color);
            }
            (_near, _nearBelow, _nearBelow2) = (_nearBelow, _nearBelow2, _near);
        }

        private bool Decode(int context)
        {
            int split = _split[(_range >> 8 & 127) * Contexts + context];
            bool one = _code >= split;
            if (one) { _code -= split; _range -= split; }
            else _range = split;
            if (_range <= 0) throw new InvalidDataException("PIC2の圧縮データが不正です。");
            while ((_range & 0x8000) == 0)
            {
                _code = _code << 1 | _bits.Bit();
                _range <<= 1;
            }
            return one;
        }

        private int DecodeNumber(int context)
        {
            int size = 0;
            while (size < 8 && !Decode(context + size)) size++;
            int value = (1 << size) - 1;
            if (size < 8)
                for (int bit = 0; bit < size; bit++)
                    if (Decode(context + 8 + bit)) value += 1 << bit;
            return value;
        }

        private void ReadChain(int i, int color)
        {
            int context = ChainState + 6 * Chain[i];
            if (Decode(context)) return;
            if (Decode(context + 1)) Continue(i, color, 1);
            else if (Decode(context + 2)) Continue(i - 1, color, 2);
            else if (Decode(context + 3)) Continue(i + 1, color, 3);
            else if (Decode(context + 4)) Continue(i - 2, color, 4);
            else Continue(i + 2, color, 5);
        }

        private int ReadColor(int i)
        {
            int above = Previous[i], left = Now[i - 1];
            int High(int shift)
            {
                int value = above >> shift & _max;
                return _colorBits >= 3 ? value >> _colorBits - 3 : value << 3 - _colorBits;
            }
            int key = High(_colorBits * 2) << 6 | High(_colorBits) << 3 | High(0);
            if (_colorBits == 5) key = SwapRedGreen(key, 3);

            int head = _head[key];
            int Slot(int index) => key * CacheSize + (index & CacheSize - 1);
            bool miss = Decode(CacheState + (_missed ? 1 : 0));
            _missed = miss;
            if (!miss)
            {
                int n = DecodeNumber(CacheIndex);
                int found = Slot(head + n), middle = Slot(head + n / 2), first = Slot(head);
                int color = _cache[found];
                _cache[found] = _cache[middle];
                _cache[middle] = _cache[first];
                return _cache[first] = color;
            }

            int Average(int shift) => (above >> shift & _max) + (left >> shift & _max) >> 1;
            int expected = Average(_colorBits);
            int green = DecodeNear(Green, expected);
            int red = DecodeNear(Red, Math.Clamp(Average(_colorBits * 2) + green - expected, 0, _max));
            int blue = DecodeNear(Blue, Math.Clamp(Average(0) + green - expected, 0, _max));
            _head[key] = head - 1 & CacheSize - 1;
            return _cache[Slot(head - 1)] = red << _colorBits * 2 | green << _colorBits | blue;
        }

        // Numbers alternate below and above the expected level until one side runs out.
        private int DecodeNear(int context, int expected)
        {
            int n = DecodeNumber(context);
            int value = expected > _max >> 1
                ? n > (_max - expected) * 2 ? _max - n : (n & 1) != 0 ? n / 2 + expected + 1 : expected - n / 2
                : n > expected * 2 ? n : (n & 1) != 0 ? n / 2 + expected + 1 : expected - n / 2;
            if (value < 0 || value > _max) throw new InvalidDataException("PIC2の圧縮データが不正です。");
            return value;
        }
    }
}

using System.IO;
using System.Windows.Media.Imaging;
using static Iris.Imaging.RetroImage;

namespace Iris.Imaging;

internal static class X68kPicReader
{
    public static bool IsPic(ReadOnlySpan<byte> data) => data.Length >= 14 && data.StartsWith("PIC"u8);

    public static BitmapSource Decode(byte[] data, CancellationToken token = default)
    {
        if (!IsPic(data)) throw new NotSupportedException("このPIC形式には対応していません。対応しているのはX68000のPIC（柳沢氏）です。");
        int commentEnd = SkipPast(data, 3, 0x1A) - 1;
        var header = ReadExtendedHeader(data.AsSpan(3, commentEnd - 3));
        int p = SkipPast(data, commentEnd + 1, 0x00);
        int platform = ReadBE16(data, p);
        int depth = ReadBE16(data, p + 2);
        int width = ReadBE16(data, p + 4);
        int height = ReadBE16(data, p + 6);
        p += 8;
        if (platform == 0x1F) p += 6;
        else if (platform != 0) throw new NotSupportedException("X68000以外の機種のPICには対応していません。");
        if (depth is not (4 or 8 or 15 or 16)) throw new NotSupportedException($"{depth}ビットのPICには対応していません。");
        CheckSize(width, height);
        bool square = ImageDecoder.SquarePixelPic;
        double scaleX = square ? 1 : header.ScaleX * header.DotAspect(depth), scaleY = square ? 1 : header.ScaleY;

        int[]? palette = null;
        if (depth <= 8)
        {
            palette = new int[1 << depth];
            for (int i = 0; i < palette.Length; i++) palette[i] = X68kColor(ReadBE16(data, p + i * 2));
            p += palette.Length * 2;
        }

        var bits = new MsbBitReader(data, p);
        var cache = new ColorCache();
        int total = width * height;
        var pixels = new int[total];
        Array.Fill(pixels, -1);
        int pos = -1, color = 0;

        int ReadLength()
        {
            for (int count = 1; count <= 20; count++)
                if (bits.ReadBit() == 0) return bits.ReadBits(count) + (1 << count) - 1;
            throw new InvalidDataException("PICの圧縮データが不正です。");
        }

        while (true)
        {
            token.ThrowIfCancellationRequested();
            int run = ReadLength();
            bool done = false;
            for (int i = 1; i < run; i++)
            {
                pos++;
                if (pixels[pos] < 0) pixels[pos] = color;
                else color = pixels[pos];
                if (pos == total - 1) { done = true; break; }
            }
            if (done) break;

            if (palette is not null) color = palette[bits.ReadBits(depth)];
            else if (bits.ReadBit() == 0)
            {
                int word = bits.ReadBits(depth);
                if (depth == 15) word <<= 1;
                color = X68kColor(word);
                cache.Add(color);
            }
            else color = cache.Get(bits.ReadBits(7));

            pixels[++pos] = color;
            if (pos == total - 1) break;
            if (bits.ReadBit() == 1) Chain(bits, pixels, pos, width, color);
        }

        return Create(width, height, (x, y) => Math.Max(0, pixels[y * width + x]), scaleX, scaleY);
    }

    internal readonly record struct ExtendedHeader(double ScaleX, double ScaleY, bool WideScreen, bool LowFrequency)
    {
        public double DotAspect(int depth) => WideScreen || depth == 4 ? 0.96 : LowFrequency ? 1.28 : 1.44;
    }

    internal static ExtendedHeader ReadExtendedHeader(ReadOnlySpan<byte> comment)
    {
        var header = new ExtendedHeader(1, 1, false, false);
        if (!comment.StartsWith("/MM/"u8)) return header;
        var rest = comment[4..];
        while (!rest.IsEmpty && rest[0] != (byte)':')
        {
            int end = rest.IndexOfAny((byte)'/', (byte)':');
            var flag = end < 0 ? rest : rest[..end];
            if (flag.SequenceEqual("MK"u8)) header = header with { ScaleX = header.ScaleX * 2, ScaleY = header.ScaleY * 2 };
            else if (flag.SequenceEqual("MY"u8)) header = header with { ScaleY = header.ScaleY * 2 };
            else if (flag.SequenceEqual("MHY"u8)) header = header with { ScaleY = header.ScaleY * 512 / 424 };
            else if (flag.SequenceEqual("XSS"u8)) header = header with { WideScreen = true };
            else if (flag.SequenceEqual("XSN"u8)) header = header with { WideScreen = false };
            else if (flag.SequenceEqual("XFL"u8)) header = header with { LowFrequency = true };
            else if (flag.SequenceEqual("XFH"u8)) header = header with { LowFrequency = false };
            if (end < 0 || rest[end] == (byte)':') break;
            rest = rest[(end + 1)..];
        }
        return header;
    }

    private static void Chain(MsbBitReader bits, int[] pixels, int pos, int width, int color)
    {
        while (true)
        {
            switch (bits.ReadBits(2))
            {
                case 0:
                    if (bits.ReadBit() == 0) return;
                    pos += bits.ReadBit() == 1 ? 2 : -2;
                    break;
                case 1: pos--; break;
                case 3: pos++; break;
            }
            pos += width;
            if (pos < 0 || pos >= pixels.Length) throw new InvalidDataException("PICの圧縮データが不正です。");
            pixels[pos] = color;
        }
    }

    private static int X68kColor(int word)
    {
        int intensity = word & 1;
        int Channel(int value) => value << 3 | intensity << 2 | value >> 3;
        return Channel(word >> 6 & 31) << 16 | Channel(word >> 11 & 31) << 8 | Channel(word >> 1 & 31);
    }

    private sealed class ColorCache
    {
        private readonly int[] _values = new int[128];
        private readonly int[] _next = new int[128];
        private readonly int[] _previous = new int[128];
        private int _head;

        public ColorCache()
        {
            for (int i = 0; i < 128; i++)
            {
                _next[i] = (i + 127) & 127;
                _previous[i] = (i + 1) & 127;
            }
        }

        public void Add(int value)
        {
            _head = _previous[_head];
            _values[_head] = value;
        }

        public int Get(int key)
        {
            if (key != _head)
            {
                _next[_previous[key]] = _next[key];
                _previous[_next[key]] = _previous[key];
                int last = _previous[_head];
                _next[last] = key;
                _previous[key] = last;
                _next[key] = _head;
                _previous[_head] = key;
                _head = key;
            }
            return _values[key];
        }
    }
}

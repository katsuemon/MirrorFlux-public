using System.IO;
using System.Windows.Media.Imaging;
using static Iris.Imaging.RetroImage;

namespace Iris.Imaging;

// PC-98 XLD4 (.Q4): 640x400, 16 colors. Each chunk is an LZW stream that unpacks to run-length commands.
internal static class Q4Reader
{
    private const int Width = 640, Height = 400, ChunkHeader = 6;

    public static bool IsQ4(ReadOnlySpan<byte> data) => data.Length >= 22 && data[11..].StartsWith("MAJYO"u8);

    public static BitmapSource Decode(byte[] data, CancellationToken token = default)
    {
        if (!IsQ4(data)) throw new NotSupportedException("Q4形式（XLD4）ではありません。");
        var runs = new RunReader();
        int next = 16;
        LoadChunk(data, ref next, runs);
        var palette = new int[16];
        for (int i = 0; i < palette.Length; i++)
        {
            int rgb = 0;
            for (int c = 0; c < 3; c++)
            {
                runs.Read();
                int level = runs.Read();
                if (level < 0) throw Truncated();
                rgb = rgb << 8 | level * 0x11;
            }
            palette[i & 8 | (i & 1) << 2 | i >> 1 & 3] = rgb;
        }

        var pixels = new byte[Width * Height];
        for (int i = 0; i < pixels.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count = LoadChunk(data, ref next, runs) * 2;
            if (count == 0) throw new InvalidDataException("Q4の圧縮データが不正です。");
            // Color 0 at the end of a chunk may be left out.
            for (int end = Math.Min(pixels.Length, i + count); i < end; i++) pixels[i] = (byte)Math.Max(0, runs.Read());
        }
        return Create(Width, Height, (x, y) => palette[pixels[y * Width + x]]);
    }

    private static int LoadChunk(byte[] data, ref int offset, RunReader runs)
    {
        int length = ReadLE16(data, offset), words = ReadLE16(data, offset + 4);
        int start = offset + ChunkHeader;
        if (start + length > data.Length) throw Truncated();
        runs.Load(Unpack(data.AsSpan(start, length).ToArray()));
        offset = start + length;
        return words;
    }

    private static List<byte> Unpack(byte[] packed)
    {
        const int FirstEntry = 17, MaxEntries = 16384, MaxLength = 65536;
        var bits = new MsbBitReader(packed, 0);
        var output = new List<byte>();
        var starts = new int[MaxEntries + 1];
        int codeBits = 3, left = packed.Length * 8;
        for (int entry = FirstEntry; entry < MaxEntries; entry++)
        {
            // Code 0 ends the stream, but a chunk may also simply run out of bits.
            int code = 1;
            while (code == 1)
            {
                if ((left -= codeBits) < 0) return output;
                code = bits.ReadBits(codeBits);
                if (code == 1 && ++codeBits > 15) throw new InvalidDataException("Q4の圧縮データが不正です。");
            }
            if (code == 0) return output;
            code -= 2;
            if (code >= entry) throw new InvalidDataException("Q4の圧縮データが不正です。");
            starts[entry] = output.Count;
            if (code < FirstEntry) output.Add((byte)code);
            // An entry is the string written for it plus the first value of the string after it.
            else for (int p = starts[code], last = starts[code + 1]; p <= last; p++) output.Add(output[p]);
            if (output.Count > MaxLength) break;
        }
        throw new InvalidDataException("Q4の圧縮データが不正です。");
    }

    private sealed class RunReader
    {
        private List<byte> _data = [];
        private int _position, _remaining, _value, _repeatValue;

        public void Load(List<byte> data)
        {
            _data = data;
            _position = 0;
            _repeatValue = 0;
        }

        private int Next() => _position < _data.Count ? _data[_position++] : -1;

        public int Read()
        {
            while (_remaining == 0)
            {
                int value = Next();
                if (value < 0) return -1;
                if (value < 16) return value;
                int high = Next();
                if (high == 0)
                {
                    _repeatValue = Next();
                    if (_repeatValue is < 0 or > 15) return -1;
                    high = Next();
                }
                int low = Next();
                if (high < 0 || low < 0) return -1;
                _remaining = high * 17 + low;
                _value = _repeatValue;
            }
            _remaining--;
            return _value;
        }
    }
}

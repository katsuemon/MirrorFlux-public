using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static class GifReader
{
    private readonly record struct Control(int Disposal, int Transparent, int Delay)
    {
        public static Control Default => new(0, -1, 100);
    }

    public static (List<BitmapSource> Frames, int[] Delays) ReadAfterSignature(Stream input, CancellationToken token, ImageFrameSelection selection)
    {
        bool encodedFirst = selection == ImageFrameSelection.FirstStored;
        bool firstOnly = selection != ImageFrameSelection.All;
        using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
        int width = reader.ReadUInt16(), height = reader.ReadUInt16();
        if (width == 0 || height == 0) throw new InvalidDataException("GIFの画像サイズが不正です。");
        int packed = reader.ReadByte(), background = reader.ReadByte();
        reader.ReadByte();
        var global = Palette(reader, packed);
        int backgroundColor = background < global.Length ? global[background] : 0;
        int[]? canvas = null;
        var frames = new List<BitmapSource>();
        var delays = new List<int>();
        var control = Control.Default;
        var blocks = new Blocks(reader, token);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int marker = reader.ReadByte();
            if (marker == 0x3b) break;
            if (marker == 0x21)
            {
                int label = reader.ReadByte();
                if (label == 0xf9)
                {
                    if (reader.ReadByte() != 4) throw new InvalidDataException("GIFの制御ブロックが不正です。");
                    int flags = reader.ReadByte(), duration = reader.ReadUInt16(), index = reader.ReadByte();
                    if (reader.ReadByte() != 0) throw new InvalidDataException("GIFの制御ブロック終端が不正です。");
                    control = new((flags >> 2) & 7, (flags & 1) != 0 ? index : -1, duration == 0 ? 100 : Math.Max(20, duration * 10));
                }
                else
                {
                    blocks.Skip();
                    if (label == 1) control = Control.Default;
                }
                continue;
            }
            if (marker != 0x2c) throw new InvalidDataException("GIFのフレームが不正です。");
            int left = reader.ReadUInt16(), top = reader.ReadUInt16();
            int w = reader.ReadUInt16(), h = reader.ReadUInt16(), flags2 = reader.ReadByte();
            if (w == 0 || h == 0) throw new InvalidDataException("GIFのフレームサイズが不正です。");
            var palette = (flags2 & 128) != 0 ? Palette(reader, flags2) : global;
            if (palette.Length == 0) throw new InvalidDataException("GIFのカラーテーブルがありません。");
            var indices = DecodeIndices(reader.ReadByte(), blocks, checked(w * h));
            if (encodedFirst)
            {
                width = w; height = h; left = top = 0;
                if ((uint)control.Transparent < (uint)palette.Length)
                {
                    palette[control.Transparent] &= 0x00ffffff;
                    control = control with { Transparent = -1 };
                }
            }
            canvas ??= new int[checked(width * height)];
            if (frames.Count == 0 && control.Transparent < 0) Array.Fill(canvas, backgroundColor);
            int[] displayed = control.Disposal == 3 && !firstOnly ? (int[])canvas.Clone() : canvas;
            int source = 0;
            void DrawRows(int start, int step)
            {
                for (int y = start; y < h; y += step, source += w)
                {
                    token.ThrowIfCancellationRequested();
                    if (y + top >= height || left >= width) continue;
                    int destination = (top + y) * width + left;
                    for (int x = 0; x < Math.Min(w, width - left); x++)
                    {
                        int index = indices[source + x];
                        if (index == control.Transparent) continue;
                        if (index >= palette.Length) throw new InvalidDataException("GIFの色番号が不正です。");
                        displayed[destination + x] = palette[index];
                    }
                }
            }
            if ((flags2 & 64) == 0) DrawRows(0, 1);
            else { DrawRows(0, 8); DrawRows(4, 8); DrawRows(2, 4); DrawRows(1, 2); }
            var format = encodedFirst ? PixelFormats.Bgra32 : PixelFormats.Pbgra32;
            var frame = BitmapSource.Create(width, height, 96, 96, format, null, displayed, checked(width * 4));
            frame.Freeze();
            frames.Add(frame);
            delays.Add(control.Delay);
            if (firstOnly) break;
            if (control.Disposal == 2 && left < width)
            {
                for (int y = top; y < Math.Min(height, top + h); y++)
                    Array.Fill(canvas, control.Transparent < 0 ? backgroundColor : 0, y * width + left, Math.Min(w, width - left));
            }
            control = Control.Default;
        }
        if (frames.Count == 0) throw new InvalidDataException("GIFに画像が含まれていません。");
        return (frames, delays.ToArray());
    }

    private static int[] Palette(BinaryReader reader, int packed)
    {
        if ((packed & 128) == 0) return [];
        var palette = new int[2 << (packed & 7)];
        for (int i = 0; i < palette.Length; i++)
            palette[i] = unchecked((int)0xff000000) | reader.ReadByte() << 16 | reader.ReadByte() << 8 | reader.ReadByte();
        return palette;
    }

    private sealed class Blocks(BinaryReader reader, CancellationToken token)
    {
        private readonly byte[] data = new byte[255];
        private int index, size;
        public int Next()
        {
            if (index == size)
            {
                token.ThrowIfCancellationRequested();
                size = reader.ReadByte();
                index = 0;
                if (size == 0) return -1;
                reader.BaseStream.ReadExactly(data.AsSpan(0, size));
            }
            return data[index++];
        }

        public void Skip()
        {
            index = size;
            while (Next() >= 0) index = size;
        }
    }

    private static byte[] DecodeIndices(int minimum, Blocks blocks, int count)
    {
        if (minimum is < 2 or > 8) throw new InvalidDataException("GIFのLZWコード長が不正です。");
        int clear = 1 << minimum, end = clear + 1;
        int next = end + 1, width = minimum + 1, bits = 0, reservoir = 0, previous = -1;
        var prefix = new ushort[4096];
        var suffix = new byte[4096];
        var stack = new byte[4097];
        var output = new byte[count];
        int written = 0;
        byte first = 0;
        while (true)
        {
            while (bits < width)
            {
                int value = blocks.Next();
                if (value < 0)
                {
                    if (written == count) return output;
                    throw new InvalidDataException("GIFの画素データが途中で終了しました。");
                }
                reservoir |= value << bits;
                bits += 8;
            }
            int code = reservoir & ((1 << width) - 1);
            reservoir >>= width;
            bits -= width;
            if (code == clear) { next = end + 1; width = minimum + 1; previous = -1; continue; }
            if (code == end)
            {
                if (written != count) throw new InvalidDataException("GIFの画素数が一致しません。");
                blocks.Skip();
                return output;
            }
            int entry = code, length = 0;
            if (code > next || (previous < 0 && code >= clear)) throw new InvalidDataException("GIFのLZWコードが不正です。");
            if (code == next) { stack[length++] = first; entry = previous; }
            while (entry >= clear)
            {
                stack[length++] = suffix[entry];
                entry = prefix[entry];
            }
            first = (byte)entry;
            stack[length++] = first;
            if (length > count - written) throw new InvalidDataException("GIFの画素数が上限を超えました。");
            while (length > 0) output[written++] = stack[--length];
            if (previous >= 0 && next < 4096)
            {
                prefix[next] = (ushort)previous;
                suffix[next++] = first;
                if (next == 1 << width && width < 12) width++;
            }
            previous = code;
        }
    }
}

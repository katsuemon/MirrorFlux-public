using LayerRendering;
using System.IO;
using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal sealed class PictReader(ReadOnlyMemory<byte> file)
{
    private int offset;
    private uint foreground = 0xff000000u, background = 0xffffffffu;

    public static BitmapSource? TryDecode(ReadOnlyMemory<byte> data)
    {
        if (HasVersion(data.Span)) return new PictReader(data).Read();
        if (data.Length >= 524 && HasVersion(data.Span[512..])) return new PictReader(data[512..]).Read();
        return null;
    }

    private static bool HasVersion(ReadOnlySpan<byte> data) =>
        data.Length >= 12 && (ReadUInt16BigEndian(data[10..]) == 0x1101 ||
        data.Length >= 14 && ReadUInt32BigEndian(data[10..]) == 0x001102ff) &&
        ReadInt16BigEndian(data[6..]) > ReadInt16BigEndian(data[2..]) &&
        ReadInt16BigEndian(data[8..]) > ReadInt16BigEndian(data[4..]);

    private ReadOnlyMemory<byte> TakeMemory(int count)
    {
        if (count < 0 || count > file.Length - offset) throw new EndOfStreamException();
        var result = file.Slice(offset, count);
        offset += count;
        return result;
    }

    private ReadOnlySpan<byte> Take(int count) => TakeMemory(count).Span;
    private int Word() => ReadUInt16BigEndian(Take(2));
    private int Long() => ReadInt32BigEndian(Take(4));
    private void SkipRecord() => Take(Word() - 2);

    private BitmapSource? Read()
    {
        bool wide = file.Span[10] == 0;
        offset = wide ? 14 : 12;
        while (offset < file.Length)
        {
            if (wide && (offset & 1) != 0) Take(1);
            int code = wide ? Word() : Take(1)[0];
            switch (code)
            {
                case 0x90 or 0x91 or 0x98 or 0x99 or 0x9a or 0x9b: return ReadRaster(code);
                case 0x8200:
                    var photo = DecodeQuickTime(TakeMemory(Long()));
                    if (photo != null) return photo;
                    break;
                case 0x12 or 0x13 or 0x14:
                    if (!SkipPattern()) return null;
                    break;
                case 0x1a: foreground = ReadColor(Take(6)); break;
                case 0x1b: background = ReadColor(Take(6)); break;
                case 0xff: return null;
                case 1 or >= 0x70 and <= 0x77 or >= 0x80 and <= 0x87: SkipRecord(); break;
                case >= 0x28 and <= 0x2b:
                    Take(code switch { 0x28 => 4, 0x2b => 2, _ => 1 });
                    Take(Take(1)[0]);
                    break;
                case 0xa1: Take(2); Take(Word()); break;
                case >= 0x24 and <= 0x27 or >= 0x2c and <= 0x2f or >= 0x92 and <= 0x97 or
                    >= 0x9c and <= 0x9f or >= 0xa2 and <= 0xaf: Take(Word()); break;
                case >= 0xd0 and <= 0xfe or >= 0x8100: Take(Long()); break;
                default:
                    int length = code switch
                    {
                        0 or 0x1c or 0x1e or >= 0x38 and <= 0x3f or >= 0x48 and <= 0x4f or
                            >= 0x58 and <= 0x5f or >= 0x78 and <= 0x7f or >= 0x88 and <= 0x8f or
                            >= 0xb0 and <= 0xcf or >= 0x8000 and <= 0x80ff => 0,
                        4 => 1,
                        3 or 5 or 8 or 0xd or 0x15 or 0x16 or 0x23 or 0xa0 => 2,
                        6 or 7 or 0xb or 0xc or 0xe or 0xf or 0x21 or >= 0x68 and <= 0x6f => 4,
                        0x1d or 0x1f or 0x22 => 6,
                        2 or 9 or 0xa or 0x10 or 0x20 or >= 0x30 and <= 0x37 or
                            >= 0x40 and <= 0x47 or >= 0x50 and <= 0x57 => 8,
                        >= 0x60 and <= 0x67 => 12,
                        >= 0x100 and <= 0x7fff => (code >> 8) * 2,
                        _ => -1
                    };
                    if (length < 0) return null;
                    Take(length);
                    break;
            }
        }
        return null;
    }

    private bool SkipPattern()
    {
        int kind = Word();
        Take(8);
        if (kind == 0) return true;
        if (kind == 2) { Take(6); return true; }
        if (kind != 1) return false;
        int flags = Word(), stride = flags & 0x3fff;
        var bounds = Take(8);
        int rows = ReadInt16BigEndian(bounds[4..]) - ReadInt16BigEndian(bounds);
        if ((flags & 0x8000) == 0 || rows < 0) return false;
        var map = Take(36);
        int pack = ReadUInt16BigEndian(map[2..]), depth = ReadUInt16BigEndian(map[18..]);
        if (depth is not (1 or 2 or 4 or 8) || pack is not (0 or 1)) return false;
        Take(6);
        Take(8 * (Word() + 1));
        if (stride < 8 || pack == 1) Take(checked(rows * stride));
        else for (int y = 0; y < rows; y++) Take(stride > 250 ? Word() : Take(1)[0]);
        return true;
    }

    private static uint ReadColor(ReadOnlySpan<byte> rgb) =>
        0xff000000u | (uint)(rgb[0] << 16 | rgb[2] << 8 | rgb[4]);

    private BitmapSource? ReadRaster(int code)
    {
        bool direct = code is 0x9a or 0x9b;
        if (direct) Take(4);
        int flags = Word(), stride = flags & 0x3fff;
        var bounds = Take(8);
        int width = ReadInt16BigEndian(bounds[6..]) - ReadInt16BigEndian(bounds[2..]);
        int height = ReadInt16BigEndian(bounds[4..]) - ReadInt16BigEndian(bounds);
        if (width <= 0 || height <= 0 || (long)width * height > Array.MaxLength / 4) return null;
        int depth = 1, components = 1, pack = 0;
        uint[] palette = [background, foreground];
        if ((flags & 0x8000) != 0)
        {
            var map = Take(36);
            pack = ReadUInt16BigEndian(map[2..]);
            depth = ReadUInt16BigEndian(map[18..]);
            components = ReadUInt16BigEndian(map[20..]);
            if (direct ? !(depth == 16 && components == 3 || depth == 32 && components is 3 or 4)
                       : depth is not (1 or 2 or 4 or 8)) return null;
            if (!direct)
            {
                Take(4);
                int tableFlags = Word(), count = Word() + 1;
                if (count > 256) return null;
                palette = new uint[256];
                for (int i = 0; i < count; i++)
                {
                    int index = Word();
                    if ((tableFlags & 0x8000) != 0) index = i;
                    if (index >= palette.Length) return null;
                    palette[index] = ReadColor(Take(6));
                }
            }
        }
        else if (direct) return null;
        if (stride < (width * depth + 7) / 8 || (depth == 32 && stride % 4 != 0)) return null;
        Take(18);
        if ((code & 1) != 0) SkipRecord();
        if (stride < 8 || code is 0x90 or 0x91) pack = 1;
        else if (pack == 0) pack = depth switch { 16 => 3, 32 => 4, _ => 0 };
        if (pack == 2 && (depth != 32 || components != 3) || pack == 3 && depth != 16 ||
            pack == 4 && depth != 32 || pack > 4 || pack == 3 && (stride & 1) != 0) return null;
        int planeWidth = stride / 4;
        int decoded = pack switch { 2 => planeWidth * 3, 4 => planeWidth * components, _ => stride };
        bool compressed = pack is 0 or 3 or 4;
        if ((long)decoded * height > (file.Length - offset) * (compressed ? 128L : 1L)) return null;
        var pixels = new uint[width * height];
        var buffer = compressed ? new byte[decoded] : [];
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row;
            if (compressed)
            {
                var packed = Take(stride > 250 ? Word() : Take(1)[0]);
                if (pack == 3) ExpandWords(packed, buffer);
                else PackBits.Decode(packed, buffer);
                row = buffer;
            }
            else row = Take(decoded);
            for (int x = 0; x < width; x++)
            {
                uint color;
                if (depth <= 8)
                {
                    int bit = x * depth;
                    color = palette[(row[bit / 8] >> (8 - depth - (bit & 7))) & ((1 << depth) - 1)];
                }
                else if (depth == 16)
                {
                    int v = ReadUInt16BigEndian(row[(x * 2)..]);
                    color = 0xff000000u | (uint)((v & 0x7c00) << 9 | (v & 0x3e0) << 6 | (v & 31) << 3);
                }
                else if (pack == 4)
                {
                    int r = components == 4 ? planeWidth + x : x;
                    int alpha = components == 4 ? row[x] : 255;
                    color = (uint)(alpha << 24 | row[r] << 16 | row[r + planeWidth] << 8 | row[r + planeWidth * 2]);
                }
                else
                {
                    int r = pack == 2 ? x * 3 : x * 4 + 1;
                    int alpha = components == 4 ? row[r - 1] : 255;
                    color = (uint)(alpha << 24 | row[r] << 16 | row[r + 1] << 8 | row[r + 2]);
                }
                pixels[y * width + x] = color;
            }
        }
        return PackedRaster.Freeze(width, height, pixels);
    }

    private static void ExpandWords(ReadOnlySpan<byte> source, Span<byte> output)
    {
        while (!source.IsEmpty)
        {
            int code = (sbyte)source[0];
            source = source[1..];
            if (code == -128) continue;
            int bytes = 2 * (code < 0 ? 1 - code : code + 1);
            int used = code < 0 ? 2 : bytes;
            if (bytes > output.Length || used > source.Length) throw new InvalidDataException("Invalid QuickDraw word run.");
            if (code >= 0) source[..bytes].CopyTo(output);
            else for (int i = 0; i < bytes; i += 2) source[..2].CopyTo(output[i..]);
            output = output[bytes..];
            source = source[used..];
        }
        if (!output.IsEmpty) throw new InvalidDataException("Incomplete QuickDraw raster.");
    }

    private static BitmapSource? DecodeQuickTime(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length < 68) return null;
        int matte = ReadInt32BigEndian(payload.Span[38..]), mask = ReadInt32BigEndian(payload.Span[64..]);
        if (matte < 0 || mask < 0) return null;
        payload = payload[68..];
        if (matte != 0)
        {
            if (payload.Length < 4) return null;
            int description = ReadInt32BigEndian(payload.Span);
            if (description < 4 || description > payload.Length - matte) return null;
            payload = payload[(description + matte)..];
        }
        if (mask > payload.Length - 86) return null;
        payload = payload[mask..];
        int header = ReadInt32BigEndian(payload.Span), size = ReadInt32BigEndian(payload.Span[44..]);
        if (header < 86 || header > payload.Length || size < 0 || size > payload.Length - header) return null;
        var image = payload.Slice(header, size == 0 ? payload.Length - header : size);
        var codec = payload.Span.Slice(4, 4);
        if (codec.SequenceEqual("jpeg"u8)) return JpegReader.TryDecode(image.Span);
        if (codec.SequenceEqual("png "u8)) return PngReader.TryDecode(image);
        return null;
    }
}

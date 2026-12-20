using System.IO;
using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal sealed partial class TiffReader
{
    private sealed class OldJpegHeader
    {
        internal List<ReadOnlyMemory<byte>> Tables { get; } = [];
        internal ReadOnlyMemory<byte> Frame, Scan;
        internal bool HasQuantizers, HasCodes;

        internal bool Consume(ref ReadOnlyMemory<byte> data)
        {
            while (data.Length >= 2 && data.Span[0] == 255)
            {
                int marker = data.Span[1];
                if (marker == 255) { data = data[1..]; continue; }
                if (marker == 216) { data = data[2..]; continue; }
                if (marker is 0 or 217 or >= 208 and <= 215) break;
                if (data.Length < 4) return false;
                int size = ReadUInt16BigEndian(data.Span[2..]);
                if (size < 2 || size > data.Length - 2) return false;
                var segment = data[..(size + 2)];
                data = data[(size + 2)..];
                switch (marker)
                {
                    case 0xc0: case 0xc1: Frame = segment; break;
                    case 0xda: Scan = segment; return true;
                    case 0xdb: Tables.Add(segment); HasQuantizers = true; break;
                    case 0xc4: Tables.Add(segment); HasCodes = true; break;
                    case 0xdd: Tables.Add(segment); break;
                    case >= 0xe0 and <= 0xef: case 0xfe: break;
                    default: return false;
                }
            }
            return true;
        }
    }

    private BitmapSource? ReadOldJpeg(bool tiled, int blockWidth, int blockHeight)
    {
        if (Scalar(512, 1) != 1) return null;
        int commonOffset = Scalar(513, 0);
        if (commonOffset > file.Length) return null;
        int commonSize = Scalar(514, 0);
        if (commonSize > file.Length - commonOffset) return null;
        bool haveBlocks = fields.TryGetValue(tiled ? 324 : 273, out var offsets);
        if (commonOffset != 0 && commonSize == 0)
        {
            int end = file.Length;
            if (haveBlocks)
                for (int i = 0; i < offsets.Count; i++)
                {
                    ulong at = Value(offsets, i);
                    if (at > (ulong)commonOffset && at < (ulong)end) end = (int)at;
                }
            commonSize = end - commonOffset;
        }
        ReadOnlyMemory<byte> common = commonOffset == 0 ? default : file.AsMemory(commonOffset, commonSize);
        var header = new OldJpegHeader();
        var tail = common;
        if (!header.Consume(ref tail)) return null;
        pixels = new uint[width * height];
        if (photo == 5 && samples >= 5) inkAlpha = new byte[pixels.Length];
        if (!header.Scan.IsEmpty && !tail.IsEmpty && (!haveBlocks || tail.Span.EndsWith((ReadOnlySpan<byte>)[255,217])) &&
            StoreOldJpeg(common.Span, 0, 0, width, height, -1))
        {
            FinishPixels();
            return PackedRaster.Freeze(width, height, pixels);
        }

        int columns = (width - 1) / blockWidth + 1, bands = (height - 1) / blockHeight + 1;
        int blocksPerPlane = checked(columns * bands);
        var directory = GetBlocks(tiled, checked(blocksPerPlane * (separate ? samples : 1)));
        if (directory == null) return null;
        for (int i = 0; i < directory.Count; i++)
        {
            if (!directory.TryGet(i, out int at, out int size)) return null;
            ReadOnlyMemory<byte> bytes = file.AsMemory(at, size);
            int x = i % columns * blockWidth, y = i / columns % bands * blockHeight;
            int plane = separate ? i / blocksPerPlane : -1;
            int rows = tiled ? blockHeight : Math.Min(height - y, blockHeight);
            var original = bytes;
            bool standalone = original.Span.StartsWith((ReadOnlySpan<byte>)[255,216]);
            if (standalone) header = new OldJpegHeader();
            if (!header.Consume(ref bytes)) return null;
            if (standalone && original.Span.EndsWith((ReadOnlySpan<byte>)[255,217]) &&
                StoreOldJpeg(original.Span, x, y, blockWidth, rows, plane)) continue;
            if (!DecodeOldJpegBlock(header, bytes, x, y, blockWidth, rows, plane)) return null;
        }
        FinishPixels();
        return PackedRaster.Freeze(width, height, pixels);
    }

    private bool DecodeOldJpegBlock(OldJpegHeader header, ReadOnlyMemory<byte> entropy, int x, int y, int columns, int rows, int plane)
    {
        bool chroma = photo == 6 && plane > 0;
        int jpegWidth = chroma ? (columns - 1) / horizontal + 1 : columns;
        int jpegHeight = chroma ? (rows - 1) / vertical + 1 : rows;
        if (jpegWidth > ushort.MaxValue || jpegHeight > ushort.MaxValue || entropy.IsEmpty) return false;
        using var stream = new MemoryStream();
        stream.Write([255,216]);
        foreach (var table in header.Tables) stream.Write(table.Span);
        if (!header.HasQuantizers && !WriteOldTables(stream, 519, plane) ||
            !header.HasCodes && (!WriteOldTables(stream, 520, plane) || !WriteOldTables(stream, 521, plane))) return false;
        int restart = Scalar(515, 0);
        if (restart > ushort.MaxValue) return false;
        if (restart != 0) stream.Write([255,221,0,4,(byte)(restart >> 8),(byte)restart]);

        int count = plane < 0 ? samples : 1;
        if (count > byte.MaxValue) return false;
        var frame = new byte[10 + count * 3];
        frame[0] = 255; frame[1] = 192;
        WriteUInt16BigEndian(frame.AsSpan(2), (ushort)(frame.Length - 2));
        frame[4] = 8; frame[9] = (byte)count;
        WriteUInt16BigEndian(frame.AsSpan(5), (ushort)jpegHeight);
        WriteUInt16BigEndian(frame.AsSpan(7), (ushort)jpegWidth);
        var previous = header.Frame.Span;
        if (!previous.IsEmpty)
        {
            if (previous.Length < 10 || previous.Length != 10 + 3 * previous[9] ||
                previous[9] != count && previous[9] != samples || previous[4] != 8) return false;
            frame[1] = previous[1];
        }
        for (int c = 0; c < count; c++)
        {
            var descriptor = frame.AsSpan(10 + 3*c, 3);
            if (previous.IsEmpty)
            {
                descriptor[0] = (byte)(c + 1);
                descriptor[1] = (byte)(plane < 0 && c == 0 && photo == 6 ? horizontal << 4 | vertical : 17);
                descriptor[2] = (byte)c;
            }
            else
            {
                int source = plane >= 0 && previous[9] != 1 ? plane : c;
                previous.Slice(10 + source*3, 3).CopyTo(descriptor);
                if (plane >= 0)
                {
                    descriptor[1] = 17;
                    if (!header.HasQuantizers) descriptor[2] = 0;
                }
            }
        }
        stream.Write(frame);

        if (plane < 0 && !header.Scan.IsEmpty) stream.Write(header.Scan.Span);
        else
        {
            if (count > 4) return false;
            stream.Write([255,218,0,(byte)(6 + 2*count),(byte)count]);
            for (int c = 0; c < count; c++)
            {
                byte id = frame[10 + 3*c], selectors = (byte)(c * 17);
                var scan = header.Scan.Span;
                if (!scan.IsEmpty)
                {
                    if (scan.Length < 8 || scan.Length != 8 + 2 * scan[4]) return false;
                    for (int i = 0; i < scan[4]; i++)
                        if (scan[5 + 2*i] == id) selectors = scan[6 + 2*i];
                }
                if (plane >= 0 && !header.HasCodes) selectors = 0;
                stream.Write([id, selectors]);
            }
            stream.Write([0,63,0]);
        }
        var bytes = entropy.Span;
        if (bytes.Length >= 2 && bytes[0] == 255 && bytes[1] is >= 208 and <= 215) bytes = bytes[2..];
        stream.Write(bytes);
        stream.Write([255,217]);
        return StoreOldJpeg(stream.GetBuffer().AsSpan(0, (int)stream.Length), x, y, columns, rows, plane);
    }

    private bool WriteOldTables(Stream stream, int tag, int plane)
    {
        if (!fields.TryGetValue(tag, out var offsets) || offsets.Count != samples && offsets.Count != 1) return false;
        int count = plane < 0 ? samples : 1;
        if (count > 4) return false;
        for (int i = 0; i < count; i++)
        {
            int entry = plane < 0 ? i : plane;
            int at = checked((int)Value(offsets, offsets.Count == 1 ? 0 : entry));
            int length = 64;
            if (tag != 519)
            {
                if (at > file.Length - 16) return false;
                length = 16;
                foreach (byte n in file.AsSpan(at, 16)) length += n;
                if (length is <= 16 or > 272) return false;
            }
            if (at == 0 || at > file.Length - length) return false;
            int markerSize = length + 3;
            stream.Write([255, (byte)(tag == 519 ? 219 : 196), (byte)(markerSize >> 8), (byte)markerSize,
                (byte)((tag == 521 ? 16 : 0) + i)]);
            stream.Write(file.AsSpan(at, length));
        }
        return true;
    }

    private bool StoreOldJpeg(ReadOnlySpan<byte> stream, int x, int y, int columns, int rows, int plane)
    {
        int visible = Math.Min(width - x, columns), lines = Math.Min(height - y, rows);
        if (plane >= 0 || photo is not (0 or 1 or 2 or 6) || samples is not (1 or 3))
            return ReadJpegSamples(stream, x, y, visible, lines, plane);
        var image = JpegReader.DecodeTiff(stream, true);
        if (image == null || image.PixelWidth < visible || image.PixelHeight < lines) return false;
        image.CopyPixels(new System.Windows.Int32Rect(0, 0, visible, lines), pixels, width * 4, y * width + x);
        for (int dy = 0; dy < lines; dy++)
        {
            var row = pixels.AsSpan((y + dy) * width + x, visible);
            if (photo == 0) foreach (ref uint sample in row) sample ^= 0x00ffffff;
            if (photo != 6 || separate) continue;
            foreach (ref uint sample in row)
            {
                int light = luma[(byte)(sample >> 16)], cb = (byte)(sample >> 8), cr = (byte)sample;
                int red = Math.Clamp(light + redCr[cr], 0, 255);
                int green = Math.Clamp(light + ((greenCr[cr] + greenCb[cb]) >> 16), 0, 255);
                int blue = Math.Clamp(light + blueCb[cb], 0, 255);
                sample = 0xff000000u | (uint)(red << 16 | green << 8 | blue);
            }
        }
        return true;
    }
}

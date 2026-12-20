using System.Buffers.Binary;
using System.Text;

namespace LayerRendering;

/// <summary>
/// PaintTool SAI Ver.2 (.sai2). Ported from GrazySAI (MIT, (c) 2026 grazyping), crates/paint-formats/src/sai2*.rs.
/// Header "SAI-CANVAS-TYPE0", then a table of (tag, id, offset) entries. "layr" blocks describe layers top to bottom with a
/// nesting depth; "lpix" / "mpix" hold layer and mask pixels as 32×32 blocks of DPCM-coded 14-bit BGRA
/// (premultiplied, 0x4000 = 1.0); "intg" is the flattened picture as 256×256 blocks of 8-bit DPCM rows.
/// </summary>
internal static class Sai2LayerReader
{
    private static ReadOnlySpan<byte> Magic => "SAI-CANVAS-TYPE0"u8;
    private const int Block = 32;
    private const int BlockLength = Block * Block;
    private const int SaiOne = 0x4000;

    private sealed record Entry(string Tag, uint Id, long Offset, long Length);

    private sealed record Sai2Layer(uint Id, bool IsFolder, int Left, int Top, int Width, int Height, bool Clipping, int Depth, string Kind, string Blend, int Opacity, bool Visible, string Name, (uint Id, int Left, int Top, int Width, int Height)? Mask);

    public static bool IsSai2(byte[] data) => data.Length >= 64 && data.AsSpan(0, 16).SequenceEqual(Magic);

    private static (int Width, int Height, double Dpi, List<Entry> Entries) ReadHeader(byte[] data)
    {
        if (!IsSai2(data)) throw new InvalidDataException("SAI Ver.2 のファイルではありません。");
        int count = (int)U32(data, 0x20);
        if (count < 0 || count > 100_000 || 64L + count * 16L > data.Length) throw new InvalidDataException("SAI Ver.2 の目次が壊れています。");
        var raw = new List<(string Tag, uint Id, long Offset)>(count);
        for (int i = 0; i < count; i++)
        {
            int o = 64 + i * 16;
            raw.Add((Encoding.ASCII.GetString(data, o, 4), U32(data, o + 4), (long)BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(o + 8, 8))));
        }
        var offsets = raw.Select(e => e.Offset).Append(data.Length).Order().ToArray();
        var entries = new List<Entry>(count);
        foreach (var (tag, id, offset) in raw)
        {
            if (offset < 0 || offset >= data.Length) throw new InvalidDataException("SAI Ver.2 の目次が壊れています。");
            long next = offsets.FirstOrDefault(o => o > offset, data.Length);
            entries.Add(new Entry(tag, id, offset, next - offset));
        }
        int width = (int)U32(data, 0x14), height = (int)U32(data, 0x18);
        if (width is < 1 or > 100_000 || height is < 1 or > 100_000) throw new InvalidDataException("SAI Ver.2 のキャンバスの大きさが正しくありません。");
        double dpi = U32(data, 0x1C) / 65536d * 2.54;
        return (width, height, dpi, entries);
    }

    private static ReadOnlySpan<byte> Body(byte[] data, Entry entry) => data.AsSpan((int)entry.Offset, (int)Math.Min(entry.Length, data.Length - entry.Offset));

    /// <summary>The flattened picture SAI saved ("intg"), or null when it is missing or not readable.</summary>
    public static RenderedLayerImage? TryReadFlattened(byte[] data, CancellationToken token)
    {
        var (width, height, dpi, entries) = ReadHeader(data);
        var entry = entries.FirstOrDefault(e => e.Tag == "intg");
        if (entry is null || (long)width * height > 1L << 28) return null;
        var body = Body(data, entry);
        if (!body.StartsWith("dpcm"u8)) return null;
        int start = 4 + (width + 255) / 256 * ((height + 255) / 256) * 4;
        foreach (int planes in new[] { 4, 3 })
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var rgba = DecodeIntegrated(body, start, width, height, planes, token);
                return new RenderedLayerImage(rgba, width, height, dpi is > 1 and < 10000 ? dpi : 72, dpi is > 1 and < 10000 ? dpi : 72, null);
            }
            catch (InvalidDataException) { }
        }
        return null;
    }

    public static PaintLayerDocument Read(byte[] data, CancellationToken token)
    {
        var (width, height, dpi, entries) = ReadHeader(data);
        var layers = new List<Sai2Layer>();
        foreach (var entry in entries.Where(e => e.Tag == "layr"))
        {
            if (entry.Length > 1 << 20) throw new InvalidDataException("SAI Ver.2 のレイヤー情報が大きすぎます。");
            layers.Add(ParseLayer(Body(data, entry)));
        }
        var warnings = new List<string>();
        int position = 0;
        var roots = Build(data, entries, layers, ref position, 0, warnings, token);
        // Canvas background (header byte 0x11 / colour 0x38) is a paper colour, not a layer; SAI shows it under the layers.
        // Low nibble: opaque; high nibble: 1 black, 2 the stored colour, otherwise white (GrazySAI paint-core set_background).
        byte code = data[0x11];
        byte[]? background = (code & 0xF) == 0 ? null : (code >> 4) switch
        {
            1 => [0, 0, 0, 255],
            2 => [data[0x38], data[0x39], data[0x3A], 255],
            _ => [255, 255, 255, 255],
        };
        return new PaintLayerDocument(width, height, dpi, roots, warnings, background);
    }

    private static List<PaintLayer> Build(byte[] data, List<Entry> entries, List<Sai2Layer> layers, ref int position, int depth, List<string> warnings, CancellationToken token)
    {
        // Layers are stored top to bottom; the document wants bottom to top.
        var topDown = new List<PaintLayer>();
        while (position < layers.Count && layers[position].Depth >= depth)
        {
            token.ThrowIfCancellationRequested();
            var info = layers[position++];
            var blend = SaiLayerReader.BlendKey(info.Blend);
            var node = new PaintLayer
            {
                Name = info.Name,
                Visible = info.Visible,
                Opacity = Math.Min(info.Opacity, 100) / 100d,
                Clipped = info.Clipping,
                Blend = blend ?? "norm",
                IsGroup = info.IsFolder,
                PassThrough = info.IsFolder && info.Blend == "pass",
            };
            if (blend is null) warnings.Add($"「{node.Name}」の合成モード（{info.Blend}）は通常として表示しています。");
            if (info.Mask is { } mask)
            {
                try { node.Mask = ReadMask(data, entries, mask); }
                catch (InvalidDataException ex) { warnings.Add($"「{node.Name}」のマスクを読めませんでした: {ex.Message}"); }
            }
            if (info.IsFolder) node.Children.AddRange(Build(data, entries, layers, ref position, depth + 1, warnings, token));
            else
            {
                if (info.Kind is not ("norm" or "")) warnings.Add($"「{node.Name}」（{info.Kind}）は保存されている画素だけを表示しています。");
                var pixels = entries.FirstOrDefault(e => e.Tag == "lpix" && e.Id == info.Id);
                if (pixels is not null) node.Pixels = DecodeLayer(Body(data, pixels), info);
            }
            topDown.Add(node);
        }
        topDown.Reverse();
        return topDown;
    }

    private static Sai2Layer ParseLayer(ReadOnlySpan<byte> d)
    {
        if (d.Length < 56 || !d.StartsWith("layr"u8)) throw new InvalidDataException("SAI Ver.2 のレイヤー情報が壊れています。");
        int Clamp(int v) => Math.Clamp(v, -100_000, 100_000);
        int left = Clamp((int)U32(d, 28)), top = Clamp((int)U32(d, 32)), width = Clamp((int)U32(d, 36)), height = Clamp((int)U32(d, 40));
        string name = "";
        (uint, int, int, int, int)? mask = null;
        int o = 56;
        while (o + 8 <= d.Length)
        {
            int length = (int)U32(d, o + 4);
            if (length < 0 || o + 8 + length > d.Length) break;
            var tag = d.Slice(o, 4);
            var body = d.Slice(o + 8, length);
            if (tag.SequenceEqual("name"u8) && body.Length >= 2)
            {
                int n = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(body), (body.Length - 2) / 2);
                name = Encoding.Unicode.GetString(body.Slice(2, n * 2)).TrimEnd('\0');
            }
            else if (tag.SequenceEqual("lmsk"u8) && body.Length >= 24)
                mask = (U32(body, 0), Clamp((int)U32(body, 4)), Clamp((int)U32(body, 8)), Clamp((int)U32(body, 12)), Clamp((int)U32(body, 16)));
            o += 8 + length;
        }
        return new Sai2Layer(U32(d, 4), d.Slice(16, 4).SequenceEqual("fold"u8), left, top, width, height, (d[55] & 1) != 0, d[52],
            Encoding.ASCII.GetString(d.Slice(16, 4)).TrimEnd(' ', '\0'), Encoding.ASCII.GetString(d.Slice(44, 4)).TrimEnd(' ', '\0'),
            (int)U32(d, 48), (d[54] & 1) != 0, name, mask);
    }

    private static bool MarkerPrefix(byte b) => b is 0xFF or 0x8D;

    /// <summary>Walks one "lpix"/"mpix" block row by row and hands each 32×32 block (BGRA or single plane, 0..0x4000) to <paramref name="put"/>.</summary>
    private static void WalkBlocks(ReadOnlySpan<byte> data, int left, int top, int width, int height, int planes, Action<int, int, ushort[]> put)
    {
        if (width <= 0 || height <= 0) return;
        if (!data.StartsWith("dpcm"u8)) throw new InvalidDataException("未知の圧縮形式です。");
        if (left is < -8192 or > 8192 || top is < -8192 or > 8192 || width > 8192 || height > 8192) throw new InvalidDataException("範囲が正しくありません。");
        int right = left + width;
        int o = 4 + height * 4;
        for (int by = top; by < top + height; by++)
        {
            int bx = left;
            while (true)
            {
                if (o + 2 > data.Length) throw new InvalidDataException("データが途切れています。");
                byte prefix = data[o], marker = data[o + 1];
                if (!MarkerPrefix(prefix) || (marker & 0x0F) != (bx & 0x0F)) throw new InvalidDataException("ブロックの並びが正しくありません。");
                o += 2;
                int kind = marker >> 4;
                if (kind == 0xF && bx == right) break;
                if (bx >= right) throw new InvalidDataException("ブロックの並びが正しくありません。");
                switch (kind)
                {
                    case 0x0:
                        bx += U16(data, o) + 1; o += 2;
                        break;
                    case 0x5:
                        var fill = new ushort[BlockLength * planes];
                        var color = new ushort[planes];
                        for (int c = 0; c < planes; c++) color[c] = (ushort)Math.Min(U16(data, o + c * 2), SaiOne);
                        o += planes * 2;
                        if (color.Any(v => v != 0))
                        {
                            for (int i = 0; i < BlockLength; i++) color.CopyTo(fill, i * planes);
                            put(bx, by, fill);
                        }
                        bx++;
                        break;
                    case 0xA:
                        int length = U16(data, o); o += 2;
                        if (length > 0x3000 || o + length > data.Length) throw new InvalidDataException("ブロックが壊れています。");
                        var (residuals, _) = DecodeResiduals(data.Slice(o, length), BlockLength, planes);
                        o += length;
                        put(bx, by, Reconstruct(residuals, planes));
                        bx++;
                        break;
                    default:
                        throw new InvalidDataException("未知のブロックです。");
                }
            }
        }
    }

    private static PaintRaster? DecodeLayer(ReadOnlySpan<byte> data, Sai2Layer layer)
    {
        if (layer.Width <= 0 || layer.Height <= 0) return null;
        int w = layer.Width * Block, h = layer.Height * Block;
        if ((long)w * h > 1L << 28) throw new InvalidDataException("SAI Ver.2 のレイヤーが大きすぎます。");
        var rgba = new byte[w * h * 4];
        WalkBlocks(data, layer.Left, layer.Top, layer.Width, layer.Height, 4, (bx, by, px) =>
        {
            int ox = (bx - layer.Left) * Block, oy = (by - layer.Top) * Block;
            for (int y = 0; y < Block; y++)
                for (int x = 0; x < Block; x++)
                {
                    int s = (y * Block + x) * 4, a = px[s + 3];
                    if (a == 0) continue;
                    int d = ((oy + y) * w + ox + x) * 4;
                    rgba[d] = (byte)Math.Min(255, (px[s + 2] * 255 + a / 2) / a);
                    rgba[d + 1] = (byte)Math.Min(255, (px[s + 1] * 255 + a / 2) / a);
                    rgba[d + 2] = (byte)Math.Min(255, (px[s] * 255 + a / 2) / a);
                    rgba[d + 3] = (byte)((a * 255 + SaiOne / 2) / SaiOne);
                }
        });
        return PaintLayerDocument.Trim(layer.Left * Block, layer.Top * Block, w, h, rgba);
    }

    private static PaintMask? ReadMask(byte[] data, List<Entry> entries, (uint Id, int Left, int Top, int Width, int Height) mask)
    {
        var entry = entries.FirstOrDefault(e => e.Tag == "mpix" && e.Id == mask.Id);
        if (entry is null || mask.Width <= 0 || mask.Height <= 0) return null;
        int w = mask.Width * Block, h = mask.Height * Block;
        if ((long)w * h > 1L << 28) return null;
        // Mask values are how much is hidden (0x4000 = fully hidden); blocks not stored hide nothing.
        var values = new byte[w * h];
        Array.Fill(values, (byte)255);
        WalkBlocks(Body(data, entry), mask.Left, mask.Top, mask.Width, mask.Height, 1, (bx, by, px) =>
        {
            int ox = (bx - mask.Left) * Block, oy = (by - mask.Top) * Block;
            for (int y = 0; y < Block; y++)
                for (int x = 0; x < Block; x++)
                    values[(oy + y) * w + ox + x] = (byte)(255 - (px[y * Block + x] * 255 + SaiOne / 2) / SaiOne);
        });
        return new PaintMask(mask.Left * Block, mask.Top * Block, w, h, values, 255);
    }

    /// <summary>Variable-length residual codes, least significant bit first: <paramref name="planes"/> channels one after another.</summary>
    private static (short[] Values, int BytesUsed) DecodeResiduals(ReadOnlySpan<byte> data, int count, int planes)
    {
        var output = new short[count * 4];
        int pos = 0, have = 0;
        ulong acc = 0;
        void Refill(ReadOnlySpan<byte> source)
        {
            while (have <= 56)
            {
                ulong b = pos < source.Length ? source[pos] : 0UL;
                pos++;
                acc |= b << have;
                have += 8;
            }
        }
        uint Take(int n)
        {
            uint v = (uint)(acc & ((1UL << n) - 1));
            acc >>= n; have -= n;
            return v;
        }
        for (int channel = 0; channel < planes; channel++)
        {
            int i = 0;
            while (i < count)
            {
                Refill(data);
                int zeros = System.Numerics.BitOperations.TrailingZeroCount((uint)acc);
                if (zeros >= 8) throw new InvalidDataException("画素の符号が壊れています。");
                Take(zeros + 1);
                int code = zeros * 2 + (int)Take(1);
                if (code == 0) i++;
                else if (code <= 14)
                {
                    uint low = Take(code);
                    bool negative = Take(1) == 1;
                    int magnitude = (int)((1u << code) + low - 1);
                    if (i < count) output[i * 4 + channel] = (short)(negative ? -magnitude : magnitude);
                    i++;
                }
                else i += (int)Take(7) + 8;
            }
        }
        return (output, pos - have / 8);
    }

    private static ushort[] Reconstruct(short[] residuals, int planes)
    {
        var output = new ushort[BlockLength * planes];
        var values = new ushort[BlockLength * 4];
        Span<ushort> left = stackalloc ushort[4];
        Span<ushort> upLeft = stackalloc ushort[4];
        Span<ushort> up = stackalloc ushort[4];
        Span<ushort> value = stackalloc ushort[4];
        for (int y = 0; y < Block; y++)
        {
            left.Clear(); upLeft.Clear();
            for (int x = 0; x < Block; x++)
            {
                int index = y * Block + x;
                for (int c = 0; c < 4; c++) up[c] = y == 0 ? (ushort)0 : values[(index - Block) * 4 + c];
                value.Clear();
                for (int c = 0; c < planes; c++)
                {
                    int predicted = Math.Min(Math.Max((ushort)(left[c] + up[c]) - upLeft[c], 0), SaiOne);
                    value[c] = (ushort)(predicted + residuals[index * 4 + c]);
                }
                short alpha = planes == 4 ? (short)value[3] : short.MaxValue;
                for (int c = 0; c < planes; c++)
                {
                    int v = Math.Clamp((int)Math.Min((short)value[c], alpha), 0, SaiOne);
                    values[index * 4 + c] = (ushort)v;
                    output[index * planes + c] = (ushort)v;
                }
                value.CopyTo(left);
                up.CopyTo(upLeft);
            }
        }
        return output;
    }

    private static byte[] DecodeIntegrated(ReadOnlySpan<byte> data, int start, int w, int h, int planes, CancellationToken token)
    {
        int blocksW = (w + 255) / 256, blocksH = (h + 255) / 256;
        if ((long)blocksW * blocksH * planes * 2 > data.Length) throw new InvalidDataException("完成画像が途切れています。");
        var image = new byte[w * h * 4];
        int o = start;
        Span<short> left = stackalloc short[4];
        Span<short> upLeft = stackalloc short[4];
        Span<short> up = stackalloc short[4];
        void Marker(ReadOnlySpan<byte> source, int at, int n)
        {
            if (at + 2 > source.Length || !MarkerPrefix(source[at]) || source[at + 1] != (n & 0xFF)) throw new InvalidDataException("完成画像の並びが正しくありません。");
        }
        for (int by = 0; by < blocksH; by++)
        {
            token.ThrowIfCancellationRequested();
            int rows = Math.Min(h - by * 256, 256);
            for (int bx = 0; bx < blocksW; bx++)
            {
                Marker(data, o, bx);
                o += 2;
                int cols = Math.Min(w - bx * 256, 256);
                var above = new short[cols * 4];
                for (int y = 0; y < rows; y++)
                {
                    if (o > data.Length) throw new InvalidDataException("完成画像が途切れています。");
                    var (res, used) = DecodeResiduals(data[o..], cols, planes);
                    o += used;
                    left.Clear(); upLeft.Clear();
                    int row = (by * 256 + y) * w + bx * 256;
                    for (int x = 0; x < cols; x++)
                    {
                        for (int c = 0; c < 4; c++) up[c] = above[x * 4 + c];
                        for (int c = 0; c < 4; c++)
                        {
                            int predicted = Math.Min(Math.Max((ushort)((ushort)left[c] + (ushort)up[c]) - (ushort)upLeft[c], 0), 255);
                            left[c] = (short)(predicted + res[x * 4 + c]);
                            above[x * 4 + c] = (short)Math.Clamp((int)left[c], 0, 255);
                        }
                        up.CopyTo(upLeft);
                        int d = (row + x) * 4;
                        image[d] = (byte)above[x * 4 + 2]; image[d + 1] = (byte)above[x * 4 + 1]; image[d + 2] = (byte)above[x * 4];
                        image[d + 3] = planes == 4 ? (byte)above[x * 4 + 3] : (byte)255;
                    }
                }
            }
            Marker(data, o, blocksW);
            o += 2;
        }
        return image;
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset)
    {
        if (offset < 0 || offset + 4 > data.Length) throw new InvalidDataException("SAI Ver.2 のデータが途切れています。");
        return BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
    }

    private static int U16(ReadOnlySpan<byte> data, int offset)
    {
        if (offset < 0 || offset + 2 > data.Length) throw new InvalidDataException("SAI Ver.2 のデータが途切れています。");
        return BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
    }
}

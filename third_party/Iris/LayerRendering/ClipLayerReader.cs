using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;

namespace LayerRendering;

/// <summary>
/// CLIP STUDIO PAINT (.clip) layers. Ported from clipfile-rs (MIT, (c) 2026 Aodaruma) and GrazySAI (MIT, (c) 2026 grazyping).
/// The file is "CSFCHUNK" followed by chunks ("CHNK" + type + big-endian 64-bit length). CHNKSQLi is an SQLite database
/// describing the canvas and the layer tree; layer pixels are 256×256 zlib tiles stored in CHNKExta chunks, reached through
/// Layer.LayerRenderMipmap → Mipmap.BaseMipmapInfo → MipmapInfo.Offscreen → Offscreen.BlockData → ExternalChunk.Offset.
/// </summary>
internal static class ClipLayerReader
{
    private static ReadOnlySpan<byte> Signature => "CSFCHUNK"u8;

    public static PaintLayerDocument Read(byte[] data, CancellationToken token)
    {
        if (data.Length < 24 || !data.AsSpan(0, 8).SequenceEqual(Signature)) throw new InvalidDataException("CLIP STUDIO のファイルではありません。");
        var database = FindChunk(data, "CHNKSQLi"u8);
        if (database.Length == 0) throw new InvalidDataException("CLIP STUDIO のファイルにキャンバスの情報が見つかりません。");
        string path = PaintLayerDocument.TempDatabasePath();
        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(data, database.Start, database.Length);
            using var connection = PaintLayerDocument.OpenReadOnly(path);
            return new Reader(data, connection, token).Read();
        }
        catch (SqliteException ex) { throw new InvalidDataException("CLIP STUDIO のファイルのキャンバス情報を読めませんでした。", ex); }
        finally
        {
            TryDelete(path);
            TryDelete(path + "-journal");
        }
    }

    private static (int Start, int Length) FindChunk(byte[] data, ReadOnlySpan<byte> type)
    {
        long position = 24;
        while (position + 16 <= data.Length)
        {
            ulong length = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan((int)position + 8, 8));
            long start = position + 16;
            if (length > (ulong)(data.Length - start)) return default;
            if (data.AsSpan((int)position, 8).SequenceEqual(type)) return ((int)start, (int)length);
            position = start + (long)length;
        }
        return default;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private sealed class Row(Dictionary<string, object?> values)
    {
        public long Long(string column) => values.TryGetValue(column, out var v) && v is not null and not DBNull ? Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture) : 0;
        public string Text(string column) => values.TryGetValue(column, out var v) && v is string s ? s : v is byte[] b ? Encoding.UTF8.GetString(b) : "";
    }

    private sealed class Reader(byte[] data, SqliteConnection connection, CancellationToken token)
    {
        private readonly List<string> _warnings = new();
        private readonly List<Action> _pending = new();
        private readonly Dictionary<string, long> _external = new(StringComparer.Ordinal);
        private bool _unsupported;
        private int _width, _height;

        public PaintLayerDocument Read()
        {
            var canvas = Rows("Canvas", "ORDER BY rowid LIMIT 1").FirstOrDefault() ?? throw new InvalidDataException("CLIP STUDIO のファイルにキャンバスがありません。");
            long canvasId = canvas.Long("MainId");
            _width = (int)Math.Clamp(canvas.Long("CanvasWidth"), 0, 100_000);
            _height = (int)Math.Clamp(canvas.Long("CanvasHeight"), 0, 100_000);
            double dpi = 72;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT CanvasResolution FROM Canvas WHERE MainId=$id";
                command.Parameters.AddWithValue("$id", canvasId);
                if (command.ExecuteScalar() is double resolution && resolution > 0) dpi = resolution;
            }
            foreach (var row in Rows("ExternalChunk", ""))
                if (Raw(row, "ExternalID") is { } id) _external[id] = row.Long("Offset");

            var layers = new Dictionary<long, Row>();
            foreach (var row in Rows("Layer", HasColumn("Layer", "CanvasId") ? "WHERE CanvasId=" + canvasId : ""))
                layers[row.Long("MainId")] = row;
            long root = canvas.Long("CanvasRootFolder");
            var roots = layers.ContainsKey(root) ? Children(layers, root, new HashSet<long> { root }) : new List<PaintLayer>();
            Parallel.ForEach(_pending, new ParallelOptions { CancellationToken = token }, job => job());
            if (_unsupported && Preview() is { } preview)
            {
                roots.Add(new PaintLayer { Name = "CLIP STUDIO の完成画像（未対応の要素を含む）", Pixels = preview });
                _warnings.Add("表示できない要素があるため、保存されている完成画像を一番上に重ねています。");
            }
            return new PaintLayerDocument(_width, _height, dpi, roots, _warnings);
        }

        private List<PaintLayer> Children(Dictionary<long, Row> layers, long parent, HashSet<long> seen)
        {
            var output = new List<PaintLayer>();
            long id = layers[parent].Long("LayerFirstChildIndex");
            while (id != 0 && layers.TryGetValue(id, out var row) && seen.Add(id))
            {
                token.ThrowIfCancellationRequested();
                output.Add(Layer(layers, id, row, seen));
                id = row.Long("LayerNextIndex");
            }
            return output;
        }

        private PaintLayer Layer(Dictionary<long, Row> layers, long id, Row row, HashSet<long> seen)
        {
            string name = row.Text("LayerName");
            long composite = row.Long("LayerComposite");
            var layer = new PaintLayer
            {
                Name = name.Length == 0 ? "レイヤー" : name,
                Visible = (row.Long("LayerVisibility") & 1) != 0,
                Opacity = Math.Clamp(row.Long("LayerOpacity") / 256d, 0, 1),
                Clipped = row.Long("LayerClip") != 0,
                Blend = BlendKey(composite),
                IsGroup = (row.Long("LayerFolder") & 1) != 0,
            };
            if (BlendKey(composite) == "norm" && composite is not (0 or 30)) Unsupported($"「{layer.Name}」の合成モード（{composite}）は通常として表示しています。");
            long maskMipmap = row.Long("LayerLayerMaskMipmap");
            if (maskMipmap != 0)
            {
                var mask = Raster(maskMipmap, (int)(row.Long("LayerOffsetX") + row.Long("LayerMaskOffsetX") + row.Long("LayerMaskOffscrOffsetX")), (int)(row.Long("LayerOffsetY") + row.Long("LayerMaskOffsetY") + row.Long("LayerMaskOffscrOffsetY")), out _, gray: true);
                if (mask is not null) _pending.Add(() => { var m = mask(); layer.Mask = new PaintMask(m.X, m.Y, m.W, m.H, m.Pixels, m.Default); });
            }
            if (layer.IsGroup)
            {
                layer.PassThrough = composite == 30;
                layer.Children.AddRange(Children(layers, id, seen));
                return layer;
            }
            long type = row.Long("LayerType");
            bool paper = row.Long("SpecialRenderType") == 20 || type == 1584;
            if (paper && row.Long("DrawColorEnable") != 0)
            {
                var rgba = new byte[_width * _height * 4];
                byte r = Channel(row.Long("DrawColorMainRed")), g = Channel(row.Long("DrawColorMainGreen")), b = Channel(row.Long("DrawColorMainBlue"));
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(rgba.AsSpan()).Fill(BitConverter.IsLittleEndian ? (uint)(r | g << 8 | b << 16 | 255 << 24) : (uint)(r << 24 | g << 16 | b << 8 | 255));
                layer.Pixels = new PaintRaster(0, 0, _width, _height, rgba);
                return layer;
            }
            long mipmap = row.Long("LayerRenderMipmap");
            if (mipmap != 0)
            {
                var raster = Raster(mipmap, (int)(row.Long("LayerOffsetX") + row.Long("LayerRenderOffscrOffsetX")), (int)(row.Long("LayerOffsetY") + row.Long("LayerRenderOffscrOffsetY")), out bool present, gray: false);
                if (raster is not null) _pending.Add(() => { var v = raster(); layer.Pixels = PaintLayerDocument.Trim(v.X, v.Y, v.W, v.H, v.Pixels); });
                if (!present && (type & 1) == 0) Unsupported($"「{layer.Name}」（種類 {type}）は表示できません。");
            }
            else if ((type & 1) == 0) Unsupported($"「{layer.Name}」（種類 {type}）は表示できません。");
            return layer;
        }

        private static byte Channel(long value) => (byte)((value >> 24) & 0xFF);

        private void Unsupported(string message)
        {
            _unsupported = true;
            _warnings.Add(message);
        }

        private static string BlendKey(long raw) => raw switch
        {
            1 => "dark", 2 => "mul ", 3 => "idiv", 4 => "lbrn", 5 => "fsub", 6 => "dkCl", 7 => "lite", 8 => "scrn",
            9 or 10 => "div ", 11 or 12 => "lddg", 13 => "lgCl", 14 => "over", 15 => "sLit", 16 => "hLit", 17 => "vLit",
            18 => "lLit", 19 => "pLit", 20 => "hMix", 21 => "diff", 22 => "smud", 23 => "hue ", 24 => "sat ", 25 => "colr",
            26 => "lum ", 36 => "fdiv", _ => "norm"
        };

        /// <summary>Looks up a mipmap's base level and returns the work that decodes it, so layers can be decoded in parallel.
        /// Colour layers come back as straight RGBA, masks as one byte per pixel.</summary>
        private Func<(int X, int Y, int W, int H, byte[] Pixels, byte Default)>? Raster(long mipmap, int x, int y, out bool present, bool gray)
        {
            present = false;
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT o.Attribute, o.BlockData FROM Mipmap AS m JOIN MipmapInfo AS mi ON mi.MainId = m.BaseMipmapInfo JOIN Offscreen AS o ON o.MainId = mi.Offscreen WHERE m.MainId = $id LIMIT 1";
            command.Parameters.AddWithValue("$id", mipmap);
            using var reader = command.ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(0)) return null;
            var attributes = Attributes.Parse((byte[])reader.GetValue(0));
            string? external = reader.IsDBNull(1) ? null : AsText(reader.GetValue(1));
            int w = attributes.Width, h = attributes.Height;
            if (w <= 0 || h <= 0 || (long)w * h > 1L << 28) return null;
            int alphaChannels = attributes.Packing[1], bufferChannels = attributes.Packing[2];
            int blockW = attributes.Packing[10], blockH = attributes.Packing[11];
            if (attributes.Packing[14] != 0 || blockW <= 0 || blockH <= 0 || blockW > 4096 || blockH > 4096)
            {
                Unsupported("CLIP STUDIO の1ビット形式などのレイヤーは表示できません。");
                return null;
            }
            byte fill = attributes.DefaultFill == 0 ? (byte)0 : (byte)255;
            int grid = attributes.GridWidth;
            var blocks = external is not null && _external.TryGetValue(external, out long offset) ? Blocks(offset) : new();
            blocks.RemoveAll(block => block.Index < 0 || block.Index % grid * blockW >= w || block.Index / grid * blockH >= h);
            bool crop = gray || fill == 0;
            int left = 0, top = 0;
            if (crop)
            {
                if (blocks.Count == 0) return () => (x, y, 0, 0, Array.Empty<byte>(), fill);
                int minX = int.MaxValue, minY = int.MaxValue, maxX = 0, maxY = 0;
                foreach (var block in blocks)
                {
                    int bx = block.Index % grid * blockW, by = block.Index / grid * blockH;
                    minX = Math.Min(minX, bx); minY = Math.Min(minY, by);
                    maxX = Math.Max(maxX, Math.Min(w, bx + blockW)); maxY = Math.Max(maxY, Math.Min(h, by + blockH));
                }
                left = minX; top = minY; w = maxX - minX; h = maxY - minY;
            }
            present = blocks.Count > 0;
            int channels = alphaChannels + bufferChannels;
            int expected = blockW * blockH * channels;
            return () =>
            {
            var pixels = new byte[gray ? w * h : checked(w * h * 4)];
            if (fill != 0) Array.Fill(pixels, fill);
            if (blocks.Count == 0) return (x, y, w, h, pixels, fill);
            // Tiles cover separate parts of the layer, so they are inflated and copied in parallel.
            Parallel.ForEach(blocks, new ParallelOptions { CancellationToken = token }, () => new byte[expected], (block, _, tile) =>
            {
                Array.Clear(tile);
                using (var stream = new ZLibStream(new MemoryStream(data, block.Start, block.Length, writable: false), CompressionMode.Decompress))
                {
                    int read = 0, n;
                    while (read < tile.Length && (n = stream.Read(tile, read, tile.Length - read)) > 0) read += n;
                }
                int tileX = block.Index % grid * blockW - left, tileY = block.Index / grid * blockH - top, area = blockW * blockH;
                int rows = Math.Min(blockH, h - tileY), columns = Math.Min(blockW, w - tileX);
                if (rows <= 0 || columns <= 0) return tile;
                for (int ty = 0; ty < rows; ty++)
                {
                    int s = ty * blockW, d = (tileY + ty) * w + tileX;
                    if (gray) { tile.AsSpan(s, columns).CopyTo(pixels.AsSpan(d, columns)); continue; }
                    d *= 4;
                    if (alphaChannels == 1 && bufferChannels == 4)
                        for (int tx = 0; tx < columns; tx++, s++, d += 4)
                        {
                            int b = area + s * 4;
                            pixels[d] = tile[b + 2]; pixels[d + 1] = tile[b + 1]; pixels[d + 2] = tile[b]; pixels[d + 3] = tile[s];
                        }
                    else if (alphaChannels == 1 && bufferChannels == 1)
                        for (int tx = 0; tx < columns; tx++, s++, d += 4)
                        {
                            byte v = tile[area + s];
                            pixels[d] = v; pixels[d + 1] = v; pixels[d + 2] = v; pixels[d + 3] = tile[s];
                        }
                    else
                        for (int tx = 0; tx < columns; tx++, s++, d += 4)
                        {
                            byte v = tile[s];
                            pixels[d] = v; pixels[d + 1] = v; pixels[d + 2] = v; pixels[d + 3] = 255;
                        }
                }
                return tile;
            }, _ => { });
            return (x + left, y + top, w, h, pixels, fill);
            };
        }

        /// <summary>BlockDataBeginChunk records of a CHNKExta chunk: tile index and where its zlib data is.</summary>
        private List<(int Index, int Start, int Length)> Blocks(long chunk)
        {
            var blocks = new List<(int, int, int)>();
            if (chunk < 0 || chunk + 16 > data.Length || !data.AsSpan((int)chunk, 8).SequenceEqual("CHNKExta"u8)) return blocks;
            long payloadEnd = chunk + 16 + (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan((int)chunk + 8, 8));
            long position = chunk + 16;
            long idLength = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan((int)position, 8));
            position += 8 + idLength;
            if (position + 8 > payloadEnd) return blocks;
            long bodyEnd = Math.Min(payloadEnd, position + 8 + (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan((int)position, 8)));
            position += 8;
            while (position + 4 <= bodyEnd)
            {
                uint size = U32(position);
                if (size is 11 or 13) break; // BlockStatus / BlockCheckSum trailers
                long end = position + size;
                if (size < 4 + 4 + 38 + 4 + 12 + 4 || end > bodyEnd) break;
                long p = position + 4;
                if (U32(p) != 19) break;
                p += 4 + 38;
                int index = (int)U32(p); p += 4 + 12;
                uint flag = U32(p); p += 4;
                if (flag == 1)
                {
                    p += 4;
                    int compressed = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan((int)p, 4));
                    p += 4;
                    if (compressed > 0 && p + compressed <= end) blocks.Add((index, (int)p, compressed));
                }
                position = end;
            }
            return blocks;
        }

        private uint U32(long position) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)position, 4));

        private PaintRaster? Preview()
        {
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT ImageData FROM CanvasPreview ORDER BY ImageWidth * ImageHeight DESC LIMIT 1";
                if (command.ExecuteScalar() is not byte[] png) return null;
                var (rgba, w, h) = MiniPng.Decode(png);
                if (w == _width && h == _height) return new PaintRaster(0, 0, w, h, rgba);
                var scaled = new byte[_width * _height * 4];
                for (int y = 0; y < _height; y++)
                    for (int x = 0; x < _width; x++)
                        Buffer.BlockCopy(rgba, ((int)((long)y * h / _height) * w + (int)((long)x * w / _width)) * 4, scaled, (y * _width + x) * 4, 4);
                return new PaintRaster(0, 0, _width, _height, scaled);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { return null; }
        }

        private static string? AsText(object value) => value switch
        {
            byte[] bytes => Encoding.ASCII.GetString(bytes).TrimEnd('\0'),
            string text => text.TrimEnd('\0'),
            _ => null
        };

        private static string? Raw(Row row, string column) => row.Text(column) is { Length: > 0 } text ? text.TrimEnd('\0') : null;

        private bool HasColumn(string table, string column)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name=$name";
            command.Parameters.AddWithValue("$name", column);
            return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
        }

        private List<Row> Rows(string table, string tail)
        {
            var rows = new List<Row>();
            using var exists = connection.CreateCommand();
            exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
            exists.Parameters.AddWithValue("$name", table);
            if (Convert.ToInt64(exists.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0) return rows;
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table} {tail}";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (int i = 0; i < reader.FieldCount; i++) values[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(new Row(values));
            }
            return rows;
        }
    }

    /// <summary>Offscreen.Attribute: big-endian sections "Parameter", "InitColor", "BlockSize" with UTF-16BE labels.</summary>
    private sealed record Attributes(int Width, int Height, int GridWidth, int GridHeight, int[] Packing, uint DefaultFill)
    {
        public static Attributes Parse(byte[] bytes)
        {
            int position = 0;
            uint U() { if (position + 4 > bytes.Length) throw new InvalidDataException("CLIP STUDIO のレイヤー属性が壊れています。"); uint v = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(position, 4)); position += 4; return v; }
            void Label() { int chars = (int)U(); position += chars * 2; }
            if (U() != 16) throw new InvalidDataException("CLIP STUDIO のレイヤー属性の形式が違います。");
            U(); U(); U();
            Label();
            int width = (int)U(), height = (int)U(), gridW = (int)U(), gridH = (int)U();
            var packing = new int[16];
            for (int i = 0; i < 16; i++) packing[i] = (int)U();
            Label();
            U();
            uint fill = U();
            if (gridW <= 0) gridW = 1;
            return new Attributes(width, height, gridW, gridH, packing, fill);
        }
    }
}

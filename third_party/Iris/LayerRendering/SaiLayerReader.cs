using System.Buffers.Binary;
using System.Text;

namespace LayerRendering;

/// <summary>
/// PaintTool SAI Ver.1 (.sai). Ported from GrazySAI (MIT, (c) 2026 grazyping), crates/paint-formats/src/sai1.rs.
/// The file is encrypted in 4096-byte pages; every 512th page is a table of checksums and next-page links. Inside is a
/// small file system whose root folder is page 2 ("/canvas", "/laytbl", "/layers/xxxxxxxx", …). Raster layers are
/// 32×32 tiles of PackBits-compressed, premultiplied BGRA channels.
/// </summary>
internal static class SaiLayerReader
{
    private const int Page = 4096;
    private const uint RootPage = 2;
    // SAI keeps an 8-pixel working margin to the left of and above a layer's stored bounds.
    private const int LayerMargin = 8;

    private static readonly uint[] UserKey =
    [
        0x9913D29E, 0x83F58D3D, 0xD0BE1526, 0x86442EB7, 0x7EC69BFB, 0x89D75F64, 0xFB51B239, 0xFF097C56, 0xA206EF1E, 0x973D668D, 0xC383770D, 0x1CB4CCEB,
        0x36F7108B, 0x40336BCD, 0x84D123BD, 0xAFEF5DF3, 0x90326747, 0xCBFFA8DD, 0x25B94703, 0xD7C5A4BA, 0xE40A17A0, 0xEADAE6F2, 0x6B738250, 0x76ECF24A,
        0x6F2746CC, 0x9BF95E24, 0x1ECA68C5, 0xE71C5929, 0x7817E56C, 0x2F99C471, 0x395A32B9, 0x61438343, 0x5E3E4F88, 0x80A9332C, 0x1879C69F, 0x7A03D354,
        0x12E89720, 0xF980448E, 0x03643576, 0x963C1D7B, 0xBBED01D6, 0xC512A6B1, 0x51CB492B, 0x44BADEC9, 0xB2D54BC1, 0x4E7C2893, 0x1531C9A3, 0x43A32CA5,
        0x55B25A87, 0x70D9FA79, 0xEF5B4AE3, 0x8AE7F495, 0x923A8505, 0x1D92650C, 0xC94A9A5C, 0x27D4BB14, 0x1372A9F7, 0x0C19A7FE, 0x64FA1A53, 0xF1A2EB6D,
        0x9FEB910F, 0x4CE10C4E, 0x20825601, 0x7DFC98C4, 0xA046C808, 0x8E90E7BE, 0x601DE357, 0xF360F37C, 0x00CD6F77, 0xCC6AB9D4, 0x24CC4E78, 0xAB1E0BFC,
        0x6A8BC585, 0xFD70ABF0, 0xD4A75261, 0x1ABF5834, 0x45DCFE17, 0x5F67E136, 0x948FD915, 0x65AD9EF5, 0x81AB20E9, 0xD36EAF42, 0x0F7F45C7, 0x1BAE72D9,
        0xBE116AC6, 0xDF58B4D5, 0x3F0B960E, 0xC2613F98, 0xB065F8B0, 0x6259F975, 0xC49AEE84, 0x29718963, 0x0B6D991D, 0x09CF7A37, 0x692A6DF8, 0x67B68B02,
        0x2E10DBC2, 0x6C34E93C, 0xA84B50A1, 0xAC6FC0BB, 0x5CA6184C, 0x34E46183, 0x42B379A9, 0x79883AB6, 0x08750921, 0x35AF2B19, 0xF7AA886A, 0x49F281D3,
        0xA1768059, 0x14568CFD, 0x8B3625F6, 0x3E1B2D9D, 0xF60E14CE, 0x1157270A, 0xDB5C7EB3, 0x738A0AFA, 0x19C248E5, 0x590CBD62, 0x7B37C312, 0xFC00B148,
        0xD808CF07, 0xD6BD1C82, 0xBD50F1D8, 0x91DEA3B8, 0xFA86B340, 0xF5DF2A80, 0x9A7BEA6E, 0x1720B8F1, 0xED94A56B, 0xBF02BE28, 0x0D419FA8, 0x073B4DBC,
        0x829E3144, 0x029F43E1, 0x71E6D51F, 0xA9381F09, 0x583075E0, 0xE398D789, 0xF0E31106, 0x75073EB5, 0x5704863E, 0x6EF1043B, 0xBC407F33, 0x8DBCFB25,
        0x886C8F22, 0x5AF4DD7A, 0x2CEACA35, 0x8FC969DC, 0x9DB8D6B4, 0xC65EDC2F, 0xE60F9316, 0x0A84519A, 0x3A294011, 0xDCF3063F, 0x41621623, 0x228CB75B,
        0x28E9D166, 0xAE631B7F, 0x06D8C267, 0xDA693C94, 0x54A5E860, 0x7C2170F4, 0xF2E294CB, 0x5B77A0F9, 0xB91522A6, 0xEC549500, 0x10DD78A7, 0x3823E458,
        0x77D3635A, 0x018E3069, 0xE039D055, 0xD5C341BF, 0x9C2400EA, 0x85C0A1D1, 0x66059C86, 0x0416FF1A, 0xE27E05C8, 0xB19C4C2D, 0xFE4DF58F, 0xD2F0CE2A,
        0x32E013C0, 0xEED637D7, 0xE9FEC1E8, 0xA4890DCA, 0xF4180313, 0x7291738C, 0xE1B053A2, 0x9801267E, 0x2DA15BDB, 0xADC4DA4F, 0xCF95D474, 0xC0265781,
        0x1F226CED, 0xA7472952, 0x3C5F0273, 0xC152BA68, 0xDD66F09B, 0x93C7EDCF, 0x4F147404, 0x3193425D, 0x26B5768A, 0x0E683B2E, 0x952FDF30, 0x2A6BAE46,
        0xA3559270, 0xB781D897, 0xEB4ECB51, 0xDE49394D, 0x483F629C, 0x2153845E, 0xB40D64E2, 0x47DB0ED0, 0x302D8E4B, 0x4BF8125F, 0x2BD2B0AC, 0x3DC836EC,
        0xC7871965, 0xB64C5CDE, 0x9EA8BC27, 0xD1853490, 0x3B42EC6F, 0x63A4FD91, 0xAA289D18, 0x4D2B1E49, 0xB8A060AD, 0xB5F6C799, 0x6D1F7D1C, 0xBA8DAAE6,
        0xE51A0FC3, 0xD94890E7, 0x167DF6D2, 0x879BCD41, 0x5096AC1B, 0x05ACB5DA, 0x375D24EE, 0x7F2EB6AA, 0xA535F738, 0xCAD0AD10, 0xF8456E3A, 0x23FD5492,
        0xB3745532, 0x53C1A272, 0x469DFCDF, 0xE897BF7D, 0xA6BBE2AE, 0x68CE38AF, 0x5D783D0B, 0x524F21E4, 0x4A257B31, 0xCE7A07B2, 0x562CE045, 0x33B708A4,
        0x8CEE8AEF, 0xC8FB71FF, 0x74E52FAB, 0xCDB18796,
    ];

    private sealed record VfsFile(string Name, uint Block, uint Size, bool Folder);

    private sealed record Sai1Layer(uint Id, int Kind, int X, int Y, int W, int H, byte Opacity, bool Visible, bool Clipping, string Blend, string Name, uint? Parent, VfsFile File);

    public static PaintLayerDocument Read(byte[] source, CancellationToken token)
    {
        if (source.Length == 0 || source.Length % Page != 0) throw new InvalidDataException("SAI のファイルではないか、壊れています（大きさが 4096 の倍数ではありません）。");
        var volume = (byte[])source.Clone();
        Decrypt(volume);
        token.ThrowIfCancellationRequested();
        var canvas = Find(volume, "/canvas") ?? throw new InvalidDataException("SAI のファイルではないか、壊れています（canvas がありません）。");
        var canvasData = ReadFile(volume, canvas);
        if (canvasData.Length < 12) throw new InvalidDataException("SAI のキャンバス情報が壊れています。");
        int width = (int)U32(canvasData, 4), height = (int)U32(canvasData, 8);
        if (width is < 1 or > 100_000 || height is < 1 or > 100_000) throw new InvalidDataException("SAI のキャンバスの大きさが正しくありません。");
        double dpi = ReadDpi(canvasData);
        var table = Find(volume, "/laytbl") ?? throw new InvalidDataException("SAI のレイヤー表がありません。");
        var tableData = ReadFile(volume, table);
        int count = (int)U32(tableData, 0);
        if (count < 0 || count > 100_000 || 4L + count * 8L > tableData.Length) throw new InvalidDataException("SAI のレイヤー表が壊れています。");
        var layers = new List<Sai1Layer>(count);
        for (int i = 0; i < count; i++)
        {
            uint id = U32(tableData, 4 + i * 8);
            int kind = BinaryPrimitives.ReadUInt16LittleEndian(tableData.AsSpan(4 + i * 8 + 4, 2));
            var file = Find(volume, $"/layers/{id:x8}");
            if (file is null) continue;
            layers.Add(ParseLayer(ReadFile(volume, file), file, kind == 8));
        }
        var warnings = new List<string>();
        var ids = layers.Select(l => l.Id).ToHashSet();
        var nodes = new Dictionary<uint, PaintLayer>();
        var roots = new List<PaintLayer>();
        foreach (var info in layers)
        {
            token.ThrowIfCancellationRequested();
            var blend = BlendKey(info.Blend);
            var node = new PaintLayer
            {
                Name = info.Name.Length == 0 ? $"レイヤー {info.Id:x}" : info.Name,
                Visible = info.Visible,
                Opacity = Math.Min((int)info.Opacity, 100) / 100d,
                Clipped = info.Clipping,
                Blend = blend ?? "norm",
                IsGroup = info.Kind == 8,
                PassThrough = info.Kind == 8 && info.Blend == "pass",
            };
            if (blend is null) warnings.Add($"「{node.Name}」の合成モード（{info.Blend}）は通常として表示しています。");
            if (info.Kind == 3) node.Pixels = ReadRaster(volume, info, token);
            else if (info.Kind == 5) warnings.Add($"ペン入れレイヤー「{node.Name}」は表示できません。");
            else if (info.Kind != 8) warnings.Add($"「{node.Name}」（種類 {info.Kind}）は表示できません。");
            nodes[info.Id] = node;
        }
        // laytbl lists layers bottom to top; "pfid" names the parent folder.
        foreach (var info in layers)
        {
            var node = nodes[info.Id];
            if (info.Parent is uint parent && parent != info.Id && ids.Contains(parent) && nodes[parent].IsGroup && !IsAncestor(layers, info.Id, parent)) nodes[parent].Children.Add(node);
            else roots.Add(node);
        }
        return new PaintLayerDocument(width, height, dpi, roots, warnings);
    }

    private static bool IsAncestor(List<Sai1Layer> layers, uint id, uint parent)
    {
        var byId = layers.ToDictionary(l => l.Id);
        var seen = new HashSet<uint>();
        uint? current = parent;
        while (current is uint c && byId.TryGetValue(c, out var layer) && seen.Add(c))
        {
            if (layer.Parent == id) return true;
            current = layer.Parent;
        }
        return current is uint loop && seen.Contains(loop);
    }

    internal static string? BlendKey(string tag) => tag.Trim('\0', ' ') switch
    {
        "norm" or "pass" or "bind" or "cbin" => "norm",
        "mul" or "mult" => "mul ",
        "scrn" => "scrn",
        "over" => "over",
        "dark" => "dark",
        "litn" or "lite" => "lite",
        "cbrn" or "burn" => "idiv",
        "cddg" or "ddge" => "div ",
        "lbrn" or "sub" => "lbrn",
        "lddg" or "add" => "lddg",
        "slit" => "sLit",
        "hlit" => "hLit",
        "vlit" => "vLit",
        "llit" or "sbad" or "adsb" or "bndg" => "lLit",
        "plit" => "pLit",
        "hmix" => "hMix",
        "diff" => "diff",
        "excl" => "smud",
        "fsub" => "fsub",
        "fdiv" => "fdiv",
        "drkc" => "dkCl",
        "litc" => "lgCl",
        "hue" => "hue ",
        "sat" => "sat ",
        "colr" or "colo" => "colr",
        "lum" or "lumi" => "lum ",
        _ => null
    };

    private static void Decrypt(byte[] data)
    {
        int pages = data.Length / Page;
        for (int p = 0; p < pages; p++)
        {
            var block = data.AsSpan(p * Page, Page);
            if (p % 512 == 0)
            {
                uint previous = (uint)p & ~511u;
                for (int i = 0; i < Page; i += 4)
                {
                    uint current = BinaryPrimitives.ReadUInt32LittleEndian(block[i..]);
                    uint key = UserKey[(previous >> 24) & 255] + UserKey[(previous >> 16) & 255] + UserKey[(previous >> 8) & 255] + UserKey[previous & 255];
                    uint x = previous ^ current ^ key;
                    previous = current;
                    BinaryPrimitives.WriteUInt32LittleEndian(block[i..], (x << 16) | (x >> 16));
                }
            }
            else
            {
                int table = p & ~511;
                uint previous = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(table * Page + (p % 512) * 8, 4));
                for (int i = 0; i < Page; i += 4)
                {
                    uint current = BinaryPrimitives.ReadUInt32LittleEndian(block[i..]);
                    uint key = UserKey[previous & 255] + UserKey[(previous >> 8) & 255] + UserKey[(previous >> 16) & 255] + UserKey[(previous >> 24) & 255];
                    BinaryPrimitives.WriteUInt32LittleEndian(block[i..], current - (previous ^ key));
                    previous = current;
                }
            }
        }
    }

    private static uint Next(byte[] volume, uint index)
    {
        long table = index & ~511u;
        return U32(volume, (int)(table * Page + (index & 511) * 8 + 4));
    }

    private static List<VfsFile> Entries(byte[] volume, uint start)
    {
        var output = new List<VfsFile>();
        int pages = volume.Length / Page, guard = 0;
        uint index = start;
        while (index != 0)
        {
            if (index >= pages || guard++ > pages) throw new InvalidDataException("SAI のファイル構造が壊れています。");
            var page = volume.AsSpan((int)index * Page, Page);
            for (int e = 0; e < Page; e += 64)
            {
                var entry = page.Slice(e, 64);
                if (BinaryPrimitives.ReadUInt32LittleEndian(entry) == 0) return output;
                var raw = entry.Slice(4, 32);
                int length = raw.IndexOf((byte)0);
                output.Add(new VfsFile(DecodeAnsi(raw[..(length < 0 ? 32 : length)]), BinaryPrimitives.ReadUInt32LittleEndian(entry[40..]), BinaryPrimitives.ReadUInt32LittleEndian(entry[44..]), entry[38] == 0x10));
            }
            index = Next(volume, index);
        }
        return output;
    }

    private static VfsFile? Find(byte[] volume, string path)
    {
        uint current = RootPage;
        VfsFile? last = null;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current == 0) return null;
            last = Entries(volume, current).FirstOrDefault(e => e.Name == part);
            if (last is null) return null;
            current = last.Folder ? last.Block : 0;
        }
        return last;
    }

    private static byte[] ReadFile(byte[] volume, VfsFile file)
    {
        if (file.Size > volume.Length) throw new InvalidDataException("SAI のファイル構造が壊れています。");
        var output = new byte[file.Size];
        int written = 0, pages = volume.Length / Page, guard = 0;
        uint index = file.Block;
        while (written < output.Length)
        {
            if (index == 0 || index >= pages || guard++ > pages) throw new InvalidDataException("SAI のファイル構造が壊れています。");
            int n = Math.Min(Page, output.Length - written);
            Buffer.BlockCopy(volume, (int)index * Page, output, written, n);
            written += n;
            if (written < output.Length) index = Next(volume, index);
        }
        return output;
    }

    private static double ReadDpi(byte[] data)
    {
        int o = 12;
        while (o + 8 <= data.Length)
        {
            uint tag = U32(data, o);
            if (tag == 0) break;
            int length = (int)U32(data, o + 4);
            o += 8;
            if (length < 0 || o + length > data.Length) break;
            if (Tag(tag) == "reso" && length >= 4)
            {
                double x = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(o, 2)), y = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(o + 2, 2));
                double n = x > 0 ? x : y;
                if (n is >= 24 and <= 1200) return n;
            }
            o += length;
        }
        return 72;
    }

    /// <summary>Tags are stored as little-endian words of a big-endian ASCII tag ("norm" is written "mron").</summary>
    private static string Tag(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return Encoding.ASCII.GetString(bytes).TrimEnd('\0');
    }

    private static Sai1Layer ParseLayer(byte[] data, VfsFile file, bool folder)
    {
        if (data.Length < 37) throw new InvalidDataException("SAI のレイヤー情報が壊れています。");
        int kind = (int)(U32(data, 0) & 0xFFFF);
        uint id = U32(data, 4);
        int x = (int)U32(data, 8), y = (int)U32(data, 12), w = (int)U32(data, 16), h = (int)U32(data, 20);
        if (w < 0 || h < 0 || w > 100_000 || h > 100_000) throw new InvalidDataException("SAI のレイヤーの大きさが正しくありません。");
        string name = "";
        uint? parent = null;
        int o = 37;
        while (o + 4 <= data.Length)
        {
            uint tag = U32(data, o);
            o += 4;
            if (tag == 0 || o + 4 > data.Length) break;
            int length = (int)U32(data, o);
            o += 4;
            if (length < 0 || o + length > data.Length) break;
            switch (Tag(tag))
            {
                case "name":
                    var body = data.AsSpan(o, length);
                    int end = body.IndexOf((byte)0);
                    name = DecodeAnsi(body[..(end < 0 ? length : end)]);
                    break;
                case "pfid" when length >= 4:
                    parent = U32(data, o);
                    break;
            }
            o += length;
        }
        return new Sai1Layer(id, folder ? 8 : kind, x, y, w, h, data[28], data[29] != 0, data[31] != 0, Tag(U32(data, 33)), name, parent, file);
    }

    private static PaintRaster? ReadRaster(byte[] volume, Sai1Layer layer, CancellationToken token)
    {
        if (layer.W <= 0 || layer.H <= 0 || layer.W % 32 != 0 || layer.H % 32 != 0) return null;
        var data = ReadFile(volume, layer.File);
        int o = 37;
        while (o + 4 <= data.Length)
        {
            uint tag = U32(data, o);
            o += 4;
            if (tag == 0) break;
            o += 4 + (int)U32(data, o);
            if (o > data.Length) throw new InvalidDataException("SAI のレイヤー情報が壊れています。");
        }
        int tilesX = layer.W / 32, tilesY = layer.H / 32;
        if (o + (long)tilesX * tilesY > data.Length) throw new InvalidDataException("SAI のレイヤーのタイル表が壊れています。");
        var map = data.AsSpan(o, tilesX * tilesY).ToArray();
        o += tilesX * tilesY;
        var rgba = new byte[checked(layer.W * layer.H * 4)];
        var channels = new byte[4][];
        for (int by = 0; by < tilesY; by++)
        {
            token.ThrowIfCancellationRequested();
            for (int bx = 0; bx < tilesX; bx++)
            {
                if (map[by * tilesX + bx] == 0) continue;
                Array.Clear(channels);
                for (int c = 0; c < 8; c++)
                {
                    if (o + 2 > data.Length) throw new InvalidDataException("SAI のレイヤーの画素が途切れています。");
                    int length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(o, 2));
                    o += 2;
                    if (length == 0) break;
                    if (o + length > data.Length) throw new InvalidDataException("SAI のレイヤーの画素が途切れています。");
                    if (c < 4) channels[c] = Unpack(data.AsSpan(o, length));
                    o += length;
                }
                if (channels[0] is not { } b || channels[1] is not { } g || channels[2] is not { } r || channels[3] is not { } a) continue;
                for (int y = 0; y < 32; y++)
                    for (int x = 0; x < 32; x++)
                    {
                        int s = y * 32 + x, alpha = a[s];
                        if (alpha == 0) continue;
                        int d = ((by * 32 + y) * layer.W + bx * 32 + x) * 4;
                        rgba[d] = (byte)Math.Min(255, (r[s] * 255 + alpha / 2) / alpha);
                        rgba[d + 1] = (byte)Math.Min(255, (g[s] * 255 + alpha / 2) / alpha);
                        rgba[d + 2] = (byte)Math.Min(255, (b[s] * 255 + alpha / 2) / alpha);
                        rgba[d + 3] = (byte)alpha;
                    }
            }
        }
        return PaintLayerDocument.Trim(layer.X - LayerMargin, layer.Y - LayerMargin, layer.W, layer.H, rgba);
    }

    /// <summary>PackBits into exactly 1024 bytes (overflow cut, shortfall zero).</summary>
    private static byte[] Unpack(ReadOnlySpan<byte> source)
    {
        const int N = 1024;
        var output = new byte[N];
        int w = 0, i = 0;
        while (w < N && i < source.Length)
        {
            int length = source[i++];
            if (length == 128) continue;
            if (length < 128)
            {
                int n = length + 1, take = Math.Min(n, N - w), available = Math.Min(Math.Max(0, source.Length - i), take);
                source.Slice(i, available).CopyTo(output.AsSpan(w));
                i = Math.Min(i + n, source.Length);
                w += take;
            }
            else
            {
                int n = (length ^ 0xFF) + 2;
                if (i >= source.Length) break;
                byte v = source[i++];
                int take = Math.Min(n, N - w);
                output.AsSpan(w, take).Fill(v);
                w += take;
            }
        }
        return output;
    }

    private static string DecodeAnsi(ReadOnlySpan<byte> raw)
    {
        if (raw.IsEmpty) return "";
        try { return new UTF8Encoding(false, true).GetString(raw); }
        catch (DecoderFallbackException) { }
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            int codePage = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            return Encoding.GetEncoding(codePage is 0 or 65001 or 1252 && raw.ToArray().Any(c => c >= 0x80) ? 932 : codePage).GetString(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return Encoding.Latin1.GetString(raw); }
    }

    private static uint U32(byte[] data, int offset)
    {
        if (offset < 0 || offset + 4 > data.Length) throw new InvalidDataException("SAI のデータが途切れています。");
        return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    }
}

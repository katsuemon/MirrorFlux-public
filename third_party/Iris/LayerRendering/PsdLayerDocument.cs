using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace LayerRendering;

public sealed partial class PsdLayerDocument : ILayerDocumentRenderer, ILayerThumbnailSource
{
    private sealed class Node
    {
        public string Name = "", Id = "", Blend = "norm";
        public int X, Y, W, H, Section, Opacity = 255, Fill = 255, Depth;
        public bool Visible, Clipped;
        public int RestrictedChannels;
        public int MaskDensity = 255;
        public double MaskFeather;
        public int MaskX, MaskY, MaskW, MaskH, MaskDefault = 255, MaskFlags;
        public byte[]? Pixels, Mask, LegacyEffects, GeneratedFillColor;
        public bool MaskLoaded;
        public (int Left,int Top,int Right,int Bottom)? MaskBounds;
        public string? Adjustment;
        public int AdjustmentValue;
        public byte[]? AdjustmentData;
        public Dictionary<string,object>? AdjustmentExtra;
        public byte[][]? AdjustmentTables;
        public byte[]? HueTable, HueGrayTable, GradientMap;
        public int[]? Mixer, BlackWhite;
        public double[]? FilterContributions;
        public (double Hue, double Saturation, double Lightness)[]? HueRanges;
        public readonly List<Overlay> Overlays = new();
        public readonly List<GradientOverlay> Gradients = new();
        public readonly List<PatternOverlay> Patterns = new();
        public Overlay? ColorOverlay => Overlays.FirstOrDefault();
        public byte[]? EffectsData;
        public bool MultipleEffects;
        public readonly List<Shadow> Shadows = new();
        public readonly List<Shadow> InnerEffects = new();
        public readonly List<StrokeEffect> Strokes = new();
        public readonly List<SatinEffect> Satins = new();
        public BevelEffect? Bevel;
        public bool ModernEffects, CachedVectorShape, HasVectorMask;
        public bool TransparencyShapes=true;
        public double[]? ShapeBounds;
        public byte[]? VectorData;
        public VectorMask? VectorCoverage;
        public bool HasRenderMask => Mask is not null || VectorCoverage is not null;
        public bool Opaque;
        public long ChannelPosition;
        public bool Loaded;
        public string? CompositeKey;
        public Surface? Composite;
        public int PixelX, PixelY, PixelW, PixelH, LoadX, LoadY, LoadW, LoadH;
        public readonly List<(short Id, long Length)> Channels = new();
        public readonly List<Node> Children = new();
    }
    private readonly List<Node> _roots = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private byte[]? _icc;
    private double _dpiX = 72, _dpiY = 72;
    private double _globalLightAngle = 120, _globalLightAltitude = 30;
    private bool _disposed;
    private Stream? _source;
    private System.Buffers.ArrayPool<byte>? _groupBuffers;
    private bool _psb;
    private int _colorMode;
    private readonly LinkedList<Node> _pixelCache = new();
    private long _pixelCacheBytes;
    private readonly LinkedList<Node> _compositeCache = new();
    private long _compositeCacheBytes;
    private readonly Dictionary<string, byte[]> _renderCache = new();
    private readonly Queue<string> _cacheOrder = new();
    private long _cachedBytes;
    private readonly Dictionary<int,(string Key,byte[] Pixels)> _rootCheckpoints=new();
    private const long CacheLimit = 192L * 1024 * 1024;
    public bool HasApproximateAdjustments { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public IReadOnlyList<LayerInfo> Layers { get; private set; } = Array.Empty<LayerInfo>();
    private PsdLayerDocument() { }

    public static Task<PsdLayerDocument> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        OpenAsync(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.RandomAccess), cancellationToken);

    public static Task<PsdLayerDocument> OpenAsync(Func<Stream> openSource, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var document = new PsdLayerDocument();
        var stream = openSource();
        document._source = stream;
        try { document.Read(stream, cancellationToken); return document; }
        catch { stream.Dispose(); throw; }
    }, cancellationToken);

    // 16/32-bit files keep their layers in an Lr16/Lr32 block and leave the usual layer info empty.
    private static bool HasDeepLayers(Reader r, long layerEnd, long sectionEnd, bool psb)
    {
        r.Position = layerEnd;
        if (sectionEnd - r.Position < 4) return false;
        r.Skip(r.U32());
        while (sectionEnd - r.Position >= 12)
        {
            string signature = r.Text(4), key = r.Text(4);
            if (signature is not ("8BIM" or "8B64") || key is "Lr16" or "Lr32" or "Layr") return true;
            bool big = signature == "8B64" || psb && key is "LMsk" or "Mt16" or "Mt32" or "Mtrn" or "Alph" or "FMsk" or "lnk2" or "FEid" or "FXid" or "PxSD";
            long length = r.Length(big);
            r.Skip(length);
            r.Position = Math.Min(sectionEnd, r.Position + (4 - length % 4) % 4);
        }
        return false;
    }

    private void Read(Stream stream, CancellationToken token)
    {
        var r = new Reader(stream);
        if (r.Text(4) != "8BPS") throw new InvalidDataException("PSD/PSBの署名が不正です。");
        int version = r.U16();
        if (version is not (1 or 2)) throw new NotSupportedException("PSD/PSBのバージョンが未対応です。");
        bool psb = version == 2; _psb = psb;
        r.Skip(6); r.U16(); Height = r.I32(); Width = r.I32();
        ValidateSize(Width, Height);
        _groupBuffers = System.Buffers.ArrayPool<byte>.Create(Math.Max(16, checked(Width * Height * 4)), 2);
        if (Width == 0 || Height == 0) throw new InvalidDataException("PSDキャンバスが空です。");
        int depth = r.U16(), mode = r.U16(); _colorMode = mode;
        r.Skip(r.U32());
        long resourcesEnd = r.End(r.U32());
        while (r.Position < resourcesEnd)
        {
            if (r.Text(4) != "8BIM") throw new InvalidDataException("PSDリソース署名が不正です。");
            int id = r.U16(), name = r.Byte(); r.Skip(name); if ((name + 1) % 2 != 0) r.Skip(1);
            long size = r.U32(), end = r.End(size);
            if (id == 1037 && size == 4) _globalLightAngle = r.I32();
            else if (id == 1049 && size == 4) _globalLightAltitude = r.I32();
            else if (id == 1039) _icc = r.Bytes(checked((int)size));
            else if (id == 1005 && size >= 16)
            {
                _dpiX = r.U32() / 65536.0; r.Skip(4); _dpiY = r.U32() / 65536.0;
            }
            r.Position = end; r.Skip(size & 1);
        }
        if (r.Position != resourcesEnd) throw new InvalidDataException("PSDリソース境界が不正です。");
        long sectionEnd = r.End(r.Length(psb));
        if (r.Position == sectionEnd) throw new NoLayersException();
        long layerEnd = r.End(r.Length(psb));
        if (layerEnd > sectionEnd) throw new InvalidDataException("PSDレイヤー領域が不正です。");
        // A flattened image can still have this section (global mask or extra blocks only), with no layer records.
        int count = layerEnd - r.Position < 2 ? 0 : Math.Abs((int)r.I16());
        if (count == 0 && (depth == 8 || !HasDeepLayers(r, layerEnd, sectionEnd, psb))) throw new NoLayersException();
        if (depth != 8 || mode is not (1 or 3)) throw new NotSupportedException("単体レイヤー合成は現在8-bit RGB／グレースケールに対応しています。");
        var records = new List<Node>(count);
        var unsupported = new HashSet<string>();
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var n = new Node();
            n.Y = r.I32(); n.X = r.I32(); int bottom = r.I32(), right = r.I32();
            n.W = checked(right - n.X); n.H = checked(bottom - n.Y); ValidateChannelDimensions(n.W, n.H);
            int channels = r.U16();
            for (int c = 0; c < channels; c++) n.Channels.Add((r.I16(), r.Length(psb)));
            if (r.Text(4) != "8BIM") throw new InvalidDataException("PSDレイヤー署名が不正です。");
            n.Blend = r.Text(4); n.Opacity = r.Byte(); n.Clipped = r.Byte() != 0; n.Visible = (r.Byte() & 2) == 0; r.Byte();
            long extraEnd = r.End(r.U32());
            if (extraEnd > layerEnd) throw new InvalidDataException("PSDレイヤー追加情報が領域外です。");
            long maskSize = r.U32(), maskEnd = r.End(maskSize);
            if (maskSize > 0)
            {
                if (maskSize < 18) throw new InvalidDataException("マスク情報が不正です。");
                n.MaskY = r.I32(); n.MaskX = r.I32(); n.MaskH = checked(r.I32() - n.MaskY); n.MaskW = checked(r.I32() - n.MaskX);
                ValidateChannelDimensions(n.MaskW, n.MaskH);
                n.MaskDefault = r.Byte(); n.MaskFlags = r.Byte();
                n.Mask = Array.Empty<byte>();
                if ((n.MaskFlags & 16) != 0)
                {
                    int parameters = r.Byte();
                    if ((parameters & 1) != 0) n.MaskDensity = r.Byte();
                    if ((parameters & 2) != 0)
                    {
                        n.MaskFeather = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(r.Bytes(8)));
                        if (!double.IsFinite(n.MaskFeather) || n.MaskFeather is < 0 or > 1000)
                            throw new InvalidDataException("マスクのぼかし半径が不正です。");
                    }
                    if ((parameters & 12) != 0) unsupported.Add("ベクトルマスクの濃度／ぼかし");
                    if (r.Position > maskEnd) throw new InvalidDataException("マスクパラメーターの長さが不正です。");
                }
            }
            r.Position = maskEnd;
            var ranges = r.Bytes(checked((int)r.U32()));
            for (int b = 0; b < ranges.Length; b++) if (ranges[b] != (b % 4 < 2 ? 0 : 255)) unsupported.Add("ブレンド条件");
            int nameLength = r.Byte(); n.Name = Encoding.Latin1.GetString(r.Bytes(nameLength)); r.Skip((4 - (nameLength + 1) % 4) % 4);
            while (r.Position + 12 <= extraEnd)
            {
                string signature = r.Text(4), key = r.Text(4);
                if (signature is not ("8BIM" or "8B64")) throw new InvalidDataException("PSD追加情報が不正です。");
                bool big = psb && new[] { "LMsk", "Lr16", "Lr32", "Layr", "Mt16", "Mt32", "Mtrn", "Alph", "FMsk", "lnk2", "FEid", "FXid", "PxSD" }.Contains(key);
                long size = r.Length(big), end = r.End(size);
                if (end > extraEnd) throw new InvalidDataException("PSD追加情報の長さが不正です。");
                if (key == "luni") { int length = checked((int)r.U32()); if (length * 2L > end - r.Position) throw new InvalidDataException(); n.Name = Encoding.BigEndianUnicode.GetString(r.Bytes(checked(length * 2))); }
                else if (key is "lsct" or "lsdk") { n.Section = r.I32(); if (size >= 12) { r.Skip(4); n.Blend = r.Text(4); } }
                else if (key == "iOpa") n.Fill = r.Byte();
                else if (key == "brst")
                {
                    if (size % 4 != 0) throw new InvalidDataException("チャンネル制限の長さが不正です。");
                    while (r.Position < end)
                    {
                        int channel = r.I32();
                        if (channel is >= 0 and < 3) n.RestrictedChannels |= 1 << channel;
                    }
                }
                else if (key == "tsly") n.TransparencyShapes = r.Byte()!=0;
                else if (key == "clbl" && r.Byte() == 0) unsupported.Add("クリッピングの個別ブレンド");
                else if (key == "knko") { if (r.Byte() != 0) unsupported.Add("ノックアウト"); }
                else if (key == "nvrt") n.Adjustment = key;
                else if (key is "post" or "thrs") { n.Adjustment = key; n.AdjustmentValue = r.U16(); }
                else if (key == "SoCo")
                {
                    var descriptor=PsdDescriptor.ReadAdjustment(r.Bytes(checked((int)size)));
                    if(n.W==0||n.H==0||!n.Channels.Any(c=>c.Id==0&&c.Length>2))
                    {
                        if(descriptor.GetValueOrDefault("Clr ") is not Dictionary<string,object> color||!color.ContainsKey("Rd  "))unsupported.Add("RGB以外の塗りつぶし");
                        else { n.GeneratedFillColor=new[]{"Rd  ","Grn ","Bl  "}.Select(c=>AByte(Convert.ToDouble(color[c]))).ToArray();n.X=n.Y=0;n.W=Width;n.H=Height; }
                    }
                    else n.CachedVectorShape=true;
                }
                else if (key == "GdFl") { if(!n.Channels.Any(c=>c.Id==0&&c.Length>2)||n.W==0||n.H==0) unsupported.Add("保存画像のないグラデーション塗り"); else n.CachedVectorShape=true; }
                else if (key is "blwh" or "mixr" or "grdm" or "hue2" or "levl" or "curv" or "expA" or "blnc" or "selc" or "phfl" or "brit" or "vibA") { n.Adjustment=key; n.AdjustmentData=r.Bytes(checked((int)size)); }
                else if (key == "CgEd") n.AdjustmentExtra=PsdDescriptor.ReadAdjustment(r.Bytes(checked((int)size)));
                else if (key is "lfx2" or "lmfx") { if (key == "lmfx" || !n.MultipleEffects) n.EffectsData = r.Bytes(checked((int)size)); if (key == "lmfx") n.MultipleEffects = true; n.ModernEffects = true; }
                else if (key == "lrFX") n.LegacyEffects = r.Bytes(checked((int)size));
                else if (key == "vscg") n.CachedVectorShape = true;
                else if (key is "vmsk" or "vsms") { n.HasVectorMask = true; n.VectorData = r.Bytes(checked((int)size)); n.ShapeBounds = ReadVectorBounds(n.VectorData); }
                else if (key is "SoCo" or "GdFl" or "PtFl" or "brit" or "levl" or "curv" or "expA" or "vibA" or "hue " or "hue2" or "blnc" or "blwh" or "phfl" or "mixr" or "clrL" or "nvrt" or "post" or "thrs" or "grdm" or "selc" or "knko") unsupported.Add(key);
                r.Position = end; r.Skip(size & 1);
            }
            if (r.Position > extraEnd) throw new InvalidDataException("PSDレイヤー情報境界が不正です。");
            r.Position = extraEnd;
            if (!SupportedBlend(n.Blend)) unsupported.Add("描画モード " + n.Blend);
            if (n.Section is < 0 or > 3) throw new NotSupportedException("PSDグループ種別が未対応です。");
            if (n.Section is 1 or 2 && n.Clipped && n.Blend == "pass") unsupported.Add("クリッピングされたパススルーグループ");
            if (n.LegacyEffects is not null && !n.ModernEffects) ReadLegacyEffects(n, n.LegacyEffects);
            n.LegacyEffects = null;
            if (n.EffectsData is not null) { ReadEffects(n, n.EffectsData); n.EffectsData = null; }
            if (n.Adjustment == "thrs" && n.AdjustmentValue is < 1 or > 255) throw new InvalidDataException("2階調化のしきい値が不正です。");
            if (n.Adjustment == "post" && n.AdjustmentValue is < 2 or > 255) throw new InvalidDataException("ポスタリゼーションの階調数が不正です。");
            if ((n.ColorOverlay is not null || n.Gradients.Count > 0 || n.Patterns.Count > 0) && (n.Section != 0 || n.Adjustment is not null || n.Blend != "norm")) unsupported.Add("グループ／塗り変更／調整レイヤーへのカラーオーバーレイ");
            // A rendered user-mask channel can include the vector mask already.
            if (n.CachedVectorShape || n.Mask is not null && n.Channels.Any(c => c.Id == -2 && c.Length > 2) &&
                ((n.MaskFlags & 8) != 0 || n.Channels.Any(c => c.Id == -3))) n.VectorData = null;
            if (n.Section is 1 or 2 && n.Blend=="pass" && (n.InnerEffects.Count>0 || n.Strokes.Count>0 || n.Satins.Count>0 || n.Bevel is not null)) unsupported.Add("パススルーグループのレイヤー効果");
            if(n.AdjustmentData is not null) { PrepareAdjustment(n); if(n.Adjustment!="curv") HasApproximateAdjustments=true; }
            records.Add(n);
        }
        if (unsupported.Count > 0) throw new NotSupportedException("単体合成で未対応の機能があります: " + string.Join(", ", unsupported));
        foreach (var n in records)
        {
            n.ChannelPosition = r.Position;
            foreach (var channel in n.Channels)
            {
                long end = r.End(channel.Length);
                if (end > layerEnd) throw new InvalidDataException("PSDチャンネル境界が不正です。");
                r.Position = end;
            }
        }
        ReadGlobalPatterns(r, layerEnd, sectionEnd, psb, token);
        var stack = new Stack<List<Node>>(); stack.Push(_roots);
        foreach (var n in records.AsEnumerable().Reverse())
        {
            if (n.Section == 3) { if (stack.Count <= 1) throw new InvalidDataException("グループ境界が不正です。"); stack.Pop(); continue; }
            var parent = stack.Peek(); n.Id = stack.Count == 1 ? parent.Count.ToString() : "";
            parent.Add(n);
            if (n.Section is 1 or 2) stack.Push(n.Children);
        }
        if (stack.Count != 1) throw new InvalidDataException("グループが閉じられていません。");
        var infos = new List<LayerInfo>();
        void Walk(List<Node> nodes, string prefix, int level)
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i]; n.Id = prefix + i; n.Depth = level;
                infos.Add(new(n.Id, n.Name, level, n.Section is 1 or 2, n.Visible, n.Opacity * 100.0 / 255, n.Blend.Trim(), n.Mask is not null, (n.MaskFlags & 2) == 0, n.HasVectorMask, n.Overlays.Count + n.Gradients.Count + n.Patterns.Count + n.Shadows.Count + n.InnerEffects.Count + n.Strokes.Count + n.Satins.Count > 0 || n.Bevel is not null, n.Clipped, n.Adjustment is not null));
                Walk(n.Children, n.Id + "/", level + 1);
            }
        }
        Walk(_roots, "", 0); Layers = infos.AsReadOnly();
    }

    private static byte[] ReadChannel(Reader r, int w, int h, bool psb, long end, CancellationToken token, byte[]? buffer = null)
    {
        int size = checked(w * h);
        var result = buffer ?? new byte[size];
        int compression = r.U16();
        if (compression == 0) r.Read(result.AsSpan(0, size));
        else if (compression == 1)
        {
            var lengths = new int[h];
            var table = r.Bytes(checked(h * (psb ? 4 : 2)));
            int maximum = 0;
            for (int y = 0; y < h; y++)
            {
                lengths[y] = psb ? checked((int)BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(y * 4))) : BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(y * 2));
                maximum = Math.Max(maximum, lengths[y]);
            }
            var packed = System.Buffers.ArrayPool<byte>.Shared.Rent(maximum);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    token.ThrowIfCancellationRequested();
                    int packedLength = lengths[y];
                    if (packedLength > end - r.Position) throw new InvalidDataException("RLE行長が不正です。");
                    r.Read(packed.AsSpan(0, packedLength)); int input = 0, output = y * w, limit = output + w;
                    while (input < packedLength)
                    {
                        int code = (sbyte)packed[input++];
                        if (code == -128) continue;
                        int length = code >= 0 ? code + 1 : 1 - code;
                        if (output + length > limit || input + (code >= 0 ? length : 1) > packedLength) throw new InvalidDataException("RLEデータが不正です。");
                        if (code >= 0) { packed.AsSpan(input, length).CopyTo(result.AsSpan(output)); input += length; }
                        else result.AsSpan(output, length).Fill(packed[input++]);
                        output += length;
                    }
                    if (output != limit) throw new InvalidDataException("RLE行が不足しています。");
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(packed); }
        }
        else if (compression is 2 or 3)
        {
            using var packed = r.OpenChannel(end);
            using var zip = new ZLibStream(packed, CompressionMode.Decompress);
            zip.ReadExactly(result.AsSpan(0, size));
            if (compression == 3) for (int y = 0; y < h; y++) { token.ThrowIfCancellationRequested(); for (int x = 1; x < w; x++) result[y * w + x] = unchecked((byte)(result[y * w + x] + result[y * w + x - 1])); }
        }
        else throw new NotSupportedException("PSDチャンネル圧縮形式が未対応です。");
        return result;
    }

    public async Task<RenderedLayerImage> RenderAsync(IReadOnlyDictionary<string, bool> visibility, CancellationToken cancellationToken = default)
    {
        var states = visibility.ToDictionary(p => p.Key, p => p.Value);
        var ids = Layers.Select(l => l.Id).ToHashSet();
        if (states.Keys.Any(id => !ids.Contains(id))) throw new ArgumentException("存在しないレイヤーIDです。", nameof(visibility));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            string key = string.Concat(Layers.Select(l => (states.TryGetValue(l.Id, out var value) ? value : l.Visible) ? '1' : '0'));
            if (_renderCache.TryGetValue(key, out var cached))
                return new RenderedLayerImage(cached, Width, Height, _dpiX, _dpiY, _icc);
            return await Task.Run(() =>
            {
                var updated=RenderChangedRegion(key,states,cancellationToken);
                var canvas = new Surface(0, 0, Width, Height, updated ?? new byte[checked(Width * Height * 4)]);
                if(updated is null)RenderNodes(_roots, canvas, states, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (canvas.Pixels.LongLength <= CacheLimit)
                {
                    while (_cacheOrder.Count > 0 && (_renderCache.Count >= 2 || _cachedBytes + canvas.Pixels.LongLength > CacheLimit))
                    {
                        string oldest = _cacheOrder.Dequeue(); _cachedBytes -= _renderCache[oldest].LongLength; _renderCache.Remove(oldest);
                    }
                    _renderCache.Add(key, canvas.Pixels); _cacheOrder.Enqueue(key); _cachedBytes += canvas.Pixels.LongLength;
                }
                return new RenderedLayerImage(canvas.Pixels, Width, Height, _dpiX, _dpiY, _icc);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private sealed record Surface(int X, int Y, int W, int H, byte[] Pixels, bool Opaque = false)
    {
        public int ContentLeft = W, ContentTop = H, ContentRight, ContentBottom;
        public IReadOnlyList<Surface>? Behind;
        public string EffectBlend = "norm";
        public byte[]? FillShapeAlpha;
        public int BlendFill=255;
        public bool TransparencyShapes=true;
        public long ByteLength => Pixels.LongLength + (Behind?.Sum(surface => surface.ByteLength) ?? 0);
    }
    private bool Visible(Node n, Dictionary<string, bool> states) => states.TryGetValue(n.Id, out var value) ? value : n.Visible;
    private void RenderNodes(List<Node> nodes, Surface target, Dictionary<string, bool> states, CancellationToken token)
    {
        bool checkpointRoot=ReferenceEquals(nodes,_roots)&&target.X==0&&target.Y==0&&target.W==Width&&target.H==Height&&target.Pixels.LongLength<=128L*1024*1024/3;
        var checkpointIndices=checkpointRoot?nodes.Select((node,index)=>(node,index)).Where(item=>!item.node.Clipped&&Visible(item.node,states)).Take(3).Select(item=>item.index).ToHashSet():null;
        int start=nodes.Count-1;
        if(checkpointRoot)
        {
            foreach(int index in _rootCheckpoints.Keys.OrderBy(index=>index))
            {
                if(nodes[index].Clipped)continue;
                string prefix=CompositionKey(nodes,index+1,nodes.Count-1,target,states);
                if(_rootCheckpoints.TryGetValue(index,out var saved)&&saved.Key==prefix)
                {
                    saved.Pixels.CopyTo(target.Pixels,0);start=index;target.ContentLeft=target.ContentTop=0;target.ContentRight=target.W;target.ContentBottom=target.H;break;
                }
            }
        }
        for (int i = start; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested(); var n = nodes[i];
            if(checkpointIndices?.Contains(i)==true)
            {
                string prefix=CompositionKey(nodes,i+1,nodes.Count-1,target,states);
                if(!_rootCheckpoints.TryGetValue(i,out var saved)||saved.Key!=prefix)
                {
                    if(!_rootCheckpoints.ContainsKey(i)&&_rootCheckpoints.Count>=3)_rootCheckpoints.Remove(_rootCheckpoints.Keys.Max());
                    _rootCheckpoints[i]=(prefix,(byte[])target.Pixels.Clone());
                }
            }
            if (n.Clipped) continue;
            int lastClip = i;
            while (lastClip > 0 && nodes[lastClip - 1].Clipped) lastClip--;
            if (!Visible(n, states)) { i = lastClip; continue; }
            if (n.Section is 1 or 2 || n.Adjustment is not null) LoadPixels(n, token);
            if (n.Adjustment is not null)
            {
                if (lastClip == i) ApplyAdjustment(n, target, token);
                else
                {
                    byte[]? before = !n.HasRenderMask && n.RestrictedChannels == 0 && n.Opacity == 255 && n.Fill == 255 ? null : (byte[])target.Pixels.Clone();
                    ApplyAdjustment(n, target, token, fullStrength:true);
                    for (int c=i-1;c>=lastClip;c--)
                    {
                        var clipped=nodes[c];
                        if (!Visible(clipped,states)) continue;
                        if (clipped.Adjustment is not null)
                        {
                            LoadPixels(clipped,token);
                            ApplyAdjustment(clipped,target,token);
                        }
                        else if (Raster(clipped,states,token,target) is {} surface)
                            Blend(target,surface,clipped.Blend,clipped.Opacity,true,token,clipped.RestrictedChannels);
                    }
                    if (before is not null) Crossfade(target,before,n,token);
                }
                i=lastClip;
                continue;
            }
            if (n.Section is 1 or 2 && n.Blend == "pass" && lastClip == i)
            {
                var before = !n.HasRenderMask && n.RestrictedChannels == 0 && n.Opacity == 255 && n.Fill == 255 ? null : (byte[])target.Pixels.Clone();
                if (n.Shadows.Count > 0)
                {
                    var styled = Raster(n, states, token, target);
                    if (styled?.Behind is {} effects)
                        foreach (var effect in effects) Blend(target,effect,effect.EffectBlend,255,false,token);
                }
                RenderNodes(n.Children, target, states, token);
                if (before is not null) Crossfade(target, before, n, token);
            }
            else
            {
                string compositionKey = CompositionKey(nodes, lastClip, i, target, states);
                Surface? source;
                if (n.CompositeKey == compositionKey && n.Composite is not null)
                {
                    source = n.Composite;
                    _compositeCache.Remove(n); _compositeCache.AddLast(n);
                }
                else
                {
                    source = Raster(n, states, token, target);
                    if (source is not null)
                    {
                        if (lastClip < i) source = source with { Pixels = (byte[])source.Pixels.Clone() };
                        for (int c = i - 1; c >= lastClip; c--)
                        {
                            if (!Visible(nodes[c], states)) continue;
                            if (nodes[c].Adjustment is not null) { LoadPixels(nodes[c], token); ApplyAdjustment(nodes[c], source, token); continue; }
                            var clip = Raster(nodes[c], states, token, source);
                            if (clip is not null) Blend(source, clip, nodes[c].Blend, nodes[c].Opacity, true, token,nodes[c].RestrictedChannels);
                        }
                        token.ThrowIfCancellationRequested();
                        CacheComposite(n, compositionKey, source);
                    }
                }
                if (source is not null) Blend(target, source, n.Blend == "pass" ? "norm" : n.Blend, n.Opacity, false, token,n.RestrictedChannels);
            }
            i = lastClip;
        }
    }
    private string CompositionKey(List<Node> nodes, int first, int last, Surface target, Dictionary<string, bool> states)
    {
        var key = new StringBuilder().Append(target.X).Append(',').Append(target.Y).Append(',').Append(target.W).Append(',').Append(target.H).Append(':');
        void Append(Node node)
        {
            key.Append(Visible(node, states) ? '1' : '0');
            foreach (var child in node.Children) Append(child);
        }
        for (int i = first; i <= last; i++) Append(nodes[i]);
        return key.ToString();
    }
    private void CacheComposite(Node node, string key, Surface surface)
    {
        if (surface.ByteLength > CacheLimit || ReferenceEquals(surface.Pixels, node.Pixels) && surface.Behind is null) return;
        if (node.Composite is not null)
        {
            _compositeCacheBytes -= node.Composite.ByteLength;
            _compositeCache.Remove(node);
        }
        while (_compositeCache.First is not null && _compositeCacheBytes + surface.ByteLength > CacheLimit)
        {
            var oldest = _compositeCache.First.Value; _compositeCache.RemoveFirst();
            _compositeCacheBytes -= oldest.Composite!.ByteLength;
            oldest.Composite = null; oldest.CompositeKey = null;
        }
        node.Composite = surface; node.CompositeKey = key;
        _compositeCacheBytes += surface.ByteLength; _compositeCache.AddLast(node);
    }
    private Surface? Raster(Node n, Dictionary<string, bool> states, CancellationToken token, Surface? region = null)
    {
        LoadPixels(n, token, n.Shadows.Count == 0 && n.Strokes.Count == 0 && n.InnerEffects.Count == 0 && n.Satins.Count == 0 && n.Bevel is null ? region : null);
        Surface surface;
        if (n.Section is 1 or 2)
        {
            int length = checked(Width * Height * 4);
            var working = _groupBuffers!.Rent(length);
            try
            {
                working.AsSpan(0, length).Clear();
                var full = new Surface(0, 0, Width, Height, working);
                RenderNodes(n.Children, full, states, token);
                surface = CropSurface(full, token);
            }
            finally { _groupBuffers!.Return(working); }
            if (surface.W == 0 || surface.H == 0) return null;
        }
        else
        {
            if (n.Pixels is null) return null;
            if (!n.HasRenderMask && n.Fill == 255 && n.ColorOverlay is null && n.Gradients.Count == 0 && n.Patterns.Count == 0 && n.Shadows.Count == 0 && n.InnerEffects.Count == 0 && n.Strokes.Count == 0 && n.Satins.Count == 0 && n.Bevel is null) return new(n.PixelX, n.PixelY, n.PixelW, n.PixelH, n.Pixels, n.Opaque) { TransparencyShapes=n.TransparencyShapes };
            surface = new(n.PixelX, n.PixelY, n.PixelW, n.PixelH, (byte[])n.Pixels.Clone());
        }
        surface.TransparencyShapes=n.TransparencyShapes;
        bool specialFill=n.Fill!=255 && FillSensitive(n.Blend) && n.Overlays.Count==0 && n.Gradients.Count==0 && n.Patterns.Count==0 && n.InnerEffects.Count==0 && n.Satins.Count==0 && n.Strokes.Count==0 && n.Bevel is null;
        if(specialFill)surface.BlendFill=n.Fill;
        byte[]? effectAlpha = n.Shadows.Count > 0 || n.InnerEffects.Count > 0 || n.Strokes.Count > 0 || n.Satins.Count > 0 || n.Bevel is not null || n.Fill != 255 && (n.Overlays.Count>0 || n.Gradients.Count>0 || n.Patterns.Count>0) ? new byte[surface.W * surface.H] : null;
        if(n.Fill!=255 && !specialFill && effectAlpha is not null) surface.FillShapeAlpha=effectAlpha;
        if (n.HasRenderMask || n.Fill != 255 || effectAlpha is not null)
        for (int y = 0; y < surface.H; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < surface.W; x++)
            {
                int p = (y * surface.W + x) * 4 + 3;
                int maskedAlpha = Mul(surface.Pixels[p], Mask(n, surface.X + x, surface.Y + y));
                if (effectAlpha is not null) effectAlpha[y * surface.W + x] = (byte)maskedAlpha;
                surface.Pixels[p] = specialFill?(byte)maskedAlpha:surface.FillShapeAlpha is null ? (byte)Mul(maskedAlpha, n.Fill) : maskedAlpha==0?(byte)0:(byte)n.Fill;
            }
        }
        foreach (var pattern in n.Patterns.AsEnumerable().Reverse()) ApplyPattern(n, pattern, surface, token);
        foreach (var gradient in n.Gradients.AsEnumerable().Reverse()) ApplyGradient(n, gradient, surface, token);
        foreach (var overlay in n.Overlays.AsEnumerable().Reverse()) ApplyOverlay(overlay, surface, token);
        if (effectAlpha is not null)
        {
            ApplySatin(n, surface, effectAlpha, token);
            ApplyInnerEffects(n, surface, effectAlpha, token);
            if (n.Shadows.Count > 0) surface = ApplyShadows(n, surface, effectAlpha, token);
            if(n.Bevel is not null)surface=ApplyBevel(n,surface,effectAlpha,token);
            if (n.Strokes.Count > 0) surface = ApplyStrokes(n, surface, effectAlpha, token);
        }
        if(surface.FillShapeAlpha is not null)
        {
            for(int i=0;i<surface.FillShapeAlpha.Length;i++)surface.Pixels[i*4+3]=(byte)Mul(surface.Pixels[i*4+3],surface.FillShapeAlpha[i]);
            surface.FillShapeAlpha=null;
        }
        return surface;
    }
    private static Surface CropSurface(Surface input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int left = input.ContentLeft, right = input.ContentRight, top = input.ContentTop, bottom = input.ContentBottom;
        if (right <= left || bottom <= top) return new(0, 0, 0, 0, Array.Empty<byte>());
        int width = right - left, height = bottom - top;
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++) Buffer.BlockCopy(input.Pixels, ((y + top) * input.W + left) * 4, pixels, y * width * 4, width * 4);
        return new(input.X + left, input.Y + top, width, height, pixels);
    }
    private static int Mask(Node n, int x, int y)
    {
        int vector = n.VectorCoverage?.At(x,y) ?? 255;
        if (n.Mask is null || (n.MaskFlags & 2) != 0) return vector;
        int mx = x - n.MaskX, my = y - n.MaskY;
        int value = mx >= 0 && my >= 0 && mx < n.MaskW && my < n.MaskH ? n.Mask[my * n.MaskW + mx] : n.MaskDefault;
        if ((n.MaskFlags & 4) != 0) value = 255 - value;
        return Mul(vector, 255 - Mul(255 - value, n.MaskDensity));
    }
    private static int Mul(int a, int b) => (a * b + 127) / 255;
    private static void RestoreRestrictedChannels(Surface target, byte[] before, int restricted, CancellationToken token)
    {
        Parallel.For(0,target.H,new ParallelOptions { CancellationToken=token, MaxDegreeOfParallelism=8 },y =>
        {
            for (int p=y*target.W*4,end=p+target.W*4;p<end;p+=4)
            {
                int alpha=target.Pixels[p+3], prior=before[p+3];
                for (int c=0;c<3;c++)
                    if ((restricted & (1<<c))!=0)
                        target.Pixels[p+c] = alpha==0 ? (byte)0 : (byte)Math.Min(255,(before[p+c]*prior+alpha/2)/alpha);
            }
        });
    }
    private static void Blend(Surface target, Surface source, string mode, int opacity, bool clipped, CancellationToken token, int restricted=0)
    {
        if (restricted!=0 && source.Behind is { Count: > 0 })
        {
            var backdrop=(byte[])target.Pixels.Clone();
            Blend(target,source,mode,opacity,clipped,token);
            RestoreRestrictedChannels(target,backdrop,restricted,token);
            return;
        }
        if (source.Behind is { Count: > 0 })
        {
            byte[]? before = opacity != 255 || mode != "norm" ? (byte[])target.Pixels.Clone() : null;
            foreach (var effect in source.Behind) Blend(target, effect, effect.EffectBlend, 255, clipped, token);
            BlendPixels(target, source, mode, 255, clipped, token, mode == "norm" ? null : before);
            if (before is not null && opacity != 255) Crossfade(target, before, new Node { Opacity = opacity }, token);
            return;
        }
        BlendPixels(target, source, mode, opacity, clipped, token, restricted:restricted);
    }
    private static void BlendPixels(Surface target, Surface source, string mode, int opacity, bool clipped, CancellationToken token, byte[]? originalBackdrop=null, int restricted=0)
    {
        int x0 = Math.Max(target.X, source.X), y0 = Math.Max(target.Y, source.Y);
        int x1 = Math.Min(target.X + target.W, source.X + source.W), y1 = Math.Min(target.Y + target.H, source.Y + source.H);
        if (x0 >= x1 || y0 >= y1) return;
        target.ContentLeft = Math.Min(target.ContentLeft, x0 - target.X);
        target.ContentTop = Math.Min(target.ContentTop, y0 - target.Y);
        target.ContentRight = Math.Max(target.ContentRight, x1 - target.X);
        target.ContentBottom = Math.Max(target.ContentBottom, y1 - target.Y);
        BlendTables.Values.TryGetValue(mode,out var blendTable);
        bool fillSensitive=FillSensitive(mode);
        Parallel.For(y0, y1, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) }, y =>
        {
            if (restricted==0 && source.Opaque && mode == "norm" && opacity == 255 && !clipped)
            {
                Buffer.BlockCopy(source.Pixels, ((y - source.Y) * source.W + x0 - source.X) * 4,
                    target.Pixels, ((y - target.Y) * target.W + x0 - target.X) * 4, Math.Max(0, x1 - x0) * 4);
                return;
            }
            Span<byte> blended=stackalloc byte[3];
            for (int x = x0; x < x1; x++)
            {
                int p = ((y - target.Y) * target.W + x - target.X) * 4, q = ((y - source.Y) * source.W + x - source.X) * 4;
                int sa = Mul(source.Pixels[q + 3], opacity), da = target.Pixels[p + 3];
                if (sa == 0 || clipped && da == 0) continue;
                if(mode=="diss") { if(DissolveThreshold(x,y)>=sa)continue;sa=255; }
                if (restricted==0 && mode == "norm" && sa == 255)
                {
                    target.Pixels[p] = source.Pixels[q]; target.Pixels[p + 1] = source.Pixels[q + 1]; target.Pixels[p + 2] = source.Pixels[q + 2];
                    if (!clipped) target.Pixels[p + 3] = 255;
                    continue;
                }
                int oa = clipped ? da : sa + Mul(da, 255 - sa);
                int blendAlpha=originalBackdrop?[p+3]??da;
                if(blendTable is not null)
                {
                    var backdrop=originalBackdrop??target.Pixels;
                    for(int c=0;c<3;c++)blended[c]=blendTable[backdrop[p+c]*256+source.Pixels[q+c]];
                }
                else BlendRgb((originalBackdrop??target.Pixels).AsSpan(p,3),source.Pixels.AsSpan(q,3),blended,mode);
                for (int c = 0; c < 3; c++)
                {
                    if ((restricted & (1<<c))!=0) continue;
                    int b = target.Pixels[p + c], s = source.Pixels[q + c], blend = blended[c];
                    if(fillSensitive && (source.BlendFill!=255 || !source.TransparencyShapes))
                    {
                        int amount=source.TransparencyShapes?sa:opacity,fill=source.TransparencyShapes?source.BlendFill:Mul(source.BlendFill,source.Pixels[q+3]);
                        int mixed=FilledBlend(b,s,mode,fill);
                        if(clipped)target.Pixels[p+c]=(byte)((b*(255-amount)+mixed*amount+127)/255);
                        else
                        {
                            long denominator=da*65025L+(long)amount*fill*(255-da);
                            long value=((long)(255-amount)*da*b+(long)amount*da*mixed)*255+(long)amount*fill*(255-da)*s;
                            target.Pixels[p+c]=denominator==0?(byte)0:(byte)Math.Clamp((value+denominator/2)/denominator,0,255);
                            oa=da+Mul(Mul(amount,fill),255-da);
                        }
                        continue;
                    }
                    if(clipped || da==255&&blendAlpha==255)
                    {
                        target.Pixels[p+c]=(byte)((b*(255-sa)+blend*sa+127)/255);
                        continue;
                    }
                    long numerator = clipped ? (long)(255 - sa) * b + (long)sa * blend :
                        ((long)(255 - sa) * da * b + (long)sa * ((255 - blendAlpha) * s + blendAlpha * blend));
                    long divisor = clipped ? 255 : (long)sa * 255 + (long)(255 - sa) * da;
                    target.Pixels[p + c] = (byte)Math.Clamp((numerator + divisor / 2) / divisor, 0, 255);
                }
                if (restricted!=0 && !clipped)
                {
                    if (fillSensitive && (source.BlendFill!=255 || !source.TransparencyShapes))
                    {
                        int amount=source.TransparencyShapes?sa:opacity, fill=source.TransparencyShapes?source.BlendFill:Mul(source.BlendFill,source.Pixels[q+3]);
                        oa=da+Mul(Mul(amount,fill),255-da);
                    }
                    if (oa!=da)
                        for (int c=0;c<3;c++)
                            if ((restricted & (1<<c))!=0) target.Pixels[p+c]=oa==0?(byte)0:(byte)((target.Pixels[p+c]*da+oa/2)/oa);
                }
                target.Pixels[p + 3] = (byte)oa;
            }
        });
    }
    private static void Crossfade(Surface target, byte[] before, Node n, CancellationToken token)
    {
        for (int y = 0; y < target.H; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < target.W; x++)
            {
                int p = (y * target.W + x) * 4, a = Mul(Mul(n.Opacity, n.Fill), Mask(n, target.X + x, target.Y + y));
                int oldAlpha = before[p + 3], newAlpha = target.Pixels[p + 3];
                int denominator = oldAlpha * (255 - a) + newAlpha * a;
                for (int c = 0; c < 3; c++) target.Pixels[p + c] = denominator == 0 ? (byte)0 : (byte)(((long)before[p + c] * oldAlpha * (255 - a) + (long)target.Pixels[p + c] * newAlpha * a + denominator / 2) / denominator);
                target.Pixels[p + 3] = (byte)((denominator + 127) / 255);
            }
        }
        if (n.RestrictedChannels!=0) RestoreRestrictedChannels(target,before,n.RestrictedChannels,token);
    }
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; _roots.Clear(); _patterns.Clear(); _icc = null; _renderCache.Clear(); _rootCheckpoints.Clear(); _cacheOrder.Clear(); _cachedBytes = 0; _pixelCache.Clear(); _pixelCacheBytes = 0; _compositeCache.Clear(); _compositeCacheBytes = 0; _source?.Dispose(); _source = null; _groupBuffers = null; _channelBuffer = Array.Empty<byte>(); } finally { _gate.Release(); }
    }
    private static void ValidateChannelDimensions(int width, int height)
    {
        if (width < 0 || height < 0 || width > 300000 || height > 300000)
            throw new InvalidDataException("PSDチャンネル寸法が範囲外です。");
    }
    private static void ValidateSize(int w, int h)
    {
        if (w < 0 || h < 0 || (long)w * h > 150_000_000) throw new NotSupportedException("レイヤー寸法が不正または単体合成の上限を超えています。");
    }
    private sealed class ChannelStream(Stream source, long end) : Stream
    {
        public override int Read(Span<byte> buffer)
        {
            long remaining=end-source.Position;
            if (remaining<0) throw new InvalidDataException("PSDチャンネル境界が不正です。");
            return source.Read(buffer[..(int)Math.Min(buffer.Length,remaining)]);
        }
        public override int Read(byte[] buffer,int offset,int count) => Read(buffer.AsSpan(offset,count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset,SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
        public override void Write(byte[] buffer,int offset,int count) => throw new NotSupportedException();
    }
    private sealed class Reader(Stream stream)
    {
        public long Position { get => stream.Position; set { if (value < 0 || value > stream.Length) throw new InvalidDataException("PSD領域がファイル外です。"); stream.Position = value; } }
        public long End(long length) { if (length < 0 || length > stream.Length - Position) throw new InvalidDataException("PSD領域長が不正です。"); return Position + length; }
        public Stream OpenChannel(long end) => new ChannelStream(stream, end);
        public void Skip(long length) => Position = End(length);
        public int Byte() { int b = stream.ReadByte(); if (b < 0) throw new EndOfStreamException(); return b; }
        public byte[] Bytes(int n) { End(n); var data = new byte[n]; Read(data); return data; }
        public void Read(Span<byte> bytes) => stream.ReadExactly(bytes);
        public ushort U16() { Span<byte> b = stackalloc byte[2]; Read(b); return BinaryPrimitives.ReadUInt16BigEndian(b); }
        public short I16() => unchecked((short)U16());
        public uint U32() { Span<byte> b = stackalloc byte[4]; Read(b); return BinaryPrimitives.ReadUInt32BigEndian(b); }
        public int I32() => unchecked((int)U32());
        public long Length(bool big) { if (!big) return U32(); Span<byte> b = stackalloc byte[8]; Read(b); return checked((long)BinaryPrimitives.ReadUInt64BigEndian(b)); }
        public string Text(int n) => Encoding.ASCII.GetString(Bytes(n));
    }
}

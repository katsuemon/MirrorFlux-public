using Microsoft.Data.Sqlite;

namespace LayerRendering;

/// <summary>Straight (non-premultiplied) RGBA pixels of one layer, placed at (X, Y) on the canvas.</summary>
internal sealed class PaintRaster(int x, int y, int width, int height, byte[] rgba)
{
    public int X { get; } = x;
    public int Y { get; } = y;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Rgba { get; } = rgba;
}

/// <summary>Layer mask: 255 shows the layer, 0 hides it. Outside the rectangle <see cref="Default"/> applies.</summary>
internal sealed class PaintMask(int x, int y, int width, int height, byte[] values, byte fallback)
{
    public int X { get; } = x;
    public int Y { get; } = y;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Values { get; } = values;
    public byte Default { get; } = fallback;

    public byte At(int x, int y)
    {
        x -= X; y -= Y;
        return (uint)x < (uint)Width && (uint)y < (uint)Height ? Values[y * Width + x] : Default;
    }
}

internal sealed class PaintLayer
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Visible { get; set; } = true;
    public double Opacity { get; set; } = 1;
    /// <summary>Photoshop blend key ("norm", "mul ", "scrn", …).</summary>
    public string Blend { get; set; } = "norm";
    public bool IsGroup { get; set; }
    public bool PassThrough { get; set; }
    public bool Clipped { get; set; }
    /// <summary>Children, bottom to top.</summary>
    public List<PaintLayer> Children { get; } = new();
    public PaintRaster? Pixels { get; set; }
    public PaintMask? Mask { get; set; }
}

/// <summary>
/// Layered document read from PaintTool SAI (.sai), SAI Ver.2 (.sai2) or CLIP STUDIO PAINT (.clip), composited in memory.
/// The format readers are C# ports of GrazySAI (MIT, (c) 2026 grazyping) and clipfile-rs (MIT, (c) 2026 Aodaruma);
/// see GrazySAI-LICENSE.txt and clipfile-rs-LICENSE.txt (embedded in this assembly).
/// </summary>
public sealed class PaintLayerDocument : ILayerDocumentRenderer, ILayerThumbnailSource
{
    private readonly List<PaintLayer> _roots;
    private readonly double _dpi;
    private readonly byte[]? _background;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, PaintLayer> _byId = new();
    private readonly Dictionary<string, (Plane Plane, long Used)> _groupCache = new();
    private long _groupCacheBytes, _groupCacheClock;
    private const long GroupCacheLimit = 384L << 20;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public IReadOnlyList<LayerInfo> Layers { get; }
    /// <summary>Notes about content shown approximately or skipped.</summary>
    public IReadOnlyList<string> Warnings { get; }

    internal PaintLayerDocument(int width, int height, double dpi, List<PaintLayer> roots, IReadOnlyList<string> warnings, byte[]? background = null)
    {
        if (width < 1 || height < 1 || (long)width * height > 1L << 28) throw new InvalidDataException("キャンバスの大きさが正しくありません。");
        Width = width; Height = height; _dpi = dpi is > 1 and < 10000 ? dpi : 72; _roots = roots; Warnings = warnings; _background = background;
        var infos = new List<LayerInfo>();
        int next = 0;
        void Walk(List<PaintLayer> nodes, int depth)
        {
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                var node = nodes[i];
                node.Id = (next++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                _byId[node.Id] = node;
                infos.Add(new LayerInfo(node.Id, node.Name, depth, node.IsGroup, node.Visible, node.Opacity,
                    node.PassThrough ? "pass" : node.Blend.Trim(), HasMask: node.Mask is not null, IsClipped: node.Clipped));
                if (node.IsGroup) Walk(node.Children, depth + 1);
            }
        }
        Walk(roots, 0);
        Layers = infos;
    }

    public static bool Supports(string extension) =>
        extension.Equals(".sai", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".sai2", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".clip", StringComparison.OrdinalIgnoreCase);

    public static async Task<PaintLayerDocument> OpenAsync(Func<Stream> open, string extension, CancellationToken cancellationToken = default)
    {
        var data = await Task.Run(() => ReadAll(open, cancellationToken), cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => Open(data, extension, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public static Task<PaintLayerDocument> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        OpenAsync(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan), Path.GetExtension(path), cancellationToken);

    public static PaintLayerDocument Open(byte[] data, string extension, CancellationToken cancellationToken = default)
    {
        if (extension.Equals(".clip", StringComparison.OrdinalIgnoreCase)) return ClipLayerReader.Read(data, cancellationToken);
        if (extension.Equals(".sai2", StringComparison.OrdinalIgnoreCase) || Sai2LayerReader.IsSai2(data)) return Sai2LayerReader.Read(data, cancellationToken);
        if (extension.Equals(".sai", StringComparison.OrdinalIgnoreCase)) return SaiLayerReader.Read(data, cancellationToken);
        throw new NotSupportedException("対応していないレイヤー形式です。");
    }

    /// <summary>
    /// The finished picture for ordinary display. SAI Ver.2 stores one (the "intg" block); for SAI the layers are composited.
    /// CLIP is shown from its stored preview elsewhere.
    /// </summary>
    public static RenderedLayerImage RenderFlattened(byte[] data, string extension, CancellationToken cancellationToken = default)
    {
        if (extension.Equals(".sai2", StringComparison.OrdinalIgnoreCase) || Sai2LayerReader.IsSai2(data))
        {
            var flat = Sai2LayerReader.TryReadFlattened(data, cancellationToken);
            if (flat is not null) return flat;
        }
        var document = Open(data, extension, cancellationToken);
        return document.Render(new Dictionary<string, bool>(), cancellationToken);
    }

    private static byte[] ReadAll(Func<Stream> open, CancellationToken token)
    {
        using var stream = open();
        using var buffer = stream.CanSeek ? new MemoryStream(checked((int)Math.Max(0, stream.Length - stream.Position))) : new MemoryStream();
        var block = new byte[1 << 16];
        int count;
        while ((count = stream.Read(block)) > 0) { token.ThrowIfCancellationRequested(); buffer.Write(block, 0, count); }
        return buffer.ToArray();
    }

    public async Task<RenderedLayerImage> RenderAsync(IReadOnlyDictionary<string, bool> visibility, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() => Render(visibility, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Part of the canvas being drawn: Channels bytes per pixel, covering (X, Y, W, H) in canvas pixels.</summary>
    private sealed class Plane(int x, int y, int w, int h, int channels)
    {
        public int X { get; } = x;
        public int Y { get; } = y;
        public int W { get; } = w;
        public int H { get; } = h;
        public byte[] Data { get; } = new byte[checked(w * h * channels)];
        public byte At(int cx, int cy)
        {
            cx -= X; cy -= Y;
            return (uint)cx < (uint)W && (uint)cy < (uint)H ? Data[cy * W + cx] : (byte)0;
        }
    }

    private readonly record struct Box(int X0, int Y0, int X1, int Y1)
    {
        public bool IsEmpty => X0 >= X1 || Y0 >= Y1;
        public Box Intersect(Box other) => new(Math.Max(X0, other.X0), Math.Max(Y0, other.Y0), Math.Min(X1, other.X1), Math.Min(Y1, other.Y1));
        public Box Union(Box other) => IsEmpty ? other : other.IsEmpty ? this : new(Math.Min(X0, other.X0), Math.Min(Y0, other.Y0), Math.Max(X1, other.X1), Math.Max(Y1, other.Y1));
        public static Box Of(Plane plane) => new(plane.X, plane.Y, plane.X + plane.W, plane.Y + plane.H);
    }

    private static readonly Box Empty = new(0, 0, 0, 0);

    private RenderedLayerImage Render(IReadOnlyDictionary<string, bool> visibility, CancellationToken token)
    {
        var canvas = new Plane(0, 0, Width, Height, 4);
        if (_background is { Length: 4 } bg && bg[3] != 0)
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(canvas.Data.AsSpan()).Fill(BitConverter.ToUInt32(bg));
        RenderChildren(_roots, canvas, visibility, token);
        return new RenderedLayerImage(canvas.Data, Width, Height, _dpi, _dpi, null);
    }

    private bool IsVisible(PaintLayer layer, IReadOnlyDictionary<string, bool> visibility) =>
        visibility.TryGetValue(layer.Id, out var visible) ? visible : layer.Visible;

    /// <summary>Canvas area a layer can paint when visible: its pixels, or for a group the union of its visible children.</summary>
    private Box Extent(PaintLayer layer, IReadOnlyDictionary<string, bool> visibility)
    {
        if (!layer.IsGroup)
            return layer.Pixels is { } r ? new Box(r.X, r.Y, r.X + r.Width, r.Y + r.Height).Intersect(new Box(0, 0, Width, Height)) : Empty;
        var box = Empty;
        foreach (var child in layer.Children)
            if (IsVisible(child, visibility)) box = box.Union(Extent(child, visibility));
        return box;
    }

    private void RenderChildren(List<PaintLayer> children, Plane target, IReadOnlyDictionary<string, bool> visibility, CancellationToken token)
    {
        Plane? clipBase = null;
        for (int i = 0; i < children.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var layer = children[i];
            bool hasClipped = i + 1 < children.Count && children[i + 1].Clipped;
            if (layer.Clipped && i > 0)
            {
                if (clipBase is not null && IsVisible(layer, visibility))
                {
                    if (layer.IsGroup) DrawGroup(layer, target, visibility, clipBase, token);
                    else DrawRaster(layer, target, clipBase);
                }
                continue;
            }
            clipBase = null;
            if (!IsVisible(layer, visibility)) { if (hasClipped) clipBase = new Plane(0, 0, 0, 0, 1); continue; }
            if (hasClipped)
            {
                var box = Extent(layer, visibility).Intersect(Box.Of(target));
                clipBase = box.IsEmpty ? new Plane(0, 0, 0, 0, 1) : new Plane(box.X0, box.Y0, box.X1 - box.X0, box.Y1 - box.Y0, 1);
            }
            if (layer.IsGroup) DrawGroup(layer, target, visibility, null, token, clipBase);
            else DrawRaster(layer, target, null, clipBase);
        }
    }

    /// <summary>Composites one raster layer. <paramref name="clip"/> limits it to the base layer's coverage;
    /// <paramref name="coverage"/> receives this layer's own coverage for layers clipped to it.</summary>
    private void DrawRaster(PaintLayer layer, Plane target, Plane? clip, Plane? coverage = null)
    {
        if (layer.Pixels is not { } raster) return;
        var box = new Box(raster.X, raster.Y, raster.X + raster.Width, raster.Y + raster.Height).Intersect(Box.Of(target));
        if (clip is not null) box = box.Intersect(Box.Of(clip));
        if (box.IsEmpty) return;
        int opacity = (int)Math.Round(Math.Clamp(layer.Opacity, 0, 1) * 255);
        var mask = layer.Mask;
        string blend = layer.Blend;
        bool plain = IsPlain(blend);
        var rgba = raster.Rgba;
        var data = target.Data;
        // Rows touch separate pixels of the target, coverage and clip, so they are drawn in parallel.
        ForRows(box.Y0, box.Y1, (long)(box.X1 - box.X0) * (box.Y1 - box.Y0), y =>
        {
            Span<byte> mixed = stackalloc byte[3];
            int row = (y - raster.Y) * raster.Width - raster.X;
            int targetRow = (y - target.Y) * target.W - target.X;
            int coverageRow = coverage is null ? 0 : (y - coverage.Y) * coverage.W - coverage.X;
            int clipRow = clip is null ? 0 : (y - clip.Y) * clip.W - clip.X;
            for (int x = box.X0; x < box.X1; x++)
            {
                int s = (row + x) * 4;
                int a = rgba[s + 3];
                if (a == 0) continue;
                if (mask is not null) a = a * mask.At(x, y) / 255;
                if (coverage is not null) coverage.Data[coverageRow + x] = (byte)(a * opacity / 255);
                if (clip is not null) a = a * clip.Data[clipRow + x] / 255;
                a = a * opacity / 255;
                if (a == 0) continue;
                int d = (targetRow + x) * 4;
                if (plain && Over(data, d, rgba, s, a)) continue;
                CompositePixel(data.AsSpan(d, 4), rgba.AsSpan(s, 3), a, blend, plain, mixed);
            }
        });
    }

    /// <summary>Runs <paramref name="body"/> for each row, in parallel when there is enough work to pay for it.</summary>
    private static void ForRows(int from, int to, long pixels, Action<int> body)
    {
        if (pixels < 1 << 16) { for (int y = from; y < to; y++) body(y); return; }
        Parallel.For(from, to, body);
    }

    private static bool IsPlain(string blend) => blend == "norm" || !PsdLayerDocument.IsSupportedBlend(blend);

    private void DrawGroup(PaintLayer group, Plane target, IReadOnlyDictionary<string, bool> visibility, Plane? clip, CancellationToken token, Plane? coverage = null)
    {
        int opacity = (int)Math.Round(Math.Clamp(group.Opacity, 0, 1) * 255);
        var box = Extent(group, visibility).Intersect(Box.Of(target));
        if (clip is not null) box = box.Intersect(Box.Of(clip));
        if (box.IsEmpty) return;
        var mask = group.Mask;
        if (group.PassThrough && clip is null && coverage is null)
        {
            if (opacity == 255 && mask is null) { RenderChildren(group.Children, target, visibility, token); return; }
            var before = (byte[])target.Data.Clone();
            RenderChildren(group.Children, target, visibility, token);
            var after = target.Data;
            ForRows(box.Y0, box.Y1, (long)(box.X1 - box.X0) * (box.Y1 - box.Y0), y =>
            {
                int targetRow = (y - target.Y) * target.W - target.X;
                for (int x = box.X0; x < box.X1; x++)
                {
                    int amount = mask is null ? opacity : opacity * mask.At(x, y) / 255;
                    if (amount == 255) continue;
                    int p = (targetRow + x) * 4;
                    for (int c = 0; c < 4; c++) after[p + c] = (byte)((before[p + c] * (255 - amount) + after[p + c] * amount + 127) / 255);
                }
            });
            return;
        }
        var buffer = GroupPixels(group, visibility, token);
        box = box.Intersect(Box.Of(buffer));
        if (box.IsEmpty) return;
        string blend = group.PassThrough ? "norm" : group.Blend;
        bool plain = IsPlain(blend);
        var data = target.Data;
        var pixels = buffer.Data;
        ForRows(box.Y0, box.Y1, (long)(box.X1 - box.X0) * (box.Y1 - box.Y0), y =>
        {
            Span<byte> mixed = stackalloc byte[3];
            int bufferRow = (y - buffer.Y) * buffer.W - buffer.X;
            int targetRow = (y - target.Y) * target.W - target.X;
            int coverageRow = coverage is null ? 0 : (y - coverage.Y) * coverage.W - coverage.X;
            int clipRow = clip is null ? 0 : (y - clip.Y) * clip.W - clip.X;
            for (int x = box.X0; x < box.X1; x++)
            {
                int p = (bufferRow + x) * 4;
                int a = pixels[p + 3];
                if (a == 0) continue;
                if (mask is not null) a = a * mask.At(x, y) / 255;
                if (coverage is not null) coverage.Data[coverageRow + x] = (byte)(a * opacity / 255);
                if (clip is not null) a = a * clip.Data[clipRow + x] / 255;
                a = a * opacity / 255;
                if (a == 0) continue;
                int d = (targetRow + x) * 4;
                if (plain && Over(data, d, pixels, p, a)) continue;
                CompositePixel(data.AsSpan(d, 4), pixels.AsSpan(p, 3), a, blend, plain, mixed);
            }
        });
    }

    /// <summary>A group's own picture over its extent, reused while the group's contents and their visibility stay the same.</summary>
    private Plane GroupPixels(PaintLayer group, IReadOnlyDictionary<string, bool> visibility, CancellationToken token)
    {
        var key = new System.Text.StringBuilder(group.Id).Append('|');
        var inner = new HashSet<string>(StringComparer.Ordinal);
        void Describe(PaintLayer node)
        {
            foreach (var child in node.Children)
            {
                key.Append(IsVisible(child, visibility) ? '1' : '0');
                if (child.IsGroup) { inner.Add(child.Id); Describe(child); }
            }
        }
        Describe(group);
        string text = key.ToString();
        if (_groupCache.TryGetValue(text, out var cached))
        {
            _groupCache[text] = (cached.Plane, ++_groupCacheClock);
            return cached.Plane;
        }
        var box = Extent(group, visibility);
        var buffer = new Plane(box.X0, box.Y0, Math.Max(0, box.X1 - box.X0), Math.Max(0, box.Y1 - box.Y0), 4);
        RenderChildren(group.Children, buffer, visibility, token);
        long bytes = buffer.Data.LongLength;
        if (bytes <= GroupCacheLimit / 4)
        {
            foreach (var stale in _groupCache.Keys.Where(k => inner.Contains(k[..k.IndexOf('|')])).ToList())
            {
                _groupCacheBytes -= _groupCache[stale].Plane.Data.LongLength;
                _groupCache.Remove(stale);
            }
            while (_groupCacheBytes + bytes > GroupCacheLimit && _groupCache.Count > 0)
            {
                var oldest = _groupCache.MinBy(entry => entry.Value.Used);
                _groupCache.Remove(oldest.Key);
                _groupCacheBytes -= oldest.Value.Plane.Data.LongLength;
            }
            _groupCache[text] = (buffer, ++_groupCacheClock);
            _groupCacheBytes += bytes;
        }
        return buffer;
    }

    /// <summary>Normal compositing for the common cases (empty or opaque backdrop, opaque source); false leaves the pixel to <see cref="CompositePixel"/>.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool Over(byte[] dst, int d, byte[] src, int s, int alpha)
    {
        int ab = dst[d + 3];
        if (ab == 0 || alpha == 255)
        {
            dst[d] = src[s]; dst[d + 1] = src[s + 1]; dst[d + 2] = src[s + 2]; dst[d + 3] = (byte)alpha;
            return true;
        }
        if (ab != 255) return false;
        int keep = 255 - alpha;
        dst[d] = (byte)((src[s] * alpha + dst[d] * keep + 127) / 255);
        dst[d + 1] = (byte)((src[s + 1] * alpha + dst[d + 1] * keep + 127) / 255);
        dst[d + 2] = (byte)((src[s + 2] * alpha + dst[d + 2] * keep + 127) / 255);
        return true;
    }

    /// <summary>Separable compositing (W3C): Cs' = (1 − αb)·Cs + αb·B(Cb, Cs), then source-over, straight alpha in and out.
    /// <paramref name="plain"/> is true for normal (and unsupported) modes; <paramref name="mixed"/> is scratch space.</summary>
    private static void CompositePixel(Span<byte> dst, ReadOnlySpan<byte> src, int alpha, string blend, bool plain, Span<byte> mixed)
    {
        int ab = dst[3];
        if (ab == 0 || (alpha == 255 && blend == "norm"))
        {
            dst[0] = src[0]; dst[1] = src[1]; dst[2] = src[2]; dst[3] = (byte)alpha;
            return;
        }
        if (plain && ab == 255)
        {
            int keep = 255 - alpha;
            dst[0] = (byte)((src[0] * alpha + dst[0] * keep + 127) / 255);
            dst[1] = (byte)((src[1] * alpha + dst[1] * keep + 127) / 255);
            dst[2] = (byte)((src[2] * alpha + dst[2] * keep + 127) / 255);
            return;
        }
        if (plain) src[..3].CopyTo(mixed);
        else PsdLayerDocument.BlendPixel(dst[..3], src[..3], mixed, blend);
        double fa = alpha / 255d, fb = ab / 255d, outA = fa + fb * (1 - fa);
        for (int c = 0; c < 3; c++)
        {
            double cs = (1 - fb) * src[c] + fb * mixed[c];
            double value = (fa * cs + (1 - fa) * fb * dst[c]) / outA;
            dst[c] = (byte)Math.Clamp((int)(value + 0.5), 0, 255);
        }
        dst[3] = (byte)Math.Clamp((int)(outA * 255 + 0.5), 0, 255);
    }

    public async Task<RenderedLayerImage?> RenderThumbnailAsync(string id, int size = 48, CancellationToken cancellationToken = default)
    {
        if (size is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(size));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_byId.TryGetValue(id, out var layer) || layer.IsGroup || layer.Pixels is not { } raster) return null;
            return await Task.Run(() => Thumbnail(raster, size), cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private RenderedLayerImage Thumbnail(PaintRaster raster, int size)
    {
        // Thumbnail of the canvas area, like the layer lists of SAI and CLIP STUDIO.
        double ratio = Math.Min(1, (double)size / Math.Max(Width, Height));
        int w = Math.Max(1, (int)(Width * ratio)), h = Math.Max(1, (int)(Height * ratio));
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int sy = (int)((y + 0.5) / ratio) - raster.Y;
            for (int x = 0; x < w; x++)
            {
                int sx = (int)((x + 0.5) / ratio) - raster.X, d = (y * w + x) * 4;
                int r = 255, g = 255, b = 255;
                if ((uint)sx < (uint)raster.Width && (uint)sy < (uint)raster.Height)
                {
                    int s = (sy * raster.Width + sx) * 4, a = raster.Rgba[s + 3];
                    r = (raster.Rgba[s] * a + 255 * (255 - a)) / 255; g = (raster.Rgba[s + 1] * a + 255 * (255 - a)) / 255; b = (raster.Rgba[s + 2] * a + 255 * (255 - a)) / 255;
                }
                rgba[d] = (byte)r; rgba[d + 1] = (byte)g; rgba[d + 2] = (byte)b; rgba[d + 3] = 255;
            }
        }
        return new RenderedLayerImage(rgba, w, h, 96, 96, null);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; _groupCache.Clear(); _groupCacheBytes = 0; }
        finally { _gate.Release(); }
    }

    /// <summary>Shared helpers for readers.</summary>
    internal static PaintRaster? Trim(int x, int y, int width, int height, byte[] rgba)
    {
        // Per row, the first and last opaque column (-1 for an empty row); rows are scanned in parallel.
        var first = new int[height];
        var last = new int[height];
        ForRows(0, height, (long)width * height, yy =>
        {
            int row = yy * width * 4, left = -1, right = -1;
            for (int xx = 0; xx < width; xx++) if (rgba[row + xx * 4 + 3] != 0) { left = xx; break; }
            if (left >= 0)
                for (int xx = width - 1; xx >= left; xx--) if (rgba[row + xx * 4 + 3] != 0) { right = xx; break; }
            first[yy] = left;
            last[yy] = right;
        });
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int yy = 0; yy < height; yy++)
        {
            if (first[yy] < 0) continue;
            if (yy < minY) minY = yy;
            maxY = yy;
            if (first[yy] < minX) minX = first[yy];
            if (last[yy] > maxX) maxX = last[yy];
        }
        if (maxX < 0) return null;
        if (minX == 0 && minY == 0 && maxX == width - 1 && maxY == height - 1) return new PaintRaster(x, y, width, height, rgba);
        int w = maxX - minX + 1, h = maxY - minY + 1;
        var cropped = new byte[w * h * 4];
        for (int yy = 0; yy < h; yy++)
            Buffer.BlockCopy(rgba, ((minY + yy) * width + minX) * 4, cropped, yy * w * 4, w * 4);
        return new PaintRaster(x + minX, y + minY, w, h, cropped);
    }

    internal static string TempDatabasePath()
    {
        string folder = Path.Combine(Path.GetTempPath(), "Iris", "clip");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, Guid.NewGuid().ToString("N") + ".sqlite");
    }

    internal static SqliteConnection OpenReadOnly(string path)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }
}

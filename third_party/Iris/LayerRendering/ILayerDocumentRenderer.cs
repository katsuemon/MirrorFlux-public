namespace LayerRendering;

public sealed record LayerInfo(string Id, string Name, int Depth, bool IsGroup, bool Visible, double Opacity, string BlendMode, bool HasMask = false, bool MaskEnabled = true, bool HasVectorMask = false, bool HasEffects = false, bool IsClipped = false, bool IsAdjustment = false);
public interface ILayerDocumentRenderer : IAsyncDisposable
{
    IReadOnlyList<LayerInfo> Layers { get; }
    int Width { get; }
    int Height { get; }
    Task<RenderedLayerImage> RenderAsync(IReadOnlyDictionary<string, bool> visibility, CancellationToken cancellationToken = default);
}
/// <summary>Documents that can draw a small preview of one layer for the layer panel.</summary>
public interface ILayerThumbnailSource
{
    Task<RenderedLayerImage?> RenderThumbnailAsync(string id, int size = 48, CancellationToken cancellationToken = default);
}
public sealed class RenderedLayerImage : IDisposable
{
    private readonly object _sync = new();
    private string? _filePath;
    private byte[]? _pixels;
    private readonly byte[]? _profile;
    private bool _disposed;
    public int Width { get; }
    public int Height { get; }
    public double DpiX { get; }
    public double DpiY { get; }
    public ReadOnlyMemory<byte> RgbaPixels { get { lock (_sync) { ObjectDisposedException.ThrowIf(_disposed, this); return _pixels; } } }
    public ReadOnlyMemory<byte> ColorProfile => _profile;
    /// <summary>CMYK images only: the stored ink amounts (C, M, Y, K per pixel, 255 = full ink). The RGB pixels are then a plain approximation.</summary>
    public ReadOnlyMemory<byte> CmykPixels { get; internal init; }
    public ReadOnlyMemory<byte> CmykProfile { get; internal init; }
    public string FilePath
    {
        get
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_filePath is not null) return _filePath;
                var path = Path.Combine(Path.GetTempPath(), "IrisLayerRender-" + Guid.NewGuid().ToString("N") + ".png");
                try
                {
                    using var stream = File.Create(path);
                    LayerPng.Write(stream, _pixels!, Width, Height, DpiX, DpiY, _profile);
                    return _filePath = path;
                }
                catch { if (File.Exists(path)) File.Delete(path); throw; }
            }
        }
    }
    public RenderedLayerImage(string filePath) => _filePath = filePath;
    internal RenderedLayerImage(byte[] rgba, int width, int height, double dpiX, double dpiY, byte[]? profile)
    { _pixels = rgba; Width = width; Height = height; DpiX = dpiX; DpiY = dpiY; _profile = profile; }
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_filePath is not null && File.Exists(_filePath)) File.Delete(_filePath);
            _pixels = null; _disposed = true;
        }
    }
}

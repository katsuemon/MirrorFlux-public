namespace LayerRendering;

public sealed partial class PsdLayerDocument
{
    /// <summary>Blend helpers shared with <see cref="PaintLayerDocument"/> (SAI / SAI2 / CLIP). Keys are Photoshop blend keys.</summary>
    internal static bool IsSupportedBlend(string key) => SupportedBlend(key);
    internal static void BlendPixel(ReadOnlySpan<byte> backdrop, ReadOnlySpan<byte> source, Span<byte> result, string key) => BlendRgb(backdrop, source, result, key);
}

using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LayerRendering;

namespace Iris.Imaging;

/// <summary>CMYK to sRGB for Photoshop documents, through the embedded ICC profile.</summary>
internal static class CmykColor
{
    // Photoshop's Japanese default working space, used in place when Adobe software has installed it.
    private static readonly string WorkingSpace = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
        @"Adobe\Color\Profiles\Recommended\JapanColor2001Coated.icc");

    public static BitmapSource ToBitmap(RenderedLayerImage image)
    {
        int width = image.Width, height = image.Height, stride = checked(width * 4);
        var inks = BitmapSource.Create(width, height, image.DpiX, image.DpiY, PixelFormats.Cmyk32, null, image.CmykPixels.ToArray(), stride);
        var rgba = image.RgbaPixels.Span;
        var pixels = new byte[rgba.Length];
        if (!TryConvert(inks, image.CmykProfile.Span, pixels, stride) && !TryConvert(inks, ReadWorkingSpace(), pixels, stride))
            new FormatConvertedBitmap(inks, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, stride, 0);
        for (int p = 0; p < pixels.Length; p += 4)
        {
            // Bare paper is exactly white; the conversion rounds it to 254.
            if (rgba[p] == 255 && rgba[p + 1] == 255 && rgba[p + 2] == 255) pixels[p] = pixels[p + 1] = pixels[p + 2] = 255;
            pixels[p + 3] = rgba[p + 3];
        }
        var result = BitmapSource.Create(width, height, image.DpiX, image.DpiY, PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }

    private static bool TryConvert(BitmapSource inks, ReadOnlySpan<byte> profile, byte[] pixels, int stride)
    {
        if (profile.Length < 132 || !profile.Slice(16, 4).SequenceEqual("CMYK"u8)) return false;
        try
        {
            if (ImageDecoder.ReadColorContext(profile) is not { } context) return false;
            new ColorConvertedBitmap(inks, context, new ColorContext(PixelFormats.Bgra32), PixelFormats.Bgra32).CopyPixels(pixels, stride, 0);
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException
            or System.Runtime.InteropServices.COMException) { return false; }
    }

    private static byte[] ReadWorkingSpace()
    {
        try { return File.ReadAllBytes(WorkingSpace); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}
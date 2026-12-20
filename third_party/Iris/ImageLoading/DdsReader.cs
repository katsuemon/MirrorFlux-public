using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static partial class DdsReader
{
    public static BitmapSource Decode(byte[] data, CancellationToken token)
    {
        var (width, height, pixels) = DecodePixels(data, token);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, checked(width * 4));
        bitmap.Freeze();
        return bitmap;
    }
}

using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Iris.Imaging;

namespace MirrorFlux.Services;

internal static class ImageFileDecoder
{
    internal const string WindowsCodecMessage =
        "このHEIC/HEIFを読み込めません。HEVC圧縮の画像にはWindowsのHEIF画像拡張機能とHEVCビデオ拡張機能が必要です。";
    internal const string AvifCodecMessage =
        "AVIFを読み込めません。WindowsのAV1ビデオ拡張機能とHEIF画像拡張機能を確認してください。";
    private static readonly HashSet<string> WindowsCodecExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".heic", ".heif", ".heics", ".heifs", ".hif", ".avci", ".avcs" };
    internal static BitmapSource Decode(string filePath) =>
        Decode(filePath, () => new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));

    internal static BitmapSource Decode(string filePath, Func<Stream> open)
    {
        string extension = Path.GetExtension(filePath).ToLowerInvariant();
        // HEVC の復号は Windows のみ。非圧縮・JPEG 2000 の HEIF は内蔵の処理でも読める。
        if (WindowsCodecExtensions.Contains(extension))
        {
            try
            {
                using var stream = open();
                return ImageDecoder.FromStream(stream);
            }
            catch (Exception wic) when (IsFormatFailure(wic))
            {
                try { return ImageDecoder.Decode(filePath, open); }
                catch (Exception iris) when (IsFormatFailure(iris))
                {
                    throw new NotSupportedException(WindowsCodecMessage, iris);
                }
            }
        }
        try
        {
            return ImageDecoder.Decode(filePath, open);
        }
        catch (Exception ex) when (extension == ".avif" && IsFormatFailure(ex))
        {
            throw new NotSupportedException(AvifCodecMessage, ex);
        }
        catch (Exception ex) when (extension != ".svg" && IsFormatFailure(ex))
        {
            using var stream = open();
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            try { return FreeImageReader.Decode(bytes); }
            catch (NotSupportedException fallback)
            {
                throw new InvalidDataException("画像の形式またはデータ構成に対応していません。", fallback);
            }
        }
    }

    private static bool IsFormatFailure(Exception error) =>
        error is NotSupportedException or FileFormatException or COMException or InvalidDataException or EndOfStreamException;
}

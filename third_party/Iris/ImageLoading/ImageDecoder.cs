using PixelFormats = System.Windows.Media.PixelFormats;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LayerRendering;

namespace Iris.Imaging;

internal enum ImageFrameSelection { All, FirstComposited, FirstStored }

public static class ImageDecoder
{
    /// <summary>
    /// When true, X68000 PIC images keep their stored dots as square pixels (aspect 1:1) instead of being
    /// stretched to the original screen's dot aspect and the extended header's magnification.
    /// </summary>
    public static bool SquarePixelPic { get; set; } = true;

    public static BitmapSource Decode(string path, CancellationToken token = default) =>
        Decode(path, () => File.OpenRead(path), token);

    public static BitmapSource Decode(string path, Func<Stream> open, CancellationToken token = default)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        switch (extension)
        {
            case ".psd": case ".psb":
                {
                    using var file = open();
                    using var stored = PsdLayerDocument.ReadStoredComposite(file,token);
                    if (stored is not null) return FromRender(stored);
                }
                var document = PsdLayerDocument.OpenAsync(open,token).GetAwaiter().GetResult();
                try
                {
                    using var render = document.RenderAsync(new Dictionary<string,bool>(),token).GetAwaiter().GetResult();
                    return FromRender(render);
                }
                finally { document.DisposeAsync().GetAwaiter().GetResult(); }
            case ".avif":
                var avif = ReadAll(open, token);
                using (var stream = new MemoryStream(avif, writable: false))
                {
                    var pixels = HeifProfile.TryReadPixels(stream, token);
                    if (pixels != null) return pixels;
                }
                try
                {
                    using var stream = new MemoryStream(avif, writable: false);
                    return FromStream(stream);
                }
                catch (Exception ex) when (ex is NotSupportedException or System.Runtime.InteropServices.COMException or FileFormatException)
                {
                    throw new NotSupportedException("AVIFの表示には、Microsoft Storeの「AV1 Video Extension」と「HEIF Image Extensions」が必要です。", ex);
                }
            case ".heic": case ".heif":
                using(var input=open())
                using (var buffer = input.CanSeek && input.Position == 0 ? null : new MemoryStream())
                {
                    if (buffer != null)
                    {
                        CopyStream(input, buffer, token);
                        buffer.Position = 0;
                    }
                    return HeifProfile.TryReadPixels(buffer ?? input, token)
                        ?? throw new NotSupportedException("内蔵のHEIF読み込みは非圧縮とJPEG 2000に対応しています。");
                }
            case ".jng":
                var jng = ReadAll(open, token);
                var picture = JngReader.TryDecode(jng, legacyAlpha: false, token);
                if (picture != null) return picture;
                using (var stream = new MemoryStream(jng, writable: false)) return FromStream(stream);
            case ".dds":
                var dds = ReadAll(open, token);
                return DdsReader.Decode(dds, token);
            case ".exr":
                var exr = ReadAll(open, token);
                return ExrReader.TryDecode(exr, token) ?? throw new NotSupportedException("このOpenEXRの画像構成には対応していません。");
            case ".mag": case ".mki":
                var maki = ReadAll(open, token);
                return MkiReader.IsMki(maki) ? MkiReader.Decode(maki, token) : MagReader.Decode(maki, token);
            case ".pi":
                return PiReader.Decode(ReadAll(open, token), token);
            case ".pic": case ".p2":
                var pic = ReadAll(open, token);
                return Pic2Reader.IsPic2(pic) ? Pic2Reader.Decode(pic, token) : X68kPicReader.Decode(pic, token);
            case ".q4":
                return Q4Reader.Decode(ReadAll(open, token), token);
            case ".tim": case ".tm2": case ".tim2":
                return TimReader.Decode(ReadAll(open, token), token);
            case ".clip":
                using (var stream = new MemoryStream(ClipStudioReader.ReadPreviewPng(ReadAll(open, token), token), writable: false))
                    return FromStream(stream);
            case ".sai": case ".sai2":
                using (var rendered = PaintLayerDocument.RenderFlattened(ReadAll(open, token), extension, token))
                    return FromRender(rendered);
            case ".webp": case ".gif": return DecodeAnimation(open,token,true).Frames[0];
            case ".svg": throw new NotSupportedException("SVGファイルの読み込みには対応していません。");
            default:
                using(var stream=open()) return FromStream(stream);
        }
    }

    public static BitmapSource DecodeJpeg2000(byte[] encoded, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return Jpeg2000Reader.TryDecode(encoded, token)
            ?? throw new NotSupportedException("このJPEG 2000のデータ構成には対応していません。");
    }

    private static byte[] ReadAll(Func<Stream> open, CancellationToken token)
    {
        using var stream=open();
        if (!stream.CanSeek)
        {
            using var buffer = new MemoryStream();
            CopyStream(stream, buffer, token);
            return buffer.ToArray();
        }
        var bytes=new byte[checked((int)(stream.Length-stream.Position))];
        int offset=0;
        while(offset<bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            int size=Math.Min(65536,bytes.Length-offset);
            stream.ReadExactly(bytes.AsSpan(offset,size));
            offset+=size;
        }
        return bytes;
    }

    private static void CopyStream(Stream source, Stream destination, CancellationToken token)
    {
        byte[] block = new byte[65536];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = source.Read(block);
            if (count == 0) return;
            destination.Write(block, 0, count);
        }
    }

    public static BitmapSource FromStream(Stream stream)
    {
        var bitmap=new BitmapImage();
        bitmap.BeginInit(); bitmap.CacheOption=BitmapCacheOption.OnLoad; bitmap.StreamSource=stream; bitmap.EndInit();
        bitmap.Freeze(); return bitmap;
    }

    public static BitmapSource FromRender(RenderedLayerImage result)
    {
        if(result.RgbaPixels.IsEmpty){using var file=File.OpenRead(result.FilePath); return FromStream(file);}
        if (!result.CmykPixels.IsEmpty) return CmykColor.ToBitmap(result);
        var source = FromRgba(result.RgbaPixels.Span, result.Width, result.Height, result.DpiX, result.DpiY);
        if (!result.ColorProfile.IsEmpty)
        {
            source = ApplyColorProfile(source, result.ColorProfile.Span);
            source.Freeze();
        }
        return source;
    }

    internal static BitmapSource FromRgba(ReadOnlySpan<byte> rgba, int width, int height, double dpiX, double dpiY)
    {
        byte[] pixels = rgba.ToArray();
        for (int p = 0; p < pixels.Length; p += 4) (pixels[p], pixels[p + 2]) = (pixels[p + 2], pixels[p]);
        var source = BitmapSource.Create(width, height, dpiX, dpiY, PixelFormats.Bgra32, null, pixels, checked(width * 4));
        source.Freeze();
        return source;
    }

    internal static BitmapSource ApplyColorProfile(BitmapSource source, ReadOnlySpan<byte> profile)
    {
        return ReadColorContext(profile) is { } context ? new ColorConvertedBitmap(source,context,new ColorContext(PixelFormats.Bgra32),PixelFormats.Bgra32) : source;
    }

    internal static ColorContext? ReadColorContext(ReadOnlySpan<byte> profile)
    {
        using var carrier=new MemoryStream();
        LayerPng.Write(carrier,new byte[4],1,1,96,96,profile);
        carrier.Position=0;
        var frame=BitmapDecoder.Create(carrier,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
        return frame.ColorContexts is {Count:>0} ? frame.ColorContexts[0] : null;
    }

    public static (List<BitmapSource> Frames,int[] Delays) DecodeAnimation(string path,CancellationToken token=default,bool firstOnly=false) =>
        DecodeAnimation(() => File.OpenRead(path),token,firstOnly);

    public static (List<BitmapSource> Frames,int[] Delays) DecodeAnimation(Func<Stream> open,CancellationToken token=default,bool firstOnly=false)
    {
        using var stream = open();
        Span<byte> header = stackalloc byte[6];
        var start = stream.CanSeek ? stream.Position : 0;
        stream.ReadExactly(header);
        if (header.SequenceEqual("GIF87a"u8) || header.SequenceEqual("GIF89a"u8))
            return GifReader.ReadAfterSignature(stream, token, firstOnly ? ImageFrameSelection.FirstComposited : ImageFrameSelection.All);
        if (stream.CanSeek)
        {
            stream.Position = start;
            return DecodeWebp(stream, token, firstOnly);
        }
        using var buffered = new MemoryStream();
        buffered.Write(header);
        CopyStream(stream, buffered, token);
        buffered.Position = 0;
        return DecodeWebp(buffered, token, firstOnly);
    }

    private static (List<BitmapSource> Frames,int[] Delays) DecodeWebp(Stream stream, CancellationToken token, bool firstOnly)
    {
        long start = stream.Position;
        var managed = WebpReader.TryRead(stream, token, firstOnly ? ImageFrameSelection.FirstComposited : ImageFrameSelection.All);
        if (managed.HasValue) return managed.Value;
        stream.Position = start;
        return ([FromStream(stream)], [100]);
    }
}

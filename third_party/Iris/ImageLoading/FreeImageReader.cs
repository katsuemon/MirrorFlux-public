using System.Buffers.Binary;
using System.IO;
using LayerRendering;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

public static class FreeImageReader
{
    public static BitmapSource Decode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ReadOnlySpan<byte> data = bytes;
        if (data.Length >= 4 && BinaryPrimitives.ReadUInt16BigEndian(data) == 0xff4f ||
            data.Length >= 12 && data.Slice(4, 4).SequenceEqual("jP  "u8))
            return ImageDecoder.DecodeJpeg2000(bytes);
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8))
        {
            using var input = new MemoryStream(bytes, writable: false);
            input.Position = 6;
            return GifReader.ReadAfterSignature(input, default, ImageFrameSelection.FirstStored).Frames[0];
        }
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            using var input = new MemoryStream(bytes, writable: false);
            if (WebpReader.TryRead(input, default, ImageFrameSelection.FirstStored) is {} webp)
                return webp.Frames[0];
        }
        if (JpegXrReader.TryDecode(data) is {} xr) return xr;
        if (TiffReader.TryDecode(bytes) is {} tiff) return tiff;
        if (JpegReader.TryDecode(bytes) is {} jpeg) return jpeg;
        if (MngReader.TryDecode(bytes) is {} mng) return mng;
        if (JngReader.TryDecode(data, legacyAlpha: true, default) is {} jng) return jng;
        if (IconReader.TryDecode(bytes) is {} icon) return icon;
        if (PngReader.TryDecode(bytes) is {} png) return png;
        if (data.StartsWith("BM"u8) && BmpReader.TryDecode(data) is {} bmp) return bmp;
        if (data.StartsWith("DDS "u8)) return DdsReader.Decode(bytes, default);
        if (data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data) == 20000630 &&
            ExrReader.TryDecode(bytes, default) is {} exr) return exr;
        if (data.StartsWith("8BPS"u8))
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var merged = PsdLayerDocument.ReadStoredComposite(input);
            if (merged != null && !merged.RgbaPixels.IsEmpty)
                return ImageDecoder.FromRgba(merged.RgbaPixels.Span, merged.Width, merged.Height, 96, 96);
        }
        if (IffBitmapReader.TryDecode(data) is {} iff) return iff;
        if (FloatRasterReader.TryDecode(data) is {} floating) return floating;
        if (SgiReader.TryDecode(data) is {} sgi) return sgi;
        if (SunRasterReader.TryDecode(data) is {} raster) return raster;
        if (PcxReader.TryDecode(data) is {} pcx) return pcx;
        if (NetpbmReader.TryDecode(data) is {} netpbm) return netpbm;
        if (KoalaReader.TryDecode(data) is {} koala) return koala;
        if (XpmReader.TryDecode(data) is {} xpm) return xpm;
        if (MonochromeReader.TryReadXbm(data) is {} xbm) return xbm;
        if (PictReader.TryDecode(bytes) is {} pict) return pict;
        if (TgaReader.TryDecode(data) is {} tga) return tga;
        if (MonochromeReader.TryReadWireless(data) is {} wireless) return wireless;
        throw new NotSupportedException("この画像形式またはデータ構成には対応していません。");
    }
}

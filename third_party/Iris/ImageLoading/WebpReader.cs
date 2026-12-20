using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static partial class WebpReader
{
    public static (List<BitmapSource> Frames,int[] Delays)? TryRead(Stream input,CancellationToken token,ImageFrameSelection selection)
    {
        bool encodedFirst = selection == ImageFrameSelection.FirstStored;
        bool firstOnly = selection != ImageFrameSelection.All;
        var frames = ReadFrames(input, firstOnly, encodedFirst, token, out int width, out int height, out var icc);
        if (frames == null) return null;
        var transform=icc==null ? null : RgbProfileTransform.TryCreate(icc);
        uint[]? canvas = null;
        var bitmaps = new List<BitmapSource>();
        foreach (var frame in frames)
        {
            token.ThrowIfCancellationRequested();
            var image = DecodeFrame(input, frame, ref width, ref height, token);
            if (encodedFirst)
            {
                var stored = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Bgra32, null,
                    image.Pixels, checked(image.Width * 4));
                stored.Freeze();
                return ([stored], [frame.Delay]);
            }
            canvas ??= new uint[checked(width * height)];
            for (int y = 0; y < image.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                int dst = (y + frame.Y)*width + frame.X;
                for (int x = 0; x < image.Width; x++, dst++)
                {
                    uint src = image.Pixels[y*image.Width+x];
                    int alpha = (int)(src >> 24);
                    if (!frame.Blend || alpha == 255 || (canvas[dst] >> 24) == 0) canvas[dst] = src;
                    else if (alpha != 0) canvas[dst] = Composite(src, canvas[dst], alpha);
                }
            }
            BitmapSource bitmap;
            if(icc is {Length:>0} && transform==null)
            {
                var source=BitmapSource.Create(width,height,96,96,PixelFormats.Bgra32,null,canvas,checked(width*4));
                var converted=ImageDecoder.ApplyColorProfile(source,icc);
                bitmap=new FormatConvertedBitmap(converted,PixelFormats.Pbgra32,null,0);
            }
            else
            {
                var display = new uint[canvas.Length];
                for (int i = 0; i < canvas.Length; i++) display[i] = Premultiply(transform?.Convert(canvas[i]) ?? canvas[i]);
                bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, display, checked(width*4));
            }
            bitmap.Freeze();
            bitmaps.Add(bitmap);
            if (frame.Clear)
                for (int y = 0; y < image.Height; y++)
                    Array.Clear(canvas, (y+frame.Y)*width+frame.X, image.Width);
        }
        return (bitmaps, frames.Select(f => f.Delay).ToArray());
    }

    private static uint Composite(uint src, uint dst, int alpha)
    {
        int weight = (int)(dst >> 24) * (256 - alpha) >> 8;
        int total = alpha + weight;
        int reciprocal = (1 << 24) / total;
        uint pixel = (uint)total << 24;
        for (int shift = 0; shift <= 16; shift += 8)
        {
            int sum = (byte)(src >> shift) * alpha + (byte)(dst >> shift) * weight;
            pixel |= (uint)((sum * (long)reciprocal) >> 24) << shift;
        }
        return pixel;
    }

    private static uint Premultiply(uint pixel)
    {
        int alpha = (int)(pixel >> 24);
        return alpha == 255 ? pixel : (pixel & 0xff000000) | Scale(pixel & 0xffffff, alpha);
    }

    private static uint Scale(uint pixel, int factor)
    {
        uint value = 0;
        for (int shift = 0; shift < 32; shift += 8)
            value |= (uint)(((byte)(pixel >> shift) * factor + 127) / 255) << shift;
        return value;
    }
}

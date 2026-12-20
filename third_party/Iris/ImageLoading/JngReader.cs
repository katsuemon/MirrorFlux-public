using System.IO;
using System.IO.Compression;
using System.Windows.Media.Imaging;
using LayerRendering;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static class JngReader
{
    public static BitmapSource? TryDecode(ReadOnlySpan<byte> file, bool legacyAlpha, CancellationToken token)
    {
        ReadOnlySpan<byte> signature = [139,74,78,71,13,10,26,10];
        if (!file.StartsWith(signature)) return null;
        return DecodeChunks(file[8..], legacyAlpha, token);
    }

    internal static BitmapSource? DecodeChunks(ReadOnlySpan<byte> file, bool legacyAlpha, CancellationToken token)
    {
        int width = 0, height = 0, alphaDepth = 0, alphaCodec = 0;
        bool dualDepth = false, secondImage = false;
        using var color = new MemoryStream();
        using var alpha = new MemoryStream();
        while (file.Length >= 12)
        {
            token.ThrowIfCancellationRequested();
            int size = ReadInt32BigEndian(file);
            if (size < 0 || size > file.Length - 12) return null;
            var tag = file.Slice(4, 4);
            var body = file.Slice(8, size);
            if (LayerPng.ChunkChecksum(tag, body) != ReadUInt32BigEndian(file[(size+8)..])) return null;
            file = file[(size+12)..];
            if (tag.SequenceEqual("JHDR"u8))
            {
                if (width != 0 || size != 16 || body[8] is not (8 or 10 or 12 or 14) ||
                    body[9] is not (8 or 20) || body[10] != 8 || body[11] is not (0 or 8) ||
                    body[14] != 0 || body[15] != 0) return null;
                width = ReadInt32BigEndian(body); height = ReadInt32BigEndian(body[4..]);
                if (width is < 1 or > 65535 || height is < 1 or > 65535 || (long)width*height > Array.MaxLength/4)
                    return null;
                alphaDepth = body[12]; alphaCodec = body[13]; dualDepth = body[9] == 20;
                if (body[8] < 12 ? alphaDepth != 0 || alphaCodec != 0 :
                    !(alphaCodec == 8 && alphaDepth == 8 || alphaCodec == 0 && alphaDepth is 1 or 2 or 4 or 8 or 16))
                    return null;
            }
            else if (width == 0) return null;
            else if (tag.SequenceEqual("JDAT"u8))
            {
                if (!secondImage) color.Write(body);
            }
            else if (tag.SequenceEqual("JSEP"u8))
            {
                if (!dualDepth || secondImage || size != 0) return null;
                secondImage = true;
            }
            else if (tag.SequenceEqual("IDAT"u8))
            {
                if (alphaDepth == 0 || alphaCodec != 0) return null;
                alpha.Write(body);
            }
            else if (tag.SequenceEqual("JDAA"u8) || tag.SequenceEqual("JdAA"u8))
            {
                if (alphaCodec != 8) return null;
                alpha.Write(body);
            }
            else if (tag.SequenceEqual("IEND"u8))
            {
                if (size != 0 || dualDepth != secondImage || alphaDepth != 0 && alpha.Length == 0) return null;
                var image = JpegReader.TryDecode(color.GetBuffer().AsSpan(0,(int)color.Length), token);
                if (image == null || image.PixelWidth != width || image.PixelHeight != height) return null;
                if (alphaDepth == 0 || legacyAlpha && (alphaDepth == 4 || alphaCodec == 8)) return image;
                var pixels = new uint[width*height];
                image.CopyPixels(pixels, width*4, 0);
                if (alphaCodec == 8)
                {
                    var mask = JpegReader.TryDecode(alpha.GetBuffer().AsSpan(0,(int)alpha.Length), token);
                    if (mask == null || mask.PixelWidth != width || mask.PixelHeight != height) return null;
                    var row = new uint[width];
                    for (int y = 0; y < height; y++)
                    {
                        token.ThrowIfCancellationRequested();
                        mask.CopyPixels(new System.Windows.Int32Rect(0,y,width,1), row, width*4, 0);
                        for (int x = 0; x < width; x++) SetAlpha(ref pixels[y*width+x], (byte)row[x]);
                    }
                }
                else
                {
                    alpha.Position = 0;
                    ReadAlpha(alpha, pixels, width, height, alphaDepth, legacyAlpha, token);
                }
                return PackedRaster.Freeze(width, height, pixels);
            }
            else if ((tag[0] & 32) == 0) return null;
        }
        return null;
    }

    private static void SetAlpha(ref uint color, int alpha) => color = (color & 0xffffffu) | (uint)alpha << 24;

    private static void ReadAlpha(Stream compressed, uint[] pixels, int width, int height, int depth,
        bool legacyAlpha, CancellationToken token)
    {
        using var input = new ZLibStream(compressed, CompressionMode.Decompress);
        var row = new byte[(width*depth+7)/8];
        var previous = new byte[row.Length];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int filter = input.ReadByte();
            if (filter is < 0 or > 4) throw new InvalidDataException("Unknown JNG alpha filter.");
            input.ReadExactly(row);
            PngReader.Unfilter(filter, row, previous, depth == 16 ? 2 : 1);
            for (int x = 0; x < width; x++)
            {
                int value;
                if (depth == 16) value = legacyAlpha ? row[x*2] : (ReadUInt16BigEndian(row.AsSpan(x*2)) + 128) / 257;
                else if (depth == 8) value = row[x];
                else
                {
                    int mask = (1 << depth) - 1;
                    value = ((row[x*depth/8] >> (8-depth-(x*depth%8))) & mask) * 255 / mask;
                }
                SetAlpha(ref pixels[y*width+x], value);
            }
            (row, previous) = (previous, row);
        }
        if (input.ReadByte() != -1) throw new InvalidDataException("Unexpected JNG alpha data.");
    }
}

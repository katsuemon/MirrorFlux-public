using LayerRendering;
using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static class MngReader
{
    private static ReadOnlySpan<byte> Signature => [138, 77, 78, 71, 13, 10, 26, 10];

    public static BitmapSource? TryDecode(ReadOnlyMemory<byte> bytes)
    {
        if (!bytes.Span.StartsWith(Signature)) return null;
        int offset = Signature.Length;
        ReadOnlyMemory<byte> palette = default;
        while (offset <= bytes.Length - 12)
        {
            var chunk = bytes[offset..];
            int size = ReadInt32BigEndian(chunk.Span);
            if (size < 0 || size > chunk.Length - 12) return null;
            var tag = chunk.Span.Slice(4, 4);
            if (offset == Signature.Length)
            {
                if (!tag.SequenceEqual("MHDR"u8) || size != 28) return null;
            }
            else if (tag.SequenceEqual("IHDR"u8)) return PngReader.DecodeEmbedded(chunk, palette);
            else if (tag.SequenceEqual("JHDR"u8)) return JngReader.DecodeChunks(chunk.Span, legacyAlpha: true, default);
            else if (tag.SequenceEqual("MEND"u8) || tag.SequenceEqual("BASI"u8) || tag.SequenceEqual("DHDR"u8))
                return null;

            var body = chunk.Slice(8, size);
            if (LayerPng.ChunkChecksum(tag, body.Span) != ReadUInt32BigEndian(chunk.Span[(8 + size)..])) return null;
            if (tag.SequenceEqual("PLTE"u8))
            {
                if (size > 768 || size % 3 != 0) return null;
                palette = body;
            }
            offset += size + 12;
        }
        return null;
    }
}

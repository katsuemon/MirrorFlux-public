using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Iris.Imaging;

internal static class IconReader
{
    public static BitmapSource? TryDecode(ReadOnlyMemory<byte> file)
    {
        var data = file.Span;
        if (data.Length < 22 || ReadUInt32LittleEndian(data) != 0x00010000) return null;
        int count = ReadUInt16LittleEndian(data[4..]);
        int directorySize = 6 + count * 16;
        if (count == 0 || directorySize > data.Length) return null;
        var entry = data[6..22];
        int length = ReadInt32LittleEndian(entry[8..]);
        int offset = ReadInt32LittleEndian(entry[12..]);
        if (length <= 0 || offset < directorySize || offset > data.Length - length) return null;
        var image = file.Slice(offset, length);
        return PngReader.TryDecode(image) ?? BmpReader.TryDecodeIcon(image.Span, entry[2]);
    }
}

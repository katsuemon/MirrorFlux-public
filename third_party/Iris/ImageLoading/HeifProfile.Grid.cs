using System.Buffers.Binary;
using System.IO;

namespace Iris.Imaging;

internal static partial class HeifProfile
{
    private static byte[]? ReadGrid(Stream input, List<Extent> ranges, int width, int height, List<uint> tiles,
        Func<uint, Func<int, int, (int, int)>, Raster?> decodeTile, CancellationToken token, out byte[]? profile)
    {
        profile = null;
        long length = ranges.Sum(range => range.Length);
        if (length is not (8 or 12)) return null;
        Span<byte> descriptor = stackalloc byte[(int)length];
        int offset = 0;
        foreach (var range in ranges)
        {
            input.Position = range.Offset;
            input.ReadExactly(descriptor.Slice(offset, (int)range.Length));
            offset += (int)range.Length;
        }
        if (descriptor[0] != 0 || descriptor[1] != (length == 8 ? 0 : 1)) return null;
        int rows = descriptor[2] + 1, columns = descriptor[3] + 1;
        uint outputWidth = length == 8 ? BinaryPrimitives.ReadUInt16BigEndian(descriptor[4..]) :
            BinaryPrimitives.ReadUInt32BigEndian(descriptor[4..]);
        uint outputHeight = length == 8 ? BinaryPrimitives.ReadUInt16BigEndian(descriptor[6..]) :
            BinaryPrimitives.ReadUInt32BigEndian(descriptor[8..]);
        if (outputWidth != width || outputHeight != height || tiles.Count != rows * columns) return null;

        var decoded = new Raster?[tiles.Count];
        try
        {
            Parallel.For(0, tiles.Count, new ParallelOptions { CancellationToken = token }, (i, state) =>
            {
                int column = i % columns, row = i / columns;
                if ((decoded[i] = decodeTile(tiles[i], (w, h) => (Math.Min(w, width - column * w), Math.Min(h, height - row * h)))) == null)
                    state.Stop();
            });
        }
        catch (AggregateException error)
        {
            token.ThrowIfCancellationRequested();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException ?? error).Throw();
        }
        byte[]? pixels = null;
        int tileWidth = 0, tileHeight = 0;
        for (int i = 0; i < tiles.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var tile = decoded[i];
            if (tile == null) return null;
            if (i == 0)
            {
                tileWidth = tile.Width;
                tileHeight = tile.Height;
                if ((long)columns * tileWidth < width || (long)(columns - 1) * tileWidth >= width ||
                    (long)rows * tileHeight < height || (long)(rows - 1) * tileHeight >= height) return null;
                profile = tile.Icc;
                pixels = new byte[checked(width * height * 4)];
            }
            else if (tile.Width != tileWidth || tile.Height != tileHeight ||
                !tile.Icc.AsSpan().SequenceEqual(profile)) return null;
            int x = i % columns * tileWidth, y = i / columns * tileHeight;
            int bytes = Math.Min(tileWidth, width - x) * 4;
            int lines = Math.Min(tileHeight, height - y);
            for (int line = 0; line < lines; line++)
            {
                token.ThrowIfCancellationRequested();
                tile.Pixels.AsSpan(line * tileWidth * 4, bytes).CopyTo(pixels.AsSpan(((y + line) * width + x) * 4, bytes));
            }
        }
        return pixels;
    }
}

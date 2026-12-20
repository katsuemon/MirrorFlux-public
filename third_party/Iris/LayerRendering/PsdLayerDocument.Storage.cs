namespace LayerRendering;
public sealed partial class PsdLayerDocument
{
    private byte[] _channelBuffer = Array.Empty<byte>();
    private byte[] ChannelBuffer(int size)
    {
        if (_channelBuffer.Length < size) _channelBuffer = new byte[size];
        return _channelBuffer;
    }
    private void LoadPixels(Node n, CancellationToken token, Surface? region = null)
    {
        EnsureMaskLoaded(n,token);
        if(n.GeneratedFillColor is not null){LoadGeneratedFill(n,region,token);return;}
        int readLeft = region is null || n.Section != 0 ? 0 : Math.Clamp(region.X - n.X, 0, n.W);
        int readTop = region is null || n.Section != 0 ? 0 : Math.Clamp(region.Y - n.Y, 0, n.H);
        int readRight = region is null || n.Section != 0 ? n.W : Math.Clamp(region.X + region.W - n.X, 0, n.W);
        int readBottom = region is null || n.Section != 0 ? n.H : Math.Clamp(region.Y + region.H - n.Y, 0, n.H);
        if(n.MaskBounds is {} maskBounds&&n.Section==0&&n.Adjustment is null)
        {
            readLeft=Math.Max(readLeft,Math.Clamp(maskBounds.Left-n.X,0,n.W));readTop=Math.Max(readTop,Math.Clamp(maskBounds.Top-n.Y,0,n.H));
            readRight=Math.Min(readRight,Math.Clamp(maskBounds.Right-n.X,0,n.W));readBottom=Math.Min(readBottom,Math.Clamp(maskBounds.Bottom-n.Y,0,n.H));
        }
        int readWidth = Math.Max(0, readRight - readLeft), readHeight = Math.Max(0, readBottom - readTop);
        if (n.Loaded && readLeft >= n.LoadX && readTop >= n.LoadY && readRight <= n.LoadX + n.LoadW && readBottom <= n.LoadY + n.LoadH)
        {
            if (n.Pixels is not null) { _pixelCache.Remove(n); _pixelCache.AddLast(n); }
            return;
        }
        token.ThrowIfCancellationRequested();
        if (n.Pixels is not null) { _pixelCacheBytes -= n.Pixels.LongLength; _pixelCache.Remove(n); n.Pixels = null; }
        n.Loaded = false;
        var r = new Reader(_source!);
        var channels = new List<(short Id, long Start, long End)>();
        r.Position = n.ChannelPosition;
        foreach (var channel in n.Channels)
        {
            var end = r.End(channel.Length); channels.Add((channel.Id, r.Position, end)); r.Position = end;
        }
        bool raster = readWidth > 0 && readHeight > 0 && n.Section == 0 && n.Adjustment is null;
        int left = readLeft, top = readTop, right = readRight, bottom = readBottom;
        byte[]? alpha = null;
        var alphaChannel = channels.FirstOrDefault(c => c.Id == -1);
        if (raster && alphaChannel.End - alphaChannel.Start >= 2)
        {
            r.Position = alphaChannel.Start;
            alpha = ReadChannelRegion(r, n.W, n.H, readLeft, readTop, readWidth, readHeight, alphaChannel.End, token);
            left = readRight; top = readBottom; right = readLeft; bottom = readTop;
            for (int y = 0; y < readHeight; y++)
            {
                token.ThrowIfCancellationRequested();
                var row = alpha.AsSpan(y * readWidth, readWidth);
                int first = row.IndexOfAnyExcept((byte)0);
                if (first >= 0)
                { left = Math.Min(left, readLeft + first); top = Math.Min(top, readTop + y); right = Math.Max(right, readLeft + row.LastIndexOfAnyExcept((byte)0) + 1); bottom = readTop + y + 1; }
            }
        }
        int w = Math.Max(0, right - left), h = Math.Max(0, bottom - top);
        byte[]? pixels = raster && w > 0 && h > 0 ? new byte[checked(w * h * 4)] : null;
        if (pixels is not null)
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) pixels[(y * w + x) * 4 + 3] = alpha is null ? (byte)255 : alpha[(y + top - readTop) * readWidth + x + left - readLeft];
        foreach (var channelInfo in channels)
        {
            short id = channelInfo.Id; if(id is < 0 or > 2)continue;
            int channelW = n.W, channelH = n.H;
            if (channelInfo.End - channelInfo.Start >= 2 && channelW > 0 && channelH > 0 && pixels is not null)
            {
                r.Position = channelInfo.Start;
                var channel = ReadChannelRegion(r, channelW, channelH, left, top, w, h, channelInfo.End, token);
                if (pixels is not null)
                {
                    for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
                    {
                        int p = (y * w + x) * 4; byte value = channel[y * w + x];
                        pixels[p + id] = value;
                        if (_colorMode == 1 && id == 0) { pixels[p + 1] = value; pixels[p + 2] = value; }
                    }
                }
                if (r.Position > channelInfo.End) throw new InvalidDataException("PSDチャンネル長が不正です。");
            }
        }
        n.Opaque = pixels is not null;
        if (pixels is not null) for (int p = 3; p < pixels.Length; p += 4) if (pixels[p] != 255) { n.Opaque = false; break; }
        if (pixels is not null)
        {
            while (_pixelCache.First is not null && _pixelCacheBytes + pixels.LongLength > 256L * 1024 * 1024)
            {
                var old = _pixelCache.First.Value; _pixelCache.RemoveFirst();
                _pixelCacheBytes -= old.Pixels!.LongLength; old.Pixels = null; old.Loaded = false;
            }
            _pixelCacheBytes += pixels.LongLength; _pixelCache.AddLast(n);
        }
        n.PixelX = n.X + left; n.PixelY = n.Y + top; n.PixelW = w; n.PixelH = h;
        n.Pixels = pixels; n.LoadX = readLeft; n.LoadY = readTop; n.LoadW = readWidth; n.LoadH = readHeight; n.Loaded = true;
    }
    private byte[] ReadChannelRegion(Reader r, int width, int height, int left, int top, int outWidth, int outHeight, long end, CancellationToken token)
    {
        long start = r.Position; int compression = r.U16();
        ValidateSize(outWidth, outHeight);
        var result = ChannelBuffer(checked(outWidth * outHeight));
        if (compression == 0)
        {
            for (int y = 0; y < outHeight; y++)
            {
                token.ThrowIfCancellationRequested();
                r.Position = start + 2 + (long)(top + y) * width + left;
                if (outWidth > end - r.Position) throw new InvalidDataException("PSDチャンネル長が不正です。");
                r.Read(result.AsSpan(y * outWidth, outWidth));
            }
            return result;
        }
        if (compression != 1)
        {
            if (compression is not (2 or 3)) throw new NotSupportedException("PSDチャンネル圧縮形式が未対応です。");
            using var packedZip = r.OpenChannel(end);
            using var zip = new System.IO.Compression.ZLibStream(packedZip, System.IO.Compression.CompressionMode.Decompress);
            var row = new byte[width];
            for (int y = 0; y < top + outHeight; y++)
            {
                token.ThrowIfCancellationRequested();
                zip.ReadExactly(row);
                if (y < top) continue;
                if (compression == 3)
                    for (int x = 1; x < left + outWidth; x++) row[x] = unchecked((byte)(row[x] + row[x - 1]));
                row.AsSpan(left, outWidth).CopyTo(result.AsSpan((y - top) * outWidth));
            }
            return result;
        }
        int entrySize = _psb ? 4 : 2;
        var table = r.Bytes(checked(height * entrySize));
        int Length(int y) => _psb ? checked((int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(y * 4)))
            : System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(y * 2));
        long skip = 0; for (int y = 0; y < top; y++) skip += Length(y);
        r.Skip(skip);
        int capacity = 0; for (int y = top; y < top + outHeight; y++) capacity = Math.Max(capacity, Length(y));
        var packed = System.Buffers.ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            for (int y = 0; y < outHeight; y++)
            {
                token.ThrowIfCancellationRequested(); int length = Length(top + y);
                if (length > end - r.Position) throw new InvalidDataException("RLE行長が不正です。");
                r.Read(packed.AsSpan(0, length)); int input = 0, x = 0;
                while (input < length)
                {
                    int code = (sbyte)packed[input++]; if (code == -128) continue;
                    int count = code >= 0 ? code + 1 : 1 - code;
                    if (x + count > width || input + (code >= 0 ? count : 1) > length) throw new InvalidDataException("RLEデータが不正です。");
                    int from = Math.Max(x, left), to = Math.Min(x + count, left + outWidth);
                    if (from < to)
                    {
                        var dest = result.AsSpan(y * outWidth + from - left, to - from);
                        if (code >= 0) packed.AsSpan(input + from - x, to - from).CopyTo(dest); else dest.Fill(packed[input]);
                    }
                    input += code >= 0 ? count : 1; x += count;
                }
                if (x != width) throw new InvalidDataException("RLE行が不足しています。");
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(packed); }
        return result;
    }

}

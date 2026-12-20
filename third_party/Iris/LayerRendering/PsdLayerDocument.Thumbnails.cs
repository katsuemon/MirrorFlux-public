using System.Buffers.Binary;
using System.IO.Compression;

namespace LayerRendering;

public sealed partial class PsdLayerDocument
{
    public async Task<RenderedLayerImage?> RenderThumbnailAsync(string id, int size = 48, CancellationToken cancellationToken = default)
    {
        if (size is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(size));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var nodes = _roots;
            Node? node = null;
            foreach (var part in id.Split('/'))
            {
                if (!int.TryParse(part, out var index) || index < 0 || index >= nodes.Count) throw new ArgumentException("存在しないレイヤーIDです。", nameof(id));
                node = nodes[index]; nodes = node.Children;
            }
            if (node is null || node.Section != 0 || node.Adjustment is not null || node.W == 0 || node.H == 0) return null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(500);
            return await Task.Run(() => ReadThumbnail(node, size, budget.Token), budget.Token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private RenderedLayerImage ReadThumbnail(Node node, int size, CancellationToken token)
    {
        double ratio = Math.Min(1, (double)size / Math.Max(node.W, node.H));
        int w = Math.Max(1, (int)(node.W * ratio)), h = Math.Max(1, (int)(node.H * ratio));
        var rgba = new byte[w * h * 4];
        for (int p = 3; p < rgba.Length; p += 4) rgba[p] = 255;
        if(node.GeneratedFillColor is {} fill)
        {
            for(int p=0;p<rgba.Length;p+=4){rgba[p]=fill[0];rgba[p+1]=fill[1];rgba[p+2]=fill[2];}
            return new RenderedLayerImage(rgba,w,h,96,96,_icc);
        }
        var reader = new Reader(_source!); reader.Position = node.ChannelPosition;
        long readBytes = 0;
        foreach (var channel in node.Channels)
        {
            token.ThrowIfCancellationRequested();
            var end = reader.End(channel.Length);
            if (channel.Id is >= -1 and <= 2 && channel.Length >= 2)
            {
                var values = SampleThumbnailChannel(reader, node.W, node.H, w, h, end, token, ref readBytes);
                for (int p = 0; p < values.Length; p++)
                {
                    int c = channel.Id == -1 ? 3 : channel.Id;
                    rgba[p * 4 + c] = values[p];
                    if (_colorMode == 1 && c == 0) rgba[p * 4 + 1] = rgba[p * 4 + 2] = values[p];
                }
            }
            reader.Position = end;
        }
        return new RenderedLayerImage(rgba, w, h, 96, 96, _icc);
    }

    private byte[] SampleThumbnailChannel(Reader r, int width, int height, int w, int h, long end, CancellationToken token, ref long readBytes)
    {
        int compression = r.U16(); long start = r.Position;
        var output = new byte[w * h]; var row = new byte[width];
        long[]? offsets = null;
        if (compression == 1)
        {
            offsets = new long[height + 1];
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                long length = _psb ? r.U32() : r.U16();
                if (length > (long)width * 2 + 1024) throw new InvalidDataException("サムネイルのRLE行長が不正です。");
                offsets[y + 1] = checked(offsets[y] + length);
            }
            readBytes += height * (_psb ? 4L : 2L);
            start = r.Position;
            if (offsets[^1] > end - start) throw new InvalidDataException("サムネイルのチャンネル長が不正です。");
        }
        MemoryStream? packedZip = null; ZLibStream? zip = null;
        try
        {
            if (compression is 2 or 3)
            {
                if (end - start > 16 * 1024 * 1024) throw new NotSupportedException("サムネイルの圧縮データが上限を超えています。");
                readBytes += end - start;
                packedZip = new MemoryStream(r.Bytes(checked((int)(end - start))));
                zip = new ZLibStream(packedZip, CompressionMode.Decompress);
            }
            else if (compression is not (0 or 1)) throw new NotSupportedException("サムネイルの圧縮形式が未対応です。");
            int decodedRow = -1;
            for (int y = 0; y < h; y++)
            {
                token.ThrowIfCancellationRequested();
                int sourceY = (int)(((long)y * 2 + 1) * height / (h * 2));
                if (compression == 0)
                {
                    r.Position = start + (long)sourceY * width;
                    if (width > end - r.Position) throw new InvalidDataException("サムネイルのデータが不足しています。");
                    readBytes += width; r.Read(row);
                }
                else if (compression == 1)
                {
                    r.Position = start + offsets![sourceY];
                    var length = checked((int)(offsets[sourceY + 1] - offsets[sourceY]));
                    readBytes += length;
                    var packed = r.Bytes(length); int input = 0, x = 0;
                    while (input < packed.Length)
                    {
                        int control = (sbyte)packed[input++]; if (control == -128) continue;
                        int count = control >= 0 ? control + 1 : 1 - control;
                        if (count > width - x || (control >= 0 ? count : 1) > packed.Length - input) throw new InvalidDataException("サムネイルのRLEが不正です。");
                        if (control >= 0) { packed.AsSpan(input, count).CopyTo(row.AsSpan(x)); input += count; }
                        else row.AsSpan(x, count).Fill(packed[input++]);
                        x += count;
                    }
                    if (x != width) throw new InvalidDataException("サムネイルのRLE行が不足しています。");
                }
                else
                {
                    while (decodedRow < sourceY) { token.ThrowIfCancellationRequested(); zip!.ReadExactly(row); decodedRow++; }
                    if (compression == 3) for (int x = 1; x < width; x++) row[x] = unchecked((byte)(row[x] + row[x - 1]));
                }
                if (readBytes > 32 * 1024 * 1024) throw new NotSupportedException("サムネイルの読み込み上限を超えました。");
                for (int x = 0; x < w; x++) output[y * w + x] = row[(int)(((long)x * 2 + 1) * width / (w * 2))];
            }
        }
        finally { zip?.Dispose(); packedZip?.Dispose(); }
        return output;
    }
}

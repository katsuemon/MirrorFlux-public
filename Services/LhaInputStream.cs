using System.IO;

namespace MirrorFlux.Services;

/// <summary>
/// LZH/LHA を読むときに渡すストリーム。ヘッダーをたどって終端の 0 までだけを見せる。
/// 古い LZH には、終端の後ろをブロック単位まで 0 などで埋めたものがある。
/// LHA リーダー（Hst.Compression.Lha）はこの埋め草を次のヘッダーとして読み「Invalid header size」で失敗するため、ここで切り落とす。
/// ヘッダーをたどれないときは何も切らず、ファイル全体をそのまま見せる。
/// </summary>
internal sealed class LhaInputStream : Stream
{
    private readonly Stream _inner;
    private readonly long _length;

    private LhaInputStream(Stream inner, long length)
    {
        _inner = inner;
        _length = length;
    }

    /// <summary>LZH を読み取り用に開く。終端の後ろに埋め草があれば、その手前までにする。</summary>
    internal static Stream Open(string path)
    {
        var fs = File.OpenRead(path);
        try
        {
            long end = FindArchiveEnd(fs);
            fs.Position = 0;
            return end < fs.Length ? new LhaInputStream(fs, end) : fs;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>
    /// ヘッダーを順にたどり、終端の 0 の直後の位置を返す。終端がない・たどれないときはストリームの長さを返す。
    /// レベル 0・1 はヘッダー先頭の1バイト＋2、レベル 2 は先頭の2バイト、レベル 3 は24バイト目の4バイトがヘッダー全体の長さ。
    /// レベル 1 の拡張ヘッダーは圧縮サイズに含まれる。
    /// </summary>
    internal static long FindArchiveEnd(Stream stream)
    {
        long length = stream.Length;
        long position = 0;
        var header = new byte[28];
        while (position < length)
        {
            stream.Position = position;
            int first = stream.ReadByte();
            if (first == 0) return position + 1;
            if (first < 0) return length;

            header[0] = (byte)first;
            if (stream.ReadAtLeast(header.AsSpan(1), header.Length - 1, false) < 20) return length;
            if (header[2] != '-' || header[6] != '-') return length;

            long packed = BitConverter.ToUInt32(header, 7);
            long headerLength = header[20] switch
            {
                0 or 1 => header[0] + 2,
                2 => BitConverter.ToUInt16(header, 0),
                3 => BitConverter.ToUInt32(header, 24),
                _ => -1,
            };
            if (headerLength <= 0) return length;

            long next = position + headerLength + packed;
            if (next <= position || next > length) return length;
            position = next;
        }
        return length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        long remaining = _length - _inner.Position;
        if (remaining <= 0) return 0;
        return _inner.Read(buffer, offset, (int)Math.Min(count, remaining));
    }

    public override long Seek(long offset, SeekOrigin origin) => origin switch
    {
        SeekOrigin.Begin => _inner.Seek(offset, SeekOrigin.Begin),
        SeekOrigin.Current => _inner.Seek(offset, SeekOrigin.Current),
        _ => _inner.Seek(_length + offset, SeekOrigin.Begin),
    };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}

using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static partial class HeifProfile
{
    private static byte[]? DecodeAv1Item(Stream input, List<Box> properties, byte[] data, int width, int height,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file = BuildAv1File(input, properties, data, width, height);
        BitmapSource frame;
        try
        {
            using var stream = new MemoryStream(file, writable: false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad);
            frame = decoder.Frames[0];
        }
        catch (Exception ex) when (ex is NotSupportedException or System.Runtime.InteropServices.COMException or FileFormatException)
        {
            throw new NotSupportedException("AVIFの表示には、Microsoft Storeの「AV1 Video Extension」と「HEIF Image Extensions」が必要です。", ex);
        }
        if (frame.PixelWidth != width || frame.PixelHeight != height) return null;
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[checked(width * height * 4)];
        converted.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }

    private static byte[] BuildAv1File(Stream input, List<Box> properties, byte[] data, int width, int height)
    {
        var ipco = new MemoryStream();
        var spatial = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(spatial.AsSpan(4), width);
        BinaryPrimitives.WriteInt32BigEndian(spatial.AsSpan(8), height);
        WriteBox(ipco, "ispe", spatial);
        foreach (var property in properties)
        {
            input.Position = property.Start;
            var content = new byte[(int)(property.End - property.Start)];
            input.ReadExactly(content);
            WriteBox(ipco, property.Type, content);
        }
        int count = properties.Count + 1;
        var ipma = new MemoryStream();
        ipma.Write([0, 0, 0, 0, 0, 0, 0, 1, 0, 1, (byte)count]);
        for (int i = 1; i <= count; i++) ipma.WriteByte((byte)(0x80 | i));
        var iprp = new MemoryStream();
        WriteBox(iprp, "ipco", ipco.ToArray());
        WriteBox(iprp, "ipma", ipma.ToArray());

        var infe = new MemoryStream();
        infe.Write([2, 0, 0, 0, 0, 1, 0, 0]);
        infe.Write("av01"u8);
        infe.WriteByte(0);
        var iinf = new MemoryStream();
        iinf.Write([0, 0, 0, 0, 0, 1]);
        WriteBox(iinf, "infe", infe.ToArray());

        var hdlr = new byte[25];
        Encoding.ASCII.GetBytes("pict").CopyTo(hdlr, 8);
        byte[] pitm = [0, 0, 0, 0, 0, 1];
        var iloc = new byte[22];
        iloc[4] = 0x44;
        iloc[7] = 1;
        iloc[9] = 1;
        iloc[13] = 1;
        BinaryPrimitives.WriteInt32BigEndian(iloc.AsSpan(18), data.Length);

        byte[] ftyp = [.. "avif"u8, 0, 0, 0, 0, .. "avif"u8, .. "mif1"u8, .. "miaf"u8];
        int metaLength = 8 + 4 + (8 + hdlr.Length) + (8 + pitm.Length) + (8 + iloc.Length) +
            (8 + (int)iinf.Length) + (8 + (int)iprp.Length);
        int mdatOffset = 8 + ftyp.Length + metaLength + 8;
        BinaryPrimitives.WriteInt32BigEndian(iloc.AsSpan(14), mdatOffset);

        var meta = new MemoryStream();
        meta.Write([0, 0, 0, 0]);
        WriteBox(meta, "hdlr", hdlr);
        WriteBox(meta, "pitm", pitm);
        WriteBox(meta, "iloc", iloc);
        WriteBox(meta, "iinf", iinf.ToArray());
        WriteBox(meta, "iprp", iprp.ToArray());
        var file = new MemoryStream(mdatOffset + data.Length);
        WriteBox(file, "ftyp", ftyp);
        WriteBox(file, "meta", meta.ToArray());
        WriteBox(file, "mdat", data);
        return file.ToArray();
    }

    private static void WriteBox(Stream output, string type, ReadOnlySpan<byte> content)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, checked(content.Length + 8));
        Encoding.ASCII.GetBytes(type, header[4..]);
        output.Write(header);
        output.Write(content);
    }
}

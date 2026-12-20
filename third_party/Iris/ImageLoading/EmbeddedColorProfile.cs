using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Iris.Imaging;

public enum ProfilePresence { Unknown, None, Embedded }

public sealed record EmbeddedColorProfile(ProfilePresence Presence, string? Name = null, bool DeclaresSrgb = false)
{
    internal static readonly EmbeddedColorProfile Unknown = new(ProfilePresence.Unknown);
    internal static readonly EmbeddedColorProfile None = new(ProfilePresence.None);
    internal static readonly EmbeddedColorProfile Unnamed = new(ProfilePresence.Embedded);
    internal const int MaxBytes = 4 * 1024 * 1024;

    internal static EmbeddedColorProfile Read(Stream stream, long length)
    {
        if (length is < 132 or > MaxBytes) return Unnamed;
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        return Parse(bytes);
    }

    internal static EmbeddedColorProfile ReadPng(Stream stream, int length)
    {
        if (length is < 4 or > MaxBytes) return Unnamed;
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        int separator = Array.IndexOf(bytes, (byte)0, 0, Math.Min(80, length));
        if (separator < 1 || separator + 2 >= length || bytes[separator+1] != 0) return Unnamed;
        using var input = new MemoryStream(bytes, separator+2, length-separator-2);
        using var zip = new ZLibStream(input, CompressionMode.Decompress);
        try
        {
            Span<byte> header = stackalloc byte[4];
            zip.ReadExactly(header);
            uint size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size is < 132 or > MaxBytes) return Unnamed;
            var decoded = new byte[(int)size];
            header.CopyTo(decoded);
            zip.ReadExactly(decoded.AsSpan(4));
            return Parse(decoded);
        }
        catch (InvalidDataException) { return Unnamed; }
        catch (EndOfStreamException) { return Unnamed; }
    }

    internal static EmbeddedColorProfile Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 132 || !bytes.Slice(36,4).SequenceEqual("acsp"u8)) return Unnamed;
        uint size = U32(bytes);
        if (size < 132 || size > bytes.Length) return Unnamed;
        bytes = bytes[..(int)size];
        uint count = U32(bytes[128..]);
        if (count > (bytes.Length-132)/12) return Unnamed;
        for (int i=0; i<count; i++)
        {
            var tag = bytes.Slice(132+12*i,12);
            if (!tag[..4].SequenceEqual("desc"u8)) continue;
            uint offset=U32(tag[4..]), length=U32(tag[8..]);
            if (length < 12 || offset > size || length > size-offset) return Unnamed;
            var data=bytes.Slice((int)offset,(int)length);
            string? name=null;
            if (data[..4].SequenceEqual("desc"u8))
            {
                uint n=U32(data[8..]);
                if(n>0 && n<=data.Length-12) name=Encoding.ASCII.GetString(data.Slice(12,(int)Math.Min(n,256)));
            }
            else if(data[..4].SequenceEqual("mluc"u8)) name=LocalizedName(data);
            if(name != null)
            {
                name=string.Join(" ",name.Replace('\0',' ').Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
                if(name.Length>0) return new(ProfilePresence.Embedded,name);
            }
        }
        return Unnamed;
    }

    private static string? LocalizedName(ReadOnlySpan<byte> data)
    {
        if(data.Length<16)return null;
        uint count=U32(data[8..]), stride=U32(data[12..]);
        if(stride<12 || count>(data.Length-16)/stride)return null;
        string? first=null;
        for(int i=0;i<count;i++)
        {
            var record=data.Slice(16+(int)(i*stride),12);
            uint length=U32(record[4..]), offset=U32(record[8..]);
            if(length==0 || length%2!=0 || offset>data.Length || length>data.Length-offset)continue;
            bool english=record[..2].SequenceEqual("en"u8);
            if(first!=null && !english)continue;
            string value=Encoding.BigEndianUnicode.GetString(data.Slice((int)offset,(int)Math.Min(length,512)));
            if(english)return value;
            first??=value;
        }
        return first;
    }

    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);
}
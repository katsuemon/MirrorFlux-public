using System.Buffers.Binary;
using System.IO;

namespace Iris.Imaging;

internal sealed class JpegProfileParts
{
    private byte[]?[]? _parts;
    private int _size;
    private bool _invalid;

    internal void Add(Stream stream, int sequence, int total, int size)
    {
        _parts ??= new byte[total][];
        if (_invalid || sequence < 1 || sequence > total || total != _parts.Length ||
            _parts[sequence-1] != null || size > EmbeddedColorProfile.MaxBytes-_size)
        {
            _invalid = true;
            return;
        }
        var part = new byte[size];
        stream.ReadExactly(part);
        _parts[sequence-1] = part;
        _size += size;
    }

    internal EmbeddedColorProfile Finish()
    {
        if (_parts is null) return EmbeddedColorProfile.None;
        if (_invalid || _parts.Any(p => p is null)) return EmbeddedColorProfile.Unnamed;
        using var profile = new MemoryStream(_size);
        foreach (var part in _parts) profile.Write(part!);
        return EmbeddedColorProfile.Parse(profile.GetBuffer().AsSpan(0,_size));
    }
}

internal static class ContainerProfiles
{
    internal static EmbeddedColorProfile Tiff(Stream file)
    {
        Span<byte> h = stackalloc byte[8];
        file.ReadExactly(h);
        bool little = h[..2].SequenceEqual("II"u8);
        if (!little && !h[..2].SequenceEqual("MM"u8)) return EmbeddedColorProfile.Unknown;
        ushort Word(ReadOnlySpan<byte> b) => little ? BinaryPrimitives.ReadUInt16LittleEndian(b) : BinaryPrimitives.ReadUInt16BigEndian(b);
        uint Dword(ReadOnlySpan<byte> b) => little ? BinaryPrimitives.ReadUInt32LittleEndian(b) : BinaryPrimitives.ReadUInt32BigEndian(b);
        if (Word(h[2..]) != 42) return EmbeddedColorProfile.Unknown;
        file.Position = Dword(h[4..]);
        file.ReadExactly(h[..2]);
        int count = Word(h);
        if (count>4096 || file.Length-file.Position<count*12L) return EmbeddedColorProfile.Unknown;
        Span<byte> entry = stackalloc byte[12];
        for (int i=0;i<count;i++)
        {
            file.ReadExactly(entry);
            if (Word(entry)!=34675) continue;
            uint length = Dword(entry[4..]);
            file.Position = Dword(entry[8..]);
            if (Word(entry[2..])!=7 || length>file.Length-file.Position) return EmbeddedColorProfile.Unnamed;
            return EmbeddedColorProfile.Read(file,length);
        }
        return EmbeddedColorProfile.None;
    }

    internal static EmbeddedColorProfile WebP(Stream file)
    {
        Span<byte> h = stackalloc byte[12];
        file.ReadExactly(h);
        if (!h[..4].SequenceEqual("RIFF"u8) || !h[8..].SequenceEqual("WEBP"u8)) return EmbeddedColorProfile.Unknown;
        long end=8L+BinaryPrimitives.ReadUInt32LittleEndian(h[4..]);
        if (end>file.Length || end<20) return EmbeddedColorProfile.Unknown;
        for(int i=0;i<1024 && file.Position+8<=end;i++)
        {
            file.ReadExactly(h[..8]);
            uint length=BinaryPrimitives.ReadUInt32LittleEndian(h[4..]);
            long next=file.Position+length+(length&1);
            if(next>end)return EmbeddedColorProfile.Unknown;
            if(h[..4].SequenceEqual("ICCP"u8))return EmbeddedColorProfile.Read(file,length);
            file.Position=next;
        }
        return file.Position==end ? EmbeddedColorProfile.None : EmbeddedColorProfile.Unknown;
    }

    internal static EmbeddedColorProfile Bmp(Stream file)
    {
        Span<byte> header=stackalloc byte[124];
        file.ReadExactly(header[..2]);
        if(!header[..2].SequenceEqual("BM"u8))return EmbeddedColorProfile.Unknown;
        file.Position=14;
        file.ReadExactly(header[..4]);
        uint size=BinaryPrimitives.ReadUInt32LittleEndian(header);
        if(size is 12 or 40 or 52 or 56 or 64)return EmbeddedColorProfile.None;
        if(size is not (108 or 124))return EmbeddedColorProfile.Unknown;
        file.ReadExactly(header[4..(int)size]);
        uint type=BinaryPrimitives.ReadUInt32LittleEndian(header[56..]);
        if(type!=0x4d424544)return new(ProfilePresence.None,DeclaresSrgb:type==0x73524742);
        if(size!=124)return EmbeddedColorProfile.Unknown;
        file.Position=14L+BinaryPrimitives.ReadUInt32LittleEndian(header[112..]);
        uint length=BinaryPrimitives.ReadUInt32LittleEndian(header[116..]);
        return length<=file.Length-file.Position ? EmbeddedColorProfile.Read(file,length) : EmbeddedColorProfile.Unnamed;
    }
}
namespace LayerRendering;

public static class PackBits
{
    public static void Decode(ReadOnlySpan<byte> input, Span<byte> output)
    {
        int used = DecodePrefix(input, output);
        if (input[used..].ContainsAnyExcept((byte)128))
            throw new InvalidDataException("Invalid trailing PackBits data");
    }

    public static int DecodePrefix(ReadOnlySpan<byte> input, Span<byte> output)
    {
        int originalLength = input.Length;
        while (!output.IsEmpty)
        {
            if (input.IsEmpty) throw new InvalidDataException("Incomplete PackBits row");
            int code = (sbyte)input[0];
            input = input[1..];
            if (code == -128) continue;
            int count = code >= 0 ? code + 1 : 1 - code;
            int bytes = code >= 0 ? count : 1;
            if (count > output.Length || bytes > input.Length) throw new InvalidDataException("Invalid PackBits row");
            if (code >= 0) input[..count].CopyTo(output);
            else output[..count].Fill(input[0]);
            input = input[bytes..];
            output = output[count..];
        }
        return originalLength - input.Length;
    }
}

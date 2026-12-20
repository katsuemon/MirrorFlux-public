using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static partial class MonochromeReader
{
    public static BitmapSource? TryReadWireless(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5 || data[0] != 0 || data[1] != 0) return null;
        data = data[2..];
        if (!ReadDimension(ref data, out int width) || !ReadDimension(ref data, out int height) ||
            (long)width * height > Array.MaxLength / 4) return null;
        int stride = (width + 7) / 8;
        if ((long)stride * height != data.Length) return null;
        var pixels = new uint[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                pixels[y * width + x] = (data[y * stride + x / 8] & (128 >> (x & 7))) != 0 ? uint.MaxValue : 0xff000000u;
        return PackedRaster.Freeze(width, height, pixels);
    }

    private static bool ReadDimension(ref ReadOnlySpan<byte> data, out int value)
    {
        value = 0;
        while (!data.IsEmpty && value <= int.MaxValue >> 7)
        {
            int b = data[0];
            data = data[1..];
            value = (value << 7) | (b & 127);
            if ((b & 128) == 0) return value > 0;
            if (value == 0) return false;
        }
        return false;
    }

    [GeneratedRegex(@"(?m)^[ \t]*#[ \t]*define[ \t]+(\w+)_(width|height)\s+(\d+)")]
    private static partial Regex Dimensions();

    [GeneratedRegex(@"\b(char|short)\s+(\w+)_bits\s*\[\s*\]\s*=\s*\{")]
    private static partial Regex ArrayDeclaration();

    [GeneratedRegex(@"/\*[\s\S]*?\*/|//[^\r\n]*", RegexOptions.NonBacktracking)]
    private static partial Regex Comments();

    public static BitmapSource? TryReadXbm(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || data[0] is not ((byte)'#' or (byte)'/' or (byte)' ' or 9 or 10 or 13) ||
            data.IndexOf("_width"u8) < 0) return null;
        string source = Comments().Replace(Encoding.ASCII.GetString(data), " ");
        var declaration = ArrayDeclaration().Match(source);
        if (!declaration.Success) return null;
        int width = 0, height = 0;
        string id = declaration.Groups[2].Value;
        foreach (Match define in Dimensions().Matches(source[..declaration.Index]))
        {
            if (define.Groups[1].Value != id || !int.TryParse(define.Groups[3].ValueSpan, out int number)) continue;
            if (define.Groups[2].Value == "width") width = number;
            else height = number;
        }
        if (width <= 0 || height <= 0 || (long)width * height > Array.MaxLength / 4) return null;
        int wordBits = declaration.Groups[1].Value == "char" ? 8 : 16;
        var contents = source.AsSpan(declaration.Index + declaration.Length);
        int end = contents.IndexOf('}');
        if (end < 0 || (long)((width + wordBits - 1) / wordBits) * height > end) return null;
        contents = contents[..end];
        var pixels = new uint[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int start = 0; start < width; start += wordBits)
            {
                int comma = contents.IndexOf(',');
                var token = (comma >= 0 ? contents[..comma] : contents).Trim();
                if (!ReadInteger(token, out int bits) || bits >= 1 << wordBits) return null;
                contents = comma >= 0 ? contents[(comma + 1)..] : default;
                int count = Math.Min(wordBits, width - start);
                for (int i = 0; i < count; i++)
                    pixels[y * width + start + i] = (bits & (1 << i)) != 0 ? 0xff000000u : uint.MaxValue;
            }
        }
        return PackedRaster.Freeze(width, height, pixels);
    }

    private static bool ReadInteger(ReadOnlySpan<char> token, out int value)
    {
        if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(token[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value) && value >= 0;
        value = 0;
        if (token.IsEmpty) return false;
        int radix = token[0] == '0' ? 8 : 10;
        foreach (char c in token)
        {
            int digit = c - '0';
            if (digit < 0 || digit >= radix || value > ushort.MaxValue) return false;
            value = value * radix + digit;
        }
        return true;
    }
}

using System.Globalization;
using System.Text;
using System.Windows.Media.Imaging;

namespace Iris.Imaging;

internal static class XpmReader
{
    public static BitmapSource? TryDecode(ReadOnlySpan<byte> data)
    {
        bool plain = data.StartsWith("! XPM2"u8);
        if (!plain && !data.StartsWith("/* XPM */"u8)) return null;
        var lines = new Lines(data, plain);
        if (lines.Next() is not {} header) return null;
        string[] fields = header.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 4 || !int.TryParse(fields[0], out int width) || !int.TryParse(fields[1], out int height) ||
            !int.TryParse(fields[2], out int count) || !int.TryParse(fields[3], out int chars) ||
            width <= 0 || height <= 0 || count <= 0 || chars <= 0 || (long)width * height > Array.MaxLength / 4 ||
            (long)width * height * chars > data.Length || (long)count * chars > data.Length) return null;
        var palette = new Dictionary<string, uint>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            if (lines.Next() is not {} entry || entry.Length <= chars || !TryColor(entry[chars..], out uint color) ||
                !palette.TryAdd(entry[..chars], color)) return null;
        }
        var lookup = palette.GetAlternateLookup<ReadOnlySpan<char>>();
        var pixels = new uint[width * height];
        for (int y = 0; y < height; y++)
        {
            if (lines.Next() is not {} line || line.Length < width * chars) return null;
            for (int x = 0; x < width; x++)
                if (!lookup.TryGetValue(line.AsSpan(x * chars, chars), out pixels[y * width + x])) return null;
        }
        return PackedRaster.Freeze(width, height, pixels);
    }

    private static bool TryColor(string definition, out uint color)
    {
        string[] fields = definition.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        static int Priority(string key) => key switch { "c" => 5, "g" => 4, "g4" => 3, "m" => 2, "s" => 1, _ => 0 };
        int best = 0;
        string name = "";
        for (int i = 0; i < fields.Length;)
        {
            int priority = Priority(fields[i++]), start = i;
            while (i < fields.Length && Priority(fields[i]) == 0) i++;
            if (priority <= best || i == start) continue;
            best = priority;
            name = string.Join("", fields, start, i - start);
        }
        color = 0xffffffff;
        if (name.Equals("None", StringComparison.OrdinalIgnoreCase)) return true;
        if (!name.StartsWith('#')) return Names.Colors.TryGetValue(name, out color);
        int digits = (name.Length - 1) / 3;
        if (digits is < 1 or > 4 || name.Length != digits * 3 + 1) return false;
        color = 0xff000000u;
        for (int i = 0; i < 3; i++)
        {
            if (!uint.TryParse(name.AsSpan(1 + i * digits, digits), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out uint value)) return false;
            value = digits == 1 ? value * 17 : value >> ((digits - 2) * 4);
            color |= value << (16 - 8 * i);
        }
        return true;
    }

    private static class Names
    {
        internal static readonly Dictionary<string, uint> Colors = Load();
        private static Dictionary<string, uint> Load()
        {
            using var stream = typeof(XpmReader).Assembly.GetManifestResourceStream("Iris.Imaging.XpmColors")!;
            using var reader = new System.IO.StreamReader(stream);
            var colors = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            while (reader.ReadLine() is {} line)
            {
                var fields = line.Split(' ');
                uint rgb = uint.Parse(fields[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                for (int i = 1; i < fields.Length; i++) colors.Add(fields[i], 0xff000000u | rgb);
            }
            return colors;
        }
    }

    private ref struct Lines(ReadOnlySpan<byte> data, bool plain)
    {
        private ReadOnlySpan<byte> remaining = data;

        internal string? Next()
        {
            while (!remaining.IsEmpty)
            {
                if (plain)
                {
                    int end = remaining.IndexOf((byte)'\n');
                    var line = end >= 0 ? remaining[..end] : remaining;
                    remaining = end >= 0 ? remaining[(end + 1)..] : default;
                    if (line.IsEmpty || line[0] == '!') continue;
                    if (line[^1] == '\r') line = line[..^1];
                    return Encoding.Latin1.GetString(line);
                }
                if (remaining.StartsWith("/*"u8))
                {
                    int end = remaining[2..].IndexOf("*/"u8);
                    if (end < 0) return null;
                    remaining = remaining[(end + 4)..];
                }
                else if (remaining.StartsWith("//"u8))
                {
                    int end = remaining.IndexOf((byte)'\n');
                    if (end < 0) return null;
                    remaining = remaining[(end + 1)..];
                }
                else
                {
                    byte b = remaining[0];
                    remaining = remaining[1..];
                    if (b == '"') return ReadString();
                }
            }
            return null;
        }

        private string? ReadString()
        {
            StringBuilder? escaped = null;
            while (!remaining.IsEmpty)
            {
                int end = remaining.IndexOfAny((byte)'"', (byte)'\\');
                if (end < 0) return null;
                string literal = Encoding.Latin1.GetString(remaining[..end]);
                byte stop = remaining[end];
                remaining = remaining[(end + 1)..];
                if (stop == '"') return escaped == null ? literal : escaped.Append(literal).ToString();
                if (remaining.IsEmpty) return null;
                (escaped ??= new StringBuilder()).Append(literal);
                int code = remaining[0];
                remaining = remaining[1..];
                if (code is >= '0' and <= '7')
                {
                    code -= '0';
                    for (int i = 1; i < 3 && !remaining.IsEmpty && remaining[0] is >= (byte)'0' and <= (byte)'7'; i++)
                    {
                        code = code * 8 + remaining[0] - '0';
                        remaining = remaining[1..];
                    }
                }
                else if (code == 'x')
                {
                    int digits = 0;
                    code = 0;
                    while (!remaining.IsEmpty && char.IsAsciiHexDigit((char)remaining[0]))
                    {
                        int c = remaining[0];
                        code = ((code << 4) | (c <= '9' ? c - '0' : (c | 32) - 'a' + 10)) & 255;
                        remaining = remaining[1..];
                        digits++;
                    }
                    if (digits == 0) return null;
                }
                else if (code == '\n') continue;
                else if (code == '\r' && !remaining.IsEmpty && remaining[0] == '\n') { remaining = remaining[1..]; continue; }
                else code = code switch { 't' => '\t', 'r' => '\r', 'n' => '\n', _ => code };
                escaped.Append((char)(byte)code);
            }
            return null;
        }
    }
}

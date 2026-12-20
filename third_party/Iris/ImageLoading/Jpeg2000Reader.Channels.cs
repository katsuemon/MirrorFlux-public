using System.Buffers.Binary;

namespace Iris.Imaging;

internal static partial class Jpeg2000Reader
{
    private sealed class ChannelLayout
    {
        private byte[][]? palette;
        private (int Component, int Type, int Column)[]? mapping;
        private (int Channel, int Type, int Association)[]? definitions;
        private readonly record struct Channel(int Component, byte[]? Palette, int IndexBias)
        {
            public int Max(int[] maxima) => Palette == null ? maxima[Component] : 255;
            public int Value(ReadOnlySpan<int> values)
            {
                int sample = values[Component];
                return Palette == null ? sample : Palette[Math.Clamp(sample - IndexBias, 0, Palette.Length - 1)];
            }
        }
        private Channel[]? colors;
        private Channel? alpha;
        private bool premultiplied;
        private readonly record struct Opacity(Channel Channel, bool Premultiplied);
        private Opacity?[]? colorOpacity;
        private int colorSpace;
        private readonly record struct LabEncoding(uint LRange, uint LOffset, uint ARange, uint? AOffset,
            uint BRange, uint? BOffset, bool D65);
        private LabEncoding lab;
        private bool hasColorDescription;
        private RgbProfileTransform? rgbProfile;
        private byte[]? grayLookup;
        private IccLutTransform? lutProfile;

        public bool ReadBox(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
        {
            if (name.SequenceEqual("colr"u8))
            {
                hasColorDescription = true;
                if (colorSpace != 0) return true;
                if (value.Length < 3) return false;
                if (value[0] is 2 or 3)
                {
                    if (value.Length < 135 || I32(value[3..]) != value.Length - 3) return false;
                    var profile = value[3..].ToArray();
                    lutProfile = IccLutTransform.TryCreate(profile);
                    if (lutProfile != null)
                    {
                        colorSpace = lutProfile.Channels switch { 1 => 17, 3 => 16, _ => 12 };
                        return true;
                    }
                    if (profile.AsSpan(16, 4).SequenceEqual("GRAY"u8))
                    {
                        grayLookup = RgbProfileTransform.TryCreateGrayLookup(profile);
                        if (grayLookup == null) return true;
                        colorSpace = 17;
                    }
                    else
                    {
                        rgbProfile = RgbProfileTransform.TryCreate(profile, useIccSrgbPrimaries: true);
                        if (rgbProfile == null) return true;
                        colorSpace = 16;
                    }
                    return true;
                }
                if (value[0] != 1) return true;
                if (value.Length < 7) return false;
                int space = I32(value[3..]);
                if (space == 14)
                {
                    if (value.Length == 7)
                        lab = new(100, 0, 170, null, 200, null, false);
                    else
                    {
                        if (value.Length != 35) return false;
                        uint illuminant = BinaryPrimitives.ReadUInt32BigEndian(value[31..]);
                        if (illuminant is not (0x443530 or 0x443635)) return true;
                        static uint Field(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
                        lab = new(Field(value, 7), Field(value, 11), Field(value, 15), Field(value, 19),
                            Field(value, 23), Field(value, 27), illuminant == 0x443635);
                    }
                    colorSpace = space;
                }
                else if (space is 12 or 16 or 17 or 18 or 24)
                {
                    if (value.Length != 7) return false;
                    colorSpace = space;
                }
                return true;
            }
            if (name.SequenceEqual("pclr"u8)) return ReadPalette(value);
            if (name.SequenceEqual("cmap"u8))
            {
                if (mapping != null || value.Length is 0 or > 4 * 65535 || value.Length % 4 != 0) return false;
                mapping = new (int, int, int)[value.Length / 4];
                for (int i = 0; i < mapping.Length; i++, value = value[4..])
                    mapping[i] = (U16(value), value[2], value[3]);
                return true;
            }
            if (name.SequenceEqual("cdef"u8))
            {
                if (definitions != null || value.Length < 2) return false;
                int count = U16(value);
                if (count < 1 || value.Length != 2 + count * 6) return false;
                definitions = new (int, int, int)[count];
                value = value[2..];
                for (int i = 0; i < count; i++, value = value[6..])
                    definitions[i] = (U16(value), U16(value[2..]), U16(value[4..]));
                return true;
            }
            return true;
        }

        private bool ReadPalette(ReadOnlySpan<byte> data)
        {
            if (palette != null || data.Length < 3) return false;
            int entries = U16(data), columns = data[2];
            if (entries is < 1 or > 1024 || columns < 1 || data.Length < 3 + columns) return false;
            var bits = data.Slice(3, columns).ToArray();
            if (bits.Any(b => (b & 127) > 37)) return false;
            data = data[(3 + columns)..];
            int rowBytes = bits.Sum(b => (b & 127) / 8 + 1);
            if (data.Length != entries * rowBytes) return false;
            palette = Enumerable.Range(0, columns).Select(_ => new byte[entries]).ToArray();
            for (int row = 0; row < entries; row++)
                for (int c = 0; c < columns; c++)
                {
                    int depth = (bits[c] & 127) + 1;
                    int size = (depth + 7) / 8;
                    ulong max = (1UL << depth) - 1;
                    ulong sample = 0;
                    foreach (byte octet in data[..size]) sample = (sample << 8) | octet;
                    sample &= max;
                    if ((bits[c] & 128) != 0) sample ^= 1UL << (depth - 1);
                    palette[c][row] = (byte)((sample * 255 + max / 2) / max);
                    data = data[size..];
                }
            return true;
        }

        public bool Prepare(int components, int[] maxima, int[] indexBias, bool differentGrids)
        {
            if ((mapping == null) != (palette == null)) return false;
            bool previewFirst = colorSpace == 0 && mapping == null && definitions == null &&
                (components > 4 || components >= 3 && differentGrids || hasColorDescription && components == 2);
            int count = mapping?.Length ?? (previewFirst ? 1 : components);
            int colorCount = colorSpace switch { 12 => 4, 14 or 16 or 18 or 24 => 3, 17 => 1, _ => count <= 2 ? 1 : 3 };
            if (count < colorCount) return false;
            var channels = new Channel[count];
            for (int i = 0; i < count; i++)
            {
                var (component, type, column) = mapping == null ? (i, 0, 0) : mapping[i];
                if (component >= components || type is not (0 or 1) || type == 0 && column != 0 ||
                    type == 1 && (palette == null || column >= palette.Length)) return false;
                channels[i] = new(component, type == 1 ? palette![column] : null, indexBias[component]);
            }
            colors = new Channel[colorCount];
            var roles = new int[count];
            Array.Fill(roles, -1);
            var assigned = new bool[colorCount];
            var masks = new Opacity?[colorCount];
            bool implicitAlpha = count == colorCount + 1;
            int entries = definitions?.Length ?? (implicitAlpha ? count : colorCount);
            for (int i = 0; i < entries; i++)
            {
                var (channel, type, association) = definitions == null
                    ? (i, i < colorCount ? 0 : 1, i < colorCount ? i + 1 : 0) : definitions[i];
                if (channel >= count) return false;
                if (roles[channel] != -1 && (type is not (1 or 2) || roles[channel] != type)) return false;
                roles[channel] = type;
                if (type == 65535 && association == 65535) continue;
                if (type == 0)
                {
                    if (association < 1 || association > colorCount || assigned[association - 1]) return false;
                    colors[association - 1] = channels[channel];
                    assigned[association - 1] = true;
                    continue;
                }
                if (type is not (1 or 2) || association > colorCount) return false;
                int first = association == 0 ? 0 : association - 1;
                int end = association == 0 ? colorCount : association;
                for (int c = first; c < end; c++)
                {
                    if (masks[c].HasValue) return false;
                    masks[c] = new(channels[channel], type == 2);
                }
            }
            if (definitions != null && roles.Contains(-1) || assigned.Contains(false)) return false;
            var needed = colors.Select(ch => ch.Component).ToHashSet();
            foreach (var mask in masks)
                if (mask.HasValue) needed.Add(mask.Value.Channel.Component);
            if (masks.All(mask => mask == masks[0]))
            {
                alpha = masks[0]?.Channel;
                premultiplied = masks[0]?.Premultiplied == true;
            }
            else colorOpacity = masks;
            SplitFloat = colorSpace == 17 && grayLookup == null && lutProfile == null && mapping == null &&
                definitions == null && !differentGrids && maxima is [1, 255, 0x7fffff] && indexBias is [1, 0, 0];
            UsedComponents = SplitFloat ? [0, 1, 2] : needed.ToArray();
            return true;
        }

        public int[] UsedComponents { get; private set; } = [];
        public bool SplitFloat { get; private set; }
        public bool NativeGrayGrid => colorSpace == 0 && colors?.Length == 1 && alpha == null && mapping == null;
        public bool IsSycc => colorSpace is 18 or 24;
        public bool AllowsMct => !IsSycc && palette == null && (colors?.Length >= 3 || colorSpace == 0);
        public bool IsSimple(int components) => (colors!.Length != 1 || components <= 2) && lutProfile == null && colorSpace is not (12 or 14) && mapping == null && definitions == null && alpha == null;

        public void ApplyProfile(byte[] bgra, int stride, CancellationToken token)
        {
            if (rgbProfile == null && grayLookup == null) return;
            for (int row = 0; row < bgra.Length; row += stride)
            {
                token.ThrowIfCancellationRequested();
                for (int i = row; i < row + stride; i += 4)
                {
                    var pixel = bgra.AsSpan(i, 4);
                    if (grayLookup != null)
                    {
                        pixel[0] = pixel[1] = pixel[2] = grayLookup[pixel[0]];
                        continue;
                    }
                    uint converted = rgbProfile!.Convert(BinaryPrimitives.ReadUInt32LittleEndian(pixel));
                    BinaryPrimitives.WriteUInt32LittleEndian(pixel, converted);
                }
            }
        }

        private static void WriteLab(double light, double a, double b, bool d65, Span<byte> bgra)
        {
            static double Inverse(double t) => t > 6d / 29 ? t * t * t : (108d / 841) * (t - 4d / 29);
            static byte Srgb(double v) => (byte)Math.Clamp(Math.Round(255 * (v <= .0031308
                ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - .055)), 0, 255);
            double fy = (light + 16) / 116;
            double x = (d65 ? .95047 : .96422) * Inverse(fy + a / 500);
            double y = Inverse(fy);
            double z = (d65 ? 1.08883 : .82521) * Inverse(fy - b / 200);
            if (d65)
            {
                bgra[2] = Srgb(3.2404542*x - 1.5371385*y - .4985314*z);
                bgra[1] = Srgb(-.969266*x + 1.8760108*y + .041556*z);
                bgra[0] = Srgb(.0556434*x - .2040259*y + 1.0572252*z);
            }
            else
            {
                bgra[2] = Srgb(3.1338561*x - 1.6168667*y - .4906146*z);
                bgra[1] = Srgb(-.9787684*x + 1.9161415*y + .033454*z);
                bgra[0] = Srgb(.0719453*x - .2289914*y + 1.4052427*z);
            }
        }

        private double ApplyColorOpacity(Span<double> values, ReadOnlySpan<int> samples, int[] maxima)
        {
            Span<int> levels = stackalloc int[4], limits = stackalloc int[4];
            int highest = 0, highestLimit = 1;
            for (int c = 0; c < colors!.Length; c++)
            {
                var mask = colorOpacity![c];
                int level = mask?.Channel.Value(samples) ?? 1;
                int limit = mask?.Channel.Max(maxima) ?? 1;
                levels[c] = level;
                limits[c] = limit;
                if ((long)level * highestLimit > (long)highest * limit)
                {
                    highest = level;
                    highestLimit = limit;
                }
            }
            if (highest == 0) return 0;
            for (int c = 0; c < colors.Length; c++)
            {
                int max = colors[c].Max(maxima);
                double black = colorSpace switch
                {
                    12 when c == 3 => max,
                    14 when c == 1 => lab.AOffset ?? (max + 1d) * .5,
                    14 when c == 2 => lab.BOffset ?? (max + 1d) * .375,
                    18 or 24 when c > 0 => HalfRange(max),
                    _ => 0
                };
                double covered = colorOpacity![c]?.Premultiplied == true
                    ? Math.Min(values[c] * limits[c], (double)max * levels[c]) : values[c] * levels[c];
                values[c] = black + (covered - black * levels[c]) * highestLimit / ((double)limits[c] * highest);
            }
            return (double)highest / highestLimit;
        }

        public void WritePixel(ReadOnlySpan<int> samples, Span<byte> bgra, int[] maxima)
        {
            Span<double> values = stackalloc double[4];
            for (int c = 0; c < colors!.Length; c++) values[c] = colors[c].Value(samples);
            double opacity = alpha is {} a ? (double)a.Value(samples) / a.Max(maxima) : 1;
            if (colorOpacity != null)
                opacity = ApplyColorOpacity(values, samples, maxima);
            if ((premultiplied || colorOpacity != null) && opacity == 0)
            {
                bgra.Clear();
                return;
            }
            double scale = premultiplied ? 255 / opacity : 255;
            static byte Quantize(double value) => (byte)Math.Clamp(Math.Floor(value + 0.5), 0, 255);
            if (lutProfile != null)
            {
                Span<double> input = stackalloc double[4];
                for (int i = 0; i < lutProfile.Channels; i++)
                    input[i] = values[i] / colors[i].Max(maxima) * (scale / 255);
                lutProfile.WriteSrgb(input, bgra);
                bgra[3] = Quantize(opacity * 255);
                return;
            }
            if (colorSpace == 12)
            {
                double Paper(int c, double sample)
                {
                    int limit = colors[c].Max(maxima);
                    return Math.Max(0, limit - sample * (scale / 255)) / limit;
                }
                double paper = 255 * Paper(3, values[3]);
                for (int c = 0; c < 3; c++)
                    bgra[2 - c] = Quantize(paper * Paper(c, values[c]));
                bgra[3] = Quantize(opacity * 255);
                return;
            }
            if (colorSpace == 14)
            {
                var l = colors![0];
                var aChannel = colors[1];
                var bChannel = colors[2];
                double Unpack(Channel channel, double sample, uint range, double offset) =>
                    (sample * (scale / 255) - offset) * range / channel.Max(maxima);
                double light = Unpack(l, values[0], lab.LRange, lab.LOffset);
                double greenRed = Unpack(aChannel, values[1], lab.ARange, lab.AOffset ?? (aChannel.Max(maxima) + 1d) * .5);
                double blueYellow = Unpack(bChannel, values[2], lab.BRange, lab.BOffset ?? (bChannel.Max(maxima) + 1d) * .375);
                WriteLab(light, greenRed, blueYellow, lab.D65, bgra);
                bgra[3] = Quantize(opacity * 255);
                return;
            }
            if (IsSycc)
            {
                int max = colors[0].Max(maxima);
                double y = values[0];
                double Chroma(Channel channel, double sample)
                {
                    long range = channel.Max(maxima) + 1L;
                    return (sample - range / 2) * (max + 1d) / range;
                }
                double cb = Chroma(colors[1], values[1]), cr = Chroma(colors[2], values[2]);
                byte Encode(double value) => Quantize(Math.Clamp(value, 0, max) * scale / max);
                if (colorSpace == 24)
                {
                    bgra[0] = Encode(Math.Truncate(.999823 * y + 1.77204 * cb - .000008 * cr + .5));
                    bgra[1] = Encode(Math.Truncate(1.0003 * y - .344125 * cb - .7141128 * cr + .5));
                    bgra[2] = Encode(Math.Truncate(y - .0000368 * cb + 1.40199 * cr + .5));
                    bgra[3] = Quantize(opacity * 255);
                    return;
                }
                bgra[0] = Encode(y + Math.Truncate(1.772 * cb));
                bgra[1] = Encode(y - Math.Truncate(0.344 * cb + 0.714 * cr));
                bgra[2] = Encode(y + Math.Truncate(1.402 * cr));
                bgra[3] = Quantize(opacity * 255);
                return;
            }
            bgra[2] = Quantize((values[0] / colors[0].Max(maxima)) * scale);
            bgra[1] = colors.Length == 1 ? bgra[2] : Quantize((values[1] / colors[1].Max(maxima)) * scale);
            bgra[0] = colors.Length == 1 ? bgra[2] : Quantize((values[2] / colors[2].Max(maxima)) * scale);
            bgra[3] = Quantize(opacity * 255);
        }
    }
}

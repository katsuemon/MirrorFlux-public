namespace Iris.Imaging;

internal sealed partial class TiffReader
{
    private float labWhiteX = 96.425f, labWhiteZ = 82.468f;

    private bool ConfigureLabWhite()
    {
        if (!fields.TryGetValue(318, out var field)) return true;
        if (field.Count != 2 || field.Type != 5) return false;
        float x = (float)Ratio(field, 0), y = (float)Ratio(field, 1);
        if (!(x >= 0 && y > 0 && x + y <= 1)) return false;
        labWhiteX = x / y * 100;
        labWhiteZ = (1 - x - y) / y * 100;
        return true;
    }

    private uint LabPixel(byte lightness, sbyte a, sbyte b)
    {
        float l = lightness * 100f / 255;
        float fy = (l + 16) / 116;
        float y;
        if (l < 8.856f)
        {
            y = l * 100 / 903.292f;
            fy = 7.787f * (y / 100) + 16f / 116;
        }
        else y = 100 * fy * fy * fy;
        float x = InverseLab(fy + a / 500f, labWhiteX);
        float z = InverseLab(fy - b / 200f, labWhiteZ);
        uint red = LabDisplay.Channel(3.2410f * x - 1.5374f * y - 0.4986f * z);
        uint green = LabDisplay.Channel(-0.9692f * x + 1.8760f * y + 0.0416f * z);
        uint blue = LabDisplay.Channel(0.0556f * x - 0.2040f * y + 1.0570f * z);
        return 0xff000000u | red << 16 | green << 8 | blue;
    }

    private static float InverseLab(float value, float white) =>
        value >= 0.2069f ? white * value * value * value : white * (value - 0.13793f) / 7.787f;

    private static class LabDisplay
    {
        private const int Steps = 1500;
        private static readonly byte[] Levels = Enumerable.Range(0, Steps + 1)
            .Select(i => (byte)Math.Round(255 * Math.Pow((double)i / Steps, 1 / 2.4))).ToArray();

        public static uint Channel(float luminance) =>
            Levels[(int)((Math.Clamp(luminance, 1, 100) - 1) / (99f / Steps))];
    }
}

namespace Iris.Imaging;

internal sealed partial class TiffReader
{
    private bool SupportsLogImage()
    {
        if (depth != 16 || format is not (1 or 2) || predictor != 1) return false;
        if (photo == 32844) return samples == 1 && compression == 34676;
        return samples == 3 && !separate && compression is 34676 or 34677;
    }

    private bool ReadLogBlock(ReadOnlySpan<byte> data, int left, int top, int columns, int rows)
    {
        if (reversed)
        {
            byte[] ordered = new byte[data.Length];
            for (int i = 0; i < data.Length; i++) ordered[i] = BitReversal[data[i]];
            data = ordered;
        }
        bool packed = compression == 34677;
        int bytes = photo == 32844 ? 2 : 4;
        int visible = Math.Min(columns, width - left);
        for (int row = 0; row < rows; row++)
        {
            Span<uint> line = row < height - top ? pixels.AsSpan((top + row) * width + left, visible) : [];
            if (packed)
            {
                if (columns > data.Length / 3) return false;
                for (int x = 0; x < line.Length; x++)
                {
                    int i = x * 3;
                    line[x] = (uint)(data[i] << 16 | data[i + 1] << 8 | data[i + 2]);
                }
                data = data[(3 * columns)..];
            }
            else
            {
                for (int plane = 0; plane < bytes; plane++)
                    if (!ReadLogPlane(ref data, columns, line)) return false;
            }
            if (photo == 32845)
                for (int x = 0; x < line.Length; x++) line[x] = LogColor(line[x], packed);
        }
        return true;
    }

    private static bool ReadLogPlane(ref ReadOnlySpan<byte> data, int columns, Span<uint> line)
    {
        int x = 0;
        while (x < columns)
        {
            if (data.IsEmpty) return false;
            int code = data[0];
            data = data[1..];
            bool run = code >= 128;
            int count = run ? code - 126 : code;
            int stored = run ? 1 : count;
            if (count > columns - x || stored > data.Length) return false;
            int end = Math.Min(x + count, line.Length);
            for (int i = x; i < end; i++)
                line[i] = (line[i] << 8) | data[run ? 0 : i - x];
            x += count;
            data = data[stored..];
        }
        return true;
    }

    private uint LogColor(uint word, bool packed)
    {
        int code = packed ? (int)(word >> 14) : (short)(word >> 16);
        if (code <= 0) return 0xff000000;
        double luminance, u, v;
        if (packed)
        {
            luminance = Math.Pow(2, (code + 0.5) / 64 - 12);
            (u, v) = LogChroma((int)(word & 16383));
        }
        else
        {
            luminance = Math.Pow(2, (code + 0.5) / 256 - 64);
            u = ((word >> 8 & 255) + 0.5) / 410;
            v = ((word & 255) + 0.5) / 410;
        }
        float x = (float)(9 * u / (4 * v) * luminance);
        float y = (float)luminance;
        float z = (float)((12 - 3 * u - 20 * v) / (4 * v) * luminance);
        static uint Display(double component) => FloatRasterReader.Sample((float)component);
        uint red = Display(2.690 * x - 1.276 * y - 0.414 * z);
        uint green = Display(-1.022 * x + 1.978 * y + 0.044 * z);
        uint blue = Display(0.061 * x - 0.224 * y + 1.163 * z);
        return 0xff000000u | red << 16 | green << 8 | blue;
    }

    private static (double U, double V) LogChroma(int index)
    {
        if (index >= 16289) return (0.210526316, 0.473684211);
        int low = 0, high = ChromaRows.Length;
        while (low + 1 < high)
        {
            int middle = (low + high) / 2;
            if (ChromaRows[middle].Start <= index) low = middle;
            else high = middle;
        }
        var row = ChromaRows[low];
        return (row.U + (index - row.Start + 0.5) * 0.0035f, 0.016940f + (low + 0.5) * 0.0035f);
    }

    private static readonly (int Start, float U)[] ChromaRows =
    [
        (0, 0.247663f), (4, 0.243779f), (10, 0.241684f), (17, 0.237874f),
        (26, 0.235906f), (36, 0.232153f), (48, 0.228352f), (62, 0.226259f),
        (77, 0.222371f), (94, 0.220410f), (112, 0.214710f), (133, 0.212714f),
        (155, 0.210721f), (178, 0.204976f), (204, 0.202986f), (231, 0.199245f),
        (260, 0.195525f), (291, 0.193560f), (323, 0.189878f), (357, 0.186216f),
        (393, 0.186216f), (429, 0.182592f), (467, 0.179003f), (507, 0.175466f),
        (549, 0.172001f), (593, 0.172001f), (637, 0.168612f), (683, 0.168612f),
        (729, 0.163575f), (778, 0.158642f), (830, 0.158642f), (882, 0.158642f),
        (934, 0.153815f), (989, 0.153815f), (1044, 0.149097f), (1102, 0.149097f),
        (1160, 0.142746f), (1222, 0.142746f), (1284, 0.142746f), (1346, 0.138270f),
        (1411, 0.138270f), (1476, 0.138270f), (1541, 0.132166f), (1610, 0.132166f),
        (1679, 0.126204f), (1752, 0.126204f), (1825, 0.126204f), (1898, 0.120381f),
        (1975, 0.120381f), (2052, 0.120381f), (2129, 0.120381f), (2206, 0.112962f),
        (2288, 0.112962f), (2370, 0.112962f), (2452, 0.107450f), (2538, 0.107450f),
        (2624, 0.107450f), (2710, 0.107450f), (2796, 0.100343f), (2887, 0.100343f),
        (2978, 0.100343f), (3069, 0.095126f), (3164, 0.095126f), (3259, 0.095126f),
        (3354, 0.095126f), (3449, 0.088276f), (3549, 0.088276f), (3649, 0.088276f),
        (3749, 0.088276f), (3849, 0.081523f), (3954, 0.081523f), (4059, 0.081523f),
        (4164, 0.081523f), (4269, 0.074861f), (4379, 0.074861f), (4489, 0.074861f),
        (4599, 0.074861f), (4709, 0.068290f), (4824, 0.068290f), (4939, 0.068290f),
        (5054, 0.068290f), (5169, 0.063573f), (5288, 0.063573f), (5407, 0.063573f),
        (5526, 0.063573f), (5645, 0.057219f), (5769, 0.057219f), (5893, 0.057219f),
        (6017, 0.057219f), (6141, 0.050985f), (6270, 0.050985f), (6399, 0.050985f),
        (6528, 0.050985f), (6657, 0.050985f), (6786, 0.044859f), (6920, 0.044859f),
        (7054, 0.044859f), (7188, 0.044859f), (7322, 0.040571f), (7460, 0.040571f),
        (7598, 0.040571f), (7736, 0.040571f), (7874, 0.036339f), (8016, 0.036339f),
        (8158, 0.036339f), (8300, 0.036339f), (8442, 0.032139f), (8588, 0.032139f),
        (8734, 0.032139f), (8880, 0.032139f), (9026, 0.027947f), (9176, 0.027947f),
        (9326, 0.027947f), (9476, 0.023739f), (9630, 0.023739f), (9784, 0.023739f),
        (9938, 0.023739f), (10092, 0.019504f), (10250, 0.019504f), (10408, 0.019504f),
        (10566, 0.016976f), (10727, 0.016976f), (10888, 0.016976f), (11049, 0.016976f),
        (11210, 0.012639f), (11375, 0.012639f), (11540, 0.012639f), (11705, 0.009991f),
        (11873, 0.009991f), (12041, 0.009991f), (12209, 0.009016f), (12379, 0.009016f),
        (12549, 0.009016f), (12719, 0.006217f), (12892, 0.006217f), (13065, 0.005097f),
        (13240, 0.005097f), (13415, 0.005097f), (13590, 0.003909f), (13767, 0.003909f),
        (13944, 0.002340f), (14121, 0.002389f), (14291, 0.001068f), (14455, 0.001653f),
        (14612, 0.000717f), (14762, 0.001614f), (14905, 0.000270f), (15041, 0.000484f),
        (15170, 0.001103f), (15293, 0.001242f), (15408, 0.001188f), (15517, 0.001011f),
        (15620, 0.000709f), (15717, 0.000301f), (15806, 0.002416f), (15888, 0.003251f),
        (15964, 0.003246f), (16033, 0.004141f), (16095, 0.005963f), (16150, 0.008839f),
        (16197, 0.010490f), (16237, 0.016994f), (16268, 0.023659f),
    ];
}

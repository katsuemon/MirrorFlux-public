using System.Numerics;

namespace Iris.Imaging;

internal static partial class PackedRaster
{
    public static byte Channel(uint value, uint mask)
    {
        if (mask == 0) return 0;
        int shift = BitOperations.TrailingZeroCount(mask);
        uint maximum = mask >> shift;
        return (byte)((((value & mask) >> shift) * 255UL + maximum / 2) / maximum);
    }
}

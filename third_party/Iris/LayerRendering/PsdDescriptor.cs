using System.Buffers.Binary;
using System.Text;
namespace LayerRendering;

internal sealed class PsdDescriptor
{
    private readonly BinaryReader _reader;
    private PsdDescriptor(byte[] data) => _reader = new(new MemoryStream(data));
    private uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Bytes(4));
    private byte[] Bytes(int count) { if (count < 0 || count > _reader.BaseStream.Length - _reader.BaseStream.Position) throw new InvalidDataException("PSD効果データ長が不正です。"); return _reader.ReadBytes(count); }
    private string Text(int count) => Encoding.ASCII.GetString(Bytes(count));
    private string Id() { int n = checked((int)U32()); return Text(n == 0 ? 4 : n); }
    private string Unicode() => Encoding.BigEndianUnicode.GetString(Bytes(checked((int)U32() * 2)));
    private double Double() => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(Bytes(8)));
    private Dictionary<string, object> Descriptor(int depth)
    {
        if (depth > 24) throw new InvalidDataException("PSD効果の入れ子が深すぎます。");
        Unicode(); Id(); int count = checked((int)U32());
        if (count > 10000) throw new InvalidDataException("PSD効果項目が多すぎます。");
        var result = new Dictionary<string, object>();
        for (int i = 0; i < count; i++) result.Add(Id(), Value(Text(4), depth + 1));
        return result;
    }
    private object Value(string type, int depth) => type switch
    {
        "bool" => _reader.ReadByte() != 0,
        "long" => unchecked((int)U32()),
        "doub" => Double(),
        "UntF" => Unit(),
        "enum" => Enum(),
        "Objc" or "GlbO" => Descriptor(depth),
        "TEXT" => Unicode(),
        "type" or "GlbC" => Class(),
        "tdta" or "alis" => Bytes(checked((int)U32())),
        "VlLs" => List(depth),
        _ => throw new NotSupportedException("PSD効果のデータ型が未対応です: " + type)
    };
    private object Unit() { Text(4); return Double(); }
    private object Enum() { Id(); return Id(); }
    private object Class() { Unicode(); return Id(); }
    private object List(int depth)
    {
        int count = checked((int)U32()); if (count > 10000 || depth > 24) throw new InvalidDataException();
        var result = new List<object>(); for (int i = 0; i < count; i++) result.Add(Value(Text(4), depth + 1)); return result;
    }
    public static Dictionary<string, object> ReadAdjustment(byte[] data)
    {
        var r=new PsdDescriptor(data);
        if(r.U32()!=16)throw new NotSupportedException("Unsupported adjustment descriptor version");
        return r.Descriptor(0);
    }
    public static Dictionary<string, object> ReadEffects(byte[] data)
    {
        var r = new PsdDescriptor(data);
        if (r.U32() != 0 || r.U32() != 16) throw new NotSupportedException("PSD効果のバージョンが未対応です。");
        return r.Descriptor(0);
    }
}

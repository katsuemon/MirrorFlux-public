using System.Buffers.Binary;
using System.IO;

namespace Iris.Imaging;

internal static partial class Jpeg2000Reader
{
    private sealed class MctHeader
    {
        private sealed record Collection(int[] Input, int[] Output, int Matrix, int Offset);
        private readonly Dictionary<(int Kind, int Id), double[]> arrays = [];
        private readonly Dictionary<int, Collection[]> stages = [];
        private sealed class Fragment(int last)
        {
            public readonly MemoryStream Data = new();
            public readonly int Last = last;
            public int Next;
        }
        private readonly Dictionary<(int Marker, int Id), Fragment> fragments = [];
        private byte[]? order;

        public static bool ReadDepths(ReadOnlySpan<byte> data, out int[] maxima, out int[] bias)
        {
            maxima = bias = [];
            if (data.Length < 3) return false;
            int count = U16(data);
            bool shared = (count & 0x8000) != 0;
            count &= 0x7fff;
            if (count is 0 or > 16384 || data.Length != 2 + (shared ? 1 : count)) return false;
            maxima = new int[count];
            bias = new int[count];
            for (int c = 0; c < maxima.Length; c++)
            {
                int entry = data[shared ? 2 : 2 + c], depth = 1 + (entry & 127);
                if (depth > 31) return false;
                maxima[c] = (int)((1u << depth) - 1);
                bias[c] = entry >= 128 ? 1 << (depth - 1) : 0;
            }
            return true;
        }

        public bool Read(int marker, ReadOnlySpan<byte> data)
        {
            if (marker == 0xff77)
            {
                if (order != null || data.Length < 1 || data.Length != 1 + data[0]) return false;
                order = data[1..].ToArray();
                return true;
            }
            int prefix = marker == 0xff74 ? 4 : 3;
            if (data.Length < prefix) return false;
            int number = U16(data), id = marker == 0xff74 ? U16(data[2..]) : data[2];
            data = data[prefix..];
            var key = (marker, id);
            if (number == 0)
            {
                if (data.Length < 2 || fragments.ContainsKey(key)) return false;
                int last = U16(data);
                data = data[2..];
                if (last == 0) return ReadPayload(marker, id, data);
                fragments.Add(key, new Fragment(last));
            }
            if (!fragments.TryGetValue(key, out var fragment) || number != fragment.Next++) return false;
            fragment.Data.Write(data);
            if (number != fragment.Last) return true;
            fragments.Remove(key);
            return ReadPayload(marker, id, fragment.Data.GetBuffer().AsSpan(0, (int)fragment.Data.Length));
        }

        private bool ReadPayload(int marker, int id, ReadOnlySpan<byte> data)
        {
            if (marker == 0xff74) return ReadArray(id, data);
            if (data.Length < 2) return false;
            int count = U16(data);
            data = data[2..];
            if (count == 0 || count > data.Length / 10) return false;
            var collections = new Collection[count];
            var assigned = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                if (data.IsEmpty || data[0] != 1) return false;
                data = data[1..];
                if (!ReadIndices(ref data, out var input) || !ReadIndices(ref data, out var output) ||
                    data.Length < 3 || data[0] != 0) return false;
                foreach (int c in output)
                {
                    if (!assigned.Add(c)) return false;
                }
                collections[i] = new(input, output, data[2], data[1]);
                data = data[3..];
            }
            return data.IsEmpty && stages.TryAdd(id, collections);
        }

        private static bool ReadIndices(ref ReadOnlySpan<byte> data, out int[] indices)
        {
            indices = [];
            if (data.Length < 2) return false;
            int field = U16(data), count = field & 0x7fff, size = 1 + (field >> 15);
            if (count == 0 || count > (data.Length - 2) / size) return false;
            data = data[2..];
            indices = new int[count];
            for (int i = 0; i < count; i++, data = data[size..])
            {
                indices[i] = size == 1 ? data[0] : U16(data);
                if (indices[i] >= 16384) return false;
            }
            return true;
        }

        private bool ReadArray(int field, ReadOnlySpan<byte> data)
        {
            int kind = (field >> 8) & 3, type = (field >> 10) & 3;
            if ((field >> 12) != 0 || kind is not (1 or 2)) return false;
            int size = type switch { 0 => 2, 3 => 8, _ => 4 };
            if (data.IsEmpty || data.Length % size != 0) return false;
            var values = new double[data.Length / size];
            for (int i = 0; i < values.Length; i++, data = data[size..])
            {
                values[i] = type switch
                {
                    0 => BinaryPrimitives.ReadInt16BigEndian(data),
                    1 => I32(data),
                    2 => BinaryPrimitives.ReadSingleBigEndian(data),
                    _ => BinaryPrimitives.ReadDoubleBigEndian(data)
                };
                if (!double.IsFinite(values[i])) return false;
            }
            return arrays.TryAdd((kind, field & 255), values);
        }

        public MctTransform? Resolve(MctHeader? tile, int[] sampleX, int[] sampleY, int outputCount)
        {
            var sequence = tile?.order ?? order ?? [];
            if (fragments.Count != 0 || tile?.fragments.Count > 0) return null;
            var result = new MctStage[sequence.Length][];
            for (int i = 0; i < sequence.Length; i++)
            {
                int id = sequence[i];
                var collections = tile?.stages.GetValueOrDefault(id) ?? stages.GetValueOrDefault(id);
                if (collections == null) return null;
                var stage = new MctStage[collections.Length];
                for (int j = 0; j < stage.Length; j++)
                {
                    var c = collections[j];
                    double[]? ArrayFor(int kind, int index) => index == 0 ? null :
                        tile?.arrays.GetValueOrDefault((kind,index)) ?? arrays.GetValueOrDefault((kind,index));
                    var matrix = ArrayFor(1, c.Matrix);
                    var offset = ArrayFor(2, c.Offset);
                    if (c.Matrix != 0 && matrix?.Length != (long)c.Input.Length * c.Output.Length ||
                        c.Offset != 0 && offset?.Length != c.Output.Length) return null;
                    stage[j] = new(c.Input, c.Output, matrix, offset);
                }
                result[i] = stage;
            }
            return MctTransform.Create(result, sampleX, sampleY, outputCount);
        }
    }

    private sealed record MctStage(int[] Input, int[] Output, double[]? Matrix, double[]? Offset);
    private sealed record MctGroup(int[] Inputs, int[] Outputs, MctStage[][] Stages);

    private sealed record MctTransform(int[] GridSources, MctGroup[] Groups, int WorkspaceSize)
    {
        public static MctTransform? Create(MctStage[][] stages, int[] sampleX, int[] sampleY, int outputCount)
        {
            var channels = Enumerable.Range(0, sampleX.Length).ToArray();
            if (stages.Length == 0) return outputCount == channels.Length ? new(channels, [], channels.Length) : null;
            var groups = channels.GroupBy(c => (sampleX[c], sampleY[c])).Select(g => g.ToArray()).ToArray();

            var original = new int[channels.Length];
            for (int g = 0; g < groups.Length; g++)
                foreach (int c in groups[g]) original[c] = g;
            var groupedStages = new MctStage[groups.Length][][];
            for (int g = 0; g < groups.Length; g++) groupedStages[g] = new MctStage[stages.Length][];
            int[] source = original;
            int workspace = Math.Max(original.Length, outputCount);
            for (int step = 0; step < stages.Length; step++)
            {
                var collections = new List<MctStage>?[groups.Length];
                int count = step == stages.Length - 1 ? outputCount :
                    1 + Math.Max(stages[step].Max(c => c.Output.Max()), stages[step + 1].Max(c => c.Input.Max()));
                var destination = new int[count];
                Array.Fill(destination, -1);
                Array.Copy(original, destination, Math.Min(original.Length, count));
                workspace = Math.Max(workspace, count);
                foreach (var collection in stages[step])
                {
                    if (collection.Input.Any(c => c >= source.Length) || collection.Output.Any(c => c >= destination.Length)) return null;
                    int group = source[collection.Input[0]];
                    if (group < 0) return null;
                    foreach (int c in collection.Input)
                        if (source[c] != group) return null;
                    foreach (int c in collection.Output) destination[c] = group;
                    (collections[group] ??= []).Add(collection);
                }
                for (int g = 0; g < groups.Length; g++)
                    groupedStages[g][step] = collections[g]?.ToArray() ?? [];
                source = destination;
            }
            if (source.Any(g => g < 0)) return null;
            var outputs = Enumerable.Range(0, outputCount).ToArray();
            var outputGroups = outputs.ToLookup(c => source[c]);
            var plans = new MctGroup[groups.Length];
            for (int g = 0; g < groups.Length; g++)
                plans[g] = new(groups[g], outputGroups[g].ToArray(), groupedStages[g]);
            return new(outputs.Select(c => c < original.Length && source[c] == original[c] ? c : groups[source[c]][0]).ToArray(), plans, workspace);
        }

        public int[][] Apply(int[][] planes, ComponentCoding[] coding, int[] maxima, int[] bias, int[] usedComponents, CancellationToken token)
        {
            var result = new int[GridSources.Length][];
            foreach (int c in usedComponents)
                result[c] = GridSources[c] == c ? planes[c] : new int[planes[GridSources[c]].Length];
            var input = new double[WorkspaceSize];
            var output = new double[WorkspaceSize];
            foreach (var group in Groups)
            {
                var outputs = group.Outputs.Where(c => result[c] != null).ToArray();
                if (outputs.Length != 0)
                    ApplyGroup(group, outputs, planes, result, input, output, coding, maxima, bias, token);
            }
            return result;
        }

        private static void ApplyGroup(MctGroup group, int[] outputs, int[][] planes, int[][] result,
            double[] input, double[] output, ComponentCoding[] coding, int[] maxima, int[] bias, CancellationToken token)
        {
            var stages = group.Stages;
            for (int p = 0; p < planes[group.Inputs[0]].Length; p++)
            {
                if ((p & 1023) == 0) token.ThrowIfCancellationRequested();
                foreach (int c in group.Inputs)
                    input[c] = coding[c].Reversible ? (double)planes[c][p] : BitConverter.Int32BitsToSingle(planes[c][p]);
                for (int step = 0; step < stages.Length; step++)
                {
                    Array.Clear(output);
                    foreach (var collection in stages[step])
                    {
                        for (int row = 0; row < collection.Output.Length; row++)
                        {
                            double offset = collection.Offset?[row] ?? 0;
                            double value = 0;
                            if (collection.Matrix is {} matrix)
                            {
                                int start = row * collection.Input.Length;
                                for (int k = 0; k < collection.Input.Length; k++)
                                    value += matrix[start + k] * input[collection.Input[k]];
                            }
                            else if (row < collection.Input.Length) value += input[collection.Input[row]];
                            if (step == stages.Length - 1 && offset == Math.Truncate(offset)) value = Math.Round(value);
                            output[collection.Output[row]] = value + offset;
                        }
                    }
                    (input, output) = (output, input);
                }
                foreach (int c in outputs)
                {
                    int half = HalfRange(maxima[c]);
                    result[c][p] = (int)Math.Clamp(Math.Round(input[c]) + bias[c], 0, maxima[c]) - half;
                }
            }
        }
    }
}

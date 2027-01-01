namespace Cpp2Cs;

static class CaseGenerator
{
    static readonly float[] Singles = [0, 1, -1, float.MinValue, float.MaxValue, -0f, float.NaN, float.PositiveInfinity, float.NegativeInfinity];
    static readonly double[] Doubles = [0, 1, -1, double.MinValue, double.MaxValue, -0d, double.NaN, double.PositiveInfinity, double.NegativeInfinity];

    static ulong Boundary(ValueLayout value, int index)
    {
        if (value.Code == 2) return (uint)index & 1;
        if (value.Code == 12) return BitConverter.SingleToUInt32Bits(Singles[index % Singles.Length]);
        if (value.Code == 13) return BitConverter.DoubleToUInt64Bits(Doubles[index % Doubles.Length]);
        ulong sign = 1UL << (value.Size * 8 - 1);
        return index switch
        {
            0 => 0,
            1 => 1,
            2 => ulong.MaxValue,
            3 => sign,
            4 => sign - 1,
            5 => 2,
            6 => ulong.MaxValue - 1,
            7 => sign + 1,
            _ => 3
        };
    }

    public static IEnumerable<byte[][]> Generate(ValueLayout[] inputs, int cases, int seed)
    {
        var random = new Random(seed);
        var lanes = inputs.SelectMany((input, i) => input.Lanes().Select(l => (Index: i, l.Offset, l.Layout))).ToArray();
        for (int n = 0; n < cases; n++)
        {
            var values = inputs.Select(v => new byte[v.Size]).ToArray();
            for (int j = 0; j < lanes.Length; j++)
            {
                var (index, offset, layout) = lanes[j];
                var bytes = values[index].AsSpan(offset, layout.Size);
                if (n < 9 || n < 18 && lanes.Length > 1)
                {
                    int boundary = n < 9 ? n : (n + j) % 9;
                    BitConverter.GetBytes(Boundary(layout, boundary)).AsSpan(0, layout.Size).CopyTo(bytes);
                }
                else
                {
                    random.NextBytes(bytes);
                    if (layout.Code == 2) bytes[0] &= 1;
                }
            }
            yield return values;
            if (inputs.Length == 0) yield break;
        }
    }

    static readonly string[] Strings = ["", "A", "0123", " \t\n", "é水", "🌍", "a\0b", "sample"];

    public static IEnumerable<CaseValue[]> Generate(Leaf leaf, int cases, int seed)
    {
        if (!leaf.Constructor && !leaf.Inputs.Any(v => v.Reference))
        {
            foreach (var values in Generate(leaf.Inputs, cases, seed))
                yield return values.Select(b => new CaseValue(b)).ToArray();
            yield break;
        }
        var random = new Random(seed);
        int boundaries = Math.Min(18, cases);
        for (int index = 0; index < cases; index++)
        {
            int n = leaf.HasExceptionTrap && index < boundaries ? (index + 1) % boundaries : index;
            int lane = 0;
            CaseValue Create(ValueLayout layout, bool required = false)
            {
                if (!layout.Reference)
                {
                    byte[] data = new byte[layout.Size];
                    foreach (var (offset, value) in layout.Lanes())
                    {
                        var bytes = data.AsSpan(offset, value.Size);
                        if (n < 18)
                            BitConverter.GetBytes(Boundary(value, n < 9 ? n : (n + lane++) % 9))[..value.Size].CopyTo(bytes);
                        else
                        {
                            random.NextBytes(bytes);
                            if (value.Code == 2) bytes[0] &= 1;
                        }
                    }
                    return new(data);
                }
                if (!required && (n == 0 || n >= 18 && random.Next(8) == 0)) return CaseValue.Null;
                if (layout.Code == 14)
                    return CaseValue.Text(n < 18 ? Strings[(n - 1) % Strings.Length] :
                        new string(Enumerable.Range(0, random.Next(17)).Select(_ => (char)random.Next(65536)).ToArray()));
                if (layout.Element is { } element)
                {
                    int length = n < 18 ? (n - 1) % 9 : random.Next(9);
                    int[]? shape = null;
                    if (layout.Rank > 1)
                    {
                        shape = n >= 18 ? Enumerable.Range(0, layout.Rank).Select(_ => random.Next(4)).ToArray()
                            : length < 2 ? Enumerable.Repeat(length, layout.Rank).ToArray()
                            : layout.Rank == 2 ? [2, 3] : [2, 2, 2];
                        length = shape.Aggregate(1, (a, b) => a * b);
                    }
                    return new([], Enumerable.Range(0, length).Select(_ => Create(element)).ToArray(), Shape: shape);
                }
                return new([], layout.Fields.Select(f => Create(f.Layout)).ToArray());
            }
            var inputs = leaf.Inputs.Select((input, i) => Create(input, i == 0 && leaf.Instance)).ToArray();
            if (leaf.Constructor)
            {
                var receiver = leaf.Inputs[0];
                inputs[0] = receiver.Composite ? new(new byte[receiver.Size]) :
                    new([], receiver.Fields.Select(f => f.Layout.Reference ? CaseValue.Null : new(new byte[f.Layout.Size])).ToArray());
            }
            yield return inputs;
        }
    }

    public static void Minimize(Leaf leaf, CaseValue[] inputs, Func<bool> mismatch)
    {
        List<ValueLayout> layouts = [];
        List<byte[]> data = [];
        int attempts = 0;
        void Reduce(ValueLayout layout, CaseValue[] values, int index, bool required = false)
        {
            if (++attempts > 128) return;
            var value = values[index];
            if (value.IsNull) return;
            if (!layout.Reference)
            {
                layouts.Add(layout);
                data.Add(value.Data);
                return;
            }
            bool Try(CaseValue smaller)
            {
                values[index] = smaller;
                if (mismatch()) return true;
                values[index] = value;
                return false;
            }
            if (!required && Try(CaseValue.Null)) return;
            if (layout.Code == 14)
            {
                for (int i = 0; i < value.Data.Length; i += 2)
                    if (Try(new(value.Data[..i]))) break;
                return;
            }
            if (layout.Element != null && value.Shape == null)
            {
                for (int i = 0; i < value.Items!.Length; i++)
                    if (Try(new([], value.Items[..i]))) break;
            }
            var items = values[index].Items!;
            for (int i = 0; i < items.Length; i++) Reduce(layout.Element ?? layout.Fields[i].Layout, items, i);
        }
        for (int i = 0; i < inputs.Length; i++) Reduce(leaf.Inputs[i], inputs, i, leaf.Instance && i == 0);
        Minimize([.. layouts], [.. data], mismatch);
    }

    static void Minimize(ValueLayout[] layouts, byte[][] inputs, Func<bool> mismatch)
    {
        int attempts = 0;
        for (int i = 0; i < inputs.Length; i++)
        {
            foreach (var (offset, layout) in layouts[i].Lanes())
            {
                var bytes = inputs[i].AsSpan(offset, layout.Size);
                byte[] saved = bytes.ToArray();
                bool reduced = false;
                bool signed = layout.Code is 4 or 6 or 8 or 10;
                int simpleCount = signed || layout.Floating ? 3 : 2;
                for (int n = 0; n < simpleCount; n++)
                {
                    var simpler = BitConverter.GetBytes(Boundary(layout, n)).AsSpan(0, layout.Size);
                    if (simpler.SequenceEqual(saved)) { reduced = true; break; }
                    if (++attempts > 128) return;
                    simpler.CopyTo(bytes);
                    if (mismatch()) { reduced = true; break; }
                    saved.CopyTo(bytes);
                }
                if (reduced || layout.Floating) continue;
                bool negative = signed && bytes[^1] >= 128;
                ulong bits = 0;
                for (int j = bytes.Length - 1; j >= 0; j--) bits = (bits << 8) | bytes[j];
                ulong mask = ulong.MaxValue >> (64 - bytes.Length * 8);
                ulong low = 0, high = negative ? unchecked(0UL - bits) & mask : bits;
                while (high - low > 1)
                {
                    if (++attempts > 128) return;
                    ulong mid = low + (high - low) / 2;
                    ulong trial = negative ? unchecked(0UL - mid) : mid;
                    BitConverter.GetBytes(trial).AsSpan(0, layout.Size).CopyTo(bytes);
                    if (mismatch())
                    {
                        high = mid;
                        bytes.CopyTo(saved);
                    }
                    else
                    {
                        low = mid;
                        saved.CopyTo(bytes);
                    }
                }
            }
        }
    }
}

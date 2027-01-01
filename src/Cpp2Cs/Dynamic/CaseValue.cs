using System.Runtime.InteropServices;

namespace Cpp2Cs;

sealed record CaseValue(byte[] Data, CaseValue[]? Items = null, bool IsNull = false, int[]? Shape = null)
{
    public static readonly CaseValue Null = new([], IsNull: true);
    public static CaseValue Text(string text) => new(MemoryMarshal.AsBytes(text.AsSpan()).ToArray());
    public string AsString() => new(MemoryMarshal.Cast<byte, char>(Data));

    public int[] Indices(int index)
    {
        if (Shape == null) return [index];
        var result = new int[Shape.Length];
        for (int i = Shape.Length - 1; i >= 0; i--)
        {
            result[i] = index % Shape[i];
            index /= Shape[i];
        }
        return result;
    }

    public string Format(ValueLayout layout)
    {
        if (IsNull) return "null";
        if (layout.Code == 14) return "utf16:" + Convert.ToHexString(Data);
        if (layout.Element is { } element)
            return (Shape == null ? "" : string.Join("x", Shape)) +
                "[" + string.Join(",", Items!.Select(item => item.Format(element))) + "]";
        if (layout.Code == 0x12)
            return "{" + string.Join(",", layout.Fields.Select((f, i) => f.Name + ":" + Items![i].Format(f.Layout))) + "}";
        return Convert.ToHexString(layout.Clean(Data));
    }
}

record Difference(string Path, string Native, string Managed);

record Observation(CaseValue Result, CaseValue[] Inputs)
{
    public Difference? Compare(Observation other, Leaf leaf, ValueComparison comparison)
    {
        Difference? Find(ValueLayout layout, CaseValue left, CaseValue right, string path)
        {
            Difference Here() => new(path, left.Format(layout), right.Format(layout));
            if (left.IsNull || right.IsNull) return left.IsNull == right.IsNull ? null : Here();
            if (layout.Code == 14) return left.Data.AsSpan().SequenceEqual(right.Data) ? null : Here();
            if (layout.Element is { } element)
            {
                if (left.Shape != null && !left.Shape.AsSpan().SequenceEqual(right.Shape))
                    return new(path + ".Shape", string.Join("x", left.Shape), string.Join("x", right.Shape!));
                if (left.Items!.Length != right.Items!.Length)
                    return new(path + ".Length", left.Items.Length.ToString(), right.Items.Length.ToString());
                for (int i = 0; i < left.Items.Length; i++)
                    if (Find(element, left.Items[i], right.Items[i], $"{path}[{string.Join(",", left.Indices(i))}]") is { } diff) return diff;
                return null;
            }
            if (!layout.Reference && comparison.Equal(layout, left.Data, right.Data)) return null;
            if (!layout.Composite && !layout.Reference) return Here();
            for (int i = 0; i < layout.Fields.Length; i++)
            {
                var field = layout.Fields[i];
                CaseValue Field(CaseValue value) => layout.Composite
                    ? new(value.Data.AsSpan(field.Offset, field.Layout.Size).ToArray()) : value.Items![i];
                if (Find(field.Layout, Field(left), Field(right), path + "." + field.Name) is { } diff) return diff;
            }
            return null;
        }

        if (Find(leaf.Result, Result, other.Result, "return") is { } result) return result;
        for (int i = 0; i < Inputs.Length; i++)
        {
            if (i < leaf.ArgumentCount && !leaf.Inputs[i].Mutable) continue;
            string path = i >= leaf.ArgumentCount ? leaf.Statics[i - leaf.ArgumentCount].Path : i == 0 && leaf.Instance ? "this" : $"arg[{i - (leaf.Instance ? 1 : 0)}]";
            if (Find(leaf.Inputs[i], Inputs[i], other.Inputs[i], path) is { } diff) return diff;
        }
        return null;
    }
}

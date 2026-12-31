namespace Cpp2Cs;

readonly record struct ValueComparison(ulong Ulp, double Epsilon)
{
    public bool Equal(ValueLayout layout, ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.SequenceEqual(right)) return true;
        if (layout.Floating)
        {
            bool single = layout.Size == 4;
            double a = single ? BitConverter.ToSingle(left) : BitConverter.ToDouble(left);
            double b = single ? BitConverter.ToSingle(right) : BitConverter.ToDouble(right);
            if (double.IsNaN(a) || double.IsNaN(b)) return double.IsNaN(a) && double.IsNaN(b);
            if (!double.IsFinite(a) || !double.IsFinite(b)) return false;
            if (Epsilon > 0 && Math.Abs(a - b) <= Epsilon) return true;
            ulong x = Ordered(left), y = Ordered(right);
            return Math.Max(x, y) - Math.Min(x, y) <= Ulp;
        }
        if (!layout.Composite) return false;
        foreach (var field in layout.Fields)
            if (!Equal(field.Layout, left.Slice(field.Offset, field.Layout.Size), right.Slice(field.Offset, field.Layout.Size)))
                return false;
        return true;
    }

    static ulong Ordered(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 4)
        {
            uint bits = BitConverter.ToUInt32(bytes);
            return (bits >> 31) != 0 ? (1U << 31) - (bits & 0x7fffffffU) : bits ^ (1U << 31);
        }
        ulong wide = BitConverter.ToUInt64(bytes);
        return (wide >> 63) != 0 ? (1UL << 63) - (wide & 0x7fffffffffffffffUL) : wide ^ (1UL << 63);
    }
}

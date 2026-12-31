using Xunit;

namespace Cpp2Cs.Tests;

public class ValueTests
{
    static readonly ValueLayout Integer = new("System.Int32", 4, 8, []);
    static readonly ValueLayout Single = new("System.Single", 4, 12, []);
    static readonly ValueLayout Double = new("System.Double", 8, 13, []);

    static ValueLayout Struct(ValueLayout element, int count) => new("Sample", element.Size * count, 17,
        [.. Enumerable.Range(0, count).Select(i => new ValueField($"F{i}", element.Size * i, element))]);

    [Fact]
    public void Win64ReservesShadowSpaceAndShiftsSlotsForBuffer()
    {
        var vector = Struct(Single, 3);
        var plan = Win64Call.Build([Integer, Single, vector, Double], vector);
        ulong sp = plan.Constants.Single(c => c.Target.Register == 44).Value;
        Assert.Equal(8UL, sp % 16);
        Assert.Contains(plan.Constants, c => c.Target.Register == 38 && c.Value == plan.Outputs.Single().Source.Address);
        Assert.Equal(40, plan.Inputs[0].Target.Register);
        Assert.Equal(124, plan.Inputs[1].Target.Register);
        Assert.Contains(plan.Constants, c => c.Target.Register == 107 && c.Value == plan.Inputs[2].Target.Address);
        Assert.Equal(sp + 40, plan.Inputs[3].Target.Address);
        Assert.Contains(plan.Constants, c => c.Target.Address == sp + 48 && c.Value == 0);
    }

    [Fact]
    public void ArmUsesIndependentBanksAndIndirectReturn()
    {
        var large = Struct(Integer, 5);
        var pair = Struct(Integer, 3);
        var hfa = Struct(Double, 4);
        var plan = Arm64Call.Build([hfa, pair, large, hfa, Single], large);
        Assert.Equal(0UL, plan.Constants.Single(c => c.Target.Register == 4).Value % 16);
        Assert.Contains(plan.Constants, c => c.Target.Register == 207 && c.Value == plan.Outputs.Single().Source.Address);
        Assert.Equal(new[] { 104, 105, 106, 107, 199, 200, 0, 108, 109, 110, 111, 0 },
            plan.Inputs.Select(i => i.Target.Register));
        Assert.Contains(plan.Constants, c => c.Target.Register == 201 && c.Value == plan.Inputs[6].Target.Address);
        Assert.Contains(plan.Constants, c => c.Target.Register == 202 && c.Value == 0);
        Assert.Equal(new[] { 199, 200 }, Arm64Call.Build([], pair).Outputs.Select(o => o.Source.Register));
        Assert.Equal(new[] { 104, 105, 106, 107 }, Arm64Call.Build([], hfa).Outputs.Select(o => o.Source.Register));
    }

    [Fact]
    public void IndirectReturnDoesNotReplaceTheReceiver()
    {
        var receiver = (Struct(Integer, 2) with { ByRef = true }).Argument;
        var result = Struct(Integer, 5);
        Assert.Equal(40, Win64Call.Build([receiver], result).Inputs.Single().Target.Register);
        Assert.Equal(199, Arm64Call.Build([receiver], result).Inputs.Single().Target.Register);
    }

    [Fact]
    public void PaddingIsNeitherComparedNorReported()
    {
        var padded = new ValueLayout("Padded", 12, 17, [new("X", 0, new("System.Byte", 1, 5, [])), new("Y", 4, Integer)]);
        byte[] data = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        byte[] clean = [1, 0, 0, 0, 5, 6, 7, 8, 0, 0, 0, 0];
        Assert.True(default(ValueComparison).Equal(padded, data, clean));
        Assert.Equal(Convert.ToHexString(clean), new CaseValue(data).Format(padded));
        data[4]++;
        Assert.False(default(ValueComparison).Equal(padded, data, clean));
    }

    [Fact]
    public void DarwinWidensSignedRegistersAndPacksSpills()
    {
        ValueLayout small = new("System.SByte", 1, 4, []);
        ValueLayout choice = new("Choice", 2, 6, [], "Sample.dll");
        ValueLayout[] args = [small, choice, .. Enumerable.Repeat(Integer, 6), small, choice, Integer, small];
        var plan = Arm64Call.Build(args, Integer, true);
        Assert.Equal([true, true, false], plan.Inputs.Take(3).Select(i => i.Target.Widen));
        ulong sp = plan.Constants.Single(c => c.Target.Register == 4).Value;
        Assert.Equal([sp, sp + 2, sp + 4, sp + 8], plan.Inputs.Skip(8).Select(i => i.Target.Address));
        Assert.Contains(plan.Constants, c => c.Target.Address == sp + 16);
        var standard = Arm64Call.Build(args, Integer);
        Assert.False(standard.Inputs[0].Target.Widen);
        Assert.Equal(8UL, standard.Inputs[9].Target.Address - standard.Inputs[8].Target.Address);
    }

    [Fact]
    public void BoundariesPrecedeReproducibleFuzzCases()
    {
        string[] Corpus(int seed) => CaseGenerator.Generate([Struct(Single, 3), Double, Integer], 30, seed)
            .Select(inputs => Convert.ToHexString(inputs.SelectMany(b => b).ToArray())).ToArray();
        var cases = Corpus(17);
        Assert.Equal(cases, Corpus(17));
        Assert.NotEqual(cases[^1], Corpus(18)[^1]);
        Assert.Equal(30, cases.Length);
        Assert.NotEqual(cases[9][..8], cases[9][8..16]);
        var singles = CaseGenerator.Generate([Single], 9, 1).Select(input => BitConverter.ToSingle(input[0])).ToArray();
        Assert.Equal([0, 1, -1, float.MinValue, float.MaxValue, -0f, float.NaN, float.PositiveInfinity, float.NegativeInfinity], singles);
        Assert.True(float.IsNegative(singles[5]));
        Assert.Equal(new[] { 0, 1, -1, int.MinValue, int.MaxValue },
            CaseGenerator.Generate([Integer], 5, 1).Select(input => BitConverter.ToInt32(input[0])));
    }

    [Fact]
    public void TolerateOnlyFloatingFieldsAndCanonicalizeNaNs()
    {
        var mixed = new ValueLayout("Mixed", 16, 17, [new("X", 0, Double), new("Y", 8, Integer), new("Z", 12, Single)]);
        byte[] left = [.. BitConverter.GetBytes(-1d), 1, 0, 0, 0, .. BitConverter.GetBytes(float.NaN)];
        byte[] right = [.. BitConverter.GetBytes(double.BitIncrement(-1d)), 1, 0, 0, 0, .. BitConverter.GetBytes(0x7fc00001)];
        Assert.False(default(ValueComparison).Equal(mixed, left, right));
        var tolerance = new ValueComparison(1, 0);
        Assert.True(tolerance.Equal(mixed, left, right));
        right[8] = 2;
        Assert.False(tolerance.Equal(mixed, left, right));
        Assert.True(default(ValueComparison).Equal(Double, BitConverter.GetBytes(-0d), BitConverter.GetBytes(0d)));
        Assert.True(default(ValueComparison).Equal(Single, BitConverter.GetBytes(-0f), BitConverter.GetBytes(0f)));
        Assert.True(tolerance.Equal(Double, BitConverter.GetBytes(-double.Epsilon), BitConverter.GetBytes(0d)));
        Assert.True(tolerance.Equal(Single, BitConverter.GetBytes(-float.Epsilon), BitConverter.GetBytes(0f)));
        Assert.False(tolerance.Equal(Single, BitConverter.GetBytes(-float.Epsilon), BitConverter.GetBytes(float.Epsilon)));
        Assert.False(tolerance.Equal(Single, BitConverter.GetBytes(float.MaxValue), BitConverter.GetBytes(float.PositiveInfinity)));
    }
}

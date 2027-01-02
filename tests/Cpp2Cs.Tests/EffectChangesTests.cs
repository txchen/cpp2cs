using System.Reflection.PortableExecutable;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    static MethodContract WithCalls(PEReader pe, string method, string hex, params Win64Input[] inputs)
    {
        var native = ExpressionBody(hex, inputs);
        var sites = native.Blocks.SelectMany(b => b.Instructions).Where(i => i.Mnemonic == Mnemonic.Call).ToArray();
        var calls = CandidateBody(pe, method).Contract.Calls.OrderBy(c => c.Site).ToArray();
        Assert.Equal(sites.Length, calls.Length);
        return native with { Calls = [.. calls.Select((call, i) => call with { Site = sites[i].IP })] };
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "PREDICATE_EFFECT_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "PREDICATE_EFFECT_MISMATCH")]
    public void ThresholdUsesTheTakenEffectAndTypedCut(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                static void Save() {}
                static void Low(int x) { if (x < 37) Save(); }
                static void Equivalent(int x) { if (x > 36) return; Save(); }
                static void Different(int x) { if (x < 82) Save(); }
                static void Other(int x, int y) { if (y < 82) Save(); }
                static void Joined(int x, int y) { if ((x > 0 ? x : y) < 82) Save(); }
                static void Repeated(int x) { if (x < 82) Save(); else Save(); }
                static void Loop(int x) { while (x < 82) { Save(); x++; } }
                static void Real(float x) { if (x > 3.5f) Save(); }
                static void Higher(float x) { if (x > 7.25f) Save(); }
                static void Nonnegative(float x) { if (x >= 0) Save(); }
                static void Negated(float x) { if (-x >= 0) Save(); }
            }
            """, optimization: mode);
        var native = WithCalls(pe, "Low", "83F9257D05E800000000C3", new Win64Input(Register.RCX, "System.Int32", "arg0"));
        Assert.Single(ComparePayload(native, pe, "Different"), f => f.Code == code);
        foreach (string name in new[] { "Low", "Equivalent", "Other", "Joined", "Repeated", "Loop" })
            Assert.DoesNotContain(ComparePayload(native, pe, name), f => f.Code == code);
        var real = WithCalls(pe, "Real", "0F2F05000000007605E800000000C3", new Win64Input(Register.XMM0, "System.Single", "arg0")) with
        {
            Literals = [new(128, 4, BitConverter.SingleToUInt32Bits(3.5f), "3.5f")]
        };
        Assert.Single(ComparePayload(real, pe, "Higher"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(real, pe, "Real"), f => f.Code == code);
        var sign = WithCalls(pe, "Negated", "0F5705000000000F57C90F2FC17205E800000000C3", real.Layout!.Inputs);
        Assert.DoesNotContain(ComparePayload(sign, pe, "Nonnegative"), f => f.Code == code);
        sign = sign with { Layout = sign.Layout! with { SingleSignMasks = [128] } };
        Assert.Single(ComparePayload(sign, pe, "Nonnegative"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(sign, pe, "Negated"), f => f.Code == code);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void DoNotInferFieldReplacementFromTwoControllingTests(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                float first, second;
                static void Save() {}
                void Original(float x) { if (first > 0) Save(); }
                void Replaced(float x) { if (second > 0) Save(); }
                void Additional(float x) { if (second > 0 && x < first) Save(); }
            }
            """, optimization: mode);
        var native = WithCalls(pe, "Original", "F30F1041100F57D20F2FC27605E800000000C3",
            new Win64Input(Register.XMM1, "System.Single", "arg0")) with
        {
            Fields = [new(128, "this", "first", "System.Single", OpAccess.Read, null) { DeclaringType = "Sample" }]
        };
        const string code = "FIELD_IDENTITY_MISMATCH";
        Assert.Single(ComparePayload(native, pe, "Replaced"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(native, pe, "Additional"), f => f.Code == code);
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "ARITHMETIC_OP_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "ARITHMETIC_OP_MISMATCH")]
    public void NegationNeedsTheSameSourceAndOrientation(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                static void Save() {}
                static void Send(int x) {}
                static void Positive(int x) { if (x >= 0) Save(); }
                static void Negative(int x) { if (-x >= 0) Save(); }
                static void Subtract(int x) { if (0 - x >= 0) Save(); }
                static void Flipped(int x) { if (-x <= 0) Save(); }
                static void Mirrored(int x) { if (-x > 13) Save(); }
                static void SameLimit(int x) { if (-x >= 13) Save(); }
                static void Direct(int x) => Send(x);
                static void Minus(int x) => Send(-x);
                static void Difference(int x) => Send(0 - x);
            }
            """, optimization: mode);
        const string guard = "PREDICATE_EFFECT_MISMATCH";
        var input = new Win64Input(Register.RCX, "System.Int32", "arg0");
        MethodContract Test(string cmp) => WithCalls(pe, "Positive", cmp + "05E800000000C3", input);
        foreach (var name in new[] { "Negative", "Subtract" })
            Assert.Single(ComparePayload(Test("85C978"), pe, name), f => f.Code == guard);
        Assert.Single(ComparePayload(Test("F7D985C978"), pe, "Positive"), f => f.Code == guard);
        Assert.DoesNotContain(ComparePayload(Test("85C978"), pe, "Flipped"), f => f.Code == guard);
        Assert.DoesNotContain(ComparePayload(Test("83F9F37D"), pe, "Mirrored"), f => f.Code == guard);
        Assert.Single(ComparePayload(Test("83F90D7C"), pe, "SameLimit"), f => f.Code == guard);
        var native = WithCalls(pe, "Direct", "E800000000C3", input);
        foreach (string name in new[] { "Minus", "Difference" })
            Assert.Single(ComparePayload(native, pe, name), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(WithCalls(pe, "Direct", "F7D9E800000000C3", input), pe, "Difference"), f => f.Code == code);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug, "bool", "true", "== true", "84C0")]
    [InlineData(OptimizationLevel.Release, "bool", "true", "== true", "84C0")]
    [InlineData(OptimizationLevel.Debug, "int", "1", "!= 0", "85C0")]
    [InlineData(OptimizationLevel.Release, "int", "1", "!= 0", "85C0")]
    [InlineData(OptimizationLevel.Debug, "object", "null", "!= null", "4885C0")]
    [InlineData(OptimizationLevel.Release, "object", "null", "!= null", "4885C0")]
    public void ResultMustControlOneDownstreamCall(OptimizationLevel mode, string type, string value, string condition, string test)
    {
        using var pe = Compile($$"""
            class Sample {
                static {{type}} Read() => {{value}};
                static void Save() {}
                static void Always() { Read(); Save(); }
                static void Gated() { var x = Read(); if (x {{condition}}) Save(); }
                static void Inverted() { if (Read() {{condition}}) return; Save(); }
                static void Other(bool p) { Read(); if (p) Save(); }
                static void Duplicate() { Read(); Read(); Save(); }
                static void Before() { Save(); Read(); }
                static void Bypass(bool p) { if (p && !(Read() {{condition}})) return; Save(); }
                static void Shared() { if (Read() {{condition}}) Save(); else Save(); }
            }
            """, optimization: mode);
        const string code = "PREDICATE_EFFECT_MISMATCH";
        var native = WithCalls(pe, "Gated", "E800000000" + test + "7405E800000000C3");
        foreach (var name in new[] { "Always", "Inverted" })
            Assert.Single(ComparePayload(native, pe, name), f => f.Code == code);
        foreach (var name in new[] { "Gated", "Other", "Duplicate", "Before", "Bypass", "Shared" })
            Assert.DoesNotContain(ComparePayload(native, pe, name), f => f.Code == code);
        var unconditional = WithCalls(pe, "Always", "E800000000E800000000C3");
        Assert.Single(ComparePayload(unconditional, pe, "Gated"), f => f.Code == code);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void GuardedConsumerCanUseTheTestedResult(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                static int Read() => 1;
                static void Save(int value) {}
                static void Gated() { int value = Read(); if (value != 0) Save(value); }
                static void Unconditional() { Save(Read()); }
                static void Different() { Read(); Save(1); }
            }
            """, optimization: mode);
        const string code = "PREDICATE_EFFECT_MISMATCH";
        var native = WithCalls(pe, "Gated", "E80000000085C074078BC8E800000000C3");
        Assert.Single(ComparePayload(native, pe, "Unconditional"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(native, pe, "Different"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(native, pe, "Gated"), f => f.Code == code);
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "COLLECTION_ORDER_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "COLLECTION_ORDER_MISMATCH")]
    public void ReverseTraversalRequiresBoundStrideAndIndexedEffect(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                static void Emit(int i) {}
                static int Read(int i) => i;
                static void Forward(int n) { for (int i = 0; i < n; i++) Emit(i); }
                static void Reverse(int n) { for (int i = n - 1; i >= 0; i--) Emit(i); }
                static void Append(int n, System.Collections.Generic.List<int> target) {
                    for (int i = n - 1; i >= 0; i--) target.Add(i);
                }
                static void FromArray(int[] values) { for (int i = values.Length - 1; i >= 0; i--) Emit(i); }
                static void Other(int n, int m) { for (int i = m - 1; i >= 0; i--) Emit(i); }
                static void Reindexed(int n) { for (int i = n - 1; i >= 0; i--) Emit(n - 1 - i); }
                static void Stride(int n) { for (int i = n - 1; i >= 0; i -= 2) Emit(i); }
                static void Repeated(int n) { for (int i = n - 1; i >= 0; i--) { Emit(i); Emit(i); } }
                static int Sum(int n) { int s = 0; for (int i = n - 1; i >= 0; i--) s += Read(i); return s; }
            }
            """, optimization: mode);
        var input = new Win64Input(Register.RCX, "System.Int32", "arg0");
        const string forward = "8BF933DBEB098BCBE800000000FFC33BDF7CF3C3";
        var native = WithCalls(pe, "Forward", forward, input);
        var reverse = WithCalls(pe, "Reverse", "8D59FFEB098BCBE800000000FFCB85DB79F3C3", input);
        Assert.Single(ComparePayload(native, pe, "Reverse"), f => f.Code == code);
        Assert.Single(ComparePayload(reverse, pe, "Forward"), f => f.Code == code);
        var rotated = WithCalls(pe, "Forward", "85C97E118BF933DB8BCBE800000000FFC33BDF7CF3C3", input);
        Assert.Single(ComparePayload(rotated, pe, "Reverse"), f => f.Code == code);
        var append = WithCalls(pe, "Append", "488BF28BF933DBEB0C488BCE8BD3E800000000FFC33BDF7CF0C3",
            input, new(Register.RDX, "System.Collections.Generic.List`1<System.Int32>", "arg1"));
        Assert.Single(ComparePayload(append, pe, "Append"), f => f.Code == code);
        var array = WithCalls(pe, "FromArray", "8B791833DBEB098BCBE800000000FFC33BDF7CF3C3",
            new Win64Input(Register.RCX, "System.Int32[]", "arg0"));
        Assert.Single(ComparePayload(array, pe, "FromArray"), f => f.Code == code);
        foreach (var name in new[] { "Forward", "Other", "Stride", "Reindexed", "Repeated" })
            Assert.DoesNotContain(ComparePayload(native, pe, name), f => f.Code == code);
        var sum = WithCalls(pe, "Sum", "33F68BF933DBEB0B8BCBE80000000003F0FFC33BDF7CF18BC6C3", input);
        Assert.DoesNotContain(ComparePayload(sum, pe, "Sum"), f => f.Code == code);
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "CALL_STRING_ARG_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "CALL_STRING_ARG_MISMATCH")]
    public void LiteralSlotUsesTableEvidenceAndOneNormalizedRva(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                static void Send(string a, string b) {}
                static void Single(string a) {}
                static void First() => Send("key", "red");
                static void Second() => Send("key", "blue");
                static void Empty() => Send("key", "");
                static void Join(string x) => Send("key", "blue" + x);
                static void Format(int x) => Send("key", $"blue{x}");
                static void One() => Single("red");
                static void Two() => Single("blue");
                static void Another(string a) {}
                static void Both() { Single("red"); Another("green"); }
                static void Changed() { Single("blue"); Another("yellow"); }
            }
            """, optimization: mode);
        MethodContract Native(string method, string hex)
        {
            var native = WithCalls(pe, method, hex);
            var args = native.Calls.Single().Arguments;
            return native with { Usages = [.. args.Select((a, i) => new SlotUse(128 + (ulong)i * 7, new(5, (int)a.Value!.Bits, a.Value.Text)))] };
        }
        var original = Native("First", "488B0D00000000488B1500000000E800000000C3");
        Assert.Contains("argument 1", Assert.Single(ComparePayload(original, pe, "Second"), f => f.Code == code).Expected);
        foreach (var name in new[] { "First", "Empty", "Join", "Format" })
            Assert.DoesNotContain(ComparePayload(original, pe, name), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(original with { Usages = [] }, pe, "Second"), f => f.Code == code);
        var one = Native("One", "488B0D00000000E800000000C3");
        var (same, body) = CandidateBody(pe, "One");
        List<string> checkedRules = [];
        Assert.Empty(ExpressionParity.OrderedPayloads(one, same, body, 0, checkedRules.Add));
        Assert.Contains(code, checkedRules);
        var (cil, il) = CandidateBody(pe, "Two");
        Assert.Equal("0x87", Assert.Single(ExpressionParity.OrderedPayloads(one, cil, il, 0)).Site);
        var aligned = Assert.Single(AlignedCallParity.Compare(one, cil, 0), f => f.Code == code);
        Assert.Equal("0x00000087", aligned.Site);
        Assert.Equal(aligned, Assert.Single(ComparePayload(one, pe, "Two"), f => f.Code == code));
        var both = WithCalls(pe, "Both", "488B0D00000000E800000000488B0D00000000E800000000C3");
        both = both with { Usages = [.. both.Calls.Select(c => new SlotUse(c.Site - 7,
            new(5, (int)c.Arguments[0].Value!.Bits, c.Arguments[0].Value!.Text)))] };
        Assert.Equal(new[] { "0x00000087", "0x00000093" },
            ComparePayload(both, pe, "Changed").Where(f => f.Code == code).Select(f => f.Site).Order());
    }
}

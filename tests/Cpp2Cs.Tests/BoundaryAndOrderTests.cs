using Iced.Intel;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "COMPARE_DIRECTION_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "COMPARE_DIRECTION_MISMATCH")]
    public void BoundaryNeedsTheSameOrderedOperands(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                static bool Inclusive(float x, float y) => x >= y;
                static bool Strict(float x, float y) => y < x;
                static bool Unordered(float x, float y) => !(x < y);
                static bool Below(double x, double y) => x < y;
                static bool Same(double x, double y) => y >= x;
                static bool Above(int x, int y) => x > y;
                static bool Other(int x, int y, int z) => x > z;
                static bool EqualCut(int x) => x <= 4;
                static bool ChangedCut(int x) => x <= 5;
                static bool Sum(int x, int y) => x + 3 > y;
                static bool Dependent(int x) => x + 3 > x;
            }
            """, optimization: mode);
        Win64Input[] Inputs(string type) => [new(Register.XMM0, type, "arg0"), new(Register.XMM1, type, "arg1")];
        foreach (var op in new[] { "0F2F", "0F2E" })
        {
            var single = ExpressionBody(op + "C10F97C0C3", Inputs("System.Single"));
            Assert.Single(ComparePayload(single, pe, "Inclusive"), f => f.Code == code);
            foreach (var name in new[] { "Strict", "Unordered" })
                Assert.DoesNotContain(ComparePayload(single, pe, name), f => f.Code == code);
            var wide = ExpressionBody("66" + op + "C80F93C0C3", Inputs("System.Double"));
            Assert.Single(ComparePayload(wide, pe, "Below"), f => f.Code == code);
            Assert.DoesNotContain(ComparePayload(wide, pe, "Same"), f => f.Code == code);
        }
        Win64Input[] args = [new(Register.RCX, "System.Int32", "arg0"), new(Register.RDX, "System.Int32", "arg1")];
        var pair = ExpressionBody("3BCA0F9DC0C3", args);
        Assert.Single(ComparePayload(pair, pe, "Above"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(pair, pe, "Other"), f => f.Code == code);
        Assert.Single(ComparePayload(ExpressionBody("83C1033BCA0F9DC0C3", args), pe, "Sum"), f => f.Code == code);
        var dependent = ExpressionBody("8D51033BD10F9DC0C3", args[0]);
        Assert.DoesNotContain(ComparePayload(dependent, pe, "Dependent"), f => f.Code == code);
        var branch = ExpressionBody("0F2FC17606B801000000C333C0C3", Inputs("System.Single"));
        Assert.Single(ComparePayload(branch, pe, "Inclusive"), f => f.Code == code);
        var literal = ExpressionBody("83F9050F9CC0C3", args[0]);
        Assert.Single(ComparePayload(literal, pe, "ChangedCut"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(literal, pe, "EqualCut"), f => f.Code == code);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void BoundaryOrientsTheGuardToTheEffect(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                static void Emit() {}
                float lower, upper;
                void FieldPair() { if (lower <= upper) Emit(); }
                static void First(float x, float y) { if (x < y) Emit(); }
                static void Changed(float x, float y) { if (x <= y) Emit(); }
                static void Inverted(float x, float y) { if (!(y > x)) return; Emit(); }
                static void Extra(float x, float y) { if (x != y && x <= y) Emit(); }
                static void Limit(float x) { if (x >= 2.5f) Emit(); }
                static void Larger(float x) { if (x > 2.5f) Emit(); }
                static void Less(int x, int y) { if (x < y) Emit(); }
                static void AtMost(int x, int y) { if (y >= x) Emit(); }
            }
            """, optimization: mode);
        const string code = "COMPARE_DIRECTION_MISMATCH";
        var fields = WithCalls(pe, "FieldPair", "F30F1041140F2F41107605E800000000C3") with
        {
            Fields = [new(128, "this", "upper", "System.Single", OpAccess.Read, null) { DeclaringType = "Sample" },
                new(133, "this", "lower", "System.Single", OpAccess.Read, null) { DeclaringType = "Sample" }]
        };
        Assert.Single(ComparePayload(fields, pe, "FieldPair"), f => f.Code == code);
        var single = WithCalls(pe, "First", "0F2FC87605E800000000C3",
            new(Register.XMM0, "System.Single", "arg0"), new(Register.XMM1, "System.Single", "arg1"));
        Assert.Single(ComparePayload(single, pe, "Changed"), f => f.Code == code);
        foreach (var name in new[] { "First", "Inverted", "Extra" })
            Assert.DoesNotContain(ComparePayload(single, pe, name), f => f.Code == code);
        var limit = WithCalls(pe, "Limit", "0F2E05000000007205E800000000C3", single.Layout!.Inputs[0]) with
        {
            Literals = [new(128, 4, BitConverter.SingleToUInt32Bits(2.5f), "2.5f")]
        };
        Assert.Single(ComparePayload(limit, pe, "Larger"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(limit, pe, "Limit"), f => f.Code == code);
        var integer = WithCalls(pe, "Less", "3BCA7D05E800000000C3",
            new(Register.RCX, "System.Int32", "arg0"), new(Register.RDX, "System.Int32", "arg1"));
        Assert.Single(ComparePayload(integer, pe, "AtMost"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(integer, pe, "Less"), f => f.Code == code);
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "EFFECT_ORDER_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "EFFECT_ORDER_MISMATCH")]
    public void FieldSequenceNeedsAUniqueWriteAndCall(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                object pending;
                int count;
                static void Flush() {}
                void Clear() { pending = null; Flush(); }
                void Later() { Flush(); pending = null; }
                void Omit() { Flush(); }
                void Twice() { pending = null; Flush(); pending = null; }
                void Maybe() { if (count == 1) Flush(); pending = null; }
                void Through(Sample other) { Flush(); other.pending = null; }
                void Update() { Flush(); count = 7; }
            }
            """, optimization: mode);
        var clear = WithCalls(pe, "Clear", "48C7411000000000E800000000C3") with
        {
            Fields = [new(128, "this", "pending", "System.Object", OpAccess.Write, "null") { DeclaringType = "Sample" }]
        };
        foreach (var name in new[] { "Later", "Omit" })
            Assert.Single(ComparePayload(clear, pe, name), f => f.Code == code);
        foreach (var name in new[] { "Clear", "Twice", "Maybe", "Through" })
            Assert.DoesNotContain(ComparePayload(clear, pe, name), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(clear with { CompleteExtent = false }, pe, "Later"), f => f.Code == code);
        var write = WithCalls(pe, "Update", "C7411807000000E800000000C3") with
        {
            Fields = [new(128, "this", "count", "System.Int32", OpAccess.Write, "7") { DeclaringType = "Sample" }]
        };
        Assert.Single(ComparePayload(write, pe, "Update"), f => f.Code == code);
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "EFFECT_ORDER_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "EFFECT_ORDER_MISMATCH")]
    public void CallSequenceRejectsBranchesAliasesAndPureCalls(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                static int state;
                static void Start() { state = 1; }
                static void Stop() { state = 0; }
                static void Empty() {}
                static void Forward() { Start(); Stop(); }
                static void Reverse() { Stop(); Start(); }
                static void Conditional() { if (state > 0) Stop(); Start(); }
                static void Repeat() { Stop(); Start(); Stop(); }
                static void NoEffect() { Start(); Empty(); }
                static void Other() { Empty(); Start(); }
            }
            """, optimization: mode);
        const string bytes = "E800000000E800000000C3";
        var native = WithCalls(pe, "Forward", bytes);
        Assert.Single(ComparePayload(native, pe, "Reverse"), f => f.Code == code);
        foreach (var name in new[] { "Forward", "Conditional", "Repeat" })
            Assert.DoesNotContain(ComparePayload(native, pe, name), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(WithCalls(pe, "Forward", "E805000000E800000000C3"), pe, "Reverse"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(WithCalls(pe, "NoEffect", bytes), pe, "Other"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(native with { OpaqueHandler = true }, pe, "Reverse"), f => f.Code == code);
    }
}

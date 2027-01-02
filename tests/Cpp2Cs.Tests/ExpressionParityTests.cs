using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    static MethodContract ExpressionBody(string bytes, params Win64Input[] inputs)
    {
        var code = DecodeAt(128, bytes);
        var blocks = ControlFlow.Split(new(code, [], true, false), 128, new HashSet<ulong>());
        return Body(1) with
        {
            Layout = new(inputs, [], []), Blocks = blocks,
            Flow = [.. blocks.Select(b => new ContractBlock(b.Start, [.. b.Instructions.Select(i => i.IP)], b.Edges))]
        };
    }

    static Finding[] Expressions(MethodContract native, PEReader pe, string name, Action<string>? compared = null)
    {
        var (candidate, il) = CandidateBody(pe, name);
        return ExpressionParity.Compare(native, candidate, il, pe,
            MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff), 128, compared: compared);
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "FIELD_IDENTITY_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "FIELD_IDENTITY_MISMATCH")]
    public void MatchSiblingOnSameReceiverOnly(OptimizationLevel level, string code)
    {
        using var pe = Compile("""
            class Sample {
                int first, second;
                bool Same(Sample other) { int n = first; return n > 0; }
                bool Changed(Sample other) { int n = second; return n > 0; }
                bool Different(Sample other) => other.second > 0;
                bool Ambiguous(Sample other) => (other == null ? this : other).second > 0;
            }
            """, optimization: level);
        var native = ExpressionBody("837910000F9FC0C3", new Win64Input(Register.RDX, "Sample", "arg0")) with
        {
            Fields = [new(128, "this", "first", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" }]
        };
        Assert.Equal(code, Assert.Single(Expressions(native, pe, "Changed")).Code);
        foreach (var method in new[] { "Same", "Different", "Ambiguous" }) Assert.Empty(Expressions(native, pe, method));
        Assert.Empty(Expressions(native with { CompleteExtent = false }, pe, "Changed"));
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "GUARDED_FIELD_WRITE_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "GUARDED_FIELD_WRITE_MISMATCH")]
    public void GuardedExitNeedsAnUninterruptedPath(OptimizationLevel level, string code)
    {
        using var pe = Compile("""
            class Sample {
                bool valid;
                int cache;
                void Same() { if (!valid) return; cache = 4; }
                void Extra() { if (!valid) { cache = 0; return; } cache = 4; }
                void Hoisted() { cache = 4; if (!valid) return; Update(); }
                void Changed() { if (!valid) return; cache = 5; }
                void Unknown() { if (!valid) return; Update(); }
                void Update() { cache = 4; }
            }
            """, optimization: level);
        var native = ExpressionBody("807910007407C7411404000000C3") with
        {
            Fields = [new(128, "this", "valid", "System.Boolean", OpAccess.Read, null) { DeclaringType = "Sample" },
                new(134, "this", "cache", "System.Int32", OpAccess.Write, "4") { DeclaringType = "Sample" }]
        };
        foreach (string name in new[] { "Extra", "Changed" })
            Assert.Equal(code, Assert.Single(Expressions(native, pe, name)).Code);
        Assert.Empty(Expressions(native, pe, "Same"));
        Assert.Empty(Expressions(native, pe, "Unknown"));
        Assert.Empty(Expressions(native, pe, "Hoisted"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ExpressionFlowRequiresTheLoopBackEdgeToProveTheIndex(OptimizationLevel level)
    {
        using var pe = Compile("""
            class Sample {
                int saved;
                void Equal(int selected, int count) {
                    for (int i = 0; i < count; i++) if (i == selected) saved = 1;
                }
                void Different(int selected, int count) {
                    for (int i = 0; i < count; i++) if (i != selected) saved = 1;
                }
                void OtherStride(int selected, int count) {
                    for (int i = 0; i < count; i += 2) if (i != selected) saved = 1;
                }
            }
            """, optimization: level);
        var loop = ExpressionBody("33C0EB0D3BC27507C7411001000000FFC0413BC07CEEC3",
            new(Register.RDX, "System.Int32", "arg0"), new(Register.R8, "System.Int32", "arg1")) with
        {
            Fields = [new(136, "this", "saved", "System.Int32", OpAccess.Write, "1") { DeclaringType = "Sample" }]
        };
        Assert.Empty(Expressions(loop, pe, "Equal"));
        Assert.Equal("COMPARE_DIRECTION_MISMATCH", Assert.Single(Expressions(loop, pe, "Different")).Code);
        Assert.Empty(Expressions(loop, pe, "OtherStride"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ExpressionFlowUsesTheDecimalResultBuffer(OptimizationLevel level)
    {
        using var pe = Compile("""
            class Sample {
                int Sum(decimal a, decimal b) { decimal v = b + a; return (int)v; }
                int Subtract(decimal a, decimal b) { decimal v = a - b; return (int)v; }
            }
            """, optimization: level);
        const string dec = "System.Decimal";
        var native = ExpressionBody("4883EC38488D4C2420E800000000488BC8E8000000004883C438C3",
            new(Register.RDX, dec, "arg0"), new(Register.R8, dec, "arg1"));
        var sites = native.Blocks.SelectMany(b => b.Instructions).Where(i => i.Mnemonic == Mnemonic.Call).ToArray();
        native = native with
        {
            Calls = [
                new(sites[0].IP, ["mscorlib.dll!System.Decimal::op_Addition(System.Decimal,System.Decimal)->System.Decimal"])
                {
                    Arguments = [new(0, "result", dec, null), new(1, "a", dec, null), new(2, "b", dec, null)],
                    Result = new(dec, Register.RAX, true, null)
                },
                new(sites[1].IP, ["mscorlib.dll!System.Decimal::op_Explicit(System.Decimal)->System.Int32"])
                {
                    Arguments = [new(0, "value", dec, null)], Result = new("System.Int32", Register.RAX, false, null)
                }]
        };
        Assert.Empty(Expressions(native, pe, "Sum"));
        Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(Expressions(native, pe, "Subtract")).Code);
        Assert.Empty(Expressions(native with { Calls = [native.Calls[1]] }, pe, "Subtract"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void IntegerCutsPreserveWidthAndSignedness(OptimizationLevel level)
    {
        using var pe = Compile("""
            class Sample {
                static bool Cut(int x) { bool low = x < 21; return low; }
                static bool Below(int x) => x < 20;
                static bool NonNegative(int x) => x >= 0;
                static bool Inclusive(uint x) => x <= 2147483647U;
                static bool Strict(uint x) => x < 2147483647U;
                static bool Signed(uint x) => (int)x < 2147483647;
            }
            """, optimization: level);
        var signed = ExpressionBody("83F9140F9EC0C3", new Win64Input(Register.RCX, "System.Int32", "arg0"));
        var unsigned = ExpressionBody("81F9000000800F92C0C3", new Win64Input(Register.RCX, "System.UInt32", "arg0"));
        Assert.Empty(Expressions(signed, pe, "Cut"));
        Assert.Empty(Expressions(unsigned, pe, "Inclusive"));
        Assert.Empty(Expressions(unsigned, pe, "Signed"));
        Assert.Single(Expressions(signed, pe, "Below"));
        Assert.Single(Expressions(unsigned, pe, "Strict"));
        Assert.Single(Expressions(ExpressionBody("85C90F9FC0C3", signed.Layout!.Inputs), pe, "NonNegative"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void CompareReturnTracksArgumentsAndNegation(OptimizationLevel level)
    {
        using var pe = Compile("""
            class Sample {
                static int Normal(int a, int b) { int n = a.CompareTo(b); return n; }
                static int Reverse(int a, int b) => b.CompareTo(a);
                static int Negative(int a, int b) => -a.CompareTo(b);
                static int Other(int a, int b) => -a.CompareTo(a);
                static int Sign(int a, int b) => a > b ? 1 : -1;
                static int Opposite(int a, int b) => a > b ? -1 : 1;
            }
            """, optimization: level);
        Win64Input[] inputs = [new(Register.RCX, "System.Int32", "arg0"), new(Register.RDX, "System.Int32", "arg1")];
        var native = ExpressionBody("E800000000C3", inputs) with
        {
            Calls = [new(128, ["mscorlib.dll!System.Int32::CompareTo(System.Int32)->System.Int32"])
            {
                Arguments = [new(0, "receiver", "System.Int32", null), new(1, "value", "System.Int32", null)],
                Result = new("System.Int32", Register.RAX, false, null)
            }]
        };
        Assert.Empty(Expressions(native, pe, "Normal"));
        Assert.Empty(Expressions(native, pe, "Other"));
        foreach (var name in new[] { "Reverse", "Negative" })
            Assert.Equal("COMPARE_DIRECTION_MISMATCH", Assert.Single(Expressions(native, pe, name)).Code);
        var sign = ExpressionBody("3BCA7E06B801000000C3B8FFFFFFFFC3", inputs);
        Assert.Empty(Expressions(sign, pe, "Sign"));
        Assert.Single(Expressions(sign, pe, "Opposite"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void StringCompareUsesBothStringsBeforeTheComparisonMode(OptimizationLevel level)
    {
        using var pe = Compile("""
            using System;
            class Sample {
                static int Same(string a, string b) => string.Compare(a, b, StringComparison.Ordinal);
                static int Swapped(string a, string b) => string.Compare(b, a, StringComparison.Ordinal);
                static int OtherMode(string a, string b) => string.Compare(b, a, StringComparison.OrdinalIgnoreCase);
            }
            """, optimization: level);
        var native = ExpressionBody("41B804000000E800000000C3", new(Register.RCX, "System.String", "arg0"),
            new(Register.RDX, "System.String", "arg1")) with
        {
            Calls = [new(134, ["mscorlib.dll!System.String::Compare(System.String,System.String,System.StringComparison)->System.Int32"])
            {
                Arguments = [new(0, "a", "System.String", null), new(1, "b", "System.String", null),
                    new(2, "mode", "System.StringComparison", null)],
                Result = new("System.Int32", Register.RAX, false, null)
            }]
        };
        Assert.Empty(Expressions(native, pe, "Same"));
        Assert.Empty(Expressions(native, pe, "OtherMode"));
        Assert.Equal("COMPARE_DIRECTION_MISMATCH", Assert.Single(Expressions(native, pe, "Swapped")).Code);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void PartialWritesDoNotDefineAnInt32(OptimizationLevel level)
    {
        using var pe = Compile("""
            class Sample {
                static int Sum(int x, int y) => 1 + y;
            }
            """, optimization: level);
        Win64Input[] inputs = [new(Register.RCX, "System.Int32", "arg0"), new(Register.RDX, "System.Int32", "arg1")];
        foreach (var (write, extend) in new[] { ("B001", "0FB6C0"), ("66B80100", "0FB7C0") })
        {
            List<string> compared = [];
            Assert.Empty(Expressions(ExpressionBody("8BC1" + write + "C3", inputs), pe, "Sum", compared.Add));
            Assert.Empty(compared);
            Assert.Empty(Expressions(ExpressionBody("8BC1" + write + "2BC2C3", inputs), pe, "Sum"));
            Assert.Single(Expressions(ExpressionBody("8BC1" + write + extend + "2BC2C3", inputs), pe, "Sum"));
        }
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ArithmeticDistinguishesConstantScalesFromVariableFactors(OptimizationLevel level)
    {
        using var pe = Compile("""
            class Sample {
                static float Half(float x, float y) => x / 2f + y;
                static float Raw(float x, float y) => x;
                static float Folded(float x, float y) => x * 2f * 3f + y;
                static float Distributed(float x, float y) => 2f * x + 2f * y;
                static float Changed(float a, float b, float c) => a * b * (1f + c);
                static float Dropped(float x, float a, float b) => x;
            }
            """, optimization: level);
        Win64Input[] inputs = [new(Register.XMM0, "System.Single", "arg0"), new(Register.XMM1, "System.Single", "arg1")];
        MethodContract WithLiteral(string bytes, ulong site, float value) => ExpressionBody(bytes, inputs) with
        {
            Literals = [new(site, 4, BitConverter.SingleToUInt32Bits(value), value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))]
        };
        void Equivalent(MethodContract native, string name)
        {
            List<string> compared = [];
            Assert.Empty(Expressions(native, pe, name, compared.Add));
            Assert.Contains("ARITHMETIC_OP_MISMATCH", compared);
        }
        Equivalent(WithLiteral("F30F590500000000F30F58C1C3", 128, 0.5f), "Half");
        Equivalent(WithLiteral("F30F5E0500000000C3", 128, 1f), "Raw");
        Equivalent(WithLiteral("F30F590500000000F30F58C1C3", 128, 6f), "Folded");
        Equivalent(WithLiteral("F30F58C1F30F590500000000C3", 132, 2f), "Distributed");

        inputs = [.. inputs, new(Register.XMM2, "System.Single", "arg2")];
        var product = ExpressionBody("F30F58CAF30F59C1C3", inputs);
        var quotient = WithLiteral("F30F5CCAF30F580D00000000F30F5EC1C3", 132, 1f);
        Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(Expressions(product, pe, "Changed")).Code);
        Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(Expressions(quotient, pe, "Dropped")).Code);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ArithmeticRequiresLiveOperandsAndNormalizesStrengthReduction(OptimizationLevel level)
    {
        using var pe = Compile("""
            class Sample {
                static float Formula(float x, float a, float b) { float y = a - b; return x / y; }
                static float Dropped(float x, float a, float b) => x;
                static float Product(float x, float a, float b) => (a - b) * x;
                static int Twice(int x) => x * 2;
                static int Raw(int x) => x;
                static int Tenth(int x) => x / 10;
                static double Sum(double x, double y) => y + x;
                static double Difference(double x, double y) => x - y;
            }
            """, optimization: level);
        var formula = ExpressionBody("F30F5CCAF30F5EC1C3", new(Register.XMM0, "System.Single", "arg0"),
            new(Register.XMM1, "System.Single", "arg1"), new(Register.XMM2, "System.Single", "arg2"));
        Assert.Empty(Expressions(formula, pe, "Formula"));
        foreach (string method in new[] { "Dropped", "Product" })
            Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(Expressions(formula, pe, method)).Code);
        var sum = ExpressionBody("F20F58C1C3", new(Register.XMM0, "System.Double", "arg0"), new(Register.XMM1, "System.Double", "arg1"));
        Assert.Empty(Expressions(sum, pe, "Sum"));
        Assert.Single(Expressions(sum, pe, "Difference"));
        Win64Input x = new(Register.RCX, "System.Int32", "arg0");
        var shift = ExpressionBody("8BC1D1E0C3", x);
        Assert.Empty(Expressions(shift, pe, "Twice"));
        Assert.Single(Expressions(shift, pe, "Raw"));
        var magic = ExpressionBody("B867666666F7E9C1FA028BC2C1E81F03C2C3", x);
        Assert.Empty(Expressions(magic, pe, "Tenth"));
        Assert.Single(Expressions(magic, pe, "Raw"));
        foreach (string bytes in new[] { "8BC1D1E0E800000000C3", "8BC1D1E0B001C3", "B862666666F7E9C1FA028BC2C1E81F03C2C3" })
            Assert.Empty(Expressions(ExpressionBody(bytes, x), pe, "Raw"));
    }
}

using Iced.Intel;
using System.Reflection.Metadata.Ecma335;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    static MethodContract TwoParameters(string code, int result, int parameter)
    {
        var sample = new BinarySample();
        sample.Data(272, result << 16);
        sample.Set(5, 12, 0);
        sample.Tables[5][30] = 2;
        sample.Word(176, 4);
        sample.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index()) sample.Pointer(800 + 8 * n, offset);
        sample.Data(900, 0, 0, parameter << 16);
        for (int n = 0; n < 2; n++) sample.Tables[10].AddRange(BinarySample.Words(sample.Name("p" + n), 0x08000001 + n, 3));
        Convert.FromHexString(code).CopyTo(sample.Image, 512);
        return sample.Root();
    }

    [Fact]
    public void SignedMaskCanBeNegative()
    {
        using var pe = Compile("""
            class Sample {
                static bool Same(int x, int y) => (x & y) != 0;
                static bool Changed(int x, int y) => (x & y) > 0;
                static bool HighMask(int x, int y) => (x & -2) > 0;
                static bool Wide(long x, long y) => (x & y) > 0;
                static bool PositiveMask(int x, int y) => (x & 7) > 0;
                static int Branch(int x, int y) { if ((x & y) > 0) return 1; return 2; }
            }
            """);
        Finding[] Check(MethodContract native, string name) => NumericTestParity.Compare(native,
            CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff)), BinarySample.Base);
        foreach (var set in new[] { "95", "97" })
        {
            var native = TwoParameters($"85d10f{set}c0c3", 2, 8);
            Assert.Empty(Check(native, "Same"));
            Assert.Empty(Check(native, "PositiveMask"));
            Assert.Equal("TEST_BITAND_VS_CMP_MISMATCH", Assert.Single(Check(native, "Changed")).Code);
        }
        Assert.Single(Check(TwoParameters("f7c1feffffff0f95c0c3", 2, 8), "HighMask"));
        Assert.Empty(Check(TwoParameters("f7c1070000000f95c0c3", 2, 8), "PositiveMask"));
        Assert.Single(Check(TwoParameters("4885d10f95c0c3", 2, 10), "Wide"));
        var branch = TwoParameters("85d17406b801000000c3b802000000c3", 8, 8);
        Assert.Equal("TEST_BITAND_VS_CMP_MISMATCH", Assert.Single(Check(branch, "Branch")).Code);
    }

    [Theory]
    [InlineData("0f2f", "76", "taken")]
    [InlineData("0f2e", "77", "fallthrough")]
    [InlineData("660f2f", "7a", "taken")]
    [InlineData("660f2e", "7b", "fallthrough")]
    public void DraftStatesUnorderedDestination(string compare, string jump, string destination)
    {
        var body = TwoParameters($"{compare}c1{jump}06b801000000c3b802000000c3", 8, compare.StartsWith("66", StringComparison.Ordinal) ? 13 : 12);
        Assert.Contains($"[NaN -> {destination}]", Slice.Render(BinarySample.Base, body.Key, [body]));
    }

    [Theory]
    [InlineData("e3")]
    [InlineData("e2")]
    public void CounterBranchesDoNotConsumeFloatFlags(string jump)
    {
        var body = TwoParameters($"0f2fc1{jump}06b801000000c3b802000000c3", 8, 12);
        Assert.Single(body.Predicates);
        Assert.Empty(body.FloatBranches);
    }

    [Fact]
    public void CompareUnorderedArmAndOperandOrder()
    {
        using var pe = Compile("""
            namespace UnityEngine {
                static class Mathf {
                    public static float Min(float a, float b) => a < b ? a : b;
                    public static float Max(float a, float b) => a > b ? a : b;
                }
                class Sample {
                    static int Ordered(float a, float b) { if (a > b) return 1; return 2; }
                    static int Unordered(float a, float b) { if (!(a <= b)) return 1; return 2; }
                    static float Keep(float a, float b) => Mathf.Min(a, b);
                    static float Swap(float a, float b) => Mathf.Min(b, a);
                    static float SwapMax(float a, float b) => Mathf.Max(b, a);
                }
            }
            """, "UnityEngine.CoreModule");
        Finding[] Check(string code, string name, int result = 12) => NumericTestParity.Compare(TwoParameters(code, result, 12),
            CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff)), BinarySample.Base);
        const string test = "0f2fc17606b801000000c3b802000000c3";
        Assert.Empty(Check(test, "Ordered", 8));
        Assert.Equal("NUMERIC_CMP_OP_MISMATCH", Assert.Single(Check(test, "Unordered", 8)).Code);
        Assert.Empty(Check("f30f5dc1c3", "Keep"));
        Assert.Single(Check("f30f5dc1c3", "Swap"));
        Assert.Single(Check("f30f5fc1c3", "SwapMax"));
        Assert.Empty(Check("f30f5dc10f57c0c3", "Swap"));
    }

    [Theory]
    [InlineData("0f5405", 0x7fffffff7fffffffUL, "Mathf.Abs")]
    [InlineData("660f5405", 0x7fffffffffffffffUL, "Math.Abs")]
    public void AbsoluteValueNeedsEveryMaskLane(string prefix, ulong mask, string name)
    {
        var sample = new BinarySample();
        byte[] op = Convert.FromHexString(prefix);
        op.CopyTo(sample.Image, 512);
        BinarySample.Put(sample.Image, 512 + op.Length, 4096 - op.Length - 4);
        sample.Image[516 + op.Length] = 0xc3;
        sample.Word(0, mask);
        sample.Word(8, mask);
        Assert.Contains(name, Slice.Render(BinarySample.Base, Small.Key, [sample.Root()]));
        sample.Word(8, mask - 1);
        Assert.DoesNotContain(name, Slice.Render(BinarySample.Base, Small.Key, [sample.Root()]));
    }

    [Fact]
    public void AddressArithmeticRespectsWidthAndUnknownInputs()
    {
        var frame = new CallFrame();
        void Run(string bytes) => frame.Step(new Amd64().Decode(Convert.FromHexString(bytes), 0), _ => null, null);
        Run("4531c9");
        Run("418d5108");
        Run("458d4103");
        Assert.Equal(8UL, frame.Value(Register.RDX)!.Bits);
        Assert.Equal(3UL, frame.Value(Register.R8)!.Bits);
        Run("4a8d4482ff");
        Assert.Equal(19UL, frame.Value(Register.RAX)!.Bits);
        Run("498d41ff");
        Assert.Equal(ulong.MaxValue, frame.Value(Register.RAX)!.Bits);
        Run("418d41ff");
        Assert.Equal(uint.MaxValue, frame.Value(Register.RAX)!.Bits);
        Run("41b101");
        Run("458d4103");
        Assert.Null(frame.Value(Register.R8));
        Run("4a8d4482ff");
        Assert.Null(frame.Value(Register.RAX));
    }
}

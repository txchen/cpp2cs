using Iced.Intel;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void FollowInvariantReceiverThroughLiteralIterations(OptimizationLevel mode)
    {
        using var pe = Compile("""
            using System.Collections.Generic;
            class Node {
                Node Step(string key) => this;
                void Chain() { Step("a").Step("b").Step("c"); }
                void Direct() { Step("a"); Step("b"); Step("c"); }
                void Array() { foreach (var key in new[] {"a","b","c"}) Step(key); }
                void List() { foreach (var key in new List<string> {"a","b","c"}) Step(key); }
                void Indexed() { var keys = new List<string> {"a","b","c"}; for (int i=0; i<keys.Count; i++) Step(keys[i]); }
                void Conditional(bool flag) {
                    foreach (var key in new[] {"a","b","c"}) {
                        var child = Step(key);
                        if (flag) child.Visit();
                    }
                }
                void Visit() {}
                void Early(bool flag) {
                    foreach (var key in new[] {"a","b","c"}) {
                        Step(key);
                        if (flag) break;
                    }
                }
                void Changed() { var n = this; foreach (var key in new[] {"a","b","c"}) n = n.Step(key); }
                void Reordered() { foreach (var key in new[] {"b","a","c"}) Step(key); }
                void Skipped() { var keys = new[] {"a","b","c"}; for (int i=0; i<keys.Length; i+=2) Step(keys[i]); }
            }
            """, optimization: mode);
        var original = CandidateBody(pe, "Chain").Contract;
        Finding? Check(string name)
        {
            var (cil, body) = CandidateBody(pe, name);
            return Win64OriginParity.Compare(original, cil, body, 0, null);
        }
        foreach (string name in new[] { "Direct", "Array", "List", "Indexed", "Conditional" })
            Assert.True(Check(name)?.Code == "VALUE_ORIGIN_PATH_MISMATCH", name);
        Assert.Null(Check("Changed"));
        Assert.Null(Check("Reordered"));
        Assert.Null(Check("Early"));
        Assert.Null(Check("Skipped"));
    }

    [Theory]
    [InlineData("8B48109083F904", Mnemonic.Jge)]
    [InlineData("8B4810BA040000003BCA", Mnemonic.Jl)]
    public void SignedFieldOnResultUsesReachingRegisterDefinition(string hex, Mnemonic condition)
    {
        using var pe = Compile("""
            class Sample {
                int value;
                static Sample Read() => null;
                static void Send() {}
                static void Original() { if (Read().value < 4) Send(); }
                static void Changed() { if (Read().value <= 4) Send(); }
            }
            """);
        var original = CandidateBody(pe, "Original").Contract;
        var field = original.Fields.Single();
        var branch = original.Predicates.Single();
        Finding? Check(string name, bool clobber = false)
        {
            var (cil, body) = CandidateBody(pe, name);
            var ops = DecodeAt(field.Site, clobber ? "8B4810B10083F904" : hex);
            var native = original with
            {
                Blocks = [new(original.Entry, ops, [])],
                Predicates = [branch with { Flags = ops[^1], Condition = condition,
                    Taken = condition == branch.Condition ? branch.Taken : branch.Fallthrough,
                    Fallthrough = condition == branch.Condition ? branch.Fallthrough : branch.Taken }]
            };
            return PredicateEffectParity.Compare(native, cil, body, 0);
        }
        Assert.Equal("PREDICATE_EFFECT_MISMATCH", Check("Changed")?.Code);
        Assert.Null(Check("Original"));
        Assert.Null(Check("Changed", true));
    }

    [Fact]
    public void SharedInstanceTargetsRequireOneAddressAndAnUnbrokenReceiverChain()
    {
        using var pe = Compile("""
            class Node {
                Node Walk(int id) => this;
                void Chain() { Walk(3).Walk(7); }
                void Other() { Walk(3); Walk(7); }
            }
            """);
        var native = CandidateBody(pe, "Chain").Contract;
        var (cil, decoded) = CandidateBody(pe, "Other");
        var calls = native.Calls.Select(c => c with
        {
            Candidates = [c.Candidates.Single(), c.Candidates.Single().Replace("Walk", "Advance")],
            SharedArguments = c.Arguments, Arguments = []
        }).ToArray();
        var ops = calls.Select(c => DecodeAt(c.Site, "E800000000").Single()).ToArray();
        ops[1].NearBranch64 = ops[0].NearBranchTarget;
        Finding? Check() => Win64OriginParity.Compare(native with { Calls = calls, Blocks = [new(0, ops, [])] }, cil, decoded, 0, null);
        Assert.Equal("VALUE_ORIGIN_PATH_MISMATCH", Check()?.Code);
        ops[1].NearBranch64++;
        Assert.Null(Check());
        ops[1].NearBranch64--;
        calls[1] = calls[1] with { SharedArguments = null };
        Assert.Null(Check());
    }

    static MethodContract RangeBody(Instruction[] first, Instruction[] second)
    {
        ContractBlock Block(Instruction[] ops) => new(ops[0].IP, [.. ops.Select(i => i.IP)],
            [new("taken", ops[^1].NearBranchTarget, []), new("otherwise", ops[^1].NextIP, [])]);
        Predicate Test(Instruction[] ops) => new(ops[^1].IP, ops.Single(i => i.Mnemonic is Mnemonic.Comisd or Mnemonic.Comiss),
            ops[^1].Mnemonic, ops[^1].NearBranchTarget, ops[^1].NextIP, []);
        var a = Block(first);
        var b = Block(second);
        return Body(1) with
        {
            Flow = [a, b, new(first[^1].NearBranchTarget, [], []), new(second[^1].NextIP, [], [])],
            Blocks = [new(a.Start, first, a.Edges), new(b.Start, second, b.Edges)],
            Predicates = [Test(first), Test(second)]
        };
    }

    [Theory]
    [InlineData(OptimizationLevel.Release)]
    [InlineData(OptimizationLevel.Debug)]
    public void CompareDoubleArgumentBoundsThroughCopies(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                static void Send() {}
                static void Inclusive(double x) { if (x >= 1 && x <= 2) Send(); }
                static void Same(double x) { if (x > 1 && x < 2) Send(); }
            }
            """, optimization: mode);
        var first = DecodeAt(128, "660F28D090F20F101D00000000660F2FD37640");
        var second = DecodeAt(first[^1].NextIP, "F20F100D0000000090660F2FCA7600");
        second[^1].NearBranch64 = first[^1].NearBranchTarget;
        var native = RangeBody(first, second) with
        {
            Layout = new([new(Register.XMM0, "System.Double", "arg0")], [], []),
            Literals = [new(first[2].IP, 8, BitConverter.DoubleToUInt64Bits(1), "1d"),
                new(second[0].IP, 8, BitConverter.DoubleToUInt64Bits(2), "2d")]
        };
        Finding? Check(string name)
        {
            var (cil, body) = CandidateBody(pe, name);
            return VectorRangeParity.Compare(native, cil, body, 0, null);
        }
        Assert.Equal("PREDICATE_EFFECT_MISMATCH", Check("Inclusive")?.Code);
        Assert.Null(Check("Same"));
        second[0].Op0Register = Register.XMM2;
        Assert.Null(Check("Inclusive"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Release)]
    [InlineData(OptimizationLevel.Debug)]
    public void StructOriginsIgnoreOnlyEquivalentBclProducerAssemblies(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                static void Send(decimal amount) {}
                static void Candidate(int value) => Send(value);
            }
            """, optimization: mode);
        var (cil, decoded) = CandidateBody(pe, "Candidate");
        var ops = DecodeAt(128, "488D4C2440E800000000488BC8E800000000");
        var producer = cil.Calls[0];
        var consumer = cil.Calls[1];
        const string conversion = "!System.Decimal::op_Implicit(System.Int32)->System.Decimal";
        var native = Body(1) with
        {
            Layout = new([], new() { ["System.Decimal"] = 16 }, []),
            Blocks = [new(128, ops, [])],
            Calls = [producer with { Site = ops[1].IP, Candidates = ["mscorlib.dll" + conversion],
                Result = new("System.Decimal", Register.RAX, true, null) }, consumer with { Site = ops[^1].IP }]
        };
        Finding? Check(string signature)
        {
            var candidate = cil with { Calls = [producer with { Candidates = [signature] }, consumer] };
            bool compared = false;
            var finding = Win64OriginParity.Compare(native, candidate, decoded, 0, _ => compared = true);
            Assert.True(compared);
            return finding;
        }
        Assert.Null(Check("netstandard.dll" + conversion));
        Assert.Null(Check("System.Private.CoreLib.dll" + conversion));
        Assert.Equal("VALUE_ORIGIN_PATH_MISMATCH", Check("Other.dll" + conversion)?.Code);
        Assert.Equal("VALUE_ORIGIN_PATH_MISMATCH", Check("netstandard.dll!System.Decimal::op_Implicit(System.Int64)->System.Decimal")?.Code);
    }

    [Theory]
    [InlineData(OptimizationLevel.Release)]
    [InlineData(OptimizationLevel.Debug)]
    public void CompareAllBytesOfStructArgument(OptimizationLevel mode)
    {
        using var pe = Compile("""
            struct Packet { public long high, low; }
            class Sample {
                static Packet Change(Packet p) => p;
                static void Send(Packet x) {}
                static void Original(Packet p) { Send(p); }
                static void Candidate(Packet p) { Send(Change(p)); }
            }
            """, optimization: mode);
        var (cil, decoded) = CandidateBody(pe, "Candidate");
        var original = CandidateBody(pe, "Original").Contract;
        Finding? Check(string middle = "", bool loop = false, bool producer = false, bool passOriginal = false)
        {
            var ops = DecodeAt(128, (producer ? "488D4C2440E800000000" : "488BC1") +
                "488B104889542420904C8B40084C89442428" + middle + "488D4C2420E800000000");
            var call = original.Calls.Single() with { Site = ops[^1].IP };
            var changed = cil.Calls[0] with { Site = ops[1].IP, Result = new("Packet", Register.RAX, true, null) };
            var native = Body(1) with
            {
                Layout = new([new(Register.RCX, "Packet", "arg0")], new() { ["Packet"] = 16 }, []),
                Blocks = loop ? [new(128, ops, [new("next", 256, [])]),
                    new(256, DecodeAt(256, "C644242000"), [new("goto", 128, [])])] : [new(128, ops, [])],
                Calls = producer ? [changed, call] : [call]
            };
            return Win64OriginParity.Compare(native, passOriginal ? original : cil, decoded, 0, null);
        }
        Assert.Equal("VALUE_ORIGIN_PATH_MISMATCH", Check()?.Code);
        Assert.Null(Check(producer: true));
        Assert.Equal("VALUE_ORIGIN_PATH_MISMATCH", Check(producer: true, passOriginal: true)?.Code);
        Assert.Null(Check(loop: true));
        Assert.Null(Check("C644242F00"));
        Assert.Null(Check("488D542420E800000000"));
        Assert.Null(Check("488903"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Release)]
    [InlineData(OptimizationLevel.Debug)]
    public void NullExitRequiresCompleteStructReturn(OptimizationLevel mode)
    {
        using var pe = Compile("""
            struct Packet { public long a,b; }
            class Sample {
                Packet Fetch() => default;
                static Packet Candidate(Sample obj) => obj.Fetch();
            }
            """, optimization: mode);
        var (cil, decoded) = CandidateBody(pe, "Candidate");
        var entry = DecodeAt(128, "488BD9488D4C24204885D27400");
        var use = DecodeAt(160, "E800000000");
        var copy = DecodeAt(240, "0F10000F1103488BC3C3");
        var ret = new ResultBinding("Packet", Register.RAX, true, new("buffer", "stack[-32]"));
        var call = cil.Calls.Single() with { Site = 160, Result = ret };
        Finding? Check(string? getter, string zero = "660FEFC90F110B488BC3C3")
        {
            var fallback = DecodeAt(192, getter == null ? zero : "E800000000");
            var property = new CallSite(192, [$"Example.dll!Packet::get_{getter}()->Packet"]) { Result = ret };
            FlowEdge join = new("goto", 240, []);
            BasicBlock[] blocks = [new(128, entry, [new("taken", 192, []), new("otherwise", 160, [])]),
                new(160, use, [join]), new(192, fallback, getter == null ? [] : [join]), new(240, copy, [])];
            var native = Body(1) with
            {
                Layout = new([new(Register.RCX, "Packet", "result")], new() { ["Packet"] = 16 }, []),
                Blocks = blocks,
                Flow = [.. blocks.Select(b => new ContractBlock(b.Start, [.. b.Instructions.Select(i => i.IP)], b.Edges))],
                Predicates = [new(entry[^1].IP, entry[^2], Mnemonic.Je, 192, 160, [])],
                NullBranches = [new(entry[^1].IP, "arg0", 192, 160, false)],
                Calls = getter == null ? [call] : [call, property],
                Returns = [new(copy[^1].IP, "Packet", null)]
            };
            return ControlExitParity.Compare(native, cil, decoded, 0);
        }
        Assert.Equal("CONTROL_EXIT_MISMATCH", Check("Default")?.Code);
        Assert.Equal("CONTROL_EXIT_MISMATCH", Check("Zero")?.Code);
        Assert.Equal("CONTROL_EXIT_MISMATCH", Check(null)?.Code);
        Assert.Null(Check("Other"));
        Assert.Null(Check(null, "31C0488903488BC3C3"));
    }
}

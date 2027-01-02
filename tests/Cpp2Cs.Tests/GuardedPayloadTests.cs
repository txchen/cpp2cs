using System.Reflection.PortableExecutable;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    static Finding[] ComparePayload(MethodContract native, PEReader pe, string name)
    {
        var method = Imported(pe).GetTypeByMetadataName("Sample")!.GetMembers(name).OfType<IMethodSymbol>().Single();
        return MethodParity.Compare(native, 0, pe, method, null, Reports.Policy(null), null, (_, _) => false);
    }

    [Theory]
    [InlineData("Set", "Clear", "& 0xC) != 0 reaches")]
    [InlineData("First", "Reversed", "argument 0 true=7, false=9")]
    public void MethodParityReportsGuardedEffects(string before, string after, string evidence)
    {
        using var pe = Compile("""
            class Sample {
                static void Send(int n) {}
                static void Set(int x) { if ((x & 12) != 0) Send(7); }
                static void Clear(int x) { if ((x & 12) == 0) Send(7); }
                static void First(bool p) { if (p) Send(7); else Send(9); }
                static void Reversed(bool p) { if (p) Send(9); else Send(7); }
            }
            """);
        var native = CandidateBody(pe, before).Contract;
        Assert.Empty(ComparePayload(native, pe, before));
        var finding = Assert.Single(ComparePayload(native, pe, after), f => f.Code == "PREDICATE_EFFECT_MISMATCH");
        Assert.Contains(evidence, finding.Expected);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void MaskPolarityFollowsTheEffect(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                static void Send() {}
                static void Set(int x, int y) { if ((x & 12) != 0) Send(); }
                static void Clear(int x, int y) { if ((x & 12) == 0) Send(); }
                static void Exit(int x, int y) { if ((x & 12) == 0) return; Send(); }
                static void Flipped(int x, int y) { bool skip = (x & 12) != 0; if (skip) return; Send(); }
                static void Both(int x, int y) { if ((x & 12) == 0) Send(); else Send(); }
                static void Other(int x, int y) { if ((y & 12) == 0) Send(); }
                static void Different(int x, int y) { if ((x & 8) == 0) Send(); }
                static void Variable(int x, int y) { if ((x & y) == 0) Send(); }
                static void Loop(int x, int y) { while ((x & 12) == 0) { Send(); x++; } }
                static void Changed(int x, int y) { x += 1; if ((x & 12) == 0) Send(); }
                static void Signed(int x, int y) { if ((x & 12) > 0) Send(); }
            }
            """, optimization: mode);
        var call = CandidateBody(pe, "Set").Contract.Calls.Single();
        Finding? Check(string name, string hex = "F7C10C000000", bool invert = false)
        {
            var ops = DecodeAt(128, hex + (invert ? "7501" : "7401"));
            var frame = new CallFrame();
            frame.Assign(Register.RCX, new("parameter", "arg0"));
            Dictionary<ulong, BitCondition> tests = [];
            foreach (var op in ops.SkipLast(1))
            {
                if (BitCondition.Native(op, frame.Value(op.Op0Register)) is { } bits) tests.Add(op.IP, bits);
                frame.Step(op, _ => null, null);
            }
            var j = ops[^1];
            FlowEdge[] edges = [new("taken", 220, []), new("otherwise", 180, [])];
            var original = Body(1) with
            {
                Flow = [new(128, [.. ops.Select(i => i.IP)], edges), new(180, [180], []), new(220, [220], [])],
                Predicates = [new(j.IP, frame.Flags, j.Mnemonic, 220, 180, edges)
                    { Bits = frame.Flags is { } flags ? tests.GetValueOrDefault(flags.IP) : null }],
                Calls = [call with { Site = 180 }]
            };
            var (cil, il) = CandidateBody(pe, name);
            return PredicateEffectParity.Bitmask(original, cil, il, 0);
        }
        Assert.Contains("0xC) != 0", Check("Clear")!.Expected);
        Assert.Equal("PREDICATE_EFFECT_MISMATCH", Check("Flipped", "83E10C90")?.Code);
        Assert.NotNull(Check("Set", "F6C10C", true));
        Assert.Null(Check("Clear", "F6C10C", true));
        Assert.Null(Check("Clear", "F6C10C31C0"));
        Assert.Null(Check("Clear", "B100F6C10C"));
        Assert.Null(Check("Clear", "F6C50C"));
        foreach (string name in new[] { "Set", "Exit", "Both", "Other", "Different", "Variable", "Loop", "Changed", "Signed" })
            Assert.True(Check(name) == null, name);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void MaskPolarityComparesBothConstantReturns(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                static int Same(int x) { if ((x & 8) == 0) return 3; return 7; }
                static int Swapped(int x) { if ((x & 8) != 0) return 3; return 7; }
                static int Unrelated(int x) { if ((x & 8) != 0) return 3; return 5; }
            }
            """, optimization: mode);
        var native = Body(1) with
        {
            Flow = [new(128, [128], [new("taken", 144, []), new("otherwise", 160, [])]), new(144, [144], []), new(160, [160], [])],
            Predicates = [new(128, null, Mnemonic.Je, 144, 160, []) { Bits = new("arg0", null, 8) }],
            Returns = [new(144, "System.Int32", "3"), new(160, "System.Int32", "7")]
        };
        Finding? Check(string name)
        {
            var (cil, il) = CandidateBody(pe, name);
            return PredicateEffectParity.Bitmask(native, cil, il, 0);
        }
        Assert.Contains("return 7", Check("Swapped")!.Expected);
        Assert.Null(Check("Same"));
        Assert.Null(Check("Unrelated"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void MaskExitRequiresTheSameFieldAndSharedExit(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                int flags, other;
                bool stop, cancel;
                void First() { if (stop) return; if ((flags & 4) == 0) return; Run(); }
                void Changed() { if (stop) return; if ((flags & 4) != 0) return; Start(); }
                void Different() { if (stop) return; if ((other & 4) != 0) return; Start(); }
                void Separate() { if (cancel) return; if ((flags & 4) != 0) return; Start(); }
                void Start() {} void Run() {}
            }
            """, optimization: mode);
        var original = CandidateBody(pe, "First").Contract;
        var read = original.Fields.Single(f => f.Field == "flags");
        var op = DecodeAt(read.Site, "F6411004").Single();
        var test = original.Predicates.Single(p => p.Bits != null);
        var native = original with { Predicates = [.. original.Predicates.Select(p => p != test ? p : p with
            { Flags = op, Bits = BitCondition.Native(op, null), Condition = p.Bits!.Inverted ? (p.Condition == Mnemonic.Je ? Mnemonic.Jne : Mnemonic.Je) : p.Condition })] };
        Finding? Check(string name)
        {
            var (cil, il) = CandidateBody(pe, name);
            return PredicateEffectParity.Bitmask(native, cil, il, 0);
        }
        Assert.Contains("early return", Check("Changed")!.Expected);
        Assert.Null(Check("First"));
        Assert.Null(Check("Different"));
        Assert.Null(Check("Separate"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void OppositeCallsRequireAStrictReversalOnTheSameTest(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                enum State { Idle, Busy }
                Sample a, b;
                bool enabled;
                void Send(string s, int n) {}
                void First(bool p, bool q) { if (p) a.Send("red", 1); else b.Send("red", 1); }
                void Reversed(bool p, bool q) { if (p) b.Send("red", 1); else a.Send("red", 1); }
                void Negated(bool p, bool q) { if (!p) a.Send("red", 1); else b.Send("red", 1); }
                void Layout(bool p, bool q) { if (!p) b.Send("red", 1); else a.Send("red", 1); }
                void Different(bool p, bool q) { if (q) b.Send("red", 1); else a.Send("red", 1); }
                void Joined(bool p, bool q) { (p ? b : a).Send("red", 1); }
                void Nested(bool p, bool q) { if (p) { if (q) b.Send("red", 1); } else a.Send("red", 1); }
                void Mixed(bool p, bool q) { if (p) b.Send("red", 2); else a.Send("red", 1); }
                void Repeated(bool p, bool q) { if (p) b.Send("red", 1); a.Send("red", 1); }
                void Alias(bool p, bool q) { a = b; if (p) b.Send("red", 1); else a.Send("red", 1); }
                void Cycle(bool p, bool q) { while(q) { if (p) b.Send("red", 1); else a.Send("red", 1); } }
                void Words() { if (enabled) Send("red", 1); else Send("blue", 1); }
                void Colors() { if (enabled) Send("blue", 1); else Send("red", 1); }
                void Numbers(bool p) { if (p) Send("word", 7); else Send("word", 9); }
                void Opposite(bool p) { if (p) Send("word", 9); else Send("word", 7); }
                void Missing(bool p) { if (p) Send("word", 9); else Send("word", 9); }
                void SetState(State state) {}
                void States(bool p) { if (p) SetState(State.Idle); else SetState(State.Busy); }
                void Exchange(bool p) { if (p) SetState(State.Busy); else SetState(State.Idle); }
            }
            """, optimization: mode);
        Finding? Check(string before, string after)
        {
            var (cil, il) = CandidateBody(pe, after);
            return PredicateEffectParity.GuardedCall(CandidateBody(pe, before).Contract, cil, il, 0);
        }
        Assert.Contains("receiver", Check("First", "Reversed")!.Expected);
        Assert.NotNull(Check("First", "Negated"));
        Assert.Contains("argument 0", Check("Words", "Colors")!.Expected);
        Assert.Contains("argument 1", Check("Numbers", "Opposite")!.Expected);
        Assert.Null(Check("Numbers", "Missing"));
        var states = CandidateBody(pe, "States").Contract;
        var (exchange, code) = CandidateBody(pe, "Exchange");
        Assert.Null(PredicateEffectParity.GuardedCall(states, exchange, code, 0));
        var typed = states with { Calls = [.. states.Calls.Select(c => c with
            { Arguments = [c.Arguments[0], c.Arguments[1] with { IsEnum = true }] })] };
        Assert.Equal("PREDICATE_EFFECT_MISMATCH", PredicateEffectParity.GuardedCall(typed, exchange, code, 0)?.Code);
        var ambiguous = typed with { Calls = [.. typed.Calls, new(256, [typed.Calls[0].Candidates[0], "Other"])] };
        Assert.Null(PredicateEffectParity.GuardedCall(ambiguous, exchange, code, 0));
        foreach (string name in new[] { "First", "Layout", "Different", "Joined", "Nested", "Mixed", "Repeated", "Alias", "Cycle" })
            Assert.True(Check("First", name) == null, name);
    }
}

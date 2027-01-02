using Iced.Intel;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Theory]
    [InlineData("bool", "true", "false", "BOOL_ARG_INVERSION")]
    [InlineData("int", "1", "0", "CALL_SMALL_INT_ARG_MISMATCH")]
    [InlineData("State", "State.On", "State.Off", "ENUM_ARG_MISMATCH")]
    public void MethodParityKeepsOnlyTheAlignedLiteralFinding(string type, string before, string after, string code)
    {
        using var pe = Compile($$"""
            class Sample {
                enum State { Off, On }
                static void Send({{type}} value) {}
                static void Before() => Send({{before}});
                static void After() => Send({{after}});
            }
            """);
        var ops = DecodeAt(128, "B901000000E800000000");
        var send = CandidateBody(pe, "Before").Contract.Calls.Single();
        var native = Body(1) with
        {
            Flow = [new(128, [.. ops.Select(i => i.IP)], [])], Blocks = [new(128, ops, [])],
            Calls = [send with { Site = ops[^1].IP, Arguments = [send.Arguments.Single() with { IsEnum = type == "State" }] }]
        };
        var (cil, il) = CandidateBody(pe, "After");
        var payload = Assert.Single(ExpressionParity.OrderedPayloads(native, cil, il, 0));
        Assert.Equal((code, "0x85"), (payload.Code, payload.Site));
        var aligned = Assert.Single(AlignedCallParity.Compare(native, cil, 0));
        Assert.Equal((code, "0x00000085"), (aligned.Code, aligned.Site));
        Assert.Empty(ComparePayload(native, pe, "Before"));
        Assert.Equal(aligned, Assert.Single(ComparePayload(native, pe, "After")));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void OrderedInlineArrayRequiresOneCompleteUnescapedInitialization(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                static void Send(string key, params object[] items) {}
                static void Before(object a, object b) => Send("key", a, b);
                static void After(object a, object b) { var tmp = b; Send("key", tmp, a); }
                static void Other(object a, object b) => Send("other", b, a);
                static void Repeated(object a, object b) => Send("key", b, b);
                static void Longer(object a, object b) => Send("key", b, a, a);
                static void Alias(object a, object b) { var items = new[] { b, a }; Send("key", items); Send("more", items); }
                static void Rewrite(object a, object b) { var items = new[] { b, a }; items[0] = b; Send("key", items); }
                static void Partial(object a, object b) { var items = new object[2]; items[1] = a; Send("key", items); }
                static void Escape(object a, object b) { var items = new[] { b, a }; Touch(items); Send("key", items); }
                static void Touch(object[] items) { items[0] = null; }
                static void Loop(object a, object b) { while (a != null) Send("key", b, a); }
            }
            """, optimization: mode);
        var original = CandidateBody(pe, "Before").Contract;
        MethodContract Native(string middle = "", bool duplicate = false, bool missing = false, bool loop = false)
        {
            var ops = DecodeAt(128, "E800000000488BD848897320" + middle + "48897B28488BD3E800000000");
            var allocation = new CallSite(128, []) { IsRuntimeHelper = true };
            var send = original.Calls.Single();
            var array = send.Arguments[1] with { Value = new("receiver", "System.Object[]", Origin: "new:80") { ArrayLength = 2 } };
            var call = send with { Site = ops[^1].IP, Arguments = [send.Arguments[0], array] };
            var stores = original.Initializers.OrderBy(e => e.Index).ToArray();
            var edges = loop ? new FlowEdge[] { new("repeat", 128, []) } : [];
            return Body(1) with
            {
                Flow = [new(128, [.. ops.Select(i => i.IP)], edges)], Blocks = [new(128, ops, edges)],
                Calls = [allocation, call],
                Initializers = [stores[0] with { Site = ops[2].IP, Allocation = 128 },
                    stores[1] with { Site = ops[^3].IP, Allocation = 128, Index = duplicate ? 0 : 1, Value = missing ? null : stores[1].Value }]
            };
        }
        Finding? Check(string name, string middle = "", bool duplicate = false, bool missing = false, bool loop = false)
        {
            var (cil, il) = CandidateBody(pe, name);
            return ExpressionParity.OrderedPayloads(Native(middle, duplicate, missing, loop), cil, il, 0).SingleOrDefault();
        }
        Assert.Contains(ComparePayload(Native(), pe, "After"), f => f.Code == "CALL_ORIGIN_SWAP" && f.Expected.Contains("elements 0, 1"));
        Assert.Contains("elements 0, 1", Check("After", "90")!.Expected);
        foreach (string name in new[] { "Before", "Other", "Repeated", "Longer", "Alias", "Rewrite", "Partial", "Escape", "Loop" })
            Assert.True(Check(name) == null, name);
        Assert.Null(Check("After", duplicate: true));
        Assert.Null(Check("After", missing: true));
        Assert.Null(Check("After", loop: true));
        Assert.Null(Check("After", "488903"));
        Assert.Null(Check("After", "48891A"));
        Assert.Null(Check("After", "488BCBE800000000"));
        Assert.Null(Check("After", "31DB"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ExplicitLiteralRequiresTheSameCallAndReachingDefinition(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                static void Send(int x, bool enabled = true) {}
                static void Count(int n) {}
                static void Before(int x) => Send(x, true);
                static void After(int x) { bool choice = false; Send(x, choice); }
                static void Same(int x) => Send(x);
                static void Other(int x) => Send(3, false);
                static void Unknown(int x) => Send(x, x > 2);
                static void Twice(int x) { Send(x, true); Send(x, false); }
                static void Loop(int x) { while (x > 0) Send(x, false); }
                static void Negative() => Count(-7);
                static void Positive() => Count(7);
            }
            """, optimization: mode);
        Finding? Check(string name, string setup = "B201", string before = "Before", bool ambiguous = false)
        {
            var ops = DecodeAt(128, setup + "E800000000");
            var site = CandidateBody(pe, before).Contract.Calls.Single() with { Site = ops[^1].IP };
            var native = Body(1) with
            {
                Flow = [new(128, [.. ops.Select(i => i.IP)], [])], Blocks = [new(128, ops, [])],
                Calls = ambiguous ? [site, new(256, [site.Candidates[0], "Other"])] : [site]
            };
            var (cil, il) = CandidateBody(pe, name);
            return ExpressionParity.OrderedPayloads(native, cil, il, 0).SingleOrDefault();
        }
        Assert.Equal("BOOL_ARG_INVERSION", Check("After")?.Code);
        Assert.Equal("BOOL_ARG_INVERSION", Check("Before", "31D2", "After")?.Code);
        Assert.Equal("CALL_SMALL_INT_ARG_MISMATCH", Check("Positive", "B9F9FFFFFF", "Negative")?.Code);
        Assert.Null(Check("After", ambiguous: true));
        Assert.Null(Check("After", "B20131D2"));
        Assert.Null(Check("After", "B201E800000000"));
        Assert.Null(Check("After", ""));
        foreach (string name in new[] { "Same", "Other", "Unknown", "Twice", "Loop" }) Assert.True(Check(name) == null, name);
    }
}

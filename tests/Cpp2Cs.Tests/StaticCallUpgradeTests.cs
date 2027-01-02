using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    static CallSite Component(string type, ulong site, string operation = "GetComponent")
    {
        string parameter = operation == "TryGetComponent" ? type + "&" : "";
        string result = operation == "TryGetComponent" ? "System.Boolean" :
            operation.StartsWith("GetComponents", StringComparison.Ordinal) ? type + "[]" : type;
        string owner = operation == "AddComponent" ? "GameObject" : "Component";
        return new(site, [$"UnityEngine.CoreModule.dll!UnityEngine.{owner}::{operation}<{type}>({parameter})->{result}"])
        {
            GenericArguments = [type], Result = new(result, Register.RAX, false, null)
        };
    }

    [Theory]
    [InlineData("GetComponent")]
    [InlineData("GetComponentInChildren")]
    [InlineData("GetComponentInParent")]
    [InlineData("GetComponents")]
    [InlineData("GetComponentsInChildren")]
    [InlineData("TryGetComponent")]
    [InlineData("AddComponent")]
    public void CompareClosedComponentBagsWithoutPairingSites(string operation)
    {
        CallSite A(ulong n) => Component("Anchor", n, operation);
        CallSite B(ulong n) => Component("View", n, operation);
        var original = Body(1) with { Calls = [A(128), B(132), A(136)] };
        Finding[] Compare(MethodContract native, params CallSite[] calls) =>
            [.. ComponentParity.Compare(native, Body(1) with { Calls = calls }, calls.SelectMany(c => c.Candidates).ToHashSet(), 128)];
        Assert.Empty(Compare(original, B(1), A(2), A(3)));
        Assert.Empty(Compare(original, A(1), B(2)));
        Assert.Equal("GENERIC_COMP_MISMATCH", Assert.Single(Compare(original, B(1), A(2), B(3))).Code);
        foreach (var open in new[] { new CallSite(140, []), new(140, [A(1).Candidates[0], B(1).Candidates[0]]),
            A(140) with { Result = null }, A(140) with { GenericArguments = ["!!0"] } })
            Assert.Empty(Compare(original with { Calls = [.. original.Calls, open] }, B(1), A(2), B(3)));
        var changed = Compare(Body(1) with { Calls = [A(128)] }, B(1), Component("Camera", 2, operation));
        Assert.Contains("Camera", Assert.Single(changed).Actual);
    }

    [Fact]
    public void MatchOnlyTheGraduatedComponentType()
    {
        Finding[] Compare(MethodContract native, CallSite lookup) =>
            [.. ComponentParity.Compare(native, Body(1) with { Calls = [lookup] }, lookup.Candidates.ToHashSet(), 128)];
        Assert.Empty(Compare(Body(1) with { Calls = [Component("UnityEngine.Experimental.Rendering.Universal.Light2D", 128)] },
            Component("UnityEngine.Rendering.Universal.Light2D", 1)));
        Assert.Single(Compare(Body(1) with { Calls = [Component("Control", 128)] },
            Component("UnityEngine.Rendering.Universal.Light2D", 1)));
    }

    [Theory]
    [InlineData("System.Collections.IEnumerable")]
    [InlineData("System.Collections.Generic.List<object>")]
    [InlineData("System.Collections.Generic.IEnumerable<object>")]
    public void CompareForeachCallsWithoutClosingExceptionEvidence(string collection)
    {
        using var pe = Compile($$"""
            namespace UnityEngine {
                public class Component {
                    public T GetComponent<T>() => default;
                    public void Run({{collection}} items) {
                        foreach (var item in items) GetComponent<View>();
                    }
                    public void Catch({{collection}} items) {
                        try { foreach (var item in items) GetComponent<View>(); } catch { }
                    }
                    public void Cleanup({{collection}} items) {
                        try { foreach (var item in items) GetComponent<View>(); } finally { GetComponent<View>(); }
                    }
                }
            }
            class View {}
            """, "UnityEngine.CoreModule");
        var native = Body(1) with { Calls = [Component("Anchor", 128)] };
        Finding[] Compare(string method) => IlCalls.Compare(native, 128, pe, Token(pe, method));
        Assert.Contains(Compare("Run"), f => f.Code == "GENERIC_COMP_MISMATCH");
        Assert.True(CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Run") & 0xffffff)).OpaqueHandler);
        Assert.DoesNotContain(Compare("Catch"), f => f.Code == "GENERIC_COMP_MISMATCH");
        Assert.DoesNotContain(Compare("Cleanup"), f => f.Code == "GENERIC_COMP_MISMATCH");
    }

    [Fact]
    public void CompareCallsAfterDisposalButRejectAnUnrelatedFinally()
    {
        using var pe = Compile("""
            using System;
            using System.Collections.Generic;
            class Sample {
                void Loop(List<int> items) { foreach (int item in items) { if (item == 0) break; } }
                void Other(IDisposable value) { try { Work(); } finally { value.Dispose(); } }
                void Work() {}
            }
            """);
        const string target = "Example.dll!Sample::Notify()->System.Void";
        var native = Body(1) with { Calls = [new CallSite(128, [target]) { Result = new("System.Void", default, false, null) }] };
        Assert.Contains(IlCalls.Compare(native, 128, pe, Token(pe, "Loop")), f => f.Code == "CALLEE_MISSING" && f.Expected == target);
        var handle = MetadataTokens.MethodDefinitionHandle(Token(pe, "Other") & 0xffffff);
        var reader = pe.GetMetadataReader();
        var decoded = CilBody.Read(pe.GetMethodBody(reader.GetMethodDefinition(handle).RelativeVirtualAddress), reader);
        Assert.False(ForeachCleanup.Only(decoded, CilContract.Read(pe, handle), new CallNames(reader)));
    }

    [CatalogTheory]
    [InlineData("CALL_ORIGIN_SWAP")]
    public void RequireTwoProvenReversedOriginsAtOneOrderedCall(string code)
    {
        using var pe = Compile("""
            class Node {
                Node anchor;
                void Attach(Node other) {}
                void Run(Node input) { var local = input; local.Attach(anchor); }
            }
            """);
        var candidate = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Run") & 0xffffff));
        var call = Assert.Single(candidate.Calls);
        var x = call.Arguments[0].Value!;
        var y = call.Arguments[1].Value!;
        CallSite Pair(FrameValue? first, FrameValue? second) => call with
        {
            Arguments = [call.Arguments[0] with { Value = first }, call.Arguments[1] with { Value = second }]
        };
        Finding[] Compare(CallSite left, CallSite right, string method = "Attach")
        {
            string[] names = [left.Candidates[0].Replace("Attach", method)];
            return [.. AlignedCallParity.Compare(candidate with { Calls = [left with { Candidates = names }] },
                candidate with { Calls = [right with { Candidates = names }] }, 0)];
        }
        Assert.Equal(code, Assert.Single(Compare(Pair(y, x), call)).Code);
        Assert.Empty(Compare(call, call));
        Assert.Empty(Compare(Pair(y, y), Pair(y, y)));
        Assert.Empty(Compare(Pair(null, x), call));
        Assert.Empty(Compare(Pair(new("null", "null"), x), call));
        Assert.Empty(Compare(Pair(y, x), Pair(x, x)));
        Assert.Empty(Compare(Pair(y, x), call with { Arguments = [call.Arguments[0], call.Arguments[1] with { Type = "Other" }] }));
        Assert.Empty(Compare(Pair(y, x with { Origin = "join:0" }), call));
        foreach (string method in new[] { "Equals", "Min", "Max", "op_Addition", "Dot", "IsTouching" })
            Assert.Empty(Compare(Pair(y, x), call, method));
        var native = candidate with { Calls = [Pair(y, x), Pair(y, x) with { Site = 50 }] };
        Assert.Empty(AlignedCallParity.Compare(native, candidate, 0));
        var lookup = Component("Node", 1);
        var result = new FrameValue("receiver", "Node", Origin: "result:1");
        var managed = new FrameValue("result", lookup.Candidates[0], Origin: "call:1");
        native = candidate with { Calls = [lookup, Pair(y, result)] };
        var peer = candidate with { Calls = [lookup, Pair(managed, y)] };
        Assert.Equal(code, Assert.Single(AlignedCallParity.Compare(native, peer, 0)).Code);
        Assert.Empty(AlignedCallParity.Compare(native with { Calls = [.. native.Calls, lookup with { Site = 2 }] }, peer, 0));
        CallSite Binary(FrameValue a, FrameValue b) => new(20, ["Example.dll!Node::Compare(Node,Node)->System.Int32"])
        {
            Arguments = [new(0, "first", "Node", a), new(1, "second", "Node", b)],
            Result = new("System.Int32", Register.RAX, false, null)
        };
        Assert.Equal(code, Assert.Single(Compare(Binary(y, x), Binary(x, y), "Compare")).Code);
    }
}

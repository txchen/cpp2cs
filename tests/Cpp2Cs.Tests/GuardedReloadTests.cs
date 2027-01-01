using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Fact]
    public void RequireEveryTrapToTestAGuardedReload()
    {
        using var pe = Compile("""
            class Node { public int size; }
            class Sample
            {
                Node node;
                int total, fallback;
                static void Reset() { }
                void Run()
                {
                    if (node != null && node.size > 0)
                    {
                        Reset();
                        total = node.size;
                        Reset();
                        total += node.size;
                    }
                    else total = fallback;
                }
            }
            """);
        var method = MetadataTokens.MethodDefinitionHandle(Token(pe, "Run") & 0xffffff);
        var reader = pe.GetMetadataReader();
        var body = CilBody.Read(pe.GetMethodBody(reader.GetMethodDefinition(method).RelativeVirtualAddress), reader);
        var cil = CilContract.Read(pe, method, decoded: body);
        var load = new FieldAccess(10, "this", "node", "Node", OpAccess.Read, null) { DeclaringType = "Sample" };
        var native = Body(1) with
        {
            Flow = [new(10, [10, 11], [new("taken", 60, []), new("otherwise", 20, [])]),
                new(20, [21], [new("taken", 60, []), new("otherwise", 30, [])]),
                new(30, [31, 32, 33], [new("next", 40, [])]), new(40, [41, 42, 43], []), new(60, [61], [])],
            NullBranches = [new(11, "this.node", 60, 20)],
            NullTraps = [new(33, "this.node", 30), new(43, "this.node", 40)],
            Fields = [load, load with { Site = 32 }, load with { Site = 42 },
                new(61, "this", "fallback", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" }],
            Calls = [new(31, ["Example.dll!Sample::Reset()->System.Void"]), new(41, ["Example.dll!Sample::Reset()->System.Void"])]
        };
        Assert.Empty(NullFallthroughParity.Compare(native, cil, body, 0));
        var bypass = native with { Flow = [new(1, [1], [new("taken", 40, []), new("otherwise", 10, [])]), .. native.Flow] };
        var noReload = native with { Fields = [.. native.Fields.Where(f => f.Site != 42)] };
        var unguarded = native with { NullTraps = [new(10, "this.node", 10), .. native.NullTraps] };
        foreach (var broken in new[] { bypass, noReload, unguarded, native with { Calls = [] } })
            Assert.Equal("NULL_ELSE_FALLTHROUGH", Assert.Single(NullFallthroughParity.Compare(broken, cil, body, 0)).Code);
    }

    [Fact]
    public void PairDisjointUnityGuardsByFallbackAndReload()
    {
        using var pe = Compile(OptionalObject + """
            class Item : UnityEngine.Object { public bool Check() => true; }
            class Sample
            {
                Item item;
                int left, right;
                static void Set(int value) { }
                void Run(bool reverse)
                {
                    if (reverse)
                    {
                        if (item == null || item.Check()) Set(right);
                        return;
                    }
                    if (item == null || item.Check() && item.Check()) Set(left);
                }
            }
            """);
        var method = MetadataTokens.MethodDefinitionHandle(Token(pe, "Run") & 0xffffff);
        var reader = pe.GetMetadataReader();
        var body = CilBody.Read(pe.GetMethodBody(reader.GetMethodDefinition(method).RelativeVirtualAddress), reader);
        var cil = CilContract.Read(pe, method, decoded: body);
        var check = new CallSite(21, ["Example.dll!Item::Check()->System.Boolean"])
        {
            Arguments = [new(0, "receiver", "Item", new("receiver", "Item", Origin: "this.item"))]
        };
        var native = Body(1) with
        {
            Flow = [new(1, [1], [new("taken", 10, []), new("otherwise", 50, [])]),
                new(10, [11], [new("taken", 40, []), new("otherwise", 20, [])]),
                new(20, [21], [new("next", 30, [])]), new(30, [31, 32], [new("next", 35, [])]),
                new(35, [36], [new("taken", 40, []), new("otherwise", 80, [])]), new(40, [41], []),
                new(50, [51], [new("taken", 70, []), new("otherwise", 60, [])]),
                new(60, [61], [new("taken", 70, []), new("otherwise", 80, [])]), new(70, [71], []), new(80, [81], [])],
            GuardedTraps = [new(new(11, "this.item", 40, 20, true), 20), new(new(51, "this.item", 70, 60, true), 60)],
            NullTraps = [new(32, "this.item", 30)],
            Fields = [new(31, "this", "item", "Item", OpAccess.Read, null) { DeclaringType = "Sample" },
                new(41, "this", "left", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" },
                new(71, "this", "right", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" }],
            Calls = [check, check with { Site = 36 }, check with { Site = 61 }]
        };
        Assert.Empty(NullFallthroughParity.Compare(native, cil, body, 0));
        var bypass = native with { Flow = [new(0, [0], [new("taken", 30, []), new("otherwise", 1, [])]), .. native.Flow] };
        var swapped = native with { Fields = [.. native.Fields.Select(f => f.Field == "item" ? f : f with { Field = f.Field == "left" ? "right" : "left" })] };
        var changed = native with { Fields = [.. native.Fields, native.Fields[0] with { Site = 21, Access = OpAccess.Write }] };
        foreach (var broken in new[] { bypass, swapped, changed, native with { GuardedTraps = [native.GuardedTraps[1]] } })
            Assert.Equal("NULL_ELSE_FALLTHROUGH", Assert.Single(NullFallthroughParity.Compare(broken, cil, body, 0)).Code);
    }
}

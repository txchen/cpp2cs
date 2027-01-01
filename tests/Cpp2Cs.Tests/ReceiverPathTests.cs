using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Theory]
    [InlineData("stored = value", "first", true)]
    [InlineData("other = value", "first", false)]
    [InlineData("stored = value", "second", false)]
    public void BindInternalStorageOnlyThroughMatchingAccessors(string setter, string receiver, bool matches)
    {
        using var pe = Compile($$"""
            class Entry
            {
                internal int stored, other;
                public int Count { get => stored; set => {{setter}}; }
            }
            class Sample { int Run(Entry first, Entry second) => {{receiver}}.Count; }
            """);
        var native = Body(1) with
        {
            Fields = [new(130, "arg0", "<Count>k__BackingField", "System.Int32", OpAccess.Read, null) { DeclaringType = "Entry" }]
        };
        var findings = FieldParity.Compare(native, 0, pe, Token(pe, "Run"));
        if (matches) Assert.Empty(findings);
        else Assert.Equal("FIELD_MISSING", Assert.Single(findings).Code);
    }

    [Fact]
    public void FollowTheResultOfBothGettersToTheFinalField()
    {
        using var pe = Compile("""
            class Leaf { public int size; }
            class Branch { Leaf leaf; public Leaf Leaf => leaf; }
            class Sample
            {
                static Branch root;
                static Branch Root => root;
                int Run(Branch other) => Root.Leaf.size;
                int Wrong(Branch other) => Root.Leaf == null ? 0 : other.Leaf.size;
            }
            """);
        const string path = "static.<Root>k__BackingField";
        var native = Body(1) with
        {
            Fields = [new(130, "static", "<Root>k__BackingField", "Branch", OpAccess.Read, null) { DeclaringType = "Sample" },
                new(132, path, "leaf", "Leaf", OpAccess.Read, null) { DeclaringType = "Branch" },
                new(134, path + ".leaf", "size", "System.Int32", OpAccess.Read, null) { DeclaringType = "Leaf" }]
        };
        Assert.Empty(FieldParity.Compare(native, 0, pe, Token(pe, "Run")));
        var lost = Assert.Single(FieldParity.Compare(native, 0, pe, Token(pe, "Wrong")));
        Assert.Equal(("FIELD_MISSING", "HIGH"), (lost.Code, lost.Severity));
    }

    [Theory]
    [InlineData("right ? cursor.right : cursor.left", "cursor.right", true)]
    [InlineData("right ? cursor.left : cursor.right", "cursor.right", false)]
    [InlineData("right ? cursor.right : cursor.left", "cursor.left", false)]
    [InlineData("right ? cursor.right : cursor.left", "cursor", false)]
    public void RequireTheUpdatedCursorAndTheSameDirectionOnExit(string update, string result, bool matches)
    {
        using var pe = Compile($$"""
            class Node { public Node left, right; }
            class Sample
            {
                Node cursor, start, end;
                void Run(bool right, int count)
                {
                    for (int i = 0; i < count; i++) cursor = {{update}};
                    if (right) { start = cursor; end = {{result}}; }
                    else { end = cursor; start = cursor.left; }
                }
            }
            """);
        var gate = Decoder.Create(64, Convert.FromHexString("0FB6F24084F67508"), 128).ToArray();
        var step = Decoder.Create(64, Convert.FromHexString("488B40104889432083FF007CF3"), 144).ToArray();
        var exit = Decoder.Create(64, Convert.FromHexString("488B401048894328"), 157).ToArray();
        var blocks = new BasicBlock[]
        {
            new(128, gate, [new("taken", 144, []), new("otherwise", 136, [])]), new(136, [Decoder.Create(64, new byte[] { 0xc3 }, 136).Decode()], []),
            new(144, step, [new("taken", 144, []), new("otherwise", 157, [])]), new(157, exit, [])
        };
        var native = Body(1) with
        {
            Blocks = blocks,
            Flow = [.. blocks.Select(b => new ContractBlock(b.Start, [.. b.Instructions.Select(i => i.IP)], b.Edges))],
            Fields = [new(144, "this.cursor", "right", "Node", OpAccess.Read, null) { DeclaringType = "Node" },
                new(148, "this", "cursor", "Node", OpAccess.Write, null) { DeclaringType = "Sample" },
                new(157, "this.cursor.right", "right", "Node", OpAccess.Read, null) { DeclaringType = "Node" },
                new(161, "this", "end", "Node", OpAccess.Write, null) { DeclaringType = "Sample" }]
        };
        var findings = FieldParity.Compare(native, 0, pe, Token(pe, "Run"), abi: new Win64());
        if (matches) Assert.Empty(findings);
        else Assert.Contains(findings, f => f.Code == "FIELD_MISSING" && f.Site == "0x0000009D");
    }

    [Fact]
    public void IgnoreOnlyADeadUnityGuardWithAnEmptyNonNullArm()
    {
        using var pe = Compile("class Sample { void Run() { } }");
        var gate = Decoder.Create(64, Convert.FromHexString("488B7B10488BCFE800000000488B7C242084C07407"), 128).ToArray();
        var trap = Decoder.Create(64, Convert.FromHexString("48837B10007410"), 149).ToArray();
        var join = Decoder.Create(64, Convert.FromHexString("4889D9E800000000"), 156).ToArray();
        var read = new FieldAccess(128, "this", "option", "Option", OpAccess.Read, null) { DeclaringType = "Sample" };
        var native = Body(1) with
        {
            Blocks = [new(128, gate, [new("taken", 156, []), new("otherwise", 149, [])]),
                new(149, trap, [new("taken", 172, []), new("otherwise", 156, [])]), new(156, join, [])],
            Fields = [read, read with { Site = 149 }],
            Calls = [new(135, ["Engine.dll!UnityEngine.Object::op_Inequality(UnityEngine.Object,UnityEngine.Object)->System.Boolean"])
                { Arguments = [new(0, "x", "Option", new("receiver", "Option", Origin: "this.option")), new(1, "y", "Option", new("integer", "0"))] },
                new(159, ["Example.dll!Sample::Finish()->System.Void"])],
            GuardedTraps = [new(new(147, "this.option", 156, 149, true), 149)]
        };
        Finding[] Compare(MethodContract body) => FieldParity.Compare(body, 0, pe, Token(pe, "Run"), abi: new Win64());
        Assert.Empty(Compare(native));
        var use = Decoder.Create(64, Convert.FromHexString("8843204889D9E800000000"), 156).ToArray();
        var live = native with { Blocks = [native.Blocks[0], native.Blocks[1], new(156, use, [])], Calls = [native.Calls[0], native.Calls[1] with { Site = 162 }] };
        var work = native with { Blocks = [native.Blocks[0], native.Blocks[1] with { Edges = [new("taken", 172, []), new("otherwise", 180, [])] }, native.Blocks[2]] };
        foreach (var broken in new[] { live, work, native with { GuardedTraps = [] }, native with { Fields = [.. native.Fields, read with { Site = 180 }] } })
            Assert.Equal("FIELD_MISSING", Assert.Single(Compare(broken)).Code);
    }
}

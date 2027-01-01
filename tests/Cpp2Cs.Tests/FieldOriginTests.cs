using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Fact]
    public void MatchTheEncodedSingletonOnlyOnTheDelegateOwner()
    {
        string type = Declarations.Identifier("<>c");
        string field = Declarations.Identifier("<>9");
        using var pe = Compile($$"""
            class Sample
            {
                class {{type}}
                {
                    public static readonly {{type}} {{field}} = new(), other = new();
                    public void Work() { }
                }
                System.Action Run() => {{type}}.{{field}}.Work;
                System.Action Wrong() => {{type}}.other.Work;
            }
            """);
        var native = Body(1) with
        {
            Fields = [new(130, "static", "<>9", "Sample+<>c", OpAccess.Read, null) { DeclaringType = "Sample+<>c" }]
        };
        Assert.Empty(FieldParity.Compare(native, 0, pe, Token(pe, "Run")));
        Assert.Equal("FIELD_MISSING", Assert.Single(FieldParity.Compare(native, 0, pe, Token(pe, "Wrong"))).Code);
    }

    [Fact]
    public void BindTheBackingAliasToTheGetterReceiverBeforeMatchingAChildRead()
    {
        using var pe = Compile("""
            class Node { public int value; }
            class Sample
            {
                Node storage;
                Node Current { get => storage; set => storage = value; }
                int Run(Sample other) => Current.value;
                int Wrong(Sample other) => Current == null ? 0 : other.Current.value;
            }
            """);
        const string backing = "<Current>k__BackingField";
        var native = Body(1) with
        {
            Fields = [new(130, "this", backing, "Node", OpAccess.Read, null) { DeclaringType = "Sample" },
                new(132, "this." + backing, "value", "System.Int32", OpAccess.Read, null) { DeclaringType = "Node" }]
        };
        Assert.Empty(FieldParity.Compare(native, 0, pe, Token(pe, "Run")));
        var finding = Assert.Single(FieldParity.Compare(native, 0, pe, Token(pe, "Wrong")));
        Assert.Equal(("FIELD_MISSING", "HIGH"), (finding.Code, finding.Severity));
    }

    [Fact]
    public void RequireTheSecondGetterToUseTheAliasedStaticResult()
    {
        using var pe = Compile("""
            class Node { int value; public int Value => value; }
            class Sample
            {
                static Node storage;
                static Node Current => storage;
                static int Run(Node other) => Current.Value;
                static int Wrong(Node other) => Current == null ? 0 : other.Value;
            }
            """);
        var native = Body(1) with
        {
            Fields = [
                new(130, "static", "<Current>k__BackingField", "Node", OpAccess.Read, null) { DeclaringType = "Sample" },
                new(132, "static.<Current>k__BackingField", "value", "System.Int32", OpAccess.Read, null) { DeclaringType = "Node" }
            ]
        };
        Assert.Empty(FieldParity.Compare(native, 0, pe, Token(pe, "Run")));
        var finding = Assert.Single(FieldParity.Compare(native, 0, pe, Token(pe, "Wrong")));
        Assert.Equal(("FIELD_MISSING", "HIGH"), (finding.Code, finding.Severity));
    }

    [Theory]
    [InlineData("if (first.other == 0) return first.value; System.Func<int> work = () => first.value; return work();",
                "if (first.other == 0) return second.value; System.Func<int> work = () => first.value; return work();")]
    [InlineData("int Read() => first.value; return Read();",
                "int Read() => second.value; return Read();")]
    [InlineData("int Read() => first.other; return Read() + first.Value;",
                "int Read() => first.other; return Read() + second.Value;")]
    [InlineData("int Read() => first.other; return first.value + Read();",
                "int Read() { first = second; return first.other; } return Read() + first.value;")]
    public void RequireAnUnchangedArgumentCaptureForAFieldRead(string correct, string broken)
    {
        using var pe = Compile($$"""
            class Node { public int value, other; public int Value => value; }
            class Sample
            {
                static int Run(Node first, Node second) { {{correct}} }
                static int Wrong(Node first, Node second) { {{broken}} }
            }
            """);
        var native = Body(1) with
        {
            Fields = [new(130, "arg0", "value", "System.Int32", OpAccess.Read, null) { DeclaringType = "Node" }]
        };
        Assert.Empty(FieldParity.Compare(native, 0, pe, Token(pe, "Run")));
        Assert.Equal("FIELD_MISSING", Assert.Single(FieldParity.Compare(native, 0, pe, Token(pe, "Wrong"))).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MatchRawGuardsOnlyWhenTheReloadIsDominatedAndTheFallbackIsShared(bool fieldFallback)
    {
        using var pe = Compile($$"""
            class Node { public int value; }
            class Sample
            {
                Node node;
                bool ready;
                int state, fallback;
                static void Fail() { }
                static void Touch() { }
                void Run()
                {
                    if (node != null && ready) { Touch(); state = node.value; }
                    else { {{(fieldFallback ? "state = fallback;" : "Fail();")}} }
                }
            }
            """);
        var method = MetadataTokens.MethodDefinitionHandle(Token(pe, "Run") & 0xffffff);
        var reader = pe.GetMetadataReader();
        var body = CilBody.Read(pe.GetMethodBody(reader.GetMethodDefinition(method).RelativeVirtualAddress), reader);
        var cil = CilContract.Read(pe, method, decoded: body);
        var read = new FieldAccess(10, "this", "node", "Node", OpAccess.Read, null) { DeclaringType = "Sample" };
        var fallback = new FieldAccess(51, "this", "fallback", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" };
        var touch = new CallSite(31, ["Example.dll!Sample::Touch()->System.Void"]);
        var fail = new CallSite(51, ["Example.dll!Sample::Fail()->System.Void"]);
        var native = Body(1) with
        {
            Flow = [new(10, [10, 11], [new("taken", 50, []), new("otherwise", 20, [])]),
                new(20, [21], [new("taken", 50, []), new("otherwise", 30, [])]),
                new(30, [31, 32], [new("next", 40, [])]), new(40, [41], []), new(50, [51], [])],
            NullBranches = [new(11, "this.node", 50, 20)],
            NullTraps = [new(41, "this.node", 40)],
            Fields = fieldFallback ? [read, read with { Site = 32 }, fallback] : [read, read with { Site = 32 }],
            Calls = fieldFallback ? [touch] : [touch, fail]
        };
        Assert.Empty(NullFallthroughParity.Compare(native, cil, body, 0));
        var bypass = native with { Flow = [new(1, [2], [new("taken", 40, []), new("otherwise", 10, [])]), .. native.Flow] };
        var changed = native with { Fields = [.. native.Fields, read with { Site = 21, Access = OpAccess.Write }] };
        var inverted = native with { NullBranches = [new(11, "this.node", 20, 50)] };
        var different = native with { Fields = [read, read with { Site = 32 }], Calls = [touch] };
        var earlierTrap = native with { NullTraps = [new(21, "this.node", 20), .. native.NullTraps] };
        var afterReload = native with { Calls = [.. native.Calls.Select(c => c == touch ? c with { Site = 41 } : c)] };
        foreach (var broken in new[] { bypass, changed, inverted, different, earlierTrap, afterReload, native with { NullBranches = [] } })
        {
            var lost = Assert.Single(NullFallthroughParity.Compare(broken, cil, body, 0));
            Assert.Equal(("NULL_ELSE_FALLTHROUGH", "HIGH"), (lost.Code, lost.Severity));
        }
    }
}

using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Fact]
    public void CountOnlyUnavoidableCallsWithoutLoopsOrHelpers()
    {
        using var pe = Compile("""
            interface ISink { void Send(int value); }
            class Sample {
                static void Both(ISink s) { s.Send(1); s.Send(2); }
                static void Once(ISink s) => s.Send(1);
                static void Loop(ISink s) { for (int i = 1; i <= 2; ++i) s.Send(i); }
                static void Helper(ISink s) { s.Send(1); Once(s); }
            }
            """);
        var both = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Both") & 0xffffff));
        var native = both with { Calls = [.. both.Calls.Select(c => c with { Dispatch = new("ISink", 0, new("receiver", "ISink"), null, null, null) })] };
        Finding[] Check(string name, MethodContract? input = null) => IlCalls.Compare(input ?? native, 0, pe, Token(pe, name));
        var finding = Assert.Single(Check("Once"));
        Assert.Equal("CALLEE_MISSING", finding.Code);
        Assert.Contains("at least 2", finding.Expected);
        Assert.Empty(Check("Both"));
        Assert.Empty(Check("Loop"));
        Assert.Empty(Check("Helper"));
        Assert.Empty(Check("Once", both));
        Assert.Empty(Check("Once", native with { Calls = [.. native.Calls, new(50, [])] }));
        Assert.Empty(Check("Once", native with { Flow = [new(0, [], [new("taken", 1, []), new("otherwise", 2, [])]),
            new(1, [native.Calls[0].Site], []), new(2, [native.Calls[1].Site], [])] }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanupRegionsNeedMatchedFactoriesAndProvenRepeatedTargets(bool inheritedSibling)
    {
        using var pe = Compile($$"""
            interface ISink { void Submit(); void Flush(); }
            interface ILease : ISink, System.IDisposable { }
            class Sample {
                static ILease Open() => null;
                static void Work() {
                    using (var x = Open()) x.Submit();
                    using (var y = Open()) { y.Submit(); {{(inheritedSibling ? "y.Flush();" : "")}} }
                }
            }
            """);
        int token = Token(pe, "Work");
        var cil = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(token & 0xffffff));
        var factory = cil.Calls.First(c => c.Result?.Type == "ILease");
        var operation = cil.Calls.First(c => c.Candidates.Single().Contains("::Submit(", StringComparison.Ordinal));
        string target = operation.Candidates.Single();
        var witness = new DispatchWitness("ISink", 0, new("receiver", "ILease"), null, null, null);
        var repeated = new CallSite(41, []) { RepeatedInterfaceTarget = target };
        var cleanup = new EhHandler(60, [], null, [], false, 0) { IsFinallyLowering = true };
        var ret = new Amd64().Decode([0xc3], 50);
        var native = Body(1) with
        {
            Entry = 10, OpaqueHandler = true,
            Calls = [factory with { Site = 10 }, operation with { Site = 20, Dispatch = witness },
                factory with { Site = 30 }, operation with { Site = 40, Dispatch = witness }, repeated],
            TryBlocks = [new(1, 1, [new(20, 30)], [cleanup]), new(2, 2, [new(40, 50)], [cleanup])],
            Flow = [new(10, [10, 20, 30, 40, 41, 50], [])],
            Blocks = [new(10, [ret], [])]
        };
        Assert.Contains(IlCalls.Compare(native, 0, pe, token), f => f.Code == "CALLEE_MISSING" && f.Expected.Contains("at least 3", StringComparison.Ordinal));
        Assert.Empty(IlCalls.Compare(native with { Calls = [.. native.Calls[..^1], new(41, [])] }, 0, pe, token));
        Assert.Empty(IlCalls.Compare(native with { TryBlocks = [native.TryBlocks[0]] }, 0, pe, token));
    }

    [Fact]
    public void InlineOnlyMatchingSimpleFieldAccesses()
    {
        using var pe = Compile("""
            class Sample {
                public int Value { get; set; }
                int count;
                int GetCount() => count;
                virtual protected int Read() => count;
                void SetCount(int x) => count = x;
                void Update(int x) => count = x + 1;
                void Property() => Value = 3;
                void Write() => SetCount(4);
                int Load() => GetCount();
                int Other(Sample x) => x.GetCount();
                int Virtual() => Read();
                void Complex() => Update(1);
            }
            """);
        Finding[] Check(string name, OpAccess access, string field = "count") => IlCalls.Compare(Body(1) with
        {
            Fields = [new FieldAccess(128, "this", field, "System.Int32", access, null) { DeclaringType = "Sample" }]
        }, 128, pe, Token(pe, name), options: Reports.Policy(null, extraGameCalls: true));
        Assert.Empty(Check("Property", OpAccess.Write, "<Value>k__BackingField"));
        Assert.Empty(Check("Write", OpAccess.Write));
        Assert.Empty(Check("Load", OpAccess.Read));
        Assert.Single(Check("Other", OpAccess.Read));
        Assert.Single(Check("Virtual", OpAccess.Read));
        Assert.Single(Check("Complex", OpAccess.Write));
        Assert.Single(Check("Load", OpAccess.Write));
        Assert.Single(Check("Property", OpAccess.Write));
    }

    [Theory]
    [InlineData("<size>k__BackingField")]
    [InlineData("m_Size")]
    public void MatchEngineBackingReadOnSameReceiverOnly(string field)
    {
        using var pe = Compile("namespace UnityEngine { class Sample { public int size { get; } static int Read(Sample a, Sample b) => a.size; } }", "UnityEngine.Sample");
        var handle = MetadataTokens.MethodDefinitionHandle(Token(pe, "Read") & 0xffffff);
        var root = CilClosure.Read(pe, handle, new HashSet<string>()).First();
        var read = new FieldAccess(1, "arg0", field, "System.Int32", OpAccess.Read, null) { DeclaringType = "UnityEngine.Sample" };
        Assert.True(FieldParity.ExplainedByEngineGetter([root], read));
        Assert.False(FieldParity.ExplainedByEngineGetter([root], read with { Receiver = "arg1" }));
        Assert.False(FieldParity.ExplainedByEngineGetter([root], read with { Type = "System.Single" }));
        Assert.False(FieldParity.ExplainedByEngineGetter([root], read with { Field = "m_Other" }));
    }

    [Fact]
    public void TypeSlotsAreNotLiterals()
    {
        var frame = new CallFrame();
        var load = new Amd64().Decode(Convert.FromHexString("488b0d00000000"), 0);
        foreach (int kind in new[] { 2, 5 })
        {
            frame.Step(load, _ => new(kind, 0, "Sample"), null);
            var call = new CallSite(128, ["Example.dll!Sample::Read(System.Object)->System.Void"])
            {
                Arguments = [new(0, "value", "System.Object", frame.Value(Register.RCX))]
            };
            Assert.Equal(kind == 5, LiteralParity.NeedsStrings(Body(1) with { Calls = [call] }, false));
        }
    }

    [Fact]
    public void FoldedGetterRequiresMatchingCodeAndData()
    {
        static PhysicalMethod Getter(ulong address, int displacement)
        {
            var decoder = new Amd64();
            byte[] bytes = [0x48, 0x8b, 0x05, .. BitConverter.GetBytes(displacement)];
            return new([decoder.Decode(bytes, address), decoder.Decode([0xc3], address + 7)], [], true, false);
        }
        var getter = Getter(100, 200);
        Assert.True(ConstantGetter.Matches(Getter(200, 100), getter));
        Assert.False(ConstantGetter.Matches(Getter(200, 200), getter));
        Assert.False(ConstantGetter.Matches(getter with { Complete = false }, getter));
    }

    [Fact]
    public void PrimarySourcePrecedesPartialFiles()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(dir, "src")).FullName;
            foreach (string name in new[] { "Sample.View.cs", "Sample.cs", "Sample.actions.cs" }) File.WriteAllText(Path.Combine(source, name), "");
            Assert.Equal(["Sample.cs", "Sample.View.cs", "Sample.actions.cs"], AssemblyRecovery.EnumerateVerifiedSourceFiles(dir, source).Select(Path.GetFileName));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CacheOrdinalsRequireCompleteLambdaPairsAndEqualFieldTypes()
    {
        static INamedTypeSymbol Closure(string extra, string type)
        {
            using var pe = Compile($"class Sample {{ {extra} public System.Func<{type}> Get() => () => 1; }}");
            var reference = MetadataReference.CreateFromImage(pe.GetEntireImage().GetContent());
            var reader = CSharpCompilation.Create("Reader", references: [Core, reference], options: Options.WithMetadataImportOptions(MetadataImportOptions.All));
            return reader.GetTypeByMetadataName("Sample+<>c")!;
        }
        var original = Closure("", "int");
        var changed = Closure("int number;", "int");
        string Pair(IMethodSymbol _) => changed.GetMembers().OfType<IMethodSymbol>().Single(m => m.Name.Contains(">b__", StringComparison.Ordinal)).Name;
        Assert.Contains(TypeParity.Compare("test", original, changed), f => f.Code == "META_FIELD_TYPE");
        Assert.Empty(TypeParity.Compare("test", original, changed, pairedLambda: Pair));
        Assert.Contains(TypeParity.Compare("test", original, Closure("int number;", "long"), pairedLambda: Pair), f => f.Code == "META_FIELD_TYPE");
        Assert.Contains(TypeParity.Compare("test", original, changed, pairedLambda: _ => null), f => f.Code == "META_FIELD_TYPE");
    }
}

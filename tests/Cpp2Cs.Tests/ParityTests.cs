using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

public class ParityTests
{
    static readonly MetadataReference Core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
    static readonly CSharpCompilationOptions Options = new(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release);
    static PEReader Compile(string source)
    {
        var compilation = CSharpCompilation.Create("Example", [CSharpSyntaxTree.ParseText(source)], [Core], Options);
        using var buffer = new MemoryStream();
        var emit = compilation.Emit(buffer);
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));
        return new(new MemoryStream(buffer.ToArray()));
    }
    static int Token(PEReader pe, string name)
    {
        var reader = pe.GetMetadataReader();
        return MetadataTokens.GetToken(reader.MethodDefinitions.Single(h => reader.StringComparer.Equals(reader.GetMethodDefinition(h).Name, name)));
    }
    static MethodContract Body(int token) => new($"Example.dll!0x{token:X8}", "", 128, new("Example.dll", "Sample", (uint)token, 0, null)) { CompleteExtent = true, Blocks = [new(128, [], [])] };

    [Fact]
    public void CompareTypedFieldStoresInEmittedIl()
    {
        using var pe = Compile("class Sample { bool Enabled; int Count; float Rate; void Reset() { Enabled = false; Count = 10; Rate = 0.25f; } }");
        int token = Token(pe, "Reset");
        var contract = Body(token) with { Fields = [new(128, "this", "Enabled", "System.Boolean", OpAccess.Write, "true"), new(132, "this", "Count", "System.Int32", OpAccess.Write, "1000"), new(140, "this", "Rate", "System.Single", OpAccess.Write, "0.5f")] };
        Assert.Equal(["BOOL_FIELD_WRITE_MISMATCH", "INT_FIELD_WRITE_MISMATCH", "FLOAT_FIELD_WRITE_MISMATCH"], FieldParity.Compare(contract, 128, pe, token).Select(f => f.Code));
    }

    [Fact]
    public void ReportAbsentResolvedCallsButNotAnAmbiguousCall()
    {
        using var pe = Compile("class Sample { int Read() => 17; }");
        int token = Token(pe, "Read");
        string[] signatures = ["Example.dll!Writer::Write()->System.Void", "Example.dll!Store::Write<System.Int32>(System.Int32)->System.Void", "Example.dll!IWriter::Write()->System.Void slot 3 receiver Writer", "Example.dll!Writer::WriteLater()->System.Void slot 4"];
        var body = Body(token) with { Calls = [.. signatures.Select((s, i) => new CallSite((ulong)(128 + i), [s]) { Result = new("System.Void", Register.None, false, null) }), new(140, ["first", "second"])] };
        var findings = IlCalls.Compare(body, 128, pe, token);
        Assert.Equal(signatures.Select(s => s.Split(" slot ")[0]), findings.Select(f => f.Expected));
        Assert.All(findings, f => Assert.Equal("CALLEE_MISSING", f.Code));
    }

    [Fact]
    public void CompareEightRegistrationsAndAbstainOnUnknownTarget()
    {
        string[] keys = Enumerable.Range(0, 8).Select(i => "k" + i).ToArray();
        string[] callbacks = keys.Select((_, i) => $"Example.dll!RecordSerializer::Read{i}(System.Object)->System.Int32").ToArray();
        const string register = "Example.dll!RecordSerializer::Register(System.String,System.Func`2<System.Object,System.Int32>)->System.Void";
        string methods = string.Join(' ', keys.Select((_, i) => $"static int Read{i}(object record) => {i};"));
        string Table(int[] order) => "using System; class RecordSerializer { static void Register(string key, Func<object,int> reader) {} " + methods + " static RecordSerializer() {" + string.Join(' ', order.Select(i => $"Register(\"{keys[i]}\", new Func<object,int>(Read{i}));")) + "} }";
        var order = Enumerable.Range(0, 8).ToArray();
        using var pe = Compile(Table(order));
        int token = Token(pe, ".cctor");
        var contract = Body(token) with
        {
            Delegates = keys.Select((_, i) => new DelegateBinding((ulong)(128 + 3 * i), "ctor", new("integer", "0"), callbacks[i])).ToArray(),
            Usages = keys.Select((s, i) => new SlotUse((ulong)(128 + 3 * i), new(5, i, s))).ToArray(),
            Calls = keys.Select((s, i) => new CallSite((ulong)(130 + 3 * i), [register]) { Arguments = [new(0, "key", "System.String", new("usage", s, (uint)i)), new(1, "reader", "System.Func`2<System.Object,System.Int32>", new("delegate", callbacks[i]))] }).ToArray()
        };
        Assert.Empty(IlCalls.Compare(contract, 128, pe, token));
        (order[2], order[4]) = (order[4], order[2]);
        using var swapped = Compile(Table(order));
        Assert.Equal("DELEGATE_ORDER_MISMATCH", Assert.Single(IlCalls.Compare(contract, 128, swapped, token)).Code);
        var partial = contract with { Calls = [.. contract.Calls.SkipLast(1), contract.Calls[^1] with { Candidates = [] }] };
        Assert.Null(RegistrationOrder.Native(partial));
        Assert.Empty(IlCalls.Compare(partial, 128, swapped, token));
    }
}

using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class FieldBodyTests
{
    static INamedTypeSymbol Sample()
    {
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        return CSharpCompilation.Create("Example", [CSharpSyntaxTree.ParseText("public class Sample { public string Text; public int Count; public int Read() => Count; public void Set(string value) { Text = value; } }")], [core]).GetTypeByMetadataName("Sample")!;
    }

    [Fact]
    public void StripOnlyMatchedBarrierForSameReferenceField()
    {
        var type = Sample();
        var method = type.GetMembers("Set").OfType<IMethodSymbol>().Single();
        var ops = Decoder.Create(64, new byte[] { 0x48, 0x83, 0xec, 0x28, 0x49, 0x89, 0xd0, 0x48, 0x8d, 0x51, 0x10, 0xe8, 0xf0, 0x0f, 0, 0, 0x48, 0x83, 0xc4, 0x28, 0xc3 }, 0x1000).ToArray();
        string? Prove(ulong target, string field) => FieldBarrier.Setter(ops, target, method, (t, n) => n == 16 ? t.GetMembers(field).OfType<IFieldSymbol>().Single() : null);
        Assert.Equal(" { this.@Text = @value; }", Prove(0x2000, "Text"));
        Assert.Null(Prove(0x2001, "Text"));
        Assert.Null(Prove(0x2000, "Count"));
    }

    [Fact]
    public void EmitOnlyTypedGetterOnThisReceiver()
    {
        var method = Sample().GetMembers("Read").OfType<IMethodSymbol>().Single();
        var ops = Decoder.Create(64, new byte[] { 0x8b, 0x41, 0x10, 0xc3 }, 0x1000).ToArray();
        var field = new FieldAccess(0x1000, "this", "Count", "System.Int32", OpAccess.Read, null);
        MethodContract contract = new("Example.dll!0x06000001", "", 0x1000, new("Example.dll", "Sample", 0x06000001, 0, null)) { CompleteExtent = true, Blocks = [new(0x1000, ops, [])], Fields = [field] };
        Assert.Equal(" { return this.@Count; }", FieldBody.Prove(contract, method));
        Assert.Null(FieldBody.Prove(contract with { Fields = [field with { Receiver = "arg0" }] }, method));
        Assert.Null(FieldBody.Prove(contract with { OpaqueHandler = true }, method));
    }
}

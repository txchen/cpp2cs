using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class NativeGlobalsTests
{
    [Fact]
    public void KeepNativeAssemblyAttributeAndExpectCompilerModuleMarker()
    {
        var compilation = CSharpCompilation.Create("Labels", references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], options: new(OutputKind.DynamicallyLinkedLibrary));
        PEReader Emit(string title, bool declareType)
        {
            string source = $"[assembly: System.Reflection.AssemblyTitle(\"{title}\")]" + (declareType ? " internal interface Label { }" : "");
            using var bytes = new MemoryStream();
            var result = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(source)).Emit(bytes);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            return new PEReader(new MemoryStream(bytes.ToArray()));
        }
        using var original = Emit("First", false);
        using var candidate = Emit("First", true);
        using var changed = Emit("Second", true);
        Assert.Empty(original.GetMetadataReader().GetModuleDefinition().GetCustomAttributes());
        Assert.NotEmpty(candidate.GetMetadataReader().GetModuleDefinition().GetCustomAttributes());
        Assert.True(DeclarationMetadata.NativeGlobalsMatch(original, candidate, compilation));
        Assert.False(DeclarationMetadata.NativeGlobalsMatch(original, changed, compilation));
        Assert.False(DeclarationMetadata.NativeGlobalsMatch(original, original, compilation));
    }
}

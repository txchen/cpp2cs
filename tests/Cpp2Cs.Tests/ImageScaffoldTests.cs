using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class ImageScaffoldTests
{
    [Fact]
    public void ResolveMethodInItsOwnImage()
    {
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        PortableExecutableReference Image(string name)
        {
            var tree = CSharpSyntaxTree.ParseText("public static class Shared { public static int Parent() => 1; }");
            using var bytes = new MemoryStream();
            Assert.True(CSharpCompilation.Create(name, [tree], [core], options).Emit(bytes).Success);
            return MetadataReference.CreateFromImage(bytes.ToArray());
        }
        var first = Image("First");
        var second = Image("Second");
        var context = CSharpCompilation.Create("Reader", references: [core, first, second], options: options);
        Assert.Null(context.GetTypeByMetadataName("Shared"));
        Assert.Equal("Second", DeclarationJoin.Method(context, second, "Shared", 0x06000001, "Parent", new("Parent", [], "System.Int32", []))!.ContainingAssembly.Name);
    }

    [Fact]
    public void CompileDependencyBeforeImageWithSameMethodToken()
    {
        var sample = new BinarySample();
        sample.Tables[5].AddRange(sample.Tables[5].ToArray()); sample.Set(5, 36, 1);
        sample.Tables[19].AddRange(sample.Tables[19].ToArray());
        sample.Set(19, 0, sample.Name("Dependent")); sample.Set(19, 84, 0x02000002);
        sample.Set(19, 88, sample.Name("Provider")); sample.Set(19, 96, 3); sample.Set(19, 124, 1); sample.Set(19, 172, 0x02000002);
        sample.Tables[20].AddRange(sample.Tables[20].ToArray());
        sample.Set(20, 0, sample.Name("Dependent.dll")); sample.Set(20, 40, sample.Name("Provider.dll")); sample.Set(20, 44, 1); sample.Set(20, 48, 1);
        sample.Tables[21].AddRange(sample.Tables[21].ToArray()); sample.Set(21, 16, sample.Name("Dependent")); sample.Set(21, 64, 1); sample.Set(21, 80, sample.Name("Provider"));
        sample.Word(176, 4); sample.Pointer(184, 700); sample.Pointer(700, 264); sample.Pointer(708, 368); sample.Pointer(716, 384); sample.Pointer(724, 760); sample.Data(760, 1, 0, 0x120000);
        sample.Word(208, 2); sample.Pointer(216, 640); sample.Word(224, 2); sample.Pointer(232, 660); sample.Pointer(660, 304); sample.Pointer(668, 304);
        sample.Word(16, 2); sample.Pointer(24, 880); sample.Pointer(880, 920); sample.Pointer(888, 952);
        sample.Pointer(920, 1000); sample.Word(928, 1); sample.Pointer(936, 72);
        sample.Pointer(952, 1024); sample.Word(960, 1); sample.Pointer(968, 72);
        "Dependent.dll\0"u8.CopyTo(sample.Image.AsSpan(2024)); "Provider.dll\0"u8.CopyTo(sample.Image.AsSpan(2048));
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            Small.Create(root);
            string dummyDir = Path.Combine(root, "dummy");
            string refs = Path.Combine(root, "refs");
            var core = MetadataReference.CreateFromFile(Path.Combine(refs, "System.Runtime.dll"));
            void Emit(string name, string expression, params MetadataReference[] dependencies)
            {
                var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText($"public static class {name.Replace('.', '_')} {{ public static double Read() => {expression}; }}")], [core, .. dependencies], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
                using var output = File.Create(Path.Combine(dummyDir, name + ".dll"));
                Assert.True(compilation.Emit(output).Success);
            }
            Emit("System.Runtime", "default");
            Emit("Provider", "default");
            Emit("Dependent", "Provider.Read()", MetadataReference.CreateFromFile(Path.Combine(dummyDir, "Provider.dll")));
            Emit("Provider", "Dependent.Read()", MetadataReference.CreateFromFile(Path.Combine(dummyDir, "Dependent.dll")));
            string workspace = Path.Combine(root, "work");
            int Run(string verb) => Program.Main([verb, "--binary", binary, "--metadata", metadata, "--reference", refs, "--dummy", dummyDir, "--out", workspace, .. verb == "scaffold" ? new[] { "--script-identity-map" } : Array.Empty<string>()]);
            Assert.Equal(0, Run("scaffold"));
            var map = Reports.Load<ScriptIdentityMap>(Path.Combine(workspace, "script-identity-map.json"));
            Assert.Equal(1, map.SchemaVersion);
            Assert.Empty(map.Scripts);
            Assert.Equal(0, Run("lift"));
            Assert.Equal(0, Run("verify"));
            Assert.Equal(["Dependent.dll", "Provider.dll"], Directory.EnumerateFiles(Path.Combine(workspace, "verified"), "*.dll").Select(Path.GetFileName).Order());
            Directory.Delete(workspace, true);
            foreach (int offset in new[] { 36, 56 })
            {
                sample.Set(21, offset, 1);
                File.WriteAllBytes(metadata, sample.Metadata());
                Assert.Equal(1, Run("lift"));
                sample.Set(21, offset, 0);
            }
            return 0;
        });
    }
}

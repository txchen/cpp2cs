using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class ImageScaffoldTests
{
    [Theory]
    [InlineData("2.0.0.0", "missing")]
    [InlineData("2.1.0.0", "contract")]
    [InlineData("2.1.0.0", "older")]
    [InlineData("2.1.0.0", "empty")]
    public void BindNetStandardPeersToTheSelectedCore(string version, string referenceKind)
    {
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        PortableExecutableReference Emit(string name, string source, params MetadataReference[] references)
        {
            using var bytes = new MemoryStream();
            var settings = name == "netstandard" ? options.WithCryptoPublicKey(ProofReferences.PublicKey).WithDelaySign(true) : options;
            var result = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references, settings).Emit(bytes);
            Assert.True(result.Success, string.Join('\n', result.Diagnostics));
            return MetadataReference.CreateFromImage(bytes.ToArray());
        }

        PortableExecutableReference Standard(string revision) => Emit("netstandard", $$"""
            [assembly: System.Reflection.AssemblyVersion("{{revision}}")]
            namespace System
            {
                public class Object { }
                public class ValueType { }
                public struct Void { }
                public struct Int32 { }
                public class String { }
                public class Attribute { }
                public struct Boolean { }
                public class Enum : ValueType { }
                public enum AttributeTargets { All = 32767 }
                public class AttributeUsageAttribute : Attribute
                {
                    public AttributeUsageAttribute(AttributeTargets targets) { }
                    public bool AllowMultiple { get; set; }
                    public bool Inherited { get; set; }
                }
            }
            namespace System.Reflection
            {
                public class AssemblyVersionAttribute : Attribute { public AssemblyVersionAttribute(string version) { } }
            }
            """);
        static void CheckFacade(MetadataReference reference, string expectedVersion)
        {
            using var metadata = (AssemblyMetadata)((PortableExecutableReference)reference).GetMetadata();
            var reader = metadata.GetModules()[0].GetMetadataReader();
            Assert.Equal(new Version(expectedVersion), reader.GetAssemblyDefinition().Version);
            Assert.NotEmpty(reader.ExportedTypes);
        }

        var standard = Standard(version);
        var peer = Emit("Peer", "public class Base { }", standard);
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        List<MetadataReference> references = [core];
        if (referenceKind == "contract") references.Add(standard);
        if (referenceKind == "empty")
        {
            var empty = Emit("netstandard", $"[assembly: System.Reflection.AssemblyVersion(\"{version}\")]", core);
            using var metadata = (AssemblyMetadata)empty.GetMetadata();
            var reader = metadata.GetModules()[0].GetMetadataReader();
            Assert.Single(reader.TypeDefinitions);
            Assert.Empty(reader.ExportedTypes);
            references.Add(empty);
        }
        if (referenceKind == "older")
        {
            references.Add(Standard("2.0.0.0"));
            ProofReferences.ResolveNetStandard(references);
            CheckFacade(references.Last(), "2.0.0.0");
        }
        references.Add(peer);
        ProofReferences.ResolveNetStandard(references);
        Emit("Proof", "class Derived : Base { public System.Object Read() => this; }", [.. references]);
        var facade = references.Last();
        CheckFacade(facade, version);
        ProofReferences.ResolveNetStandard(references);
        Assert.Same(facade, references.Last());
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CountClosedMethodsWithoutApprovingTheAssembly(bool bothProven)
    {
        var sample = new BinarySample();
        sample.Tables[5].AddRange(sample.Tables[5].ToArray());
        sample.Set(5, 32, sample.Name("Other"));
        sample.Set(5, 52, 0x06000002);
        sample.Tables[19][64] = 2;
        sample.Word(48, 2);
        sample.Pointer(56, 640);
        sample.Word(640, BinarySample.Base + 4096);
        sample.Word(648, BinarySample.Base + (bothProven ? 4096ul : 4128ul));
        sample.Image[544] = 0xcc;
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            Small.Create(root);
            string refs = Path.Combine(root, "refs"), dummy = Path.Combine(root, "dummy"), work = Path.Combine(root, "work");
            var tree = CSharpSyntaxTree.ParseText("[assembly: System.Reflection.AssemblyTitle(\"Original\")] public static class DoubleConstReturnSample { public static double Read() => 1; public static double Other() => 1; }");
            var reference = MetadataReference.CreateFromFile(Path.Combine(refs, "System.Runtime.dll"));
            using (var dll = File.Create(Path.Combine(dummy, "Sample.dll")))
                Assert.True(CSharpCompilation.Create("Sample", [tree], [reference], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(dll).Success);
            foreach (string verb in new[] { "lift", "verify" })
            {
                Assert.Equal(2, Program.Main([verb, "--binary", binary, "--metadata", metadata, "--reference", refs, "--dummy", dummy, "--out", work]));
                var report = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
                Assert.Equal(2, report.Checked);
                Assert.Equal(bothProven ? 2 : 1, report.Passed);
                Assert.DoesNotContain(report.Items, r => r.Method == Small.Key);
                Assert.Contains(report.Items, r => r.Method.StartsWith("Sample.dll!0x02", StringComparison.Ordinal));
                Assert.False(Directory.Exists(Path.Combine(work, "verified")));
            }
            return 0;
        });
    }

    [Fact]
    public void CompileWithTransitiveDummyReferencesButNotAnUnrelatedTypeOfTheSameName()
    {
        var sample = new BinarySample();
        sample.Image[512] = 0xc3;
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            Small.Create(root);
            string refs = Path.Combine(root, "refs"), dummies = Path.Combine(root, "dummy");
            var runtime = MetadataReference.CreateFromFile(Path.Combine(refs, "System.Runtime.dll"));
            MetadataReference Emit(string name, string source, params MetadataReference[] dependencies)
            {
                string path = Path.Combine(dummies, name + ".dll");
                using (var dll = File.Create(path))
                    Assert.True(CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], [runtime, .. dependencies], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(dll).Success);
                return MetadataReference.CreateFromFile(path);
            }
            var foundation = Emit("Foundation", "public class Mark : System.Attribute { }");
            var labels = Emit("Labels", "public class LabelAttribute : Mark { }", foundation);
            Emit("OtherLabels", "public class LabelAttribute : System.Attribute { }");
            Emit("Sample", "[Label] public static class DoubleConstReturnSample { public static double Read() => 1; }", foundation, labels);
            string work = Path.Combine(root, "work");
            int Scaffold() => Program.Main(["scaffold", "--binary", binary, "--metadata", metadata, "--dummy", dummies, "--reference", refs, "--out", work]);
            Assert.Equal(0, Scaffold());
            Assert.Contains("LabelAttribute", File.ReadAllText(Directory.GetFiles(Path.Combine(work, "src"), "*.cs", SearchOption.AllDirectories).Single()));
            Directory.Delete(work, true);
            File.Copy(Path.Combine(dummies, "OtherLabels.dll"), Path.Combine(refs, "OtherLabels.dll"));
            Assert.Equal(2, Scaffold());
            var report = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            Assert.Contains(report.Items.SelectMany(i => i.Diagnostics), d => d.Contains("CS0433", StringComparison.Ordinal));
            return 0;
        });
    }

    internal static BinarySample DependencySample()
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
        return sample;
    }

    [Theory]
    [InlineData("Dependent")]
    [InlineData("Provider")]
    public void FailedAssemblySetRetainsOnlyMetadataCoverage(string failed)
    {
        var sample = DependencySample();
        sample.Set(5, 32 + 24, 0x10000096); // Provider.Read is an internal call.
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference"), "--out", work];
            Assert.Equal(0, Program.Main(["scaffold", .. args]));
            string source = Path.Combine(work, "src", failed + ".dll", failed + ".cs");
            File.AppendAllText(source, "\n#error fail this assembly\n");
            Assert.Equal(2, Program.Main(["verify", .. args]));
            var report = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            Assert.All(report.Items, item => Assert.Equal("compile", item.Reason));
            Assert.Equal(1, report.Coverage!["declaration_only"]);
            Assert.Equal(0, report.Coverage["paired"]);
            Assert.Equal(2, report.Coverage["unpaired"]);
            Assert.Empty(report.CandidateAssemblies!);
            Assert.All(report.RuleComparisons!.Values, count => Assert.Equal(0, count));
            return 0;
        });
    }

    [Fact]
    public void KeepPeerFindingsWhenOneExpressionProofFails()
    {
        var sample = DependencySample();
        sample.Data(264, 0, 0, 8 << 16);
        sample.Set(5, 12, 0);
        sample.Set(5, 28, 0x1ffff);
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("value"), 0x08000001, 0));
        new byte[] { 0x8d, 0x41, 1, 0xc3 }.CopyTo(sample.Image, 512);
        sample.Pointer(968, 80);
        sample.Word(80, BinarySample.Base + 0x1020);
        new byte[] { 0xb8, 42, 0, 0, 0, 0xc3 }.CopyTo(sample.Image, 544);
        sample.Tables[16].AddRange(BinarySample.Words(3));
        sample.Set(19, 76, 1);
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            string refs = Path.Combine(AppContext.BaseDirectory, "reference");
            string dir = Directory.CreateDirectory(Path.Combine(root, "candidate")).FullName;
            foreach (string name in new[] { "Dependent", "Provider" })
            {
                string parameter = name == "Dependent" ? "int value" : "";
                var tree = CSharpSyntaxTree.ParseText($"public static class {name} {{ public static int Read({parameter}) => 7; }}");
                var compilation = CSharpCompilation.Create(name, [tree], [MetadataReference.CreateFromFile(Path.Combine(refs, "System.Runtime.dll"))],
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
                using var file = File.Create(Path.Combine(dir, name + ".dll"));
                Assert.True(compilation.Emit(file).Success);
            }
            string work = Path.Combine(root, "work");
            Assert.Equal(2, Program.Main(["verify", "--binary", binary, "--metadata", metadata, "--assemblies", dir, "--reference", refs, "--out", work]));
            var report = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            Assert.Equal(2, report.Checked);
            Assert.Contains(report.Items, i => i.Method == "Dependent.dll!0x06000001" && i.Reason == "compile" &&
                i.Diagnostics.Any(d => d.StartsWith("Expression proof:")));
            Assert.Contains(report.Items, i => i.Method == "Provider.dll!0x06000001" && i.Findings.Any(f => f.Code == "CONST_INT_RETURN_MISMATCH"));

            string path = Path.Combine(root, "trims.json");
            File.WriteAllText(path, """
                {"schemaVersion":1,"trims":[
                    {"method":"Provider.dll!Provider::Read()->System.Int32"},
                    {"type":"Provider.dll!Provider"}
                ]}
                """);
            string filtered = Path.Combine(root, "filtered");
            Assert.Equal(2, Program.Main(["verify", "--binary", binary, "--metadata", metadata, "--assemblies", dir, "--reference", refs,
                "--out", filtered, "--only-assemblies", "Provider,Dependent", "--scope-trims", path]));
            var scoped = Reports.Load<Report>(Path.Combine(filtered, "needs-review.json"));
            Assert.Contains(scoped.Items, i => i.Reason == "compile" && i.ScopeTrimmed == null);
            var trimmed = Assert.Single(scoped.Items, i => i.Method == "Provider.dll!0x06000001").ScopeTrimmed!;
            Assert.NotNull(trimmed.Rule.Method);
            Assert.Contains(trimmed.Findings, f => f.Code == "CONST_INT_RETURN_MISMATCH");
            return 0;
        });
    }

    [Fact]
    public void CompileDependencyBeforeImageWithSameMethodToken()
    {
        var sample = DependencySample();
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
            int Run(string verb, params string[] selectors) => Program.Main([verb, "--binary", binary, "--metadata", metadata, "--reference", refs, "--dummy", dummyDir, "--out", workspace, .. selectors, .. verb == "scaffold" ? new[] { "--script-identity-map" } : Array.Empty<string>()]);
            Assert.Equal(0, Run("scaffold"));
            var map = Reports.Load<ScriptIdentityMap>(Path.Combine(workspace, "script-identity-map.json"));
            Assert.Equal(1, map.SchemaVersion);
            Assert.Empty(map.Scripts);
            Assert.Equal(0, Run("lift"));
            Assert.Equal(0, Run("verify"));
            Assert.Equal(["Dependent.dll", "Provider.dll"], Directory.EnumerateFiles(Path.Combine(workspace, "verified"), "*.dll").Select(Path.GetFileName).Order());

            // Split Dependent into two partial class files and verify source-mode compiles & publishes both
            string depDir = Path.Combine(workspace, "src", "Dependent.dll");
            string depPrimary = Path.Combine(depDir, "Dependent.cs");
            string depOriginal = File.ReadAllText(depPrimary);
            Assert.Contains("public static class Dependent", depOriginal);
            File.WriteAllText(depPrimary, "public static partial class Dependent\n{\n}\n");
            string depPart = Path.Combine(depDir, "Dependent.Part2.cs");
            File.WriteAllText(depPart, depOriginal.Replace("public static class Dependent", "public static partial class Dependent", StringComparison.Ordinal));
            Assert.Equal(0, Run("verify"));
            Assert.True(File.Exists(Path.Combine(workspace, "verified", "src", "Dependent.dll", "Dependent.cs")));
            Assert.True(File.Exists(Path.Combine(workspace, "verified", "src", "Dependent.dll", "Dependent.Part2.cs")));
            File.Delete(depPart);
            File.WriteAllText(depPrimary, depOriginal);

            // Symlinked directory or file inside src/<assembly>/ must be rejected by source-mode verify
            string outsideDir = Path.Combine(root, "outside");
            Directory.CreateDirectory(outsideDir);
            string outsideFile = Path.Combine(outsideDir, "Outside.cs");
            File.WriteAllText(outsideFile, "public static partial class Dependent {}");
            string linkedDir = Path.Combine(depDir, "linked-sub");
            Directory.CreateSymbolicLink(linkedDir, outsideDir);
            Assert.Equal(1, Run("verify"));
            Directory.Delete(linkedDir);
            string linkedFile = Path.Combine(depDir, "Dependent.Link.cs");
            File.CreateSymbolicLink(linkedFile, outsideFile);
            Assert.Equal(1, Run("verify"));
            File.Delete(linkedFile);

            // Symlinked primary source file must be rejected before reading
            string outsidePrimary = Path.Combine(outsideDir, "Dependent.cs");
            File.WriteAllText(outsidePrimary, depOriginal);
            File.Delete(depPrimary);
            File.CreateSymbolicLink(depPrimary, outsidePrimary);
            Assert.Equal(1, Run("verify"));
            File.Delete(depPrimary);
            File.WriteAllText(depPrimary, depOriginal);

            // Symlinked src root itself must be rejected before reading any primary or additional source file
            string realSrc = Path.Combine(workspace, "src");
            string movedSrc = Path.Combine(root, "external-src");
            Directory.Move(realSrc, movedSrc);
            Directory.CreateSymbolicLink(realSrc, movedSrc);
            Assert.Equal(1, Run("verify"));
            Directory.Delete(realSrc);
            Directory.Move(movedSrc, realSrc);
            Assert.Equal(0, Run("verify"));

            Directory.Delete(outsideDir, true);
            Directory.Delete(workspace, true);
            string[] selected = ["--assembly", "Dependent.dll"];
            Assert.Equal(0, Run("lift", selected));
            var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            string baseline = Path.Combine(root, "baseline.json");
            Reports.Save(baseline, new Baseline(1, report.Input, report.PolicyHash, [
                new("Provider.dll!0x06000001", "FIELD_MISSING", new string('a', 64)),
                new("Provider.dll!0x02000002", "META_FIELD_TYPE", new string('b', 64))]));
            Assert.Equal(0, Run("verify", [.. selected, "--baseline", baseline]));
            Assert.Equal("assemblies:Dependent.dll", Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Scope);
            Assert.Equal(["Dependent.dll"], Directory.EnumerateFiles(Path.Combine(workspace, "verified"), "*.dll").Select(Path.GetFileName));
            var supplied = Path.Combine(root, "supplied");
            Directory.CreateDirectory(supplied);
            File.Copy(Path.Combine(workspace, "verified", "Dependent.dll"), Path.Combine(supplied, "Dependent.dll"));
            Assert.Equal(0, Run("verify", "--assembly", "Dependent.dll", "--assemblies", supplied));
            Assert.Null(Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).MetadataImages);
            Assert.Equal(0, Run("verify", "--only-assemblies", "Dependent", "--assemblies", supplied));
            var filtered = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            Assert.Equal(["Dependent.dll", "Provider.dll"], filtered.MetadataImages!.Order());
            Assert.Equal(["Dependent.dll"], filtered.CandidateAssemblies!.Keys);
            Assert.Equal(1, Run("verify", "--only-assemblies", "Dependent,"));
            Assert.Equal(1, Run("verify", "--only-assemblies", "Unknown"));
            Assert.Equal(1, Run("verify", ["--only-assemblies", "Dependent", .. selected]));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal(0, Run("verify", "--assembly", "Dependent.dll", "--method", "Dependent.dll!0x06000001"));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal("assemblies:Dependent.dll;method:Dependent.dll!0x06000001", Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Scope);
            Directory.Delete(workspace, true);
            Assert.Equal(0, Run("lift", "--assembly", "Provider.dll", "--assembly", "Dependent.dll"));
            Assert.Equal(0, Run("verify", "--only-assemblies", "Provider, Dependent.dll"));
            Assert.Equal("assemblies:Dependent.dll,Provider.dll", Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Scope);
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

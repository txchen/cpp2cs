using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class CodegenTests
{
    [Fact]
    public void ExportOnlySourceScriptsWithResolvedAncestry()
    {
        var runtime = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        CSharpCompilation Compile(string name, string source, params MetadataReference[] references) => CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], [runtime, .. references], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var engine = Compile("UnityEngine.CoreModule", "namespace UnityEngine; public class MonoBehaviour { }");
        var target = Compile("Sample", "namespace Examples; class Outer { public class Child : Script {} } class Script : UnityEngine.MonoBehaviour {} [System.Runtime.CompilerServices.CompilerGenerated] class Hidden : Script {}", engine.ToMetadataReference());
        var map = ScriptIdentityMap.Create([("Sample.DLL", target)]);
        Assert.Equal(["Outer+Child", "Script"], map.Scripts.Select(s => s.TypeName));
        var child = map.Scripts[0];
        Assert.Equal("Sample.DLL", child.Assembly);
        Assert.Equal("Examples", child.Namespace);
        Assert.Equal(11500000, child.FileId11500000);
        Assert.Equal(Reports.Hash(System.Text.Encoding.UTF8.GetBytes("cpp2cs.script.v1\0Sample.DLL\0Examples\0Outer+Child"))[..32], child.DeterministicGuid);
        Assert.Throws<InvalidDataException>(() => ScriptIdentityMap.Create([("Sample.DLL", target), ("Sample.DLL", target)]));
    }

    [Fact]
    public void VerifyDeclarationOnlyInterfaceWithoutNativeEntry()
    {
        var sample = new BinarySample();
        sample.Set(19, 84, 0x02000002);
        sample.Set(19, 28, 0xa1);
        sample.Set(19, 16, -1);
        sample.Set(5, 24, 0x05c6);
        sample.Word(72, 0);
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            Small.Create(root);
            var reference = MetadataReference.CreateFromFile(Path.Combine(root, "refs", "System.Runtime.dll"));
            var dummy = CSharpCompilation.Create("Sample", [CSharpSyntaxTree.ParseText("public interface DoubleConstReturnSample { double Read(); }")], [reference], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
            using (var file = File.Create(Path.Combine(root, "dummy", "Sample.dll"))) Assert.True(dummy.Emit(file).Success);
            string workspace = Path.Combine(root, "work");
            int Run(string verb) => Program.Main([verb, "--binary", binary, "--metadata", metadata, "--reference", Path.Combine(root, "refs"), "--dummy", Path.Combine(root, "dummy"), "--out", workspace]);
            Assert.Equal(0, Run("scaffold"));
            Assert.Equal(0, Run("verify"));
            var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            Assert.Equal(1, report.Passed);
            Assert.Empty(report.Items);
            return 0;
        });
    }

    [Fact]
    public void PublishCompleteScalarAssemblyButNotAnOpaqueSibling()
    {
        var sample = new BinarySample();
        sample.Set(19, 84, 0x02000002);
        sample.Tables[5].AddRange(sample.Tables[5].ToArray());
        sample.Set(5, 32, sample.Name("Second"));
        sample.Set(5, 32 + 20, 0x06000002);
        sample.Tables[19][64] = 2;
        sample.Word(48, 2);
        sample.Pointer(56, 600);
        sample.Word(600, BinarySample.Base + 4096);
        sample.Word(608, BinarySample.Base + 4096);
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            Small.Create(root, "public static double Read() => default; public static double Second() => default;");
            string workspace = Path.Combine(root, "work");
            int Run(string verb, params string[] options) => Program.Main([verb, "--binary", binary, "--metadata", metadata, "--reference", Path.Combine(root, "refs"), "--dummy", Path.Combine(root, "dummy"), "--out", workspace, .. options]);
            Assert.Equal(0, Run("scaffold"));
            Assert.Equal(2, Run("verify"));
            Assert.Equal(0, Run("lift"));
            Assert.Equal(0, Run("verify"));
            Assert.True(File.Exists(Path.Combine(workspace, "verified", "Sample.dll")));
            string file = Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories).Single();
            string current = File.ReadAllText(file);
            string batch = Path.Combine(root, "candidates.json");
            Reports.Save(batch, new CandidateList(1, [new("Sample.dll!0x06000009", "{}")]));
            Assert.Equal(2, Run("apply", "--candidates", batch));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal(0, Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Passed);
            string candidate = Path.Combine(root, "body.cs");
            int Apply(string body)
            {
                File.WriteAllText(candidate, body);
                return Run("apply", "--method", Small.Key, "--candidate", candidate);
            }
            string build = Path.Combine(workspace, "build", "Sample.dll");
            byte[] before = File.ReadAllBytes(build);
            foreach (string bad in new[] { "{ return missing; }", "{ return 2d; }", "public static double Second() { return 1d; }" })
            {
                Assert.Equal(2, Apply(bad));
                Assert.Equal(current, File.ReadAllText(file));
                Assert.Equal(before, File.ReadAllBytes(build));
                Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            }
            File.WriteAllText(batch, System.Text.Json.JsonSerializer.Serialize(new { schemaVersion = 1, items = new[] {
                new { method = Small.Key, code = "{ return missing; }" },
                new { method = "Sample.dll!0x06000002", code = "{ return 1.000d; }" }
            } }));
            Assert.Equal(2, Run("apply", "--candidates", batch));
            Assert.Contains("return 1.000d;", File.ReadAllText(file));
            Assert.DoesNotContain("missing", File.ReadAllText(file));
            File.WriteAllText(batch, System.Text.Json.JsonSerializer.Serialize(new { schemaVersion = 1, items = new[] {
                new { method = "Sample.dll!0x06000002", code = "{ return 1d; }" }
            } }));
            Assert.Equal(0, Run("apply", "--candidates", batch));
            Assert.Equal(0, Run("verify"));
            Assert.Equal(0, Apply("```cs\n{ return 1.0; }\n```"));
            Assert.Contains("return 1.0;", File.ReadAllText(file));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal(0, Run("verify"));
            Assert.Equal(0, Apply("{ return 1d; }"));
            current = File.ReadAllText(file);
            string edited = current.Replace("return 1d;", "return 0d;");
            File.WriteAllText(file, edited);
            Assert.Equal(1, Run("lift"));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal(0, Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Passed);
            Assert.Equal(edited, File.ReadAllText(file));
            string baseline = Path.Combine(root, "baseline.json");
            Assert.Equal(2, Run("verify", "--write-baseline", baseline));
            Assert.Equal(2, Reports.Load<Baseline>(baseline).Findings.Length);
            Assert.Equal(1, Run("verify", "--baseline", baseline, "--include-debug"));
            Assert.Equal(1, Run("verify", "--method", Small.Key, "--write-baseline", baseline));
            Assert.Equal(2, Run("verify", "--method", Small.Key, "--baseline", baseline, "--assemblies", Path.Combine(workspace, "build")));
            var partial = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            Assert.True(Assert.Single(Assert.Single(partial.Items).Findings).Baselined);
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            File.WriteAllText(file, edited.Replace("return 0d;", "return 2d;"));
            Assert.Equal(2, Run("verify", "--baseline", baseline));
            Assert.All(Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Items, item => Assert.False(Assert.Single(item.Findings).Baselined));
            File.WriteAllText(file, "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Peer\")]\n" + current);
            Assert.Equal(2, Run("verify"));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            File.WriteAllText(file, current.Replace("return 1d;", "throw null;"));
            Assert.Equal(2, Run("verify"));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            return 0;
        });
    }

    [Fact]
    public void LiftDirectCallAndReportItsRemoval()
    {
        var sample = new BinarySample();
        sample.Set(19, 84, 0x02000002);
        sample.Tables[5].AddRange(sample.Tables[5].ToArray()); sample.Set(5, 32, sample.Name("Second")); sample.Set(5, 52, 0x06000002);
        sample.Tables[19][64] = 2;
        sample.Word(48, 2); sample.Pointer(56, 600); sample.Word(600, BinarySample.Base + 4096); sample.Word(608, BinarySample.Base + 4128);
        sample.Image[1298] = 8;
        new byte[] { 0x48, 0x83, 0xec, 0x28, 0xe8, 0x17, 0, 0, 0, 0x48, 0x83, 0xc4, 0x28, 0xc3 }.CopyTo(sample.Image, 512);
        new byte[] { 0xb8, 3, 0, 0, 0, 0xc3 }.CopyTo(sample.Image, 544);
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            Small.Create(root, "public static int Read() => default; public static int Second() => default;");
            string workspace = Path.Combine(root, "work");
            int Run(string verb, params string[] options) => Program.Main([verb, "--binary", binary, "--metadata", metadata, "--reference", Path.Combine(root, "refs"), "--dummy", Path.Combine(root, "dummy"), "--out", workspace, .. options]);
            Assert.Equal(0, Run("lift"));
            Assert.Equal(0, Run("verify"));
            Assert.Equal(0, Run("verify", "--assemblies", Path.Combine(workspace, "verified")));
            string file = Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories).Single();
            string original = File.ReadAllText(file);
            Assert.Contains(".@Second()", original);
            File.WriteAllText(file, original.Replace("global::DoubleConstReturnSample.@Second()", "4"));
            Assert.Equal(2, Run("verify"));
            string report = Path.Combine(workspace, "needs-review.json");
            var missing = Assert.Single(Reports.Load<Report>(report).Items.SelectMany(i => i.Findings), f => f.Code == "CALLEE_MISSING");
            File.WriteAllText(file, original);
            Assert.Equal(2, Run("verify", "--method", Small.Key, "--assemblies", Path.Combine(workspace, "build")));
            Assert.Contains(missing, Assert.Single(Reports.Load<Report>(report).Items).Findings);
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            return 0;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiftStraightLineAndConditionalIntegerExpressions(bool branch)
    {
        var sample = new BinarySample();
        sample.Set(19, 84, 0x02000002);
        sample.Set(5, 12, 0);
        sample.Tables[5][30] = 1;
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("value"), 0x08000001, 0));
        sample.Image[1298] = 8;
        byte[] instructions = branch ? [0x85, 0xc9, 0x74, 0x04, 0x8b, 0xc1, 0xc3, 0x90, 0x31, 0xc0, 0xc3] : [0x8b, 0xc1, 0x83, 0xc0, 0x03, 0xc3];
        instructions.CopyTo(sample.Image, 512);
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            Small.Create(root, "public static int Read(int value) => default;");
            string workspace = Path.Combine(root, "work");
            int Run(string verb) => Program.Main([verb, "--binary", binary, "--metadata", metadata, "--reference", Path.Combine(root, "refs"), "--dummy", Path.Combine(root, "dummy"), "--out", workspace]);
            Assert.Equal(0, Run("scaffold"));
            Assert.Equal(0, Run("lift"));
            var source = File.ReadAllText(Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories).Single());
            Assert.Contains(branch ? "?" : "+ 3", source);
            Assert.DoesNotContain("NotImplementedException", source);
            Assert.Equal(0, Run("verify"));
            return 0;
        });
    }

    [Fact]
    public void KeepOpaqueGetterAsDraft()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Small.Create(root);
            var binary = Small.Binary();
            binary[512] = 0xC3;
            File.WriteAllBytes(Path.Combine(root, "small.dll"), binary);
            string workspace = Path.Combine(root, "work");
            int Run(string verb) => Program.Main([verb, "--binary", Path.Combine(root, "small.dll"), "--metadata", Path.Combine(root, "global-metadata.dat"), "--reference", Path.Combine(root, "refs"), "--out", workspace]);
            Assert.Equal(2, Run("lift"));
            var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            var item = Assert.Single(report.Items);
            Assert.Equal("draft", item.Reason);
            Assert.Contains(Small.Key, File.ReadAllText(Path.Combine(workspace, item.Draft!)));
            Assert.Contains("NotImplementedException", File.ReadAllText(Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories).Single()));
            Assert.Equal(2, Run("verify"));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
        }
        finally { Directory.Delete(root, true); }
    }

    [CatalogTheory]
    [InlineData(8, "int", 1000, "CONST_INT_RETURN_MISMATCH")]
    [InlineData(2, "bool", 1, "BOOL_RETURN_MISMATCH")]
    public void CompareScalarAndKeepEdits(byte kind, string type, int expected, string code)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Small.Create(root, $"public static {type} Read() => default;");
            var binary = Small.Binary();
            binary[1298] = kind;
            binary[512] = 0xB8;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(binary.AsSpan(513), expected);
            binary[517] = 0xC3;
            File.WriteAllBytes(Path.Combine(root, "small.dll"), binary);
            string workspace = Path.Combine(root, "work");
            int Run(string verb) => Program.Main([verb, "--binary", Path.Combine(root, "small.dll"), "--metadata", Path.Combine(root, "global-metadata.dat"), "--reference", Path.Combine(root, "refs"), "--dummy", Path.Combine(root, "dummy"), "--out", workspace]);
            Assert.Equal(0, Run("lift"));
            Assert.Equal(0, Run("verify"));
            var source = Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories).Single();
            string original = File.ReadAllText(source);
            string edited = original.Replace(kind == 2 ? "return true;" : "return 1000;", "return default;");
            File.WriteAllText(source, edited);
            Assert.Equal(1, Run("lift"));
            Assert.Equal(edited, File.ReadAllText(source));
            Assert.Equal(2, Run("verify"));
            var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            Assert.Equal(code, Assert.Single(Assert.Single(report.Items).Findings).Code);
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
        }
        finally { Directory.Delete(root, true); }
    }
}

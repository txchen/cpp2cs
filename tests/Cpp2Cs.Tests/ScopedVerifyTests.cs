using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class ScopedVerifyTests
{
    [Theory]
    [InlineData("""{"method":"Sample.dll!DoubleConstReturnSample::Read()->System.Double"}""")]
    [InlineData("""{"type":"Sample.dll!DoubleConstReturnSample","reason":"Excluded by the caller"}""")]
    public void TrimFindingsWithoutGrantingProof(string selector)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Small.Create(root);
            string work = Path.Combine(root, "work"), path = Path.Combine(root, "trims.json");
            string report = Path.Combine(work, "needs-review.json");
            string[] args = ["--binary", Path.Combine(root, "small.dll"), "--metadata", Path.Combine(root, "global-metadata.dat"),
                "--reference", Path.Combine(root, "refs"), "--dummy", Path.Combine(root, "dummy"), "--out", work];
            Assert.Equal(0, Program.Main(["lift", .. args]));
            string source = Directory.GetFiles(Path.Combine(work, "src"), "*.cs", SearchOption.AllDirectories).Single();
            File.WriteAllText(source, File.ReadAllText(source).Replace("return 1d;", "return 2d;"));
            Assert.Equal(2, Program.Main(["verify", .. args]));
            var original = Reports.Load<Report>(report);
            Assert.DoesNotContain("scopeTrim", File.ReadAllText(report));
            File.WriteAllText(path, $$"""{"schemaVersion":1,"trims":[{{selector}}]}""");
            Assert.Equal(0, Program.Main(["verify", .. args, "--scope-trims", path]));
            var trimmed = Reports.Load<Report>(report);
            Assert.Equal(original.PolicyHash, trimmed.PolicyHash);
            Assert.Equal(Reports.Hash(File.ReadAllBytes(path)), trimmed.ScopeTrimsSha256);
            Assert.Equal(1, trimmed.Coverage!["scope_trimmed"]);
            var item = Assert.Single(trimmed.Items);
            Assert.Empty(item.Findings);
            Assert.Equal(Assert.Single(original.Items).Findings, item.ScopeTrimmed!.Findings);
            Assert.Equal(0, trimmed.Passed);
            Assert.False(Directory.Exists(Path.Combine(work, "verified")));
            Assert.Equal(2, Program.Main(["verify", .. args]));
            Assert.Equal(1, Program.Main(["verify", .. args, "--scope-trims", path, "--write-baseline", Path.Combine(root, "base.json")]));
            File.WriteAllText(path, """{"schemaVersion":1,"trims":[{"type":"Bad"}]}""");
            Assert.Equal(1, Program.Main(["verify", .. args, "--scope-trims", path]));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void TrimsNeverDischargeOpenObligations()
    {
        var rule = new ScopeTrim(NamespacePrefix: "Demo");
        Assert.True(rule.Matches("", "Sample.dll!Demo.Tools.Box"));
        Assert.False(rule.Matches("", "Sample.dll!Demonstration.Box"));
        Finding finding = new("FIELD_MISSING", "MEDIUM", null, "field", "absent", new string('a', 64), false);
        List<Review> items = [new(Small.Key, "parity", 0, null, [], [finding], ["Check the native extent."])];
        Reports.Triage(items, [], false, null, new("", "", ""), "", true, _ => true, new(null, "", new() { [Small.Key] = rule }));
        Assert.Equal("parity", items[0].Reason);
        Assert.Equal(finding, Assert.Single(items[0].ScopeTrimmed!.Findings));
    }

    internal static BinarySample MultiTypeSample()
    {
        var sample = new BinarySample();
        // Type 0: Demo.Alpha (method 0: Value() -> double 1.0, nested child index 2)
        // Type 1: Demo.Beta (method 1: Other() -> double 1.0)
        // Type 2: Demo.Alpha+Child (nested under Type 0, method 2: Step() -> double 1.0)
        byte[] typeRow = sample.Tables[19].ToArray();
        sample.Tables[19].AddRange(typeRow);
        sample.Tables[19].AddRange(typeRow);
        int nsDemo = sample.Name("Demo");

        // Type 0: Demo.Alpha (with Nested child index 2)
        sample.Tables[15].AddRange(BinarySample.Words(2));
        sample.Set(19, 0, sample.Name("Alpha"));
        sample.Set(19, 4, nsDemo);
        sample.Set(19, 8, 3);
        sample.Set(19, 12, -1);
        sample.Set(19, 16, 2);
        sample.Set(19, 28, 0x181); // public abstract sealed (static)
        sample.Set(19, 36, 0);
        sample.Set(19, 48, 0);
        sample.Tables[19][64] = 1;
        sample.Tables[19][72] = 1;
        sample.Set(19, 84, 0x02000001);

        // Type 1: Demo.Beta
        sample.Set(19, 88 + 0, sample.Name("Beta"));
        sample.Set(19, 88 + 4, nsDemo);
        sample.Set(19, 88 + 8, 4);
        sample.Set(19, 88 + 12, -1);
        sample.Set(19, 88 + 16, 2);
        sample.Set(19, 88 + 28, 0x181);
        sample.Set(19, 88 + 36, 1);
        sample.Tables[19][88 + 64] = 1;
        sample.Set(19, 88 + 84, 0x02000002);

        // Type 2: Demo.Alpha+Child (Declaring = descriptor 3 = Demo.Alpha)
        sample.Set(19, 176 + 0, sample.Name("Child"));
        sample.Set(19, 176 + 4, 0);
        sample.Set(19, 176 + 8, 5);
        sample.Set(19, 176 + 12, 3); // declaring type descriptor 3
        sample.Set(19, 176 + 16, 2);
        sample.Set(19, 176 + 28, 0x182); // nested public abstract sealed
        sample.Set(19, 176 + 36, 2);
        sample.Tables[19][176 + 64] = 1;
        sample.Set(19, 176 + 84, 0x02000003);

        // Update image & metadata registration for 3 types
        sample.Set(20, 12, 3);
        sample.Word(208, 3);
        sample.Word(224, 3);
        sample.Pointer(216, 920);
        sample.Word(920, 0); sample.Word(928, 0); sample.Word(936, 0);
        sample.Pointer(232, 952);
        sample.Pointer(952, 984);
        sample.Pointer(960, 984);
        sample.Pointer(968, 984);
        sample.Data(984, 16, 0, 0, 0);

        sample.Word(176, 6);
        sample.Pointer(184, 800);
        sample.Pointer(800, 264);
        sample.Pointer(808, 368);
        sample.Pointer(816, 384);
        sample.Pointer(824, 860);
        sample.Pointer(832, 876);
        sample.Pointer(840, 892);
        sample.Data(860, 0, 0, 0x12 << 16);
        sample.Data(876, 1, 0, 0x12 << 16);
        sample.Data(892, 2, 0, 0x12 << 16);

        byte[] methodRow = sample.Tables[5].ToArray();
        sample.Tables[5].AddRange(methodRow);
        sample.Tables[5].AddRange(methodRow);
        string[] names = ["Value", "Other", "Step"];
        for (int m = 0; m < 3; m++)
        {
            int off = m * 32;
            sample.Set(5, off + 0, sample.Name(names[m]));
            sample.Set(5, off + 4, m);
            sample.Set(5, off + 8, 0); // Double
            sample.Set(5, off + 20, 0x06000001 + m);
        }

        sample.Word(48, 3);
        sample.Pointer(56, 640);
        sample.Word(640, BinarySample.Base + 0x1000);
        sample.Word(648, BinarySample.Base + 0x1000);
        sample.Word(656, BinarySample.Base + 0x1000);
        return sample;
    }

    [Fact]
    public void ScalarSourceRejectsLinkedRootBeforeReadingOrWriting()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string root = dir.FullName;
            Small.Create(root);
            string work = Path.Combine(root, "work");
            string[] args = ["--binary", Path.Combine(root, "small.dll"), "--metadata", Path.Combine(root, "global-metadata.dat"),
                "--dummy", Path.Combine(root, "dummy"), "--reference", Path.Combine(root, "refs"), "--out", work];
            Assert.Equal(0, Program.Main(["scaffold", .. args]));
            string src = Path.Combine(work, "src"), target = Path.Combine(root, "target");
            Directory.Move(src, target);
            string file = Directory.GetFiles(target, "*.cs", SearchOption.AllDirectories).Single();
            byte[] before = File.ReadAllBytes(file);
            Directory.CreateSymbolicLink(src, target);
            Assert.Equal(1, Program.Main(["lift", "--tier", "0", "--fill-stubs", .. args]));
            Assert.Equal(1, Program.Main(["verify", "--type", "DoubleConstReturnSample", .. args]));
            Assert.Equal(before, File.ReadAllBytes(file));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ScopedProofKeepsOtherDeclarationsInMixedPartialFiles()
    {
        var (sample, _) = RepairFixture.Create(31, 36);
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference"), "--out", work];
            Assert.Equal(2, Program.Main(["lift", .. args]));
            string dir = Path.Combine(work, "src", "Sample.dll");
            string primary = Directory.GetFiles(dir, "*.cs").Single();
            const string type = "DoubleConstReturnSample";
            File.WriteAllText(primary, File.ReadAllText(primary).Replace("static class", "static partial class"));
            string mixed = Path.Combine(dir, "Mixed.cs");
            File.WriteAllText(mixed, """
                public static partial class DoubleConstReturnSample { public const int Extra = 1; }
                namespace Other { public class DoubleConstReturnSample { public const int Value = 2; } }
                """);
            string dependency = Path.Combine(dir, "Consumer.cs");
            File.WriteAllText(dependency, "class Consumer { int n = Other.DoubleConstReturnSample.Value; }");
            Report Verify()
            {
                Assert.Equal(2, Program.Main(["verify", "--type", type, .. args]));
                return Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            }
            var scoped = Verify();
            Assert.DoesNotContain(scoped.Items, i => i.Reason == "compile");
            Assert.True(scoped.Passed >= 30);
            File.WriteAllText(dependency, "class Consumer { int n = DoubleConstReturnSample.Extra; }");
            Assert.Contains(Verify().Items, i => i.Reason == "compile" && i.Diagnostics.Any(d => d.Contains("Expression proof:")));
            return 0;
        });
    }

    [Fact]
    public void ScopedVerifyChecksSelectedTypesAndNestedChildrenWithoutPublishingVerified()
    {
        var sample = MultiTypeSample();
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            Small.Create(root);
            string refs = Path.Combine(root, "refs"), dummy = Path.Combine(root, "dummy"), work = Path.Combine(root, "work");
            const string source = """
                namespace Demo
                {
                    public static class Alpha
                    {
                        public static double Value() => 1;
                        public static class Child
                        {
                            public static double Step() => 1;
                        }
                    }
                    public static class Beta
                    {
                        public static double Other() => 1;
                    }
                }
                """;
            var tree = CSharpSyntaxTree.ParseText(source);
            var reference = MetadataReference.CreateFromFile(Path.Combine(refs, "System.Runtime.dll"));
            using (var dll = File.Create(Path.Combine(dummy, "Sample.dll")))
                Assert.True(CSharpCompilation.Create("Sample", [tree], [reference], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true, optimizationLevel: OptimizationLevel.Release)).Emit(dll).Success);

            string[] common = ["--binary", binary, "--metadata", metadata, "--reference", refs, "--dummy", dummy, "--out", work];
            Assert.Equal(0, Program.Main(["lift", .. common]));

            // Introduce a deliberate bug in Demo.Beta only; scoped verify on Demo.Alpha must pass with 2 checked methods (Alpha + Alpha+Child) and NOT publish verified/.
            string betaFile = Path.Combine(work, "src", "Sample.dll", "Beta.cs");
            File.WriteAllText(betaFile, File.ReadAllText(betaFile).Replace("return 1d;", "return 2d;", StringComparison.Ordinal));

            Assert.Equal(0, Program.Main(["verify", .. common, "--type", "Demo.Alpha"]));
            var alphaReport = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            Assert.Equal("types:Demo.Alpha", alphaReport.Scope);
            Assert.Equal(2, alphaReport.Checked);
            Assert.Equal(2, alphaReport.Passed);
            Assert.Empty(alphaReport.Items);
            Assert.False(Directory.Exists(Path.Combine(work, "verified")));

            // Scoped verify on Demo.Beta via --type-prefix catches the Beta mismatch and round-trips prior scoped report cleanly.
            Assert.Equal(2, Program.Main(["verify", .. common, "--type-prefix", "Demo.Be"]));
            var betaReport = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            Assert.Equal("type-prefixes:Demo.Be", betaReport.Scope);
            Assert.Equal(1, betaReport.Checked);
            Assert.Equal(0, betaReport.Passed);
            var betaItem = Assert.Single(betaReport.Items);
            Assert.Equal("Sample.dll!0x06000002", betaItem.Method);
            Assert.Contains(betaItem.Findings, f => f.Code == "CONST_FLOAT_RETURN_MISMATCH");
            Assert.False(Directory.Exists(Path.Combine(work, "verified")));

            string trims = Path.Combine(root, "trims.json");
            File.WriteAllText(trims, """{"schemaVersion":1,"trims":[{"namespacePrefix":"Demo"}]}""");
            Assert.Equal(0, Program.Main(["verify", .. common, "--scope-trims", trims]));
            var trimmed = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            Assert.Equal("Demo", Assert.Single(trimmed.Items).ScopeTrimmed!.Rule.NamespacePrefix);
            Assert.False(Directory.Exists(Path.Combine(work, "verified")));

            // Reject unknown --type, unmatched --type-prefix, conflicting --method, and --write-baseline with exit code 1.
            Assert.Equal(1, Program.Main(["verify", .. common, "--type", "Demo.Missing"]));
            Assert.Equal(1, Program.Main(["verify", .. common, "--type-prefix", "NoSuch."]));
            Assert.Equal(1, Program.Main(["verify", .. common, "--type", "Demo.Alpha", "--method", Small.Key]));
            Assert.Equal(1, Program.Main(["verify", .. common, "--type", "Demo.Alpha", "--write-baseline", Path.Combine(root, "b.json")]));

            // Fix Beta and run full verify: round-trips prior scoped report and publishes DIR/verified.
            File.WriteAllText(betaFile, File.ReadAllText(betaFile).Replace("return 2d;", "return 1d;", StringComparison.Ordinal));
            Assert.Equal(0, Program.Main(["verify", .. common]));
            var fullReport = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            Assert.Equal("all", fullReport.Scope);
            Assert.Equal(3, fullReport.Checked);
            Assert.Equal(3, fullReport.Passed);
            Assert.True(Directory.Exists(Path.Combine(work, "verified")));
            return 0;
        });
    }
}

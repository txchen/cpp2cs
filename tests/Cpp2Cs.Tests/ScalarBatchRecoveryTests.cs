using Xunit;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public class ScalarBatchRecoveryTests
{
    [Fact]
    public void ExpressionMatchCannotDischargeAnUnresolvedCall()
    {
        MethodContract contract = new("key", "signature", 1, new("Sample", "Sample", 1, 0, null))
        {
            CompleteExtent = true, Unknowns = [new(2, "unresolved call")]
        };
        var pending = OpenEvidence.For(contract, table: false, provenBody: true).ToArray();
        var review = BodyParity.RequireEvidence(null, contract.Key, null, pending, []);
        Assert.Equal("unresolved call", Assert.Single(review!.Unresolved));
    }

    [Theory]
    [InlineData("lift")]
    [InlineData("apply")]
    public void MergePreservesAnnotationsAboveMethods(string verb)
    {
        Sample(true).Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            string work = Path.Combine(root, "work");
            string[] args = [.. Inputs(binary, metadata), "--out", work];
            Assert.Equal(0, Program.Main(["scaffold", .. args]));
            string path = Directory.GetFiles(Path.Combine(work, "src"), "*.cs", SearchOption.AllDirectories).Single();
            string source = File.ReadAllText(path);
            const string notes = "// cpp2cs-method: Read | method=hand-slice | evidence=native\n    // mod: port - test\n    // fallback: test\n    // unverified: check return\n    ";
            File.WriteAllText(path, source.Insert(source.IndexOf("public static double", StringComparison.Ordinal), notes));
            string candidate = Path.Combine(root, "candidate.cs");
            File.WriteAllText(candidate, "{ return 1d; }");
            string[] options = verb == "apply" ? ["--candidate", candidate] : [];
            Assert.Equal(0, Program.Main([verb, .. args, "--method", Small.Key, .. options]));
            string result = File.ReadAllText(path);
            Assert.Contains(notes + "public static double", result);
            Assert.Contains("return 1d;", result);
            return 0;
        });
    }

    static BinarySample Sample(bool batch)
    {
        var sample = new BinarySample();
        // An internal type selects batch recovery without changing the getter.
        if (batch) sample.Set(19, 28, 0x180);
        return sample;
    }

    static string[] Inputs(string binary, string metadata) =>
        ["--binary", binary, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference")];

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 2)]
    public void FillStubsWithAnEditedScaffold(bool batch, int exitCode)
    {
        Sample(batch).Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            string[] args = [.. Inputs(binary, metadata), "--out", work];
            Assert.Equal(0, Program.Main(["scaffold", .. args]));
            string source = Directory.GetFiles(Path.Combine(work, "src"), "*.cs", SearchOption.AllDirectories).Single();
            Assert.Equal($"// cpp2cs: Sample.dll!0x02000001 | method=scaffold | tool={SourceHeader.ToolVersion}", File.ReadLines(source).First());
            const string notes = "// cpp2cs-method: Read | method=hand-slice | evidence=slice | ref=read\n// mod: port - test\n// fallback: test\n// unverified: check return\n";
            string edited = "// Keep this note.\n" + File.ReadAllText(source).Replace("throw new", notes + "throw new");
            File.WriteAllText(source, edited);

            Assert.Equal(0, Program.Main(["scaffold", .. args]));
            Assert.Equal(edited, File.ReadAllText(source));
            Assert.Equal(exitCode, Program.Main(["lift", "--fill-stubs", .. args]));
            string actual = File.ReadAllText(source);
            Assert.Contains(notes, actual);
            Assert.Contains("// Keep this note.", actual);
            Assert.Single(File.ReadLines(source), line => line.StartsWith("// cpp2cs:", StringComparison.Ordinal));
            Assert.Contains("return 1d;", actual);
            return 0;
        });
    }

    [Theory]
    [InlineData(false, 0, "scaffold", "lift-t1")]
    [InlineData(true, 2, "scaffold", "lift-t1")]
    [InlineData(true, 2, "hand-slice", "hand-slice")]
    public void KeepOneHeaderAndExtraFieldsWhenFillingStubs(bool batch, int exitCode, string before, string after)
    {
        Sample(batch).Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            string[] args = [.. Inputs(binary, metadata), "--out", work];
            Assert.Equal(0, Program.Main(["scaffold", .. args]));
            string source = Directory.GetFiles(Path.Combine(work, "src"), "*.cs", SearchOption.AllDirectories).Single();
            string Header(string method, string version) => $"// cpp2cs: Sample.dll!0x02000001 | method={method} | tool={version} | upstream=Example";
            string original = File.ReadAllText(source);
            File.WriteAllText(source, Header(before, "0.9.0") + original[original.IndexOf('\n')..]);
            Assert.Equal(exitCode, Program.Main(["lift", "--tier", "1", "--fill-stubs", "--stats", .. args]));
            Report Stats() => Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            Assert.Empty(Stats().LiftRejections!);
            string filled = File.ReadAllText(source);
            Assert.StartsWith(Header(after, before == "hand-slice" ? "0.9.0" : SourceHeader.ToolVersion) + "\n", filled);
            Assert.Single(File.ReadLines(source), line => line.StartsWith("// cpp2cs:", StringComparison.Ordinal));
            Assert.Contains("return 1d;", filled);
            Assert.Equal(exitCode, Program.Main(["lift", "--fill-stubs", "--stats", .. args]));
            Assert.Equal(1, Stats().LiftRejections!.Values.Sum());
            Assert.Equal(filled, File.ReadAllText(source));
            return 0;
        });
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 2)]
    public void FullAndScopedVerificationHaveDifferentPublicationRules(bool batch, int fullExit)
    {
        Sample(batch).Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            string[] args = [.. Inputs(binary, metadata), "--out", work];
            string verified = Path.Combine(work, "verified");
            Report ReadReport() => Reports.Load<Report>(Path.Combine(work, "needs-review.json"));

            Assert.Equal(fullExit, Program.Main(["lift", .. args]));
            string source = Directory.GetFiles(Path.Combine(work, "src"), "*.cs", SearchOption.AllDirectories).Single();
            Assert.Equal($"// cpp2cs: Sample.dll!0x02000001 | method=lift-t0 | tool={SourceHeader.ToolVersion}", File.ReadLines(source).First());
            Assert.False(Directory.Exists(verified));
            Assert.Equal(fullExit, Program.Main(["verify", .. args]));
            var full = ReadReport();
            Assert.Equal(("all", 1, 1), (full.Scope, full.Checked, full.Passed));
            Assert.Equal(1, full.Coverage!["proven"]);
            Assert.Equal(1, full.Coverage["direct_entry"]);
            Assert.Equal(1, full.RuleComparisons!["EXTRA_CRITICAL_CALL"]);
            Assert.Equal(Reports.Hash(File.ReadAllBytes(Path.Combine(work, "build", "Sample.dll"))), full.CandidateAssemblies!["Sample.dll"]);
            if (batch)
                Assert.Equal("Check the complete assembly declaration set before publication.", Assert.Single(Assert.Single(full.Items).Unresolved));
            else
                Assert.Empty(full.Items);
            Assert.Equal(fullExit == 0, Directory.Exists(verified));

            Assert.Equal(0, Program.Main(["verify", "--type", "DoubleConstReturnSample", .. args]));
            var scoped = ReadReport();
            Assert.Equal(("types:DoubleConstReturnSample", 1, 1), (scoped.Scope, scoped.Checked, scoped.Passed));
            Assert.Empty(scoped.Items);
            Assert.False(Directory.Exists(verified));
            return 0;
        });
    }

    [Theory]
    [InlineData(false, "0x00001000")]
    [InlineData(true, null)]
    public void ReturnMismatchKeepsItsFingerprintAcrossRecoveryPaths(bool batch, string? site)
    {
        Sample(batch).Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            string work = Path.Combine(root, "work"), baseline = Path.Combine(root, "baseline.json");
            string[] args = [.. Inputs(binary, metadata), "--out", work];
            Assert.Equal(batch ? 2 : 0, Program.Main(["lift", .. args]));
            string source = Directory.GetFiles(Path.Combine(work, "src"), "*.cs", SearchOption.AllDirectories).Single();
            File.WriteAllText(source, File.ReadAllText(source).Replace("return 1d;", "return 0d;"));

            Assert.Equal(2, Program.Main(["verify", "--write-baseline", baseline, .. args]));
            Assert.Equal(2, Program.Main(["verify", "--baseline", baseline, .. args]));
            var report = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            var review = Assert.Single(report.Items);
            Assert.Equal(Small.Key, review.Method);
            var finding = Assert.Single(review.Findings);
            Assert.Equal("CONST_FLOAT_RETURN_MISMATCH", finding.Code);
            Assert.Equal(site, finding.Site);
            Assert.Equal("96e4ca944a83afdf81be6b0ec5d46e116cff8fdd37bbf695fb796e80a0f1dd8a", finding.Fingerprint);
            Assert.True(finding.Baselined);
            Assert.False(Directory.Exists(Path.Combine(work, "verified")));
            return 0;
        });
    }

    [Fact]
    public void ScalarLiftPrintsThePeBannerEvenForElf()
    {
        var sample = new BinarySample();
        sample.Image = ElfAndEhTests.BuildElfSample(zeroLsda: true, sample: sample).Elf;
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            var previous = Console.Out;
            using var output = new StringWriter();
            try
            {
                Console.SetOut(output);
                Assert.Equal(0, Program.Main(["inspect", .. Inputs(binary, metadata)]));
                Assert.StartsWith("ELF64 AMD64 SysV v27;", output.ToString());
                output.GetStringBuilder().Clear();
                Assert.Equal(0, Program.Main(["lift", .. Inputs(binary, metadata), "--out", work]));
                Assert.StartsWith($"PE32+ AMD64 v27 {Small.Key} RVA 0x00001000 registration unique; aliases 1", output.ToString());
            }
            finally { Console.SetOut(previous); }
            return 0;
        });
    }
}

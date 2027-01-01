using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Theory]
    [InlineData("Sample : A", "Sample : B", true)]
    [InlineData("n = 1", "n = 2", false)]
    [InlineData("ref int", "out int", false)]
    public void DeclarationChangesInvalidateDecisions(string before, string after, bool type)
    {
        const string source = "class A {} class B {} class Sample : A { static void Test(ref int x, int n = 1) => x = n; }";
        string Hash(string text)
        {
            using var pe = Compile(text);
            int token = Token(pe, "Test");
            if (!type) return CandidateIlHash.Compute(pe, token);
            var reader = pe.GetMetadataReader();
            var owner = reader.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.Handle(token)).GetDeclaringType();
            return CandidateIlHash.Type(reader, MetadataTokens.GetToken(owner));
        }
        var entry = LedgerTests.Entry with { CandidateIlHash = Hash(source) };
        var audit = new LedgerAudit(new(1, [entry]), ".", false);
        audit.Subject(Small.Key, entry.Method, Hash(source.Replace(before, after)));
        Finding finding = new(entry.Rule, entry.Severity, null, "field", "absent", entry.Fingerprint, false);
        var report = audit.Reconcile([new Review(Small.Key, "parity", 0, null, [], [finding], [])]);
        Assert.Equal("STALE", Assert.Single(report.Findings).LedgerStatus);
    }

    [Fact]
    public void IlHashIncludesLocalsAndReferencedSignatures()
    {
        const string source = """
            class Sample {
                static int Read(int n) => n;
                static void Test() { int x = 0; Read(x); }
            }
            """;
        string Hash(string text)
        {
            using var pe = Compile(text);
            return CandidateIlHash.Compute(pe, Token(pe, "Test"));
        }
        var original = Hash(source);
        Assert.NotEqual(original, Hash(source.Replace("int Read(int n) => n", "uint Read(int n) => (uint)n")));
        const string local = "class Sample { static void Test() { int x; Touch(out x); } static void Touch(out int x) { x = 0; } }";
        Assert.NotEqual(Hash(local), Hash(local.Replace("int x", "uint x")));
    }

    [Fact]
    public void IlHashResolvesRowsAndRetainsOperandsAndSignatures()
    {
        const string source = """
            class Example {
                static int field;
                static int First<T>(string s) => s.Length;
                static int Other<T>(string s) => s.Length;
                public static int Test(int n) {
                    try { return n > 3 ? First<int>("alpha") : field; }
                    catch (System.ArgumentException) { return -1; }
                }
            }
            """;
        (int Token, string Hash) Read(string text)
        {
            using var pe = Compile(text);
            int token = Token(pe, "Test");
            return (token, CandidateIlHash.Compute(pe, token));
        }
        var original = Read(source);
        Assert.Equal(original, Read(source));
        var shifted = Read("class Before { static string x; static int Extra() => System.Math.Abs(x == \"new\" ? 2 : 3); }" + source);
        Assert.NotEqual(original.Token, shifted.Token);
        Assert.Equal(original.Hash, shifted.Hash);
        foreach (var (from, to) in new[] { ("3", "4"), ("n >", "n <"), ("First<int>", "Other<int>"), ("First<int>", "First<uint>"),
            ("alpha", "bravo"), ("ArgumentException", "Exception"), ("int n", "uint n"), ("int Test", "long Test") })
            Assert.NotEqual(original.Hash, Read(source.Replace(from, to)).Hash);
    }
}

public class LedgerTests
{
    internal static readonly LedgerEntry Entry = new("0x06000001", "Sample.dll!Sample::Read()", "HIGH", "FIELD_MISSING",
        new string('a', 64), new string('b', 64), "detector-edge", "The field is inlined.");

    [Fact]
    public void UnqualifiedGenericMethodExpiresWhenScanned()
    {
        var audit = new LedgerAudit(new(1, [Entry with { Method = "Sample::Read(!0,!!0)" }]), ".", true);
        audit.Scanned(Small.Key, "Sample", "Read");
        Assert.Equal("EXPIRED", Assert.Single(audit.Reconcile([]).Findings).LedgerStatus);
    }

    [Fact]
    public void LinkedOutputsCannotReplaceTheLedger()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string root = dir.FullName, work = Path.Combine(root, "work"), alias = Path.Combine(root, "alias");
            Small.Create(root);
            string[] args = ["--binary", Path.Combine(root, "small.dll"), "--metadata", Path.Combine(root, "global-metadata.dat"),
                "--dummy", Path.Combine(root, "dummy"), "--reference", Path.Combine(root, "refs"), "--out", work];
            Assert.Equal(0, Program.Main(["lift", .. args]));
            Directory.CreateSymbolicLink(alias, work);
            string ledger = Path.Combine(work, "reviews.json");
            Reports.Save(ledger, new Ledger(1, []));
            Assert.Equal(1, Program.Main(["verify", .. args, "--ledger", ledger, "--write-baseline", Path.Combine(alias, "reviews.json")]));
            File.CreateSymbolicLink(Path.Combine(work, LedgerReport.FileName), Path.Combine(alias, "reviews.json"));
            Assert.Equal(1, Program.Main(["verify", .. args, "--ledger", ledger]));
            Assert.Equal(1, Program.Main(["check-method", .. args, "--in", Path.Combine(work, "src"), "--method", Small.Key, "--ledger", ledger]));
            Assert.Empty(Ledger.Load(ledger).Entries);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void EachFingerprintNeedsItsOwnDecision()
    {
        var audit = new LedgerAudit(new(1, [Entry]), ".", false);
        audit.Subject(Small.Key, Entry.Method, Entry.CandidateIlHash);
        Finding first = new(Entry.Rule, Entry.Severity, null, "field", "absent", Entry.Fingerprint, false);
        var second = first with { Fingerprint = new string('c', 64) };
        var report = audit.Reconcile([new Review(Small.Key, "parity", 0, null, [], [first, second], [])]);
        Assert.Equal(1, report.Counts["DETECTOR_EDGE"]);
        Assert.Equal(1, report.Counts["UNREVIEWED"]);
        Assert.Equal(2, report.ExitCode(false));
    }

    [Fact]
    public void ValidateRejectsMalformedAndUnsortedLedgers()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "reviews.json");
            int Validate() => Program.Main(["ledger", "validate", "--ledger", path]);
            foreach (var invalid in new LedgerEntry[][] { [Entry, Entry], [Entry with { Status = "approved" }],
                [Entry with { Reason = "  " }], [Entry with { CandidateIlHash = "0" }], [Entry with { Token = "0x0600000a" }],
                [Entry with { Token = "0x06000002" }, Entry], [Entry with { Fingerprint = new string('c', 64) }, Entry] })
            {
                Reports.Save(path, new Ledger(1, invalid));
                Assert.Equal(1, Validate());
            }
            foreach (string json in new[] { "{", "{}", "{\"version\":2,\"entries\":[]}", "{\"version\":1,\"entries\":[],\"entries\":[]}" })
            {
                File.WriteAllText(path, json);
                Assert.Equal(1, Validate());
                Assert.Equal(1, Program.Main(["verify", "--ledger", path, "--out", dir.FullName]));
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ChangingIlWithTheSameMissingLiteralRequiresReviewAgain()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string root = dir.FullName, work = Path.Combine(root, "work"), ledger = Path.Combine(root, "ledger.json");
            Small.Create(root);
            string binary = Path.Combine(root, "small.dll");
            var bytes = Small.Binary();
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(1024), 1.25);
            File.WriteAllBytes(binary, bytes);
            string[] args = ["--binary", binary, "--metadata", Path.Combine(root, "global-metadata.dat"), "--dummy", Path.Combine(root, "dummy"),
                "--reference", Path.Combine(root, "refs"), "--out", work];
            Assert.Equal(0, Program.Main(["lift", .. args]));
            string file = Directory.GetFiles(Path.Combine(work, "src"), "*.cs", SearchOption.AllDirectories).Single();
            string source = "public static class DoubleConstReturnSample { public static double Shift; public static double Read() => Shift + 2d; }";
            File.WriteAllText(file, source);
            string review = Path.Combine(work, "needs-review.json");
            int Verify() => Program.Main(["verify", .. args, "--ledger", ledger]);
            Finding Live() => Assert.Single(Assert.Single(Reports.Load<Report>(review).Items).Findings);
            Reports.Save(ledger, new Ledger(1, []));
            Assert.Equal(2, Verify());
            var finding = Live();
            Assert.Equal("UNREVIEWED", finding.LedgerStatus);
            string[] record = ["ledger", "record", "--ledger", ledger, "--from", work, "--token", "0x06000001", "--fingerprint", finding.Fingerprint];
            foreach (string path in new[] { root, ledger + Path.DirectorySeparatorChar, Path.Combine(work, "accepted-bodies.json"), Path.Combine(work, LedgerReport.FileName) })
                Assert.Equal(1, Program.Main(["ledger", "record", "--ledger", path, .. record[4..], "--status", "detector-edge", "--reason", "Invalid destination."]));
            Assert.Equal(1, Program.Main([.. record, "--status", "intentional-port", "--reason", " "]));
            Assert.Equal(0, Program.Main([.. record, "--status", "intentional-port", "--reason", "Use a runtime offset.", "--category", "offset"]));
            Assert.Equal(0, Verify());
            Assert.Equal("INTENTIONAL_PORT", Live().LedgerStatus);
            Assert.False(Directory.Exists(Path.Combine(work, "verified")));
            File.WriteAllText(file, source.Replace("2d", "3d"));
            Assert.Equal(2, Verify());
            var changed = Live();
            Assert.Equal(finding.Fingerprint, changed.Fingerprint);
            Assert.NotEqual(finding.CandidateIlHash, changed.CandidateIlHash);
            Assert.Equal("STALE", changed.LedgerStatus);
            Assert.Equal(1, Reports.Load<LedgerReport>(Path.Combine(work, LedgerReport.FileName)).Counts["STALE"]);
            Assert.Equal(2, Program.Main(["verify", .. args]));
            Assert.DoesNotContain("ledgerStatus", File.ReadAllText(review));
            Assert.DoesNotContain("candidateIlHash", File.ReadAllText(review));
            Assert.Equal(1, Program.Main([.. record, "--status", "detector-edge", "--reason", "Old report."]));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void BatchRecordAndPruneRespectTheSelectedTypes()
    {
        ScopedVerifyTests.MultiTypeSample().Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!, work = Path.Combine(root, "work"), ledger = Path.Combine(root, "reviews.json");
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference"), "--out", work];
            Assert.Equal(0, Program.Main(["scaffold", .. args]));
            string folder = Path.Combine(work, "src", "Sample.dll");
            foreach (string file in Directory.GetFiles(folder, "*.cs"))
                File.WriteAllText(file, File.ReadAllText(file).Replace("throw new global::System.NotImplementedException();", "return 2d;"));
            Reports.Save(ledger, new Ledger(1, []));
            int Verify(params string[] flags) => Program.Main(["verify", .. args, "--ledger", ledger, .. flags]);
            LedgerReport Report() => Reports.Load<LedgerReport>(Path.Combine(work, LedgerReport.FileName));
            Assert.Equal(2, Verify());
            var rows = Report().Findings;
            Assert.Equal(3, rows.Length);
            string tsv = Path.Combine(root, "reviews.tsv");
            string[] decisions = ["intentional-port", "verified-equivalent", "detector-edge"];
            string[] lines = [.. rows.Select((r, i) => $"{r.Token}\t{r.Fingerprint}\t{decisions[i]}\tChecked the value.\tconstant").Reverse()];
            int Record() => Program.Main(["ledger", "record", "--ledger", ledger, "--from", work, "--from-tsv", tsv]);
            foreach (string bad in new[] { lines[0], lines[1].Replace("verified-equivalent", "unknown"), lines[1].Replace("Checked the value.", " ") })
            {
                File.WriteAllLines(tsv, [lines[0], bad]);
                Assert.Equal(1, Record());
                Assert.Empty(Ledger.Load(ledger).Entries);
            }
            File.WriteAllLines(tsv, ["token\tfingerprint\tstatus\treason\tcategory", .. lines]);
            Assert.Equal(0, Record());
            Assert.Equal(0, Program.Main(["ledger", "validate", "--ledger", ledger]));
            Assert.Equal(0, Verify());
            var counts = Report().Counts;
            foreach (string status in new[] { "INTENTIONAL_PORT", "VERIFIED_EQUIVALENT", "DETECTOR_EDGE" }) Assert.Equal(1, counts[status]);
            Assert.Equal(0, counts["UNREVIEWED"] + counts["STALE"]);
            string trims = Path.Combine(root, "trims.json");
            File.WriteAllText(trims, """{"schemaVersion":1,"trims":[{"namespacePrefix":"Demo"}]}""");
            Assert.Equal(0, Verify("--scope-trims", trims, "--fail-on-expired"));
            Assert.Equal(3, Report().Counts["OUT_OF_SCOPE"]);
            string beta = Path.Combine(folder, "Beta.cs");
            File.WriteAllText(beta, File.ReadAllText(beta).Replace("return 2d;", "return 1d;"));
            Assert.Equal(0, Verify("--type", "Demo.Beta"));
            Assert.Equal(2, Verify("--type", "Demo.Beta", "--fail-on-expired"));
            Assert.Equal(1, Report().Counts["EXPIRED"]);
            Assert.Equal(2, Report().Counts["OUT_OF_SCOPE"]);
            Assert.Equal(0, Program.Main(["ledger", "prune", "--ledger", ledger, "--from", work]));
            Assert.Equal(new[] { "0x06000001", "0x06000003" }, Ledger.Load(ledger).Entries.Select(e => e.Token));
            return 0;
        });
    }
}

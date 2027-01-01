using System.Text.Json;
using Xunit;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public class CheckSessionTests
{
    const string FileKey = "Sample.dll/DoubleConstReturnSample.cs";
    const string Check = """{"op":"check","method":"Sample.dll!0x06000001"}""";

    sealed class Requests(IEnumerator<string> lines) : TextReader
    {
        public override string? ReadLine() => lines.MoveNext() ? lines.Current : null;
    }

    static JsonElement[] Run(string[] args, IEnumerable<string> lines, int exit = 0)
    {
        var input = Console.In;
        var output = Console.Out;
        using var requests = lines.GetEnumerator();
        using var writer = new StringWriter();
        try
        {
            Console.SetIn(new Requests(requests));
            Console.SetOut(writer);
            Assert.Equal(exit, Program.Main(["check-method", .. args]));
        }
        finally { Console.SetIn(input); Console.SetOut(output); }
        return writer.ToString().TrimEnd().Split('\n').Select(line => JsonElement.Parse(line)).ToArray();
    }

    static string Edit(string source) => JsonSerializer.Serialize(new { op = "check", method = Small.Key, files = new Dictionary<string, string> { [FileKey] = source } });

    [Fact]
    public void LedgerGatesOnlyThePreviewAndResetsScopeBetweenRequests()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string root = dir.FullName, work = Path.Combine(root, "work"), src = Path.Combine(work, "src");
            Small.Create(root);
            string[] args = ["--binary", Path.Combine(root, "small.dll"), "--metadata", Path.Combine(root, "global-metadata.dat"),
                "--dummy", Path.Combine(root, "dummy"), "--reference", Path.Combine(root, "refs")];
            Assert.Equal(0, Program.Main(["lift", .. args, "--out", work]));
            string file = Path.Combine(src, FileKey), original = File.ReadAllText(file);
            File.WriteAllText(file, original.Replace("return 1d;", "return 2d;"));
            string ledger = Path.Combine(root, "reviews.json");
            string[] preview = [.. args, "--in", src, "--method", Small.Key];
            var prior = Assert.Single(Run(preview, [], 2));
            Assert.False(prior.TryGetProperty("ledger", out _));
            Reports.Save(ledger, new Ledger(1, []));
            Assert.Equal(2, Program.Main(["verify", .. args, "--out", work, "--ledger", ledger]));
            var finding = Assert.Single(Reports.Load<LedgerReport>(Path.Combine(work, LedgerReport.FileName)).Findings);
            Assert.Equal(0, Program.Main(["ledger", "record", "--from", work, "--ledger", ledger, "--token", finding.Token,
                "--fingerprint", finding.Fingerprint, "--status", "verified-equivalent", "--reason", "Reviewed fixed test value."]));
            string[] options = ["--ledger", ledger, "--out", root];
            var fresh = Assert.Single(Run([.. preview, .. options], []));
            Assert.False(fresh.GetProperty("verified").GetBoolean());
            Assert.False(fresh.GetProperty("parityClean").GetBoolean());
            Assert.Equal("VERIFIED_EQUIVALENT", fresh.GetProperty("findings")[0].GetProperty("ledgerStatus").GetString());
            Assert.Equal(finding.CandidateIlHash, fresh.GetProperty("findings")[0].GetProperty("candidateIlHash").GetString());
            var replies = Run([.. args, "--in", src, "--stdio", .. options],
                [Check, Edit(original.Replace("return 1d;", "return 3d;")), Edit(original), Edit("#error invalid"), Check], 2);
            int Count(int n, string bucket) => replies[n].GetProperty("ledger").GetProperty("counts").GetProperty(bucket).GetInt32();
            Assert.Equal(1, Count(1, "UNREVIEWED"));
            Assert.Equal(1, Count(2, "EXPIRED"));
            Assert.Equal(1, Count(3, "OUT_OF_SCOPE"));
            Assert.Equal(1, Count(4, "VERIFIED_EQUIVALENT"));
            Assert.Equal(1, Reports.Load<LedgerReport>(Path.Combine(root, LedgerReport.FileName)).Counts["VERIFIED_EQUIVALENT"]);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void SessionKeepsSourceAndNativeInputsFixedUntilExplicitReload()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string root = dir.FullName, work = Path.Combine(root, "work"), src = Path.Combine(work, "src");
            Small.Create(root);
            string binary = Path.Combine(root, "small.dll");
            string[] args = ["--binary", binary, "--metadata", Path.Combine(root, "global-metadata.dat"), "--dummy", Path.Combine(root, "dummy"), "--reference", Path.Combine(root, "refs")];
            Assert.Equal(0, Program.Main(["lift", .. args, "--out", work]));
            Assert.Equal(0, Program.Main(["verify", .. args, "--out", work]));
            string report = Path.Combine(work, "needs-review.json");
            var originalReport = File.ReadAllBytes(report);
            string file = Path.Combine(src, FileKey);
            string original = File.ReadAllText(file), changed = original.Replace("return 1d;", "return 2d;");
            IEnumerable<string> Lines()
            {
                yield return Check;
                File.WriteAllBytes(binary, [0]);
                File.Delete(Path.Combine(root, "refs", "System.Runtime.dll"));
                yield return Edit(original.Replace("return 1d;", "return missing;"));
                yield return Edit(changed);
                yield return Edit(original.Replace("return 1d;", "throw new System.NotImplementedException();"));
                File.WriteAllText(file, changed);
                yield return Check;
                yield return """{"op":"check","method":"Sample.dll!0x06000001","paths":["Sample.dll/DoubleConstReturnSample.cs"]}""";
                yield return Check;
                yield return """{"op":"reload","paths":["Sample.dll/DoubleConstReturnSample.cs"]}""";
                yield return Check;
                yield return """{"op":"slice","id":42,"method":"Sample.dll!0x06000001"}""";
                File.WriteAllText(file, original);
                yield return """{"op":"reload"}""";
                yield return Check;
                yield return """{"op":"quit"}""";
                throw new InvalidOperationException("Read after quit.");
            }
            var replies = Run([.. args, "--in", src, "--stdio", "--timings"], Lines());
            Assert.Equal(13, replies.Length);
            Assert.All(replies, r => Assert.True(r.GetProperty("ok").GetBoolean(), r.ToString()));
            Assert.True(replies[0].GetProperty("verified").GetBoolean());
            Assert.False(replies[1].GetProperty("compiled").GetBoolean());
            Assert.Contains("CS0103", replies[1].GetProperty("diagnostics").ToString());
            Assert.False(replies[2].GetProperty("parityClean").GetBoolean());
            Assert.Equal("CONST_FLOAT_RETURN_MISMATCH", replies[2].GetProperty("findings")[0].GetProperty("code").GetString());
            Assert.True(replies[3].GetProperty("compiled").GetBoolean());
            Assert.True(replies[3].GetProperty("parityClean").GetBoolean());
            Assert.False(replies[3].GetProperty("verified").GetBoolean());
            Assert.NotEmpty(replies[3].GetProperty("obligations").EnumerateArray());
            foreach (int index in new[] { 4, 6, 11 }) Assert.True(replies[index].GetProperty("verified").GetBoolean());
            foreach (int index in new[] { 5, 8 }) Assert.False(replies[index].GetProperty("parityClean").GetBoolean());
            Assert.NotEqual(replies[0].GetProperty("snapshot").GetString(), replies[7].GetProperty("snapshot").GetString());
            Assert.Equal(42, replies[9].GetProperty("id").GetInt32());
            Assert.Contains("pseudo-C", replies[9].GetProperty("slice").GetString());
            Assert.Equal(originalReport, File.ReadAllBytes(report));
            Assert.True(File.Exists(Path.Combine(work, "verified", "Sample.dll")));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void CompileFailuresReportOpaqueHandlersBeforeAndAfterAWarmCheck()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string root = dir.FullName, work = Path.Combine(root, "work");
            DispatchWorkloadTests.Create(root);
            string[] args = ["--binary", Path.Combine(root, "dispatch.dll"), "--metadata", Path.Combine(root, "global-metadata.dat"),
                "--reference", Path.Combine(root, "refs"), "--dummy", Path.Combine(root, "dummy")];
            Assert.Equal(0, Program.Main(["scaffold", .. args, "--out", work]));
            const string check = """{"op":"check","method":"Dispatch.dll!0x06000002"}""";
            const string invalid = """{"op":"check","method":"Dispatch.dll!0x06000002","files":{"Dispatch.dll/Router.cs":"#error invalid"}}""";
            var replies = Run([.. args, "--in", Path.Combine(work, "src"), "--stdio"], [invalid, check, invalid]);
            Assert.Equal([false, true, false], replies.Select(r => r.GetProperty("compiled").GetBoolean()));
            Assert.All(replies, r => Assert.True(r.GetProperty("coverage")[0].GetProperty("opaque_or_incomplete").GetBoolean(), r.ToString()));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void BadRequestsAndSymlinksDoNotChangeTheBaseline()
    {
        var (sample, _) = RepairFixture.Create(31, 36);
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!, work = Path.Combine(root, "work"), src = Path.Combine(work, "src");
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference")];
            Assert.Equal(2, Program.Main(["lift", .. args, "--out", work]));
            IEnumerable<string> Lines()
            {
                yield return "{";
                yield return """{"op":"unknown","id":"x"}""";
                yield return """{"op":"check","method":"bad"}""";
                yield return """{"op":"check","methods":[],"id":2}""";
                yield return """{"op":"check","snapshot":"old","method":"Sample.dll!0x06000003"}""";
                yield return """{"op":"check","method":"Sample.dll!0x06000003","files":{"Sample.dll/../../Other.cs":""}}""";
                yield return """{"op":"reload","paths":["../Other.cs"]}""";
                string link = Path.Combine(src, "Sample.dll", "linked");
                Directory.CreateSymbolicLink(link, root);
                yield return """{"op":"check","method":"Sample.dll!0x06000003","files":{"Sample.dll/linked/Test.cs":""}}""";
                yield return """{"op":"reload"}""";
                Directory.Delete(link);
                yield return """{"op":"check","method":"Sample.dll!0x06000003","files":{"Sample.dll/Extra.cs":"#error invalid"}}""";
                yield return """{"op":"check","methods":["Sample.dll!0x06000003","Sample.dll!0x06000004"]}""";
            }
            var replies = Run([.. args, "--in", src, "--stdio"], Lines());
            Assert.Equal(11, replies.Length);
            Assert.All(replies.Take(9), r => Assert.False(r.GetProperty("ok").GetBoolean(), r.ToString()));
            Assert.Equal("x", replies[1].GetProperty("id").GetString());
            Assert.Contains("CS1029", replies[9].GetProperty("diagnostics").ToString());
            var pass = replies[10];
            Assert.True(pass.GetProperty("verified").GetBoolean(), pass.ToString());
            Assert.Equal(2, pass.GetProperty("coverage").GetArrayLength());
            Assert.All(pass.GetProperty("coverage").EnumerateArray(), c => Assert.True(c.GetProperty("paired").GetBoolean() && c.GetProperty("direct_entry").GetBoolean()));
            foreach (string stage in new[] { "compileMs", "parityMs", "totalMs" }) Assert.True(pass.GetProperty("timings").GetProperty(stage).GetDouble() >= 0);
            return 0;
        });
    }

    [Fact]
    public void ChecksBuildOnlyTheRequestedImagesAndTheirDependencies()
    {
        var sample = ImageScaffoldTests.DependencySample();
        sample.Set(21, 8, 0);
        sample.Set(21, 12, 1);
        sample.Tables[23].AddRange(BinarySample.Words(1));
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work"), src = Path.Combine(work, "src");
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference")];
            Assert.Equal(0, Program.Main(["lift", .. args, "--out", work]));
            File.WriteAllText(Path.Combine(src, "Dependent.dll", "Dependent.cs"), "#error invalid");
            var replies = Run([.. args, "--in", src, "--stdio"],
            [
                """{"op":"check","method":"Provider.dll!0x06000001"}""",
                """{"op":"check","method":"Dependent.dll!0x06000001","files":{"Dependent.dll/Dependent.cs":"public static class Dependent { public static double Read() => 1; }","Provider.dll/Provider.cs":"#error peer"}}""",
                """{"op":"check","methods":["Provider.dll!0x06000001","Dependent.dll!0x06000001"],"files":{"Dependent.dll/Dependent.cs":"public static class Dependent { public static double Read() => 1; }"}}"""
            ]);
            Assert.True(replies[0].GetProperty("verified").GetBoolean(), replies[0].ToString());
            Assert.Contains("peer", replies[1].GetProperty("diagnostics").ToString());
            Assert.True(replies[2].GetProperty("verified").GetBoolean(), replies[2].ToString());
            Assert.Equal(2, replies[2].GetProperty("coverage").GetArrayLength());
            return 0;
        });
    }

    [Fact]
    public void FamilyChecksMatchScopedVerifyAndDiscardFailedCandidates()
    {
        var (sample, declarations) = RepairFixture.Create();
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!, work = Path.Combine(root, "work"), src = Path.Combine(work, "src");
            Small.Create(Path.Combine(root, "family"), declarations);
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference"),
                "--dummy", Path.Combine(root, "family", "dummy"), "--assembly", "Sample.dll", "--check-extra-game-calls"];
            Assert.Equal(0, Program.Main(["scaffold", .. args[..^1], "--out", work]));
            string good = "public static class DoubleConstReturnSample { " + declarations.Replace("=> -1;", "=> 31;") + " }";
            string bad = good.Replace("=> 31;", "=> 42;");
            string file = Path.Combine(src, FileKey);
            File.WriteAllText(file, good);
            var replies = Run([.. args, "--stdio", "--in", src], [Check, Edit(bad), Edit("#error invalid"), Check]);
            Assert.Equal(good, File.ReadAllText(file));
            Assert.False(replies[2].GetProperty("compiled").GetBoolean());
            Assert.Equal(replies[0].GetProperty("verified").GetBoolean(), replies[3].GetProperty("verified").GetBoolean());
            foreach (int i in new[] { 0, 1 })
            {
                File.WriteAllText(file, i == 0 ? good : bad);
                int exit = Program.Main(["verify", .. args, "--out", work, "--method", Small.Key]);
                var report = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
                var reply = replies[i];
                Assert.True(reply.GetProperty("ok").GetBoolean(), reply.ToString());
                Assert.Equal(2, report.Checked);
                Assert.Equal(report.Checked, reply.GetProperty("coverage").GetArrayLength());
                Assert.Equal(exit == 0, reply.GetProperty("verified").GetBoolean());
                Assert.Equal(report.Items.SelectMany(r => r.Findings).Select(f => f.Fingerprint), reply.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("fingerprint").GetString()));
                Assert.Equal(report.Items.SelectMany(r => r.Unresolved), reply.GetProperty("obligations").EnumerateArray().Select(o => o.GetProperty("message").GetString()));
            }
            Assert.NotEmpty(replies[1].GetProperty("findings").EnumerateArray());
            var single = Assert.Single(Run([.. args, "--method", Small.Key, "--assemblies", Path.Combine(work, "build")], [], 2));
            Assert.False(single.GetProperty("verified").GetBoolean());
            return 0;
        });
    }
}

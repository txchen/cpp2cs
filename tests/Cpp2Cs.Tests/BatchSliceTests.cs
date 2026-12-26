using System.Diagnostics;
using Xunit;

namespace Cpp2Cs.Tests;

public class BatchSliceTests
{
    static (int Code, string Stdout, string Stderr) Run(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (string arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    static string[] Inputs(string root) =>
    [
        "--binary",
        Path.Combine(root, "dispatch.dll"),
        "--metadata",
        Path.Combine(root, "global-metadata.dat"),
    ];

    [Fact]
    public void SingleMethodKeepsExactFormat()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            DispatchWorkloadTests.Create(root);
            string key = "Dispatch.dll!0x06000001";
            var result = Run(["slice", .. Inputs(root), "--method", key]);
            Assert.Equal(0, result.Code);
            Assert.Equal("", result.Stderr);
            Assert.StartsWith(key + Environment.NewLine, result.Stdout);
            Assert.DoesNotContain("=== METHOD:", result.Stdout);
            Assert.Contains("case 38:", result.Stdout);
            var compact = Run(["slice", .. Inputs(root), "--method", key, "--compact"]);
            Assert.Equal(0, compact.Code);
            Assert.Contains("case 38:", compact.Stdout);
            Assert.True(compact.Stdout.Length < result.Stdout.Length);
            var summary = Run(["inspect", .. Inputs(root), "--summary", "--json"]);
            Assert.Equal(0, summary.Code);
            using var report = System.Text.Json.JsonDocument.Parse(summary.Stdout);
            var totals = report.RootElement.GetProperty("totals");
            Assert.True(totals.GetProperty("direct_entry").GetInt32() > 0);
            Assert.True(totals.GetProperty("generic_only_or_shared").GetInt32() > 0);
            Assert.DoesNotContain(key, summary.Stdout);
            Assert.Empty(summary.Stderr);
            var timed = Run(["inspect", .. Inputs(root), "--summary", "--json", "--timings"]);
            Assert.Equal((0, summary.Stdout), (timed.Code, timed.Stdout));
            using var times = System.Text.Json.JsonDocument.Parse(timed.Stderr);
            Assert.True(times.RootElement.GetProperty("loadMs").GetDouble() > 0);
            Assert.Equal(0, times.RootElement.GetProperty("compileMs").GetDouble());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void StreamTheSamePseudoEvidenceAndReportTimingsOnlyOnRequest()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            DispatchWorkloadTests.Create(root);
            const string key = "Dispatch.dll!0x06000003";
            string list = Path.Combine(root, "methods.txt");
            File.WriteAllLines(list, [key, "Dispatch.dll!0x06000001", key]);
            string[] flags = ["--compact", "--pseudo", "--context"];
            var single = Run(["slice", .. Inputs(root), "--method", key, .. flags]);
            Assert.Equal((0, ""), (single.Code, single.Stderr));
            Assert.Contains("1090 native(rdtsc) | unknown: unresolved native effect", single.Stdout);
            Assert.Contains("static int Router.Opaque()", single.Stdout);
            var batch = Run(["slice", .. Inputs(root), "--methods-file", list, .. flags, "--timings"]);
            Assert.Equal(0, batch.Code);
            Assert.StartsWith(single.Stdout, batch.Stdout);
            Assert.Contains("case 38: goto 1081;", batch.Stdout);
            using var timing = System.Text.Json.JsonDocument.Parse(batch.Stderr);
            Assert.True(timing.RootElement.GetProperty("nativeMs").GetDouble() > 0);
            Assert.Equal(0, timing.RootElement.GetProperty("compileMs").GetDouble());
            var work = Path.Combine(root, "work");
            var lift = Run(["lift", .. Inputs(root), "--reference", Path.Combine(root, "refs"), "--dummy", Path.Combine(root, "dummy"),
                "--out", work, "--timings"]);
            Assert.Equal(2, lift.Code);
            using var stages = System.Text.Json.JsonDocument.Parse(lift.Stderr.TrimEnd().Split('\n')[^1]);
            foreach (string stage in new[] { "loadMs", "nativeMs", "compileMs", "parityMs", "totalMs" })
                Assert.True(stages.RootElement.GetProperty(stage).GetDouble() > 0, stage);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RepeatedMethodSlicesInOrder()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            DispatchWorkloadTests.Create(root);
            string first = "Dispatch.dll!0x06000004";
            string second = "Dispatch.dll!0x06000001";
            var singleFirst = Run(["slice", .. Inputs(root), "--method", first]);
            var singleSecond = Run(["slice", .. Inputs(root), "--method", second]);
            Assert.Equal(0, singleFirst.Code);
            Assert.Equal(0, singleSecond.Code);

            var batch = Run(["slice", .. Inputs(root), "--method", first, "--method", second]);
            Assert.Equal(0, batch.Code);
            Assert.Equal("", batch.Stderr);
            string expected =
                $"=== METHOD: {first} ===" + Environment.NewLine
                + singleFirst.Stdout
                + Environment.NewLine
                + $"=== METHOD: {second} ===" + Environment.NewLine
                + singleSecond.Stdout;
            Assert.Equal(expected, batch.Stdout);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void MethodsFileIgnoresCommentsAndBlanksAndSupportsOutDir()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            DispatchWorkloadTests.Create(root);
            string first = "Dispatch.dll!0x06000001";
            string second = "Dispatch.dll!0x06000005";
            string third = "Dispatch.dll!0x06000007";
            string listPath = Path.Combine(root, "methods.txt");
            File.WriteAllText(
                listPath,
                $"""
                # Header comment

                  {second}   # inline note
                # Another comment
                {third}
                {second}

                """
            );

            var singleFirst = Run(["slice", .. Inputs(root), "--method", first]);
            var singleSecond = Run(["slice", .. Inputs(root), "--method", second]);
            var singleThird = Run(["slice", .. Inputs(root), "--method", third]);
            Assert.Equal(0, singleFirst.Code);
            Assert.Equal(0, singleSecond.Code);
            Assert.Equal(0, singleThird.Code);

            var combined = Run(["slice", .. Inputs(root), "--method", first, "--methods-file", listPath]);
            Assert.Equal(0, combined.Code);
            Assert.Equal("", combined.Stderr);
            int firstPos = combined.Stdout.IndexOf($"=== METHOD: {first} ===", StringComparison.Ordinal);
            int secondPos = combined.Stdout.IndexOf($"=== METHOD: {second} ===", StringComparison.Ordinal);
            int thirdPos = combined.Stdout.IndexOf($"=== METHOD: {third} ===", StringComparison.Ordinal);
            Assert.True(firstPos >= 0 && secondPos > firstPos && thirdPos > secondPos);
            Assert.Contains("IRoute::Route()->System.Int32 slot 0", combined.Stdout);

            string outDir = Path.Combine(root, "slices");
            var written = Run(["slice", .. Inputs(root), "--methods-file", listPath, "--out", outDir]);
            Assert.Equal(0, written.Code);
            Assert.Contains("Wrote 2 slices.", written.Stdout);
            Assert.Equal(singleSecond.Stdout, File.ReadAllText(Path.Combine(outDir, "Dispatch.dll", "0x06000005.txt")));
            Assert.Equal(singleThird.Stdout, File.ReadAllText(Path.Combine(outDir, "Dispatch.dll", "0x06000007.txt")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void UnknownMethodKeyReportsFailingKeys()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            DispatchWorkloadTests.Create(root);
            string listPath = Path.Combine(root, "methods.txt");
            File.WriteAllText(
                listPath,
                """
                Dispatch.dll!0x06000001
                Dispatch.dll!0x06999999
                Missing.dll!0x06000002
                """
            );
            string outDir = Path.Combine(root, "slices");

            var singleBad = Run(["slice", .. Inputs(root), "--method", "Dispatch.dll!0x06999999"]);
            Assert.Equal(1, singleBad.Code);
            Assert.Equal("", singleBad.Stdout);
            Assert.Contains("Unknown method key: Dispatch.dll!0x06999999.", singleBad.Stderr);

            var batchBad = Run(["slice", .. Inputs(root), "--methods-file", listPath, "--out", outDir]);
            Assert.Equal(1, batchBad.Code);
            Assert.Equal("", batchBad.Stdout);
            Assert.Contains("Dispatch.dll!0x06999999", batchBad.Stderr);
            Assert.Contains("Missing.dll!0x06000002", batchBad.Stderr);
            Assert.False(Directory.Exists(outDir));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void MissingOrEmptyMethodsRejected()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            DispatchWorkloadTests.Create(root);
            string emptyFile = Path.Combine(root, "empty.txt");
            File.WriteAllText(emptyFile, "# only comments\n\n   # ignored\n");

            var none = Run(["slice", .. Inputs(root)]);
            Assert.Equal(1, none.Code);
            Assert.Contains("--method", none.Stderr);

            var empty = Run(["slice", .. Inputs(root), "--methods-file", emptyFile]);
            Assert.Equal(1, empty.Code);
            Assert.Contains("--method", empty.Stderr);

            var missingFile = Run(["slice", .. Inputs(root), "--methods-file", Path.Combine(root, "nope.txt")]);
            Assert.Equal(1, missingFile.Code);

            var dupVerify = Run([
                "verify",
                .. Inputs(root),
                "--out",
                Path.Combine(root, "work"),
                "--method",
                "Dispatch.dll!0x06000001",
                "--method",
                "Dispatch.dll!0x06000005",
            ]);
            Assert.Equal(1, dupVerify.Code);
            Assert.Contains("Duplicate option --method.", dupVerify.Stderr);

            string existingFile = Path.Combine(root, "already-a-file");
            File.WriteAllText(existingFile, "occupied");
            var outFile = Run(["slice", .. Inputs(root), "--method", "Dispatch.dll!0x06000001", "--out", existingFile]);
            Assert.Equal(1, outFile.Code);
            Assert.Contains("--out", outFile.Stderr);

            var outBlank = Run(["slice", .. Inputs(root), "--method", "Dispatch.dll!0x06000001", "--out", "   "]);
            Assert.Equal(1, outBlank.Code);
            Assert.Contains("--out", outBlank.Stderr);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void DuplicateKeysAreDeduplicatedInFirstSeenOrder()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            DispatchWorkloadTests.Create(root);
            string first = "Dispatch.dll!0x06000004";
            string second = "Dispatch.dll!0x06000001";
            string listPath = Path.Combine(root, "dups.txt");
            File.WriteAllText(listPath, $"{second}\n{first}\n{second}\n");

            var singleFirst = Run(["slice", .. Inputs(root), "--method", first]);
            var singleSecond = Run(["slice", .. Inputs(root), "--method", second]);
            Assert.Equal(0, singleFirst.Code);
            Assert.Equal(0, singleSecond.Code);

            var dupSingle = Run(["slice", .. Inputs(root), "--method", first, "--method", first]);
            Assert.Equal(0, dupSingle.Code);
            Assert.Equal(singleFirst.Stdout, dupSingle.Stdout);

            var dupBatch = Run(["slice", .. Inputs(root), "--method", first, "--methods-file", listPath]);
            Assert.Equal(0, dupBatch.Code);
            string expected =
                $"=== METHOD: {first} ===" + Environment.NewLine
                + singleFirst.Stdout
                + Environment.NewLine
                + $"=== METHOD: {second} ===" + Environment.NewLine
                + singleSecond.Stdout;
            Assert.Equal(expected, dupBatch.Stdout);

            string outDir = Path.Combine(root, "slices");
            var dupOut = Run(["slice", .. Inputs(root), "--method", first, "--methods-file", listPath, "--out", outDir]);
            Assert.Equal(0, dupOut.Code);
            Assert.Contains("Wrote 2 slices.", dupOut.Stdout);
            Assert.Equal(singleFirst.Stdout, File.ReadAllText(Path.Combine(outDir, "Dispatch.dll", "0x06000004.txt")));
            Assert.Equal(singleSecond.Stdout, File.ReadAllText(Path.Combine(outDir, "Dispatch.dll", "0x06000001.txt")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

using System.Text;
using System.Text.Json;
using Xunit;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public sealed class ProvenanceTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    const string Manual = "// cpp2cs: shader!ExampleWind | method=hand-shader | tool=0.9.0 | upstream=example=2";
    static string Lifted => $"// cpp2cs: Example.dll!0x02000002 | method=lift-t1 | tool={SourceHeader.ToolVersion}";
    public void Dispose() => Directory.Delete(root, true);

    void Write(string relative, string text)
    {
        string file = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text, new UTF8Encoding(true));
    }

    [Fact]
    public void DeriveSortedReportsAndHeatmapFromSource()
    {
        Write("Code/Sub/Example.cs", Lifted + "\n    // mod: change speed\n// mod: clamp range\nvar s = \"// mod: ignored\";");
        Write("Shaders/Wind.hlsl", Manual);
        Write("Shaders/A.cginc", "\n" + Manual + "\n// mod: change tint");
        foreach (string dir in new[] { "bin", "obj", "Library", "Temp", ".git" }) Write($"Shaders/{dir}/Ignore.cs", "");
        Write("Code/Other.txt", "");
        string tsv = Path.Combine(root, "manifests/provenance.tsv"), json = Path.Combine(root, "summary.json");
        string code = Path.Combine(root, "Code"), shaders = Path.Combine(root, "Shaders");
        using var output = new StringWriter();
        var previous = Console.Out;
        try
        {
            Console.SetOut(output);
            Assert.Equal(0, Program.Main(["provenance", "--in", shaders, "--in", code, "--out", tsv, "--json", json]));
        }
        finally { Console.SetOut(previous); }
        foreach (string part in new[] { "Risk Heatmap: 3 files", "hand-shader: 1 (manual)", "lift-t1: 1 (mechanical)", "missing: 1", "0.9.0: 1 (stale)", "// mod: 3" })
            Assert.Contains(part, output.ToString());
        string ledger = File.ReadAllText(tsv);
        Assert.Equal("target_path\tkind\tsource_origin\tmethod\ttool_version\tmods\n" +
            $"Code/Sub/Example.cs\tcs\tExample.dll!0x02000002\tlift-t1\t{SourceHeader.ToolVersion}\t2\n" +
            "Shaders/A.cginc\tcginc\t\tmissing\t\t1\nShaders/Wind.hlsl\thlsl\tshader!ExampleWind\thand-shader\t0.9.0\t0\n", ledger);
        using var report = JsonDocument.Parse(File.ReadAllText(json));
        var summary = report.RootElement.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("hand").GetInt32());
        Assert.Equal(3, summary.GetProperty("mods").GetInt32());
        Assert.Equal("Shaders/Wind.hlsl", report.RootElement.GetProperty("rows")[2].GetProperty("targetPath").GetString());
        Assert.Equal(2, Program.Main(["provenance", "--in", code, "--in", shaders, "--in", code, "--fail-on-hand", "--out", tsv]));
        Assert.Equal(ledger, File.ReadAllText(tsv));
    }

    [Theory]
    [InlineData("")]
    [InlineData("// cpp2cs: shader!Example | method=lift-shader")]
    [InlineData("// cpp2cs: shader!Example | method= | tool=1.0.0")]
    [InlineData("// cpp2cs: | method=lift-t0 | tool=1.0.0")]
    [InlineData("// cpp2cs: Example | method=hand-shim | tool=1.0.0 | method=lift-t0")]
    public void FailOnlyForSelectedRisk(string invalid)
    {
        int Run(params string[] flags) => Program.Main(["provenance", "--in", root, .. flags]);
        Write("Example.compute", invalid);
        Assert.Equal(2, Run("--fail-on-missing"));
        Assert.Equal(0, Run("--fail-on-hand"));
        Write("Example.compute", Manual.Replace("hand-shader", "dxbc-compute"));
        Assert.Equal(0, Run("--fail-on-missing", "--fail-on-hand"));
        Write("Example.shader", Manual);
        Assert.Equal(0, Run("--fail-on-missing"));
        Assert.Equal(2, Run("--fail-on-hand"));
    }

    [Fact]
    public void MissingGateRejectsMalformedMethodEvidenceWithValidHeader()
    {
        Write("Example.cs", Lifted + "\n// cpp2cs-method: Read | method=hand-slice");
        string[] args = ["provenance", "--in", root];
        Assert.Equal(0, Program.Main([.. args, "--fail-on-hand"]));
        Assert.Equal(2, Program.Main([.. args, "--fail-on-missing"]));
    }

    [Fact]
    public void ReportMethodEvidenceAndRiskMarkersInSourceOrder()
    {
        Write("B.cs", Lifted + "\n// unverified: compare callback\n");
        Write("A.cs", Lifted + "\n// cpp2cs-method: 0x06000001 | method=hand-shim | evidence=spec | ref=cases\n// mod: port - use local input\n// fallback: no device");
        string json = Path.Combine(root, "summary.json"), methods = Path.Combine(root, "methods.json");
        Assert.Equal(2, Program.Main(["provenance", "--in", root, "--json", json, "--methods-out", methods, "--fail-on-hand"]));
        using var report = JsonDocument.Parse(File.ReadAllBytes(json));
        var summary = report.RootElement.GetProperty("summary");
        foreach (string key in new[] { "methodAnnotations", "handMethods", "mods", "fallbacks", "unverified" })
            Assert.Equal(1, summary.GetProperty(key).GetInt32());
        using var sidecar = JsonDocument.Parse(File.ReadAllBytes(methods));
        var rows = sidecar.RootElement.GetProperty("rows");
        Assert.Equal("cases", rows[0].GetProperty("reference").GetString());
        Assert.Equal("unverified", rows[3].GetProperty("kind").GetString());
        Assert.Equal(0, Program.Main(["provenance", "--in", root, "--methods-out", methods + ".tsv"]));
        Assert.Contains("A.cs\t2\tcpp2cs-method\t0x06000001\thand-shim\tspec\tcases", File.ReadAllText(methods + ".tsv"));
    }

    [Fact]
    public void RequireInputsAndSeparateReports()
    {
        Write("Example.cs", Lifted);
        var source = Path.Combine(root, "Example.cs");
        Assert.Equal(1, Program.Main(["provenance"]));
        Assert.Equal(1, Program.Main(["provenance", "--in", source]));
        Assert.Equal(1, Program.Main(["provenance", "--in", root, "--out", source]));
        Assert.Equal(Lifted, File.ReadAllText(source));
        Assert.Equal(1, Program.Main(["provenance", "--in", root, "--json", source + ".txt", "--out", source + ".txt"]));
    }
}

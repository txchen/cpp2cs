using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

public class RecoveryTests
{
    static (int Code, string Output) Run(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, output.Result + error.Result);
    }

    [CatalogTheory]
    [InlineData("CONST_FLOAT_RETURN_MISMATCH")]
    public void RecoverAndCheckDoubleReturn(string code)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Small.Create(root);
            string workspace = Path.Combine(root, "workspace");
            string Invoke(int expected, string verb, params string[] options)
            {
                var result = Run([
                    verb,
                    "--binary",
                    Path.Combine(root, "small.dll"),
                    "--metadata",
                    Path.Combine(root, "global-metadata.dat"),
                    .. options.Contains("--assemblies")
                        ? Array.Empty<string>()
                        : new[]
                        {
                            "--reference",
                            Path.Combine(root, "refs"),
                            "--dummy",
                            Path.Combine(root, "dummy"),
                        },
                    .. options,
                ]);
                Assert.True(expected == result.Code, result.Output);
                return result.Output;
            }
            Assert.Contains(Small.Key + " RVA 0x00001000", Invoke(0, "inspect"));
            Invoke(0, "scaffold", "--out", workspace);
            Invoke(2, "verify", "--out", workspace);
            Assert.Contains("return 1d", Invoke(0, "slice", "--method", Small.Key));
            Invoke(0, "lift", "--tier", "0", "--out", workspace);
            Invoke(
                0,
                "verify",
                "--out",
                workspace,
                "--method",
                Small.Key,
                "--reference",
                Path.Combine(root, "refs"),
                "--assemblies",
                Path.Combine(workspace, "build")
            );
            Invoke(0, "verify", "--out", workspace);
            string[] verify =
            [
                "verify",
                "--binary",
                Path.Combine(root, "small.dll"),
                "--metadata",
                Path.Combine(root, "global-metadata.dat"),
                "--out",
                workspace,
                "--reference",
                Path.Combine(root, "refs"),
            ];
            Assert.Equal(
                1,
                Program.Main([.. verify, "--baseline", Path.Combine(root, "absent.json")])
            );
            Assert.Equal(
                1,
                Program.Main([
                    .. verify,
                    "--write-baseline",
                    Path.Combine(root, "absent", "baseline.json"),
                ])
            );
            string native = Directory.CreateDirectory(Path.Combine(root, "native")).FullName;
            File.Copy(Path.Combine(root, "small.dll"), Path.Combine(native, "Sample.dll"));
            Assert.Equal(1, Program.Main([.. verify, "--assemblies", native]));
            using (
                var pe = new PEReader(
                    File.OpenRead(Path.Combine(workspace, "verified", "Sample.dll"))
                )
            )
            {
                var reader = pe.GetMetadataReader();
                var definition = reader.GetMethodDefinition(reader.MethodDefinitions.Single());
                var il = pe.GetMethodBody(definition.RelativeVirtualAddress).GetILReader();
                Assert.Equal((byte)ILOpCode.Ldc_r8, il.ReadByte());
                Assert.Equal(1d, il.ReadDouble());
                Assert.Equal((byte)ILOpCode.Ret, il.ReadByte());
            }
            string source = Directory
                .GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories)
                .Single();
            string original = File.ReadAllText(source);
            string calls = Path.Combine(root, "calls.json");
            File.WriteAllText(calls, """{"schemaVersion":1,"criticalCalls":["System.Runtime.dll!System.GC::Collect()->System.Void"]}""");
            string criticalBaseline = Path.Combine(root, "calls-baseline.json");
            File.WriteAllText(source, original.Replace("return 1d", "System.GC.Collect(); return 1d"));
            Assert.Equal(2, Program.Main([.. verify, "--config", calls]));
            var directCall = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            var critical = Assert.Single(Assert.Single(directCall.Items).Findings, f => f.Code == "EXTRA_CRITICAL_CALL");
            Reports.Save(criticalBaseline, new Baseline(1, directCall.Input, directCall.PolicyHash, [new(Small.Key, critical.Code, critical.Fingerprint)]));
            File.WriteAllText(source, original.Replace("public static double", "internal static void Forward() => System.GC.Collect(); public static double").Replace("return 1d", "Forward(); return 1d"));
            foreach (string[] mode in new[] { Array.Empty<string>(), new[] { "--assemblies", Path.Combine(workspace, "build") } })
            {
                var checkedCall = Run([.. verify, "--config", calls, "--baseline", criticalBaseline, .. mode]);
                Assert.Equal(2, checkedCall.Code);
                Assert.Contains("known 1; new 0; resolved 0", checkedCall.Output);
                Assert.Contains("EXTRA_CRITICAL_CALL", File.ReadAllText(Path.Combine(workspace, "needs-review.json")));
            }
            string opaque = original.Replace("public static double", "internal static void Other() { try { System.GC.Collect(); } catch {} } public static double");
            File.WriteAllText(source, opaque.Replace("return 1d", "System.GC.Collect(); Other(); return 1d"));
            Assert.Contains("known 1; new 0; resolved 0", Run([.. verify, "--config", calls, "--baseline", criticalBaseline]).Output);
            File.WriteAllText(source, opaque.Replace("return 1d", "Other(); return 1d"));
            Assert.Contains("known 0; new 0; resolved 0", Run([.. verify, "--config", calls, "--baseline", criticalBaseline]).Output);
            File.WriteAllText(source, original.Replace("public static double", "private static double Helper() => 2d; public static double"));
            var clean = Run([.. verify, "--config", calls, "--baseline", criticalBaseline]);
            Assert.Equal(0, clean.Code);
            Assert.Contains("known 0; new 0; resolved 1", clean.Output);
            File.WriteAllText(source, original);
            string extra = Path.Combine(Path.GetDirectoryName(source)!, "Extra.cs");
            File.WriteAllText(extra, "class Extra {}");
            Assert.Equal(1, Program.Main(verify));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal(0, Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Passed);
            File.Delete(extra);
            foreach (var edited in new[]
            {
                "[System.Obsolete]\n" + original,
                original.Replace("public static double", "[System.Obsolete(\"Do not call\", true)] public static double"),
                original.Replace("public static double", "[return: System.Diagnostics.CodeAnalysis.MaybeNull] public static double"),
                original.Replace("Read()", "Read([System.Runtime.InteropServices.In] int value)"),
            })
            {
                File.WriteAllText(source, edited);
                Assert.Equal(2, Program.Main(verify));
                Assert.Equal("unknown", Assert.Single(Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Items).Reason);
                Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            }
            File.WriteAllText(source, "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Peer\")]\n" + original);
            Assert.Equal(2, Program.Main(verify));
            Assert.Equal(2, Program.Main([.. verify[..^2], "--assemblies", Path.Combine(workspace, "build")]));
            Assert.Equal(0, Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Passed);
            foreach (var attribute in new[] { "[assembly: System.Reflection.AssemblyVersion(\"9.0.0.0\")]", "[System.Serializable]", "[module: System.CLSCompliant(true)]" })
            {
                File.WriteAllText(source, attribute + "\n" + original);
                Assert.Equal(2, Program.Main(verify));
                Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            }
            File.WriteAllText(source, original);
            Assert.Equal(0, Program.Main(verify));
            string changed = original.Replace("return 1d", "return 0d");
            File.WriteAllText(source, changed);
            Invoke(1, "lift", "--out", workspace);
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal(0, Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Passed);
            Assert.Equal(changed, File.ReadAllText(source));
            File.WriteAllText(
                source,
                "[assembly: System.Runtime.CompilerServices.ReferenceAssembly]\n" + original
            );
            Assert.Equal(2, Program.Main(verify));
            Assert.Contains(
                "Supply an implementation assembly",
                File.ReadAllText(Path.Combine(workspace, "needs-review.json"))
            );
            File.WriteAllText(source, original.Replace("return 1d", "return 0d"));
            Assert.Contains(
                $"{code}: expected 1; actual 0",
                Invoke(2, "verify", "--out", workspace)
            );
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            string baseline = Path.Combine(root, "parity-baseline.json");
            Invoke(2, "verify", "--out", workspace, "--write-baseline", baseline);
            Assert.Contains("known 1; new 0; resolved 0", Invoke(2, "verify", "--out", workspace, "--baseline", baseline));
            File.WriteAllText(source, original.Replace("public static double", "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)] private static void Helper() {} public static double").Replace("return 1d", "return 0d"));
            foreach (string[] mode in new[] { Array.Empty<string>(), new[] { "--assemblies", Path.Combine(workspace, "build") } })
            {
                Assert.Equal(2, Program.Main([.. (mode.Length == 0 ? verify : verify[..^2]), .. mode]));
                Assert.Equal(code, Assert.Single(Assert.Single(Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Items).Findings).Code);
            }
            var saved = Reports.Load<Baseline>(baseline);
            var entry = Assert.Single(saved.Findings);
            Reports.Save(baseline, saved with { Findings = [entry, entry with { Code = "EXTRA_CRITICAL_CALL" }] });
            Invoke(1, "verify", "--out", workspace, "--baseline", baseline);
            Reports.Save(baseline, saved);
            File.WriteAllText(source, original.Replace("return 1d;", "throw null;"));
            Assert.Contains("known 0; new 0; resolved 0", Invoke(2, "verify", "--out", workspace, "--baseline", baseline));
            File.WriteAllText(source, original.Replace("return 1d", "return 2d"));
            Assert.Contains("known 0; new 1; resolved 1", Invoke(2, "verify", "--out", workspace, "--baseline", baseline));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal(1, Program.Main([.. verify, "--baseline", baseline]));
            File.WriteAllText(source, original);
            Assert.Contains("known 0; new 0; resolved 1", Invoke(0, "verify", "--out", workspace, "--baseline", baseline));
            string config = Path.Combine(root, "parity-config.json");
            File.WriteAllText(config, """{"schemaVersion":1,"stringCalls":["Sample.dll!Demo.Type::Read(System.String,)->System.Int32"]}""");
            Assert.Equal(1, Program.Main([.. verify, "--config", config]));
            Small.Create(
                root,
                "[System.Runtime.CompilerServices.SpecialName] public static double Read() => throw null;"
            );
            Assert.Equal(1, Program.Main([.. verify, "--dummy", Path.Combine(root, "dummy")]));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(0, "magic")]
    [InlineData(4, "layout")]
    [InlineData(51, "methods")]
    public void RejectInvalidMetadata(int offset, string diagnostic)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var bytes = Small.Metadata();
            bytes[offset] = 255;
            string binary = Path.Combine(root, "image"),
                metadata = Path.Combine(root, "metadata");
            File.WriteAllBytes(binary, Small.Binary());
            File.WriteAllBytes(metadata, bytes);
            var result = Run("inspect", "--binary", binary, "--metadata", metadata);
            Assert.Equal(1, result.Code);
            Assert.Contains(diagnostic, result.Output);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

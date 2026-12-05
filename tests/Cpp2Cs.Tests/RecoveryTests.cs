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

    [Fact]
    public void RecoverAndCheckDoubleReturn()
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
                "CONST_FLOAT_RETURN_MISMATCH: expected 1; actual 0",
                Invoke(2, "verify", "--out", workspace)
            );
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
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

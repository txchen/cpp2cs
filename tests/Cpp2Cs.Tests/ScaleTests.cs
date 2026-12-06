using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Cpp2Cs.Tests;

public class ScaleTests(Xunit.Abstractions.ITestOutputHelper output)
{
    static void Create(string root, int types = 300)
    {
        const int code = 66560;
        int methods = types * 10;
        var s = new BinarySample();
        Array.Resize(ref s.Image, code + 98304);
        s.Image[134] = 3;
        BinarySample.Put(s.Image, 156, 512 + 98304);
        BinarySample.Put(s.Image, 160, 65536);
        BinarySample.Put(s.Image, 208, 0x38000);
        BinarySample.Put(s.Image, 440, 65536);
        BinarySample.Put(s.Image, 448, 65536);
        ".code"u8.CopyTo(s.Image.AsSpan(472));
        BinarySample.Words(98304, 0x20000, 98304, code).CopyTo(s.Image, 480);
        BinarySample.Put(s.Image, 508, 0x60000020);
        s.Set(20, 12, types);
        s.Word(48, (uint)methods); s.Pointer(56, 1024);
        s.Word(176, (uint)types + 2); s.Pointer(184, 26000);
        s.Pointer(26000, 264); s.Data(264, 0, 0, 8 << 16);
        s.Pointer(26008, 384);
        s.Word(208, (uint)types); s.Pointer(216, 35000);
        s.Word(224, (uint)types); s.Pointer(232, 38000);
        var type = s.Tables[19].ToArray(); s.Tables[19].Clear();
        var method = s.Tables[5].ToArray(); s.Tables[5].Clear();
        int parameter = s.Name("value");
        for (int t = 0; t < types; t++)
        {
            string name = $"Group{t:D3}";
            s.Tables[19].AddRange(type);
            void Type(int offset, int value) => s.Set(19, t * 88 + offset, value);
            Type(0, s.Name(name)); Type(8, t + 2); Type(16, 1); Type(36, t * 10); Type(64, 10); Type(84, 0x02000002 + t);
            s.Pointer(26016 + 8*t, 30000 + 16*t); s.Data(30000 + 16*t, t, 0, 0x120000);
            s.Pointer(38000 + 8*t, 304);
            for (int slot = 0; slot < 10; slot++)
            {
                int m = t * 10 + slot;
                string member = $"Read{m:D4}";
                bool argument = slot >= 5;
                s.Tables[5].AddRange(method);
                void Method(int offset, int value) => s.Set(5, m * 32 + offset, value);
                Method(0, s.Name(member)); Method(4, t); Method(20, 0x06000001 + m);
                if (argument)
                {
                    int p = s.Tables[10].Count / 12;
                    Method(12, p); Method(28, 0x1ffff);
                    s.Tables[10].AddRange(BinarySample.Words(parameter, 0x08000001 + p, 0));
                }
                byte[] body = slot switch
                {
                    < 5 => [0xb8, .. BinarySample.Words(m), 0xc3],
                    < 8 => [0x89, 0xc8, 0x05, .. BinarySample.Words(m), 0xc3],
                    8 => [0x85, 0xc9, 0x74, 3, 0x89, 0xc8, 0xc3, 0xb8, .. BinarySample.Words(m), 0xc3],
                    _ => [0x85, 0xc9, 0x74, 5, 0x0f, 0x31, 0x01, 0xc8, 0xc3, 0xb8, .. BinarySample.Words(m), 0xc3]
                };
                body.CopyTo(s.Image, code + m*32);
                s.Word(1024 + m*8, BinarySample.Base + 0x20000 + (uint)m*32);
            }
        }
        Directory.CreateDirectory(Path.Combine(root, "refs"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "reference", "System.Runtime.dll"), Path.Combine(root, "refs", "System.Runtime.dll"));
        File.WriteAllBytes(Path.Combine(root, "scale.dll"), s.Image);
        File.WriteAllBytes(Path.Combine(root, "global-metadata.dat"), s.Metadata());
    }

    [Fact]
    public void CompareTwentyCandidatesWithScopedVerification()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Create(root, 2);
            string workspace = Path.Combine(root, "work");
            string[] inputs = ["--binary", Path.Combine(root, "scale.dll"), "--metadata", Path.Combine(root, "global-metadata.dat"), "--reference", Path.Combine(root, "refs"), "--out", workspace];
            var candidates = Enumerable.Range(0, 20).Select(i => new {
                method = $"Sample.dll!0x{0x06000001 + i:X8}",
                code = (i % 10) switch {
                    1 => "{ return missing; }",
                    2 or 8 or 9 => "{ return -10; }",
                    < 5 => $"{{ return {i}; }}",
                    _ => $"{{ return value + {i}; }}"
                }
            }).ToArray();
            string manifest = Path.Combine(root, "candidates.json");
            File.WriteAllText(manifest, System.Text.Json.JsonSerializer.Serialize(new { schemaVersion = 1, items = candidates }));
            Assert.Equal(0, Program.Main(["scaffold", .. inputs]));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(2, Program.Main(["apply", .. inputs, "--candidates", manifest]));
            output.WriteLine($"20 candidates, batch apply: {clock.ElapsedMilliseconds} ms");
            var rejected = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Items.Select(r => r.Method).ToHashSet();
            clock.Restart();
            for (int i = 0; i < candidates.Length; i++)
            {
                bool accepted = i % 10 is 0 or 3 or 4 or 5 or 6 or 7;
                Assert.Equal(!accepted, rejected.Contains(candidates[i].method));
                string file = Directory.GetFiles(Path.Combine(workspace, "src"), $"*Group{i / 10:D3}*.cs", SearchOption.AllDirectories).Single();
                string source = File.ReadAllText(file);
                var tree = CSharpSyntaxTree.ParseText(source).GetRoot();
                var method = tree.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == $"Read{i:D4}");
                var proposal = SyntaxFactory.ParseStatement(candidates[i].code);
                Assert.Equal(accepted, SyntaxFactory.AreEquivalent(method.Body, proposal));
                File.WriteAllText(file, tree.ReplaceNode(method.Body!, proposal).ToFullString());
                Assert.Equal(accepted ? 0 : 2, Program.Main(["verify", .. inputs, "--method", candidates[i].method]));
                File.WriteAllText(file, source);
            }
            output.WriteLine($"20 single-method verifications: {clock.ElapsedMilliseconds} ms");
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void CheckScale()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var export = Environment.GetEnvironmentVariable("CPP2CS_SCALE_FIXTURE");
            string fixture = export ?? root;
            if (export != null && (!Directory.Exists(export) || Directory.EnumerateFileSystemEntries(export).Any())) throw new InvalidOperationException("Select an empty fixture directory.");
            Create(fixture);
            string workspace = Path.Combine(root, "work");
            Assert.Equal(2, Program.Main(["lift", "--tier", "0", "--binary", Path.Combine(fixture, "scale.dll"), "--metadata", Path.Combine(fixture, "global-metadata.dat"), "--reference", Path.Combine(fixture, "refs"), "--out", workspace]));
            var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            Assert.Equal(300, Directory.GetFiles(Path.Combine(workspace, "src", "Sample.dll")).Length);
            Assert.Equal(3000, report.Checked);
            Assert.Equal(Enumerable.Range(0, 300).Select(t => $"Sample.dll!0x{0x0600000a + 10*t:X8}"), report.Items.Select(i => i.Method));
            Assert.Equal(2700, report.Passed);
        }
        finally { Directory.Delete(root, true); }
    }
}

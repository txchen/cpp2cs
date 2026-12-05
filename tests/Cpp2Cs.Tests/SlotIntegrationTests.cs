using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class SlotIntegrationTests
{
    [CatalogTheory]
    [InlineData(true, "META_METHOD_OVERRIDE_MISMATCH")]
    [InlineData(false, "META_METHOD_OVERRIDE_MISMATCH")]
    public void VerifyEditedDerivedSlotAgainstBothInputs(bool useDummy, string code)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Small.Create(root);
            string dummy = Path.Combine(root, "dummy", "Sample.dll");
            var compilation = CSharpCompilation.Create("Sample", [CSharpSyntaxTree.ParseText("public class VirtualSlotBase { public virtual int Read() => 1; } public class Derived : VirtualSlotBase { public override int Read() => 2; }")], [MetadataReference.CreateFromFile(Path.Combine(root, "refs", "System.Runtime.dll"))], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using (var output = File.Create(dummy)) Assert.True(compilation.Emit(output).Success);
            using var metadata = new PEReader(File.OpenRead(dummy));
            var reader = metadata.GetMetadataReader();
            var sample = new BinarySample();
            var typeRow = sample.Tables[19].ToArray();
            var methodRow = sample.Tables[5].ToArray();
            sample.Tables[5].Clear(); sample.Tables[19].Clear();
            sample.Set(20, 12, 2);
            sample.Word(48, 4); sample.Pointer(56, 1000);
            sample.Word(176, 5); sample.Pointer(184, 700);
            sample.Pointer(700, 264); sample.Pointer(708, 368); sample.Pointer(716, 384); sample.Pointer(724, 760); sample.Pointer(732, 780);
            sample.Data(760, 1, 0, 0x120000); sample.Data(780, 0, 0, 0x010000); sample.Image[1298] = 8;
            sample.Word(208, 2); sample.Pointer(216, 640); sample.Word(224, 2); sample.Pointer(232, 660); sample.Pointer(660, 304); sample.Pointer(668, 304);
            int t = 0, m = 0;
            foreach (var h in reader.TypeDefinitions.Skip(1))
            {
                var type = reader.GetTypeDefinition(h);
                int offset = t * 88;
                sample.Tables[19].AddRange(typeRow);
                sample.Set(19, offset, sample.Name(reader.GetString(type.Name)));
                sample.Set(19, offset + 8, t == 0 ? 1 : 3); sample.Set(19, offset + 16, t == 0 ? 2 : 1);
                sample.Set(19, offset + 28, (int)type.Attributes); sample.Set(19, offset + 36, m);
                sample.Tables[19][offset + 64] = (byte)type.GetMethods().Count;
                sample.Set(19, offset + 84, MetadataTokens.GetToken(h));
                foreach (var member in type.GetMethods())
                {
                    int p = m * 32;
                    var definition = reader.GetMethodDefinition(member);
                    string name = reader.GetString(definition.Name);
                    sample.Tables[5].AddRange(methodRow);
                    sample.Set(5, p, sample.Name(name)); sample.Set(5, p + 4, t); sample.Set(5, p + 8, name == "Read" ? 0 : 4);
                    sample.Set(5, p + 20, MetadataTokens.GetToken(member)); sample.Set(5, p + 24, (int)definition.Attributes);
                    if (name == "Read")
                    {
                        sample.Word(1000 + m * 8, BinarySample.Base + (uint)(4096 + t * 16));
                        new byte[] { 0xb8, (byte)(1 + t), 0, 0, 0, 0xc3 }.CopyTo(sample.Image, 512 + t * 16);
                    }
                    else if (name == ".ctor")
                    {
                        sample.Word(1000 + m * 8, BinarySample.Base + (uint)(4352 + t * 32));
                        if (t == 0) sample.Image[768] = 0xc3;
                        else new byte[] { 0x48, 0x83, 0xec, 0x28, 0xe8, 0xd7, 0xff, 0xff, 0xff, 0x48, 0x83, 0xc4, 0x28, 0xc3 }.CopyTo(sample.Image, 800);
                    }
                    m++;
                }
                t++;
            }
            sample.Files((binary, meta) =>
            {
                string workspace = Path.Combine(root, "workspace");
                int Run(string verb) => Program.Main([verb, "--binary", binary, "--metadata", meta, "--reference", Path.Combine(root, "refs"), .. useDummy ? new[] { "--dummy", Path.Combine(root, "dummy") } : Array.Empty<string>(), "--out", workspace]);
                Assert.Equal(0, Run("scaffold"));
                string source = Path.Combine(workspace, "src", "Sample.dll", "Derived.cs");
                Assert.Contains("override", File.ReadAllText(source));
                Assert.Contains(": base()", File.ReadAllText(source));
                File.WriteAllText(source, File.ReadAllText(source).Replace("override", "new virtual"));
                Assert.Equal(2, Run("verify"));
                var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
                var finding = Assert.Single(report.Items.SelectMany(i => i.Findings));
                Assert.Equal(code, finding.Code);
                Assert.Equal("HIGH", finding.Severity);
                return 0;
            });
        }
        finally { Directory.Delete(root, true); }
    }
}

using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

public class NativeCoreCliTests
{
    internal static BinarySample Create()
    {
        var s = new BinarySample();
        string[] names = ["Object", "ValueType", "Double", "Void", "Exception", "NotImplementedException", "Int32", "String", "Boolean", "Attribute", "Enum", "RefSafetyRulesAttribute", "UInt32"];
        int[] parents = [-1, 0, 1, 1, 0, 4, 1, 0, 1, 0, 1, 9, 1];
        int ns = s.Name("System");
        int count = 1 + names.Length;
        s.Word(16, 2);
        s.Pointer(24, 512);
        s.Pointer(512, 40);
        s.Pointer(520, 544);
        s.Pointer(544, 600);
        s.Word(552, 2);
        s.Pointer(560, 632);
        "mscorlib.dll\0"u8.CopyTo(s.Image.AsSpan(1024 + 600));
        s.Tables[20].AddRange(BinarySample.Words(s.Name("mscorlib.dll"), 1, 1, names.Length, 0, 0, -1, 1, 0, 0));
        s.Tables[21].AddRange(s.Tables[21].ToArray());
        s.Set(21, 64, 1);
        s.Set(21, 80, s.Name("mscorlib"));
        s.Set(21, 8, 0);
        s.Set(21, 12, 1);
        s.Tables[23].AddRange(BinarySample.Words(1));
        s.Word(176, (uint)(count + 2));
        s.Pointer(184, 704);
        s.Pointer(704, 264);
        s.Data(264, 3);
        s.Pointer(712, 368);
        s.Pointer(720, 384);
        s.Data(384, 1);
        s.Word(208, (uint)count);
        s.Pointer(216, 1024);
        s.Word(224, (uint)count);
        s.Pointer(232, 1280);
        for (int i = 0; i < count; i++) s.Pointer(1280 + i * 8, 1536 + i * 16);
        for (int i = 0; i < names.Length; i++)
        {
            int type = i + 1, descriptor = 2048 + i * 16;
            bool value = parents[i] == 1 && names[i] != "Enum";
            bool constructor = names[i] is "NotImplementedException" or "RefSafetyRulesAttribute";
            int space = names[i] == "RefSafetyRulesAttribute" ? s.Name("System.Runtime.CompilerServices") : ns;
            s.Pointer(728 + i * 8, descriptor);
            s.Data(descriptor, type, 0, (names[i] switch { "Void" => 1, "Boolean" => 2, "Int32" => 8, "UInt32" => 9, "Double" => 13, "String" => 14, "Object" => 28, _ => 0x12 }) << 16);
            s.Tables[19].AddRange(BinarySample.Words(s.Name(names[i]), space, i + 3, -1, parents[i] < 0 ? -1 : parents[i] + 3, -1, -1, value ? 0x109 : 1, 0, i <= 5 ? 1 : i <= 11 ? 2 : 3, 0, 0, 0, 0, 0, 0, constructor ? 1 : 0, 0, 0, 0, value ? 1 : 0, 0x02000001 + i));
        }
        s.Tables[5].AddRange(BinarySample.Words(s.Name(".ctor"), 6, 6, -1, -1, 0x06000001, 0x1886, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name(".ctor"), 12, 6, 0, -1, 0x06000002, 0x1886, 0x1ffff));
        s.Tables[10].AddRange(BinarySample.Words(s.Name("version"), 0x08000001, 9));
        return s;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmitDummyWithNativeCoreIdentity(bool selectTarget)
    {
        Create().Files((pe, meta) =>
        {
            string dir = Path.Combine(Path.GetDirectoryName(pe)!, "dummy");
            string[] selection = selectTarget ? ["--assembly", "Sample.dll"] : [];
            Assert.Equal(0, Program.Main(["dummy", "--binary", pe, "--metadata", meta, .. selection, "--out", dir]));
            Assert.Equal(selectTarget ? ["Sample.dll"] : new[] { "Sample.dll", "mscorlib.dll" },
                Directory.GetFiles(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            using var output = new PEReader(File.OpenRead(Path.Combine(dir, "Sample.dll")));
            var reader = output.GetMetadataReader();
            Assert.Equal("Sample", reader.GetString(reader.GetAssemblyDefinition().Name));
            Assert.Equal("mscorlib", reader.GetString(reader.GetAssemblyReference(Assert.Single(reader.AssemblyReferences)).Name));
            var method = reader.GetMethodDefinition(Assert.Single(reader.MethodDefinitions));
            Assert.Equal("Read", reader.GetString(method.Name));
            Assert.Equal(new byte[] { 0x14, 0x7a }, output.GetMethodBody(method.RelativeVirtualAddress).GetILBytes());
            return 0;
        });
    }

    [Fact]
    public void WriteNoDummyFilesWhenTheSecondImageHasInvalidAttributeRanges()
    {
        var sample = Create();
        sample.Set(20, 40 + 36, 1);
        sample.Files((pe, meta) =>
        {
            string dir = Path.Combine(Path.GetDirectoryName(pe)!, "dummy");
            Assert.Equal(1, Program.Main(["dummy", "--binary", pe, "--metadata", meta, "--out", dir]));
            Assert.False(Directory.Exists(dir));
            return 0;
        });
    }

    [Theory]
    [InlineData(27)]
    [InlineData(28)]
    public void ValidateLegacyAttributeRangesOnlyForReachableImages(int version)
    {
        var s = Create();
        s.Version = version;
        int types = s.Tables[19].Count / 88;
        s.Tables[20].AddRange(BinarySample.Words(s.Name("Archive.dll"), 2, types, 0, 0, 0, -1, 1, 0, 1));
        s.Tables[21].AddRange(s.Tables[21].Take(64).ToArray());
        s.Set(21, 128, 2);
        s.Set(21, 140, 0);
        s.Set(21, 144, s.Name("Archive"));
        s.Word(16, 3);
        s.Pointer(528, 2504);
        s.Pointer(2504, 2544);
        "Archive.dll\0"u8.CopyTo(s.Image.AsSpan(1024 + 2544));
        s.Files((pe, meta) =>
        {
            string dir = Path.Combine(Path.GetDirectoryName(pe)!, "workspace");
            int Scaffold() => Program.Main(["scaffold", "--binary", pe, "--metadata", meta, "--assembly", "Sample.dll", "--out", dir]);
            Assert.Equal(0, Scaffold());
            Directory.Delete(dir, true);
            s.Set(21, 72, 1);
            s.Set(21, 76, 1);
            s.Tables[23].AddRange(BinarySample.Words(2));
            File.WriteAllBytes(meta, s.Metadata());
            Assert.Equal(1, Scaffold());
            return 0;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainTheLiftedBodyAndReportMissingLegacyAttributes(bool reuseDummy)
    {
        var s = Create();
        s.Set(20, 36, 1);
        s.Tables[24].AddRange(BinarySample.Words(0x06000001, 0, 1));
        s.Tables[25].AddRange(BinarySample.Words(14));
        s.Set(19, 68, 1);
        s.Word(176, 17);
        s.Pointer(704 + 16 * 8, 2512);
        s.Data(2512, 8, 0, 0x0e8056);
        s.Pointer(1024, 2560);
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Label"), 16, 0x04000001));
        s.Tables[7].AddRange(BinarySample.Words(0, 16, 0));
        const string label = "A中😀";
        s.Tables[8].AddRange(BinarySample.Words(label.Length));
        s.Tables[8].AddRange(System.Text.Encoding.UTF8.GetBytes(label));
        s.Files((pe, meta) =>
        {
            string root = Path.GetDirectoryName(pe)!;
            string dummy = Path.Combine(root, "dummy"), work = Path.Combine(root, "work");
            string[] pair = ["--binary", pe, "--metadata", meta];
            Assert.Equal(0, Program.Main(["dummy", .. pair, "--out", dummy]));
            using var output = new PEReader(File.OpenRead(Path.Combine(dummy, "Sample.dll")));
            var reader = output.GetMetadataReader();
            Assert.Empty(reader.CustomAttributes);
            var field = reader.GetFieldDefinition(Assert.Single(reader.FieldDefinitions));
            Assert.Equal(label, System.Text.Encoding.Unicode.GetString(reader.GetBlobBytes(reader.GetConstant(field.GetDefaultValue()).Value)));
            string[] declarations = reuseDummy ? ["--dummy", dummy] : [];
            Assert.Equal(2, Program.Main(["lift", .. pair, .. declarations, "--assembly", "Sample.dll", "--out", work, "--stats"]));
            var report = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            Assert.Contains(report.Items.SelectMany(r => r.Unresolved), u => u.Contains("pre-v29 custom attributes", StringComparison.Ordinal));
            Assert.Equal(1, report.Coverage!["selected"]);
            Assert.Equal(0, report.Coverage["declaration_only"]);
            Assert.Empty(report.LiftRejections!);
            Assert.Contains("return 1", File.ReadAllText(Path.Combine(work, "src", "Sample.dll", "DoubleConstReturnSample.cs")));
            Assert.False(Directory.Exists(Path.Combine(work, "verified")));
            if (reuseDummy)
            {
                var changed = output.GetEntireImage().GetContent().ToArray();
                int start = changed.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes(label));
                changed[start] = (byte)'B';
                string other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
                File.WriteAllBytes(Path.Combine(other, "Sample.dll"), changed);
                Assert.Equal(1, Program.Main(["scaffold", .. pair, "--dummy", other, "--assembly", "Sample.dll", "--out", Path.Combine(root, "bad")]));
            }
            return 0;
        });
    }

    [Fact]
    public void ScaffoldAnExplicitValueTypeAgainstTheGeneratedLegacyCore()
    {
        var s = Create();
        s.Set(19, 0, s.Name("Cell"));
        s.Set(19, 16, 4);
        s.Set(19, 28, 0x111);
        s.Set(19, 68, 1);
        s.Set(19, 80, 1);
        s.Data(368, 0, 0, 0x110000);
        s.Data(1536, 24);
        s.Word(176, 17);
        s.Pointer(704 + 16 * 8, 2512);
        s.Data(2512, 7, 0, 0x080006);
        s.Pointer(1024, 2560);
        s.Data(2560, 20);
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Value"), 16, 0x04000001));
        s.Files((pe, meta) =>
        {
            string root = Path.GetDirectoryName(pe)!;
            string dummy = Path.Combine(root, "dummy"), work = Path.Combine(root, "work");
            string[] pair = ["--binary", pe, "--metadata", meta];
            Assert.Equal(0, Program.Main(["dummy", .. pair, "--out", dummy]));
            Assert.Equal(0, Program.Main(["scaffold", .. pair, "--assembly", "Sample.dll", "--dummy", dummy, "--out", work]));
            string source = File.ReadAllText(Path.Combine(work, "src", "Sample.dll", "Cell.cs"));
            Assert.Contains("struct Cell", source);
            Assert.Contains("FieldOffset(4)", source);
            return 0;
        });
    }

    [Fact]
    public void ScaffoldLegacyEnumValuesAgainstTheirNativeCore()
    {
        var s = Create();
        s.Set(19, 0, s.Name("SignalKind"));
        s.Set(19, 16, 13);
        s.Set(19, 20, 9);
        s.Set(19, 28, 0x101);
        s.Set(19, 64, 0);
        s.Set(19, 68, 2);
        s.Set(19, 80, 3);
        s.Tables[5].RemoveRange(0, 32);
        for (int row = 88; row < s.Tables[19].Count; row += 88)
            s.Set(19, row + 36, s.Tables[19][row + 36] - 1);
        s.Word(48, 0);
        s.Data(368, 0, 0, 0x110000);
        s.Word(176, 18);
        s.Pointer(704 + 16 * 8, 2512);
        s.Data(2512, 7, 0, 0x080606);
        s.Pointer(704 + 17 * 8, 2528);
        s.Data(2528, 0, 0, 0x118056);
        s.Pointer(1024, 2560);
        s.Data(2560, 16, 0);
        s.Tables[11].AddRange(BinarySample.Words(s.Name("value__"), 16, 0x04000001, s.Name("Idle"), 17, 0x04000002));
        s.Tables[7].AddRange(BinarySample.Words(1, 17, 0));
        s.Tables[8].AddRange(BinarySample.Words(-7));
        s.Files((pe, meta) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(pe)!, "work");
            Assert.Equal(0, Program.Main(["scaffold", "--binary", pe, "--metadata", meta, "--assembly", "Sample.dll", "--out", work]));
            string source = File.ReadAllText(Path.Combine(work, "src", "Sample.dll", "SignalKind.cs"));
            Assert.Contains("enum SignalKind", source);
            Assert.Contains("@Idle = -7", source);
            return 0;
        });
    }

    [Fact]
    public void RecoverGetterAgainstUnselectedNativeCore()
    {
        Create().Files((pe, meta) =>
        {
            string dir = Path.Combine(Path.GetDirectoryName(pe)!, "workspace");
            int Run(string verb, params string[] options) => Program.Main([verb, "--binary", pe, "--metadata", meta, "--assembly", "Sample.dll", "--out", dir, .. options]);
            Assert.Equal(0, Run("scaffold"));
            Assert.Equal(2, Run("verify", "--method", Small.Key));
            Assert.Equal(0, Run("lift", "--tier", "0", "--method", Small.Key));
            Assert.Equal(0, Run("verify", "--method", Small.Key));
            using var output = new PEReader(File.OpenRead(Path.Combine(dir, "build", "Sample.dll")));
            var reader = output.GetMetadataReader();
            Assert.Equal("mscorlib", reader.GetString(reader.GetAssemblyReference(Assert.Single(reader.AssemblyReferences)).Name));
            var method = reader.GetMethodDefinition(Assert.Single(reader.MethodDefinitions));
            Assert.Equal(new byte[] { 0x23, 0, 0, 0, 0, 0, 0, 0xf0, 0x3f, 0x2a }, output.GetMethodBody(method.RelativeVirtualAddress).GetILBytes());
            return 0;
        });
    }
}

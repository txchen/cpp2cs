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
    public void WriteNoDummyFilesWhenTheSecondImageNeedsAttributeEvidence()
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
    public void RequireLegacyAttributeEvidenceOnlyForReachableImages(int version)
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

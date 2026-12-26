using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class DispatchWorkloadTests
{
    const string engine = "UnityEngine.CoreModule";

    internal static void Create(string root, int version = 27)
    {
        Directory.CreateDirectory(Path.Combine(root, "refs"));
        Directory.CreateDirectory(Path.Combine(root, "dummy"));
        string reference = Path.Combine(root, "refs", "System.Runtime.dll");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "reference", "System.Runtime.dll"), reference);
        var core = MetadataReference.CreateFromFile(reference);
        byte[] Compile(string name, string source, params MetadataReference[] dependencies)
        {
            var c = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], [core, .. dependencies], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
            using var stream = new MemoryStream();
            Assert.True(c.Emit(stream).Success);
            var bytes = stream.ToArray();
            File.WriteAllBytes(Path.Combine(root, "dummy", name + ".dll"), bytes);
            return bytes;
        }
        var peer = Compile(engine, "namespace UnityEngine { public class MonoBehaviour {} public interface IRoute { int Route(); } }");
        var main = Compile("Dispatch", "public class Router : UnityEngine.MonoBehaviour, UnityEngine.IRoute { public static int Select(int value) => default; public static int Guarded(double other) => default; public static int Opaque() => default; public static int Mask(int value) => default; public static int Shared<T>() => default; public virtual int Route() => default; public int ViaInterface() => default; public int ViaVirtual() => default; }", MetadataReference.CreateFromImage(peer));
        var s = BinaryReaderTests.ColdSwitch();
        BinarySample.Put(s.Image,160,4096);
        foreach (int table in new[] { 5, 10, 19, 20, 21 }) s.Tables[table].Clear();
        s.Data(484, 9, 0x1100); s.Data(420, 0x21e4);
        s.Image[512 + 80] = 0xc3;
        new byte[] { 0x0f, 0x31, 0xc3 }.CopyTo(s.Image, 512 + 144);
        new byte[] { 0x31, 0xc0, 0x83, 0xe9, 1, 0xf7, 0xc1, 0xfa, 0xff, 0xff, 0xff, 0x0f, 0x94, 0xc0, 0xc3 }.CopyTo(s.Image, 512 + 160);
        new byte[] { 0xb8, 3, 0, 0, 0, 0xc3 }.CopyTo(s.Image, 512 + 176);
        s.Image[512 + 192] = 0xc3;
        List<byte> iface = [0x49, 0x89, 0xc8, 0xb9, 0, 0, 0, 0, 0x48, 0x8b, 0x15];
        iface.AddRange(BinarySample.Words(0x2000 + 1824 - (0x10d0 + iface.Count + 4)));
        iface.AddRange([0xe8, 0x60, 0, 0, 0, 0xc3]); iface.ToArray().CopyTo(s.Image, 512 + 208);
        List<byte> virt = [0x48, 0x89, 0xcb, 0x48, 0x8b, 1, 0x48, 0x8b, 0x15];
        virt.AddRange(BinarySample.Words(0x2000 + 1832 - (0x1100 + virt.Count + 4)));
        virt.AddRange([0xff, 0x90, 0x38, 1, 0, 0, 0x48, 0x89, 0xd9, 0x48, 0x8b, 1, 0x48, 0x8b, 0x90, 0x40, 1, 0, 0, 0xff, 0x90, 0x38, 1, 0, 0, 0xc3]); virt.ToArray().CopyTo(s.Image, 512 + 256);
        s.Image[512 + 320] = s.Image[512 + 336] = 0xc3;
        string[] names = ["Dispatch", engine];
        byte[][] assemblies = [main, peer];
        int typeIndex = 0, methodIndex = 0, parameterIndex = 0;
        int[] addresses = [0x1000, 0x1050, 0x1090, 0x10a0, 0x10b0, 0x10c0, 0x10d0, 0x1100, 0x1140, 0x1150, 0];
        for (int image = 0; image < 2; image++)
        {
            using var pe = new PEReader(new MemoryStream(assemblies[image]));
            var reader = pe.GetMetadataReader();
            int module = 2400 + image*64, label = 2560 + image*64;
            s.Pointer(2352 + 8*image, module); s.Pointer(module, label); s.Word(module + 8, (uint)reader.MethodDefinitions.Count); s.Pointer(module + 16, 2800 + methodIndex*8);
            Encoding.UTF8.GetBytes(names[image] + ".dll\0").CopyTo(s.Image, 1024 + label);
            s.Tables[20].AddRange(BinarySample.Words(s.Name(names[image]+".dll"), image, typeIndex, reader.TypeDefinitions.Count - 1, 0, 0, -1, 1, 0, 0));
            s.Tables[21].AddRange(BinarySample.Words(image, 0x20000001, -1, 0, s.Name(names[image]), -1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
            foreach (var handle in reader.TypeDefinitions.Skip(1))
            {
                var t = reader.GetTypeDefinition(handle);
                var methods = t.GetMethods();
                s.Tables[19].AddRange(BinarySample.Words(s.Name(reader.GetString(t.Name)), s.Name(reader.GetString(t.Namespace)), typeIndex+3, -1, typeIndex switch { 0 => 4, 1 => 1, _ => -1 }, -1, -1, (int)t.Attributes, 0, methodIndex, 0, 0, 0, 0, 0, 0, methods.Count, 0, 0, typeIndex == 0 ? 1 : 0, 0, MetadataTokens.GetToken(handle)));
                foreach (var member in methods)
                {
                    var m = reader.GetMethodDefinition(member); string name = reader.GetString(m.Name);
                    var parameters = m.GetParameters(); int pos = methodIndex++;
                    s.Word(2800 + 8*pos, addresses[pos] == 0 ? 0 : BinarySample.Base + (uint)addresses[pos]);
                    s.Tables[5].AddRange(BinarySample.Words(s.Name(name), typeIndex, name == ".ctor" ? 2 : 0, parameters.Count == 0 ? -1 : parameterIndex, name == "Shared" ? 0 : -1, MetadataTokens.GetToken(member), (int)m.Attributes | ((int)m.ImplAttributes << 16), (name == "Route" ? 0 : 65535) | (parameters.Count << 16)));
                    foreach (var p in parameters) { s.Tables[10].AddRange(BinarySample.Words(s.Name(reader.GetString(reader.GetParameter(p).Name)), MetadataTokens.GetToken(p), name == "Guarded" ? 6 : 0)); parameterIndex++; }
                }
                typeIndex++;
            }
        }
        s.Set(21, 8, 0); s.Set(21, 12, 1); s.Tables[23].AddRange(BinarySample.Words(1));
        s.Tables[16].AddRange(BinarySample.Words(5));
        s.Tables[14].AddRange(BinarySample.Words(4, 1, 1, 0)); s.Tables[12].AddRange(BinarySample.Words(0, s.Name("T"), 65535, 0));
        s.Word(16, 0); s.Word(960, 2); s.Pointer(968, 2352);
        s.Word(872, 2); s.Pointer(880, 2016); s.Word(2016, BinarySample.Base + 0x10b0); s.Word(2024, BinarySample.Base + 0x10b0);
        s.Word(144, 2); s.Pointer(152, 640); s.Pointer(640, 672); s.Pointer(648, 688);
        s.Word(672, 1); s.Pointer(680, 704); s.Pointer(704, 3104); s.Word(688, 1); s.Pointer(696, 712); s.Pointer(712, 3120);
        s.Word(160, 2); s.Pointer(168, 768); s.Data(768, 0, 0, 0, 1, 1, 4);
        s.Word(192, 2); s.Pointer(200, 800); s.Data(800, 4, -1, 0, 4, -1, 1);
        s.Word(176, 7); s.Pointer(184, 3000);
        foreach (var (index, kind) in new[] { 8, 28, 1, 18, 18, 18, 13 }.Index()) { int descriptor = 3056 + index*16; s.Pointer(3000 + 8*index, descriptor); s.Data(descriptor, Math.Max(0, index-3), 0, kind << 16); }
        s.Word(208, 3); s.Pointer(216, 3240); s.Word(224, 3); s.Pointer(232, 3272);
        for (int t = 0; t < 3; t++) s.Pointer(3272 + 8*t, 304);
        s.Word(1824, 0x2000000b); s.Word(1832, 0x6000000b);
        s.Version = version;
        if (version is 28 or 29 or 31)
        {
            s.Word(872, 0); s.Word(880, 0);
            s.Word(856, 2); s.Pointer(864, 2016);
        }
        if (version is 29 or 30) s.Data(768, 0, 0, 0, -1, 1, 1, 4, -1);
        if (version is 30 or 31)
            for (int n = methodIndex - 1; n >= 0; n--) s.Tables[5].InsertRange(n * 32 + 12, BinarySample.Words(0));
        File.WriteAllBytes(Path.Combine(root, "dispatch.dll"), s.Image);
        File.WriteAllBytes(Path.Combine(root, "global-metadata.dat"), s.Metadata());
    }

    [Theory]
    [InlineData(27)]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(31)]
    public void CheckGenericLayoutThroughEmit(int version)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Create(root, version);
            string workspace = Path.Combine(root, "work");
            string[] inputs = ["--binary", Path.Combine(root, "dispatch.dll"), "--metadata", Path.Combine(root, "global-metadata.dat"), "--reference", Path.Combine(root, "refs"), "--dummy", Path.Combine(root, "dummy")];
            Assert.Equal(0, Program.Main(["slice", .. inputs, "--method", "Dispatch.dll!0x06000005"]));
            Assert.Equal(2, Program.Main(["lift", .. inputs, "--out", workspace]));
            Assert.Equal(2, Program.Main(["verify", .. inputs, "--out", workspace]));
            var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            Assert.Equal(11, report.Checked);
            Assert.Contains(report.Items, i => i.Method == "Dispatch.dll!0x06000003" && i.Unresolved.Length != 0);
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void CleanRunsKeepIdenticalArtifacts()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string fixture = Environment.GetEnvironmentVariable("CPP2CS_DISPATCH_FIXTURE") ?? root;
            if (Directory.EnumerateFileSystemEntries(fixture).Any()) throw new InvalidOperationException("Select an empty fixture directory.");
            Create(fixture);
            string[] inputs = ["--binary", Path.Combine(fixture,"dispatch.dll"), "--metadata", Path.Combine(fixture,"global-metadata.dat"), "--reference", Path.Combine(fixture,"refs"), "--dummy", Path.Combine(fixture,"dummy")];
            Dictionary<string,string> Run(string workspace)
            {
                Assert.Equal(2, Program.Main(["lift", .. inputs, "--out", workspace, "--tier", "0", "--stats", "--script-identity-map"]));
                Assert.Single(Reports.Load<ScriptIdentityMap>(Path.Combine(workspace,"script-identity-map.json")).Scripts);
                var report = Reports.Load<Report>(Path.Combine(workspace,"needs-review.json"));
                Assert.True(report.LiftRejections!["opaque_handler"] > 0);
                Assert.True(report.Coverage!["opaque_or_incomplete"] > 0);
                Assert.Equal(report.Checked, report.Coverage["paired"] + report.Coverage["unpaired"]);
                string Draft(int token) => File.ReadAllText(Path.Combine(workspace, $"drafts/Dispatch.dll/0x0600000{token}.txt"));
                Assert.Contains("case 38:", Draft(1));
                Assert.Contains("case 1, 2, 5, 6", Draft(4));
                Assert.Contains("IRoute::Route()->System.Int32 slot 0", Draft(7));
                Assert.Contains("Router::Route()->System.Int32 slot 0", Draft(8));
                var router = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(workspace,"src","Dispatch.dll","Router.cs"))).GetRoot();
                foreach (int token in new[] { 2, 3 })
                {
                    var item = Assert.Single(report.Items, r => r.Method == $"Dispatch.dll!0x0600000{token}");
                    var method = router.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == (token == 2 ? "Guarded" : "Opaque"));
                    Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.ThrowStatementSyntax>(Assert.Single(method.Body!.Statements));
                    Assert.NotEmpty(item.Unresolved);
                    Assert.NotNull(item.Draft);
                    Assert.Contains(token == 2 ? "opaque exception handler" : "unresolved native effect", File.ReadAllText(Path.Combine(workspace, item.Draft!)));
                }
                return Directory.GetFiles(workspace, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToDictionary(p => Path.GetRelativePath(workspace,p), p => Reports.Hash(File.ReadAllBytes(p)));
            }
            Assert.Equal(Run(Path.Combine(root,"first")), Run(Path.Combine(root,"second")));
            Assert.Equal(0, Program.Main(["scaffold", .. inputs[..6], "--out", Path.Combine(root,"native")]));
        }
        finally { Directory.Delete(root,true); }
    }
}

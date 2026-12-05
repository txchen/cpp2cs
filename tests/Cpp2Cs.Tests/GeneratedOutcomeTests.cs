using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

public class GeneratedOutcomeTests
{
    [Fact]
    public void CountInlinedLocalFunctionOnceAndKeepItsOwnerOpen()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Small.Create(root, "public static int Read() { return Local(); static int Local() => 1; }");
            var s = new BinarySample();
            using var original = new PEReader(File.OpenRead(Path.Combine(root,"dummy","Sample.dll")));
            var reader = original.GetMetadataReader();
            var handles = reader.MethodDefinitions.ToArray();
            Assert.Equal(2,handles.Length);
            s.Set(19,84,0x02000002); s.Set(19,64,2);
            s.Tables[5].AddRange(s.Tables[5].ToArray()); s.Data(272,8 << 16);
            s.Word(48,2); s.Pointer(56,640);
            foreach (var (n, handle) in handles.Index())
            {
                var method = reader.GetMethodDefinition(handle);
                s.Set(5,n*32,s.Name(reader.GetString(method.Name))); s.Set(5,n*32 + 20,MetadataTokens.GetToken(handle));
                s.Set(5,n*32 + 24,(int)method.Attributes);
                s.Word(640 + n*8,BinarySample.Base + 4096 + (uint)n*16);
                new byte[] { 0xb8, 1, 0, 0, 0, 0xc3 }.CopyTo(s.Image,512 + n*16);
            }
            s.Files((binary,metadata) =>
            {
                string workspace = Path.Combine(root,"work");
                Assert.Equal(2,Program.Main(["lift","--method",Small.Key,"--binary",binary,"--metadata",metadata,"--reference",Path.Combine(root,"refs"),"--dummy",Path.Combine(root,"dummy"),"--out",workspace]));
                var report = Reports.Load<Report>(Path.Combine(workspace,"needs-review.json"));
                Assert.Equal(Small.Key, report.Scope);
                Assert.Equal(2,Program.Main(["verify","--method",Small.Key,"--binary",binary,"--metadata",metadata,"--reference",Path.Combine(root,"refs"),"--dummy",Path.Combine(root,"dummy"),"--out",workspace]));
                Assert.Equal(2,report.Checked); Assert.Equal(0,report.Passed);
                Assert.Equal(2, report.Items.Length);
                foreach (var item in report.Items)
                    Assert.Contains("Pair the regenerated body with " + report.Items.Single(r => r.Method != item.Method).Method + ".",item.Unresolved);
                var script = new ModelRepairTests.Script(messages => messages[1].Text.Contains("generated child", StringComparison.Ordinal) ? "{ return 1; }" : throw new InvalidOperationException());
                Assert.Equal(2, Program.Execute(["lift", "--tier", "2", "--chat-client", "script", "--model", "test", "--method", Small.Key, "--binary", binary, "--metadata", metadata, "--reference", Path.Combine(root, "refs"), "--dummy", Path.Combine(root, "dummy"), "--out", workspace], _ => new(script, "family")));
                Assert.Equal(2, script.Calls);
                Assert.Equal(2, Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Items.Single(i => i.Method == Small.Key).Attempts);
                return 0;
            });
        }
        finally { Directory.Delete(root,true); }
    }
}

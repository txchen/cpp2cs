using Xunit;

namespace Cpp2Cs.Tests;

public class ScaleTests
{
    static void Create(string root)
    {
        const int types = 300, methods = types * 10, code = 66560;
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
        s.Word(48, methods); s.Pointer(56, 1024);
        s.Word(176, types + 2); s.Pointer(184, 26000);
        s.Pointer(26000, 264); s.Data(264, 0, 0, 8 << 16);
        s.Pointer(26008, 384);
        s.Word(208, types); s.Pointer(216, 35000);
        s.Word(224, types); s.Pointer(232, 38000);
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

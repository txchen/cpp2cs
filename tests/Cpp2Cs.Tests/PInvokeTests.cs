using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed class PInvokeTests
{
    const string Module = "sample_native.dll", Entry = "read_value";
    const int ModuleRva = 8192 + 2800, EntryRva = 8192 + 2850;
    const int ResolverRva = 0x1100, ErrorRva = 0x1120;

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void DecodeOnlyTheWin64ResolverArgumentAndIdentifyLastError(bool lastError, bool wrongRegister, bool cached)
    {
        var sample = Stub(lastError, wrongRegister, cached);
        sample.Read((image, metadata) =>
        {
            var registration = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, registration);
            var import = runtime.PInvoke(0);
            if (wrongRegister)
            {
                Assert.Null(import);
                Assert.Contains("P/Invoke metadata is unresolved", Slice.Render(image, metadata, registration, runtime, Small.Key));
                byte[] emitted = NativeAssembly.Emit(metadata.Images[0], metadata, runtime, out string[] unresolved);
                Assert.Equal([Small.Key], unresolved);
                using var emittedPe = new PEReader(new MemoryStream(emitted));
                var emittedReader = emittedPe.GetMetadataReader();
                var emittedMethod = emittedReader.GetMethodDefinition(Assert.Single(emittedReader.MethodDefinitions));
                Assert.False(emittedMethod.Attributes.HasFlag(MethodAttributes.PinvokeImpl));
                Assert.NotEqual(0, emittedMethod.RelativeVirtualAddress);
            }
            else Assert.Equal(new PInvokeInfo(Module, Entry, CallingConvention.Cdecl, CharSet.Unicode, lastError) { ExactSpelling = true }, import);
            return 0;
        });
    }

    [Theory]
    [InlineData("jump-to-return", false)]
    [InlineData("unknown-helper", null)]
    [InlineData("long-epilogue", null)]
    [InlineData("bss", true)]
    [InlineData("tls-import", true)]
    [InlineData("tls-import-clobbered", null)]
    [InlineData("tls-import-wrong-api", null)]
    [InlineData("tls-cleared", null)]
    [InlineData("tls-may-clear", null)]
    [InlineData("tls-preserved-on-both-exits", true)]
    [InlineData("caller-overwrites-tls", null)]
    public void DistinguishLastErrorEvidenceFromMissingEvidence(string variant, bool? expected)
    {
        var sample = Stub(true, false, cached: variant == "bss", variant: variant);
        sample.Read((image, metadata) =>
        {
            var registration = Registrations.Find(image, metadata);
            var import = new RuntimeTypes(image, metadata, registration).PInvoke(0);
            Assert.NotNull(import);
            Assert.Equal(expected, (bool?)import.SetLastError);
            return 0;
        });
    }

    [Fact]
    public void SurfaceImportInInspectSliceDummyAndScaffold()
    {
        var sample = Stub(true, false);
        sample.Read((image, metadata) =>
        {
            var registration = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, registration);
            Assert.Contains($"P/Invoke \"{Module}\"!\"{Entry}\"", Native.Inspect(image, metadata, registration, runtime, "Sample.dll"));
            Assert.Contains("SetLastError=True", Slice.Render(image, metadata, registration, runtime, Small.Key));
            return 0;
        });
        sample.Files((image, metadata) =>
        {
            string folder = Path.GetDirectoryName(image)!;
            string output = Path.Combine(folder, "dummy");
            string workspace = Path.Combine(folder, "scaffold");
            string references = References(folder);
            string[] common = ["--binary", image, "--metadata", metadata, "--assembly", "Sample.dll"];
            Assert.Equal(0, Program.Main(["dummy", .. common, "--out", output]));
            CheckImport(Path.Combine(output, "Sample.dll"));
            Assert.Equal(0, Program.Main(["scaffold", .. common, "--reference", references, "--out", workspace]));
            string source = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories)));
            Assert.Contains($"DllImport(\"{Module}\"", source);
            Assert.Contains("SetLastError = true", source);
            Assert.Contains("extern", source);
            CheckImport(Path.Combine(workspace, "build", "Sample.dll"));
            return 0;
        });
    }

    [Fact]
    public void EmitDummyWithUnresolvedImportAndRecordExplicitStatus()
    {
        Stub(true, false, variant: "unknown-helper").Files((image, metadata) =>
        {
            string folder = Path.GetDirectoryName(image)!;
            string output = Path.Combine(folder, "dummy");
            Assert.Equal(0, Program.Main(["dummy", "--binary", image, "--metadata", metadata, "--out", output]));
            Assert.True(File.Exists(Path.Combine(output, "Sample.dll")));
            string unresolvedPath = Path.Combine(output, "unresolved-pinvokes.json");
            Assert.True(File.Exists(unresolvedPath));
            using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(unresolvedPath)))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("unresolved-pinvoke", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
                Assert.Equal([Small.Key], doc.RootElement.GetProperty("methods").EnumerateArray().Select(e => e.GetString()!).ToArray());
            }
            using (var dummyFile = new PEReader(File.OpenRead(Path.Combine(output, "Sample.dll"))))
            {
                var dummyReader = dummyFile.GetMetadataReader();
                var dummyMethod = dummyReader.GetMethodDefinition(Assert.Single(dummyReader.MethodDefinitions));
                Assert.False(dummyMethod.Attributes.HasFlag(MethodAttributes.PinvokeImpl));
                Assert.NotEqual(0, dummyMethod.RelativeVirtualAddress);
            }
            string workspace = Path.Combine(folder, "scaffold");
            Assert.Equal(0, Program.Main(["scaffold", "--binary", image, "--metadata", metadata, "--assembly", "Sample.dll",
                "--reference", References(folder), "--out", workspace]));
            var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            Assert.Contains(report.Items, item => item.Method == Small.Key && item.Unresolved.Contains("Recover the P/Invoke import metadata."));
            using var file = new PEReader(File.OpenRead(Path.Combine(workspace, "build", "Sample.dll")));
            var reader = file.GetMetadataReader();
            var method = reader.GetMethodDefinition(Assert.Single(reader.MethodDefinitions));
            Assert.False(method.Attributes.HasFlag(MethodAttributes.PinvokeImpl));
            Assert.NotEqual(0, method.RelativeVirtualAddress);
            return 0;
        });
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("unknown-helper", true)]
    [InlineData("wrong-register", false)]
    public void CompareSuppliedDummyAgainstAvailableNativeEvidence(string variant, bool conflicts)
    {
        var native = Stub(true, variant == "wrong-register", variant: variant);
        var supplied = Stub(false, false, module: "different.dll", entry: "different_entry");
        native.Files((image, metadata) => supplied.Files((dummyImage, dummyMetadata) =>
        {
            string folder = Path.GetDirectoryName(image)!;
            string dummy = Path.Combine(folder, "dummy"), workspace = Path.Combine(folder, "scaffold");
            Assert.Equal(0, Program.Main(["dummy", "--binary", dummyImage, "--metadata", dummyMetadata, "--assembly", "Sample.dll", "--out", dummy]));
            string[] options = ["--binary", image, "--metadata", metadata, "--assembly", "Sample.dll",
                "--reference", References(folder), "--dummy", dummy, "--out", workspace];
            Assert.Equal(0, Program.Main(["scaffold", .. options]));
            string source = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories)));
            if (!conflicts)
            {
                Assert.Contains("different_entry", source);
                Assert.DoesNotContain("conflicts with native evidence", File.ReadAllText(Path.Combine(workspace, "needs-review.json")));
            }
            else
            {
                Assert.DoesNotContain("different_entry", source);
                if (variant.Length == 0) Assert.Contains(Entry, source);
                Assert.Equal(2, Program.Main(["verify", .. options]));
                Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
                var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
                Assert.Contains(report.Items, item => item.Method == Small.Key &&
                    item.Unresolved.Any(evidence => evidence.Contains("conflicts with native evidence", StringComparison.Ordinal)));
            }
            return 0;
        }));
    }

    [Fact]
    public void EmitSortedImportRowsReuseModulesAndRecompileEscapedNames()
    {
        const string secondModule = "sample\\other.dll", secondEntry = "decode\"value";
        var sample = Stub(false, false);
        var prototype = sample.Tables[5].Take(32).ToArray();
        for (int method = 1; method <= 3; method++)
        {
            sample.Tables[5].InsertRange(method * 32, prototype);
            sample.Set(5, method * 32, sample.Name($"Read{method}"));
            sample.Set(5, method * 32 + 20, 0x06000001 + method);
        }
        sample.Set(5, 3 * 32 + 24, (int)(MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig));
        sample.Set(19, 64, 4);
        for (int index = 1; index < sample.Tables[19].Count / 88; index++)
        {
            int field = index * 88 + 36;
            sample.Set(19, field, BinarySample.Int(sample.Tables[19].ToArray(), field) + 3);
        }
        const int secondRva = 0x1060, thirdRva = 0x1120;
        sample.Word(48, 4);
        sample.Pointer(56, 3088);
        sample.Word(3088, BinarySample.Base + 4096);
        sample.Word(3096, BinarySample.Base + secondRva);
        sample.Word(3104, BinarySample.Base + thirdRva);
        sample.Word(3112, BinarySample.Base + 4096);
        WriteStub(sample, secondRva, ModuleRva, Module, 8192 + 2930, "read_next");
        WriteStub(sample, thirdRva, 8192 + 2960, secondModule, 8192 + 3020, secondEntry);
        sample.Files((image, metadata) =>
        {
            string folder = Path.GetDirectoryName(image)!;
            string dummy = Path.Combine(folder, "dummy"), workspace = Path.Combine(folder, "scaffold");
            string[] options = ["--binary", image, "--metadata", metadata, "--assembly", "Sample.dll"];
            Assert.Equal(0, Program.Main(["dummy", .. options, "--out", dummy]));
            Assert.Equal(0, Program.Main(["scaffold", .. options, "--out", workspace, "--reference", References(folder)]));
            foreach (string path in new[] { Path.Combine(dummy, "Sample.dll"), Path.Combine(workspace, "build", "Sample.dll") })
            {
                using var file = new PEReader(File.OpenRead(path));
                var reader = file.GetMetadataReader();
                Assert.Equal(3, reader.GetTableRowCount(TableIndex.ImplMap));
                Assert.Equal(2, reader.GetTableRowCount(TableIndex.ModuleRef));
                var methods = reader.MethodDefinitions.Select(reader.GetMethodDefinition).ToArray();
                Assert.Equal(4, methods.Length);
                Assert.All(methods[..3], method =>
                {
                    Assert.True(method.Attributes.HasFlag(MethodAttributes.PinvokeImpl));
                    Assert.Equal(0, method.RelativeVirtualAddress);
                    Assert.False(method.GetImport().Module.IsNil);
                });
                Assert.False(methods[3].Attributes.HasFlag(MethodAttributes.PinvokeImpl));
                Assert.True(methods[3].GetImport().Module.IsNil);
                var imports = methods[..3].Select(method => method.GetImport()).ToArray();
                Assert.Equal(imports[0].Module, imports[1].Module);
                Assert.NotEqual(imports[1].Module, imports[2].Module);
                Assert.Equal([Module, Module, secondModule],
                    imports.Select(import => reader.GetString(reader.GetModuleReference(import.Module).Name)));
                Assert.Equal([Entry, "read_next", secondEntry], imports.Select(import => reader.GetString(import.Name)));
                int offset = reader.GetTableMetadataOffset(TableIndex.ImplMap), stride = reader.GetTableRowSize(TableIndex.ImplMap);
                Assert.Equal([3, 5, 7], Enumerable.Range(0, 3).Select(i =>
                    (int)file.GetMetadata().GetReader(offset + i * stride + 2, 2).ReadUInt16()));
            }
            return 0;
        });
    }

    static string References(string folder)
    {
        string references = Directory.CreateDirectory(Path.Combine(folder, "reference")).FullName;
        string core = typeof(object).Assembly.Location;
        File.Copy(core, Path.Combine(references, Path.GetFileName(core)));
        return references;
    }

    static void CheckImport(string path)
    {
        using var file = new PEReader(File.OpenRead(path));
        var metadata = file.GetMetadataReader();
        var method = metadata.GetMethodDefinition(Assert.Single(metadata.MethodDefinitions));
        Assert.Equal(0, method.RelativeVirtualAddress);
        var import = method.GetImport();
        Assert.Equal(Module, metadata.GetString(metadata.GetModuleReference(import.Module).Name));
        Assert.Equal(Entry, metadata.GetString(import.Name));
        Assert.Equal(MethodImportAttributes.CallingConventionCDecl | MethodImportAttributes.CharSetUnicode |
            MethodImportAttributes.ExactSpelling | MethodImportAttributes.SetLastError, import.Attributes);
    }

    static BinarySample Stub(bool lastError, bool wrongRegister, bool cached = false, string variant = "",
        string module = Module, string entry = Entry)
    {
        var sample = NativeCoreCliTests.Create();
        const string core = "System.Private.CoreLib";
        sample.Set(20, 40, sample.Name(core + ".dll"));
        sample.Set(21, 80, sample.Name(core));
        Encoding.ASCII.GetBytes(core + ".dll\0").CopyTo(sample.Image, 1024 + 600);
        sample.Set(5, 24, (int)(MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.PinvokeImpl) |
            (int)MethodImplAttributes.PreserveSig << 16);
        const int cache = 0x4000;
        if (cached)
        {
            byte[] image = sample.Image;
            Array.Resize(ref image, image.Length + 512);
            sample.Image = image;
            BinarySample.Put(image, 134, 3);
            BinarySample.Put(image, 152 + 56, 0x5000);
            (variant == "bss" ? ".bss"u8 : ".data"u8).CopyTo(image.AsSpan(472));
            BinarySample.Words(512, cache, variant == "bss" ? 0 : 512, variant == "bss" ? 0 : 5120).CopyTo(image, 480);
            BinarySample.Put(image, 508, unchecked((int)0xc0000040));
        }
        WriteStub(sample, 4096, ModuleRva, module, EntryRva, entry, lastError, wrongRegister, cached, variant);
        sample.Image[512 + ResolverRva - 4096] = 0xc3;
        byte[] tlsStore = [0x65, 0x8b, 0x04, 0x25, 0x68, 0, 0, 0, 0x65, 0x48, 0x8b, 0x14, 0x25, 0x58, 0, 0, 0,
            0x8b, 0x0d, 0x3e, 0x1a, 0, 0, 0x48, 0x8b, 0x14, 0xca, 0x89, 0x42, 0x10];
        byte[] clearTls = [0xc7, 0x42, 0x10, 0, 0, 0, 0];
        byte[] store = variant switch
        {
            "jump-to-return" => [0x65, 0x8b, 0x04, 0x25, 0x68, 0, 0, 0, 0x8b, 0xc8, 0xe9, 0, 0, 0, 0, 0xc3],
            "unknown-helper" => [0xff, 0xd2, 0xc3],
            "tls-import" or "tls-import-clobbered" or "tls-import-wrong-api" => ImportedTlsStore(sample, variant),
            "tls-cleared" => [.. tlsStore, .. clearTls, 0xc3],
            "tls-may-clear" => [.. tlsStore, 0x85, 0xc0, 0x74, 0x01, 0xc3, .. clearTls, 0xc3],
            "tls-preserved-on-both-exits" => [.. tlsStore, 0x85, 0xc0, 0x74, 0x01, 0xc3, 0xc3],
            _ => [.. tlsStore, 0xc3]
        };
        store.CopyTo(sample.Image, 512 + ErrorRva - 4096);
        return sample;
    }

    static void AddRelative(List<byte> code, int rva, int target, params byte[] opcode)
    {
        code.AddRange(opcode);
        code.AddRange(BinarySample.Words(target - (rva + code.Count + 4)));
    }

    static byte[] ImportedTlsStore(BinarySample sample, string variant)
    {
        const int data = 0x2000, slots = data + 2664, thunk = 0x11c0;
        BinarySample.Words(data + 2600, 40).CopyTo(sample.Image, 152 + 120);
        sample.Data(2600, slots - 8, 0, 0, data + 2640, slots - 8);
        "kernel32.dll\0"u8.CopyTo(sample.Image.AsSpan(1024 + 2640));
        sample.Word(2656, data + 4090);
        "Get\0"u8.CopyTo(sample.Image.AsSpan(1024 + 4092));
        sample.Word(2664, data + 2688);
        sample.Word(2672, data + 2712);
        "GetLastError\0"u8.CopyTo(sample.Image.AsSpan(1024 + 2690));
        (variant == "tls-import-wrong-api" ? "TlsSetValue\0"u8 : "TlsGetValue\0"u8).CopyTo(sample.Image.AsSpan(1024 + 2714));
        byte[] jump = [0xff, 0x25, .. BinarySample.Words(slots - (thunk + 6))];
        jump.CopyTo(sample.Image, 512 + thunk - 4096);

        List<byte> code = [0x48, 0x89, 0x5c, 0x24, 8, 0x48, 0x83, 0xec, 0x28];
        void Relative(int target, params byte[] opcode) => AddRelative(code, ErrorRva, target, opcode);
        Relative(thunk, 0xe8);
        code.AddRange([0x8b, 0xf8]);
        Relative(data + 2752, 0x8b, 0x1d);
        code.AddRange([0x0f, 0xb7, 0xeb, 0xc1, 0xeb, 16]);
        Relative(data + 2760, 0x8b, 0x0d);
        Relative(slots + 8, 0xff, 0x15);
        code.AddRange([0x48, 0x8b, 0xf0, 0x48, 0x85, 0xc0, 0x75, 6]);
        Relative(slots, 0xff, 0x15);
        if (variant == "tls-import-clobbered") code.AddRange([0x33, 0xff]);
        return [.. code, 0x48, 0x8b, 0x04, 0xde, 0x48, 0x8b, 0x14, 0xe8, 0x89, 0x3a,
            0x48, 0x83, 0xc4, 0x28, 0x48, 0x8b, 0x5c, 0x24, 8, 0xc3];
    }

    static void WriteStub(BinarySample sample, int rva, int moduleRva, string module, int entryRva, string entry,
        bool lastError = false, bool wrongRegister = false, bool cached = false, string variant = "")
    {
        Encoding.Unicode.GetBytes(module + "\0").CopyTo(sample.Image, 1024 + moduleRva - 8192);
        Encoding.UTF8.GetBytes(entry + "\0").CopyTo(sample.Image, 1024 + entryRva - 8192);
        const int cache = 0x4000;
        List<byte> code = [0x48, 0x83, 0xec, 0x58];
        void Relative(int target, params byte[] opcode) => AddRelative(code, rva, target, opcode);
        int skipResolver = 0;
        if (cached)
        {
            Relative(cache - 1, 0x48, 0x83, 0x3d);
            code.AddRange([0, 0x75, 0]);
            skipResolver = code.Count - 1;
        }
        Relative(moduleRva, 0x48, 0x8d, 0x05);
        code.AddRange([0x48, 0x89, 0x44, 0x24, 0x20, 0x48, 0xc7, 0x44, 0x24, 0x28, (byte)module.Length, 0, 0, 0]);
        Relative(entryRva, 0x48, 0x8d, 0x05);
        code.AddRange([0x48, 0x89, 0x44, 0x24, 0x30, 0x48, 0xc7, 0x44, 0x24, 0x38, (byte)Encoding.UTF8.GetByteCount(entry), 0, 0, 0]);
        code.AddRange([0x48, 0xc7, 0x44, 0x24, 0x40, 1, 0, 0, 0, 0xc7, 0x44, 0x24, 0x44, 1, 0, 0, 0]);
        code.AddRange([0x48, 0xc7, 0x44, 0x24, 0x48, 0, 0, 0, 0, 0xc6, 0x44, 0x24, 0x4c, 1]);
        code.AddRange([0x48, 0x8d, wrongRegister ? (byte)0x54 : (byte)0x4c, 0x24, 0x20]);
        Relative(ResolverRva, 0xe8);
        if (cached)
        {
            Relative(cache, 0x48, 0x89, 0x05);
            code[skipResolver] = (byte)(code.Count - skipResolver - 1);
            Relative(cache, 0xff, 0x15);
        }
        else code.AddRange([0xff, 0xd0]);
        if (lastError && variant != "long-epilogue") Relative(ErrorRva, 0xe8);
        if (variant == "caller-overwrites-tls") code.AddRange([0xc7, 0x42, 0x10, 0, 0, 0, 0]);
        if (variant == "long-epilogue") code.AddRange(Enumerable.Repeat((byte)0x90, 40));
        code.AddRange([0x48, 0x83, 0xc4, 0x58, 0xc3]);
        code.CopyTo(sample.Image, 512 + rva - 4096);
    }
}

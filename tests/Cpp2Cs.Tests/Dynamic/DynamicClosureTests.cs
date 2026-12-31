using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public class DynamicClosureTests
{
    const uint Ret = 0xd65f03c0, Save = 0xaa1e03ef, Restore = 0xaa0f03fe;
    const string Owner = "DoubleConstReturnSample";

    static void Check(DynamicSample sample, string? path = null)
    {
        var report = sample.Run(path == null ? 0 : 2, "--require-coverage", "--cases", "25");
        var row = report.GetProperty("methods")[0];
        Assert.Equal(path == null ? "passed" : "mismatched", row.GetProperty("status").GetString());
        if (path != null) Assert.Equal(path, row.GetProperty("counterexample").GetProperty("path").GetString());
    }

    static void All(DynamicSample sample, string? path, string win, params uint[] arm)
    {
        sample.Code(win);
        Check(sample, path);
        foreach (bool mach in new[] { false, true })
        {
            sample.Arm(mach, arm);
            Check(sample, path);
        }
    }

    static void Skip(DynamicSample sample, string reason)
    {
        var report = sample.Run(2, "--classify-only", "--require-coverage");
        Assert.Equal("skipped:" + reason, report.GetProperty("methods")[0].GetProperty("status").GetString());
    }

    [Fact]
    public void CheckConstructorsAndModuleInitializersBeforeBinding()
    {
        using var stub = new DynamicSample(17, "Vector2", "=> new Vector2(x.X);",
            "public struct Vector2 { public float X, Y; public Vector2(float x) => throw new System.NotImplementedException(); }");
        stub.Code("4889C8C3");
        Skip(stub, "managed_stub");
        using var global = new DynamicSample(17, "Vector2", "=> new Vector2(x.X);",
            "public struct Vector2 { public float X, Y; static float count; public Vector2(float x) { count = x; } }");
        global.Code("4889C8C3");
        Skip(global, "global_access");
        using var module = new DynamicSample(8, "int", "=> x;",
            "static class Init { [System.Runtime.CompilerServices.ModuleInitializer] internal static void Run() => throw new System.Exception(); }");
        module.Code("89C8C3");
        Skip(module, "module_initializer");
    }

    [Fact]
    public void ExtensionlessImageMatchesModuleAndValueType()
    {
        using var sample = new DynamicSample(17, "Vector2", "=> x;", "public struct Vector2 { public float X, Y; }");
        sample.Code("4889C8C3");
        sample.Native.Set(20, 0, sample.Native.Name("Sample"));
        sample.Native.Image[1024 + 86] = 0;
        Assert.Equal(1, sample.Run(0, "--classify-only").GetProperty("eligible").GetInt32());
    }

    [UnicornFact]
    public void LoadDummyForManagedBaseType()
    {
        using var sample = new DynamicSample(8, "int", "", fullSource:
            $"public class {Owner} : HelperBase {{ public static int Read(int x) => x; }}",
            dummy: "public class HelperBase { }");
        sample.Code("89C8C3");
        Assert.Equal(1, sample.Run(0, "--dummy", sample.Dummies, "--require-coverage").GetProperty("passed").GetInt32());
    }

    [Fact]
    public void PreferLoadableDummyOverSynthesisForReferenceOnlyDependency()
    {
        using var reference = new DynamicSample(8, "int", "", fullSource:
            "[assembly: System.Runtime.CompilerServices.ReferenceAssembly] public class Placeholder { }");
        using var dummy = new DynamicSample(8, "int", "", fullSource: "public class DummyType { }");
        Directory.CreateDirectory(reference.Dummies);
        NativeCoreCliTests.Create().Read((image, metadata) =>
        {
            var types = new RuntimeTypes(image, metadata, Registrations.Find(image, metadata));
            using var runner = new ManagedRunner(reference.Dummies, null, [reference.Candidate], [dummy.Candidate],
                metadata, types, []);
            Assert.NotNull(runner.LoadFromAssemblyName(new("Sample")).GetType("DummyType"));
            return 0;
        });
    }

    [Fact]
    public void SynthesizeAbsentOrReferenceOnlyDependency()
    {
        using var sample = new DynamicSample(8, "int", "", fullSource:
            "[assembly: System.Runtime.CompilerServices.ReferenceAssembly] public class Placeholder { }");
        Directory.CreateDirectory(sample.Dummies);
        NativeCoreCliTests.Create().Read((image, metadata) =>
        {
            var types = new RuntimeTypes(image, metadata, Registrations.Find(image, metadata));
            foreach (bool reference in new[] { false, true })
            {
                using var runner = new ManagedRunner(sample.Dummies, null, reference ? [sample.Candidate] : [], [],
                    metadata, types, []);
                var assembly = runner.LoadFromAssemblyName(new("Sample"));
                Assert.NotNull(assembly.GetType(Owner));
                Assert.Null(assembly.GetType("Placeholder"));
            }
            return 0;
        });
    }

    static Span<byte> MachSymbol(DynamicSample sample, int index)
    {
        var bytes = sample.Native.Image;
        int table = BinarySample.Int(bytes, 176 + 8);
        return bytes.AsSpan(table + index * 16, 16);
    }

    [Fact]
    public void ResolvePrivateMachSymbolsOnlyAtUnambiguousSectionAddresses()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        sample.Arm(true, Save, 0x9400003f, Restore, Ret);
        const string helper = "SZArrayNew";
        sample.Symbols(helper, helper, "NoSection", "Zero", "Conflict", "Conflict");
        MachSymbol(sample, 0)[4] = 0x1e;
        MachSymbol(sample, 1)[4] = 0x1e;
        MachSymbol(sample, 0)[8..].CopyTo(MachSymbol(sample, 1)[8..]);
        MachSymbol(sample, 2)[5] = 0;
        MachSymbol(sample, 3)[8..].Clear();
        sample.Native.Files((path, _) =>
        {
            using var file = new MappedFile(path);
            var image = new MachOImage(file);
            Assert.Equal(BinarySample.Base + 4352, image.TryResolveSymbol(helper));
            Assert.Null(image.TryResolveSymbol("NoSection"));
            Assert.False(image.Symbols.ContainsKey("Zero"));
            Assert.Null(image.TryResolveSymbol("Conflict"));
            return 0;
        });
        sample.Symbols("il2cpp_domain_get");
        MachSymbol(sample, 0)[4] = 0x1e;
        Skip(sample, "runtime_metadata");
    }

    [Fact]
    public void MachDataCanExtendBeyondFileBytes()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        sample.Arm(true, Ret);
        BinarySample.Put(sample.Native.Image, 104 + 32, 8192);
        sample.Native.Image[^1] = 12;
        sample.Native.Files((path, _) =>
        {
            using var file = new MappedFile(path);
            var image = new MachOImage(file);
            ulong end = BinarySample.Base + 12288;
            Assert.Equal(12UL, image.Word(end - 1));
            Assert.Equal(0UL, image.Word(end + 4088));
            Assert.Throws<InvalidDataException>(() => image.Word(end + 4089));
            Assert.Throws<InvalidDataException>(() => image.Read(end, 1, SectionCharacteristics.MemRead, true));
            return 0;
        });
    }

    [UnicornFact]
    public void DarwinSignExtendsBeforeCalleeReadsW()
    {
        using var sample = new DynamicSample(4, "sbyte", "", fullSource:
            $"public static class {Owner} {{ public static int Read(sbyte x) => x; }}");
        sample.Native.Word(176, 4);
        sample.Native.Pointer(360, 416);
        sample.Native.Data(416, 0, 0, 0x80000);
        sample.Native.Set(5, 8, 3);
        sample.Arm(true, Ret);
        Check(sample);
    }

    [UnicornFact]
    public void FollowInternalCallsOnBothSides()
    {
        foreach (bool bug in new[] { false, true })
        {
            using var sample = new DynamicSample(8, "int", "=> Helper.Adjust(x);",
                $"static class Helper {{ public static int Adjust(int x) => x + {(bug ? 2 : 1)}; }}");
            All(sample, bug ? "return" : null, "E801000000C38D4101C3", Save, 0x94000003, Restore, Ret, 0x11000400, Ret);
        }
    }

    [Fact]
    public void RejectUnresolvedCallsCyclesAndUnsafeCallees()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        sample.Code("E8FB000000C3");
        sample.Symbols("il2cpp_resolve_icall");
        Skip(sample, "icall");
        sample.Symbols("il2cpp_domain_get");
        Skip(sample, "runtime_metadata");
        sample.Code("E8FBFF0000C3");
        Skip(sample, "external_call");
        sample.Code("FFD0C3");
        Skip(sample, "external_call");
        sample.Code("E801000000C30F05C3");
        Skip(sample, "unsupported_instruction");
        sample.Code("E8030000000F05C3C3");
        Skip(sample, "unsupported_instruction");
        sample.Code(string.Concat(Enumerable.Repeat("E801000000C3", 9)) + "C3");
        Skip(sample, "call_depth_exceeded");
        sample.Arm(false, 0x94000000, Ret);
        Skip(sample, "call_depth_exceeded");
        sample.Arm(false, 0x94000002, Ret, 0xd4000001);
        Skip(sample, "unsupported_instruction");
        sample.Arm(false, 0x94000040, Ret);
        sample.Symbols("il2cpp_resolve_icall");
        Skip(sample, "icall");
        sample.Arm(true, 0x94000100, Ret);
        Skip(sample, "external_call");
        sample.Arm(true, [.. Enumerable.Repeat(new uint[] { 0x94000002, Ret }, 9).SelectMany(x => x), Ret]);
        Skip(sample, "call_depth_exceeded");
        using var managed = new DynamicSample(8, "int", "=> Read(x);");
        managed.Code("89C8C3");
        Skip(managed, "call_depth_exceeded");
        string chain = string.Concat(Enumerable.Range(0, 9).Select(i =>
            $"public static int M{i}(int x) => {(i == 8 ? "x" : $"M{i + 1}(x)")};"));
        using var deep = new DynamicSample(8, "int", "=> Helper.M0(x);", $"static class Helper {{ {chain} }}");
        deep.Code("89C8C3");
        Skip(deep, "call_depth_exceeded");
        using var stub = new DynamicSample(8, "int", "=> Helper.Read(x);",
            "static class Helper { public static int Read(int x) => throw new System.NotImplementedException(); }");
        stub.Code("89C8C3");
        Skip(stub, "managed_stub");
    }

    [UnicornFact]
    public void ObserveStructAndObjectReceiversAfterVoidReturn()
    {
        foreach (bool value in new[] { true, false })
        foreach (bool bug in new[] { false, true })
        {
            using var sample = new DynamicSample(8, "int", "", fullSource:
                $"public {(value ? "struct" : "class")} {Owner} {{ public int X; public void Read(int x) => X = x{(bug ? " + 1" : "")}; }}");
            sample.Owner(value, true, true);
            All(sample, bug ? "this.X" : null, value ? "8911C3" : "895110C3", value ? 0xb9000001u : 0xb9001001u, Ret);
        }
    }

    [UnicornFact]
    public void ObserveObjectArgumentAndReturn()
    {
        foreach (bool bug in new[] { false, true })
        {
            using var sample = new DynamicSample(0x12, Owner, "", fullSource:
                $"public class {Owner} {{ public int X; public static {Owner} Read({Owner} x) {{ if (x != null) x.X += {(bug ? 2 : 1)}; return x; }} }}");
            sample.Owner(false, false, false);
            All(sample, bug ? "return.X" : null, "4889C84885C97403FF4110C3", 0xb4000080, 0xb9401002, 0x11000442, 0xb9001002, Ret);
        }
    }

    [UnicornFact]
    public void ObserveNestedPocoMutationAndRejectRecursiveLayout()
    {
        foreach (bool bug in new[] { false, true })
        {
            using var sample = new DynamicSample(0x12, Owner, "", fullSource:
                $"public class Child {{ public int Y; }} public class {Owner} {{ public Child X; public static void Read({Owner} x) {{ if (x != null && x.X != null) x.X.Y += {(bug ? 2 : 1)}; }} }}");
            sample.Owner(false, false, true);
            var data = sample.Native;
            data.Tables[19].AddRange(BinarySample.Words(data.Name("Child"), 0, 5, -1, 2, -1, -1, 1, 1, 1, 0, 0,
                0, 0, 0, 0, 0, 1, 0, 0, 0, 0x02000002));
            data.Set(20, 12, 2);
            data.Set(11, 4, 5);
            data.Tables[11].AddRange(BinarySample.Words(data.Name("Y"), 3, 0x04000002));
            data.Word(176, 6);
            data.Pointer(680, 448);
            data.Data(448, 1, 0, 0x120000);
            data.Word(208, 2);
            data.Pointer(216, 720);
            data.Pointer(720, 512);
            data.Pointer(728, 512);
            data.Word(224, 2);
            data.Pointer(232, 736);
            data.Pointer(736, 304);
            data.Pointer(744, 304);
            All(sample, bug ? "arg[0].X.Y" : null, "4885C9740C488B49104885C97403FF4110C3",
                0xb40000c0, 0xf9400800, 0xb4000080, 0xb9401002, 0x11000442, 0xb9001002, Ret);
            data.Set(11, 4, 1);
            Skip(sample, "object_depth_exceeded");
        }
    }

    [UnicornFact]
    public void ObserveRefArgument()
    {
        foreach (bool bug in new[] { false, true })
        {
            using var sample = new DynamicSample(8, "int", "", fullSource:
                $"public static class {Owner} {{ public static void Read(ref int x) => x += {(bug ? 2 : 1)}; }}");
            sample.Native.Word(176, 4);
            sample.Native.Pointer(360, 416);
            sample.Native.Data(416, 0, 0, 0x10000);
            sample.Native.Data(272, 0x40080000);
            sample.Native.Set(5, 8, 3);
            All(sample, bug ? "arg[0]" : null, "FF01C3", 0xb9400001, 0x11000421, 0xb9000001, Ret);
        }
    }

    [UnicornFact]
    public void HeapAlignsClearsAndEnforcesLimits()
    {
        var sample = new BinarySample();
        sample.Read((image, _) =>
        {
            using var api = new Unicorn(null);
            using var guest = new Sandbox(api, image);
            var heap = new GuestHeap(guest);
            ulong first = heap.Allocate(1);
            Assert.Equal(0UL, first % 16);
            Assert.Equal(first + 16, heap.Allocate(4));
            guest.WriteMemory(first, [1, 2, 3]);
            heap.Reset();
            Assert.Equal(first, heap.Allocate(GuestHeap.Capacity));
            Assert.Equal(0UL, guest.Word(first));
            Assert.Throws<InvalidOperationException>(() => heap.Allocate(1));
            Assert.Throws<InvalidOperationException>(() => guest.Word(first - 8));
            Assert.Throws<InvalidOperationException>(() => guest.Word(first + GuestHeap.Capacity));
            return 0;
        });
    }

    [UnicornFact]
    public void InvalidAllocationStopsAtHook()
    {
        using var sample = new DynamicSample(0x1d, "int[]", "=> x;");
        sample.ArrayOf(8);
        sample.Native.Word(768, 0x20000001);
        sample.Code("488B0DF9120000BAFFFFFFFFE8EF000000C3");
        sample.Symbols("il2cpp_array_new_specific");
        var report = sample.Run(2);
        Assert.Contains("length", report.GetProperty("methods")[0].GetProperty("error").GetString());
        sample.Arm(false, Save, 0x9400003f, Restore, Ret);
        sample.Symbols("il2cpp_object_new");
        report = sample.Run(2);
        Assert.Contains("Unknown guest class", report.GetProperty("methods")[0].GetProperty("error").GetString());
    }

    [UnicornFact]
    public void ObserveArrayWritesEvenWhenResultIsNull()
    {
        foreach (bool single in new[] { false, true })
        foreach (bool bug in new[] { false, true })
        {
            using var sample = new DynamicSample(0x1d, single ? "float[]" : "int[]",
                $"{{ if (x != null && x.Length != 0) x[0] = {(bug ? "" : "-")}x[0]; return null; }}");
            sample.ArrayOf(single ? 12 : 8);
            string write = single ? "81712000000080" : "F75920";
            All(sample, bug ? "arg[0][0]" : null, "31C04885C974" + (single ? "0E" : "0A") +
                "488379180074" + (single ? "07" : "03") + write + "C3",
                0xb40000c0, 0xf9400c02, 0xb4000082, 0xb9402002, single ? 0x52010042u : 0x4b0203e2u, 0xb9002002, 0xd2800000, Ret);
        }
    }

    [UnicornFact]
    public void InterceptClassInitializationAndAllocation()
    {
        foreach (bool array in new[] { false, true })
        foreach (bool single in array ? new[] { false, true } : new[] { false })
        foreach (bool bug in new[] { false, true })
        {
            string type = single ? "float" : "int";
            using var sample = array ? new DynamicSample(0x1d, type + "[]", $"=> new {type}[{(bug ? 3 : 2)}];") :
                new DynamicSample(0x12, Owner, "", fullSource:
                    $"public class {Owner} {{ public int X; public static {Owner} Read({Owner} x) => new {Owner} {{ X = {(bug ? 1 : 0)} }}; }}");
            if (array) sample.ArrayOf(single ? 12 : 8);
            else sample.Owner(false, false, false);
            sample.Native.Word(768, 0x20000001);
            string? path = !bug ? null : array ? "return.Length" : "return.X";
            string[] symbols = ["il2cpp_codegen_initialize_runtime_metadata", array ? "SZArrayNew" : "il2cpp_codegen_object_new"];
            sample.Code("E8FB000000488B0DF4120000BA02000000E8FA000000C3");
            sample.Symbols(symbols);
            Check(sample, path);
            foreach (bool mach in new[] { false, true })
            {
                sample.Arm(mach, Save, 0x9400003f, 0xb0000000, 0xf9418000, 0xd2800041, 0x9400003f, Restore, Ret);
                sample.Symbols(symbols);
                if (mach) MachSymbol(sample, 1)[4] = 0x1e;
                Check(sample, path);
            }
        }
    }

    [UnicornFact]
    public void RejectNullStringSourcesEvenWithZeroLength()
    {
        using var sample = new DynamicSample(14, "string", "=> \"\";");
        sample.Code("31C931D2E8F7000000C3");
        foreach (string name in new[] { "il2cpp_string_new_utf16", "il2cpp_string_new_len", "il2cpp_string_new" })
        {
            sample.Symbols(name);
            var row = sample.Run(2).GetProperty("methods")[0];
            Assert.Equal("Null guest string pointer.", row.GetProperty("error").GetString());
        }
    }

    [UnicornFact]
    public void DecodeCountedAndTerminatedUtf8()
    {
        foreach (string name in new[] { "il2cpp_string_new_len", "il2cpp_string_new" })
        {
            using var sample = new DynamicSample(14, "string", "=> \"Aé\";");
            sample.Code("C744240841C3A900488D4C2408BA03000000E8E9000000C3");
            sample.Symbols(name);
            Check(sample);
        }
    }

    [UnicornFact]
    public void ReadAndRecreateUtf16IncludingEmptyAndSurrogates()
    {
        foreach (bool bug in new[] { false, true })
        {
            using var sample = new DynamicSample(14, "string", bug ? "=> x == null ? null : \"\";" : "=> x == null ? null : new string(x.ToCharArray());");
            string? path = bug ? "return" : null;
            sample.Code("4889C84885C9740C8B51104883C114E8EC000000C3");
            sample.Symbols("il2cpp_string_new_utf16");
            Check(sample, path);
            foreach (bool mach in new[] { false, true })
            {
                sample.Arm(mach, 0xb40000c0, Save, 0xb9401001, 0x91005000, 0x9400003c, Restore, Ret);
                sample.Symbols("il2cpp_string_new_utf16");
                Check(sample, path);
            }
        }
    }
}

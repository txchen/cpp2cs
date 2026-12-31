using Xunit;
using static Cpp2Cs.Tests.BinarySample;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public class DynamicM3Tests
{
    const uint Ret = 0xd65f03c0, Save = 0xaa1e03ef, Restore = 0xaa0f03fe;
    const string Owner = "DoubleConstReturnSample";

    static void Compare(DynamicSample sample, string? path = null)
    {
        var report = sample.Run(path == null ? 0 : 2, "--method", Small.Key, "--require-coverage", "--cases", "25");
        var row = report.GetProperty("methods")[0];
        Assert.True(row.GetProperty("status").GetString() == (path == null ? "passed" : "mismatched"), row.ToString());
        if (path != null) Assert.Equal(path, row.GetProperty("counterexample").GetProperty("path").GetString());
    }

    static void Skip(DynamicSample sample, string reason)
    {
        var result = sample.Run(2, "--method", Small.Key, "--classify-only", "--require-coverage");
        Assert.Equal("skipped:" + reason, result.GetProperty("methods")[0].GetProperty("status").GetString());
    }

    [UnicornFact]
    public void ReadImageConstantsAndBoundedTables()
    {
        using var sample = new DynamicSample(8, "int", "=> (x & 3) + 7;");
        sample.Native.Data(768, 7, 8, 9, 10);
        sample.Code("83E103488D05F61200008B0488C3");
        Compare(sample);
        sample.Code("83E1038B05F712000001C8C3");
        Compare(sample);
        foreach (bool mach in new[] { false, true })
        {
            sample.Arm(mach, 0xb0000008, 0xb9430108, 0x12000400, 0x0b080000, Ret);
            Compare(sample);
            sample.Arm(mach, 0xb0000008, 0x910c0108, 0xb9400108, 0x12000400, 0x0b080000, Ret);
            Compare(sample);
            sample.Arm(mach, 0x10009808, 0x12000400, 0xb8605900, Ret);
            Compare(sample);
            sample.Arm(mach, 0x18009808, 0x12000400, 0x0b080000, Ret);
            Compare(sample);
        }
        using var single = new DynamicSample(12, "float", "=> 1.25f;");
        single.Native.Data(768, BitConverter.SingleToInt32Bits(1.25f));
        single.Code("F30F1005F8120000C3");
        Compare(single);
        single.Arm(false, 0xb0000008, 0xbd430100, Ret);
        Compare(single);
        single.Arm(true, 0x1c009800, Ret);
        Compare(single);
    }

    [Fact]
    public void RejectWritesMutableReadsAndCrossSegmentReads()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        foreach (string code in new[] { "8905FA120000C3", "488D05F91200008908C3", "488D05F91200004883C0048908C3", "8B05F91F0000C3" })
        {
            sample.Code(code);
            Skip(sample, "global_access");
        }
        Put(sample.Native.Image, 432 + 36, unchecked((int)0xc0000040));
        foreach (string code in new[] { "8B05FA120000C3", "8905FA120000C3" })
        {
            sample.Code(code);
            Skip(sample, "global_access");
        }
        sample.Arm(false, 0xb0000008, 0xb9030100, Ret);
        Skip(sample, "global_access");
        sample.Arm(false, 0xb0000008, 0xb9430100, Ret);
        Put(sample.Native.Image, 124, 6);
        Skip(sample, "global_access");
        sample.Arm(true, 0xb0000008, 0x910c0108, 0xb9000100, Ret);
        Skip(sample, "global_access");
    }

    [UnicornFact]
    public void ReadWritableTypeInfoForInlineClassCheckAndAllocation()
    {
        using var sample = new DynamicSample(0x12, Owner, "", fullSource:
            $"public class {Owner} {{ public int X; public static {Owner} Read({Owner} x) => new {Owner}(); }}");
        sample.Owner(false, false, false);
        var data = sample.Native;
        data.Word(768, 0x20000001);
        ".data\0\0\0"u8.CopyTo(data.Image.AsSpan(432));
        Put(data.Image, 432 + 36, unchecked((int)0xc0000040));
        sample.Symbols("il2cpp_object_new");
        sample.Code("488B0DF9120000F6813201000001E8ED000000C3");
        Compare(sample);
        sample.Code("488D0DF9120000488B09F6813201000001E8EA000000C3");
        Compare(sample);
        sample.Code("488D0DF9120000488901C3");
        Skip(sample, "global_access");

        foreach (bool indirect in new[] { false, true })
        {
            uint[] load = indirect ? [0x910c0000, 0xf9400000] : [0xf9418000];
            sample.Arm(true, [Save, 0xb0000000, .. load, 0x3944c808, indirect ? 0x9400003bu : 0x9400003cu, Restore, Ret]);
            "__DATA"u8.CopyTo(data.Image.AsSpan(112));
            Put(data.Image, 164, 3);
            sample.Symbols("il2cpp_object_new");
            Compare(sample);
        }
    }

    [UnicornFact]
    public void ResetTypeSlotsWhenSwitchingMethodsOnSharedPages()
    {
        foreach (bool writable in new[] { false, true })
        {
            var data = new BinarySample();
            data.Image[512] = 0xc3;
            data.Word(768, 0x20000001);
            int rva = writable ? 0x1800 : 0x2000;
            Put(data.Image, 432 + 12, rva);
            if (writable) Put(data.Image, 432 + 36, unchecked((int)0xc0000040));
            data.Read((image, _) =>
            {
                using var api = new Unicorn(null);
                using var guest = new Sandbox(api, image);
                ValueLayout result = new("System.Void", 0, 1, []);
                Leaf Method() => new([], result, Win64Call.Build([], result), false, [], []);
                var first = Method();
                ulong slot = Base + (uint)rva + 768;
                first.Classes.Add(slot, new("System.String", 8, 14, []));
                guest.Run(Base + 4096, first, [], 10);
                Assert.Equal(GuestHeap.ClassStart, guest.Word(slot));
                guest.Run(Base + 4096, Method(), [], 10);
                Assert.Equal(writable ? 0UL : 0x20000001UL, guest.Word(slot));
                return 0;
            });
        }
    }

    [Fact]
    public void RejectUnresolvedAndNonReferenceWritableSlots()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        Put(sample.Native.Image, 432 + 36, unchecked((int)0xc0000040));
        sample.Code("488B05F9120000C3");
        foreach (ulong usage in new ulong[] { 0, 0x40000001, 0x20000001, 0x2000ffff })
        {
            sample.Native.Word(768, usage);
            Skip(sample, "global_access");
        }
    }

    [Fact]
    public void RejectImageArithmeticAtDereferencesSpillsAndBranches()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        foreach (string use in new[] { "8902", "8B02", "4889542408", "85C974028902", "4889D18B01" })
        {
            sample.Code("488D15F91200004801C2" + use + "C3");
            Skip(sample, "global_access");
        }
        sample.Code("488D15F9120000488D14028B02C3");
        Skip(sample, "global_access");
        foreach (uint[] use in new uint[][] { [0xb9000100], [0xb9400100], [0xf90003e8],
            [0xb4000040, 0xb9000100], [0xaa0803e9, 0xb9400120], [0x9e670100, 0x9e660008, 0xb9000100] })
        {
            sample.Arm(false, [0xb0000008, 0x910c0108, 0x8b000108, .. use, Ret]);
            Skip(sample, "global_access");
        }
    }

    [UnicornFact]
    public void TreatNonImageImmediatesAndLoadedIntegersAsScalars()
    {
        using var scalar = new DynamicSample(8, "int", "=> 0;");
        scalar.Code("48C7C2FFFFFFFF8D4201C3");
        Compare(scalar);
        using var sample = new DynamicSample(0x1d, "int[]", "", fullSource:
            $"public static class {Owner} {{ public static int Read(int[] x) => x == null || x.Length == 0 ? 0 : x[0]; }}");
        sample.ArrayOf(8);
        sample.Native.Word(176, 4);
        sample.Native.Pointer(360, 416);
        sample.Native.Set(5, 8, 3);
        sample.Native.Word(768, ulong.MaxValue);
        foreach (string minusOne in new[] { "48C7C2FFFFFFFF", "488B15EB120000" })
        {
            sample.Code("31C04885C974124883791800740B" + minusOne + "8B449124C3");
            Compare(sample);
        }
    }

    static DynamicSample Virtual(bool bug, bool parameter)
    {
        string read = parameter ? $"public static int Read({Owner} x) => x == null ? 0 : x.GetHashCode();" :
            "public int Read(int x) => GetHashCode();";
        var sample = new DynamicSample(parameter ? 0x12 : 8, "int", "", fullSource:
            $"public sealed class {Owner} {{ public int X; {read} public override int GetHashCode() => X{(bug ? " + 1" : "")}; }}");
        sample.Owner(false, !parameter, false);
        var data = sample.Native;
        data.Set(5, 8, 3);
        data.Set(19, 28, 0x101);
        data.Set(19, 64, 2);
        data.Set(19, 72, 3 << 16);
        data.Tables[5].AddRange(Words(data.Name("GetHashCode"), 0, 3, -1, -1, 0x06000002, 0xc6, 2));
        data.Tables[17].AddRange(Words(0, 0, 0x60000003));
        data.Word(48, 2);
        data.Pointer(56, 800);
        data.Word(800, Base + 4096);
        data.Word(808, Base + 4096 + 64);
        return sample;
    }

    [UnicornFact]
    public void CompareConcreteVirtualOverrideOnReceiverAndParameter()
    {
        foreach (bool parameter in new[] { false, true })
        foreach (bool bug in new[] { false, true })
        {
            using var sample = Virtual(bug, parameter);
            sample.Code((parameter ? "31C04885C97409" : "") + "488B01FF9058010000C3");
            Convert.FromHexString("8B4110C3").CopyTo(sample.Native.Image, 576);
            Compare(sample, bug ? "return" : null);
            uint[] body = [Save, 0xf9400008, 0xf940ad08, 0xd63f0100, Restore, Ret];
            sample.Arm(false, parameter ? [0xb40000c0, .. body] : body);
            Words(unchecked((int)0xb9401000), unchecked((int)Ret)).CopyTo(sample.Native.Image, 576);
            Compare(sample, bug ? "return" : null);
        }
    }

    [UnicornFact]
    public void FloatingPointAndConditionFieldsDoNotClobberReceiverOrPage()
    {
        using var sample = Virtual(false, false);
        sample.Arm(false, Save, 0xb0000008, 0x1e212800, 0x1e202008, 0xfa410020, 0x3a410028, 0xb9430109,
            0xf9400008, 0xf940ad08, 0xd63f0100, Restore, Ret);
        Words(unchecked((int)0xb9401000), unchecked((int)Ret)).CopyTo(sample.Native.Image, 576);
        Compare(sample);
    }

    [Fact]
    public void VectorLaneAndFloatToIntegerTransfersClobberVirtualTarget()
    {
        using var sample = Virtual(false, false);
        foreach (uint op in new uint[] { 0x0e013c08, 0x4e012c08, 0x1e380008, 0x9e660008 })
        {
            sample.Arm(false, Save, 0xf9400008, 0xf940ad08, op, 0xd63f0100, Restore, Ret);
            Skip(sample, "external_call");
        }
    }

    [Fact]
    public void FoldedVirtualSitesRequireTheSameClassAndTransfer()
    {
        ValueLayout first = new("First", 8, 0x12, [], Definition: 0);
        ValueLayout second = new("Second", 8, 0x12, [], Definition: 1);
        Leaf leaf = new([first, second, first], first, new(8), false, [], []);
        VirtualSite site = new(0, 35, true, Base + 4160);
        const ulong pc = Base + 4096;
        Assert.True(leaf.RegisterSite(pc, site));
        Assert.True(leaf.RegisterSite(pc, site with { Input = 2 }));
        Assert.False(leaf.RegisterSite(pc, site with { Input = 1 }));
        Assert.False(leaf.RegisterSite(pc, site with { Register = 38 }));
        Assert.False(leaf.RegisterSite(pc, site with { Memory = false }));
        Assert.False(leaf.RegisterSite(pc, site with { Target = Base + 4192 }));
        Assert.Equal(site, leaf.VirtualSites[pc]);
    }

    [Fact]
    public void MatchConcreteOverrideWithExtensionlessMetadataImage()
    {
        using var sample = Virtual(false, true);
        sample.Code("31C04885C97409488B01FF9058010000C3");
        Convert.FromHexString("8B4110C3").CopyTo(sample.Native.Image, 576);
        sample.Native.Set(20, 0, sample.Native.Name("Sample"));
        sample.Native.Image[1024 + 86] = 0;
        var result = sample.Run(0, "--classify-only", "--method", "Sample!0x06000001");
        Assert.Equal(1, result.GetProperty("eligible").GetInt32());
    }

    [Fact]
    public void RejectWrongReceiverUnprovenSlotAndUnsafeOverride()
    {
        using var sample = Virtual(false, false);
        sample.Code("488B0131C9FF9058010000C3");
        Skip(sample, "virtual_call");
        sample.Code("488B01FF9058010000C3");
        Convert.FromHexString("0F05C3").CopyTo(sample.Native.Image, 576);
        Skip(sample, "unsupported_instruction");
        sample.Native.Set(17, 8, 0x60000001);
        Skip(sample, "virtual_call");
        sample.Arm(true, Save, 0xf9400008, 0xf940ad08, 0xd63f0100, Restore, Ret);
        Skip(sample, "virtual_call");
        sample.Arm(true, Save, 0xf9400008, 0xf940ad08, 0xaa0103e8, 0xd63f0100, Restore, Ret);
        Skip(sample, "external_call");
    }

    static DynamicSample Concrete()
    {
        var sample = new DynamicSample(8, "int", "", fullSource:
            $"public class {Owner} {{ public int X; public int Read(int x) => Measure(); public virtual int Measure() => X; }}");
        sample.Owner(false, true, false);
        var data = sample.Native;
        data.Set(19, 64, 2);
        data.Tables[5].AddRange(Words(data.Name("Measure"), 0, 3, -1, -1, 0x06000002, 0x1c6, 0));
        data.Word(48, 2);
        data.Pointer(56, 800);
        data.Word(800, Base + 4096);
        data.Word(808, Base + 4160);
        sample.Code("488B01488B8038010000FFD0C3");
        Convert.FromHexString("8B4110C3").CopyTo(data.Image, 576);
        return sample;
    }

    [UnicornFact]
    public void ResolveOnlyUniqueVirtualMethodOnConcreteClass()
    {
        using var sample = Concrete();
        Compare(sample);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public void RejectDerivedReceiverEvenWhenParentUsesAnotherDescriptor(int parent)
    {
        using var sample = Concrete();
        var data = sample.Native;
        data.Tables[19].AddRange(Words(data.Name("Child"), 0, 5, -1, parent, -1, -1, 1, 1, 2, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0x02000002));
        data.Set(20, 12, 2);
        data.Word(176, 7);
        data.Pointer(688, 464);
        data.Data(464, 0, 0, 0x120000);
        data.Pointer(680, 448);
        data.Data(448, 1, 0, 0x120000);
        data.Word(208, 2);
        data.Pointer(216, 720);
        data.Pointer(720, 512);
        data.Word(224, 2);
        data.Pointer(232, 736);
        data.Pointer(736, 304);
        data.Pointer(744, 304);
        Skip(sample, "virtual_call");
    }

    static void Rectangular(DynamicSample sample, int code, int rank)
    {
        var data = sample.Native;
        data.Pointer(264, 480);
        data.Pointer(480, 416);
        data.Data(488, rank);
        data.Data(416, 0, 0, code << 16);
    }

    [UnicornFact]
    public void CompareRectangularArrayBoundsElementsAndMutations()
    {
        foreach (var (type, code, rank) in new[] { ("int[,]", 8, 2), ("float[,]", 12, 2), ("int[,,]", 8, 3) })
        foreach (bool bug in new[] { false, true })
        {
            bool cube = rank == 3;
            string element = cube ? "x[1,1,1]" : "x[1,2]";
            string guard = cube ? "x.Length == 8" : "x.GetLength(0) == 2 && x.GetLength(1) == 3";
            string change = code == 12 ? $"{element} = -{element};" : $"{element}++;";
            using var sample = new DynamicSample(0x14, type,
                $"{{ if (x != null && {guard}) {{ {(bug ? "" : change)} }} return {(cube ? "x" : "null")}; }}");
            Rectangular(sample, code, rank);
            if (cube) sample.Code("4889C84885C9740A48837918087503FF413CC3");
            else
            {
                string write = code == 12 ? "81713400000080" : "FF4134";
                int size = write.Length / 2;
                sample.Code($"31C04885C974{17 + size:X2}488B511048833A0275{7 + size:X2}48837A100375{size:X2}{write}C3");
            }
            Compare(sample, !bug ? null : cube ? "return[1,1,1]" : "arg[0][1,2]");
        }
    }

    [UnicornFact]
    public void ReturnRectangularValuesAndCompareShapes()
    {
        using var strings = new DynamicSample(0x14, "string[,]", "=> x;");
        Rectangular(strings, 14, 2);
        strings.Arm(false, Ret);
        Compare(strings);
        using var floats = new DynamicSample(0x14, "float[,]",
            "{ if (x != null && x.GetLength(1) > 1 && x.GetLength(0) > 0) x[0,1] = 0; return x; }");
        Rectangular(floats, 12, 2);
        floats.Code("4889C8C3");
        Compare(floats, "return[0,1]");
        using var shape = new DynamicSample(0x14, "int[,]",
            "=> x == null || x.Length < 2 ? x : new int[x.GetLength(1),x.GetLength(0)];");
        Rectangular(shape, 8, 2);
        shape.Code("4889C8C3");
        Compare(shape, "return.Shape");
        using var rank = new DynamicSample(0x14, "int[,,,]", "=> x;");
        Rectangular(rank, 8, 4);
        rank.Code("4889C8C3");
        Skip(rank, "unsupported_array");
    }

    static readonly ValueLayout Matrix = new("System.Int32[,]", 8, 0x14, [],
        Element: new("System.Int32", 4, 8, []), Rank: 2);

    [Fact]
    public void RejectOversizedManagedDimensionEvenWhenTotalLengthIsZero()
    {
        var codec = ValueCodec.Bind(typeof(int[,]), Matrix, false);
        Assert.Throws<InvalidOperationException>(() => codec.Encode(new int[0, 100000]));
    }

    [UnicornFact]
    public void ReadPackedInt32LowerBoundsWithoutReadingPastTheLastEntry()
    {
        new BinarySample().Read((image, _) =>
        {
            using var api = new Unicorn(null);
            using var guest = new Sandbox(api, image);
            var heap = new GuestHeap(guest);
            ulong klass = heap.Class(Matrix);
            ulong lengths = heap.Allocate(16), bounds = heap.Allocate(16);
            guest.WriteMemory(lengths, Words(2, 0, 3, 0));
            guest.WriteMemory(bounds, Words(0, 0, 7, 7));
            ulong array = heap.NewFull(klass, lengths, bounds);
            Assert.Equal(6UL, guest.Word(array + 24));
            guest.WriteMemory(bounds, Words(0, -1, 0, 0));
            Assert.Throws<InvalidOperationException>(() => heap.NewFull(klass, lengths, bounds));
            Assert.Throws<InvalidOperationException>(() => heap.NewFull(klass, lengths, ulong.MaxValue - 7));
            return 0;
        });
    }

    [UnicornFact]
    public void AllocateRectangularArraysAndRejectInvalidBounds()
    {
        using var sample = new DynamicSample(0x14, "int[,]", "=> new int[2,3];");
        Rectangular(sample, 8, 2);
        sample.Native.Word(768, 0x20000001);
        sample.Native.Word(800, 2);
        sample.Native.Word(808, 3);
        sample.Code("488B0DF9120000488D15121300004531C0E8EA000000C3");
        sample.Symbols("il2cpp_array_new_full");
        Compare(sample);
        foreach (ulong bad in new[] { 65536UL, ulong.MaxValue })
        {
            sample.Native.Word(808, bad);
            var row = sample.Run(2).GetProperty("methods")[0];
            Assert.Equal("failed", row.GetProperty("status").GetString());
        }
    }

    [UnicornFact]
    public void UseExactMathImportNameForDirectAndThunkCalls()
    {
        using var sample = new DynamicSample(12, "float", "=> System.MathF.Sin(x);");
        var data = sample.Native;
        Put(data.Image, 272, 8192 + 768);
        Put(data.Image, 276, 40);
        data.Data(768, 8192 + 832, 0, 0, 8192 + 864, 8192 + 896);
        data.Word(832, 8192 + 928);
        "ucrtbase.dll\0"u8.CopyTo(data.Image.AsSpan(1024 + 864));
        "sinf\0"u8.CopyTo(data.Image.AsSpan(1024 + 930));
        sample.Code("FF157A130000C3");
        Compare(sample);
        sample.Code("E801000000C3FF2574130000");
        Compare(sample);
        "sinf_extra\0"u8.CopyTo(data.Image.AsSpan(1024 + 930));
        Skip(sample, "external_call");
    }

    [UnicornFact]
    public void RouteNamedMathFunctionsOnBothAbis()
    {
        foreach (var (name, expression, single) in new[]
        {
            ("sinf", "System.MathF.Sin(x)", true), ("cosf", "System.MathF.Cos(x)", true),
            ("atan2f", "System.MathF.Atan2(x, y)", true), ("powf", "System.MathF.Pow(x, y)", true),
            ("sqrt", "System.Math.Sqrt(x)", false), ("fmod", "x % y", false)
        })
        foreach (bool bug in new[] { false, true })
        {
            string type = single ? "float" : "double";
            using var sample = new DynamicSample(single ? 12 : 13, type, "", fullSource:
                $"public static class {Owner} {{ public static {type} Read({type} x, {type} y) => {expression}{(bug ? " + 1" : "")}; }}");
            sample.Native.Tables[10].AddRange(Words(sample.Native.Name("y"), 0x08000002, 0));
            sample.Native.Tables[5][30] = 2;
            sample.Code("E8FB000000C3");
            sample.Symbols(name);
            Compare(sample, bug ? "return" : null);
            foreach (bool mach in new[] { false, true })
            {
                sample.Arm(mach, Save, 0x9400003f, Restore, Ret);
                sample.Symbols(name);
                Compare(sample, bug ? "return" : null);
            }
        }
    }
}

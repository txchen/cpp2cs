using Xunit;

namespace Cpp2Cs.Tests;

public class BinaryReaderTests
{
    [Theory]
    [InlineData(27, 32, 12, 88)]
    [InlineData(29, 32, 16, 104)]
    [InlineData(31, 36, 12, 104)]
    [InlineData(30, 36, 16, 88)]
    [InlineData(28, 32, 12, 104)]
    public void ResolveRegistrationAndUsage(int version, int methodStride, int functionStride, int offset)
    {
        var sample = new BinarySample(version, methodStride);
        sample.Generic(functionStride, offset, false);
        sample.Word(1304, 0xbfffffff);
        sample.Read((pe, m) =>
        {
            var r = Registrations.Find(pe, m);
            var types = new RuntimeTypes(pe, m, r);
            ulong start = BinarySample.Base + 8192 + 1280;
            Assert.Equal(methodStride, m.MethodStride);
            Assert.Equal(functionStride, r.GenericStride);
            Assert.Equal(-offset, r.PointerOffset);
            Assert.Equal("A\0B", types.Slot(start + 8)!.Value);
            Assert.Contains("Read<TResult>(TItem[])->TResult [0x06000001]", types.Slot(start)!.Value);
            Assert.Contains("<System.Double>::Read<DoubleConstReturnSample>(System.Double[])->DoubleConstReturnSample", types.Slot(start + 16)!.Value);
            Assert.Null(types.Slot(start + 24));
            Assert.Contains("aliases 3", Native.Inspect(pe, m, r, types, "Sample.dll"));
            return 0;
        });
    }
    [Theory]
    [InlineData(0x2181, 0)]
    [InlineData(0x181, 2)]
    public void ScalarShortcutRejectsDifferentDeclarations(int flags, int major)
    {
        var sample = new BinarySample();
        sample.Set(19, 28, flags);
        sample.Set(21, 40, major);
        sample.Read((pe, m) =>
        {
            var r = Registrations.Find(pe, m);
            Assert.False(Native.SingleScalarDeclaration(m, r, new(pe, m, r)));
            return 0;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TraceStaticFieldExportOutsideManagedEntries(bool getter)
    {
        var sample = new BinarySample();
        BinarySample.Put(sample.Image, 264, 0x2300);
        BinarySample.Put(sample.Image, 268, 64);
        sample.Data(768 + 20, 1, 1, 0x2360, 0x2368, 0x2370);
        sample.Data(864, 0x1080);
        sample.Data(872, 0x2380);
        "il2cpp_class_get_static_field_data\0"u8.CopyTo(sample.Image.AsSpan(1024 + 896));
        new byte[] { 0x48, 0x8b, 0x41, 0x38, 0xc3 }.CopyTo(sample.Image, 640);
        if (!getter) sample.Image[640] = 0xc3;
        sample.Read((pe, _) =>
        {
            Assert.Equal(getter ? 56ul : null, RuntimeExports.StaticFieldsOffset(pe, [BinarySample.Base + 4096]));
            return 0;
        });
    }

    [Fact]
    public void RejectTheReservedElfFormat()
    {
        var sample = new BinarySample();
        "\u007fELF"u8.CopyTo(sample.Image);
        Assert.Contains("Unsupported binary format: ELF", Assert.Throws<InvalidDataException>(() => sample.Read((pe, _) => pe.Base)).Message);
    }

    [Fact]
    public void InspectRejectsDuplicateMetadataRegistration()
    {
        var sample = new BinarySample();
        sample.Image.AsSpan(1024 + 128, 112).CopyTo(sample.Image.AsSpan(1024 + 2400));
        int status = sample.Files((image, metadata) => Program.Main(["inspect", "--binary", image, "--metadata", metadata]));
        Assert.Equal(1, status);
    }

    [Fact]
    public void RejectTwoUsableGenericTables()
    {
        var sample = new BinarySample();
        sample.Generic(16, 88, true);
        Assert.Contains("Ambiguous", Assert.Throws<InvalidDataException>(() => sample.Read(Registrations.Find)).Message);
    }
    [Fact]
    public void LeafDecodeStopsAtTailCallAndTruncatedInstruction()
    {
        var sample = new BinarySample();
        byte[] code = [0xeb, 2, 0x48, 0xb8, 0xc3];
        code.CopyTo(sample.Image, 512);
        sample.Read((pe, _) =>
        {
            ulong address = pe.Base + 4096;
            ulong[] entries = [address, address + 2, address + 4];
            var tail = PhysicalMethods.Trace(pe, address, entries);
            Assert.True(tail.Complete);
            Assert.Equal(0x1002u, Assert.Single(tail.Fragments).End);
            var truncated = PhysicalMethods.Trace(pe, address + 2, entries);
            Assert.False(truncated.Complete);
            Assert.Empty(truncated.Instructions);
            return 0;
        });
    }

    [Fact]
    public void RejectMethodWithMissingParameter()
    {
        var sample = new BinarySample(31, 36);
        sample.Tables[5][34] = 1;
        Assert.Contains("parameters", Assert.Throws<InvalidDataException>(() => sample.Read((_, m) => m.MethodStride)).Message);
    }
    internal static BinarySample ColdSwitch()
    {
        var s = new BinarySample();
        s.Tables[5].AddRange(s.Tables[5].ToArray());
        s.Set(5, 32 + 20, 0x06000002);
        s.Set(5, 32 + 12, 0);
        s.Tables[5][62] = 1;
        s.Tables[10].AddRange(BinarySample.Words(s.Name("other"), 0x08000001, 0));
        s.Tables[19][64] = 2;
        s.Word(48, 2);
        s.Pointer(56, 1400);
        s.Word(1400, BinarySample.Base + 4096);
        s.Word(1408, BinarySample.Base + 0x1050);
        BinarySample.Put(s.Image, 152 + 112 + 3 * 8, 0x2190);
        BinarySample.Put(s.Image, 152 + 116 + 3 * 8, 36);
        s.Data(400, 0x1000, 0x1021, 0x21c0, 0x1050, 0x1055, 0x21c4, 0x1080, 0x1089, 0x21c8);
        s.Data(448, 1, 1, 33, 0x1000, 0x1021, 0x21c0);
        new byte[] { 0x89, 0xc8, 0x83, 0xf8, 39, 0x77, 25, 0x48, 0x8d, 0x15 }.CopyTo(s.Image, 512);
        BinarySample.Put(s.Image, 522, -0x100e);
        new byte[] { 0x8b, 0x8c, 0x82, 0, 0x26, 0, 0, 0x48, 1, 0xd1, 0xff, 0xe1 }.CopyTo(s.Image, 526);
        s.Image[512 + 32] = s.Image[512 + 80] = 0xc3;
        s.Image[512 + 128] = 0x90;
        new byte[] { 0x48, 0x8b, 5 }.CopyTo(s.Image, 512 + 129);
        BinarySample.Put(s.Image, 512 + 132, 0x2700 - 0x1088);
        s.Image[512 + 136] = 0xc3;
        for (int i = 0; i < 40; i++)
            s.Data(1536 + i * 4, i == 38 ? 0x1081 : 0x1020);
        s.Tables[0].AddRange(BinarySample.Words(4, 0));
        s.Tables[1].AddRange("cold"u8.ToArray());
        s.Word(1792, 0xa0000001);
        return s;
    }

    [Fact]
    public void SwitchCaseUsesOnlyItsOverloadsColdFragment()
    {
        var s = ColdSwitch();
        s.Read((pe, m) =>
        {
            var r = Registrations.Find(pe, m);
            var types = new RuntimeTypes(pe, m, r);
            var siblings = Native.Inspect(pe, m, r, types, null).Split("Sample.dll!0x06000002");
            Assert.Contains("0x00001081 usage 5:0 \"cold\"", siblings[0]);
            Assert.DoesNotContain("usage", siblings[1]);
            var body = Assert.Single(Slice.Extract(pe,m,r,types,Small.Key));
            var map = Assert.Single(body.Switches);
            Assert.Equal(pe.Base + 0x1020,map.Default);
            Assert.Equal(new long[] { 38 }, Assert.Single(map.Arms,a => a.Target == pe.Base + 0x1081).Cases);
            return 0;
        });
        s.Image[512 + 80] = 0xe9;
        BinarySample.Put(s.Image, 512 + 81, 0x1081 - 0x1055);
        s.Read((pe, m) =>
        {
            var entries = Registrations.Find(pe, m).Entries;
            var sibling = PhysicalMethods.Trace(pe, entries[1], entries);
            Assert.False(sibling.Complete);
            Assert.Single(sibling.Instructions);
            return 0;
        });
    }
}

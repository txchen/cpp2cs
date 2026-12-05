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

    [Theory]
    [InlineData("NullReferenceException", true)]
    [InlineData("IndexOutOfRangeException", false)]
    public void CheckTheExceptionTypeBeforeProjectingAThrow(string type, bool expected)
    {
        var sample = new BinarySample();
        BinarySample.Put(sample.Image, 264, 0x2300);
        BinarySample.Put(sample.Image, 268, 64);
        sample.Data(768 + 20, 3, 3, 0x2340, 0x2350, 0x2360);
        sample.Data(832, 0x1010, 0x1020, 0x1030);
        sample.Data(848, 0x2380, 0x23b0, 0x23e0);
        sample.Data(864, 0x10000, 2);
        void Text(int offset, string value) => System.Text.Encoding.ASCII.GetBytes(value + "\0").CopyTo(sample.Image, 1024 + offset);
        Text(896, "il2cpp_raise_exception"); Text(944, "il2cpp_exception_from_name_msg"); Text(992, "il2cpp_get_corlib");
        Text(1040, "System"); Text(1088, type);
        int pos = 640;
        void Bytes(string hex)
        {
            var bytes = Convert.FromHexString(hex);
            bytes.CopyTo(sample.Image, pos); pos += bytes.Length;
        }
        void Relative(string op, int rva)
        {
            Bytes(op);
            BinarySample.Put(sample.Image, pos, rva - (pos - 512 + 4096 + 4)); pos += 4;
        }
        Bytes("4883ec28"); Relative("e8", 0x10c0); Bytes("cc");
        pos = 704;
        Bytes("4883ec2833c9"); Relative("e8", 0x1100); Bytes("488bc833d2"); Relative("e8", 0x1010); Bytes("cc");
        pos = 768;
        Bytes("4883ec28"); Relative("e8", 0x1030); Bytes("488bc8"); Relative("488d15", 0x2410); Relative("4c8d05", 0x2440);
        Bytes("4533c9"); Relative("e8", 0x1020); Bytes("4883c428c3");
        sample.Read((pe, _) =>
        {
            var exports = new ExceptionExports(pe, []);
            Assert.Equal(expected, exports.NullThrow(pe.Base + 0x1080));
            Assert.Equal(!expected, exports.BoundsThrow(pe.Base + 0x1080));
            Assert.False(new ExceptionExports(pe, [pe.Base + 0x1100]).NullThrow(pe.Base + 0x1080));
            return 0;
        });
    }

    [Theory]
    [InlineData(0x01, 0x0f, true)]
    [InlineData(0x02, 0x0f, false)]
    [InlineData(0x01, 0x1f, false)]
    public void ProveTheTableIndexAndTheOnlyStoreOfATypeResolver(byte destination, byte mask, bool expected)
    {
        var sample = new BinarySample();
        var code = Convert.FromHexString("488B01A8017415D1E825FFFFFF0F488D1500000000488B04C2488901C3");
        code[13] = mask;
        code[^2] = destination;
        code.CopyTo(sample.Image, 640);
        BinarySample.Put(sample.Image, 657, 8192 - (4224 + 21));
        sample.Read((pe, _) =>
        {
            Assert.Equal(expected, RuntimeExports.ResolvesTypeSlot(pe, pe.Base + 4224, [], pe.Base + 8192));
            Assert.False(RuntimeExports.ResolvesTypeSlot(pe, pe.Base + 4224, [], pe.Base + 8200));
            return 0;
        });
    }

    [Fact]
    public void ResolveTheMarkOnlyAfterTheExportedStore()
    {
        var sample = new BinarySample();
        Convert.FromHexString("488BCA498BD0E915000000").CopyTo(sample.Image, 640);
        Convert.FromHexString("488911E918000000").CopyTo(sample.Image, 672);
        Convert.FromHexString("48C1E90B488B0500000000803C08007504C6040801C3").CopyTo(sample.Image, 704);
        sample.Read((pe, _) =>
        {
            ulong export = pe.Base + 4224;
            Assert.Null(RuntimeExports.BarrierMark(pe, export, [export + 33]));
            Assert.Equal(export + 64, RuntimeExports.BarrierMark(pe, export, []));
            Assert.Equal(export + 75, RuntimeExports.CardTable(pe, export + 64, []));
            Assert.Null(RuntimeExports.CardTable(pe, export + 65, []));
            return 0;
        });
    }

    [Theory]
    [InlineData("E800000000CC", true)]
    [InlineData("E8000000000F0B", true)]
    [InlineData("E80000000090CC", false)]
    [InlineData("7405E800000000CC", false)]
    [InlineData("CC", false)]
    public void BoundOnlyPostCallTrapExits(string code, bool complete)
    {
        var sample = new BinarySample();
        Convert.FromHexString(code).CopyTo(sample.Image, 512);
        sample.Read((pe, _) =>
        {
            ulong start = pe.Base + 4096;
            var method = PhysicalMethods.Trace(pe, start, [start]);
            Assert.Equal(complete, method.Complete);
            Assert.Empty(ControlFlow.Split(method, start, new HashSet<ulong> { start })[^1].Edges);
            return 0;
        });
    }

    [Theory]
    [InlineData("FF25FA0F0000", true)]
    [InlineData("488D0519000000FFE0", true)]
    [InlineData("488D0518000000FFE0", false)]
    [InlineData("4883EC28488D05150000004883C428FFE0", true)]
    [InlineData("4883EC28488D05150000004883C438FFE0", false)]
    [InlineData("4883C428FFE0", false)]
    public void RequireAnExternalMethodEntryForAnIndirectTail(string code, bool tail)
    {
        var sample = new BinarySample();
        Convert.FromHexString(code).CopyTo(sample.Image, 512);
        sample.Word(0, BinarySample.Base + 4128);
        sample.Read((pe, _) =>
        {
            ulong start = pe.Base + 4096;
            var method = PhysicalMethods.Trace(pe, start, [start, start + 32]);
            Assert.Equal(tail, method.Complete);
            var block = Assert.Single(ControlFlow.Split(method, start, new HashSet<ulong> { start, start + 32 }));
            if (tail)
            {
                var edge = Assert.Single(block.Edges);
                Assert.Equal("tail call", edge.Kind);
                Assert.Equal(start + 32, edge.Target);
            }
            else Assert.Empty(block.Edges);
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
    public void NullGenericEntryHasNoNativeBody()
    {
        var sample = new BinarySample();
        sample.Generic(16, 104, false);
        sample.Word(1232, 0);
        var registration = sample.Read(Registrations.Find);
        Assert.NotEqual(0ul, registration.SpecEntries[0]);
        Assert.Equal(0ul, registration.SpecEntries[1]);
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

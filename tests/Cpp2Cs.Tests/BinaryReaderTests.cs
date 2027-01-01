using Xunit;

namespace Cpp2Cs.Tests;

public class BinaryReaderTests
{
    [Theory]
    [InlineData(27, 32, 12, 80)]
    [InlineData(27, 32, 12, 88)]
    [InlineData(27, 32, 16, 88)]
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
    [Fact]
    public void OpenNestedMethodUsesPositionsForOuterInnerAndMethodParameters()
    {
        var sample = BinarySample.NestedGeneric();
        string signature = sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, new(0, 0, pe.Base + 8192 + 1840, 7, 0, 0, [], [], [], [], 30, 0, 0));
            return runtime.OpenMethod(0);
        });
        Assert.Equal("Sample.dll!Outer`1+Inner`1::Read(!0[],!1)->!!0", signature);
    }

    [Theory]
    [InlineData("System.Object")]
    [InlineData("!0")]
    [InlineData("!1")]
    public void RejectForeignTypeParameterInsideAnOpenGenericArgument(string name)
    {
        var sample = BinarySample.NestedGeneric();
        sample.Set(12, 52, sample.Name(name));
        sample.Pointer(1896, 1984);
        sample.Pointer(1984, 2000);
        sample.Data(1992, 0x150000);
        sample.Pointer(2000, 368);
        sample.Pointer(2008, 2016);
        sample.Word(2016, 1);
        sample.Pointer(2024, 1888);
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, new(0, 0, pe.Base + 8192 + 1840, 8, 0, 0, [], [], [], [], 30, 0, 0));
            Assert.Equal($"Outer`1<{name}>", runtime.Type(7));
            Assert.Equal("Outer`1<!1>", runtime.OpenType(1, 7));
            Assert.Throws<InvalidDataException>(() => runtime.OpenType(0, 7));
            return 0;
        });
    }

    [Fact]
    public void RejectForeignMethodParameterInAnOpenSignature()
    {
        var sample = new BinarySample();
        sample.Generic(16, 88, false);
        sample.Set(12, 20, sample.Name("!!0"));
        sample.Tables[5].AddRange(BinarySample.Words(sample.Name("Other"), 0, 3, -1, -1, 0x06000002, 0x96, 65535));
        sample.Set(19, 64, 2);
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, new(0, 0, pe.Base + 8192 + 1840, 5, 0, 0, [], [], [], [], 30, 0, 0));
            Assert.Equal("!!0", runtime.OpenSignature(0).Result);
            Assert.Throws<InvalidDataException>(() => runtime.OpenSignature(1));
            return 0;
        });
    }

    [Fact]
    public void RejectInvalidOrCyclicOpenTypeOwners()
    {
        var sample = BinarySample.NestedGeneric();
        sample.Set(19, 12, 5);
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, new(0, 0, pe.Base + 8192 + 1840, 7, 0, 0, [], [], [], [], 30, 0, 0));
            Assert.Throws<InvalidDataException>(() => runtime.OpenType(-1, 0));
            Assert.Throws<InvalidDataException>(() => runtime.OpenType(2, 0));
            Assert.Throws<InvalidDataException>(() => runtime.OpenType(0, 0));
            return 0;
        });
    }

    [Fact]
    public void LimitOpenTypeOwnerChainsTo128Types()
    {
        var sample = new BinarySample();
        sample.Pointer(640, 264);
        sample.Pointer(648, 368);
        sample.Pointer(656, 384);
        int declaring = 1;
        for (int i = 1; i <= 128; i++)
        {
            int self = i + 2;
            sample.Tables[19].AddRange(BinarySample.Words(sample.Name("Inner"), 0, self, declaring, 2, -1, -1, 0x182,
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x02000001 + i));
            sample.Pointer(640 + 8 * self, 1728 + 16 * i);
            sample.Data(1728 + 16 * i, i, 0, 0x120000);
            declaring = self;
        }
        sample.Set(20, 12, 129);
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, new(0, 0, pe.Base + 8192 + 640, 131, 0, 0, [], [], [], [], 30, 0, 0));
            Assert.Equal("System.Double", runtime.OpenType(127, 0));
            Assert.Throws<InvalidDataException>(() => runtime.OpenType(128, 0));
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
    [InlineData("IndexOutOfRangeException", false, true)]
    public void CheckTheExceptionTypeBeforeProjectingAThrow(string type, bool expected, bool zeroArgs = false)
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
        Bytes(zeroArgs ? "4883ec28" : "4883ec2833c9"); Relative("e8", 0x1100); Bytes("488bc833d2"); Relative("e8", 0x1010); Bytes("cc");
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

    [Fact]
    public void RejectUnprovenStringViewFactoryAndWrapper()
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
        Text(1040, "System"); Text(1088, "NullReferenceException");
        int pos;
        void Bytes(string hex) { var bytes = Convert.FromHexString(hex); bytes.CopyTo(sample.Image, pos); pos += bytes.Length; }
        void Relative(string op, int rva) { Bytes(op); BinarySample.Put(sample.Image, pos, rva - (pos - 512 + 4096 + 4)); pos += 4; }
        pos = 512 + 0x10; Bytes("4883ec2833d2"); Relative("e8", 0x1040); Bytes("cc");
        pos = 512 + 0x80; Bytes("4883ec28"); Relative("e8", 0x10a0); Bytes("cc");
        pos = 512 + 0xa0; Bytes("4883ec38488d4c2420"); Relative("e8", 0x1050); Bytes("488bc8"); Relative("e8", 0x10d0); Bytes("cc");
        pos = 512 + 0xd0; Bytes("4883ec28"); Relative("e8", 0x1100); Bytes("488bc833d2"); Relative("e8", 0x1040); Bytes("cc");
        // Unproven factory: loads corlib + strings and returns without constructing an exception.
        pos = 512 + 0x100; Bytes("574883ec20488bf9"); Relative("e8", 0x1030); Relative("4c8d05", 0x2440); Bytes("488bc8"); Relative("488d15", 0x2410); Bytes("c3");
        sample.Read((pe, _) =>
        {
            var exports = new ExceptionExports(pe, []);
            Assert.False(exports.NullThrow(pe.Base + 0x1080));
            Assert.False(exports.BoundsThrow(pe.Base + 0x1080));
            return 0;
        });
    }

    [Theory]
    [InlineData("NullReferenceException", true)]
    [InlineData("IndexOutOfRangeException", false)]
    public void ProveFullStringViewNullThrowChain(string type, bool expected)
    {
        var sample = new BinarySample();
        BinarySample.Put(sample.Image, 264, 0x2300);
        BinarySample.Put(sample.Image, 268, 64);
        // 6 exports in sorted order:
        // 0: il2cpp_class_from_name(0x1040), 1: il2cpp_exception_from_name_msg(0x1020), 2: il2cpp_get_corlib(0x1030),
        // 3: il2cpp_object_new(0x1050), 4: il2cpp_raise_exception(0x1010), 5: il2cpp_runtime_object_init(0x1060)
        sample.Data(768 + 20, 6, 6, 0x2340, 0x2360, 0x2380);
        sample.Data(832, 0x1040, 0x1020, 0x1030, 0x1050, 0x1010, 0x1060);
        sample.Data(864, 0x2390, 0x23a8, 0x23c8, 0x23dc, 0x23f0, 0x2408);
        sample.Data(896, 0x00010000, 0x00030002, 0x00050004);
        void Text(int offset, string value) => System.Text.Encoding.ASCII.GetBytes(value + "\0").CopyTo(sample.Image, 1024 + offset);
        Text(0x390, "il2cpp_class_from_name"); Text(0x3a8, "il2cpp_exception_from_name_msg"); Text(0x3c8, "il2cpp_get_corlib");
        Text(0x3dc, "il2cpp_object_new"); Text(0x3f0, "il2cpp_raise_exception"); Text(0x408, "il2cpp_runtime_object_init");
        Text(0x428, "System"); Text(0x438, type);
        int pos;
        void Bytes(string hex) { var bytes = Convert.FromHexString(hex); bytes.CopyTo(sample.Image, pos); pos += bytes.Length; }
        void Relative(string op, int rva) { Bytes(op); BinarySample.Put(sample.Image, pos, rva - (pos - 512 + 4096 + 4)); pos += 4; }
        // 0x1010 (il2cpp_raise_exception): sub rsp, 28h; xor edx, edx; call 0x1070; int3
        pos = 512 + 0x10; Bytes("4883ec2833d2"); Relative("e8", 0x1070); Bytes("cc");
        // 0x1050 (il2cpp_object_new): sub rsp, 28h; call 0x1078; add rsp, 28h; ret
        pos = 512 + 0x50; Bytes("4883ec28"); Relative("e8", 0x1078); Bytes("4883c428c3");
        // 0x1080 (entry): sub rsp, 28h; call 0x10a0; int3
        pos = 512 + 0x80; Bytes("4883ec28"); Relative("e8", 0x10a0); Bytes("cc");
        // 0x1090 (empty StringView init): xor eax, eax; mov [rcx], rax; mov [rcx+8], rax; mov rax, rcx; ret
        pos = 512 + 0x90; Bytes("33c048890148894108488bc1c3");
        // 0x10a0 (StringView wrapper): sub rsp, 38h; lea rcx, [rsp+20h]; call 0x1090; mov rcx, rax; call 0x10d0; int3
        pos = 512 + 0xa0; Bytes("4883ec38488d4c2420"); Relative("e8", 0x1090); Bytes("488bc8"); Relative("e8", 0x10d0); Bytes("cc");
        // 0x10d0 (raise): sub rsp, 28h; call 0x1100; mov rcx, rax; xor edx, edx; call 0x1070; int3
        pos = 512 + 0xd0; Bytes("4883ec28"); Relative("e8", 0x1100); Bytes("488bc833d2"); Relative("e8", 0x1070); Bytes("cc");
        // 0x1100 (factory): push rdi; sub rsp, 20h; mov rdi, rcx; call corlib; lea r8, [type]; mov rcx, rax; lea rdx, [System];
        //   call class_from_name; mov rcx, rax; call inner_object_new; mov rcx, rax; mov rbx, rax; call object_init;
        //   cmp qword ptr [rdi+8], 0; jbe 0x1150; int3
        pos = 512 + 0x100;
        Bytes("574883ec20488bf9"); Relative("e8", 0x1030); Relative("4c8d05", 0x2438); Bytes("488bc8"); Relative("488d15", 0x2428);
        Relative("e8", 0x1040); Bytes("488bc8"); Relative("e8", 0x1078); Bytes("488bc8488bd8"); Relative("e8", 0x1060);
        Bytes("48837f080076"); int rel = 0x1150 - (pos - 512 + 4096 + 1); sample.Image[pos++] = (byte)rel; Bytes("cc");
        // 0x1150 (tail): mov rax, rbx; add rsp, 20h; pop rdi; ret
        pos = 512 + 0x150; Bytes("488bc34883c4205fc3");
        sample.Read((pe, _) =>
        {
            var exports = new ExceptionExports(pe, []);
            Assert.Equal(expected, exports.NullThrow(pe.Base + 0x1080));
            Assert.Equal(!expected, exports.BoundsThrow(pe.Base + 0x1080));
            // Direct call to the inner raise helper without the proven empty-StringView wrapper must be rejected.
            Assert.False(exports.NullThrow(pe.Base + 0x10d0));
            return 0;
        });

        if (expected)
        {
            // Clobbered factory epilogue (mov rax, rbx; mov rax, rdi; add rsp, 20h; pop rdi; ret) must be rejected.
            pos = 512 + 0x150; Bytes("488bc3488bc74883c4205fc3");
            sample.Read((pe, _) => { Assert.False(new ExceptionExports(pe, []).NullThrow(pe.Base + 0x1080)); return 0; });

            // Restore clean epilogue, then make il2cpp_object_new clobber RAX before returning (xor eax, eax; add rsp, 28h; ret).
            pos = 512 + 0x150; Bytes("488bc34883c4205fc3");
            pos = 512 + 0x50; Bytes("4883ec28"); Relative("e8", 0x1078); Bytes("33c04883c428c3");
            sample.Read((pe, _) => { Assert.False(new ExceptionExports(pe, []).NullThrow(pe.Base + 0x1080)); return 0; });

            // Restore il2cpp_object_new, then test rejected prologues:
            // (a) mutating [rdi+8] = 1, (b) caller stack write beyond home space (mov [rsp+0x88], rbx), (c) non-immediate sub rsp, rax, (d) 16-bit push ax.
            pos = 512 + 0x50; Bytes("4883ec28"); Relative("e8", 0x1078); Bytes("4883c428c3");
            foreach (string badPrologue in new[] { "574883ec20488bf948c7470801000000", "48899c2488000000574883ec20488bf9", "574829c4488bf9", "66504883ec20488bf9" })
            {
                pos = 512 + 0x100;
                Bytes(badPrologue); Relative("e8", 0x1030); Relative("4c8d05", 0x2438); Bytes("488bc8"); Relative("488d15", 0x2428);
                Relative("e8", 0x1040); Bytes("488bc8"); Relative("e8", 0x1078); Bytes("488bc8488bd8"); Relative("e8", 0x1060);
                Bytes("48837f080076"); int relMut = 0x1150 - (pos - 512 + 4096 + 1); sample.Image[pos++] = (byte)relMut; Bytes("cc");
                sample.Read((pe, _) => { Assert.False(new ExceptionExports(pe, []).NullThrow(pe.Base + 0x1080)); return 0; });
            }
        }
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
    public void ResolveStaticStorageAndInheritedReferenceOffsets()
    {
        var sample = new BinarySample();
        sample.Set(19, 16, -1);
        sample.Set(19, 68, 4);
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("Constant"), 0, 0x04000001,
            sample.Name("Current"), 1, 0x04000002, sample.Name("Child"), 2, 0x04000003,
            sample.Name("Scale"), 5, 0x04000004, sample.Name("Label"), 4, 0x04000005));
        sample.Tables[19].AddRange(BinarySample.Words(sample.Name("Derived"), 0, 3, -1, 2, -1, -1, 1,
            4, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0x02000002));
        sample.Set(20, 12, 2);
        foreach (var (i, bits) in new[] { 0x080050, 0x120010, 0x120000, 0x120000, 0x0e0050, 0x0c0000 }.Index())
        {
            sample.Pointer(1840 + i * 8, 1904 + i * 16);
            sample.Data(1904 + i * 16, i == 3 ? 1 : 0, 0, bits);
        }
        sample.Read((pe, metadata) =>
        {
            var types = new RuntimeTypes(pe, metadata, new(0, 0, pe.Base + 8192 + 1840, 6, 0, 0, [], [], [],
                [[0, 0, 16, 24], [0]], 30, 0, 0));
            Assert.Equal("Current", types.FieldAt(0, 0, true)?.Name);
            Assert.Equal("Current", types.ReferenceFieldAt(0, 0, true)?.Field.Name);
            Assert.Equal("Child", types.ReferenceFieldAt(1, 16, false)?.Field.Name);
            Assert.Null(types.ReferenceFieldAt(1, 0, true));
            Assert.Null(types.ReferenceFieldAt(1, 24, false));
            Assert.Equal((0, metadata.Fields[3]), types.FieldInHierarchy(1, 24, false));
            Assert.Null(types.FieldInHierarchy(1, 24, true));
            Assert.Null(types.FieldInHierarchy(1, 25, false));
            return 0;
        });
    }

    [Fact]
    public void ReadZeroInitializedBssFieldOffsetsForV271Registration()
    {
        var sample = new BinarySample(27, 32);
        sample.Generic(16, 88, false);
        // Expand .data VirtualSize beyond SizeOfRawData so [4096, 8192) is zero-filled BSS.
        BinarySample.Put(sample.Image, 432 + 8, 8192);
        sample.Tables[19][68] = 1;
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("ZeroOffsetField"), 0, 0x04000001));
        sample.Pointer(216, 1400);
        sample.Word(1400, BinarySample.Base + 8192 + 4096);
        var registration = sample.Read(Registrations.Find);
        Assert.Equal(16, registration.GenericStride);
        Assert.Equal(-88, registration.PointerOffset);
        Assert.Equal([0], registration.FieldOffsets[0]);
    }

    [Theory]
    [InlineData(27)]
    [InlineData(29)]
    public void ReadNonAsciiDefaultValueString(int version)
    {
        const string expected = "A中😀";
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(expected);
        var sample = new BinarySample(version, 32);
        int start = sample.Tables[8].Count;
        if (version < 29)
            sample.Tables[8].AddRange(BinarySample.Words(expected.Length));
        else
            sample.Tables[8].Add((byte)(utf8.Length << 1));
        sample.Tables[8].AddRange(utf8);
        sample.Read((_, metadata) =>
        {
            Assert.Equal(expected, DefaultValues.Read(metadata, new DefaultRow(0, 0, start), 0x0e));
            return 0;
        });
    }

    [Fact]
    public void ReadPeRawToBssStraddlingRange()
    {
        var sample = new BinarySample(27, 32);
        BinarySample.Put(sample.Image, 432 + 8, 8192);
        byte[] prefix = [0x11, 0x22, 0x33, 0x44];
        prefix.CopyTo(sample.Image, 1024 + 4092);
        sample.Read((pe, _) =>
        {
            ulong boundary = BinarySample.Base + 8192 + 4092;
            byte[] straddle = pe.Read(boundary, 8, System.Reflection.PortableExecutable.SectionCharacteristics.MemRead).ToArray();
            Assert.Equal<byte>([0x11, 0x22, 0x33, 0x44, 0, 0, 0, 0], straddle);
            Assert.Throws<InvalidDataException>(() => pe.Read(boundary, 8, System.Reflection.PortableExecutable.SectionCharacteristics.MemRead, literal: true));
            return 0;
        });
    }

    [Fact]
    public void VerifyPreV29WithoutDummyCannotExitZeroWhenAttributesExist()
    {
        var sample = new BinarySample(27, 32);
        sample.Set(20, 36, 1);
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            string refs = Path.Combine(AppContext.BaseDirectory, "reference");
            string supplied = Directory.CreateDirectory(Path.Combine(root, "supplied")).FullName;
            var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                "Sample",
                [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public class DoubleConstReturnSample { public double Read() => 1.0; }")],
                [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(Path.Combine(refs, "System.Runtime.dll"))],
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
            using (var stream = File.Create(Path.Combine(supplied, "Sample.dll")))
                Assert.True(compilation.Emit(stream).Success);
            string work = Path.Combine(root, "work");
            Assert.Equal(2, Program.Main(["verify", "--binary", binary, "--metadata", metadata, "--out", work, "--reference", refs, "--assemblies", supplied]));
            var report = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            Assert.Contains(report.Items.SelectMany(i => i.Unresolved), u => u.Contains("pre-v29 custom attributes", StringComparison.Ordinal));
            return 0;
        });
    }

    [Theory]
    [InlineData(16, 88)]
    [InlineData(12, 80)]
    public void RejectTwoUsableGenericTables(int stride, int offset)
    {
        var sample = new BinarySample();
        sample.Generic(stride, offset, true);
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

    static void EmitLeaRip(Iced.Intel.Assembler a, Iced.Intel.Register reg, ulong address) =>
        a.AddInstruction(Iced.Intel.Instruction.Create(Iced.Intel.Code.Lea_r64_m, reg, new Iced.Intel.MemoryOperand(Iced.Intel.Register.RIP, (long)address)));

    [Fact]
    public void ResolveMsvcImageBaseRelativeJumpTable()
    {
        var sample = new BinarySample();
        const ulong start = BinarySample.Base + 0x1000;
        const uint tableRva = 0x1060;
        var a = new Iced.Intel.Assembler(64);
        var def = a.CreateLabel();
        var c0 = a.CreateLabel();
        var c1 = a.CreateLabel();
        var c2 = a.CreateLabel();
        var c3 = a.CreateLabel();

        a.cmp(Iced.Intel.AssemblerRegisters.ecx, 3);
        a.ja(def);
        EmitLeaRip(a, Iced.Intel.Register.RDX, BinarySample.Base);
        a.mov(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.__dword_ptr[Iced.Intel.AssemblerRegisters.rdx + Iced.Intel.AssemblerRegisters.rcx * 4 + (int)tableRva]);
        a.add(Iced.Intel.AssemblerRegisters.rax, Iced.Intel.AssemblerRegisters.rdx);
        a.jmp(Iced.Intel.AssemblerRegisters.rax);

        a.Label(ref c0); a.mov(Iced.Intel.AssemblerRegisters.eax, 10); a.ret();
        a.Label(ref c1); a.mov(Iced.Intel.AssemblerRegisters.eax, 20); a.ret();
        a.Label(ref c2); a.mov(Iced.Intel.AssemblerRegisters.eax, 30); a.ret();
        a.Label(ref c3); a.mov(Iced.Intel.AssemblerRegisters.eax, 40); a.ret();
        a.Label(ref def); a.xor(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.eax); a.ret();

        using var ms = new MemoryStream();
        var result = a.Assemble(new Iced.Intel.StreamCodeWriter(ms), start, Iced.Intel.BlockEncoderOptions.ReturnNewInstructionOffsets);
        byte[] code = ms.ToArray();
        Assert.True(code.Length <= 0x60);
        code.CopyTo(sample.Image, 512);

        ulong[] expected = [result.GetLabelRIP(c0), result.GetLabelRIP(c1), result.GetLabelRIP(c2), result.GetLabelRIP(c3)];
        for (int i = 0; i < 4; i++)
            BinarySample.Put(sample.Image, 512 + 0x60 + i * 4, (int)(expected[i] - BinarySample.Base));

        sample.Read((pe, _) =>
        {
            var method = PhysicalMethods.Trace(pe, start, [start]);
            Assert.True(method.Complete);
            var table = Assert.Single(method.Tables);
            Assert.Equal(expected, table.Targets);
            Assert.Equal(result.GetLabelRIP(def), table.Default);
            var blocks = ControlFlow.Split(method, start, new HashSet<ulong> { start });
            var jmpBlock = Assert.Single(blocks, b => b.Instructions[^1].FlowControl == Iced.Intel.FlowControl.IndirectBranch);
            Assert.Equal(4, jmpBlock.Edges.Length);
            Assert.All(jmpBlock.Edges, e => Assert.Equal("case", e.Kind));
            Assert.Equal(expected.Order(), jmpBlock.Edges.Select(e => e.Target).Order());
            return 0;
        });
    }

    [Fact]
    public void ResolveMsvcByteIndexIndirectJumpTable()
    {
        var sample = new BinarySample();
        const ulong start = BinarySample.Base + 0x1000;
        const uint indexTableRva = 0x1070;
        const uint jumpTableRva = 0x1080;
        var a = new Iced.Intel.Assembler(64);
        var def = a.CreateLabel();
        var arm0 = a.CreateLabel();
        var arm1 = a.CreateLabel();
        var arm2 = a.CreateLabel();

        a.cmp(Iced.Intel.AssemblerRegisters.ecx, 5);
        a.ja(def);
        EmitLeaRip(a, Iced.Intel.Register.RDX, BinarySample.Base);
        a.movzx(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.__byte_ptr[Iced.Intel.AssemblerRegisters.rdx + Iced.Intel.AssemblerRegisters.rcx + (int)indexTableRva]);
        a.mov(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.__dword_ptr[Iced.Intel.AssemblerRegisters.rdx + Iced.Intel.AssemblerRegisters.rax * 4 + (int)jumpTableRva]);
        a.add(Iced.Intel.AssemblerRegisters.rax, Iced.Intel.AssemblerRegisters.rdx);
        a.jmp(Iced.Intel.AssemblerRegisters.rax);

        a.Label(ref arm0); a.mov(Iced.Intel.AssemblerRegisters.eax, 1); a.ret();
        a.Label(ref arm1); a.mov(Iced.Intel.AssemblerRegisters.eax, 2); a.ret();
        a.Label(ref arm2); a.mov(Iced.Intel.AssemblerRegisters.eax, 3); a.ret();
        a.Label(ref def); a.xor(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.eax); a.ret();

        using var ms = new MemoryStream();
        var result = a.Assemble(new Iced.Intel.StreamCodeWriter(ms), start, Iced.Intel.BlockEncoderOptions.ReturnNewInstructionOffsets);
        byte[] code = ms.ToArray();
        Assert.True(code.Length <= 0x70);
        code.CopyTo(sample.Image, 512);

        // Cases 0..5 map through byte index table [0, 1, 0, 2, 1, 2] to 3 unique jump-table arms.
        new byte[] { 0, 1, 0, 2, 1, 2 }.CopyTo(sample.Image, 512 + 0x70);
        ulong[] arms = [result.GetLabelRIP(arm0), result.GetLabelRIP(arm1), result.GetLabelRIP(arm2)];
        for (int i = 0; i < 3; i++)
            BinarySample.Put(sample.Image, 512 + 0x80 + i * 4, (int)(arms[i] - BinarySample.Base));

        sample.Read((pe, _) =>
        {
            var method = PhysicalMethods.Trace(pe, start, [start]);
            Assert.True(method.Complete);
            var table = Assert.Single(method.Tables);
            Assert.Equal([arms[0], arms[1], arms[0], arms[2], arms[1], arms[2]], table.Targets);
            var blocks = ControlFlow.Split(method, start, new HashSet<ulong> { start });
            var jmpBlock = Assert.Single(blocks, b => b.Instructions[^1].FlowControl == Iced.Intel.FlowControl.IndirectBranch);
            Assert.Equal(3, jmpBlock.Edges.Length);
            Assert.Equal(new long[] { 0, 2 }, Assert.Single(jmpBlock.Edges, e => e.Target == arms[0]).Cases);
            Assert.Equal(new long[] { 1, 4 }, Assert.Single(jmpBlock.Edges, e => e.Target == arms[1]).Cases);
            Assert.Equal(new long[] { 3, 5 }, Assert.Single(jmpBlock.Edges, e => e.Target == arms[2]).Cases);
            return 0;
        });
    }

    [Fact]
    public void ResolveTableRelativeSignedOffsetJumpTable()
    {
        var sample = new BinarySample();
        const ulong start = BinarySample.Base + 0x1000;
        const ulong tableAddr = BinarySample.Base + 0x1060;
        var a = new Iced.Intel.Assembler(64);
        var def = a.CreateLabel();
        var c0 = a.CreateLabel();
        var c1 = a.CreateLabel();
        var c2 = a.CreateLabel();
        var c3 = a.CreateLabel();

        a.cmp(Iced.Intel.AssemblerRegisters.ecx, 3);
        a.ja(def);
        EmitLeaRip(a, Iced.Intel.Register.RDX, tableAddr);
        a.movsxd(Iced.Intel.AssemblerRegisters.rax, Iced.Intel.AssemblerRegisters.__dword_ptr[Iced.Intel.AssemblerRegisters.rdx + Iced.Intel.AssemblerRegisters.rcx * 4]);
        a.add(Iced.Intel.AssemblerRegisters.rax, Iced.Intel.AssemblerRegisters.rdx);
        a.jmp(Iced.Intel.AssemblerRegisters.rax);

        a.Label(ref c0); a.mov(Iced.Intel.AssemblerRegisters.eax, 11); a.ret();
        a.Label(ref c1); a.mov(Iced.Intel.AssemblerRegisters.eax, 22); a.ret();
        a.Label(ref c2); a.mov(Iced.Intel.AssemblerRegisters.eax, 33); a.ret();
        a.Label(ref c3); a.mov(Iced.Intel.AssemblerRegisters.eax, 44); a.ret();
        a.Label(ref def); a.xor(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.eax); a.ret();

        using var ms = new MemoryStream();
        var result = a.Assemble(new Iced.Intel.StreamCodeWriter(ms), start, Iced.Intel.BlockEncoderOptions.ReturnNewInstructionOffsets);
        byte[] code = ms.ToArray();
        Assert.True(code.Length <= 0x60);
        code.CopyTo(sample.Image, 512);

        ulong[] expected = [result.GetLabelRIP(c0), result.GetLabelRIP(c1), result.GetLabelRIP(c2), result.GetLabelRIP(c3)];
        for (int i = 0; i < 4; i++)
            BinarySample.Put(sample.Image, 512 + 0x60 + i * 4, checked((int)((long)expected[i] - (long)tableAddr)));

        sample.Read((pe, _) =>
        {
            var method = PhysicalMethods.Trace(pe, start, [start]);
            Assert.True(method.Complete);
            var table = Assert.Single(method.Tables);
            Assert.Equal(expected, table.Targets);
            return 0;
        });
    }

    [Fact]
    public void RejectOutOfBoundsJumpTableTarget()
    {
        var sample = new BinarySample();
        const ulong start = BinarySample.Base + 0x1000;
        const ulong sibling = BinarySample.Base + 0x1080;
        const uint tableRva = 0x1060;
        var a = new Iced.Intel.Assembler(64);
        var def = a.CreateLabel();
        var c0 = a.CreateLabel();

        a.cmp(Iced.Intel.AssemblerRegisters.ecx, 1);
        a.ja(def);
        EmitLeaRip(a, Iced.Intel.Register.RDX, BinarySample.Base);
        a.mov(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.__dword_ptr[Iced.Intel.AssemblerRegisters.rdx + Iced.Intel.AssemblerRegisters.rcx * 4 + (int)tableRva]);
        a.add(Iced.Intel.AssemblerRegisters.rax, Iced.Intel.AssemblerRegisters.rdx);
        a.jmp(Iced.Intel.AssemblerRegisters.rax);

        a.Label(ref c0); a.mov(Iced.Intel.AssemblerRegisters.eax, 1); a.ret();
        a.Label(ref def); a.xor(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.eax); a.ret();

        using var ms = new MemoryStream();
        var result = a.Assemble(new Iced.Intel.StreamCodeWriter(ms), start, Iced.Intel.BlockEncoderOptions.ReturnNewInstructionOffsets);
        ms.ToArray().CopyTo(sample.Image, 512);

        // Case 1 points into another method entry at sibling (outside this method's extent).
        BinarySample.Put(sample.Image, 512 + 0x60, (int)(result.GetLabelRIP(c0) - BinarySample.Base));
        BinarySample.Put(sample.Image, 512 + 0x64, (int)(sibling - BinarySample.Base));
        sample.Image[512 + 0x80] = 0xc3;

        sample.Read((pe, _) =>
        {
            var method = PhysicalMethods.Trace(pe, start, [start, sibling]);
            Assert.False(method.Complete);
            Assert.Empty(method.Tables);
            return 0;
        });
    }

    [Fact]
    public void RejectHoistedVolatileBaseClobberedByCall()
    {
        var sample = new BinarySample();
        const ulong start = BinarySample.Base + 0x1000;
        const ulong helper = BinarySample.Base + 0x1090;
        const uint tableRva = 0x1070;
        var a = new Iced.Intel.Assembler(64);
        var def = a.CreateLabel();
        var c0 = a.CreateLabel();
        var c1 = a.CreateLabel();

        // Entry loads image base into volatile RDX, then calls helper (clobbering RDX under Win64 ABI).
        EmitLeaRip(a, Iced.Intel.Register.RDX, BinarySample.Base);
        a.call(helper);
        a.cmp(Iced.Intel.AssemblerRegisters.eax, 1);
        a.ja(def);
        a.mov(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.__dword_ptr[Iced.Intel.AssemblerRegisters.rdx + Iced.Intel.AssemblerRegisters.rax * 4 + (int)tableRva]);
        a.add(Iced.Intel.AssemblerRegisters.rax, Iced.Intel.AssemblerRegisters.rdx);
        a.jmp(Iced.Intel.AssemblerRegisters.rax);

        a.Label(ref c0); a.mov(Iced.Intel.AssemblerRegisters.eax, 1); a.ret();
        a.Label(ref c1); a.mov(Iced.Intel.AssemblerRegisters.eax, 2); a.ret();
        a.Label(ref def); a.xor(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.eax); a.ret();

        using var ms = new MemoryStream();
        var result = a.Assemble(new Iced.Intel.StreamCodeWriter(ms), start, Iced.Intel.BlockEncoderOptions.ReturnNewInstructionOffsets);
        ms.ToArray().CopyTo(sample.Image, 512);
        BinarySample.Put(sample.Image, 512 + 0x70, (int)(result.GetLabelRIP(c0) - BinarySample.Base));
        BinarySample.Put(sample.Image, 512 + 0x74, (int)(result.GetLabelRIP(c1) - BinarySample.Base));
        sample.Image[512 + 0x90] = 0xc3;

        sample.Read((pe, _) =>
        {
            var method = PhysicalMethods.Trace(pe, start, [start, helper]);
            Assert.False(method.Complete);
            Assert.Empty(method.Tables);
            return 0;
        });
    }

    [Fact]
    public void RejectHoistedBaseWithNonEpiloguePop()
    {
        var sample = new BinarySample();
        const ulong start = BinarySample.Base + 0x1000;
        const uint tableRva = 0x1070;
        var a = new Iced.Intel.Assembler(64);
        var def = a.CreateLabel();
        var c0 = a.CreateLabel();
        var c1 = a.CreateLabel();
        var after = a.CreateLabel();

        // Entry loads image base into callee-saved R12, but a non-epilogue pop overwrites R12 before the switch.
        EmitLeaRip(a, Iced.Intel.Register.R12, BinarySample.Base);
        a.jmp(after);
        a.Label(ref after);
        a.pop(Iced.Intel.AssemblerRegisters.r12);
        a.cmp(Iced.Intel.AssemblerRegisters.ecx, 1);
        a.ja(def);
        a.mov(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.__dword_ptr[Iced.Intel.AssemblerRegisters.r12 + Iced.Intel.AssemblerRegisters.rcx * 4 + (int)tableRva]);
        a.add(Iced.Intel.AssemblerRegisters.rax, Iced.Intel.AssemblerRegisters.r12);
        a.jmp(Iced.Intel.AssemblerRegisters.rax);

        a.Label(ref c0); a.mov(Iced.Intel.AssemblerRegisters.eax, 1); a.ret();
        a.Label(ref c1); a.mov(Iced.Intel.AssemblerRegisters.eax, 2); a.ret();
        a.Label(ref def); a.xor(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.eax); a.ret();

        using var ms = new MemoryStream();
        var result = a.Assemble(new Iced.Intel.StreamCodeWriter(ms), start, Iced.Intel.BlockEncoderOptions.ReturnNewInstructionOffsets);
        ms.ToArray().CopyTo(sample.Image, 512);
        BinarySample.Put(sample.Image, 512 + 0x70, (int)(result.GetLabelRIP(c0) - BinarySample.Base));
        BinarySample.Put(sample.Image, 512 + 0x74, (int)(result.GetLabelRIP(c1) - BinarySample.Base));

        sample.Read((pe, _) =>
        {
            var method = PhysicalMethods.Trace(pe, start, [start]);
            Assert.False(method.Complete);
            Assert.Empty(method.Tables);
            return 0;
        });
    }

    [Fact]
    public void RejectSwitchWithBranchBypassingLocalShift()
    {
        var sample = new BinarySample();
        const ulong start = BinarySample.Base + 0x1000;
        const uint tableRva = 0x1070;
        var a = new Iced.Intel.Assembler(64);
        var atCmp = a.CreateLabel();
        var def = a.CreateLabel();
        var c0 = a.CreateLabel();
        var c1 = a.CreateLabel();

        // Conditional branch jumps directly to cmp, bypassing `sub ecx, 10`.
        a.test(Iced.Intel.AssemblerRegisters.edx, Iced.Intel.AssemblerRegisters.edx);
        a.je(atCmp);
        a.sub(Iced.Intel.AssemblerRegisters.ecx, 10);
        a.Label(ref atCmp);
        a.cmp(Iced.Intel.AssemblerRegisters.ecx, 1);
        a.ja(def);
        EmitLeaRip(a, Iced.Intel.Register.RDX, BinarySample.Base);
        a.mov(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.__dword_ptr[Iced.Intel.AssemblerRegisters.rdx + Iced.Intel.AssemblerRegisters.rcx * 4 + (int)tableRva]);
        a.add(Iced.Intel.AssemblerRegisters.rax, Iced.Intel.AssemblerRegisters.rdx);
        a.jmp(Iced.Intel.AssemblerRegisters.rax);

        a.Label(ref c0); a.mov(Iced.Intel.AssemblerRegisters.eax, 1); a.ret();
        a.Label(ref c1); a.mov(Iced.Intel.AssemblerRegisters.eax, 2); a.ret();
        a.Label(ref def); a.xor(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.eax); a.ret();

        using var ms = new MemoryStream();
        var result = a.Assemble(new Iced.Intel.StreamCodeWriter(ms), start, Iced.Intel.BlockEncoderOptions.ReturnNewInstructionOffsets);
        ms.ToArray().CopyTo(sample.Image, 512);
        BinarySample.Put(sample.Image, 512 + 0x70, (int)(result.GetLabelRIP(c0) - BinarySample.Base));
        BinarySample.Put(sample.Image, 512 + 0x74, (int)(result.GetLabelRIP(c1) - BinarySample.Base));

        sample.Read((pe, _) =>
        {
            var method = PhysicalMethods.Trace(pe, start, [start]);
            Assert.False(method.Complete);
            Assert.Empty(method.Tables);
            return 0;
        });
    }

    [Fact]
    public void RollbackPartialSpeculativeJumpTableOnMidInstructionTarget()
    {
        var sample = new BinarySample();
        const ulong start = BinarySample.Base + 0x1000;
        const uint tableRva = 0x1070;
        var a = new Iced.Intel.Assembler(64);
        var def = a.CreateLabel();
        var c0 = a.CreateLabel();

        a.cmp(Iced.Intel.AssemblerRegisters.ecx, 1);
        a.ja(def);
        EmitLeaRip(a, Iced.Intel.Register.RDX, BinarySample.Base);
        a.mov(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.__dword_ptr[Iced.Intel.AssemblerRegisters.rdx + Iced.Intel.AssemblerRegisters.rcx * 4 + (int)tableRva]);
        a.add(Iced.Intel.AssemblerRegisters.rax, Iced.Intel.AssemblerRegisters.rdx);
        a.jmp(Iced.Intel.AssemblerRegisters.rax);

        a.Label(ref c0); a.mov(Iced.Intel.AssemblerRegisters.eax, 0x12345678); a.ret();
        a.Label(ref def); a.xor(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.eax); a.ret();

        using var ms = new MemoryStream();
        var result = a.Assemble(new Iced.Intel.StreamCodeWriter(ms), start, Iced.Intel.BlockEncoderOptions.ReturnNewInstructionOffsets);
        ms.ToArray().CopyTo(sample.Image, 512);
        ulong c0Rip = result.GetLabelRIP(c0);
        // Case 0 is valid; case 1 lands 1 byte into the 5-byte `mov eax, imm32` instruction.
        BinarySample.Put(sample.Image, 512 + 0x70, (int)(c0Rip - BinarySample.Base));
        BinarySample.Put(sample.Image, 512 + 0x74, (int)(c0Rip + 1 - BinarySample.Base));

        sample.Read((pe, _) =>
        {
            var method = PhysicalMethods.Trace(pe, start, [start]);
            Assert.False(method.Complete);
            Assert.Empty(method.Tables);
            Assert.DoesNotContain(method.Instructions, i => i.IP == c0Rip);
            return 0;
        });
    }

    [Theory]
    [InlineData("high-byte")]
    [InlineData("narrow-overflow")]
    [InlineData("sub32-dest")]
    public void RejectUnsafePostGuardIndexMoves(string mode)
    {
        var sample = new BinarySample();
        const ulong start = BinarySample.Base + 0x1000;
        const uint tableRva = 0x1070;
        var a = new Iced.Intel.Assembler(64);
        var def = a.CreateLabel();
        var c0 = a.CreateLabel();
        var c1 = a.CreateLabel();

        a.cmp(Iced.Intel.AssemblerRegisters.ecx, mode == "narrow-overflow" ? 300 : 1);
        a.ja(def);
        if (mode == "high-byte")
            a.movzx(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.ch);
        else if (mode == "narrow-overflow")
            a.movzx(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.cl);
        else
            a.mov(Iced.Intel.AssemblerRegisters.al, Iced.Intel.AssemblerRegisters.cl);
        EmitLeaRip(a, Iced.Intel.Register.RDX, BinarySample.Base);
        a.mov(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.__dword_ptr[Iced.Intel.AssemblerRegisters.rdx + Iced.Intel.AssemblerRegisters.rax * 4 + (int)tableRva]);
        a.add(Iced.Intel.AssemblerRegisters.rax, Iced.Intel.AssemblerRegisters.rdx);
        a.jmp(Iced.Intel.AssemblerRegisters.rax);

        a.Label(ref c0); a.mov(Iced.Intel.AssemblerRegisters.eax, 1); a.ret();
        a.Label(ref c1); a.mov(Iced.Intel.AssemblerRegisters.eax, 2); a.ret();
        a.Label(ref def); a.xor(Iced.Intel.AssemblerRegisters.eax, Iced.Intel.AssemblerRegisters.eax); a.ret();

        using var ms = new MemoryStream();
        var result = a.Assemble(new Iced.Intel.StreamCodeWriter(ms), start, Iced.Intel.BlockEncoderOptions.ReturnNewInstructionOffsets);
        ms.ToArray().CopyTo(sample.Image, 512);
        BinarySample.Put(sample.Image, 512 + 0x70, (int)(result.GetLabelRIP(c0) - BinarySample.Base));
        BinarySample.Put(sample.Image, 512 + 0x74, (int)(result.GetLabelRIP(c1) - BinarySample.Base));

        sample.Read((pe, _) =>
        {
            var method = PhysicalMethods.Trace(pe, start, [start]);
            Assert.False(method.Complete);
            Assert.Empty(method.Tables);
            return 0;
        });
    }
}

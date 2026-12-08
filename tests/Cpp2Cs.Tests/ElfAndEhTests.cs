using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;
using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed class ElfAndEhTests
{
    [Theory]
    [InlineData("32bit")]
    [InlineData("big-endian")]
    [InlineData("aarch64")]
    [InlineData("truncated")]
    [InlineData("no-load")]
    [InlineData("bad-phdr")]
    public void RejectNonAmd64OrCorruptElf(string fault)
    {
        byte[] elf = new byte[256];
        "\u007fELF"u8.CopyTo(elf);
        elf[4] = fault == "32bit" ? (byte)1 : (byte)2;
        elf[5] = fault == "big-endian" ? (byte)2 : (byte)1;
        elf[6] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(16), 3); // ET_DYN
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(18), fault == "aarch64" ? (ushort)183 : (ushort)62);
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(32), fault == "bad-phdr" ? 9999UL : 64UL);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(54), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(56), fault == "no-load" ? (ushort)0 : (ushort)1);
        if (fault == "truncated") elf = elf[..32];

        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, elf);
            using var mapped = new MappedFile(path);
            Assert.Throws<InvalidDataException>(() => BinaryImages.Open(mapped));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReadElfBssAndRawToBssStraddlingRange()
    {
        byte[] elf = new byte[256];
        "ELF"u8.CopyTo(elf);
        elf[4] = 2; // 64-bit
        elf[5] = 1; // little-endian
        elf[6] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(16), 3); // ET_DYN
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(18), 62); // AMD64
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(32), 64UL); // phoff
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(54), 56); // phentsize
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(56), 1); // phnum
        // Single RW PT_LOAD segment: vaddr=0x4000, offset=128, filesz=16, memsz=64
        int ph = 64;
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(ph), 1u); // PT_LOAD
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(ph + 4), 6u); // PF_R | PF_W
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(ph + 8), 128UL);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(ph + 16), 0x4000UL);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(ph + 32), 16UL);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(ph + 40), 64UL);
        new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }.CopyTo(elf, 128 + 12);

        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, elf);
            using var mapped = new MappedFile(path);
            var image = BinaryImages.Open(mapped);
            Assert.Equal<byte>([0, 0, 0, 0], image.Read(0x4010UL, 4, SectionCharacteristics.MemRead).ToArray());
            Assert.Equal<byte>([0xAA, 0xBB, 0xCC, 0xDD, 0, 0, 0, 0], image.Read(0x400CUL, 8, SectionCharacteristics.MemRead).ToArray());
            Assert.Throws<InvalidDataException>(() => image.Read(0x4010UL, 4, SectionCharacteristics.MemRead, literal: true));
            Assert.Throws<InvalidDataException>(() => image.Read(0x4010UL, 4, SectionCharacteristics.MemExecute));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SysVAbiLowersRegistersAndPackedVector3()
    {
        var sysv = new SysV();
        Assert.Equal(Register.RDI, sysv.Argument(0, false).Register);
        Assert.Equal(Register.RSI, sysv.Argument(1, false).Register);
        Assert.Equal(Register.RDX, sysv.Argument(2, false).Register);
        Assert.Equal(Register.RCX, sysv.Argument(3, false).Register);
        Assert.Equal(Register.R8, sysv.Argument(4, false).Register);
        Assert.Equal(Register.R9, sysv.Argument(5, false).Register);
        Assert.Equal(Register.None, sysv.Argument(6, false).Register);
        Assert.Equal(0, sysv.Argument(6, false).StackOffset);
        Assert.Equal(Register.XMM0, sysv.Argument(0, true).Register);
        Assert.Equal(Register.XMM7, sysv.Argument(7, true).Register);
        Assert.Equal(Register.None, sysv.Argument(8, true).Register);
        Assert.Equal((Register.XMM0, Register.XMM1), sysv.Vector3Location(0));
        Assert.Equal((Register.XMM2, Register.XMM3), sysv.Vector3Location(2));
        Assert.Null(sysv.Vector3Location(7));
        Assert.False(sysv.UsesHiddenBuffer(12));
        Assert.False(sysv.UsesHiddenBuffer(16));
        Assert.True(sysv.UsesHiddenBuffer(24));

        // Independent GPR/SSE counters: (int, float, int) -> RDI, XMM0, RSI
        var cursor = new AbiCursor(sysv);
        Assert.Equal(Register.RDI, cursor.Next(ParamClass.Integer).Location.Register);
        Assert.Equal(Register.XMM0, cursor.Next(ParamClass.Float).Location.Register);
        Assert.Equal(Register.RSI, cursor.Next(ParamClass.Integer).Location.Register);

        // Packed Vector3 after 7 float args spills to stack without consuming a GPR or mutating floatIndex
        var spill = new AbiCursor(sysv);
        for (int i = 0; i < 7; i++)
            Assert.Equal(Register.XMM0 + i, spill.Next(ParamClass.Float).Location.Register);
        var vecSlot = spill.Next(ParamClass.PackedVector3);
        Assert.Equal(Register.None, vecSlot.Location.Register);
        Assert.Equal(0, vecSlot.Location.StackOffset);
        Assert.Equal(16, vecSlot.StackBytes);
        // Next float STILL gets XMM7, and first int STILL gets RDI!
        Assert.Equal(Register.XMM7, spill.Next(ParamClass.Float).Location.Register);
        Assert.Equal(Register.RDI, spill.Next(ParamClass.Integer).Location.Register);
        // Subsequent stack arg starts after the 16-byte spilled Vector3
        Assert.Equal(16, spill.Next(ParamClass.Float).Location.StackOffset);

        // 3-int (12-byte) struct spans TwoIntegers (RDI + RSI), so the following int lands in RDX
        var intAgg = new AbiCursor(sysv);
        var threeIntSlot = intAgg.Next(ParamClass.TwoIntegers);
        Assert.Equal(Register.RDI, threeIntSlot.Location.Register);
        Assert.Equal(Register.RSI, threeIntSlot.SecondRegister);
        Assert.Equal(Register.RDX, intAgg.Next(ParamClass.Integer).Location.Register);
        // Spilling TwoIntegers when only 1 GPR (R9) remains spills to stack without consuming R9
        intAgg.Next(ParamClass.Integer); // RCX
        intAgg.Next(ParamClass.Integer); // R8
        var spilledIntAgg = intAgg.Next(ParamClass.TwoIntegers);
        Assert.Equal(Register.None, spilledIntAgg.Location.Register);
        Assert.Equal(16, spilledIntAgg.StackBytes);
        Assert.Equal(Register.R9, intAgg.Next(ParamClass.Integer).Location.Register);

        // 24-byte MEMORY-class struct travels on stack (24 bytes) WITHOUT consuming any GPR; following int binds RDI!
        var memCursor = new AbiCursor(sysv);
        var memSlot = memCursor.Next(ParamClass.Memory, 24);
        Assert.Equal(Register.None, memSlot.Location.Register);
        Assert.Equal(0, memSlot.Location.StackOffset);
        Assert.Equal(24, memSlot.StackBytes);
        Assert.Equal(Register.RDI, memCursor.Next(ParamClass.Integer).Location.Register);

        // Mixed 16-byte struct { int i; double d; } -> IntThenFloat (RDI + XMM0), following int binds RSI (not RDX)!
        var mixedCursor = new AbiCursor(sysv);
        var mixedSlot = mixedCursor.Next(ParamClass.IntThenFloat, 16);
        Assert.Equal(Register.RDI, mixedSlot.Location.Register);
        Assert.Equal(Register.XMM0, mixedSlot.SecondRegister);
        Assert.Equal(Register.RSI, mixedCursor.Next(ParamClass.Integer).Location.Register);
    }

    [Fact]
    public void SysVEndToEndCallAnalysisRetainsBothVector3XmmRegistersAndFollowingInt()
    {
        // Build an ELF64 SysV binary with 2 static methods:
        //   0: Caller(UnityEngine.Vector3 pos, int tag) -> calls Callee(pos, tag) with XMM0=pos.xy, XMM1=pos.z, RDI=tag
        //   1: Callee(UnityEngine.Vector3 pos, int tag) -> ret
        var (elfBytes, metaBytes) = BuildElfVector3CallSample();
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string elfPath = Path.Combine(dir, "vec3_call.so");
            string metaPath = Path.Combine(dir, "meta.dat");
            File.WriteAllBytes(elfPath, elfBytes);
            File.WriteAllBytes(metaPath, metaBytes);

            using var mapped = new MappedFile(elfPath);
            using var metaFile = new MappedFile(metaPath);
            var image = BinaryImages.Open(mapped);
            var metadata = new Metadata(metaFile);
            var reg = Registrations.Find(image, metadata);
            var types = new RuntimeTypes(image, metadata, reg);

            var contracts = Slice.Extract(image, metadata, reg, types, "Sample.dll!0x06000001");
            var contract = Assert.Single(contracts);
            var call = Assert.Single(contract.Calls);
            Assert.Equal(2, call.Arguments.Length);
            // Vector3 argument retains BOTH XMM0 (arg0.xy) and XMM1 (arg0.z)
            Assert.Equal("UnityEngine.Vector3", call.Arguments[0].Type);
            Assert.Equal("arg0.xy", call.Arguments[0].Value?.Text);
            Assert.Equal("arg0.z", call.Arguments[0].SecondValue?.Text);
            // Following int argument binds via RDI (arg1)
            Assert.Equal("System.Int32", call.Arguments[1].Type);
            Assert.Equal("arg1", call.Arguments[1].Value?.Text);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SysVCallAnalysisBindsIndependentRegistersHiddenResultAndPackedVector3()
    {
        // Build a synthetic ELF64 SysV binary with 2 methods on DoubleConstReturnSample:
        //   0: Caller(Vector3 pos, int a, float b, int c) -> calls Callee(a, b, c) with RDI=a, XMM0=b, RSI=c
        //   1: Callee(int x, float y, int z) -> returns BigStruct (24 bytes, hidden result in RDI)
        var (elfBytes, metaBytes) = BuildElfSample();
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string elfPath = Path.Combine(dir, "sysv_call.so");
            string metaPath = Path.Combine(dir, "meta.dat");
            File.WriteAllBytes(elfPath, elfBytes);
            File.WriteAllBytes(metaPath, metaBytes);

            using var mapped = new MappedFile(elfPath);
            using var metaFile = new MappedFile(metaPath);
            var image = BinaryImages.Open(mapped);
            var metadata = new Metadata(metaFile);
            var reg = Registrations.Find(image, metadata);
            var types = new RuntimeTypes(image, metadata, reg);

            // Verify CallFrame + AbiCursor on SysV for outgoing (int, float, int) and hidden buffer in RDI
            var sysv = new SysV();
            var frame = new CallFrame();
            frame.Assign(Register.RDI, new("buffer", "result"));
            frame.Assign(Register.RSI, new("integer", "10", 10));
            frame.Assign(Register.XMM0, new("scalar", "1.5f", 0x3fc00000));
            frame.Assign(Register.RDX, new("integer", "20", 20));

            var cursor = new AbiCursor(sysv);
            Assert.Equal("result", frame.LocationValue(cursor.Next(ParamClass.Integer).Location)!.Text); // hidden buffer in RDI
            Assert.Equal(10ul, frame.LocationValue(cursor.Next(ParamClass.Integer).Location)!.Bits);      // int in RSI
            Assert.Equal("1.5f", frame.LocationValue(cursor.Next(ParamClass.Float).Location)!.Text);      // float in XMM0
            Assert.Equal(20ul, frame.LocationValue(cursor.Next(ParamClass.Integer).Location)!.Bits);      // int in RDX

            // Verify packed Vector3 in XMM0/XMM1 + integer arg in RDI
            var vecFrame = new CallFrame();
            var vecCursor = new AbiCursor(sysv);
            var vecSlot = vecCursor.Next(ParamClass.PackedVector3);
            Assert.Equal(Register.XMM0, vecSlot.Location.Register);
            Assert.Equal(Register.XMM1, vecSlot.SecondRegister);
            vecFrame.Assign(vecSlot.Location.Register, new("parameter", "arg0.xy"));
            vecFrame.Assign(vecSlot.SecondRegister, new("parameter", "arg0.z"));
            var intSlot = vecCursor.Next(ParamClass.Integer);
            Assert.Equal(Register.RDI, intSlot.Location.Register);
            vecFrame.Assign(intSlot.Location.Register, new("integer", "7", 7));
            Assert.Equal("arg0.xy", vecFrame.Value(Register.XMM0)!.Text);
            Assert.Equal("arg0.z", vecFrame.Value(Register.XMM1)!.Text);
            Assert.Equal(7ul, vecFrame.Value(Register.RDI)!.Bits);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Elf64RelocationBackedMethodTableAndNullOrOutOfBoundsLsda()
    {
        // 1. Relocation-backed method pointer table (raw bytes = 0, populated via R_X86_64_RELATIVE)
        var (elfBytes, metaBytes) = BuildElfSample(relocateMethodPointer: true);
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string elfPath = Path.Combine(dir, "reloc.so");
            string metaPath = Path.Combine(dir, "meta.dat");
            File.WriteAllBytes(elfPath, elfBytes);
            File.WriteAllBytes(metaPath, metaBytes);
            using var mapped = new MappedFile(elfPath);
            using var metaFile = new MappedFile(metaPath);
            var image = BinaryImages.Open(mapped);
            var metadata = new Metadata(metaFile);
            var reg = Registrations.Find(image, metadata);
            Assert.Equal(0x401000UL, reg.Entries[0]);

            // 2. Zero PC-relative LSDA must yield HasHandler=false and empty LandingPads
            var (zeroLsdaElf, _) = BuildElfSample(zeroLsda: true);
            string zeroPath = Path.Combine(dir, "zero_lsda.so");
            File.WriteAllBytes(zeroPath, zeroLsdaElf);
            using var zeroMapped = new MappedFile(zeroPath);
            var zeroImage = BinaryImages.Open(zeroMapped);
            var zeroExtent = Assert.Single(zeroImage.Extents);
            Assert.False(zeroExtent.HasHandler);
            Assert.Empty(zeroImage.LandingPads(0x401000UL));

            // 3. Out-of-bounds LSDA call-site landing pad must be rejected
            var (oobLsdaElf, _) = BuildElfSample(oobLsda: true);
            string oobPath = Path.Combine(dir, "oob_lsda.so");
            File.WriteAllBytes(oobPath, oobLsdaElf);
            using var oobMapped = new MappedFile(oobPath);
            var oobImage = BinaryImages.Open(oobMapped);
            Assert.Empty(oobImage.LandingPads(0x401000UL));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Elf64SysVCase21InspectsSlicesAndParsesLsdaLandingPads()
    {
        var (elfBytes, metaBytes) = BuildElfSample();
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string elfPath = Path.Combine(dir, "GameAssembly.so");
            string metaPath = Path.Combine(dir, "global-metadata.dat");
            File.WriteAllBytes(elfPath, elfBytes);
            File.WriteAllBytes(metaPath, metaBytes);

            using var mapped = new MappedFile(elfPath);
            using var metaFile = new MappedFile(metaPath);
            var image = BinaryImages.Open(mapped);
            Assert.Equal(BinaryFormat.Elf64SysV, image.Format);
            Assert.Equal(0x400000UL, image.Base);
            Assert.Equal(0x401000UL, image.TryResolveSymbol("il2cpp_codegen_drag_release"));
            Assert.Contains(0x403000UL, image.ImportSlots("__errno_location", _ => true));

            var pads = image.LandingPads(0x401000UL);
            var site = Assert.Single(pads);
            Assert.Equal(0x401000UL, site.Start);
            Assert.Equal(0x401009UL, site.End);
            Assert.Equal(0x40100AUL, site.LandingPad);
            Assert.Equal(1u, site.Action);

            var metadata = new Metadata(metaFile);
            var registration = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, registration);

            string inspected = Native.Inspect(image, metadata, registration, runtime, "Sample.dll");
            Assert.Contains("ELF64 AMD64 SysV v27", inspected);
            Assert.Contains("Sample.dll!0x06000001 RVA 0x00001000", inspected);

            string sliced = Slice.Render(image, metadata, registration, runtime, Small.Key);
            Assert.Contains("eh [0x00001000, 0x00001009) -> 0x0000100A action 1", sliced);

            // End-to-end CLI inspect and slice on ELF64 SysV
            Assert.Equal(0, Program.Main(["inspect", "--binary", elfPath, "--metadata", metaPath, "--assembly", "Sample.dll"]));
            Assert.Equal(0, Program.Main(["slice", "--binary", elfPath, "--metadata", metaPath, "--method", Small.Key]));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Win64ScopeTableParsesLandingPadsAndRejectsUnknownOrOutOfBoundsHandler()
    {
        var sample = new BinarySample();
        // Set up Import Table at .rdata RVA 0x2000 + 2600 (file offset 1024 + 2600) importing __C_specific_handler
        int impDirRva = 0x2000 + 2600;
        int dllNameRva = 0x2000 + 2640;
        int iltRva = 0x2000 + 2656;
        int iatRva = 0x2000 + 2672;
        int hintNameRva = 0x2000 + 2688;
        BinarySample.Put(sample.Image, 152 + 112 + 1 * 8, impDirRva); // ImportTableDirectory RVA
        BinarySample.Put(sample.Image, 152 + 112 + 1 * 8 + 4, 40);    // ImportTableDirectory Size
        // IMAGE_IMPORT_DESCRIPTOR: OriginalFirstThunk, TimeDateStamp, ForwarderChain, Name, FirstThunk
        BinarySample.Words(iltRva, 0, 0, dllNameRva, iatRva).CopyTo(sample.Image, 1024 + 2600);
        "vcruntime140.dll\0"u8.CopyTo(sample.Image.AsSpan(1024 + 2640));
        BinaryPrimitives.WriteUInt64LittleEndian(sample.Image.AsSpan(1024 + 2656), (ulong)hintNameRva);
        BinaryPrimitives.WriteUInt64LittleEndian(sample.Image.AsSpan(1024 + 2672), (ulong)hintNameRva);
        "__C_specific_handler\0"u8.CopyTo(sample.Image.AsSpan(1024 + 2688 + 2));

        // Thunk at .text RVA 0x1018: jmp qword ptr [rip + disp32] -> iatRva
        int thunkRva = 0x1018;
        sample.Image[512 + 0x18] = 0xFF;
        sample.Image[512 + 0x19] = 0x25;
        BinarySample.Put(sample.Image, 512 + 0x1A, iatRva - (thunkRva + 6));

        // Set up exception directory at .rdata RVA 0x2000 + 2500
        int exDirRva = 0x2000 + 2500;
        int unwindRva = 0x2000 + 2520;
        BinarySample.Put(sample.Image, 152 + 112 + 3 * 8, exDirRva);
        BinarySample.Put(sample.Image, 152 + 112 + 3 * 8 + 4, 12);
        BinarySample.Words(0x1000, 0x1020, unwindRva).CopyTo(sample.Image, 1024 + 2500);
        int uOff = 1024 + 2520;
        sample.Image[uOff] = 0x09; // version=1, flags=1 (EHANDLER)
        BinarySample.Put(sample.Image, uOff + 4, thunkRva); // points to __C_specific_handler IAT thunk
        BinarySample.Words(1, 0x1000, 0x1010, 1, 0x1014).CopyTo(sample.Image, uOff + 8);
        sample.Image[512 + 0x14] = 0xc3;

        sample.Read((pe, metadata) =>
        {
            var sites = pe.LandingPads(pe.Base + 0x1000);
            var site = Assert.Single(sites);
            Assert.Equal(pe.Base + 0x1000, site.Start);
            Assert.Equal(pe.Base + 0x1010, site.End);
            Assert.Equal(pe.Base + 0x1014, site.LandingPad);
            Assert.Equal(1u, site.Action);

            var reg = Registrations.Find(pe, metadata);
            var runtime = new RuntimeTypes(pe, metadata, reg);
            string sliced = Slice.Render(pe, metadata, reg, runtime, Small.Key);
            Assert.Contains("eh [0x00001000, 0x00001010) -> 0x00001014 action 1", sliced);
            return 0;
        });

        // Negative 1: Corrupt scope entry (End > function End) yields empty landing pads
        BinarySample.Put(sample.Image, uOff + 16, 0x1050);
        sample.Read((pe, _) =>
        {
            Assert.Empty(pe.LandingPads(pe.Base + 0x1000));
            return 0;
        });

        // Negative 2: Unknown handler (pointing to a plain `ret` instead of __C_specific_handler) stays opaque
        BinarySample.Put(sample.Image, uOff + 16, 0x1010); // restore valid scope entry
        BinarySample.Put(sample.Image, uOff + 4, 0x1014);  // handler = plain `ret`
        sample.Read((pe, _) =>
        {
            var ext = Assert.Single(pe.Extents);
            Assert.True(ext.HasHandler);
            Assert.Empty(pe.LandingPads(pe.Base + 0x1000));
            return 0;
        });
    }

    static (byte[] Elf, byte[] Metadata) BuildElfSample(bool relocateMethodPointer = false, bool zeroLsda = false, bool oobLsda = false)
    {
        // Reuse BinarySample's metadata & registration table layout, relocated to ELF64 base 0x400000
        var peSample = new BinarySample();
        const ulong elfBase = 0x400000UL;
        const ulong codeVAddr = elfBase + 0x1000;
        const ulong rodataVAddr = elfBase + 0x2000;
        const ulong dataVAddr = elfBase + 0x3000;

        // File layout:
        // 0x0000..0x0FFF: ELF header + 3 PT_LOAD phdrs
        // 0x1000..0x1FFF: .text (PF_R | PF_X), vaddr 0x401000
        // 0x2000..0x2FFF: .rodata + .eh_frame + .gcc_except_table + .dynsym + .dynstr + .rela.plt + .shstrtab (PF_R), vaddr 0x402000
        // 0x3000..0x3FFF: .data / .got.plt (PF_R | PF_W), vaddr 0x403000
        // 0x4000..0x4FFF: Section header table (8 sections * 64 bytes)
        byte[] elf = new byte[0x5000];

        // Copy .rdata from BinarySample (file offset 1024, length 4096) into ELF .rodata (0x2000),
        // rebasing any 64-bit pointers from BinarySample.Base (0x180000000) to elfBase (0x400000).
        peSample.Image.AsSpan(1024, 2500).CopyTo(elf.AsSpan(0x2000));
        for (int off = 0; off < 2500; off += 8)
        {
            ulong w = BinaryPrimitives.ReadUInt64LittleEndian(elf.AsSpan(0x2000 + off));
            if (w >= BinarySample.Base && w < BinarySample.Base + 0x10000)
                BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(0x2000 + off), elfBase + (w - BinarySample.Base));
        }

        // Write method code at 0x1000 (vaddr 0x401000):
        // movsd xmm0, [rip + disp] (pointing to double 1.0 at 0x402000 + 0x100? Actually BinarySample puts double 1.0 at 1024+0, i.e., 0x402000)
        // Wait: BinarySample puts double 1.0 at RVA 0x2000 (offset 1024+0).
        // Instruction: f2 0f 10 05 [rel32] (8 bytes) + c3 (ret, 1 byte) + 90 (nop) + c3 (landing pad at 0x40100A)
        byte[] code = [0xf2, 0x0f, 0x10, 0x05, 0, 0, 0, 0, 0xc3, 0x90, 0xc3];
        int disp = (int)((rodataVAddr) - (codeVAddr + 8));
        BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(4), disp);
        code.CopyTo(elf.AsSpan(0x1000));

        // .gcc_except_table at file offset 0x2A00 (vaddr 0x402A00):
        int lsdaOff = 0x2A00;
        ulong lsdaVAddr = rodataVAddr + 0xA00;
        byte[] lsda = oobLsda
            ? [0xFF, 0xFF, 0x01, 0x04, 0x00, 0x09, 0x70, 0x01] // pad=0x70 outside 11-byte FDE
            : [0xFF, 0xFF, 0x01, 0x04, 0x00, 0x09, 0x0A, 0x01];
        lsda.CopyTo(elf.AsSpan(lsdaOff));

        // .eh_frame at file offset 0x2B00 (vaddr 0x402B00):
        int ehOff = 0x2B00;
        ulong ehVAddr = rodataVAddr + 0xB00;
        List<byte> eh = [];
        byte[] cieBody = [0, 0, 0, 0, 1, (byte)'z', (byte)'L', (byte)'R', 0, 1, 0x78, 16, 2, 0x1B, 0x1B, 0];
        eh.AddRange(BitConverter.GetBytes((uint)cieBody.Length));
        eh.AddRange(cieBody);
        int fdeStart = eh.Count;
        uint ciePtr = (uint)(fdeStart + 4);
        int pcBeginFieldPos = fdeStart + 8;
        int pcBeginRel = (int)((long)codeVAddr - (long)(ehVAddr + (ulong)pcBeginFieldPos));
        int lsdaFieldPos = fdeStart + 17;
        int lsdaRel = zeroLsda ? 0 : (int)((long)lsdaVAddr - (long)(ehVAddr + (ulong)lsdaFieldPos));
        List<byte> fdeBody = [];
        fdeBody.AddRange(BitConverter.GetBytes(ciePtr));
        fdeBody.AddRange(BitConverter.GetBytes(pcBeginRel));
        fdeBody.AddRange(BitConverter.GetBytes(11u)); // pcRange = 11 bytes
        fdeBody.Add(4); // augLen
        fdeBody.AddRange(BitConverter.GetBytes(lsdaRel));
        while (fdeBody.Count % 4 != 0) fdeBody.Add(0);
        eh.AddRange(BitConverter.GetBytes((uint)fdeBody.Count));
        eh.AddRange(fdeBody);
        eh.AddRange(BitConverter.GetBytes(0u)); // terminator
        eh.CopyTo(elf, ehOff);

        // .dynstr at 0x2C00
        int dynstrOff = 0x2C00;
        byte[] dynstr = "\0il2cpp_codegen_drag_release\0__errno_location\0"u8.ToArray();
        dynstr.CopyTo(elf.AsSpan(dynstrOff));

        // .dynsym at 0x2C80 (3 entries * 24 bytes: null, il2cpp_codegen_drag_release, __errno_location)
        int dynsymOff = 0x2C80;
        // Entry 1: name=1, info=0x12 (GLOBAL|FUNC), shndx=1, value=0x401000, size=11
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(dynsymOff + 24), 1);
        elf[dynsymOff + 24 + 4] = 0x12;
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(dynsymOff + 24 + 6), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(dynsymOff + 24 + 8), codeVAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(dynsymOff + 24 + 16), 11);
        // Entry 2: name=29 ("__errno_location"), info=0x12, shndx=0 (UND), value=0
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(dynsymOff + 48), 29);
        elf[dynsymOff + 48 + 4] = 0x12;

        // .rela.plt at 0x2D00 (entry 0: JUMP_SLOT for __errno_location; optional entry 1: R_X86_64_RELATIVE for method pointer)
        int relaOff = 0x2D00;
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(relaOff), dataVAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(relaOff + 8), (2UL << 32) | 7UL);
        ulong relaSize = 24;
        if (relocateMethodPointer)
        {
            // Find the method pointer slot in .rodata pointing to codeVAddr (0x401000), zero its raw bytes,
            // and supply it purely via an R_X86_64_RELATIVE relocation (addend = 0x1000).
            for (int off = 0; off < 2500; off += 8)
            {
                if (BinaryPrimitives.ReadUInt64LittleEndian(elf.AsSpan(0x2000 + off)) == codeVAddr)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(0x2000 + off), 0);
                    BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(relaOff + 24), rodataVAddr + (ulong)off);
                    BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(relaOff + 32), 8UL); // R_X86_64_RELATIVE
                    BinaryPrimitives.WriteInt64LittleEndian(elf.AsSpan(relaOff + 40), (long)codeVAddr);
                    relaSize = 48;
                    break;
                }
            }
        }

        // .shstrtab at 0x2D80
        int shstrOff = 0x2D80;
        byte[] shstr = "\0.text\0.eh_frame\0.gcc_except_table\0.dynstr\0.dynsym\0.rela.plt\0.shstrtab\0"u8.ToArray();
        shstr.CopyTo(elf.AsSpan(shstrOff));

        // ELF64 Header (64 bytes)
        "\u007fELF"u8.CopyTo(elf);
        elf[4] = 2; elf[5] = 1; elf[6] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(16), 3); // ET_DYN
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(18), 62); // EM_X86_64
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(32), 64); // e_phoff
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(40), 0x4000); // e_shoff
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(52), 64); // e_ehsize
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(54), 56); // e_phentsize
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(56), 4);  // e_phnum
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(58), 64); // e_shentsize
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(60), 8);  // e_shnum
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(62), 7);  // e_shstrndx

        void WritePhdr(int idx, uint flags, ulong offset, ulong vaddr, ulong size)
        {
            int p = 64 + idx * 56;
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(p), 1); // PT_LOAD
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(p + 4), flags);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 8), offset);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 16), vaddr);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 24), vaddr);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 32), size);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 40), size);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 48), 0x1000);
        }
        WritePhdr(0, 4, 0x0000, elfBase, 0x1000);     // PF_R (ELF header)
        WritePhdr(1, 5, 0x1000, codeVAddr, 0x1000);   // PF_R | PF_X
        WritePhdr(2, 4, 0x2000, rodataVAddr, 0x1000); // PF_R
        WritePhdr(3, 6, 0x3000, dataVAddr, 0x1000);   // PF_R | PF_W

        void WriteShdr(int idx, uint nameOff, uint type, ulong flags, ulong addr, ulong offset, ulong size, uint link, ulong entSize)
        {
            int p = 0x4000 + idx * 64;
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(p), nameOff);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(p + 4), type);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 8), flags);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 16), addr);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 24), offset);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 32), size);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(p + 40), link);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 56), entSize);
        }
        // 0: null
        WriteShdr(1, 1, 1, 6, codeVAddr, 0x1000, 0x1000, 0, 0);                 // .text
        WriteShdr(2, 7, 1, 2, ehVAddr, (ulong)ehOff, (ulong)eh.Count, 0, 0);    // .eh_frame
        WriteShdr(3, 17, 1, 2, lsdaVAddr, (ulong)lsdaOff, (ulong)lsda.Length, 0, 0); // .gcc_except_table
        WriteShdr(4, 35, 3, 2, rodataVAddr + 0xC00, (ulong)dynstrOff, (ulong)dynstr.Length, 0, 0); // .dynstr
        WriteShdr(5, 43, 11, 2, rodataVAddr + 0xC80, (ulong)dynsymOff, 72, 4, 24); // .dynsym
        WriteShdr(6, 51, 4, 2, rodataVAddr + 0xD00, (ulong)relaOff, relaSize, 5, 24);    // .rela.plt
        WriteShdr(7, 61, 3, 0, 0, (ulong)shstrOff, (ulong)shstr.Length, 0, 0);     // .shstrtab

        return (elf, peSample.Metadata());
    }

    static (byte[] Elf, byte[] Metadata) BuildElfVector3CallSample()
    {
        var sample = new BinarySample();
        // Add UnityEngine.Vector3 value type (type index 1) and 2 static methods (Caller & Callee) with params (Vector3, int)
        int nsUnity = sample.Name("UnityEngine");
        int vecName = sample.Name("Vector3");
        int callerName = sample.Name("Caller");
        int calleeName = sample.Name("Callee");
        int posParamName = sample.Name("pos");
        int tagParamName = sample.Name("tag");

        // Type 1: UnityEngine.Vector3 (value type: bits=1 at +80, selfTypeIndex=3, parent=-1)
        var t1 = new byte[88];
        BinaryPrimitives.WriteInt32LittleEndian(t1.AsSpan(0), vecName);
        BinaryPrimitives.WriteInt32LittleEndian(t1.AsSpan(4), nsUnity);
        BinaryPrimitives.WriteInt32LittleEndian(t1.AsSpan(8), 3);  // self type index = 3
        BinaryPrimitives.WriteInt32LittleEndian(t1.AsSpan(12), -1);
        BinaryPrimitives.WriteInt32LittleEndian(t1.AsSpan(16), -1);
        BinaryPrimitives.WriteInt32LittleEndian(t1.AsSpan(20), -1);
        BinaryPrimitives.WriteInt32LittleEndian(t1.AsSpan(24), -1);
        BinaryPrimitives.WriteInt32LittleEndian(t1.AsSpan(28), 0x109);
        BinaryPrimitives.WriteInt32LittleEndian(t1.AsSpan(80), 1); // value type bit
        BinaryPrimitives.WriteUInt32LittleEndian(t1.AsSpan(84), 0x02000002);
        sample.Tables[19].AddRange(t1);
        sample.Set(20, 12, 2); // Image 0 typeCount = 2

        // Type descriptors in .rdata:
        // Existing types array at .rdata+336 has 3 entries (0=Double, 1=DoubleConstReturnSample, 2=Object).
        // Relocate types array to .rdata+1600 with 5 entries: [0]=Double, [1]=DoubleConstReturnSample, [2]=Object, [3]=Vector3 (VALUETYPE=0x11, data=1), [4]=Int32 (I4=0x08)
        int vecDescOff = 1700, intDescOff = 1720, typesArrOff = 1600;
        BinaryPrimitives.WriteUInt64LittleEndian(sample.Image.AsSpan(1024 + vecDescOff), 1UL); // typeDef index 1 (Vector3)
        BinarySample.Put(sample.Image, 1024 + vecDescOff + 8, 0x11 << 16); // ELEMENT_TYPE_VALUETYPE
        BinarySample.Put(sample.Image, 1024 + intDescOff + 8, 0x08 << 16); // ELEMENT_TYPE_I4
        sample.Image.AsSpan(1024 + 336, 24).CopyTo(sample.Image.AsSpan(1024 + typesArrOff));
        sample.Pointer(typesArrOff + 24, vecDescOff);
        sample.Pointer(typesArrOff + 32, intDescOff);
        sample.Word(128 + 48, 5); // MetadataRegistration.typesCount = 5
        sample.Pointer(128 + 56, typesArrOff);
        // fieldOffsetsCount = 2, typeDefinitionsSizesCount = 2 (matching 2 types)
        sample.Word(128 + 80, 2);
        sample.Pointer(128 + 88, 1900);
        sample.Word(128 + 96, 2);
        sample.Pointer(128 + 104, 1920);
        sample.Pointer(1920, 304); // Type 0 size struct
        sample.Pointer(1928, 1950); // Type 1 (Vector3) size struct: instance_size = 12 at +0
        BinarySample.Put(sample.Image, 1024 + 1950, 12);

        // Parameters table (table 10, stride 12: nameIndex, token, typeIndex):
        // 4 params: (pos:Vector3, tag:Int32) for Caller, and (pos:Vector3, tag:Int32) for Callee
        byte[] ParamRow(int name, uint token, int typeIdx) => BinarySample.Words(name, unchecked((int)token), typeIdx);
        sample.Tables[10].Clear();
        sample.Tables[10].AddRange([
            .. ParamRow(posParamName, 0x08000001, 3), .. ParamRow(tagParamName, 0x08000002, 4),
            .. ParamRow(posParamName, 0x08000003, 3), .. ParamRow(tagParamName, 0x08000004, 4)
        ]);

        // Methods table (table 5, stride 32): Caller (params 0..2), Callee (params 2..2)
        var m0 = sample.Tables[5].GetRange(0, 32).ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(m0.AsSpan(0), callerName);
        BinaryPrimitives.WriteInt32LittleEndian(m0.AsSpan(12), 0); // paramStart = 0
        BinaryPrimitives.WriteUInt32LittleEndian(m0.AsSpan(20), 0x06000001);
        BinaryPrimitives.WriteUInt16LittleEndian(m0.AsSpan(30), 2); // paramCount = 2
        var m1 = (byte[])m0.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(m1.AsSpan(0), calleeName);
        BinaryPrimitives.WriteInt32LittleEndian(m1.AsSpan(12), 2); // paramStart = 2
        BinaryPrimitives.WriteUInt32LittleEndian(m1.AsSpan(20), 0x06000002);
        sample.Tables[5].Clear();
        sample.Tables[5].AddRange([.. m0, .. m1]);
        sample.Tables[19][64] = 2; // Type 0 methodCount = 2

        // Method pointer table at .rdata+1800: [0]=0x1000 (Caller), [1]=0x1020 (Callee)
        sample.Word(1800, BinarySample.Base + 0x1000);
        sample.Word(1808, BinarySample.Base + 0x1020);
        sample.Word(48, 2);
        sample.Pointer(56, 1800);

        // Now wrap into ELF64 at base 0x400000
        const ulong elfBase = 0x400000UL;
        const ulong codeVAddr = elfBase + 0x1000;
        const ulong rodataVAddr = elfBase + 0x2000;
        const ulong dataVAddr = elfBase + 0x3000;
        byte[] elf = new byte[0x5000];
        sample.Image.AsSpan(1024, 2500).CopyTo(elf.AsSpan(0x2000));
        for (int off = 0; off < 2500; off += 8)
        {
            ulong w = BinaryPrimitives.ReadUInt64LittleEndian(elf.AsSpan(0x2000 + off));
            if (w >= BinarySample.Base && w < BinarySample.Base + 0x10000)
                BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(0x2000 + off), elfBase + (w - BinarySample.Base));
        }

        // Caller at 0x401000: call 0x401020 (rel32 = 0x1B); ret -> e8 1b 00 00 00 c3
        // Callee at 0x401020: ret -> c3
        new byte[] { 0xe8, 0x1b, 0x00, 0x00, 0x00, 0xc3 }.CopyTo(elf.AsSpan(0x1000));
        elf[0x1020] = 0xc3;

        "\u007fELF"u8.CopyTo(elf);
        elf[4] = 2; elf[5] = 1; elf[6] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(16), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(18), 62);
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(32), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(52), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(54), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(56), 4);
        void WritePhdr(int idx, uint flags, ulong offset, ulong vaddr, ulong size)
        {
            int p = 64 + idx * 56;
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(p), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(p + 4), flags);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 8), offset);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 16), vaddr);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 24), vaddr);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 32), size);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 40), size);
            BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(p + 48), 0x1000);
        }
        WritePhdr(0, 4, 0x0000, elfBase, 0x1000);
        WritePhdr(1, 5, 0x1000, codeVAddr, 0x1000);
        WritePhdr(2, 4, 0x2000, rodataVAddr, 0x1000);
        WritePhdr(3, 6, 0x3000, dataVAddr, 0x1000);
        return (elf, sample.Metadata());
    }
}

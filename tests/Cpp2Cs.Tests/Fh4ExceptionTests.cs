using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace Cpp2Cs.Tests;

public sealed class Fh4ExceptionTests
{
    const ulong ImageBase = BinarySample.Base;

    static readonly MetadataReference[] References =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p))
    ];

    static PEReader Compile(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "Sample",
            [tree],
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        return new PEReader(ImmutableArray.Create(stream.ToArray()));
    }

    static MethodDefinitionHandle FindMethod(PEReader pe, string name)
    {
        var reader = pe.GetMetadataReader();
        foreach (var h in reader.MethodDefinitions)
            if (reader.GetString(reader.GetMethodDefinition(h).Name) == name)
                return h;
        throw new InvalidOperationException($"Method {name} not found.");
    }

    static byte[] EncodeFh4Unsigned(uint value)
    {
        if (value <= 0x7F) return [(byte)(value << 1)];
        if (value <= 0x3FFF)
        {
            ushort raw = (ushort)((value << 2) | 1);
            return [(byte)(raw & 0xFF), (byte)(raw >> 8)];
        }
        if (value <= 0x1FFFFF)
        {
            uint raw = (value << 3) | 3;
            return [(byte)(raw & 0xFF), (byte)((raw >> 8) & 0xFF), (byte)((raw >> 16) & 0xFF)];
        }
        if (value <= 0x0FFFFFFF)
        {
            uint raw = (value << 4) | 7;
            byte[] buf = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, raw);
            return buf;
        }
        byte[] full = new byte[5];
        full[0] = 0x0F;
        BinaryPrimitives.WriteUInt32LittleEndian(full.AsSpan(1), value);
        return full;
    }

    static void AssembleAt(byte[] image, int textFileOffset, uint rva, Action<Assembler> emit)
    {
        var asm = new Assembler(64);
        emit(asm);
        using var ms = new MemoryStream();
        asm.Assemble(new StreamCodeWriter(ms), ImageBase + rva);
        ms.ToArray().CopyTo(image, textFileOffset + (int)(rva - 0x1000));
    }

    enum Fh4Variant
    {
        TypedViaLeaResolver,
        BareObjectClass,
        UnresolvedNoFilter,
        FinallyCleanupRethrow,
        MalformedTypeDescriptor,
        BogusResolverZeroReturn,
        UnidentifiedWritableGlobal,
        FrameStoreWithoutRethrow,
        ResolverTagDecodeOnUnrelatedReg,
        ExclusiveContThrowsUnrelatedOffset,
        ExclusiveContBareCxxRethrow
    }

    static BinarySample BuildFh4Sample(Fh4Variant variant, bool includeCatchCall)
    {
        var s = new BinarySample();
        // Add a writable .data section at RVA 0x3000 (file offset 5120, size 512) for il2cpp_defaults.object_class.
        Array.Resize(ref s.Image, 5632);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Image.AsSpan(134), 3); // NumberOfSections = 3
        BinarySample.Put(s.Image, 152 + 56, 16384); // SizeOfImage = 0x4000
        int dataSec = 472;
        Encoding.ASCII.GetBytes(".data").CopyTo(s.Image, dataSec);
        BinarySample.Put(s.Image, dataSec + 8, 512);   // VirtualSize
        BinarySample.Put(s.Image, dataSec + 12, 0x3000); // VirtualAddress
        BinarySample.Put(s.Image, dataSec + 16, 512);  // SizeOfRawData
        BinarySample.Put(s.Image, dataSec + 20, 5120); // PointerToRawData
        BinarySample.Put(s.Image, dataSec + 36, unchecked((int)0xC0000040)); // MemRead | MemWrite | InitializedData

        // Add OnError() at RVA 0x1140 (returning System.Void, type index 4) and System.Exception (TypeDef index 1).
        int onErrorName = s.Name("OnError");
        s.Tables[5].AddRange(BinarySample.Words(onErrorName, 0, 4, -1, -1, 0x06000002, 0x96, 65535));
        s.Set(19, 64, 2);

        int sysNs = s.Name("System");
        int exName = s.Name("Exception");
        var exType = new byte[88];
        BinarySample.Put(exType, 0, exName);
        BinarySample.Put(exType, 4, sysNs);
        BinarySample.Put(exType, 8, 3);
        BinarySample.Put(exType, 12, -1);
        BinarySample.Put(exType, 16, 2);
        BinarySample.Put(exType, 20, -1);
        BinarySample.Put(exType, 24, -1);
        BinarySample.Put(exType, 28, 0x00100001);
        BinarySample.Put(exType, 84, 0x02000002);
        s.Tables[19].AddRange(exType);
        s.Set(20, 12, 2);

        s.Word(208, 2);
        s.Word(224, 2);
        s.Pointer(216, 1700);
        s.Pointer(232, 1720);
        s.Pointer(1720, 304);
        s.Pointer(1728, 304);

        s.Word(176, 5);
        s.Pointer(184, 1840);
        s.Pointer(1840, 264);
        s.Pointer(1848, 368);
        s.Pointer(1856, 384);
        s.Pointer(1864, 1904);
        s.Pointer(1872, 1920);
        s.Data(1904, 1, 0, 0x120000); // System.Exception
        s.Data(1920, 0, 0, 0x010000); // System.Void

        // Module method pointers: Read at 0x1000, OnError at 0x1140
        s.Word(48, 2);
        s.Pointer(56, 1760);
        s.Word(1760, ImageBase + 0x1000);
        s.Word(1768, ImageBase + 0x1140);

        // Tagged TypeInfo* slot at RVA 0x27D0 -> System.Exception
        const uint typeInfoSlotRva = 0x27D0;
        s.Word(2000, (1UL << 29) | (3UL << 1) | 1UL);

        // Export table at RVA 0x2A00 exporting "il2cpp_class_is_assignable_from" -> RVA 0x1170
        void WriteRdata(uint rva, byte[] bytes) => bytes.CopyTo(s.Image, 1024 + (int)(rva - 0x2000));
        void WriteRdataInt(uint rva, int val) => BinarySample.Put(s.Image, 1024 + (int)(rva - 0x2000), val);
        BinarySample.Put(s.Image, 152 + 112, 0x2A00); // ExportTableDirectory RVA
        BinarySample.Put(s.Image, 152 + 116, 128);    // ExportTableDirectory Size
        WriteRdataInt(0x2A00 + 20, 1);      // NumberOfFunctions
        WriteRdataInt(0x2A00 + 24, 1);      // NumberOfNames
        WriteRdataInt(0x2A00 + 28, 0x2A28); // AddressOfFunctions
        WriteRdataInt(0x2A00 + 32, 0x2A2C); // AddressOfNames
        WriteRdataInt(0x2A00 + 36, 0x2A30); // AddressOfNameOrdinals
        WriteRdataInt(0x2A28, 0x1170);      // il2cpp_class_is_assignable_from RVA
        WriteRdataInt(0x2A2C, 0x2A34);      // name RVA
        BinaryPrimitives.WriteUInt16LittleEndian(s.Image.AsSpan(1024 + 0x0A30), 0);
        WriteRdata(0x2A34, Encoding.ASCII.GetBytes("il2cpp_class_is_assignable_from\0"));

        // Main method at 0x1000..0x1068:
        //   0x1000..0x1030: normal try + post-try return at 0x1030
        //   0x1040..0x1060: exclusive continuation for FinallyCleanupRethrow (calls OnError, conditionally branches to rethrow)
        AssembleAt(s.Image, 512, 0x1000, a =>
        {
            a.sub(rsp, 0x28);
            a.nop();
            a.nop();
            a.nop();
            a.jmp(ImageBase + 0x1030);
        });
        AssembleAt(s.Image, 512, 0x1030, a =>
        {
            a.add(rsp, 0x28);
            a.xorpd(xmm0, xmm0);
            a.ret();
        });
        // Exclusive cleanup continuation at 0x1040: calls OnError(), checks saved exception (or unrelated offset / bare C++ rethrow)
        if (variant == Fh4Variant.ExclusiveContThrowsUnrelatedOffset)
        {
            AssembleAt(s.Image, 512, 0x1040, a =>
            {
                a.call(ImageBase + 0x1140);
                a.mov(rcx, __qword_ptr[rsp + 0x40]); // unrelated offset != 0x20!
                a.call(ImageBase + 0x11B0);
                a.int3();
            });
        }
        else if (variant == Fh4Variant.ExclusiveContBareCxxRethrow)
        {
            AssembleAt(s.Image, 512, 0x1040, a =>
            {
                a.call(ImageBase + 0x1140);
                a.xor(edx, edx);
                a.xor(ecx, ecx);
                a.call(ImageBase + 0x11B0);
                a.int3();
            });
        }
        else
        {
            AssembleAt(s.Image, 512, 0x1040, a =>
            {
                a.call(ImageBase + 0x1140);
                a.mov(rcx, __qword_ptr[rsp + 0x20]);
                a.test(rcx, rcx);
                a.jne(ImageBase + 0x105A);
                a.jmp(ImageBase + 0x1030);
            });
            AssembleAt(s.Image, 512, 0x105A, a =>
            {
                a.call(ImageBase + 0x11B0);
                a.int3();
            });
        }

        // Catch funclet at 0x1080..0x10F0
        {
            List<byte> code = [];
            uint pc = 0x1080;
            // push rbp; sub rsp, 0x20; mov rbp, rdx
            code.AddRange([0x55, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x89, 0xD5]); pc += 8;
            if (variant is Fh4Variant.TypedViaLeaResolver or Fh4Variant.BogusResolverZeroReturn or Fh4Variant.ResolverTagDecodeOnUnrelatedReg)
            {
                // lea rcx, [rip + typeInfoSlotRva]
                code.AddRange([0x48, 0x8D, 0x0D]);
                code.AddRange(BinarySample.Words((int)(typeInfoSlotRva - (pc + 7)))); pc += 7;
                // call 0x1180 (metadata slot resolver or bogus zero-returning stub)
                code.Add(0xE8); code.AddRange(BinarySample.Words((int)(0x1180 - (pc + 5)))); pc += 5;
                // mov rcx, rax
                code.AddRange([0x48, 0x89, 0xC1]); pc += 3;
                // call 0x1170 (il2cpp_class_is_assignable_from)
                code.Add(0xE8); code.AddRange(BinarySample.Words((int)(0x1170 - (pc + 5)))); pc += 5;
            }
            else if (variant is Fh4Variant.BareObjectClass or Fh4Variant.UnidentifiedWritableGlobal)
            {
                uint globalRva = variant == Fh4Variant.BareObjectClass ? 0x3010u : 0x3040u;
                // mov rcx, qword ptr [rip + globalRva]
                code.AddRange([0x48, 0x8B, 0x0D]);
                code.AddRange(BinarySample.Words((int)(globalRva - (pc + 7)))); pc += 7;
                // call 0x1170 (il2cpp_class_is_assignable_from)
                code.Add(0xE8); code.AddRange(BinarySample.Words((int)(0x1170 - (pc + 5)))); pc += 5;
            }
            else if (variant is Fh4Variant.FinallyCleanupRethrow or Fh4Variant.FrameStoreWithoutRethrow or Fh4Variant.ExclusiveContThrowsUnrelatedOffset or Fh4Variant.ExclusiveContBareCxxRethrow)
            {
                // mov rax, [rbp+0x80]; mov rcx, [rax]; mov [rbp+0x20], rcx
                code.AddRange([0x48, 0x8B, 0x85, 0x80, 0x00, 0x00, 0x00]); pc += 7;
                code.AddRange([0x48, 0x8B, 0x08]); pc += 3;
                code.AddRange([0x48, 0x89, 0x4D, 0x20]); pc += 4;
            }
            if (includeCatchCall)
            {
                code.Add(0xE8); code.AddRange(BinarySample.Words((int)(0x1140 - (pc + 5)))); pc += 5;
            }
            // xor eax, eax; add rsp, 0x20; pop rbp; ret
            code.AddRange([0x31, 0xC0, 0x48, 0x83, 0xC4, 0x20, 0x5D, 0xC3]);
            code.CopyTo(s.Image, 512 + (int)(0x1080 - 0x1000));
        }

        // Helpers:
        //   0x1140: OnError() -> ret
        //   0x1160: __CxxFrameHandler4 -> ret
        //   0x1170: il2cpp_class_is_assignable_from -> cmp rcx, [object_class@0x3010]; je retTrue; xor eax, eax; ret; retTrue: mov al, 1; ret
        //   0x1180: type-slot resolver (or bogus xor eax, eax; ret)
        //   0x11B0: rethrow wrapper -> call 0x11C0; int3
        //   0x11C0: statically-linked _CxxThrowException -> mov edi, 0x19930520; int3
        AssembleAt(s.Image, 512, 0x1140, a => a.ret());
        AssembleAt(s.Image, 512, 0x1160, a => a.ret());
        {
            List<byte> cmpCode = [0x48, 0x3B, 0x0D];
            cmpCode.AddRange(BinarySample.Words((int)(0x3010 - (0x1170 + 7))));
            cmpCode.AddRange([0x74, 0x03, 0x31, 0xC0, 0xC3, 0xB0, 0x01, 0xC3]);
            cmpCode.CopyTo(s.Image, 512 + (int)(0x1170 - 0x1000));
        }
        if (variant == Fh4Variant.BogusResolverZeroReturn)
        {
            AssembleAt(s.Image, 512, 0x1180, a => { a.xor(eax, eax); a.ret(); });
        }
        else if (variant == Fh4Variant.ResolverTagDecodeOnUnrelatedReg)
        {
            AssembleAt(s.Image, 512, 0x1180, a =>
            {
                var done = a.CreateLabel();
                a.mov(rax, __qword_ptr[rcx]);
                a.test(al, 1);
                a.je(done);
                a.mov(edx, 0x12345678);
                a.and(edx, 0x0FFFFFFF); // unrelated register, NOT derived from [rcx]!
                a.Label(ref done);
                a.ret();
            });
        }
        else
        {
            AssembleAt(s.Image, 512, 0x1180, a =>
            {
                var done = a.CreateLabel();
                a.mov(rax, __qword_ptr[rcx]);
                a.test(al, 1);
                a.je(done);
                a.shr(eax, 1);
                a.and(eax, 0x0FFFFFFF);
                a.Label(ref done);
                a.ret();
            });
        }
        AssembleAt(s.Image, 512, 0x11B0, a => { a.sub(rsp, 0x28); a.call(ImageBase + 0x11C0); a.int3(); });
        AssembleAt(s.Image, 512, 0x11C0, a => { a.mov(edi, 0x19930520); a.int3(); });

        // Exception directory (.pdata) at 0x2800 (3 rows = 36 bytes)
        BinarySample.Put(s.Image, 152 + 112 + 3 * 8, 0x2800);
        BinarySample.Put(s.Image, 152 + 116 + 3 * 8, 36);
        WriteRdataInt(0x2800, 0x1000); WriteRdataInt(0x2804, 0x1068); WriteRdataInt(0x2808, 0x2830);
        WriteRdataInt(0x280C, 0x1080); WriteRdataInt(0x2810, 0x10F0); WriteRdataInt(0x2814, 0x2840);
        WriteRdataInt(0x2818, 0x1140); WriteRdataInt(0x281C, 0x1148); WriteRdataInt(0x2820, 0x2848);

        WriteRdata(0x2830, [0x09, 0x00, 0x00, 0x00]);
        WriteRdataInt(0x2834, 0x1160);
        WriteRdataInt(0x2838, 0x2860);
        WriteRdata(0x2840, [0x01, 0x00, 0x00, 0x00]);
        WriteRdata(0x2848, [0x01, 0x00, 0x00, 0x00]);

        // FuncInfo4 at 0x2860
        List<byte> funcInfo = [0x10];
        funcInfo.AddRange(BinarySample.Words(0x2880, 0x28C0));
        WriteRdata(0x2860, [.. funcInfo]);

        // TryBlockMap4 at 0x2880
        List<byte> tryMap = [];
        tryMap.AddRange(EncodeFh4Unsigned(1));
        tryMap.AddRange(EncodeFh4Unsigned(0));
        tryMap.AddRange(EncodeFh4Unsigned(0));
        tryMap.AddRange(EncodeFh4Unsigned(1));
        tryMap.AddRange(BinarySample.Words(0x28A0));
        WriteRdata(0x2880, [.. tryMap]);

        // HandlerMap4 at 0x28A0
        uint contOff = variant is Fh4Variant.FinallyCleanupRethrow or Fh4Variant.ExclusiveContThrowsUnrelatedOffset or Fh4Variant.ExclusiveContBareCxxRethrow ? 0x40u : 0x30u;
        List<byte> handlerMap = [];
        handlerMap.AddRange(EncodeFh4Unsigned(1));
        handlerMap.Add(0x12); // dispType | contAddr=1 (funcStart-relative)
        handlerMap.AddRange(BinarySample.Words(0x2900));
        handlerMap.AddRange(BinarySample.Words(0x1080));
        handlerMap.AddRange(EncodeFh4Unsigned(contOff));
        WriteRdata(0x28A0, [.. handlerMap]);

        // IPtoStateMap4 at 0x28C0
        List<byte> ipMap = [];
        ipMap.AddRange(EncodeFh4Unsigned(3));
        ipMap.AddRange(EncodeFh4Unsigned(0)); ipMap.AddRange(EncodeFh4Unsigned(0));
        ipMap.AddRange(EncodeFh4Unsigned(4)); ipMap.AddRange(EncodeFh4Unsigned(1));
        ipMap.AddRange(EncodeFh4Unsigned(7)); ipMap.AddRange(EncodeFh4Unsigned(0));
        WriteRdata(0x28C0, [.. ipMap]);

        // TypeDescriptor at 0x2900 (corrupt non-ASCII bytes for MalformedTypeDescriptor variant)
        WriteRdata(0x2910, variant == Fh4Variant.MalformedTypeDescriptor
            ? [0xFF, 0xFE, 0x01, 0x00]
            : Encoding.ASCII.GetBytes(".?AUIl2CppExceptionWrapper@@\0"));

        return s;
    }

    [Fact]
    public void HandlerAddressAloneDoesNotProveMethodTypeArguments()
    {
        var sample = BuildFh4Sample(Fh4Variant.TypedViaLeaResolver, includeCatchCall: true);
        sample.Set(5, 32 + 16, 0);
        sample.Tables[14].AddRange(BinarySample.Words(1, 1, 1, 0));
        sample.Tables[12].AddRange(BinarySample.Words(0, sample.Name("T"), 65535, 0));
        sample.Pointer(3400, 3416);
        sample.Word(3416, 1);
        sample.Pointer(3424, 3432);
        sample.Pointer(3432, 264);
        sample.Read((image, metadata) =>
        {
            var original = Registrations.Find(image, metadata);
            var reg = original with
            {
                Entries = [original.Entries[0], 0], Specs = [new(1, -1, 0)], SpecEntries = [original.Entries[1]],
                Instances = image.Base + 0x2000 + 3400, InstanceCount = 1
            };
            var slicer = new Slice(image, metadata, reg, new(image, metadata, reg));
            string view = ModelBody.Evidence(image.Base, Small.Key, slicer.Extract(Small.Key, evidence: true), slicer);
            Assert.Contains("callee Sample.dll!0x06000002 static void DoubleConstReturnSample.OnError<T>()", view);
            Assert.DoesNotContain("DoubleConstReturnSample.OnError<System.Double>()", view);
            return 0;
        });
    }

    [Fact]
    public void DecodePe64Fh4LeaResolverTypedCatchBareCatchUnknownAndFinallyCleanup()
    {
        // 1. Typed catch via lea -> resolver -> il2cpp_class_is_assignable_from + catch call
        BuildFh4Sample(Fh4Variant.TypedViaLeaResolver, includeCatchCall: true).Read((image, metadata) =>
        {
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);
            var contract = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key));
            var h = Assert.Single(Assert.Single(contract.TryBlocks).Handlers);
            Assert.Equal(["System.Exception"], h.CatchTypes);
            Assert.False(h.IsCatchAll);
            Assert.False(h.IsFinallyLowering);
            Assert.Contains(h.Calls, c => c.Target.Contains("::OnError()->System.Void", StringComparison.Ordinal));
            string rendered = Slice.Render(image, metadata, reg, runtime, Small.Key);
            Assert.Contains("try [0x00001004, 0x0000100B) states [0..0]:", rendered);
            Assert.Contains("catch (System.Exception) handler 0x00001080 -> cont 0x00001030", rendered);
            Assert.Contains("call Sample.dll!DoubleConstReturnSample::OnError()->System.Void", rendered);
            var slicer = new Slice(image, metadata, reg, runtime);
            string view = ModelBody.Evidence(image.Base, Small.Key, slicer.Extract(Small.Key, evidence: true), slicer);
            Assert.Contains("handler trace 1080:", view);
            Assert.Contains("1080 native(", view);
            Assert.Contains("DoubleConstReturnSample.OnError()", view);
            return 0;
        });

        // 2. Bare catch via writable .data global (il2cpp_defaults.object_class) -> il2cpp_class_is_assignable_from
        BuildFh4Sample(Fh4Variant.BareObjectClass, includeCatchCall: false).Read((image, metadata) =>
        {
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);
            var contract = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key));
            var h = Assert.Single(Assert.Single(contract.TryBlocks).Handlers);
            Assert.Equal(["System.Object"], h.CatchTypes);
            Assert.True(h.IsCatchAll);
            Assert.False(h.IsFinallyLowering);
            return 0;
        });

        // 3. Unresolved handler without assignability check stays unknown (never manufactures System.Object)
        BuildFh4Sample(Fh4Variant.UnresolvedNoFilter, includeCatchCall: true).Read((image, metadata) =>
        {
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);
            var contract = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key));
            var h = Assert.Single(Assert.Single(contract.TryBlocks).Handlers);
            Assert.Empty(h.CatchTypes);
            Assert.False(h.IsCatchAll);
            Assert.False(h.IsFinallyLowering);
            Assert.Contains("catch (unknown)", Slice.Render(image, metadata, reg, runtime, Small.Key));
            return 0;
        });

        // 4. Finally cleanup funclet saving exception + continuation calling Dispose/OnError & conditionally rethrowing
        BuildFh4Sample(Fh4Variant.FinallyCleanupRethrow, includeCatchCall: false).Read((image, metadata) =>
        {
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);
            var contract = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key));
            var h = Assert.Single(Assert.Single(contract.TryBlocks).Handlers);
            Assert.True(h.IsFinallyLowering);
            Assert.Empty(h.CatchTypes);
            Assert.Empty(h.Calls);
            Assert.Contains("catch (finally-cleanup)", Slice.Render(image, metadata, reg, runtime, Small.Key));
            return 0;
        });

        // 5. Malformed nonzero TypeDescriptor is rejected (never accepted as a valid IL2CPP catch)
        BuildFh4Sample(Fh4Variant.MalformedTypeDescriptor, includeCatchCall: false).Read((image, metadata) =>
        {
            Assert.Empty(image.TryBlocks(ImageBase + 0x1000));
            return 0;
        });

        // 6. Probe (a): bogus resolver returning zero ('xor eax, eax; ret') must NOT manufacture System.Exception
        BuildFh4Sample(Fh4Variant.BogusResolverZeroReturn, includeCatchCall: true).Read((image, metadata) =>
        {
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);
            var contract = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key));
            var h = Assert.Single(Assert.Single(contract.TryBlocks).Handlers);
            Assert.Empty(h.CatchTypes);
            Assert.False(h.IsCatchAll);
            Assert.False(h.IsFinallyLowering);
            Assert.Contains("catch (unknown)", Slice.Render(image, metadata, reg, runtime, Small.Key));
            return 0;
        });

        // 7. Probe (b): unidentified writable global (not proven il2cpp_defaults.object_class) must NOT manufacture System.Object
        BuildFh4Sample(Fh4Variant.UnidentifiedWritableGlobal, includeCatchCall: false).Read((image, metadata) =>
        {
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);
            var contract = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key));
            var h = Assert.Single(Assert.Single(contract.TryBlocks).Handlers);
            Assert.Empty(h.CatchTypes);
            Assert.False(h.IsCatchAll);
            Assert.False(h.IsFinallyLowering);
            Assert.Contains("catch (unknown)", Slice.Render(image, metadata, reg, runtime, Small.Key));
            return 0;
        });

        // 8. Probe (c): frame store with no reachable rethrow must NOT be classified as finally-cleanup
        BuildFh4Sample(Fh4Variant.FrameStoreWithoutRethrow, includeCatchCall: false).Read((image, metadata) =>
        {
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);
            var contract = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key));
            var h = Assert.Single(Assert.Single(contract.TryBlocks).Handlers);
            Assert.False(h.IsFinallyLowering);
            Assert.Empty(h.CatchTypes);
            Assert.Contains("catch (unknown)", Slice.Render(image, metadata, reg, runtime, Small.Key));
            return 0;
        });

        // 9. Resolver probe: tag decode (and 0x0FFFFFFF) on an UNRELATED register must NOT prove slot resolver
        BuildFh4Sample(Fh4Variant.ResolverTagDecodeOnUnrelatedReg, includeCatchCall: false).Read((image, metadata) =>
        {
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);
            var contract = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key));
            var h = Assert.Single(Assert.Single(contract.TryBlocks).Handlers);
            Assert.Empty(h.CatchTypes);
            Assert.False(h.IsCatchAll);
            Assert.False(h.IsFinallyLowering);
            return 0;
        });

        // 10. Exclusive continuation throwing a value from an UNRELATED offset must NOT be classified as finally-cleanup or clear calls
        BuildFh4Sample(Fh4Variant.ExclusiveContThrowsUnrelatedOffset, includeCatchCall: false).Read((image, metadata) =>
        {
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);
            var contract = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key));
            var h = Assert.Single(Assert.Single(contract.TryBlocks).Handlers);
            Assert.False(h.IsFinallyLowering);
            Assert.Empty(h.CatchTypes);
            Assert.Contains(h.Calls, c => c.Target.Contains("::OnError()->System.Void", StringComparison.Ordinal));
            return 0;
        });

        // 11. Exclusive continuation executing bare C++ rethrow _CxxThrowException(null, null) IS proven finally-cleanup
        BuildFh4Sample(Fh4Variant.ExclusiveContBareCxxRethrow, includeCatchCall: false).Read((image, metadata) =>
        {
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);
            var contract = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key));
            var h = Assert.Single(Assert.Single(contract.TryBlocks).Handlers);
            Assert.True(h.IsFinallyLowering);
            Assert.Empty(h.CatchTypes);
            Assert.Empty(h.Calls);
            return 0;
        });
    }

    [CatalogTheory]
    [InlineData("CATCH_HANDLER_MISMATCH")]
    public void DetectOmittedMismatchedMultiplicityFilterAndPerHandlerCallDefects(string code)
    {
        using var pe = Compile("""
            using System;
            using System.IO;
            public class SampleType
            {
                public static bool Flag;
                public static void Risky() { }
                public static void OnError() { }
                public static void Cleanup() { }

                public static void MatchingCatch()
                {
                    try { Risky(); }
                    catch (InvalidOperationException) { OnError(); }
                }

                public static void OmittedCatch() { Risky(); }

                public static void WrongTypeCatch()
                {
                    try { Risky(); }
                    catch (FormatException) { OnError(); }
                }

                public static void TooBroadCatch()
                {
                    try { Risky(); }
                    catch (Exception) { OnError(); }
                }

                public static void DroppedCatchCall()
                {
                    try { Risky(); }
                    catch (InvalidOperationException) { }
                }

                public static void BareCatchMatchesException()
                {
                    try { Risky(); }
                    catch (Exception) { OnError(); }
                }

                public static void FinallyOnly()
                {
                    try { Risky(); }
                    finally { Cleanup(); }
                }

                static void HelperWithCatch()
                {
                    try { Risky(); }
                    catch (InvalidOperationException) { OnError(); }
                }

                public static void DelegatedCatch() { HelperWithCatch(); }

                public static void SingleFormatCatch()
                {
                    try { Risky(); }
                    catch (FormatException) { OnError(); }
                }

                public static void TwoFormatCatches()
                {
                    try { Risky(); }
                    catch (FormatException) { OnError(); }
                    try { Risky(); }
                    catch (FormatException) { OnError(); }
                }

                public static void FilterPlusWrongType()
                {
                    try { Risky(); }
                    catch (Exception) when (Flag) { OnError(); }
                    try { Risky(); }
                    catch (FormatException) { OnError(); }
                }

                public static void FirstExternalSecondDroppedCall()
                {
                    try { Risky(); }
                    catch (InvalidOperationException) { Console.WriteLine("ext"); }
                    try { Risky(); }
                    catch (IOException) { }
                }

                public static void CatchWithBothLocalAndExternalGetter()
                {
                    try { Risky(); }
                    catch (InvalidOperationException ex)
                    {
                        OnError();
                        Console.WriteLine(ex.Message);
                    }
                }

                public static void CatchDroppedLocalKeepingExternalGetter()
                {
                    try { Risky(); }
                    catch (InvalidOperationException ex)
                    {
                        Console.WriteLine(ex.Message);
                    }
                }

                public static void CatchDroppedConsoleKeepingExternalGetter()
                {
                    try { Risky(); }
                    catch (InvalidOperationException ex)
                    {
                        OnError();
                        _ = ex.Message;
                    }
                }
            }
            """);

        MethodContract NativeWithBlocks(params EhTryBlock[] blocks) =>
            new("Sample.dll!0x06000010", "Sample.dll!SampleType::Run()->System.Void", ImageBase + 0x1000,
                new("Sample.dll", "SampleType", 0x06000010, 0, null))
            {
                CompleteExtent = true,
                OpaqueHandler = true,
                TryBlocks = blocks
            };

        EhTryBlock Block(ulong funclet, string[] catchTypes, EhCall[] calls, bool isCatchAll = false, bool isFinally = false, bool hasTypeDesc = true, string? cppType = ".?AUIl2CppExceptionWrapper@@") =>
            new(0, 0, [new(ImageBase + 0x1004, ImageBase + 0x1020)],
            [
                new(funclet, [ImageBase + 0x1030], cppType, catchTypes, isCatchAll, 0)
                {
                    HasTypeDescriptor = hasTypeDesc,
                    IsFinallyLowering = isFinally,
                    Calls = calls
                }
            ]);

        Finding[] Check(MethodContract native, string candidateMethod)
        {
            var handle = FindMethod(pe, candidateMethod);
            var reader = pe.GetMetadataReader();
            var decoded = CilBody.Read(pe.GetMethodBody(reader.GetMethodDefinition(handle).RelativeVirtualAddress), reader);
            return CatchHandlerParity.Compare(native, ImageBase, pe, handle, decoded);
        }

        var typedNative = NativeWithBlocks(Block(ImageBase + 0x1080, ["System.InvalidOperationException"],
            [new(ImageBase + 0x1090, "Sample.dll!SampleType::OnError()->System.Void")]));

        Assert.Empty(Check(typedNative, "MatchingCatch"));
        Assert.Empty(Check(typedNative, "DelegatedCatch"));

        var omitted = Assert.Single(Check(typedNative, "OmittedCatch"));
        Assert.Equal(code, omitted.Code);
        Assert.Equal("catch (System.InvalidOperationException)", omitted.Expected);
        Assert.Equal("absent", omitted.Actual);

        var wrongType = Assert.Single(Check(typedNative, "WrongTypeCatch"));
        Assert.Equal(code, wrongType.Code);
        Assert.Equal("catch (System.InvalidOperationException)", wrongType.Expected);
        Assert.Equal("catch (System.FormatException)", wrongType.Actual);

        Assert.Single(Check(typedNative, "TooBroadCatch"), f => f.Code == code);

        var droppedCall = Assert.Single(Check(typedNative, "DroppedCatchCall"));
        Assert.Equal(code, droppedCall.Code);
        Assert.Equal("catch call Sample.dll!SampleType::OnError()->System.Void", droppedCall.Expected);

        var bareNative = NativeWithBlocks(Block(ImageBase + 0x1080, ["System.Object"],
            [new(ImageBase + 0x1090, "Sample.dll!SampleType::OnError()->System.Void")], isCatchAll: true));
        Assert.Empty(Check(bareNative, "BareCatchMatchesException"));
        Assert.Empty(Check(bareNative, "FinallyOnly"));

        // Finally lowering & malformed nonzero TypeDescriptor both produce 0 findings
        Assert.Empty(Check(NativeWithBlocks(Block(ImageBase + 0x1080, [], [], isFinally: true)), "OmittedCatch"));
        Assert.Empty(Check(NativeWithBlocks(Block(ImageBase + 0x1080, ["System.Object"], [], hasTypeDesc: true, cppType: null)), "OmittedCatch"));

        // Multiplicity: 2 native FormatException handlers vs 1 candidate FormatException handler MUST fail
        var twoFormatNative = NativeWithBlocks(
            Block(ImageBase + 0x1080, ["System.FormatException"], []),
            Block(ImageBase + 0x10C0, ["System.FormatException"], []));
        Assert.Empty(Check(twoFormatNative, "TwoFormatCatches"));
        var missingSecond = Assert.Single(Check(twoFormatNative, "SingleFormatCatch"));
        Assert.Equal(code, missingSecond.Code);
        Assert.Equal("catch (System.FormatException)", missingSecond.Expected);
        Assert.Equal("absent", missingSecond.Actual);

        // A single Filter region does NOT disable type checking on other unmatched native handlers
        var twoDistinctNative = NativeWithBlocks(
            Block(ImageBase + 0x1080, ["System.InvalidOperationException"], []),
            Block(ImageBase + 0x10C0, ["System.IO.IOException"], []));
        var filterMismatch = Assert.Single(Check(twoDistinctNative, "FilterPlusWrongType"));
        Assert.Equal(code, filterMismatch.Code);
        Assert.Equal("catch (System.IO.IOException)", filterMismatch.Expected);
        Assert.Equal("catch (System.FormatException)", filterMismatch.Actual);

        // Per-handler call completeness: external call in handler #1 does NOT mask dropped call in handler #2
        var perHandlerCallNative = NativeWithBlocks(
            Block(ImageBase + 0x1080, ["System.InvalidOperationException"], []),
            Block(ImageBase + 0x10C0, ["System.IO.IOException"], [new(ImageBase + 0x10D0, "Sample.dll!SampleType::OnError()->System.Void")]));
        var secondDropped = Assert.Single(Check(perHandlerCallNative, "FirstExternalSecondDroppedCall"));
        Assert.Equal(code, secondDropped.Code);
        Assert.Equal("catch call Sample.dll!SampleType::OnError()->System.Void", secondDropped.Expected);

        // Per-expected-call uncertainty: external/virtual getter (ex.Message) in the SAME catch MUST NOT excuse a missing local or Console call
        var mixedNative = NativeWithBlocks(Block(ImageBase + 0x1080, ["System.InvalidOperationException"],
        [
            new(ImageBase + 0x1090, "Sample.dll!SampleType::OnError()->System.Void"),
            new(ImageBase + 0x10A0, "mscorlib.dll!System.Console::WriteLine(System.String)->System.Void")
        ]));
        Assert.Empty(Check(mixedNative, "CatchWithBothLocalAndExternalGetter"));
        var droppedLocalSameCatch = Assert.Single(Check(mixedNative, "CatchDroppedLocalKeepingExternalGetter"));
        Assert.Equal(code, droppedLocalSameCatch.Code);
        Assert.Equal("catch call Sample.dll!SampleType::OnError()->System.Void", droppedLocalSameCatch.Expected);
        var droppedConsoleSameCatch = Assert.Single(Check(mixedNative, "CatchDroppedConsoleKeepingExternalGetter"));
        Assert.Equal(code, droppedConsoleSameCatch.Code);
        Assert.Equal("catch call mscorlib.dll!System.Console::WriteLine(System.String)->System.Void", droppedConsoleSameCatch.Expected);
    }

    [Fact]
    public void DecodeFh4RvaContinuation()
    {
        var sample = BuildFh4Sample(Fh4Variant.BareObjectClass, includeCatchCall: false);
        void WriteRdata(uint rva, byte[] bytes) => bytes.CopyTo(sample.Image, 1024 + (int)(rva - 0x2000));
        List<byte> handlerMap = [];
        handlerMap.AddRange(EncodeFh4Unsigned(1));
        handlerMap.Add(0x1A); // dispType | contIsRVA | contAddr=1
        handlerMap.AddRange(BinarySample.Words(0x2900));
        handlerMap.AddRange(BinarySample.Words(0x1080));
        handlerMap.AddRange(BinarySample.Words(0x1030));
        WriteRdata(0x28A0, [.. handlerMap]);

        sample.Read((image, metadata) =>
        {
            var tb = Assert.Single(image.TryBlocks(ImageBase + 0x1000));
            var h = Assert.Single(tb.Handlers);
            Assert.Equal([ImageBase + 0x1030], h.Continuations);
            return 0;
        });
    }
}

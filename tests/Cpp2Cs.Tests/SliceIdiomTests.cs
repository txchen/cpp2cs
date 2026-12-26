using System.Buffers.Binary;
using System.Text;
using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public class SliceIdiomTests
{
    static void PutRel32(byte[] image, int fileOffset, int fromRva, int targetRva) =>
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(fileOffset), targetRva - (fromRva + 4));

    internal static void WriteExports(BinarySample sample, params (string Name, int Rva)[] exports)
    {
        var sorted = exports.OrderBy(e => e.Name, StringComparer.Ordinal).ToArray();
        const int dirDataOff = 1024;
        const int dirRva = 0x2400;
        BinarySample.Put(sample.Image, 264, dirRva);
        BinarySample.Put(sample.Image, 268, 256);
        int funcOff = dirDataOff + 40;
        int nameOff = funcOff + sorted.Length * 4;
        int ordOff = nameOff + sorted.Length * 4;
        int strOff = ordOff + sorted.Length * 2;
        if ((strOff & 3) != 0) strOff += 4 - (strOff & 3);
        sample.Data(dirDataOff + 20, sorted.Length, sorted.Length, dirRva + (funcOff - dirDataOff), dirRva + (nameOff - dirDataOff), dirRva + (ordOff - dirDataOff));
        for (int i = 0; i < sorted.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(sample.Image.AsSpan(1024 + funcOff + i * 4), sorted[i].Rva);
            BinaryPrimitives.WriteInt32LittleEndian(sample.Image.AsSpan(1024 + nameOff + i * 4), dirRva + (strOff - dirDataOff));
            BinaryPrimitives.WriteUInt16LittleEndian(sample.Image.AsSpan(1024 + ordOff + i * 2), (ushort)i);
            byte[] ascii = Encoding.ASCII.GetBytes(sorted[i].Name + "\0");
            ascii.CopyTo(sample.Image, 1024 + strOff);
            strOff += ascii.Length;
        }
    }

    [Fact]
    public void RecognizeMsvcWriteBarrierAddAndLeaFieldStoresWithoutIncompleteExtent()
    {
        var sample = new BinarySample();
        sample.Set(19, 0, sample.Name("Holder"));
        sample.Set(19, 28, 1);
        sample.Tables[19][68] = 2;
        sample.Set(5, 0, sample.Name("AssignPair"));
        sample.Set(5, 12, 0);
        sample.Set(5, 24, 0x86);
        sample.Tables[5][30] = 2;
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("first"), 0x08000001, 2, sample.Name("second"), 0x08000002, 2));
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("First"), 2, 0x04000001, sample.Name("Second"), 2, 0x04000002));
        sample.Pointer(216, 920);
        sample.Pointer(920, 936);
        sample.Data(936, 0x10, 0x18);

        // Export il2cpp_gc_wbarrier_set_field at RVA 0x1100:
        //   0x1100: mov rcx, rdx; mov rdx, r8; jmp 0x1120
        //   0x1120: mov [rcx], rdx; jmp 0x1140 (mark)
        //   0x1140: ret (mark)
        //   0x1080: jmp 0x1140 (thunk called by method)
        WriteExports(sample, ("il2cpp_gc_wbarrier_set_field", 0x1100));
        Convert.FromHexString("488BCA498BD0E915000000").CopyTo(sample.Image, 512 + 0x100);
        Convert.FromHexString("488911E918000000").CopyTo(sample.Image, 512 + 0x120);
        sample.Image[512 + 0x140] = 0xC3;
        Convert.FromHexString("E9BB000000").CopyTo(sample.Image, 512 + 0x80);

        // Method at RVA 0x1000:
        //   00: mov rbx, rcx            (48 89 CB)
        //   03: mov rdi, r8             (4C 89 C7)
        //   06: add rcx, 0x10           (48 83 C1 10)
        //   0A: mov [rcx], rdx          (48 89 11)
        //   0D: call 0x1080             (E8 6E 00 00 00)
        //   12: lea rcx, [rbx+0x18]     (48 8D 4B 18)
        //   16: mov [rcx], rdi          (48 89 39)
        //   19: jmp 0x1080              (E9 62 00 00 00)
        Convert.FromHexString("4889CB4C89C74883C110488911E86E000000488D4B18488939E962000000").CopyTo(sample.Image, 512);

        string rendered = sample.Read((pe, metadata) =>
        {
            var reg = Registrations.Find(pe, metadata);
            var runtime = new RuntimeTypes(pe, metadata, reg);
            var contracts = Slice.Extract(pe, metadata, reg, runtime, Small.Key);
            var contract = Assert.Single(contracts);
            Assert.True(contract.CompleteExtent);
            Assert.Contains(contract.Fields, f => f.Field == "First" && f.Receiver == "this" && f.Value == "arg0" && f.IsWrite);
            Assert.Contains(contract.Fields, f => f.Field == "Second" && f.Receiver == "this" && f.Value == "arg1" && f.IsWrite);
            Assert.DoesNotContain(contract.Unknowns, u => u.Reason is "unresolved memory access" or "unresolved call" or "incomplete native extent");
            string pseudo = PseudoView.Render(pe.Base, Small.Key, contracts, true);
            Assert.Contains("100D [barrier-mark(this.First)]", pseudo);
            Assert.Contains("1019 tail [barrier-mark(this.Second)]", pseudo);
            return Slice.Render(pe.Base, Small.Key, contracts);
        });
        Assert.Contains("this.First = arg0;", rendered);
        Assert.Contains("this.Second = arg1;", rendered);
        Assert.Contains("helper il2cpp_gc_wbarrier_mark(this.First)", rendered);
        Assert.Contains("helper il2cpp_gc_wbarrier_mark(this.Second)", rendered);
        Assert.DoesNotContain("unknown:", rendered);
    }

    [Fact]
    public void ResolveAliasedDirectBaseConstructorCallInDerivedConstructor()
    {
        var sample = new BinarySample();
        // Type 0: BaseItem (parent = Object/type 2), Method 0: BaseItem::.ctor() at RVA 0x1040 (aliased)
        // Type 1: OtherItem (parent = Object/type 2), Method 1: OtherItem::.ctor() at RVA 0x1040 (aliased)
        // Type 2: DerivedItem (parent = BaseItem/type 3), Method 2: DerivedItem::.ctor() at RVA 0x1000
        byte[] typeRow = sample.Tables[19].ToArray();
        sample.Tables[19].AddRange(typeRow);
        sample.Tables[19].AddRange(typeRow);
        sample.Set(19, 0, sample.Name("BaseItem"));
        sample.Set(19, 8, 3);
        sample.Set(19, 16, 2);
        sample.Set(19, 28, 1);
        sample.Set(19, 36, 0);
        sample.Tables[19][64] = 1;
        sample.Set(19, 84, 0x02000001);

        sample.Set(19, 88 + 0, sample.Name("OtherItem"));
        sample.Set(19, 88 + 8, 4);
        sample.Set(19, 88 + 16, 2);
        sample.Set(19, 88 + 28, 1);
        sample.Set(19, 88 + 36, 1);
        sample.Tables[19][88 + 64] = 1;
        sample.Set(19, 88 + 84, 0x02000002);

        sample.Set(19, 176 + 0, sample.Name("DerivedItem"));
        sample.Set(19, 176 + 8, 5);
        sample.Set(19, 176 + 16, 3); // direct BaseType = BaseItem (type descriptor 3)
        sample.Set(19, 176 + 28, 1);
        sample.Set(19, 176 + 36, 2);
        sample.Tables[19][176 + 64] = 1;
        sample.Set(19, 176 + 84, 0x02000003);

        // Update Image type count = 3, MetadataRegistration type counts = 3
        sample.Set(20, 12, 3);
        sample.Word(208, 3);
        sample.Word(224, 3);
        sample.Pointer(216, 920);
        sample.Word(920, 0); sample.Word(928, 0); sample.Word(936, 0);
        sample.Pointer(232, 952);
        sample.Pointer(952, 984);
        sample.Pointer(960, 984);
        sample.Pointer(968, 984);
        sample.Data(984, 16, 0, 0, 0);

        // Types table: 0=Double, 1=Class0, 2=Object, 3=BaseItem(0), 4=OtherItem(1), 5=DerivedItem(2), 6=Void
        sample.Word(176, 7);
        sample.Pointer(184, 800);
        sample.Pointer(800, 264);
        sample.Pointer(808, 368);
        sample.Pointer(816, 384);
        sample.Pointer(824, 860);
        sample.Pointer(832, 876);
        sample.Pointer(840, 892);
        sample.Pointer(848, 908);
        sample.Data(860, 0, 0, 0x12 << 16);
        sample.Data(876, 1, 0, 0x12 << 16);
        sample.Data(892, 2, 0, 0x12 << 16);
        sample.Data(908, 0, 0, 0x01 << 16);

        // Methods: 0 = BaseItem::.ctor, 1 = OtherItem::.ctor, 2 = DerivedItem::.ctor
        byte[] methodRow = sample.Tables[5].ToArray();
        sample.Tables[5].AddRange(methodRow);
        sample.Tables[5].AddRange(methodRow);
        int ctorName = sample.Name(".ctor");
        for (int m = 0; m < 3; m++)
        {
            int off = m * 32;
            sample.Set(5, off + 0, ctorName);
            sample.Set(5, off + 4, m);
            sample.Set(5, off + 8, 6); // Void
            sample.Set(5, off + 20, 0x06000001 + m);
            sample.Tables[5][off + 24] = 0x86; // instance public (not static)
            sample.Tables[5][off + 25] = 0x18; // SpecialName | RTSpecialName
        }

        sample.Word(48, 3);
        sample.Pointer(56, 640);
        sample.Word(640, BinarySample.Base + 0x1040); // BaseItem::.ctor
        sample.Word(648, BinarySample.Base + 0x1040); // OtherItem::.ctor (aliased!)
        sample.Word(656, BinarySample.Base + 0x1000); // DerivedItem::.ctor

        // DerivedItem::.ctor (0x1000): xor edx, edx; jmp 0x1040
        Convert.FromHexString("31D2E939000000").CopyTo(sample.Image, 512);
        // Shared ctor (0x1040): ret
        sample.Image[512 + 0x40] = 0xC3;

        string derivedKey = "Sample.dll!0x06000003";
        string rendered = sample.Read((pe, metadata) =>
        {
            var reg = Registrations.Find(pe, metadata);
            var runtime = new RuntimeTypes(pe, metadata, reg);
            var contracts = Slice.Extract(pe, metadata, reg, runtime, derivedKey);
            var contract = Assert.Single(contracts);
            var call = Assert.Single(contract.Calls);
            Assert.Equal(["Sample.dll!BaseItem::.ctor()->System.Void"], call.Candidates);
            Assert.DoesNotContain(contract.Unknowns, u => u.Reason == "unresolved call");
            return Slice.Render(pe.Base, derivedKey, contracts);
        });
        Assert.Contains("call Sample.dll!BaseItem::.ctor()->System.Void", rendered);
        Assert.DoesNotContain("unknown call", rendered);
    }

    [Fact]
    public void AnnotateRuntimeHelpersAndRenderUtf8StringLiteralsVerbatim()
    {
        var sample = new BinarySample();
        sample.Set(19, 0, sample.Name("ErrorHost"));
        sample.Set(19, 28, 1);
        sample.Set(5, 0, sample.Name("Fail"));
        sample.Set(5, 8, 1); // Void
        sample.Set(5, 24, 0x96); // static

        // UTF-8 non-ASCII string literal in metadata literal table (index 0)
        const string nonAscii = "状態エラー: 未初期化";
        byte[] utf8 = Encoding.UTF8.GetBytes(nonAscii);
        sample.Tables[0].AddRange(BinarySample.Words(utf8.Length, 0));
        sample.Tables[1].AddRange(utf8);

        // Tagged usage slots in .data (base RVA 0x2000):
        //   slot at data+1280 (RVA 0x2500): kind 1 (TypeInfo), index 2 (System.Object) -> (1<<29) | (2<<1) | 1 = 0x20000005
        //   slot at data+1288 (RVA 0x2508): kind 5 (StringLiteral), index 0 -> (5<<29) | 1 = 0xA0000001
        sample.Word(1280, 0x20000005);
        sample.Word(1288, 0xA0000001);

        // Exports:
        //   il2cpp_object_new @ 0x1100: sub rsp, 28h; call 0x1120; add rsp, 28h; ret
        //   inner_object_new  @ 0x1120: ret
        //   il2cpp_array_new  @ 0x1140: ret
        //   il2cpp_raise_exception @ 0x1160: sub rsp, 28h; xor edx, edx; call 0x1180; int3
        //   inner_raise       @ 0x1180: int3
        //   raise_wrapper     @ 0x11A0: sub rsp, 28h; call 0x1180; int3
        //   metadata_init     @ 0x11C0: exported il2cpp_codegen_initialize_runtime_metadata: ret
        WriteExports(sample,
            ("il2cpp_array_new", 0x1140),
            ("il2cpp_codegen_initialize_runtime_metadata", 0x11C0),
            ("il2cpp_object_new", 0x1100),
            ("il2cpp_raise_exception", 0x1160));
        Convert.FromHexString("4883EC28E8170000004883C428C3").CopyTo(sample.Image, 512 + 0x100);
        sample.Image[512 + 0x120] = 0xC3;
        sample.Image[512 + 0x140] = 0xC3;
        Convert.FromHexString("4883EC2833D2E815000000CC").CopyTo(sample.Image, 512 + 0x160);
        sample.Image[512 + 0x180] = 0xCC;
        Convert.FromHexString("4883EC28E8D7FFFFFFCC").CopyTo(sample.Image, 512 + 0x1A0);
        sample.Image[512 + 0x1C0] = 0xC3;

        // Method at RVA 0x1000:
        //   00: lea rcx, [rip -> 0x2500]  (48 8D 0D ..)  next=07, rel=0x14F9
        //   07: call 0x11C0               (E8 ..)        next=0C, rel=0x01B4
        //   0C: mov rcx, rax              (48 89 C1)
        //   0F: mov edx, 4                (BA 04 00 00 00)
        //   14: call 0x1140 (array_new)   (E8 ..)        next=19, rel=0x0127
        //   19: mov rcx, [rip -> 0x2500]  (48 8B 0D ..)  next=20, rel=0x14E0
        //   20: call 0x1120 (inner objnew)(E8 ..)        next=25, rel=0x00FB
        //   25: mov rbx, rax              (48 89 C3)
        //   28: lea rcx, [rip -> 0x2508]  (48 8D 0D ..)  next=2F, rel=0x14D9
        //   2F: call 0x11C0 (meta_init)   (E8 ..)        next=34, rel=0x018C
        //   34: mov rcx, rbx              (48 89 D9)
        //   37: call 0x11A0 (raise_wrap)  (E8 ..)        next=3C, rel=0x0164
        //   3C: int3                      (CC)
        List<byte> code = [];
        void Emit(string hex) => code.AddRange(Convert.FromHexString(hex));
        void EmitRip(string prefix, int targetRva)
        {
            Emit(prefix);
            int rel = targetRva - (0x1000 + code.Count + 4);
            code.AddRange(BinarySample.Words(rel));
        }
        EmitRip("488D0D", 0x2500);
        EmitRip("E8", 0x11C0);
        Emit("4889C1");
        Emit("BA04000000");
        EmitRip("E8", 0x1140);
        EmitRip("488B0D", 0x2500);
        EmitRip("E8", 0x1120);
        Emit("4889C3");
        EmitRip("488D0D", 0x2508);
        EmitRip("E8", 0x11C0);
        Emit("4889D9");
        EmitRip("E8", 0x11A0);
        Emit("CC");
        code.ToArray().CopyTo(sample.Image, 512);

        string rendered = sample.Read((pe, metadata) =>
        {
            var reg = Registrations.Find(pe, metadata);
            var runtime = new RuntimeTypes(pe, metadata, reg);
            return Slice.Render(pe, metadata, reg, runtime, Small.Key);
        });
        Assert.Contains("helper il2cpp_metadata_init(System.Object)", rendered);
        Assert.Contains("helper il2cpp_array_new(System.Object, 4)", rendered);
        Assert.Contains("helper il2cpp_object_new(System.Object)", rendered);
        Assert.Contains($"\"{nonAscii}\"", rendered);
        Assert.Contains($"helper il2cpp_metadata_init(\"{nonAscii}\")", rendered);
        Assert.Contains("helper il2cpp_raise_exception(System.Object)", rendered);
        Assert.DoesNotContain("\\u", rendered);
        Assert.DoesNotContain("unknown call", rendered);
    }

    [Fact]
    public void RenderMoveNextStateDispatchSummaryHeader()
    {
        // Build a synthetic MoveNext()->System.Void with <>1__state dispatch:
        //   0x1000: mov eax, [rcx+10h]; test eax, eax; je 0x1020 (state 0); cmp eax, 1; je 0x1030 (state 1); jmp 0x1010 (default -> state -1)
        const ulong baseAddr = 0x180000000;
        static Instruction[] Decode(ulong ip, string hex) =>
            Iced.Intel.Decoder.Create(64, Convert.FromHexString(hex), ip).ToArray();

        var b0 = new BasicBlock(baseAddr + 0x1000, Decode(baseAddr + 0x1000, "8B411085C07419"), [new("taken", baseAddr + 0x1020, []), new("otherwise", baseAddr + 0x1007, [])]);
        var b1 = new BasicBlock(baseAddr + 0x1007, Decode(baseAddr + 0x1007, "83F8017424"), [new("taken", baseAddr + 0x1030, []), new("otherwise", baseAddr + 0x1010, [])]);
        var bInit = new BasicBlock(baseAddr + 0x1010, Decode(baseAddr + 0x1010, "C3"), []);
        var bState0 = new BasicBlock(baseAddr + 0x1020, Decode(baseAddr + 0x1020, "C3"), []);
        var bState1 = new BasicBlock(baseAddr + 0x1030, Decode(baseAddr + 0x1030, "C3"), []);

        var contract = new MethodContract(
            "Sample.dll!0x06000010",
            "Sample.dll!Demo.Worker+<RunAsync>d__4::MoveNext()->System.Void",
            baseAddr + 0x1000,
            new("Sample.dll", "Demo.Worker+<RunAsync>d__4", 0x06000010, 0, null))
        {
            CompleteExtent = true,
            Blocks = [b0, b1, bInit, bState0, bState1],
            Fields = [new(baseAddr + 0x1000, "this", "<>1__state", "System.Int32", OpAccess.Read, null) { DeclaringType = "Demo.Worker+<RunAsync>d__4" }]
        };

        string rendered = Slice.Render(baseAddr, contract.Key, [contract]);
        Assert.Contains("state dispatch: -1 -> 0x00001010, 0 -> 0x00001020, 1 -> 0x00001030", rendered);

        var shared = new BasicBlock(baseAddr + 0x1040, Decode(baseAddr + 0x1040, "C3"), []);
        var handler = new BasicBlock(baseAddr + 0x1050, Decode(baseAddr + 0x1050, "0F0B"), []);
        BasicBlock ToShared(BasicBlock block, string code) => block with
        {
            Instructions = Decode(block.Start, code), Edges = [new("goto", shared.Start, [])]
        };
        var phases = contract with
        {
            Blocks = [b0, b1, bInit, ToShared(bState0, "B801000000EB19"), ToShared(bState1, "B802000000EB09"), shared, handler],
            CallSites = [new(bState0.Start, bState1.Start, handler.Start, 1)]
        };
        string pseudo = PseudoView.Render(baseAddr, phases.Key, [phases], true);
        Assert.Contains("this.<>1__state", pseudo);
        Assert.Contains("phase state -1:" + Environment.NewLine + "  1010:", pseudo);
        Assert.Contains("phase state 0:" + Environment.NewLine + "  1020:", pseudo);
        Assert.Contains("phase state 1:" + Environment.NewLine + "  1030:", pseudo);
        Assert.Contains("phase shared:" + Environment.NewLine + "  1040:", pseudo);
        Assert.Contains("phase handlers:" + Environment.NewLine + "  1050:", pseudo);
        Assert.Single(pseudo.Split('\n'), line => line.Contains("1040 native(ret)"));
    }
}

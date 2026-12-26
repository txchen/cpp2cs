using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace Cpp2Cs.Tests;

public class MetadataLiteralCacheTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("wrong tag")]
    [InlineData("wrong stride")]
    [InlineData("wrong blob")]
    [InlineData("wrong call")]
    [InlineData("wrong cache")]
    [InlineData("aliased globals")]
    [InlineData("extra effect")]
    [InlineData("wrong value")]
    public void RequireTheLiteralLookupAndPublication(string variant)
    {
        const ulong image = BinarySample.Base;
        var a = new Assembler(64);
        var slow = a.CreateLabel();
        var literal = a.CreateLabel();
        var publish = a.CreateLabel();
        var write = a.CreateLabel();
        var done = a.CreateLabel();
        void Load(Register dest, int slot) => a.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, dest, new MemoryOperand(Register.RIP, (long)image + slot)));
        a.push(rdi);
        a.sub(rsp, 32);
        a.mov(rdi, rcx);
        if (variant == "extra effect") a.call(image + 0x13E0);
        a.xor(ecx, ecx);
        a.@lock.xadd(__qword_ptr[rdi], rcx);
        a.movzx(r8d, cl);
        a.not(r8b);
        a.test(r8b, 1);
        a.je(slow);
        a.mov(rax, rcx);
        a.add(rsp, 32);
        a.pop(rdi);
        a.ret();
        a.Label(ref slow);
        a.mov(r8d, ecx);
        a.mov(eax, ecx);
        a.shr(r8d, 1);
        a.and(r8d, 0x0fffffff);
        a.shr(eax, 29);
        a.dec(eax);
        a.AddInstruction(Instruction.Create(Code.Cmp_rm32_imm8, Register.EAX, 5));
        a.ja(done);
        a.AddInstruction(Instruction.Create(Code.Lea_r64_m, Register.R11, new MemoryOperand(Register.RIP, (long)image)));
        a.cdqe();
        a.mov(__qword_ptr[rsp + 48], rbx);
        a.mov(edx, __dword_ptr[r11 + rax * 4 + 0x1380]);
        a.add(rdx, r11);
        a.jmp(rdx);
        a.Label(ref literal);
        Load(Register.RAX, 0x2900);
        a.lea(rbx, __[r8 * (variant == "wrong stride" ? 4 : 8)]);
        a.mov(r9, __qword_ptr[rbx + rax]);
        a.test(r9, r9);
        a.jne(write);
        Load(Register.R8, variant == "aliased globals" ? 0x2900 : 0x2910);
        Load(Register.RAX, 0x2920);
        a.movsxd(rdx, __dword_ptr[rax + 8]);
        a.movsxd(rax, __dword_ptr[rax + (variant == "wrong blob" ? 12 : 16)]);
        a.add(rdx, rbx);
        a.add(rax, r8);
        a.movsxd(rcx, __dword_ptr[rdx + r8 + 4]);
        a.mov(edx, __dword_ptr[rdx + r8]);
        a.add(rcx, rax);
        a.call(image + (variant == "wrong call" ? 0x13E0UL : 0x13F0UL));
        a.mov(r9, rax);
        Load(Register.RAX, variant == "wrong cache" ? 0x2930 : 0x2900);
        a.mov(__qword_ptr[rbx + rax], variant == "wrong value" ? r8 : r9);
        a.Label(ref publish);
        a.test(r9, r9);
        a.je(done);
        a.Label(ref write);
        a.mov(__qword_ptr[rdi], r9);
        a.Label(ref done);
        a.mov(rbx, __qword_ptr[rsp + 48]);
        a.mov(rax, r9);
        a.add(rsp, 32);
        a.pop(rdi);
        a.ret();

        using var bytes = new MemoryStream();
        var labels = a.Assemble(new StreamCodeWriter(bytes), image + 0x1200, BlockEncoderOptions.ReturnNewInstructionOffsets);
        var sample = MetadataGuardProjectionTests.Guarded("33D2B907000000E8140000004883C428C3", prefix: "4883EC28");
        BinarySample.Put(sample.Image, 264, 0x2300);
        BinarySample.Put(sample.Image, 268, 64);
        sample.Data(788, 1, 1, 0x2340, 0x2350, 0x2360);
        sample.Data(832, 0x13F0);
        sample.Data(848, 0x2380);
        sample.Data(864, 0);
        "il2cpp_string_new_len\0"u8.CopyTo(sample.Image.AsSpan(1920));
        BinarySample.Put(sample.Image, 0x395, 0x13D0 - 0x1199);
        sample.Image = [.. sample.Image[..1024], .. new byte[512], .. sample.Image[1024..]];
        BinarySample.Put(sample.Image, 400, 1024);
        BinarySample.Put(sample.Image, 408, 1024);
        BinarySample.Put(sample.Image, 452, 1536);
        for (int i = 0; i < 6; i++)
        {
            bool isLiteral = i == (variant == "wrong tag" ? 3 : 4);
            BinarySample.Put(sample.Image, 0x580 + 4 * i, (int)(labels.GetLabelRIP(isLiteral ? literal : publish) - image));
        }
        bytes.ToArray().CopyTo(sample.Image, 1024);
        sample.Image[0x3B0..0x3B7].CopyTo(sample.Image, 0x5D0);
        BinarySample.Put(sample.Image, 0x5D3, 0x1200 - 0x13D7);
        sample.Image[0x5F0] = 0xC3;
        var contract = sample.Read((pe, metadata) =>
        {
            var reg = Registrations.Find(pe, metadata);
            return Slice.Extract(pe, metadata, reg, new(pe, metadata, reg), Small.Key)[0];
        });
        if (variant != "valid")
        {
            Assert.Contains(contract.Unknowns, u => u.Reason.Contains("metadata initialization"));
            return;
        }
        Assert.Equal("runtime metadata init", Assert.Single(contract.Guards).Reason);
        Assert.Single(contract.Calls);
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "out");
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference"), "--out", work];
            Assert.Equal(0, Program.Main(["lift", "--tier", "1", .. args]));
            Assert.Contains("@Read1(7)", File.ReadAllText(Directory.GetFiles(Path.Combine(work, "src", "Sample.dll"), "*.cs").Single()));
            Assert.Equal(0, Program.Main(["verify", .. args]));
            return 0;
        });
    }
}

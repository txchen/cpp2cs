using Iced.Intel;

namespace Cpp2Cs;

static class ConstantGetter
{
    public static bool Matches(PhysicalMethod body, PhysicalMethod getter)
    {
        if (!body.Complete || !getter.Complete || body.Handler || getter.Handler ||
            body.Instructions.Length != getter.Instructions.Length || getter.Instructions.Length is 0 or > 24 ||
            getter.Instructions[^1].Mnemonic != Mnemonic.Ret) return false;
        static bool HasGuard(Instruction[] code) =>
            code.Length > 6 && code[1] is { Code: Code.Cmp_rm8_imm8, IsIPRelativeMemoryOperand: true, Immediate8: 0 } cmp &&
            code[2].Mnemonic == Mnemonic.Jne && code[2].NearBranchTarget == code[6].IP &&
            code[3].Mnemonic == Mnemonic.Lea && code[4].Mnemonic == Mnemonic.Call &&
            code[5] is { Code: Code.Mov_rm8_imm8, IsIPRelativeMemoryOperand: true, Immediate8: 1 } store &&
            store.IPRelativeMemoryAddress == cmp.IPRelativeMemoryAddress;

        var a = body.Instructions;
        var b = getter.Instructions;
        bool guarded = HasGuard(a) && HasGuard(b);
        for (int i = 0; i < a.Length; i++)
        {
            var op = a[i];
            if (guarded && i is 1 or 5) op.MemoryDisplacement64 = b[i].IPRelativeMemoryAddress;
            if (guarded && i == 2) op.NearBranch64 = b[i].NearBranchTarget;
            if (op != b[i]) return false;
        }
        return true;
    }
}

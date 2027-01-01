using Iced.Intel;

namespace Cpp2Cs;

static class IntegerRemainder
{
    public static bool Matches(MethodContract native, ArithmeticOp product, CilBody cil, ArithmeticOp division)
    {
        if (product is not { Kind: "int-const", Operator: "mul", IntConstant: > 1 } || division.Operator != "div" ||
            product.IntConstant != division.IntConstant || !HasRemainder(cil, division)) return false;
        foreach (var block in native.Blocks)
        {
            int i = Array.FindIndex(block.Instructions, op => op.IP == product.Site);
            if (i >= 0) return Lowered(native, block, i, (uint)product.IntConstant);
        }
        return false;
    }

    static bool HasRemainder(CilBody body, ArithmeticOp division)
    {
        var ops = body.Instructions;
        int i = Array.FindIndex(ops, op => (ulong)op.Offset == division.Site);
        if (i < 2 || ops[i].Op.Name != "div" || ops[i - 1].Int32Constant != division.IntConstant) return false;
        int input = i - 2;
        if (input >= 2 && ops[input].Op.Name == "rem" && ops[input - 1].Int32Constant is > 1 and int multiple &&
            multiple % division.IntConstant == 0) input -= 2;
        var value = ops[input];
        if (value.LoadedLocal == null && value.Op.Name is not ("ldarg.0" or "ldarg.1" or "ldarg.2" or "ldarg.3")) return false;
        if (value.LoadedLocal is int slot && ((uint)slot >= body.Locals.Length || body.Locals[slot] != "System.Int32" ||
            ops.Any(op => op.AddressedLocal == slot))) return false;
        var targets = ops.SelectMany(op => op.Targets).ToHashSet();
        for (int j = input + 1; j < ops.Length && j <= i + 6; j++)
        {
            if (targets.Contains(ops[j].Offset) || ops[j].Op.Name is "starg" or "starg.s" ||
                value.LoadedLocal is int local && (ops[j].StoredLocal == local || ops[j].AddressedLocal == local)) return false;
            if (j >= i + 3 && ops[j].Op.Name == "rem" && ops[j - 1].Int32Constant == division.IntConstant &&
                ops[j - 2].Op == value.Op && ops[j - 2].Bits == value.Bits) return true;
            if (ops[j].Op.FlowControl is not (System.Reflection.Emit.FlowControl.Next or System.Reflection.Emit.FlowControl.Call)) return false;
        }
        return false;
    }

    static bool Lowered(MethodContract body, BasicBlock block, int i, uint divisor)
    {
        var ops = block.Instructions;
        var product = ops[i];
        if (product.Code is not (Code.Imul_r32_rm32_imm32 or Code.Imul_r32_rm32_imm8) ||
            product.Op1Kind != OpKind.Register || product.GetImmediate(2) != divisor) return false;
        var quotient = product.Op1Register;
        int j = i - 1;
        bool skippedCall = j >= 3 && ops[j].Code == Code.Call_rel32_64 && ops[j - 1].Code == Code.Mov_rm32_r32 &&
            ops[j - 1].MemoryBase == Register.RSP && ops[j - 1].Op1Register == quotient &&
            ops[j - 2] is { Code: Code.Mov_r64_rm64, Op0Register: Register.RCX, IsIPRelativeMemoryOperand: true } &&
            TypedReturn.IsNonvolatile(quotient.GetFullRegister());
        if (skippedCall) j -= 3;
        bool signed = j >= 0 && ops[j].Code == Code.Add_r32_rm32;
        if (signed)
        {
            if (j < 3 || ops[j].Op0Register != quotient || ops[j].Op1Kind != OpKind.Register) return false;
            var sign = ops[j].Op1Register;
            if (sign == Register.ESP || sign == quotient || ops[j - 1] is not { Code: Code.Shr_rm32_imm8, Immediate8: 31 } ||
                ops[j - 1].Op0Register != sign || !Copy(ops[j - 2], sign, quotient)) return false;
            j -= 3;
            if (ops[j] is { Code: Code.Lea_r64_m, Op0Register: Register.RDX, MemoryBase: Register.RSP } &&
                quotient != Register.EDX) j--;
        }
        if (j < 2 || ops[j].Op0Register != quotient ||
            ops[j].Code != (signed ? Code.Sar_rm32_imm8 : Code.Shr_rm32_imm8)) return false;
        int shift = ops[j--].Immediate8;
        if (shift is < 1 or > 30) return false;
        var correction = ops[j];
        if (signed || quotient != Register.EDX) j--;
        if (j >= 0 && signed && ops[j] is { Code: Code.Mov_r32_imm32, Op0Register: Register.EAX }) j--;
        if (j < 1 || ops[j].Code != (signed ? Code.Imul_rm32 : Code.Mul_rm32) || ops[j].Op0Kind != OpKind.Register ||
            ops[j - 1] is not { Code: Code.Mov_r32_imm32, Op0Register: Register.EAX } magic) return false;
        var input = ops[j].Op0Register;
        if (!TypedReturn.IsNonvolatile(input.GetFullRegister()) || input == quotient || input == product.Op0Register ||
            quotient == Register.ESP || product.Op0Register == Register.ESP) return false;
        if (signed)
        {
            if (magic.Immediate32 <= int.MaxValue || correction.Op0Register != quotient ||
                !(correction.Code == Code.Add_r32_rm32 && quotient == Register.EDX && correction.Op1Register == input ||
                  correction.Code == Code.Lea_r32_m && correction.MemoryBase == input.GetFullRegister() &&
                  correction.MemoryIndex == Register.RDX && correction.MemoryIndexScale == 1 && correction.MemoryDisplacement64 == 0) ||
                ops[(j + 1)..i].Any(op => op.Op0Kind == OpKind.Register && op.Op0Register.GetFullRegister() == input.GetFullRegister())) return false;
        }
        else
        {
            if (quotient != Register.EDX && !Copy(correction, quotient, Register.EDX)) return false;
            var info = new InstructionInfoFactory();
            var parents = body.Blocks.Where(b => b.Edges.Any(e => e.Target == block.Start)).ToArray();
            if (parents is not [{ Instructions: [.., var test, var branch] }] ||
                test.Code != Code.Test_rm32_r32 || test.Op0Register != input || test.Op1Register != input ||
                branch.Mnemonic != Mnemonic.Js || branch.NextIP != block.Start || branch.NearBranchTarget == block.Start ||
                block.Start == body.Entry) return false;
            foreach (var op in ops.AsSpan(0, j))
            {
                if (op.FlowControl != FlowControl.Next) return false;
                foreach (var use in info.GetInfo(op).GetUsedRegisters())
                    if (use.Register.GetFullRegister() == input.GetFullRegister() && use.Access != OpAccess.Read) return false;
            }
        }

        // The reciprocal rounds up by less than 1/divisor over the entire 32-bit input range.
        ulong scale = 1UL << (32 + shift);
        ulong scaled = (ulong)magic.Immediate32 * divisor;
        if (scaled <= scale || scaled - scale >= 1UL << shift) return false;
        int k = i + 1;
        var dividend = input;
        if (signed && k + 3 < ops.Length && ops[k] is { Code: Code.Mov_r64_rm64, Op1Register: Register.RAX } &&
            ops[k].Op0Register != input.GetFullRegister() && ops[k].Op0Register != product.Op0Register.GetFullRegister() &&
            ops[k + 2] is { Code: Code.Mov_r32_imm32, Op0Register: Register.EAX } && product.Op0Register != Register.EAX)
        {
            dividend = ops[k + 1].Op0Register;
            if (dividend is Register.ESP or Register.EAX || !Copy(ops[k + 1], dividend, input)) return false;
            k += 3;
        }
        else if (!signed && k < ops.Length && ops[k].Op0Register != input)
        {
            dividend = ops[k].Op0Register;
            if (dividend is Register.ESP or Register.EAX or Register.EDX || dividend == quotient ||
                (skippedCall && !TypedReturn.IsNonvolatile(dividend.GetFullRegister())) ||
                j < 2 || !Copy(ops[j - 2], dividend, input)) return false;
        }
        return dividend != product.Op0Register && k < ops.Length && ops[k].Code == Code.Sub_r32_rm32 &&
            ops[k].Op0Register == dividend && ops[k].Op1Register == product.Op0Register &&
            Discarded(body, block, k + 1, product.Op0Register.GetFullRegister());
    }

    static bool Discarded(MethodContract body, BasicBlock start, int offset, Register product)
    {
        var info = new InstructionInfoFactory();
        HashSet<ulong> visited = [];
        HashSet<ulong> safe = [];
        bool Check(BasicBlock block, int index)
        {
            if (safe.Contains(block.Start)) return true;
            if (!visited.Add(block.Start) || visited.Count > 8) return false;
            foreach (var op in block.Instructions.AsSpan(index))
            {
                if (op.FlowControl == FlowControl.Call)
                {
                    if (product != Register.RAX) return false;
                    safe.Add(block.Start);
                    return true;
                }
                bool overwritten = false;
                foreach (var use in info.GetInfo(op).GetUsedRegisters())
                {
                    if (use.Register.GetFullRegister() != product) continue;
                    if (use.Access != OpAccess.Write || use.Register.GetSize() < 4) return false;
                    overwritten = true;
                }
                if (overwritten)
                {
                    safe.Add(block.Start);
                    return true;
                }
            }
            return block.Edges.Length > 0 && block.Edges.All(e =>
                body.Blocks.FirstOrDefault(b => b.Start == e.Target) is { } child && Check(child, 0));
        }
        return Check(start, offset);
    }

    static bool Copy(Instruction op, Register destination, Register source) =>
        op.Code == Code.Mov_r32_rm32 && op.Op0Register == destination && op.Op1Register == source;
}

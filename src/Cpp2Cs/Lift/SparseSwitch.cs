using System.Numerics;
using Iced.Intel;

namespace Cpp2Cs;

static class SparseSwitch
{
    public static long[] Submasks(uint mask, long low)
    {
        uint free = ~mask;
        if (mask < 0xffff0000 || BitOperations.PopCount(free) is < 1 or > 4) return [];
        List<long> cases = [];
        for (uint subset = free; ; subset = (subset - 1) & free)
        {
            cases.Add(low + subset);
            if (subset == 0) break;
        }
        cases.Reverse();
        return cases.ToArray();
    }

    static long Low(Instruction i, Register index)
    {
        if (i.Op0Register != index) return 0;
        if (i.Mnemonic == Mnemonic.Dec) return 1;
        if (i.Mnemonic == Mnemonic.Lea && i.MemoryIndex == Register.None && i.MemoryBase != Register.None && !i.IsIPRelativeMemoryOperand) return -(int)i.MemoryDisplacement64;
        if (i.Op1Kind is not (OpKind.Immediate8to32 or OpKind.Immediate32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)) return 0;
        long delta = (int)i.GetImmediate(1);
        return i.Mnemonic switch { Mnemonic.Sub => delta, Mnemonic.Add => -delta, _ => 0 };
    }

    public static ValueSwitch[] Values(BasicBlock[] blocks)
    {
        List<ValueSwitch> values = [];
        foreach (var block in blocks)
        {
            var ops = block.Instructions;
            for (int n = 2; n < ops.Length; n++)
            {
                var set = ops[n]; var test = ops[n - 1]; var norm = ops[n - 2];
                if (set.Mnemonic is not (Mnemonic.Sete or Mnemonic.Setne) || set.Op0Kind != OpKind.Register || test.Mnemonic != Mnemonic.Test || test.Op0Kind != OpKind.Register || test.Op0Register.GetSize() != 4 || test.Op1Kind != OpKind.Immediate32) continue;
                long low = Low(norm, test.Op0Register);
                if (low <= 0) continue;
                var cases = Submasks((uint)test.GetImmediate(1), low);
                if (cases.Length == 0) continue;
                ulong site = set.IP;
                if (n + 3 < ops.Length && set.Mnemonic == Mnemonic.Sete && norm.Mnemonic == Mnemonic.Lea && norm.MemoryBase != norm.Op0Register.GetFullRegister() && set.Op0Register.GetFullRegister() != norm.MemoryBase)
                {
                    var cmp = ops[n + 1]; var exclude = ops[n + 2]; var combine = ops[n + 3];
                    if (cmp.Mnemonic == Mnemonic.Cmp && cmp.Op0Register.GetSize() == 4 && cmp.Op0Register.GetFullRegister() == norm.MemoryBase && cmp.Op1Kind is OpKind.Immediate8to32 or OpKind.Immediate32 && exclude.Mnemonic == Mnemonic.Setne && combine.Mnemonic == Mnemonic.And && combine.Op0Register == set.Op0Register && combine.Op1Register == exclude.Op0Register && exclude.Op0Register != set.Op0Register)
                    {
                        cases = cases.Where(c => c != (int)cmp.GetImmediate(1)).ToArray(); site = combine.IP;
                    }
                }
                values.Add(new(site, set.Op0Register, cases, set.Mnemonic == Mnemonic.Sete));
            }
        }
        return values.ToArray();
    }

    public static void Annotate(BasicBlock[] blocks)
    {
        var parents = blocks.SelectMany(b => b.Edges.Select(e => (e.Target, Block: b))).ToLookup(p => p.Target, p => p.Block);
        for (int n = 0; n < blocks.Length; n++)
        {
            var b = blocks[n];
            var ops = b.Instructions;
            if (ops.Length < 2 || b.Edges.Length != 2) continue;
            var test = ops[^2];
            var jump = ops[^1];
            int testIndex = ops.Length - 2;
            bool inverted = false;
            if (test.Mnemonic == Mnemonic.Test && test.Op0Register == test.Op1Register && test.Op0Register.GetSize() == 1 && testIndex >= 3 && ops[testIndex - 1].Mnemonic is Mnemonic.Sete or Mnemonic.Setne && ops[testIndex - 1].Op0Register == test.Op0Register)
            {
                inverted = ops[testIndex - 1].Mnemonic == Mnemonic.Sete;
                testIndex -= 2;
                test = ops[testIndex];
            }
            SwitchRange? range = null;
            long[] cases;
            bool taken;
            if (testIndex >= 1 && test.Mnemonic == Mnemonic.Test && test.Op0Kind == OpKind.Register && test.Op0Register.GetSize() == 4 && test.Op1Kind == OpKind.Immediate32 && jump.Mnemonic is Mnemonic.Je or Mnemonic.Jne)
            {
                long low = Low(ops[testIndex - 1], test.Op0Register);
                if (low <= 0) continue;
                cases = Submasks((uint)test.GetImmediate(1), low);
                taken = (jump.Mnemonic == Mnemonic.Je) != inverted;
            }
            else if (test.Mnemonic == Mnemonic.Bt && test.Op0Kind == OpKind.Register && test.Op1Kind == OpKind.Register && test.Op0Register.GetSize() == 8 && jump.Mnemonic is Mnemonic.Jb or Mnemonic.Jae && parents[b.Start].ToArray() is [var parent] && parent.Instructions.Length >= 2 && parent.Instructions[^1].Mnemonic == Mnemonic.Ja && parent.Instructions[^1].NextIP == b.Start)
            {
                var cmp = parent.Instructions[^2];
                if (cmp.Mnemonic != Mnemonic.Cmp || cmp.Op0Register.GetFullRegister() != test.Op1Register || cmp.Op1Kind is not (OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32 or OpKind.Immediate32to64)) continue;
                ulong bound = cmp.GetImmediate(1);
                if (bound is < 1 or > 63 || ops.Length is not (2 or 3) || test.Op0Register == test.Op1Register) continue;
                var prefix = parent.Instructions[..^2];
                var maskLoad = ops.Length == 3 ? ops[0] : prefix.LastOrDefault(i => i.Op0Register == test.Op0Register);
                if (maskLoad.Mnemonic != Mnemonic.Mov || maskLoad.Op0Register != test.Op0Register || maskLoad.Op1Kind != OpKind.Immediate64) continue;
                var info = new InstructionInfoFactory();
                if (ops.Length == 2 && prefix.SkipWhile(i => i.IP != maskLoad.IP).Skip(1).Any(i => i.FlowControl != FlowControl.Next || info.GetInfo(i).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == test.Op0Register && r.Access is not (OpAccess.Read or OpAccess.CondRead)))) continue;
                ulong mask = maskLoad.Immediate64;
                var beforeBound = prefix.LastOrDefault(i => i.IP != maskLoad.IP);
                long low = Low(beforeBound, cmp.Op0Register);
                range = new(low, (int)bound, parent.Instructions[^1].NearBranchTarget);
                cases = Enumerable.Range(0, (int)bound + 1).Where(bit => ((mask >> bit) & 1) != 0).Select(bit => low + bit).ToArray();
                taken = jump.Mnemonic == Mnemonic.Jb;
            }
            else continue;
            if (cases.Length == 0) continue;
            blocks[n] = b with { Range = range, Edges = [b.Edges[taken ? 0 : 1] with { Kind = "case", Cases = cases }, b.Edges[taken ? 1 : 0] with { Kind = "default" }] };
        }
    }
}

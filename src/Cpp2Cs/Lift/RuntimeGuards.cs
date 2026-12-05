using Iced.Intel;

namespace Cpp2Cs;

record GuardProjection(ulong Test, ulong UserPath, string Reason);

static class RuntimeGuards
{
    public static BasicBlock[] Project(BasicBlock[] blocks, GuardProjection[] guards, ulong entry)
    {
        if (guards.Length == 0) return blocks;
        var byStart = blocks.ToDictionary(b => b.Start);
        foreach (var g in guards)
        {
            var block = byStart[g.Test];
            byStart[g.Test] = block with { Instructions = block.Instructions[..^2], Edges = [new("next", g.UserPath, [])] };
        }
        HashSet<ulong> reached = [];
        Stack<ulong> work = new(); work.Push(entry);
        while (work.TryPop(out ulong start))
            if (byStart.TryGetValue(start, out var b) && reached.Add(start))
                foreach (var e in b.Edges) work.Push(e.Target);
        return blocks.Where(b => reached.Contains(b.Start)).Select(b => byStart[b.Start]).ToArray();
    }

    public static GuardProjection[] Find(BasicBlock[] blocks, bool handler, Func<ulong, bool> unregistered, Func<ulong, Usage?> usage, Func<Instruction, bool> testedReceiver, ulong? classInit = null, ulong? nullThrow = null)
    {
        if (handler) return [];
        var byStart = blocks.ToDictionary(b => b.Start);
        var incoming = blocks.SelectMany(b => b.Edges).ToLookup(e => e.Target);
        List<GuardProjection> guards = [];
        static bool CompareZero(Instruction i) => i.Mnemonic == Mnemonic.Cmp && i.Op0Kind == OpKind.Memory && i.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 && i.GetImmediate(1) == 0 && i.SegmentPrefix == Register.None;
        bool Helper(Instruction i) => i.FlowControl == FlowControl.Call && unregistered(i.NearBranchTarget);
        bool Arm(ulong start, out BasicBlock block) => byStart.TryGetValue(start, out block!) && incoming[start].Count() == 1;
        foreach (var b in blocks)
        {
            var ops = b.Instructions;
            if (ops.Length < 2 || b.Edges.Length != 2) continue;
            var test = ops[^2]; var jump = ops[^1];
            var klass = test.MemoryBase;
            if (jump.Mnemonic == Mnemonic.Je && test.Mnemonic == Mnemonic.Test && test.Op0Kind == OpKind.Memory
                && klass.GetSize() == 8 && test.MemoryIndex == Register.None && test.MemoryDisplacement64 == 307
                && test.SegmentPrefix == Register.None && test.Op1Kind == OpKind.Immediate8 && test.Immediate8 == 2
                && ops.Length >= 3 && ops[^3].Code == Code.Mov_r64_rm64 && ops[^3].Op0Register == klass
                && ops[^3].IsIPRelativeMemoryOperand && usage(ops[^3].IPRelativeMemoryAddress) is { Kind: 1 }
                && Arm(jump.NextIP, out var started) && started.Instructions is [var cmp, var skip]
                && CompareZero(cmp) && cmp.MemoryBase == klass && cmp.MemoryIndex == Register.None && cmp.MemoryDisplacement64 == 224
                && skip.Mnemonic == Mnemonic.Jne && skip.NearBranchTarget == jump.NearBranchTarget
                && Arm(skip.NextIP, out var invoke) && invoke.Edges is [var join] && join.Target == skip.NearBranchTarget)
            {
                var work = invoke.Instructions.Where(i => i.FlowControl != FlowControl.UnconditionalBranch).ToArray();
                if (work.Length > 0 && Helper(work[^1]) && work[^1].NearBranchTarget == classInit && (work.Length == 1 && klass == Register.RCX
                    || work is [var move, _] && move.Mnemonic == Mnemonic.Mov && move.Op0Register == Register.RCX && move.Op1Register == klass))
                    guards.Add(new(b.Start, join.Target, "runtime class init"));
            }
            if (testedReceiver(test) && test.Mnemonic == Mnemonic.Test && test.Op0Kind == OpKind.Register && test.Op0Register == test.Op1Register && test.Op0Register.GetSize() == 8 && jump.Mnemonic is Mnemonic.Je or Mnemonic.Jne)
            {
                ulong cold = jump.Mnemonic == Mnemonic.Je ? jump.NearBranchTarget : jump.NextIP;
                ulong live = jump.Mnemonic == Mnemonic.Je ? jump.NextIP : jump.NearBranchTarget;
                if (byStart.TryGetValue(cold, out var fault) && fault.Instructions is [var raise, var trap] && Helper(raise) && raise.NearBranchTarget == nullThrow && trap.Mnemonic is Mnemonic.Ud2 or Mnemonic.Int3 && byStart.TryGetValue(live, out var user) && user.Instructions[0].Mnemonic == Mnemonic.Mov && user.Instructions[0].SegmentPrefix == Register.None && user.Instructions[0].Op1Kind == OpKind.Memory && user.Instructions[0].MemoryBase == test.Op0Register && user.Instructions[0].MemoryIndex == Register.None && user.Instructions[0].MemoryDisplacement64 < 4096) guards.Add(new(b.Start, live, "cold null fault"));
            }
        }
        return guards.ToArray();
    }
}

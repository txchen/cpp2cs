using Iced.Intel;

namespace Cpp2Cs;

sealed class InitializationPath
{
    internal HashSet<ulong> Cold { get; } = [];
    internal HashSet<ulong> FlagChecks { get; } = [];
    internal Dictionary<ulong, ulong> Next { get; } = [];
    internal Dictionary<ulong, ulong?> ClassChecks { get; } = [];
}

sealed partial class Slice
{
    readonly Lazy<ulong?> methodInit = new(() => RuntimeExports.Entry(image, "il2cpp_codegen_initialize_method"));
    readonly Lazy<ulong?> codegenClassInit = new(() => RuntimeExports.Entry(image, "il2cpp_codegen_runtime_class_init"));

    internal InitializationPath InitializedMetadata(PhysicalMethod method, Leaf leaf)
    {
        var blocks = ControlFlow.Split(method, method.Instructions[0].IP, entries);
        var starts = blocks.ToDictionary(b => b.Start);
        var incoming = blocks.SelectMany(b => b.Edges.Select(e => (e.Target, Block: b))).ToLookup(p => p.Target, p => p.Block);
        InitializationPath path = new();
        foreach (var block in blocks)
        {
            var ops = block.Instructions;
            var branch = ops[^1];
            if (branch.Mnemonic is not (Mnemonic.Jne or Mnemonic.Je) || block.Edges.Length != 2) continue;
            int i = ops.Length - 2;
            while (i >= 0 && ops[i].FlowControl == FlowControl.Next && ops[i].RflagsModified == 0 && ops[i].RflagsRead == 0) i--;
            if (i < 0 || ops[i].SegmentPrefix != Register.None) continue;
            var check = ops[i];
            bool compareOne = check is { Code: Code.Cmp_rm8_imm8, Immediate8: 1 };
            bool jumpOnReady = branch.Mnemonic == (compareOne ? Mnemonic.Je : Mnemonic.Jne);
            ulong join = jumpOnReady ? branch.NearBranchTarget : branch.NextIP;
            ulong start = jumpOnReady ? branch.NextIP : branch.NearBranchTarget;
            if (!starts.ContainsKey(join) || !starts.TryGetValue(start, out var cold) || start == blocks[0].Start ||
                incoming[start].Count() != 1 || cold.Edges is not [var edge] || edge.Target != join || edge.Kind == "tail call") continue;
            var work = cold.Instructions;
            if (work[^1].FlowControl == FlowControl.UnconditionalBranch) work = work[..^1];
            if (work.Length == 0 || work.Any(i => i.SegmentPrefix != Register.None || i.HasLockPrefix)) continue;
            if (check is { Code: Code.Cmp_rm8_imm8, IsIPRelativeMemoryOperand: true, Immediate8: 0 or 1 })
            {
                ulong flag = check.IPRelativeMemoryAddress;
                if (!image.IsWritableFlag(flag) || !MetadataCalls(work, flag)) continue;
                leaf.Initialized.Add(flag);
                path.FlagChecks.Add(check.IP);
            }
            else
            {
                if (i != ops.Length - 2 || check is not { Mnemonic: Mnemonic.Cmp, Op0Kind: OpKind.Memory,
                    MemoryIndex: Register.None, MemoryDisplacement64: 224 or 228, Op1Kind: OpKind.Immediate8to32 or OpKind.Immediate32 } ||
                    check.GetImmediate(1) != 0 || !check.MemoryBase.IsGPR64() || !ClassCall(work, check.MemoryBase, out var reload)) continue;
                path.ClassChecks.Add(check.IP, reload);
                if (i == 0 && incoming[block.Start].ToArray() is [var prior] &&
                    prior.Instructions is [.., { Code: Code.Test_rm8_imm8, MemoryDisplacement64: 307, Immediate8: 2,
                        MemoryIndex: Register.None, SegmentPrefix: Register.None } test, { Mnemonic: Mnemonic.Je } skip] &&
                    skip.NearBranchTarget == join && skip.NextIP == block.Start && test.MemoryBase == check.MemoryBase)
                {
                    path.ClassChecks.Add(test.IP, reload);
                    path.Next.Add(skip.IP, block.Start);
                }
            }
            path.Next.Add(branch.IP, join);
            leaf.Trap(cold.Start);
            foreach (var op in cold.Instructions) path.Cold.Add(op.IP);
        }
        return path;
    }

    bool MetadataCalls(Instruction[] work, ulong flag)
    {
        if (work.Length < 3 || work[^1] is not { Code: Code.Mov_rm8_imm8, IsIPRelativeMemoryOperand: true, Immediate8: 1 } set ||
            set.IPRelativeMemoryAddress != flag || work[1].Code != Code.Call_rel32_64) return false;
        ulong helper = work[1].NearBranchTarget;
        if (entries.Contains(helper)) return false;
        bool indexed = work[0].Code == Code.Mov_r32_imm32;
        if (!MatchesHelperExport(helper, metadataInit.Value) && !(indexed ? MatchesHelperExport(helper, methodInit.Value)
            : IsMetadataSlotResolver(helper, project: true))) return false;
        int end = work.Length - 1;
        if (!indexed && work[^2] is { Code: Code.Mov_r64_rm64, IsIPRelativeMemoryOperand: true } reload &&
            work.Any(i => i.Code == Code.Lea_r64_m && i.IPRelativeMemoryAddress == reload.IPRelativeMemoryAddress)) end--;
        if (end % 2 != 0) return false;
        for (int n = 0; n < end; n += 2)
        {
            var arg = work[n];
            if (work[n + 1].Code != Code.Call_rel32_64 || work[n + 1].NearBranchTarget != helper) return false;
            if (indexed)
            {
                if (arg is not { Code: Code.Mov_r32_imm32, Op0Register: Register.ECX }) return false;
            }
            else if (arg is not { Code: Code.Lea_r64_m, Op0Register: Register.RCX, IsIPRelativeMemoryOperand: true } ||
                !image.IsWritableRange(arg.IPRelativeMemoryAddress, 8) || unchecked(flag - arg.IPRelativeMemoryAddress) < 8 ||
                types.Slot(arg.IPRelativeMemoryAddress) == null) return false;
        }
        return true;
    }

    bool ClassCall(Instruction[] work, Register klass, out ulong? reload)
    {
        reload = null;
        if (work[^1] is { Code: Code.Mov_r64_rm64, IsIPRelativeMemoryOperand: true } load && load.Op0Register == klass)
        {
            reload = load.IPRelativeMemoryAddress;
            work = work[..^1];
        }
        if (work.Length == 1 && klass != Register.RCX) return false;
        if (work.Length != 1 && (work is not [{ Mnemonic: Mnemonic.Mov, Op0Register: Register.RCX } move, _] ||
            move.Op1Register != klass)) return false;
        ulong target = work[^1].NearBranchTarget;
        return work[^1].Code == Code.Call_rel32_64 && !entries.Contains(target) &&
            (MatchesHelperExport(target, classInit.Value) || MatchesHelperExport(target, codegenClassInit.Value));
    }
}

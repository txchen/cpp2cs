using Iced.Intel;
using NativeFlow = Iced.Intel.FlowControl;
using OpAccess = Iced.Intel.OpAccess;

namespace Cpp2Cs;

record StateDispatch(long[] OrderedStates, Dictionary<long, ulong> Entries, HashSet<ulong> HeaderBlocks)
{
    readonly record struct NativeFlags(long Delta, long Imm);

    internal static StateDispatch? Build(Dictionary<long, ulong> cases, HashSet<ulong> defaults, HashSet<ulong> headerBlocks, bool isAsync)
    {
        long initial = isAsync ? -1 : 0;
        long minCont = isAsync ? 0 : 1;

        Dictionary<long, ulong> entries = [];
        foreach (var (state, target) in cases)
            if (state == initial || state >= minCont)
                entries[state] = target;

        if (isAsync && !entries.ContainsKey(-1))
        {
            var candidates = defaults.Where(t => !headerBlocks.Contains(t)).Distinct().ToArray();
            if (candidates.Length != 1)
                return null;
            entries[-1] = candidates[0];
        }

        if (!entries.ContainsKey(initial))
            return null;

        long[] ordered = [initial, .. entries.Keys.Where(s => s >= minCont).Order()];
        if (ordered.Length < 2)
            return null;

        foreach (ulong target in entries.Values)
            headerBlocks.Remove(target);

        return new(ordered, entries, headerBlocks);
    }

    public static StateDispatch? TryExtractCil(MethodContract contract, CilBody decoded, bool isAsync) =>
        CilStateDispatch.TryExtract(contract, decoded, isAsync);

    static bool IsVolatileReg(Register r) =>
        r is Register.RAX or Register.RCX or Register.RDX or Register.RSI or Register.RDI or Register.R8 or Register.R9 or Register.R10 or Register.R11;

    public static StateDispatch? TryExtractNative(MethodContract contract, bool isAsync)
    {
        var byStart = contract.Blocks.ToDictionary(b => b.Start);
        var stateReadSites = contract.Fields
            .Where(f => f.Field == "<>1__state" && f.Receiver == "this" && f.Access == OpAccess.Read)
            .Select(f => f.Site)
            .ToHashSet();
        if (stateReadSites.Count == 0)
            return null;

        var switchesBySite = contract.Switches.ToDictionary(s => s.Site);
        var callsBySite = contract.Calls.ToLookup(c => c.Site);
        var userWritesBySite = contract.Fields
            .Where(f => f.IsWrite && f.Receiver == "this.<>4__this" && f.Field.Length != 0 && !f.Field.StartsWith('<'))
            .Select(f => f.Site)
            .ToHashSet();

        BasicBlock? readBlock = null;
        HashSet<ulong> prologueBlocks = [];
        Queue<ulong> findQueue = new([contract.Blocks[0].Start]);
        HashSet<ulong> findVisited = [contract.Blocks[0].Start];
        while (findQueue.TryDequeue(out ulong cur))
        {
            var blk = byStart[cur];
            if (blk.Instructions.Any(i => stateReadSites.Contains(i.IP))) { readBlock = blk; break; }
            if (blk.Instructions.Any(i => userWritesBySite.Contains(i.IP) || callsBySite[i.IP].Any(c => !c.IsRuntimeHelper)))
                continue;
            prologueBlocks.Add(cur);
            if (prologueBlocks.Count > 12) break;
            foreach (var edge in blk.Edges)
                if (byStart.ContainsKey(edge.Target) && findVisited.Add(edge.Target))
                    findQueue.Enqueue(edge.Target);
        }
        if (readBlock == null)
            return null;

        Dictionary<long, ulong> cases = [];
        HashSet<ulong> defaults = [];
        HashSet<ulong> headerBlocks = [.. prologueBlocks];
        HashSet<ulong> visited = [];
        var queue = new Queue<(ulong Block, Dictionary<Register, long> Regs, (Register Base, ulong Disp)? Mem, NativeFlags? Flags)>();
        queue.Enqueue((readBlock.Start, [], null, null));

        while (queue.TryDequeue(out var state))
        {
            if (headerBlocks.Count > 32 || !visited.Add(state.Block) || !byStart.TryGetValue(state.Block, out var blk))
                continue;
            if (blk.Start != readBlock.Start && blk.Instructions.Any(i =>
                userWritesBySite.Contains(i.IP) || callsBySite[i.IP].Any(c => !c.IsRuntimeHelper)))
            {
                defaults.Add(blk.Start);
                continue;
            }

            var regs = new Dictionary<Register, long>(state.Regs);
            var mem = state.Mem;
            NativeFlags? flags = state.Flags;
            bool dispatched = false;
            bool switchIndexUsedTrackedReg = false;

            void SetReg(Register dst, long val)
            {
                regs[dst] = val;
                if (mem is { } m && m.Base == dst) mem = null;
            }

            void InvalidateReg(Register dst)
            {
                regs.Remove(dst);
                if (mem is { } m && m.Base == dst) mem = null;
            }

            for (int idx = 0; idx < blk.Instructions.Length; idx++)
            {
                var ins = blk.Instructions[idx];
                bool isLast = idx == blk.Instructions.Length - 1;

                if ((ins.MemoryIndex != Register.None && ins.MemoryIndexScale > 1 && regs.ContainsKey(ins.MemoryIndex.GetFullRegister())) ||
                    (ins.Mnemonic == Mnemonic.Bt && ins.Op1Kind == OpKind.Register && regs.ContainsKey(ins.Op1Register.GetFullRegister())) ||
                    (ins.Mnemonic == Mnemonic.Test && ins.Op0Kind == OpKind.Register && ins.Op0Register.GetSize() >= 4 && regs.ContainsKey(ins.Op0Register.GetFullRegister())))
                {
                    switchIndexUsedTrackedReg = true;
                }

                if (switchesBySite.TryGetValue(ins.IP, out var sw) && switchIndexUsedTrackedReg)
                {
                    headerBlocks.Add(blk.Start);
                    foreach (var arm in sw.Arms)
                        if (arm.Kind == "case")
                            foreach (long c in arm.Cases)
                                cases.TryAdd(c, arm.Target);
                    defaults.Add(sw.Default);
                    dispatched = true;
                    break;
                }

                if (ins.FlowControl is NativeFlow.Call or NativeFlow.IndirectCall)
                {
                    foreach (var vr in regs.Keys.Where(IsVolatileReg).ToArray())
                        regs.Remove(vr);
                    if (mem is { } cm && IsVolatileReg(cm.Base))
                        mem = null;
                    flags = null;
                    continue;
                }

                if (stateReadSites.Contains(ins.IP))
                {
                    if ((ins.Op1Kind == OpKind.Memory || ins.Op0Kind == OpKind.Memory) && ins.MemoryIndex == Register.None && ins.MemoryBase != Register.None)
                        mem = (ins.MemoryBase.GetFullRegister(), ins.MemoryDisplacement64);
                    if (ins.Mnemonic is Mnemonic.Mov or Mnemonic.Movsx or Mnemonic.Movsxd or Mnemonic.Movzx && ins.Op0Kind == OpKind.Register)
                    { SetReg(ins.Op0Register.GetFullRegister(), 0); continue; }
                    if (ins.Mnemonic == Mnemonic.Cmp && ins.Op0Kind == OpKind.Memory && TryReadSignedImm(ins, 1, out long imm))
                    { flags = new(0, imm); continue; }
                }

                if (ins.Mnemonic is Mnemonic.Mov or Mnemonic.Movsx or Mnemonic.Movsxd or Mnemonic.Movzx && ins.Op0Kind == OpKind.Register)
                {
                    var dst = ins.Op0Register.GetFullRegister();
                    if (ins.Op0Register.GetSize() >= 4 && ins.Op1Kind == OpKind.Register && regs.TryGetValue(ins.Op1Register.GetFullRegister(), out long d))
                        SetReg(dst, d);
                    else if (ins.Op0Register.GetSize() >= 4 && ins.Op1Kind == OpKind.Memory && mem is { } m && ins.MemoryIndex == Register.None && ins.MemoryBase.GetFullRegister() == m.Base && ins.MemoryDisplacement64 == m.Disp)
                        SetReg(dst, 0);
                    else InvalidateReg(dst);
                    continue;
                }

                if (ins.Mnemonic == Mnemonic.Lea && ins.Op0Kind == OpKind.Register && ins.MemoryIndex == Register.None && ins.MemoryBase != Register.None)
                {
                    var dst = ins.Op0Register.GetFullRegister();
                    if (ins.Op0Register.GetSize() >= 4 && regs.TryGetValue(ins.MemoryBase.GetFullRegister(), out long d))
                        SetReg(dst, d + unchecked((int)ins.MemoryDisplacement64));
                    else InvalidateReg(dst);
                    continue;
                }

                if (ins.Op0Kind == OpKind.Register && (
                    (ins.Mnemonic is Mnemonic.Sub or Mnemonic.Add && TryReadSignedImm(ins, 1, out long _)) ||
                    ins.Mnemonic is Mnemonic.Dec or Mnemonic.Inc))
                {
                    var dst = ins.Op0Register.GetFullRegister();
                    if (ins.Op0Register.GetSize() >= 4 && regs.TryGetValue(dst, out long d))
                    {
                        long delta = ins.Mnemonic switch
                        {
                            Mnemonic.Dec => -1,
                            Mnemonic.Inc => 1,
                            Mnemonic.Sub => -(TryReadSignedImm(ins, 1, out long s) ? s : 0),
                            _ => TryReadSignedImm(ins, 1, out long a) ? a : 0
                        };
                        SetReg(dst, d + delta);
                        flags = new(d + delta, 0);
                    }
                    else { InvalidateReg(dst); flags = null; }
                    continue;
                }

                if (ins.Mnemonic == Mnemonic.Test && ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register && ins.Op0Register == ins.Op1Register)
                {
                    flags = ins.Op0Register.GetSize() >= 4 && regs.TryGetValue(ins.Op0Register.GetFullRegister(), out long d) ? new(d, 0) : null;
                    continue;
                }

                if (ins.Mnemonic == Mnemonic.Cmp && TryReadSignedImm(ins, 1, out long cmpImm))
                {
                    if (ins.Op0Kind == OpKind.Register && ins.Op0Register.GetSize() >= 4 && regs.TryGetValue(ins.Op0Register.GetFullRegister(), out long d))
                        flags = new(d, cmpImm);
                    else if (ins.Op0Kind == OpKind.Memory && mem is { } m && ins.MemoryIndex == Register.None && ins.MemoryBase.GetFullRegister() == m.Base && ins.MemoryDisplacement64 == m.Disp)
                        flags = new(0, cmpImm);
                    else flags = null;
                    continue;
                }

                if (isLast && ins.FlowControl == NativeFlow.ConditionalBranch && flags is { } f)
                {
                    headerBlocks.Add(blk.Start);
                    ulong taken = blk.Edges.FirstOrDefault(e => e.Kind == "taken")?.Target ?? ins.NearBranchTarget;
                    ulong fall = blk.Edges.FirstOrDefault(e => e.Kind == "otherwise")?.Target ?? ins.NextIP;
                    long matchedState = f.Imm - f.Delta;
                    switch (ins.Mnemonic)
                    {
                        case Mnemonic.Je:
                            cases.TryAdd(matchedState, taken);
                            queue.Enqueue((fall, regs, mem, null));
                            dispatched = true;
                            break;
                        case Mnemonic.Jne:
                            cases.TryAdd(matchedState, fall);
                            queue.Enqueue((taken, regs, mem, null));
                            dispatched = true;
                            break;
                        case Mnemonic.Ja or Mnemonic.Jae:
                            defaults.Add(taken);
                            queue.Enqueue((fall, regs, mem, flags));
                            dispatched = true;
                            break;
                        case Mnemonic.Jg or Mnemonic.Jge or Mnemonic.Jl or Mnemonic.Jle:
                            queue.Enqueue((taken, regs, mem, null));
                            queue.Enqueue((fall, regs, mem, flags));
                            dispatched = true;
                            break;
                    }
                    break;
                }

                if (isLast && ins.FlowControl == NativeFlow.UnconditionalBranch && blk.Instructions.Length == 1 && (regs.Count != 0 || mem != null))
                {
                    headerBlocks.Add(blk.Start);
                    queue.Enqueue((ins.NearBranchTarget, regs, mem, flags));
                    dispatched = true;
                    break;
                }

                if (ins.Op0Kind == OpKind.Memory && ins.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Lea or Mnemonic.Push))
                    mem = null;
                if (ins.Op0Kind == OpKind.Register && ins.Mnemonic is not (Mnemonic.Push or Mnemonic.Cmp or Mnemonic.Test))
                    InvalidateReg(ins.Op0Register.GetFullRegister());
                if (ins.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movsx or Mnemonic.Movsxd or Mnemonic.Movzx or Mnemonic.Lea or Mnemonic.Push or Mnemonic.Pop or Mnemonic.Nop))
                    flags = null;
            }

            if (!dispatched)
            {
                if (blk.Start == readBlock.Start && blk.Edges is [{ Kind: "next" } nextEdge] && (regs.Count != 0 || mem != null))
                {
                    headerBlocks.Add(blk.Start);
                    queue.Enqueue((nextEdge.Target, regs, mem, flags));
                }
                else if (blk.Start != readBlock.Start)
                {
                    defaults.Add(blk.Start);
                }
            }
        }

        return Build(cases, defaults, headerBlocks, isAsync);
    }

    static bool TryReadSignedImm(Instruction ins, int operand, out long value)
    {
        switch (ins.GetOpKind(operand))
        {
            case OpKind.Immediate8: value = unchecked((sbyte)ins.GetImmediate(operand)); return true;
            case OpKind.Immediate8to16 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32 or OpKind.Immediate32to64:
                value = unchecked((int)ins.GetImmediate(operand)); return true;
            default: value = 0; return false;
        }
    }
}

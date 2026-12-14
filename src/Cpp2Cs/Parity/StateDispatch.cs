using Iced.Intel;
using NativeFlow = Iced.Intel.FlowControl;
using OpAccess = Iced.Intel.OpAccess;

namespace Cpp2Cs;

record StateDispatch(long[] OrderedStates, Dictionary<long, ulong> Entries, HashSet<ulong> HeaderBlocks)
{
    enum FlagsOp { Cmp, Sub, Add, Dec, Inc, Test }
    readonly record struct TrackedReg(long Delta, bool ZeroExtended32);
    readonly record struct NativeFlags(FlagsOp Op, int Width, long PreDelta, bool PreZeroExtended32, long Imm)
    {
        public long ZeroState => Op switch
        {
            FlagsOp.Cmp or FlagsOp.Sub => Imm - PreDelta,
            FlagsOp.Add => -Imm - PreDelta,
            FlagsOp.Dec => 1 - PreDelta,
            FlagsOp.Inc => -1 - PreDelta,
            FlagsOp.Test => -PreDelta,
            _ => 0
        };
    }
    readonly record struct StackSpill(int Width, long Delta, bool ZeroExtended32);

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

    static void InvalidateSpillOverlap(Dictionary<long, StackSpill> spills, long writeOff, int writeWidth)
    {
        if (spills.Count == 0) return;
        int w = Math.Max(1, writeWidth);
        long writeEnd = writeOff + w;
        foreach (var key in spills.Keys.ToArray())
        {
            var sp = spills[key];
            if (writeOff < key + sp.Width && key < writeEnd)
                spills.Remove(key);
        }
    }

    static void ShiftSpills(Dictionary<long, StackSpill> spills, long rspDelta)
    {
        if (spills.Count == 0 || rspDelta == 0) return;
        var shifted = new Dictionary<long, StackSpill>(spills.Count);
        foreach (var (off, sp) in spills)
            shifted[off - rspDelta] = sp;
        spills.Clear();
        foreach (var (off, sp) in shifted)
            spills[off] = sp;
    }

    static bool TryStepStateInsn(
        Instruction ins,
        HashSet<ulong> stateReadSites,
        Dictionary<Register, TrackedReg> regs,
        ref (Register Base, ulong Disp)? mem,
        Dictionary<long, StackSpill> spills,
        ref NativeFlags? flags,
        ref bool localNormalizedInBlock)
    {
        static void InvalidateReg(Dictionary<Register, TrackedReg> r, ref (Register Base, ulong Disp)? m, Dictionary<long, StackSpill> s, Register dst)
        {
            r.Remove(dst);
            if (m is { } cur && cur.Base == dst) m = null;
            if (dst == Register.RSP) s.Clear();
        }

        static void SetReg(Dictionary<Register, TrackedReg> r, ref (Register Base, ulong Disp)? m, Dictionary<long, StackSpill> s, Register dst, long val, bool zeroExtended32)
        {
            if (dst == Register.RSP) { InvalidateReg(r, ref m, s, dst); return; }
            r[dst] = new(val, zeroExtended32);
            if (m is { } cur && cur.Base == dst) m = null;
        }

        if (ins.FlowControl is NativeFlow.Call or NativeFlow.IndirectCall)
        {
            foreach (var vr in regs.Keys.Where(IsVolatileReg).ToArray())
                regs.Remove(vr);
            if (mem is { } cm && IsVolatileReg(cm.Base))
                mem = null;
            flags = null;
            return true;
        }

        if (ins.Mnemonic == Mnemonic.Push)
        {
            ShiftSpills(spills, -8);
            if (mem is { Base: Register.RSP } rm) mem = (Register.RSP, unchecked(rm.Disp + 8));
            return true;
        }

        if (ins.Mnemonic == Mnemonic.Pop)
        {
            InvalidateSpillOverlap(spills, 0, 8);
            ShiftSpills(spills, 8);
            if (mem is { Base: Register.RSP }) mem = null;
            if (ins.Op0Kind == OpKind.Register)
                InvalidateReg(regs, ref mem, spills, ins.Op0Register.GetFullRegister());
            return true;
        }

        if (ins.Mnemonic == Mnemonic.Leave)
        {
            InvalidateReg(regs, ref mem, spills, Register.RSP);
            InvalidateReg(regs, ref mem, spills, Register.RBP);
            return true;
        }

        if (ins.Op0Kind == OpKind.Register && ins.Op0Register == Register.RSP &&
            ins.Mnemonic is Mnemonic.Sub or Mnemonic.Add && TryReadSignedImm(ins, 1, out long rspImm))
        {
            long delta = ins.Mnemonic == Mnemonic.Sub ? -rspImm : rspImm;
            ShiftSpills(spills, delta);
            if (mem is { Base: Register.RSP }) mem = null;
            flags = null;
            return true;
        }

        if (stateReadSites.Contains(ins.IP))
        {
            if ((ins.Op1Kind == OpKind.Memory || ins.Op0Kind == OpKind.Memory) && ins.MemoryIndex == Register.None && ins.MemoryBase != Register.None)
                mem = (ins.MemoryBase.GetFullRegister(), ins.MemoryDisplacement64);
            if (ins.Mnemonic is Mnemonic.Mov or Mnemonic.Movsx or Mnemonic.Movsxd or Mnemonic.Movzx && ins.Op0Kind == OpKind.Register)
            {
                bool zext32 = ins.Op0Register.GetSize() == 4 || ins.Mnemonic == Mnemonic.Movzx;
                SetReg(regs, ref mem, spills, ins.Op0Register.GetFullRegister(), 0, zext32);
                return true;
            }
            if (ins.Mnemonic == Mnemonic.Cmp && ins.Op0Kind == OpKind.Memory && TryReadSignedImm(ins, 1, out long imm))
            {
                int cmpWidth = ins.MemorySize.GetSize();
                flags = cmpWidth is 4 or 8 ? new(FlagsOp.Cmp, cmpWidth, 0, false, imm) : null;
                return true;
            }
        }

        if (ins.Mnemonic == Mnemonic.Mov && ins.Op0Kind == OpKind.Memory && ins.MemoryIndex == Register.None &&
            ins.MemoryBase == Register.RSP)
        {
            long off = unchecked((long)ins.MemoryDisplacement64);
            int width = Math.Max(1, ins.MemorySize.GetSize());
            InvalidateSpillOverlap(spills, off, width);
            if (mem is { Base: Register.RSP }) mem = null;
            if (width >= 4 && ins.Op1Kind == OpKind.Register && ins.Op1Register.GetSize() == width &&
                regs.TryGetValue(ins.Op1Register.GetFullRegister(), out var spilled))
                spills[off] = new(width, spilled.Delta, width == 4 || spilled.ZeroExtended32);
            return true;
        }

        if (ins.Mnemonic is Mnemonic.Mov or Mnemonic.Movsx or Mnemonic.Movsxd or Mnemonic.Movzx && ins.Op0Kind == OpKind.Register)
        {
            var dst = ins.Op0Register.GetFullRegister();
            int dstSize = ins.Op0Register.GetSize();
            if (dst == Register.RSP)
                InvalidateReg(regs, ref mem, spills, dst);
            else if (dstSize >= 4 && ins.Op1Kind == OpKind.Register && regs.TryGetValue(ins.Op1Register.GetFullRegister(), out var srcVal))
            {
                bool zext32 = dstSize == 4 || ins.Mnemonic == Mnemonic.Movzx || (ins.Mnemonic == Mnemonic.Mov && srcVal.ZeroExtended32);
                SetReg(regs, ref mem, spills, dst, srcVal.Delta, zext32);
            }
            else if (dstSize >= 4 && ins.Op1Kind == OpKind.Memory && mem is { } m && ins.MemoryIndex == Register.None && ins.MemoryBase.GetFullRegister() == m.Base && ins.MemoryDisplacement64 == m.Disp)
                SetReg(regs, ref mem, spills, dst, 0, dstSize == 4 || ins.Mnemonic == Mnemonic.Movzx);
            else if (dstSize >= 4 && ins.Op1Kind == OpKind.Memory && ins.MemoryIndex == Register.None && ins.MemoryBase == Register.RSP &&
                spills.TryGetValue(unchecked((long)ins.MemoryDisplacement64), out var sp) && sp.Width == ins.MemorySize.GetSize())
                SetReg(regs, ref mem, spills, dst, sp.Delta, dstSize == 4 || ins.Mnemonic == Mnemonic.Movzx || (ins.Mnemonic == Mnemonic.Mov && sp.ZeroExtended32));
            else InvalidateReg(regs, ref mem, spills, dst);
            return true;
        }

        if (ins.Mnemonic == Mnemonic.Lea && ins.Op0Kind == OpKind.Register && ins.MemoryIndex == Register.None && ins.MemoryBase != Register.None)
        {
            var dst = ins.Op0Register.GetFullRegister();
            int dstSize = ins.Op0Register.GetSize();
            if (dst == Register.RSP)
            {
                InvalidateReg(regs, ref mem, spills, dst);
                return true;
            }
            if (dstSize is 4 or 8 && regs.TryGetValue(ins.MemoryBase.GetFullRegister(), out var baseVal) &&
                (dstSize == 4 || !baseVal.ZeroExtended32))
            {
                SetReg(regs, ref mem, spills, dst, baseVal.Delta + unchecked((int)ins.MemoryDisplacement64), dstSize == 4);
                localNormalizedInBlock = true;
            }
            else InvalidateReg(regs, ref mem, spills, dst);
            return true;
        }

        if (ins.Op0Kind == OpKind.Register && (
            (ins.Mnemonic is Mnemonic.Sub or Mnemonic.Add && TryReadSignedImm(ins, 1, out long _)) ||
            ins.Mnemonic is Mnemonic.Dec or Mnemonic.Inc))
        {
            var dst = ins.Op0Register.GetFullRegister();
            int width = ins.Op0Register.GetSize();
            if (dst != Register.RSP && width is 4 or 8 && regs.TryGetValue(dst, out var curVal) &&
                (width == 4 || !curVal.ZeroExtended32))
            {
                long d = curVal.Delta;
                bool zext32 = width == 4;
                switch (ins.Mnemonic)
                {
                    case Mnemonic.Sub:
                        TryReadSignedImm(ins, 1, out long s);
                        SetReg(regs, ref mem, spills, dst, d - s, zext32);
                        flags = new(FlagsOp.Sub, width, d, false, s);
                        break;
                    case Mnemonic.Add:
                        TryReadSignedImm(ins, 1, out long a);
                        SetReg(regs, ref mem, spills, dst, d + a, zext32);
                        flags = new(FlagsOp.Add, width, d, false, a);
                        break;
                    case Mnemonic.Dec:
                        SetReg(regs, ref mem, spills, dst, d - 1, zext32);
                        flags = new(FlagsOp.Dec, width, d, false, 1);
                        break;
                    default:
                        SetReg(regs, ref mem, spills, dst, d + 1, zext32);
                        flags = new(FlagsOp.Inc, width, d, false, 1);
                        break;
                }
                localNormalizedInBlock = true;
            }
            else { InvalidateReg(regs, ref mem, spills, dst); flags = null; }
            return true;
        }

        if (ins.Mnemonic == Mnemonic.Test && ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register && ins.Op0Register == ins.Op1Register)
        {
            int width = ins.Op0Register.GetSize();
            flags = width is 4 or 8 && regs.TryGetValue(ins.Op0Register.GetFullRegister(), out var curVal)
                ? new(FlagsOp.Test, width, curVal.Delta, width == 8 && curVal.ZeroExtended32, 0)
                : null;
            return true;
        }

        if (ins.Mnemonic == Mnemonic.Cmp && TryReadSignedImm(ins, 1, out long cmpImm))
        {
            if (ins.Op0Kind == OpKind.Register && ins.Op0Register.GetSize() is int rw and (4 or 8) && regs.TryGetValue(ins.Op0Register.GetFullRegister(), out var curVal))
                flags = new(FlagsOp.Cmp, rw, curVal.Delta, rw == 8 && curVal.ZeroExtended32, cmpImm);
            else if (ins.Op0Kind == OpKind.Memory && ins.MemorySize.GetSize() is int mw and (4 or 8) && mem is { } m && ins.MemoryIndex == Register.None && ins.MemoryBase.GetFullRegister() == m.Base && ins.MemoryDisplacement64 == m.Disp)
                flags = new(FlagsOp.Cmp, mw, 0, false, cmpImm);
            else if (ins.Op0Kind == OpKind.Memory && ins.MemorySize.GetSize() is int sw and (4 or 8) && ins.MemoryIndex == Register.None && ins.MemoryBase == Register.RSP &&
                spills.TryGetValue(unchecked((long)ins.MemoryDisplacement64), out var sp) && sp.Width == sw)
                flags = new(FlagsOp.Cmp, sw, sp.Delta, sw == 8 && sp.ZeroExtended32, cmpImm);
            else flags = null;
            return true;
        }

        return false;
    }

    static void ClobberUnmodeledInsn(
        Instruction ins,
        InstructionInfoFactory infoFactory,
        Dictionary<Register, TrackedReg> regs,
        ref (Register Base, ulong Disp)? mem,
        Dictionary<long, StackSpill> spills,
        ref NativeFlags? flags)
    {
        var info = infoFactory.GetInfo(ins);
        foreach (var usedMem in info.GetUsedMemory())
        {
            if (usedMem.Access is not (OpAccess.Write or OpAccess.CondWrite or OpAccess.ReadWrite or OpAccess.ReadCondWrite))
                continue;
            if (usedMem.Base == Register.RSP)
            {
                if (usedMem.Index != Register.None) spills.Clear();
                else InvalidateSpillOverlap(spills, unchecked((long)usedMem.Displacement), Math.Max(1, usedMem.MemorySize.GetSize()));
                if (mem is { Base: Register.RSP }) mem = null;
            }
            else if (mem is { } cm && (usedMem.Index != Register.None || usedMem.Base.GetFullRegister() == cm.Base && usedMem.Displacement == cm.Disp))
            {
                mem = null;
            }
        }
        foreach (var usedReg in info.GetUsedRegisters())
        {
            if (usedReg.Access is not (OpAccess.Write or OpAccess.CondWrite or OpAccess.ReadWrite or OpAccess.ReadCondWrite))
                continue;
            var dst = usedReg.Register.GetFullRegister();
            regs.Remove(dst);
            if (mem is { } m && m.Base == dst) mem = null;
            if (dst == Register.RSP) spills.Clear();
        }
        if (ins.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movsx or Mnemonic.Movsxd or Mnemonic.Movzx or Mnemonic.Lea or Mnemonic.Push or Mnemonic.Pop or Mnemonic.Nop or Mnemonic.Xchg))
            flags = null;
    }

    static bool? EvaluateBranch(Mnemonic mnemonic, long stateVal, NativeFlags f)
    {
        bool zf, sf, of;
        bool? cf;
        if (f.Width == 4)
        {
            uint ua = unchecked((uint)(stateVal + f.PreDelta));
            uint ub = unchecked((uint)f.Imm);
            int sa = unchecked((int)ua);
            int sb = unchecked((int)ub);
            switch (f.Op)
            {
                case FlagsOp.Cmp:
                case FlagsOp.Sub:
                {
                    uint ur = unchecked(ua - ub);
                    int sr = unchecked((int)ur);
                    zf = ur == 0;
                    sf = sr < 0;
                    of = ((sa ^ sb) & (sa ^ sr)) < 0;
                    cf = ua < ub;
                    break;
                }
                case FlagsOp.Add:
                {
                    uint ur = unchecked(ua + ub);
                    int sr = unchecked((int)ur);
                    zf = ur == 0;
                    sf = sr < 0;
                    of = (~(sa ^ sb) & (sa ^ sr)) < 0;
                    cf = ur < ua;
                    break;
                }
                case FlagsOp.Dec:
                {
                    uint ur = unchecked(ua - 1u);
                    int sr = unchecked((int)ur);
                    zf = ur == 0;
                    sf = sr < 0;
                    of = ((sa ^ 1) & (sa ^ sr)) < 0;
                    cf = null;
                    break;
                }
                case FlagsOp.Inc:
                {
                    uint ur = unchecked(ua + 1u);
                    int sr = unchecked((int)ur);
                    zf = ur == 0;
                    sf = sr < 0;
                    of = (~(sa ^ 1) & (sa ^ sr)) < 0;
                    cf = null;
                    break;
                }
                case FlagsOp.Test:
                    zf = ua == 0;
                    sf = sa < 0;
                    of = false;
                    cf = false;
                    break;
                default:
                    return null;
            }
        }
        else if (f.Width == 8)
        {
            ulong ua = f.PreZeroExtended32
                ? (ulong)unchecked((uint)(stateVal + f.PreDelta))
                : unchecked((ulong)(stateVal + f.PreDelta));
            ulong ub = unchecked((ulong)f.Imm);
            long sa = unchecked((long)ua);
            long sb = unchecked((long)ub);
            switch (f.Op)
            {
                case FlagsOp.Cmp:
                case FlagsOp.Sub:
                {
                    ulong ur = unchecked(ua - ub);
                    long sr = unchecked((long)ur);
                    zf = ur == 0;
                    sf = sr < 0;
                    of = ((sa ^ sb) & (sa ^ sr)) < 0;
                    cf = ua < ub;
                    break;
                }
                case FlagsOp.Add:
                {
                    ulong ur = unchecked(ua + ub);
                    long sr = unchecked((long)ur);
                    zf = ur == 0;
                    sf = sr < 0;
                    of = (~(sa ^ sb) & (sa ^ sr)) < 0;
                    cf = ur < ua;
                    break;
                }
                case FlagsOp.Dec:
                {
                    ulong ur = unchecked(ua - 1UL);
                    long sr = unchecked((long)ur);
                    zf = ur == 0;
                    sf = sr < 0;
                    of = ((sa ^ 1L) & (sa ^ sr)) < 0;
                    cf = null;
                    break;
                }
                case FlagsOp.Inc:
                {
                    ulong ur = unchecked(ua + 1UL);
                    long sr = unchecked((long)ur);
                    zf = ur == 0;
                    sf = sr < 0;
                    of = (~(sa ^ 1L) & (sa ^ sr)) < 0;
                    cf = null;
                    break;
                }
                case FlagsOp.Test:
                    zf = ua == 0;
                    sf = sa < 0;
                    of = false;
                    cf = false;
                    break;
                default:
                    return null;
            }
        }
        else
        {
            return null;
        }

        return mnemonic switch
        {
            Mnemonic.Je => zf,
            Mnemonic.Jne => !zf,
            Mnemonic.Js => sf,
            Mnemonic.Jns => !sf,
            Mnemonic.Jl => sf != of,
            Mnemonic.Jge => sf == of,
            Mnemonic.Jle => zf || (sf != of),
            Mnemonic.Jg => !zf && (sf == of),
            Mnemonic.Jb => cf,
            Mnemonic.Jae => cf.HasValue ? !cf.Value : null,
            Mnemonic.Jbe => cf.HasValue ? (cf.Value || zf) : null,
            Mnemonic.Ja => cf.HasValue ? (!cf.Value && !zf) : null,
            _ => null
        };
    }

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
        ulong entryStart = byStart.ContainsKey(contract.Entry) ? contract.Entry : contract.Blocks[0].Start;
        Queue<ulong> findQueue = new([entryStart]);
        HashSet<ulong> findVisited = [entryStart];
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

        var infoFactory = new InstructionInfoFactory();
        Dictionary<long, (ulong Target, Dictionary<Register, TrackedReg> Regs, (Register Base, ulong Disp)? Mem, Dictionary<long, StackSpill> Spills, NativeFlags? Flags)> caseTargets = [];
        HashSet<ulong> defaults = [];
        HashSet<ulong> headerBlocks = [.. prologueBlocks];
        HashSet<ulong> visited = [];
        var queue = new Queue<(ulong Block, Dictionary<Register, TrackedReg> Regs, (Register Base, ulong Disp)? Mem, Dictionary<long, StackSpill> Spills, NativeFlags? Flags, bool LinearFromPred)>();
        queue.Enqueue((readBlock.Start, [], null, [], null, false));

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

            var regs = new Dictionary<Register, TrackedReg>(state.Regs);
            var entryRegs = state.Regs;
            var mem = state.Mem;
            var spills = new Dictionary<long, StackSpill>(state.Spills);
            NativeFlags? flags = state.Flags;
            bool dispatched = false;
            bool switchIndexUsedTrackedReg = false;
            long switchEntryDelta = 0;
            bool localNormalizedInBlock = false;

            for (int idx = 0; idx < blk.Instructions.Length; idx++)
            {
                var ins = blk.Instructions[idx];
                bool isLast = idx == blk.Instructions.Length - 1;

                if (ins.MemoryIndex != Register.None && ins.MemoryIndexScale > 1 && regs.ContainsKey(ins.MemoryIndex.GetFullRegister()))
                {
                    switchIndexUsedTrackedReg = true;
                    var idxReg = ins.MemoryIndex.GetFullRegister();
                    if (!localNormalizedInBlock && !state.LinearFromPred && entryRegs.TryGetValue(idxReg, out var ed))
                        switchEntryDelta = ed.Delta;
                }
                else if ((ins.Mnemonic == Mnemonic.Bt && ins.Op1Kind == OpKind.Register && regs.ContainsKey(ins.Op1Register.GetFullRegister())) ||
                    (ins.Mnemonic == Mnemonic.Test && ins.Op0Kind == OpKind.Register && ins.Op0Register.GetSize() >= 4 && regs.ContainsKey(ins.Op0Register.GetFullRegister())))
                {
                    switchIndexUsedTrackedReg = true;
                }

                if (switchesBySite.TryGetValue(ins.IP, out var sw) && switchIndexUsedTrackedReg)
                {
                    headerBlocks.Add(blk.Start);
                    // PhysicalMethods.SwitchTargets already restores the low case when normalization is in its linear window.
                    long minCase = sw.Arms.Where(a => a.Kind == "case").SelectMany(a => a.Cases).DefaultIfEmpty(0).Min();
                    long shift = minCase == 0 && !localNormalizedInBlock && !state.LinearFromPred ? switchEntryDelta : 0;
                    foreach (var arm in sw.Arms)
                        if (arm.Kind == "case")
                            foreach (long c in arm.Cases)
                                caseTargets.TryAdd(c - shift, (arm.Target, new(regs), mem, new(spills), flags));
                    defaults.Add(sw.Default);
                    dispatched = true;
                    break;
                }

                if (TryStepStateInsn(ins, stateReadSites, regs, ref mem, spills, ref flags, ref localNormalizedInBlock))
                    continue;

                if (isLast && ins.FlowControl == NativeFlow.ConditionalBranch && flags is { } f && !(f.Width == 8 && f.PreZeroExtended32))
                {
                    headerBlocks.Add(blk.Start);
                    ulong taken = blk.Edges.FirstOrDefault(e => e.Kind == "taken")?.Target ?? ins.NearBranchTarget;
                    ulong fall = blk.Edges.FirstOrDefault(e => e.Kind == "otherwise")?.Target ?? ins.NextIP;
                    long matchedState = f.ZeroState;
                    bool linearFall = fall == ins.NextIP;
                    bool hasUnsignedBounds = f.Op is FlagsOp.Cmp or FlagsOp.Sub or FlagsOp.Test;
                    switch (ins.Mnemonic)
                    {
                        case Mnemonic.Je:
                            caseTargets.TryAdd(matchedState, (taken, new(regs), mem, new(spills), flags));
                            queue.Enqueue((fall, regs, mem, spills, flags, linearFall));
                            dispatched = true;
                            break;
                        case Mnemonic.Jne:
                            caseTargets.TryAdd(matchedState, (fall, new(regs), mem, new(spills), flags));
                            queue.Enqueue((taken, regs, mem, spills, flags, false));
                            dispatched = true;
                            break;
                        case Mnemonic.Ja or Mnemonic.Jae when hasUnsignedBounds:
                            defaults.Add(taken);
                            queue.Enqueue((fall, regs, mem, spills, flags, linearFall));
                            dispatched = true;
                            break;
                        case Mnemonic.Jb or Mnemonic.Jbe when hasUnsignedBounds:
                            queue.Enqueue((taken, regs, mem, spills, flags, false));
                            defaults.Add(fall);
                            dispatched = true;
                            break;
                        case Mnemonic.Js when matchedState == 0:
                        case Mnemonic.Jl when matchedState == 0:
                            defaults.Add(taken);
                            queue.Enqueue((fall, regs, mem, spills, flags, linearFall));
                            dispatched = true;
                            break;
                        case Mnemonic.Jns when matchedState == 0:
                        case Mnemonic.Jge when matchedState == 0:
                            queue.Enqueue((taken, regs, mem, spills, flags, false));
                            defaults.Add(fall);
                            dispatched = true;
                            break;
                        case Mnemonic.Jg or Mnemonic.Jge or Mnemonic.Jl or Mnemonic.Jle:
                            queue.Enqueue((taken, regs, mem, spills, flags, false));
                            queue.Enqueue((fall, regs, mem, spills, flags, linearFall));
                            dispatched = true;
                            break;
                    }
                    break;
                }

                if (isLast && ins.FlowControl == NativeFlow.UnconditionalBranch && blk.Instructions.Length == 1 && (regs.Count != 0 || mem != null || spills.Count != 0))
                {
                    headerBlocks.Add(blk.Start);
                    queue.Enqueue((ins.NearBranchTarget, regs, mem, spills, flags, false));
                    dispatched = true;
                    break;
                }

                ClobberUnmodeledInsn(ins, infoFactory, regs, ref mem, spills, ref flags);
            }

            if (!dispatched)
            {
                if (blk.Start == readBlock.Start && blk.Edges is [{ Kind: "next" } nextEdge] && (regs.Count != 0 || mem != null || spills.Count != 0))
                {
                    headerBlocks.Add(blk.Start);
                    queue.Enqueue((nextEdge.Target, regs, mem, spills, flags, nextEdge.Target == blk.Instructions[^1].NextIP));
                }
                else if (blk.Start != readBlock.Start)
                {
                    defaults.Add(blk.Start);
                }
            }
        }

        // Resolve secondary state-dependent branches from provisional case targets using each known state value.
        Dictionary<long, ulong> cases = [];
        foreach (var (stateVal, entry) in caseTargets)
        {
            cases[stateVal] = ResolveSecondaryNativeTarget(
                stateVal, entry.Target, entry.Regs, entry.Mem, entry.Spills, entry.Flags,
                byStart, stateReadSites, switchesBySite, callsBySite, userWritesBySite, infoFactory);
        }

        return Build(cases, defaults, headerBlocks, isAsync);
    }

    static ulong ResolveSecondaryNativeTarget(
        long stateVal,
        ulong start,
        Dictionary<Register, TrackedReg> initialRegs,
        (Register Base, ulong Disp)? initialMem,
        Dictionary<long, StackSpill> initialSpills,
        NativeFlags? initialFlags,
        Dictionary<ulong, BasicBlock> byStart,
        HashSet<ulong> stateReadSites,
        Dictionary<ulong, SwitchMap> switchesBySite,
        ILookup<ulong, CallSite> callsBySite,
        HashSet<ulong> userWritesBySite,
        InstructionInfoFactory infoFactory)
    {
        var regs = new Dictionary<Register, TrackedReg>(initialRegs);
        var mem = initialMem;
        var spills = new Dictionary<long, StackSpill>(initialSpills);
        NativeFlags? flags = initialFlags;
        ulong cur = start;
        HashSet<ulong> seen = [];

        for (int step = 0; step < 16 && seen.Add(cur) && byStart.TryGetValue(cur, out var blk); step++)
        {
            if (blk.Instructions.Any(i => userWritesBySite.Contains(i.IP) || callsBySite[i.IP].Any(c => !c.IsRuntimeHelper)))
                break;

            if (blk.Instructions.Length == 1 && blk.Instructions[0].FlowControl == NativeFlow.UnconditionalBranch)
            {
                cur = blk.Instructions[0].NearBranchTarget;
                continue;
            }

            bool localNormalized = false;
            ulong? nextTarget = null;
            bool switchIndexUsed = false;

            for (int idx = 0; idx < blk.Instructions.Length; idx++)
            {
                var ins = blk.Instructions[idx];
                bool isLast = idx == blk.Instructions.Length - 1;

                if (ins.MemoryIndex != Register.None && ins.MemoryIndexScale > 1 && regs.ContainsKey(ins.MemoryIndex.GetFullRegister()))
                    switchIndexUsed = true;

                if (switchesBySite.TryGetValue(ins.IP, out var sw) && switchIndexUsed)
                {
                    nextTarget = sw.Default;
                    foreach (var arm in sw.Arms)
                        if (arm.Kind == "case" && arm.Cases.Contains(stateVal))
                        { nextTarget = arm.Target; break; }
                    break;
                }

                if (TryStepStateInsn(ins, stateReadSites, regs, ref mem, spills, ref flags, ref localNormalized))
                    continue;

                if (isLast && ins.FlowControl == NativeFlow.ConditionalBranch && flags is { } f &&
                    EvaluateBranch(ins.Mnemonic, stateVal, f) is bool take)
                {
                    ulong taken = blk.Edges.FirstOrDefault(e => e.Kind == "taken")?.Target ?? ins.NearBranchTarget;
                    ulong fall = blk.Edges.FirstOrDefault(e => e.Kind == "otherwise")?.Target ?? ins.NextIP;
                    nextTarget = take ? taken : fall;
                    break;
                }

                ClobberUnmodeledInsn(ins, infoFactory, regs, ref mem, spills, ref flags);
            }

            if (nextTarget is ulong resolved)
                cur = resolved;
            else
                break;
        }

        return cur;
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

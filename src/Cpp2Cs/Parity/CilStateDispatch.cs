using System.Reflection.Emit;
using CilFlow = System.Reflection.Emit.FlowControl;
using OpAccess = Iced.Intel.OpAccess;

namespace Cpp2Cs;

static class CilStateDispatch
{
    readonly record struct CilVal(bool IsState, long Delta, bool IsConst, long ConstVal, bool IsEqTest, long EqState);

    public static StateDispatch? TryExtract(MethodContract contract, CilBody decoded, bool isAsync)
    {
        var byStart = contract.Flow.ToDictionary(b => b.Start);
        var insByOffset = decoded.Instructions.ToDictionary(i => (ulong)i.Offset);
        var stateReads = contract.Fields
            .Where(f => f.Field == "<>1__state" && f.Receiver == "this" && f.Access == OpAccess.Read)
            .Select(f => f.Site)
            .ToHashSet();
        if (stateReads.Count == 0)
            return null;

        var callsBySite = contract.Calls.ToLookup(c => c.Site);
        var userWritesBySite = contract.Fields
            .Where(f => f.IsWrite && f.Receiver == "this.<>4__this" && f.Field.Length != 0 && !f.Field.StartsWith('<'))
            .Select(f => f.Site)
            .ToHashSet();

        Dictionary<long, (ulong Target, CilVal[] Locals)> caseTargets = [];
        HashSet<ulong> defaults = [];
        HashSet<ulong> headerBlocks = [];
        HashSet<ulong> visited = [];
        var queue = new Queue<(ulong Block, CilVal[] Locals)>();
        queue.Enqueue((contract.Flow[0].Start, new CilVal[decoded.Locals.Length]));

        while (queue.TryDequeue(out var item))
        {
            if (headerBlocks.Count > 32 || !visited.Add(item.Block) || !byStart.TryGetValue(item.Block, out var blk))
                continue;

            bool hasSideEffect = blk.Sites.Any(s => userWritesBySite.Contains(s) || callsBySite[s].Any(c => !c.IsRuntimeHelper));
            if (hasSideEffect && blk.Start != contract.Flow[0].Start)
            {
                defaults.Add(blk.Start);
                continue;
            }

            var locals = (CilVal[])item.Locals.Clone();
            var stack = new Stack<CilVal>();
            bool dispatched = false;
            bool sawState = locals.Any(l => l.IsState);
            CilVal Pop() => stack.Count > 0 ? stack.Pop() : default;

            foreach (ulong site in blk.Sites)
            {
                var ins = insByOffset[site];
                string name = ins.Op.Name!;

                if (StepValueOp(ins, site, stack, locals, stateReads, ref sawState))
                    continue;

                if (ins.Op == OpCodes.Switch)
                {
                    var top = Pop();
                    if (top.IsState)
                    {
                        headerBlocks.Add(blk.Start);
                        for (int idx = 0; idx < ins.Targets.Length; idx++)
                            caseTargets.TryAdd(idx - top.Delta, ((ulong)ins.Targets[idx], (CilVal[])locals.Clone()));
                        ulong fall = blk.Edges.FirstOrDefault(e => e.Kind == "otherwise")?.Target ?? 0;
                        if (fall != 0) defaults.Add(fall);
                        dispatched = true;
                    }
                    break;
                }
                if (ins.Op.FlowControl == CilFlow.Cond_Branch)
                {
                    string shortOp = name.Replace(".s", "", StringComparison.Ordinal);
                    ulong taken = (ulong)ins.Targets[0];
                    ulong fall = blk.Edges.FirstOrDefault(e => e.Kind == "otherwise")?.Target ?? 0;
                    if (shortOp is "brfalse" or "brtrue")
                    {
                        var top = Pop();
                        if (top.IsState || top.IsEqTest)
                        {
                            headerBlocks.Add(blk.Start);
                            long eqVal = top.IsState ? -top.Delta : top.EqState;
                            bool branchOnEq = top.IsState ? shortOp == "brfalse" : shortOp == "brtrue";
                            if (branchOnEq) { caseTargets.TryAdd(eqVal, (taken, (CilVal[])locals.Clone())); if (fall != 0) queue.Enqueue((fall, locals)); }
                            else { if (fall != 0) caseTargets.TryAdd(eqVal, (fall, (CilVal[])locals.Clone())); queue.Enqueue((taken, locals)); }
                            dispatched = true;
                        }
                    }
                    else if (shortOp is "beq" or "bne.un" or "bgt" or "bge" or "blt" or "ble" or "bgt.un" or "bge.un" or "blt.un" or "ble.un")
                    {
                        var rhs = Pop(); var lhs = Pop();
                        if ((lhs.IsState && rhs.IsConst) || (rhs.IsState && lhs.IsConst))
                        {
                            headerBlocks.Add(blk.Start);
                            var (st, k) = lhs.IsState ? (lhs, rhs.ConstVal) : (rhs, lhs.ConstVal);
                            long eqVal = k - st.Delta;
                            if (shortOp == "beq") { caseTargets.TryAdd(eqVal, (taken, (CilVal[])locals.Clone())); if (fall != 0) queue.Enqueue((fall, locals)); }
                            else if (shortOp == "bne.un") { if (fall != 0) caseTargets.TryAdd(eqVal, (fall, (CilVal[])locals.Clone())); queue.Enqueue((taken, locals)); }
                            else if (lhs.IsState && shortOp is "ble.un" or "blt.un" or "bgt.un" or "bge.un" && k is >= 0 and <= 64)
                            {
                                long maxOffset = shortOp is "ble.un" or "bgt.un" ? k : k - 1;
                                bool inRangeIsTaken = shortOp is "ble.un" or "blt.un";
                                ulong inRangeTarget = inRangeIsTaken ? taken : fall;
                                ulong outRangeTarget = inRangeIsTaken ? fall : taken;
                                if (inRangeTarget != 0)
                                    for (long u = 0; u <= maxOffset; u++)
                                        caseTargets.TryAdd(u - st.Delta, (inRangeTarget, (CilVal[])locals.Clone()));
                                if (outRangeTarget != 0)
                                    queue.Enqueue((outRangeTarget, locals));
                            }
                            else { queue.Enqueue((taken, locals)); if (fall != 0) queue.Enqueue((fall, locals)); }
                            dispatched = true;
                        }
                    }
                    break;
                }
                if (ins.Op.FlowControl == CilFlow.Branch && ins.Targets is [int brTarget])
                {
                    bool pureTrampoline = blk.Sites.All(s => insByOffset[s].Op.Name is "nop" or "br" or "br.s");
                    if (sawState && (pureTrampoline || blk.Start == contract.Flow[0].Start))
                    {
                        headerBlocks.Add(blk.Start);
                        queue.Enqueue(((ulong)brTarget, locals));
                        dispatched = true;
                    }
                    break;
                }

                int pops = ins.Op.StackBehaviourPop == StackBehaviour.Pop0 ? 0 : ins.Op.StackBehaviourPop.ToString().Split('_').Length;
                for (int p = 0; p < pops; p++) Pop();
                if (ins.Op.StackBehaviourPush != StackBehaviour.Push0) stack.Push(default);
            }

            if (!dispatched)
            {
                if ((blk.Start == contract.Flow[0].Start || caseTargets.Count == 0) && sawState && blk.Edges is [{ Kind: "next" } nextEdge] && !hasSideEffect)
                {
                    headerBlocks.Add(blk.Start);
                    queue.Enqueue((nextEdge.Target, locals));
                }
                else if (blk.Start != contract.Flow[0].Start)
                {
                    defaults.Add(blk.Start);
                }
            }
        }

        Dictionary<long, ulong> cases = [];
        foreach (var (stateVal, (target, savedLocals)) in caseTargets)
            cases[stateVal] = ResolveSecondaryTarget(stateVal, target, savedLocals, byStart, insByOffset, stateReads, callsBySite, userWritesBySite);

        return StateDispatch.Build(cases, defaults, headerBlocks, isAsync);
    }

    static ulong ResolveSecondaryTarget(
        long stateVal,
        ulong start,
        CilVal[] initialLocals,
        Dictionary<ulong, ContractBlock> byStart,
        Dictionary<ulong, CilInstruction> insByOffset,
        HashSet<ulong> stateReads,
        ILookup<ulong, CallSite> callsBySite,
        HashSet<ulong> userWritesBySite)
    {
        var locals = (CilVal[])initialLocals.Clone();
        ulong cur = start;
        HashSet<ulong> seen = [];

        for (int step = 0; step < 16 && seen.Add(cur) && byStart.TryGetValue(cur, out var blk); step++)
        {
            if (blk.Sites.All(s => insByOffset[s].Op.Name is "nop" or "br" or "br.s"))
            {
                var last = insByOffset[blk.Sites[^1]];
                if (last.Op.FlowControl == CilFlow.Branch && last.Targets is [int brT]) { cur = (ulong)brT; continue; }
                if (blk.Edges is [{ Kind: "next" } ne]) { cur = ne.Target; continue; }
                break;
            }
            if (blk.Sites.Any(s => userWritesBySite.Contains(s) || callsBySite[s].Any(c => !c.IsRuntimeHelper)))
                break;

            var stack = new Stack<CilVal>();
            bool sawState = locals.Any(l => l.IsState);
            ulong? nextTarget = null;
            CilVal Pop() => stack.Count > 0 ? stack.Pop() : default;

            foreach (ulong site in blk.Sites)
            {
                var ins = insByOffset[site];
                if (StepValueOp(ins, site, stack, locals, stateReads, ref sawState))
                    continue;

                if (ins.Op == OpCodes.Switch)
                {
                    var top = Pop();
                    if (top.IsState)
                    {
                        long idx = stateVal + top.Delta;
                        nextTarget = idx >= 0 && idx < ins.Targets.Length
                            ? (ulong)ins.Targets[idx]
                            : blk.Edges.FirstOrDefault(e => e.Kind == "otherwise")?.Target;
                    }
                    break;
                }
                if (ins.Op.FlowControl == CilFlow.Cond_Branch)
                {
                    string shortOp = ins.Op.Name!.Replace(".s", "", StringComparison.Ordinal);
                    ulong taken = (ulong)ins.Targets[0];
                    ulong fall = blk.Edges.FirstOrDefault(e => e.Kind == "otherwise")?.Target ?? 0;
                    if (shortOp is "brfalse" or "brtrue")
                    {
                        var top = Pop();
                        if (top.IsState || top.IsEqTest)
                        {
                            bool isTrue = top.IsState ? (stateVal + top.Delta != 0) : (stateVal == top.EqState);
                            bool take = shortOp == "brtrue" ? isTrue : !isTrue;
                            nextTarget = take ? taken : (fall != 0 ? fall : null);
                        }
                    }
                    else if (shortOp is "beq" or "bne.un" or "bgt" or "bge" or "blt" or "ble" or "bgt.un" or "bge.un" or "blt.un" or "ble.un")
                    {
                        var rhs = Pop(); var lhs = Pop();
                        if ((lhs.IsState && rhs.IsConst) || (rhs.IsState && lhs.IsConst))
                        {
                            long lv = lhs.IsState ? stateVal + lhs.Delta : lhs.ConstVal;
                            long rv = rhs.IsState ? stateVal + rhs.Delta : rhs.ConstVal;
                            bool take = shortOp switch
                            {
                                "beq" => lv == rv,
                                "bne.un" => lv != rv,
                                "bgt" => lv > rv,
                                "bge" => lv >= rv,
                                "blt" => lv < rv,
                                "ble" => lv <= rv,
                                "bgt.un" => unchecked((uint)lv) > unchecked((uint)rv),
                                "bge.un" => unchecked((uint)lv) >= unchecked((uint)rv),
                                "blt.un" => unchecked((uint)lv) < unchecked((uint)rv),
                                _ => unchecked((uint)lv) <= unchecked((uint)rv)
                            };
                            nextTarget = take ? taken : (fall != 0 ? fall : null);
                        }
                    }
                    break;
                }
                break;
            }

            if (nextTarget is not ulong resolved)
                break;
            cur = resolved;
        }

        return cur;
    }

    static bool StepValueOp(CilInstruction ins, ulong site, Stack<CilVal> stack, CilVal[] locals, HashSet<ulong> stateReads, ref bool sawState)
    {
        CilVal Pop() => stack.Count > 0 ? stack.Pop() : default;
        string name = ins.Op.Name!;
        if (name == "nop") return true;
        if (name == "dup") { stack.Push(stack.Count > 0 ? stack.Peek() : default); return true; }
        if (name == "pop") { Pop(); return true; }
        if (TryReadCilConst(ins, out long cval)) { stack.Push(new(false, 0, true, cval, false, 0)); return true; }
        if (TryReadCilLocalLoad(ins, out int loadIdx)) { stack.Push((uint)loadIdx < locals.Length ? locals[loadIdx] : default); return true; }
        if (TryReadCilLocalStore(ins, out int storeIdx)) { var v = Pop(); if ((uint)storeIdx < locals.Length) locals[storeIdx] = v; return true; }
        if (name == "ldfld")
        {
            Pop();
            if (stateReads.Contains(site)) { stack.Push(new(true, 0, false, 0, false, 0)); sawState = true; }
            else stack.Push(default);
            return true;
        }
        if (name is "sub" or "add")
        {
            var rhs = Pop(); var lhs = Pop();
            if (lhs.IsState && rhs.IsConst)
                stack.Push(new(true, name == "sub" ? lhs.Delta - rhs.ConstVal : lhs.Delta + rhs.ConstVal, false, 0, false, 0));
            else if (name == "add" && rhs.IsState && lhs.IsConst)
                stack.Push(new(true, rhs.Delta + lhs.ConstVal, false, 0, false, 0));
            else stack.Push(default);
            return true;
        }
        if (name == "ceq")
        {
            var rhs = Pop(); var lhs = Pop();
            if (lhs.IsState && rhs.IsConst) stack.Push(new(false, 0, false, 0, true, rhs.ConstVal - lhs.Delta));
            else if (rhs.IsState && lhs.IsConst) stack.Push(new(false, 0, false, 0, true, lhs.ConstVal - rhs.Delta));
            else stack.Push(default);
            return true;
        }
        return false;
    }

    static bool TryReadCilConst(CilInstruction ins, out long value)
    {
        long? v = ins.Op.Name switch
        {
            "ldc.i4.m1" => -1, "ldc.i4.0" => 0, "ldc.i4.1" => 1, "ldc.i4.2" => 2, "ldc.i4.3" => 3,
            "ldc.i4.4" => 4, "ldc.i4.5" => 5, "ldc.i4.6" => 6, "ldc.i4.7" => 7, "ldc.i4.8" => 8,
            "ldc.i4.s" or "ldc.i4" => unchecked((int)ins.Bits),
            _ => null
        };
        value = v ?? 0;
        return v.HasValue;
    }

    static bool TryReadCilLocalLoad(CilInstruction ins, out int index)
    {
        int? i = ins.Op.Name switch
        {
            "ldloc.0" => 0, "ldloc.1" => 1, "ldloc.2" => 2, "ldloc.3" => 3,
            "ldloc.s" or "ldloc" => (int)ins.Bits,
            _ => null
        };
        index = i ?? -1;
        return i.HasValue;
    }

    static bool TryReadCilLocalStore(CilInstruction ins, out int index)
    {
        int? i = ins.Op.Name switch
        {
            "stloc.0" => 0, "stloc.1" => 1, "stloc.2" => 2, "stloc.3" => 3,
            "stloc.s" or "stloc" => (int)ins.Bits,
            _ => null
        };
        index = i ?? -1;
        return i.HasValue;
    }
}

using Iced.Intel;

namespace Cpp2Cs;

static class NullFallthroughParity
{
    public const string Code = "NULL_ELSE_FALLTHROUGH";

    public static Finding[] Compare(MethodContract original, MethodContract candidate, CilBody decoded, ulong imageBase)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || candidate.OpaqueHandler || original.NullTraps.Length == 0 || candidate.NullBranches.Length == 0 || candidate.Flow.Length == 0)
            return [];
        var trapsByOrigin = original.NullTraps.ToDictionary(t => t.Origin, StringComparer.Ordinal);
        var blocks = candidate.Flow.ToDictionary(b => b.Start);
        var blockOfSite = candidate.Flow.SelectMany(b => b.Sites.Select(s => (s, b.Start))).ToDictionary(p => p.s, p => p.Start);
        var fieldsBySite = candidate.Fields.ToDictionary(f => f.Site);
        var callsBySite = candidate.Calls.ToDictionary(c => c.Site);
        var predicatesBySite = candidate.Predicates.ToDictionary(p => p.Site);
        var elementWritesBySite = candidate.ElementWrites.ToDictionary(w => w.Site);
        var instructionIndex = decoded.Instructions.Select((ins, idx) => (ins.Offset, idx)).ToDictionary(p => p.Offset, p => p.idx);

        HashSet<ulong> ReachableForward(ulong start, ulong stop, ulong avoid)
        {
            HashSet<ulong> seen = [];
            Stack<ulong> work = new();
            work.Push(start);
            while (work.TryPop(out ulong address))
            {
                if (address == stop || address == avoid || !blocks.TryGetValue(address, out var block) || !seen.Add(address)) continue;
                foreach (var edge in block.Edges)
                    if (edge.Target > block.Start)
                        work.Push(edge.Target);
            }
            return seen;
        }

        (ulong ElseTarget, ulong ThenTarget, ulong BranchSite)? ResolveConstBoolBranch(ulong start)
        {
            if (!instructionIndex.TryGetValue((int)start, out int idx)) return null;
            int? top = null;
            Dictionary<int, int> locals = [];
            for (int steps = 0; steps < 16 && idx < decoded.Instructions.Length; steps++)
            {
                var ins = decoded.Instructions[idx];
                string op = ins.Op.Name!;
                if (op == "nop") { idx++; continue; }
                if (op == "ldc.i4.0") { top = 0; idx++; continue; }
                if (op == "ldc.i4.1") { top = 1; idx++; continue; }
                if (op.StartsWith("stloc", StringComparison.Ordinal) && top is int val)
                {
                    int loc = char.IsAsciiDigit(op[^1]) ? op[^1] - '0' : (int)ins.Bits;
                    locals[loc] = val;
                    top = null;
                    idx++;
                    continue;
                }
                if (op.StartsWith("ldloc", StringComparison.Ordinal))
                {
                    int loc = char.IsAsciiDigit(op[^1]) ? op[^1] - '0' : (int)ins.Bits;
                    if (!locals.TryGetValue(loc, out int loaded)) return null;
                    top = loaded;
                    idx++;
                    continue;
                }
                if (op is "br" or "br.s" && ins.Targets is [int target] && instructionIndex.TryGetValue(target, out int nextIdx))
                {
                    idx = nextIdx;
                    continue;
                }
                if (op is "brfalse" or "brfalse.s" or "brtrue" or "brtrue.s" && top is int cond && ins.Targets is [int brTarget] && idx + 1 < decoded.Instructions.Length)
                {
                    bool taken = op.StartsWith("brfalse", StringComparison.Ordinal) ? cond == 0 : cond != 0;
                    ulong next = (ulong)decoded.Instructions[idx + 1].Offset;
                    return taken ? ((ulong)brTarget, next, (ulong)ins.Offset) : (next, (ulong)brTarget, (ulong)ins.Offset);
                }
                return null;
            }
            return null;
        }

        static bool IsDiagnosticOrPureCall(CallSite call)
        {
            if (call.Candidates is not [var target]) return false;
            string name = target.Split(" slot ", 2)[0];
            return name.Contains("!UnityEngine.Debug::Log", StringComparison.Ordinal) ||
                   name.Contains("!UnityEngine.Object::op_", StringComparison.Ordinal) ||
                   name.Contains("!System.String::", StringComparison.Ordinal);
        }

        bool DominatedByDereference(string origin, ulong targetSite, ulong targetBlock)
        {
            ulong entry = candidate.Flow[0].Start;
            bool isField = origin.Contains('.');
            List<(string? DeclaringType, string Field)>? originFieldKeys = null;
            if (isField)
            {
                originFieldKeys = [];
                var parts = origin.Split('.');
                for (int k = 1; k < parts.Length; k++)
                {
                    string recv = string.Join('.', parts[..k]);
                    string fld = parts[k];
                    bool matched = false;
                    foreach (var f in candidate.Fields)
                        if (f.Receiver == recv && f.Field == fld) { originFieldKeys.Add((f.DeclaringType, fld)); matched = true; }
                    if (!matched) originFieldKeys.Add((null, fld));
                }
            }
            bool Dereferences(ulong site)
            {
                if (fieldsBySite.TryGetValue(site, out var f) && f.Receiver == origin) return true;
                if (elementWritesBySite.TryGetValue(site, out var ew) && ew.Receiver == origin) return true;
                if (callsBySite.TryGetValue(site, out var c) && c.Callvirt && c.Arguments.Any(a => a.Role == "receiver" && a.Value?.Origin == origin)) return true;
                return false;
            }
            bool Mutates(ulong site)
            {
                if (!isField) return false;
                if (fieldsBySite.TryGetValue(site, out var f) && f.Access == OpAccess.Write)
                    return originFieldKeys!.Any(k => k.Field == f.Field && (k.DeclaringType == null || f.DeclaringType == null || k.DeclaringType == f.DeclaringType));
                return callsBySite.ContainsKey(site);
            }
            bool Step(ContractBlock block, bool state, ulong? stopAt = null)
            {
                foreach (ulong site in block.Sites)
                {
                    if (stopAt is ulong limit && site == limit) break;
                    if (Dereferences(site)) state = true;
                    if (Mutates(site)) state = false;
                }
                return state;
            }
            Dictionary<ulong, bool> entryState = new() { [entry] = false };
            Queue<ulong> queue = new([entry]);
            while (queue.TryDequeue(out ulong start))
            {
                if (!blocks.TryGetValue(start, out var block)) continue;
                bool outState = Step(block, entryState[start]);
                foreach (var edge in block.Edges)
                {
                    if (!entryState.TryGetValue(edge.Target, out bool prior))
                    {
                        entryState[edge.Target] = outState;
                        queue.Enqueue(edge.Target);
                    }
                    else if (prior && !outState)
                    {
                        entryState[edge.Target] = false;
                        queue.Enqueue(edge.Target);
                    }
                }
            }
            return entryState.TryGetValue(targetBlock, out bool beforeTarget) && Step(blocks[targetBlock], beforeTarget, targetSite);
        }

        List<Finding> findings = [];
        HashSet<string> reported = new(StringComparer.Ordinal);
        foreach (var check in candidate.NullBranches)
        {
            if (!trapsByOrigin.TryGetValue(check.Origin, out var trap) || reported.Contains(check.Origin)) continue;
            if (!blocks.ContainsKey(check.NullTarget) || !blocks.ContainsKey(check.NonNullTarget)) continue;
            ulong checkBlock = blockOfSite.GetValueOrDefault(check.Site, ulong.MaxValue);
            if (blocks.ContainsKey(checkBlock) && DominatedByDereference(check.Origin, check.Site, checkBlock)) continue;

            var resolved = ResolveConstBoolBranch(check.NullTarget);
            ulong elseTarget = resolved?.ElseTarget ?? check.NullTarget;
            if (!blocks.ContainsKey(elseTarget)) continue;

            var nonNullRegion = ReachableForward(check.NonNullTarget, elseTarget, checkBlock);
            bool dereferenced = false;
            ulong? thenEntry = null;
            if (resolved is { ThenTarget: var debugThen, BranchSite: var debugBranch } &&
                blockOfSite.TryGetValue(debugBranch, out ulong debugBranchBlock) &&
                nonNullRegion.Contains(debugBranchBlock) &&
                !ReachableForward(debugThen, ulong.MaxValue, checkBlock).Contains(elseTarget))
            {
                thenEntry = debugThen;
            }

            foreach (ulong blockStart in nonNullRegion)
            {
                var block = blocks[blockStart];
                foreach (ulong site in block.Sites)
                {
                    if (fieldsBySite.TryGetValue(site, out var f) && f.Receiver == check.Origin)
                        dereferenced = true;
                    if (callsBySite.TryGetValue(site, out var c) && c.Arguments.Any(a => a.Role == "receiver" && a.Value?.Origin == check.Origin))
                        dereferenced = true;
                }
                if (thenEntry != null || block.Sites.Length == 0 || !predicatesBySite.TryGetValue(block.Sites[^1], out var pred) || pred.Site == check.Site) continue;
                ulong? otherArm = pred.Taken == elseTarget ? pred.Fallthrough : pred.Fallthrough == elseTarget ? pred.Taken : null;
                if (otherArm is ulong arm && arm != elseTarget && !ReachableForward(arm, ulong.MaxValue, checkBlock).Contains(elseTarget))
                    thenEntry = arm;
            }
            if (!dereferenced || thenEntry is not ulong thenStart) continue;

            var thenReachable = ReachableForward(thenStart, ulong.MaxValue, checkBlock);
            HashSet<ulong> visited = [];
            Stack<ulong> work = new();
            work.Push(elseTarget);
            bool hasSideEffect = false;
            while (work.TryPop(out ulong address) && !hasSideEffect)
            {
                if (thenReachable.Contains(address) || address == checkBlock || !blocks.TryGetValue(address, out var block) || !visited.Add(address)) continue;
                bool faulted = false;
                foreach (ulong site in block.Sites)
                {
                    if (fieldsBySite.TryGetValue(site, out var f))
                    {
                        if (f.Receiver == check.Origin) { faulted = true; break; }
                        if (f.Access == OpAccess.Write) { hasSideEffect = true; break; }
                    }
                    else if (elementWritesBySite.TryGetValue(site, out var ew))
                    {
                        if (ew.Receiver == check.Origin) { faulted = true; break; }
                        hasSideEffect = true; break;
                    }
                    else if (callsBySite.TryGetValue(site, out var c))
                    {
                        if (c.Callvirt && c.Arguments.Any(a => a.Role == "receiver" && a.Value?.Origin == check.Origin)) { faulted = true; break; }
                        if (!IsDiagnosticOrPureCall(c)) { hasSideEffect = true; break; }
                    }
                }
                if (faulted || hasSideEffect) continue;
                foreach (var edge in block.Edges)
                    if (edge.Target > block.Start)
                        work.Push(edge.Target);
            }
            if (!hasSideEffect) continue;

            reported.Add(check.Origin);
            string expected = $"null-trap on {check.Origin}";
            string actual = $"else-fallthrough on {check.Origin} == null at IL_{check.Site:X4}";
            findings.Add(new(Code, "HIGH", $"0x{trap.Site - imageBase:X8}", expected, actual,
                Reports.Fingerprint(new[] { original.Key, Code, check.Origin }), false));
        }
        return [.. findings];
    }
}

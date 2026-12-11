using System.Globalization;
using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace Cpp2Cs;

static class AwaitPhaseOrderParity
{
    const string Code = "AWAIT_PHASE_ORDER_MISMATCH";

    record AnchorUse(string Key, string Display, bool IsCall, int Phase, ulong Site);

    public static Finding[] Compare(
        MethodContract original,
        MethodContract candidate,
        CilBody decoded,
        ulong imageBase,
        Func<string, string, bool>? sameVirtualSlot = null)
    {
        if (!original.CompleteExtent || original.Flow.Length < 2 || original.Blocks.Length < 2 || candidate.Flow.Length < 2 || decoded.Instructions.Length == 0)
            return [];
        if (!IsStateMachineMoveNext(original) || !IsStateMachineMoveNext(candidate))
            return [];

        bool isAsync = original.Signature.EndsWith("->System.Void", StringComparison.Ordinal);
        bool isIterator = original.Signature.EndsWith("->System.Boolean", StringComparison.Ordinal);
        if (!isAsync && !isIterator)
            return [];
        if (candidate.Signature.EndsWith("->System.Void", StringComparison.Ordinal) != isAsync)
            return [];

        if (StateDispatch.TryExtractNative(original, isAsync) is not { } natDispatch)
            return [];
        if (StateDispatch.TryExtractCil(candidate, decoded, isAsync) is not { } cilDispatch)
            return [];

        var natHandlers = ReachableFrom(original.Flow, original.CallSites.Where(cs => cs.LandingPad != 0).Select(cs => cs.LandingPad));
        var cilHandlers = CollectCilHandlerStarts(candidate.Flow, decoded.Regions);
        var cilFlow = AugmentCilLeaveEdges(candidate.Flow, decoded, cilHandlers);

        var natBlockPhase = ComputeExclusivePhases(original.Flow, original.Fields, natDispatch, natHandlers);
        var cilBlockPhase = ComputeExclusivePhases(cilFlow, candidate.Fields, cilDispatch, cilHandlers);
        if (natBlockPhase.Count == 0 || cilBlockPhase.Count == 0)
            return [];

        var natAnchors = CollectUniqueAnchors(original, original.Flow, natBlockPhase);
        var cilAnchors = CollectUniqueAnchors(candidate, cilFlow, cilBlockPhase);
        if (natAnchors.Count == 0 || cilAnchors.Count == 0)
            return [];

        var cilCalls = cilAnchors.Values.Where(a => a.IsCall).ToArray();
        bool MatchesSlot(string a, string b) => a == b || sameVirtualSlot?.Invoke(a, b) == true;
        int CallFamilyCount(MethodContract contract, string callee) =>
            contract.Calls.Count(c => !c.IsRuntimeHelper && c.Candidates is [var raw] && MatchesSlot(callee, ParentingCall.Normalize(raw.Split(" slot ", 2)[0])));
        int natContinuations = natDispatch.OrderedStates.Length - 1;
        int cilContinuations = cilDispatch.OrderedStates.Length - 1;

        List<Finding> findings = [];
        foreach (var nat in natAnchors.Values.OrderBy(a => a.Site).ThenBy(a => a.Key, StringComparer.Ordinal))
        {
            AnchorUse? matched = null;
            if (cilAnchors.TryGetValue(nat.Key, out var exact))
                matched = exact;
            else if (nat.IsCall && sameVirtualSlot != null)
            {
                var slotMatches = cilCalls.Where(c => !natAnchors.ContainsKey(c.Key) && sameVirtualSlot(nat.Display, c.Display)).ToArray();
                if (slotMatches.Length == 1 && CallFamilyCount(original, nat.Display) == 1 && CallFamilyCount(candidate, nat.Display) == 1)
                    matched = slotMatches[0];
            }

            if (matched == null)
                continue;

            bool mismatch = (natContinuations == cilContinuations && nat.Phase != matched.Phase)
                || ((nat.Phase == 0) != (matched.Phase == 0));
            if (!mismatch)
                continue;

            string? site = nat.Site >= imageBase ? $"0x{nat.Site - imageBase:X8}" : null;
            string expected = $"phase {nat.Phase}: {nat.Display}";
            string actual = $"phase {matched.Phase}: {nat.Display}";
            findings.Add(new(
                Code,
                "HIGH",
                site,
                expected,
                actual,
                Reports.Fingerprint(new[]
                {
                    original.Key,
                    Code,
                    nat.Display,
                    nat.Phase.ToString(CultureInfo.InvariantCulture),
                    matched.Phase.ToString(CultureInfo.InvariantCulture)
                }),
                false));
        }

        return [.. findings];
    }

    static bool IsStateMachineMoveNext(MethodContract contract) =>
        contract.Identity.DeclaringType.Contains(">d__", StringComparison.Ordinal) &&
        contract.Signature.Contains("::MoveNext()", StringComparison.Ordinal);

    static ContractBlock[] AugmentCilLeaveEdges(ContractBlock[] flow, CilBody decoded, HashSet<ulong> handlerBlocks)
    {
        if (decoded.Regions.Length == 0)
            return flow;
        var insByOffset = decoded.Instructions.ToDictionary(i => (ulong)i.Offset);
        var augmented = new ContractBlock[flow.Length];
        for (int i = 0; i < flow.Length; i++)
        {
            var blk = flow[i];
            if (!handlerBlocks.Contains(blk.Start) && blk.Edges.Length == 0 && blk.Sites.Length != 0 &&
                insByOffset.TryGetValue(blk.Sites[^1], out var last) &&
                (last.Op == OpCodes.Leave || last.Op == OpCodes.Leave_S) &&
                last.Targets is [int target])
            {
                augmented[i] = blk with { Edges = [new("goto", (ulong)target, [])] };
            }
            else
            {
                augmented[i] = blk;
            }
        }
        return augmented;
    }

    static HashSet<ulong> CollectCilHandlerStarts(ContractBlock[] flow, ExceptionRegion[] regions)
    {
        HashSet<ulong> starts = [];
        if (regions.Length == 0)
            return starts;
        foreach (var blk in flow)
        {
            int off = (int)blk.Start;
            foreach (var r in regions)
            {
                if (off >= r.HandlerOffset && off < r.HandlerOffset + r.HandlerLength)
                    starts.Add(blk.Start);
                else if (r.Kind == ExceptionRegionKind.Filter && off >= r.FilterOffset && off < r.HandlerOffset)
                    starts.Add(blk.Start);
            }
        }
        return starts;
    }

    static HashSet<ulong> ReachableFrom(ContractBlock[] flow, IEnumerable<ulong> roots)
    {
        var byStart = flow.ToDictionary(b => b.Start);
        HashSet<ulong> visited = [];
        Queue<ulong> queue = new();
        foreach (ulong r in roots)
            if (byStart.ContainsKey(r) && visited.Add(r))
                queue.Enqueue(r);
        while (queue.TryDequeue(out ulong cur))
            foreach (var e in byStart[cur].Edges)
                if (byStart.ContainsKey(e.Target) && visited.Add(e.Target))
                    queue.Enqueue(e.Target);
        return visited;
    }

    static Dictionary<ulong, int> ComputeExclusivePhases(
        ContractBlock[] flow,
        FieldAccess[] fields,
        StateDispatch dispatch,
        HashSet<ulong> handlerBlocks)
    {
        var byStart = flow.ToDictionary(b => b.Start);
        var blockBySite = new Dictionary<ulong, ulong>();
        var preds = flow.ToDictionary(b => b.Start, _ => new List<ulong>());
        foreach (var b in flow)
        {
            foreach (ulong s in b.Sites)
                blockBySite[s] = b.Start;
            foreach (var e in b.Edges)
                if (preds.TryGetValue(e.Target, out var list))
                    list.Add(b.Start);
        }

        int phaseCount = dispatch.OrderedStates.Length;
        var reachable = new HashSet<ulong>[phaseCount];
        for (int i = 0; i < phaseCount; i++)
        {
            var set = new HashSet<ulong>();
            ulong root = dispatch.Entries[dispatch.OrderedStates[i]];
            if (byStart.ContainsKey(root) && !handlerBlocks.Contains(root) && !dispatch.HeaderBlocks.Contains(root))
            {
                set.Add(root);
                var q = new Queue<ulong>([root]);
                while (q.TryDequeue(out ulong cur))
                {
                    foreach (var e in byStart[cur].Edges)
                    {
                        if (!byStart.ContainsKey(e.Target) || dispatch.HeaderBlocks.Contains(e.Target) || handlerBlocks.Contains(e.Target))
                            continue;
                        if (set.Add(e.Target))
                            q.Enqueue(e.Target);
                    }
                }
            }
            reachable[i] = set;
        }

        HashSet<ulong> loopStraddling = [];
        for (int k = 1; k < phaseCount; k++)
        {
            long stateVal = dispatch.OrderedStates[k];
            HashSet<ulong> writeBlocks = [];
            foreach (var f in fields)
            {
                if (f.Field == "<>1__state" && f.Receiver == "this" && f.IsWrite && f.Value != null &&
                    long.TryParse(f.Value, CultureInfo.InvariantCulture, out long v) && v == stateVal &&
                    blockBySite.TryGetValue(f.Site, out ulong blkStart))
                {
                    writeBlocks.Add(blkStart);
                }
            }
            if (writeBlocks.Count == 0 || reachable[k].Count == 0)
                continue;

            HashSet<ulong> canReachWrite = [];
            Queue<ulong> back = new();
            foreach (ulong wb in writeBlocks)
                if (!handlerBlocks.Contains(wb) && !dispatch.HeaderBlocks.Contains(wb) && canReachWrite.Add(wb))
                    back.Enqueue(wb);
            while (back.TryDequeue(out ulong cur))
            {
                foreach (ulong p in preds[cur])
                {
                    if (handlerBlocks.Contains(p) || dispatch.HeaderBlocks.Contains(p))
                        continue;
                    if (canReachWrite.Add(p))
                        back.Enqueue(p);
                }
            }

            foreach (ulong b in reachable[k])
                if (canReachWrite.Contains(b))
                    loopStraddling.Add(b);
        }

        Dictionary<ulong, int> blockPhase = [];
        for (int i = 0; i < phaseCount; i++)
        {
            foreach (ulong b in reachable[i])
            {
                if (loopStraddling.Contains(b) || handlerBlocks.Contains(b) || dispatch.HeaderBlocks.Contains(b))
                    continue;
                bool inDownstream = false;
                for (int j = i + 1; j < phaseCount; j++)
                    if (reachable[j].Contains(b)) { inDownstream = true; break; }
                if (!inDownstream)
                    blockPhase[b] = i;
            }
        }
        return blockPhase;
    }

    static Dictionary<string, AnchorUse> CollectUniqueAnchors(MethodContract contract, ContractBlock[] flow, Dictionary<ulong, int> blockPhase)
    {
        var blockBySite = new Dictionary<ulong, ulong>();
        foreach (var b in flow)
            foreach (ulong s in b.Sites)
                blockBySite[s] = b.Start;

        Dictionary<string, (string Display, bool IsCall, HashSet<int> Phases, bool HasNonExclusive, ulong FirstSite)> uses = new(StringComparer.Ordinal);

        void Record(string key, string display, bool isCall, ulong site)
        {
            if (!uses.TryGetValue(key, out var entry))
                entry = (display, isCall, [], false, site);
            if (blockBySite.TryGetValue(site, out ulong blk) && blockPhase.TryGetValue(blk, out int phase))
                entry.Phases.Add(phase);
            else
                entry.HasNonExclusive = true;
            if (site < entry.FirstSite)
                entry.FirstSite = site;
            uses[key] = entry;
        }

        foreach (var call in contract.Calls)
        {
            if (call.IsRuntimeHelper || call.Candidates.Length != 1)
                continue;
            string callee = ParentingCall.Normalize(call.Candidates[0].Split(" slot ", 2)[0]);
            if (IsInfrastructureCall(callee))
                continue;
            Record("call:" + callee, callee, true, call.Site);
        }

        foreach (var f in contract.Fields)
        {
            if (!f.IsWrite || f.Receiver != "this.<>4__this")
                continue;
            if (f.Field.Length == 0 || f.Field.StartsWith('<') || f.Field.Contains('$'))
                continue;
            string display = f.DeclaringType != null ? $"{f.DeclaringType}::{f.Field}" : $"<>4__this.{f.Field}";
            Record("field:" + display, display, false, f.Site);
        }

        Dictionary<string, AnchorUse> unique = new(StringComparer.Ordinal);
        foreach (var (key, entry) in uses)
            if (!entry.HasNonExclusive && entry.Phases.Count == 1)
                unique[key] = new(key, entry.Display, entry.IsCall, entry.Phases.First(), entry.FirstSite);
        return unique;
    }

    internal static bool IsInfrastructureCall(string callee)
    {
        int sep = callee.IndexOf("::", StringComparison.Ordinal);
        if (sep < 0) return true;
        int openParen = callee.IndexOf('(', sep + 2);
        if (openParen <= sep + 2) return true;

        int bang = callee.IndexOf('!');
        ReadOnlySpan<char> owner = bang >= 0 && bang < sep ? callee.AsSpan(bang + 1, sep - bang - 1) : callee.AsSpan(0, sep);
        ReadOnlySpan<char> name = callee.AsSpan(sep + 2, openParen - sep - 2);
        int genericIdx = name.IndexOfAny('<', '`');
        if (genericIdx >= 0) name = name[..genericIdx];

        if (owner.StartsWith("System.Runtime.CompilerServices.", StringComparison.Ordinal) ||
            owner.StartsWith("Cysharp.Threading.Tasks.CompilerServices.", StringComparison.Ordinal) ||
            owner.SequenceEqual("UnityEngine.Debug") ||
            owner.SequenceEqual("System.Diagnostics.Debug") ||
            owner.SequenceEqual("System.Console") ||
            owner.SequenceEqual("System.ThrowHelper") ||
            owner.StartsWith("System.Exception", StringComparison.Ordinal))
            return true;

        if (owner.SequenceEqual("System.Object") && (name.SequenceEqual(".ctor") || name.SequenceEqual("GetType") || name.SequenceEqual("Equals") || name.SequenceEqual("ToString") || name.SequenceEqual("ReferenceEquals")))
            return true;
        if (owner.SequenceEqual("System.String") && name.SequenceEqual("Concat"))
            return true;
        if (owner.SequenceEqual("System.Type") && name.SequenceEqual("GetTypeFromHandle"))
            return true;
        if (owner.SequenceEqual("System.GC") && name.SequenceEqual("KeepAlive"))
            return true;

        if (name.StartsWith("Await", StringComparison.Ordinal) && name.EndsWith("OnCompleted", StringComparison.Ordinal))
            return true;
        if (name.StartsWith("Throw", StringComparison.Ordinal))
            return true;
        if (name.StartsWith("Log", StringComparison.Ordinal) && owner.EndsWith("Debug", StringComparison.Ordinal))
            return true;

        return name is "GetAwaiter" or "get_IsCompleted" or "GetResult" or "SetResult" or "SetException"
            or "SetStateMachine" or "MoveNext" or "Create" or "Start" or "Dispose" or "DisposeAsync"
            or "ConfigureAwait" or "op_Equality" or "op_Inequality" or "op_Implicit" or "op_Explicit";
    }
}

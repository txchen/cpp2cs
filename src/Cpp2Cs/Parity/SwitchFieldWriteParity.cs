using System.Globalization;
using Iced.Intel;

namespace Cpp2Cs;

static class SwitchFieldWriteParity
{
    public static SwitchCaseFieldWrite[] ExtractIsolatedCaseWrites(
        ContractBlock[] flow,
        FieldAccess[] fields,
        CallSite[] calls,
        string declaringType,
        IReadOnlyList<(long CaseValue, ulong Target, ulong DispatchSite)> cases,
        IReadOnlySet<ulong> defaultTargets,
        IReadOnlySet<ulong>? ignoredCallSites = null,
        IReadOnlySet<ulong>? ignoredBlocks = null)
    {
        if (flow.Length == 0 || cases.Count < 2) return [];
        var byStart = flow.ToDictionary(b => b.Start);
        Dictionary<ulong, HashSet<ulong>> predecessors = [];
        foreach (var b in flow)
            predecessors[b.Start] = [];
        foreach (var b in flow)
            foreach (var e in b.Edges)
                if (predecessors.TryGetValue(e.Target, out var preds))
                    preds.Add(b.Start);

        var targetCounts = cases.GroupBy(c => c.Target).ToDictionary(g => g.Key, g => g.Select(x => x.CaseValue).Distinct().Count());
        var caseCounts = cases.GroupBy(c => c.CaseValue).ToDictionary(g => g.Key, g => g.Count());
        var fieldsBySite = fields.ToLookup(f => f.Site);
        var callsBySite = calls.ToLookup(c => c.Site);
        ulong entry = flow[0].Start;

        List<SwitchCaseFieldWrite> results = [];
        foreach (var (caseValue, target, dispatchSite) in cases.OrderBy(c => c.CaseValue))
        {
            if (caseCounts[caseValue] != 1 || targetCounts[target] != 1 || defaultTargets.Contains(target)) continue;
            if (target == entry || !byStart.ContainsKey(target) || predecessors[target].Count != 1) continue;

            HashSet<ulong> region = [target];
            Queue<ulong> queue = new([target]);
            bool tooLarge = false;
            while (queue.TryDequeue(out ulong current))
            {
                foreach (var edge in byStart[current].Edges)
                {
                    ulong next = edge.Target;
                    if (region.Contains(next) || next == entry || defaultTargets.Contains(next) || !byStart.ContainsKey(next)) continue;
                    if (predecessors[next].Count == 0 || !predecessors[next].All(region.Contains)) continue;
                    region.Add(next);
                    if (region.Count > 8) { tooLarge = true; break; }
                    queue.Enqueue(next);
                }
                if (tooLarge) break;
            }
            if (tooLarge) continue;

            bool hasBlockingCall = false;
            SortedSet<string> written = new(StringComparer.Ordinal);
            List<ulong> writeSites = [];
            foreach (ulong blockStart in region)
            {
                if (ignoredBlocks != null && ignoredBlocks.Contains(blockStart)) continue;
                foreach (ulong site in byStart[blockStart].Sites)
                {
                    foreach (var call in callsBySite[site])
                    {
                        if (ignoredCallSites != null && ignoredCallSites.Contains(call.Site)) continue;
                        if (IsBlockingHelperCall(call, declaringType))
                        {
                            hasBlockingCall = true;
                            break;
                        }
                    }
                    if (hasBlockingCall) break;
                    foreach (var field in fieldsBySite[site])
                    {
                        if (field.Access == OpAccess.Write && field.Receiver == "this" && field.Field.Length != 0 && !field.Field.StartsWith('<'))
                        {
                            written.Add(field.Field);
                            writeSites.Add(field.Site);
                        }
                    }
                }
                if (hasBlockingCall) break;
            }
            if (hasBlockingCall || written.Count == 0) continue;
            results.Add(new(caseValue, [.. written], dispatchSite, [.. writeSites]));
        }
        return [.. results];
    }

    static bool IsBlockingHelperCall(CallSite call, string declaringType)
    {
        if (call.Candidates.Length != 1) return true;
        string callee = call.Candidates[0].Split(" slot ", 2)[0];
        if (callee.Contains("::.ctor(", StringComparison.Ordinal)) return false;
        if (call.Result?.Type == "System.Void") return true;
        int bang = callee.IndexOf('!');
        int sep = callee.IndexOf("::", StringComparison.Ordinal);
        if (bang >= 0 && sep > bang)
        {
            string owner = callee[(bang + 1)..sep];
            int paren = callee.IndexOf('(', sep + 2);
            string methodName = paren > sep + 2 ? callee[(sep + 2)..paren] : "";
            if (owner == declaringType && !methodName.StartsWith("get_", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static Finding[] Compare(MethodContract original, MethodContract candidate, ulong imageBase)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent || candidate.OpaqueHandler)
            return [];
        if (original.SwitchCaseWrites.Length < 2 || candidate.SwitchCaseWrites.Length < 2)
            return [];

        var nativeByCase = original.SwitchCaseWrites.GroupBy(c => c.CaseValue).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        var candByCase = candidate.SwitchCaseWrites.GroupBy(c => c.CaseValue).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        var nativeAll = nativeByCase.Values.SelectMany(c => c.Fields).ToHashSet(StringComparer.Ordinal);
        var candAll = candByCase.Values.SelectMany(c => c.Fields).ToHashSet(StringComparer.Ordinal);
        if (!nativeAll.Overlaps(candAll)) return [];

        var caseWriteSites = candidate.SwitchCaseWrites.SelectMany(c => c.WriteSites ?? []).ToHashSet();
        var candSharedWrites = candidate.Fields
            .Where(f => f.Access == OpAccess.Write && f.Receiver == "this" && f.Field.Length != 0 && !f.Field.StartsWith('<') && !caseWriteSites.Contains(f.Site))
            .Select(f => f.Field)
            .ToHashSet(StringComparer.Ordinal);

        List<Finding> findings = [];
        foreach (var (caseValue, nativeCase) in nativeByCase.OrderBy(p => p.Key))
        {
            if (!candByCase.TryGetValue(caseValue, out var candCase)) continue;
            string[] missing = [.. nativeCase.Fields.Except(candCase.Fields, StringComparer.Ordinal)];
            if (candCase.Fields.All(f => nativeCase.Fields.Contains(f, StringComparer.Ordinal)))
                missing = [.. missing.Where(f => !candSharedWrites.Contains(f))];
            if (missing.Length == 0) continue;
            bool swapped = missing.Any(candAll.Contains) ||
                candCase.Fields.Any(f => !nativeCase.Fields.Contains(f, StringComparer.Ordinal) && nativeAll.Contains(f));
            if (!swapped) continue;

            string expected = $"case {caseValue}: {string.Join(", ", nativeCase.Fields)}";
            string actual = $"case {caseValue}: {string.Join(", ", candCase.Fields)}";
            findings.Add(new(
                "SWITCH_FIELD_WRITE_MISMATCH",
                "HIGH",
                $"0x{nativeCase.Site - imageBase:X8}",
                expected,
                actual,
                Reports.Fingerprint(new[] { original.Key, "SWITCH_FIELD_WRITE_MISMATCH", caseValue.ToString(CultureInfo.InvariantCulture), expected, actual }),
                false));
        }
        return [.. findings];
    }
}

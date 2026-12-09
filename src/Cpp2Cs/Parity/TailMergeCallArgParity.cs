using System.Globalization;

namespace Cpp2Cs;

static class TailMergeCallArgParity
{
    public static bool IsExcludedCallee(string callee)
    {
        string normalized = callee.Split(" slot ", 2)[0];
        if (CollectionAddParity.TryGetCollectionAddElementType(normalized, out _))
            return true;
        int bang = normalized.IndexOf('!');
        if (bang < 0) return true;
        ReadOnlySpan<char> body = normalized.AsSpan(bang + 1);
        if (body.StartsWith("System.Runtime.CompilerServices.", StringComparison.Ordinal) ||
            body.StartsWith("System.Runtime.InteropServices.", StringComparison.Ordinal) ||
            body.StartsWith("System.ThrowHelper::", StringComparison.Ordinal))
            return true;
        int colon = body.IndexOf("::", StringComparison.Ordinal);
        if (colon < 0) return true;
        ReadOnlySpan<char> methodPart = body[(colon + 2)..];
        return methodPart.StartsWith(".ctor(", StringComparison.Ordinal) ||
               methodPart.StartsWith(".cctor(", StringComparison.Ordinal) ||
               methodPart.StartsWith("op_Equality(", StringComparison.Ordinal) ||
               methodPart.StartsWith("op_Inequality(", StringComparison.Ordinal) ||
               methodPart.StartsWith("Equals(", StringComparison.Ordinal) ||
               methodPart.StartsWith("CompareTo(", StringComparison.Ordinal);
    }

    public static Finding[] Compare(MethodContract original, MethodContract candidate, ulong imageBase, Func<string, string, bool>? sameVirtualSlot = null)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent || candidate.OpaqueHandler)
            return [];
        if (original.TailMergeCallArgs.Length == 0)
            return [];

        if (candidate.Calls.Any(c => c.Candidates.Length != 1))
            return [];

        bool MatchesCallee(string nativeCallee, string candidateCallee) =>
            nativeCallee == candidateCallee || sameVirtualSlot?.Invoke(nativeCallee, candidateCallee) == true;

        var nativeCalls = original.Calls.Where(c => c.Candidates.Length == 1).Select(c => c.Candidates[0].Split(" slot ", 2)[0]).ToHashSet(StringComparer.Ordinal);
        var managedCalls = candidate.Calls.Select(c => c.Candidates[0].Split(" slot ", 2)[0]).ToHashSet(StringComparer.Ordinal);
        string candidatePrefix = candidate.Identity.Image + "!";
        if (managedCalls.Any(callee => callee.StartsWith(candidatePrefix, StringComparison.Ordinal) && !nativeCalls.Any(n => MatchesCallee(n, callee))))
            return [];

        List<Finding> findings = [];
        foreach (var group in original.TailMergeCallArgs
            .GroupBy(t => new CallArgSlot(t.Callee, t.ArgSlot))
            .OrderBy(g => g.Key.Callee, StringComparer.Ordinal)
            .ThenBy(g => g.Key.ArgSlot))
        {
            var key = group.Key;
            if (candidate.UnresolvedCallArgSlots.Any(u => u.ArgSlot == key.ArgSlot && MatchesCallee(key.Callee, u.Callee)))
                continue;
            int[] managedValues = [.. candidate.CallArgLiterals
                .Where(a => a.ArgSlot == key.ArgSlot && MatchesCallee(key.Callee, a.Callee))
                .Select(a => a.Value)
                .Distinct()
                .Order()];
            if (managedValues.Length == 0)
                continue;

            int[] nativeValues = [.. group.SelectMany(t => t.DistinctNativeImmediates).Distinct().Order()];
            if (nativeValues.Length < 2)
                continue;

            var managedSet = managedValues.ToHashSet();
            if (nativeValues.All(v => managedSet.Contains(v)))
                continue;

            string expected = $"{key.Callee} arg{key.ArgSlot}: {string.Join(", ", nativeValues.Select(v => v.ToString(CultureInfo.InvariantCulture)))}";
            string actual = $"{key.Callee} arg{key.ArgSlot}: {string.Join(", ", managedValues.Select(v => v.ToString(CultureInfo.InvariantCulture)))}";
            ulong firstSite = group.Min(t => t.Site);
            string site = $"0x{firstSite - imageBase:X8}";
            findings.Add(new(
                "TAIL_MERGE_CALL_ARG_MISMATCH",
                "HIGH",
                site,
                expected,
                actual,
                Reports.Fingerprint(new[] { original.Key, "TAIL_MERGE_CALL_ARG_MISMATCH", key.Callee, key.ArgSlot.ToString(CultureInfo.InvariantCulture), expected, actual }),
                false));
        }

        return [.. findings];
    }
}

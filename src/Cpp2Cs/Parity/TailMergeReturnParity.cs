using System.Globalization;

namespace Cpp2Cs;

static class TailMergeReturnParity
{
    public static Finding[] Compare(MethodContract original, MethodContract candidate, ulong imageBase, Func<string, string, bool>? sameVirtualSlot = null)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent || candidate.OpaqueHandler)
            return [];
        if (original.TailMergeReturnValues.Length < 2)
            return [];
        if (candidate.ReturnConstantsPartial || candidate.ReturnConstants.Length == 0)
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

        int[] nativeValues = [.. original.TailMergeReturnValues.Distinct().Order()];
        int[] managedValues = [.. candidate.ReturnConstants.Distinct().Order()];
        if (nativeValues.Length < 2 || managedValues.Length == 0)
            return [];
        if (nativeValues.SequenceEqual(managedValues))
            return [];

        string expected = string.Join(", ", nativeValues.Select(v => v.ToString(CultureInfo.InvariantCulture)));
        string actual = string.Join(", ", managedValues.Select(v => v.ToString(CultureInfo.InvariantCulture)));
        ulong firstSite = original.Returns.Length != 0 ? original.Returns.Min(r => r.Site) : original.Entry;
        string? site = firstSite >= imageBase ? $"0x{firstSite - imageBase:X8}" : null;
        return [new(
            "TAIL_MERGE_RETURN_MISMATCH",
            "HIGH",
            site,
            expected,
            actual,
            Reports.Fingerprint(new[] { original.Key, "TAIL_MERGE_RETURN_MISMATCH", expected, actual }),
            false)];
    }
}

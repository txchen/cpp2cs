using System.Globalization;

namespace Cpp2Cs;

static class CollectionAddParity
{
    const string ListPrefix = "System.Collections.Generic.List`1";
    const string HashSetPrefix = "System.Collections.Generic.HashSet`1";

    public static bool TryGetCollectionAddElementType(string candidate, out string? elementType)
    {
        elementType = null;
        string callee = candidate.Split(" slot ", 2)[0];
        int bang = callee.IndexOf('!');
        if (bang < 0) return false;
        ReadOnlySpan<char> body = callee.AsSpan(bang + 1);
        ReadOnlySpan<char> rest;
        if (body.StartsWith(ListPrefix, StringComparison.Ordinal))
            rest = body[ListPrefix.Length..];
        else if (body.StartsWith(HashSetPrefix, StringComparison.Ordinal))
            rest = body[HashSetPrefix.Length..];
        else
            return false;

        if (rest.StartsWith("::Add(", StringComparison.Ordinal))
            return true;
        if (!rest.StartsWith('<')) return false;
        int close = rest.IndexOf(">::Add(", StringComparison.Ordinal);
        if (close <= 1) return false;
        elementType = rest[1..close].ToString();
        return true;
    }

    public static Finding[] Compare(MethodContract original, MethodContract candidate, ulong imageBase)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent || candidate.OpaqueHandler)
            return [];
        if (original.CollectionAddPartial || candidate.CollectionAddPartial)
            return [];
        if (original.CollectionAddLiterals.Length == 0 && candidate.CollectionAddLiterals.Length == 0)
            return [];

        if (original.Calls.Any(c => c.Candidates.Length != 1) || candidate.Calls.Any(c => c.Candidates.Length != 1))
            return [];

        var nativeCalls = original.Calls.Select(c => c.Candidates[0].Split(" slot ", 2)[0]).ToHashSet(StringComparer.Ordinal);
        var managedCalls = candidate.Calls.Select(c => c.Candidates[0].Split(" slot ", 2)[0]).ToHashSet(StringComparer.Ordinal);
        string originalPrefix = original.Identity.Image + "!";
        string candidatePrefix = candidate.Identity.Image + "!";
        static bool IsAsymmetricLocalCall(string callee, string prefix, HashSet<string> otherCalls) =>
            callee.StartsWith(prefix, StringComparison.Ordinal) &&
            !TryGetCollectionAddElementType(callee, out _) &&
            !otherCalls.Contains(callee);

        if (nativeCalls.Any(callee => IsAsymmetricLocalCall(callee, originalPrefix, managedCalls)) ||
            managedCalls.Any(callee => IsAsymmetricLocalCall(callee, candidatePrefix, nativeCalls)))
            return [];

        HashSet<string> unresolvedTypes = new(original.UnresolvedCollectionAddTypes, StringComparer.Ordinal);
        unresolvedTypes.UnionWith(candidate.UnresolvedCollectionAddTypes);

        var nativeByType = original.CollectionAddLiterals
            .Where(a => !unresolvedTypes.Contains(a.ElementType))
            .GroupBy(a => a.ElementType, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var managedByType = candidate.CollectionAddLiterals
            .Where(a => !unresolvedTypes.Contains(a.ElementType))
            .GroupBy(a => a.ElementType, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);

        List<Finding> findings = [];
        foreach (string elementType in nativeByType.Keys.Union(managedByType.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            nativeByType.TryGetValue(elementType, out var nativeAdds);
            managedByType.TryGetValue(elementType, out var managedAdds);
            int[] nativeValues = nativeAdds == null ? [] : [.. nativeAdds.Select(a => a.Value).Distinct().Order()];
            int[] managedValues = managedAdds == null ? [] : [.. managedAdds.Select(a => a.Value).Distinct().Order()];
            if (nativeValues.SequenceEqual(managedValues))
                continue;

            string expected = nativeValues.Length == 0 ? $"{elementType}: (none)" : $"{elementType}: {string.Join(", ", nativeValues.Select(v => v.ToString(CultureInfo.InvariantCulture)))}";
            string actual = managedValues.Length == 0 ? $"{elementType}: (none)" : $"{elementType}: {string.Join(", ", managedValues.Select(v => v.ToString(CultureInfo.InvariantCulture)))}";
            string? site = nativeAdds is { Length: > 0 } ? $"0x{nativeAdds[0].Site - imageBase:X8}" : null;
            findings.Add(new(
                "COLLECTION_ADD_LITERAL_MISMATCH",
                "HIGH",
                site,
                expected,
                actual,
                Reports.Fingerprint(new[] { original.Key, "COLLECTION_ADD_LITERAL_MISMATCH", elementType, expected, actual }),
                false));
        }

        return [.. findings];
    }
}

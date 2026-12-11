namespace Cpp2Cs;

static class DiscardedQueryParity
{
    public static bool IsQueryCallee(string callee)
    {
        int sep = callee.IndexOf("::", StringComparison.Ordinal);
        if (sep < 0) return false;
        int openParen = callee.IndexOf('(', sep + 2);
        if (openParen <= sep + 2) return false;
        int arrow = callee.IndexOf("->", openParen + 1, StringComparison.Ordinal);
        if (arrow < 0) return false;
        ReadOnlySpan<char> returnType = callee.AsSpan(arrow + 2);
        if (returnType.SequenceEqual("System.Void")) return false;
        if (callee.AsSpan(openParen + 1, arrow - openParen - 1).Contains('&')) return false;

        ReadOnlySpan<char> name = callee.AsSpan(sep + 2, openParen - sep - 2);
        if (name.SequenceEqual(".ctor") || name.SequenceEqual(".cctor") || name.StartsWith("get_", StringComparison.Ordinal))
            return false;

        int genericIdx = name.IndexOfAny('<', '`');
        if (genericIdx >= 0) name = name[..genericIdx];

        return HasQueryPrefix(name, "Is")
            || HasQueryPrefix(name, "Has")
            || HasQueryPrefix(name, "Can")
            || HasQueryPrefix(name, "Get")
            || (HasQueryPrefix(name, "Try") && returnType.SequenceEqual("System.Boolean"));
    }

    static bool HasQueryPrefix(ReadOnlySpan<char> name, string prefix)
    {
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        return name.Length == prefix.Length || char.IsAsciiLetterUpper(name[prefix.Length]) || name[prefix.Length] == '_';
    }

    public static Finding[] Compare(MethodContract original, MethodContract candidate, ulong imageBase, Func<string, string, bool>? sameVirtualSlot = null)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent || candidate.OpaqueHandler)
            return [];
        if (original.ConsumedQueryCalls.Length == 0 || candidate.DiscardedQueryCalls.Length == 0)
            return [];

        bool MatchesCallee(string nativeCallee, string candidateCallee) =>
            nativeCallee == candidateCallee || sameVirtualSlot?.Invoke(nativeCallee, candidateCallee) == true;

        int NativeCallCount(string callee) =>
            original.Calls.Count(c => c.Candidates is [var raw] && raw.Split(" slot ", 2)[0] == callee);

        int CandidateCallCount(string nativeCallee) =>
            candidate.Calls.Count(c => c.Candidates is [var raw] && MatchesCallee(nativeCallee, raw.Split(" slot ", 2)[0]));

        List<Finding> findings = [];
        foreach (var nativeCall in original.ConsumedQueryCalls)
        {
            if (original.ConsumedQueryCalls.Count(q => q.Callee == nativeCall.Callee) != 1)
                continue;
            if (NativeCallCount(nativeCall.Callee) != 1)
                continue;

            var matchingDiscarded = candidate.DiscardedQueryCalls
                .Where(c => MatchesCallee(nativeCall.Callee, c.Callee))
                .ToArray();
            if (matchingDiscarded.Length != 1)
                continue;
            if (CandidateCallCount(nativeCall.Callee) != 1)
                continue;

            string? site = nativeCall.Site >= imageBase ? $"0x{nativeCall.Site - imageBase:X8}" : null;
            findings.Add(new(
                "DISCARDED_QUERY_RETURN",
                "HIGH",
                site,
                $"{nativeCall.Callee}: return value consumed",
                $"{matchingDiscarded[0].Callee}: return value discarded (pop)",
                Reports.Fingerprint(new[] { original.Key, "DISCARDED_QUERY_RETURN", nativeCall.Callee }),
                false));
        }

        return [.. findings];
    }
}

using System.Globalization;

namespace Cpp2Cs;

static class GuardReturnParity
{
    public static Finding[] Compare(MethodContract original, MethodContract candidate, ulong imageBase, Func<string, string, bool>? sameVirtualSlot = null)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent || candidate.OpaqueHandler)
            return [];
        if (original.GuardReturnChoices.Length == 0 || candidate.GuardReturnChoices.Length == 0)
            return [];

        bool MatchesCallee(string nativeCallee, string candidateCallee) =>
            nativeCallee == candidateCallee || sameVirtualSlot?.Invoke(nativeCallee, candidateCallee) == true;

        int NativeCallCount(string callee) =>
            original.Calls.Count(c => c.Candidates is [var raw] && raw.Split(" slot ", 2)[0] == callee);

        int CandidateCallCount(string nativeCallee) =>
            candidate.Calls.Count(c => c.Candidates is [var raw] && MatchesCallee(nativeCallee, raw.Split(" slot ", 2)[0]));

        List<Finding> findings = [];
        foreach (var nativeChoice in original.GuardReturnChoices)
        {
            if (nativeChoice.TrueValue == nativeChoice.FalseValue)
                continue;
            if (original.GuardReturnChoices.Count(g => g.Callee == nativeChoice.Callee) != 1)
                continue;
            if (NativeCallCount(nativeChoice.Callee) != 1)
                continue;

            var matchingCandidates = candidate.GuardReturnChoices
                .Where(c => MatchesCallee(nativeChoice.Callee, c.Callee))
                .ToArray();
            if (matchingCandidates.Length != 1)
                continue;
            if (CandidateCallCount(nativeChoice.Callee) != 1)
                continue;

            var candidateChoice = matchingCandidates[0];
            if (candidateChoice.TrueValue == candidateChoice.FalseValue)
                continue;
            if (nativeChoice.TrueValue != candidateChoice.FalseValue || nativeChoice.FalseValue != candidateChoice.TrueValue)
                continue;

            string expected = string.Create(CultureInfo.InvariantCulture, $"{nativeChoice.Callee}: true -> {nativeChoice.TrueValue}, false -> {nativeChoice.FalseValue}");
            string actual = string.Create(CultureInfo.InvariantCulture, $"{candidateChoice.Callee}: true -> {candidateChoice.TrueValue}, false -> {candidateChoice.FalseValue}");
            string? site = nativeChoice.Site >= imageBase ? $"0x{nativeChoice.Site - imageBase:X8}" : null;
            findings.Add(new(
                "GUARD_RETURN_CONSTANT_SWAP",
                "HIGH",
                site,
                expected,
                actual,
                Reports.Fingerprint(new[]
                {
                    original.Key,
                    "GUARD_RETURN_CONSTANT_SWAP",
                    nativeChoice.Callee,
                    nativeChoice.TrueValue.ToString(CultureInfo.InvariantCulture),
                    nativeChoice.FalseValue.ToString(CultureInfo.InvariantCulture)
                }),
                false));
        }

        return [.. findings];
    }
}

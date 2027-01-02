namespace Cpp2Cs;

static class AssemblyAliases
{
    public static SortedDictionary<string, string> Parse(IEnumerable<string> values)
    {
        SortedDictionary<string, string> result = new(StringComparer.Ordinal);
        static string Name(string name) => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        foreach (var value in values)
        {
            var parts = value.Split('=', StringSplitOptions.TrimEntries).Select(Name).ToArray();
            if (parts.Length != 2 || parts.Any(n => string.IsNullOrWhiteSpace(n) || n.IndexOfAny(['/', '\\', ':', '!', ',']) >= 0)
                || !result.TryAdd(parts[0], parts[1]))
                throw new InvalidDataException("Use --assembly-alias OldName=NewName once per original assembly.");
        }
        if (result.Values.Any(result.ContainsKey)) throw new InvalidDataException("Map each assembly directly to its final name.");
        return result;
    }
}

record ParityOptions(bool IncludeDebug, bool CheckFloatMultiplicity, string[] DebugMethods, string[] CriticalCalls, string[] LogCalls, string[] StringCalls, string[] ShimAssemblies, string[] VectorConsumers, bool ExtraGameCalls = false)
{
    public SortedDictionary<string, string> AssemblyAliases { get; init; } = new(StringComparer.Ordinal);

    public string CandidateImage(string image) =>
        AssemblyAliases.Count != 0 && image.EndsWith(".dll", StringComparison.Ordinal) && AssemblyAliases.TryGetValue(image[..^4], out string? alias) ? alias + ".dll" : image;

    public string CandidateCall(string signature)
    {
        int end = signature.IndexOf('!');
        return end <= 0 || AssemblyAliases.Count == 0 ? signature : CandidateImage(signature[..end]) + signature[end..];
    }

    public MethodContract MapCalls(MethodContract body) => AssemblyAliases.Count == 0 ? body : body with
    {
        Calls = [.. body.Calls.Select(c => c with { Candidates = [.. c.Candidates.Select(CandidateCall)] })],
        Delegates = [.. body.Delegates.Select(d => d with { Method = CandidateCall(d.Method) })],
        TailMergeCallArgs = [.. body.TailMergeCallArgs.Select(t => t with { Callee = CandidateCall(t.Callee) })],
        GuardReturnChoices = [.. body.GuardReturnChoices.Select(g => g with { Callee = CandidateCall(g.Callee) })],
        ConsumedQueryCalls = [.. body.ConsumedQueryCalls.Select(c => c with { Callee = CandidateCall(c.Callee) })],
        BoolGuardBranches = [.. body.BoolGuardBranches.Select(g => g.Kind == "call" ? g with { Key = CandidateCall(g.Key) } : g)]
    };

    public const string PolicyVersion = "cpp2cs.m4.32";
    internal const int CurrentNormalization = 12;
    internal int NormalizationRevision { get; init; } = CurrentNormalization;
    public string Hash => Reports.Digest(new { Version = PolicyVersion, NormalizationRevision, AssemblyAliases, Options = new object[] { IncludeDebug, CheckFloatMultiplicity, DebugMethods, CriticalCalls, LogCalls, StringCalls, ShimAssemblies, VectorConsumers, ExtraGameCalls } });

    public bool Downgrade(string signature, string name, bool callback) => !IncludeDebug && (DebugMethods.Contains(signature, StringComparer.Ordinal) || callback && name is ("OnDrawGizmos" or "OnDrawGizmosSelected" or "OnValidate"));
}

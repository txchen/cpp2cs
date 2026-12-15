namespace Cpp2Cs;

record FamilyComparison(Dictionary<string, MethodContract> Pairs, ILookup<string, Finding> Findings, ILookup<string, string> Obligations, IReadOnlyDictionary<(string Type, string Field), string> CaptureTypes, Dictionary<string, string> Members, Dictionary<string, string> Types)
{
    public static System.Text.RegularExpressions.Regex? CompileTypePattern(IReadOnlyDictionary<string, string> types) =>
        types.Count == 0
            ? null
            : new System.Text.RegularExpressions.Regex(
                @"(?<![\w.+`])(?:" + string.Join('|', types.Keys.OrderByDescending(k => k.Length).Select(System.Text.RegularExpressions.Regex.Escape)) + @")(?![\w+`])",
                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static MethodContract AlignTypes(MethodContract body, IReadOnlyDictionary<string, string> types, System.Text.RegularExpressions.Regex? compiled = null)
    {
        if (types.Count == 0) return body;
        var regex = compiled ?? CompileTypePattern(types)!;
        bool requireNestedGenerated = types.Keys.All(k => k.Contains("+<", StringComparison.Ordinal));
        string Align(string signature)
        {
            if (requireNestedGenerated && !signature.Contains("+<", StringComparison.Ordinal)) return signature;
            string[] parts = signature.Split(" slot ", 2);
            parts[0] = regex.Replace(parts[0], m => types[m.Value]);
            return string.Join(" slot ", parts);
        }
        string AlignCapture(string owner)
        {
            if (!types.TryGetValue(owner, out var target) ||
                DelegateInvokeParity.NormalizeDeclaringType(owner) != DelegateInvokeParity.NormalizeDeclaringType(target) ||
                types.Values.Count(v => v == target) != 1 || body.DelegateInvokes.Any(d => d.DeclaringType == target))
                return owner;
            return target;
        }
        return body with { Calls = [.. body.Calls.Select(c => c with { Candidates = [.. c.Candidates.Select(Align)] })], Delegates = [.. body.Delegates.Select(d => d with { Method = Align(d.Method) })], DelegateInvokes = [.. body.DelegateInvokes.Select(d => d with { DeclaringType = AlignCapture(d.DeclaringType) })], TailMergeCallArgs = [.. body.TailMergeCallArgs.Select(t => t with { Callee = Align(t.Callee) })], GuardReturnChoices = [.. body.GuardReturnChoices.Select(g => g with { Callee = Align(g.Callee) })], ConsumedQueryCalls = [.. body.ConsumedQueryCalls.Select(q => q with { Callee = Align(q.Callee) })], DiscardedQueryCalls = [.. body.DiscardedQueryCalls.Select(q => q with { Callee = Align(q.Callee) })] };
    }

    public static MethodContract AlignMembers(MethodContract body, IReadOnlyDictionary<(string Owner, string Method), (string Owner, string Method)> members)
    {
        if (members.Count == 0) return body;
        string Align(string signature)
        {
            string[] parts = signature.Split(" slot ", 2);
            string head = parts[0];
            int sep = head.IndexOf("::", StringComparison.Ordinal);
            if (sep > 0)
            {
                string left = head[..sep];
                string classArgs = "";
                if (left.EndsWith('>'))
                {
                    int depth = 0;
                    for (int i = left.Length - 1; i >= 0; i--)
                    {
                        if (left[i] == '>') depth++;
                        else if (left[i] == '<' && --depth == 0)
                        {
                            classArgs = left[i..];
                            left = left[..i];
                            break;
                        }
                    }
                }
                int nameStart = sep + 2;
                int scan = nameStart;
                if (scan < head.Length && head[scan] == '<')
                {
                    int close = head.IndexOf('>', scan + 1);
                    if (close > scan) scan = close + 1;
                }
                int nameEnd = head.IndexOfAny(['(', '<'], scan);
                if (nameEnd > nameStart)
                {
                    string methodName = head[nameStart..nameEnd];
                    if (members.TryGetValue((left, methodName), out var target))
                        parts[0] = $"{target.Owner}{classArgs}::{target.Method}{head[nameEnd..]}";
                }
            }
            return string.Join(" slot ", parts);
        }
        return body with { Calls = [.. body.Calls.Select(c => c with { Candidates = [.. c.Candidates.Select(Align)] })], Delegates = [.. body.Delegates.Select(d => d with { Method = Align(d.Method) })], TailMergeCallArgs = [.. body.TailMergeCallArgs.Select(t => t with { Callee = Align(t.Callee) })], GuardReturnChoices = [.. body.GuardReturnChoices.Select(g => g with { Callee = Align(g.Callee) })], ConsumedQueryCalls = [.. body.ConsumedQueryCalls.Select(q => q with { Callee = Align(q.Callee) })], DiscardedQueryCalls = [.. body.DiscardedQueryCalls.Select(q => q with { Callee = Align(q.Callee) })] };
    }

    public MethodContract AlignCalls(MethodContract body)
    {
        if (Members.Count == 0 && Types.Count == 0) return body;
        string? pattern = Types.Count == 0 ? null : @"(?<![\w.+`])(?:" + string.Join('|', Types.Keys.Select(System.Text.RegularExpressions.Regex.Escape)) + @")(?![\w+`])";
        string Align(string signature)
        {
            string[] parts = signature.Split(" slot ", 2);
            if (Members.TryGetValue(parts[0], out var member)) parts[0] = member;
            else if (pattern != null)
                parts[0] = System.Text.RegularExpressions.Regex.Replace(parts[0], pattern, m => Types[m.Value]);
            return string.Join(" slot ", parts);
        }
        return body with { Calls = [.. body.Calls.Select(c => c with { Candidates = [.. c.Candidates.Select(Align)] })], Delegates = [.. body.Delegates.Select(d => d with { Method = Align(d.Method) })], TailMergeCallArgs = [.. body.TailMergeCallArgs.Select(t => t with { Callee = Align(t.Callee) })], GuardReturnChoices = [.. body.GuardReturnChoices.Select(g => g with { Callee = Align(g.Callee) })], ConsumedQueryCalls = [.. body.ConsumedQueryCalls.Select(q => q with { Callee = Align(q.Callee) })], DiscardedQueryCalls = [.. body.DiscardedQueryCalls.Select(q => q with { Callee = Align(q.Callee) })] };
    }
}

static class FamilyParity
{
    public static FamilyComparison Compare(MethodContract owner, MethodContract[] original, GeneratedBody[] expected, CilFamily candidate)
    {
        Dictionary<string, MethodContract> matched = [];
        List<(string Key, Finding Finding)> findings = [];
        List<(string Key, string Reason)> open = [];
        void CompareBags(string key, IEnumerable<MethodContract> left, IEnumerable<MethodContract> right)
        {
            foreach (var (callee, position, code, before, after) in CilFamilies.LiteralBagDifferences(left, right))
            {
                string subject = $"{callee} argument {position}";
                if (code == null) { open.Add((key, $"Check {subject}. Expected {before}. Found {after}.")); continue; }
                findings.Add((key, new(code, "HIGH", null, $"{subject}: {before}", $"{subject}: {after}", Reports.Fingerprint(new[] { key, code, subject, before, after }), false)));
            }
        }
        var captureTypes = GeneratedPairing.CaptureAliases(expected, candidate.Generated).ToDictionary(p => (p.Value.Original, p.Key.Field), p => p.Value.Candidate);
        var pairs = GeneratedPairing.Match(expected, candidate.Generated);
        foreach (var pair in pairs)
        {
            var before = original.Single(b => b.Key == pair.Original.Key);
            var after = candidate.Bodies.Single(b => b.Key == pair.Candidate.Key);
            matched.Add(before.Key, after);
            if (GeneratedDispatch.Match(before, after).Length < before.Calls.Count(c => c.Dispatch != null)) open.Add((before.Key, "Match the virtual slot and receiver on each incoming path."));
        }
        CompareBags(owner.Key, original.Where(b => !matched.ContainsKey(b.Key)), candidate.Bodies.Where(b => b.Identity.OwnerKey != null && !pairs.Any(p => p.Candidate.Key == b.Key)));
        var joined = original.Where(b => matched.ContainsKey(b.Key)).Select(b => (Before: b, After: matched[b.Key])).ToArray();
        var members = joined.Where(p => p.Before.Signature != p.After.Signature).GroupBy(p => p.Before.Signature).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().After.Signature);
        var types = joined.Select(p => (Before: p.Before.Identity.DeclaringType, After: p.After.Identity.DeclaringType)).Distinct().ToArray();
        var unique = types.Where(p => p.Before != p.After && types.Count(q => p.Before == q.Before || p.After == q.After) == 1).ToDictionary(p => p.Before, p => p.After);
        return new(matched, findings.ToLookup(p => p.Key, p => p.Finding), open.ToLookup(p => p.Key, p => p.Reason), captureTypes, members, unique);
    }
}

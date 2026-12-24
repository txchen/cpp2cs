namespace Cpp2Cs;

record GeneratedBody(string Key, string Owner, string Kind, string Signature, HashSet<string> Callees, HashSet<string> Witnesses)
{
    public CapturedField[] Captures { get; init; } = [];
}
record CapturedField(string Scope, string Type, string Name);
record GeneratedPair(GeneratedBody Original, GeneratedBody Candidate);

static class GeneratedPairing
{
    public static Dictionary<(string Owner, string Scope, string Field), (string Original, string Candidate)> CaptureAliases(GeneratedBody[] originals, GeneratedBody[] candidates)
    {
        static Dictionary<(string Owner, string Scope, string Name), string> Unique(GeneratedBody[] bodies) => bodies.SelectMany(b => b.Captures.Select(c => (b.Owner, c.Scope, c.Name, c.Type))).Distinct().GroupBy(p => (p.Owner, p.Scope, p.Name)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Type);
        var right = Unique(candidates);
        return Unique(originals).Where(p => right.ContainsKey(p.Key)).ToDictionary(p => p.Key, p => (p.Value, right[p.Key]));
    }

    public static GeneratedPair[] Match(GeneratedBody[] originals, GeneratedBody[] candidates)
    {
        var aliases = CaptureAliases(originals, candidates);
        IEnumerable<string> Witnesses(GeneratedBody body) => body.Callees.Concat(body.Witnesses).Concat(body.Captures.Where(c => aliases.ContainsKey((body.Owner, c.Scope, c.Name))).Select(c => $"capture:{c.Scope}:{c.Name}"));
        static (string Owner, string Kind, string Signature) Group(GeneratedBody b) => (b.Owner, b.Kind, b.Signature);
        var groups = candidates.ToLookup(Group);
        List<GeneratedPair> result = [];
        foreach (var family in originals.GroupBy(Group))
        {
            var left = family.ToHashSet();
            var right = groups[family.Key].ToHashSet();
            void Accept(GeneratedPair pair)
            {
                result.Add(pair); left.Remove(pair.Original); right.Remove(pair.Candidate);
            }
            if (family.Key.Kind == "state")
            {
                if (left.Count == 1 && right.Count == 1) Accept(new(left.Single(), right.Single()));
                continue;
            }
            var comparer = HashSet<string>.CreateSetComparer();
            var exact = right.ToLookup(b => b.Callees, comparer);
            foreach (var group in left.GroupBy(b => b.Callees, comparer).ToArray())
                if (group.Key.Count != 0 && group.ToArray() is [var a] && exact[group.Key].ToArray() is [var b]) Accept(new(a, b));
            foreach (bool calleesOnly in new[] { true, false })
            {
                while (left.Count != 0 && right.Count != 0)
                {
                    ILookup<string, GeneratedBody> Index(IEnumerable<GeneratedBody> bodies) => bodies.SelectMany(b => (calleesOnly ? b.Callees : Witnesses(b)).Distinct().Select(w => (w, b))).ToLookup(p => p.w, p => p.b);
                    var peers = Index(right);
                    HashSet<GeneratedPair> edges = [];
                    foreach (var group in Index(left))
                        if (group.ToArray() is [var a] && peers[group.Key].ToArray() is [var b]) edges.Add(new(a, b));
                    var outgoing = edges.ToLookup(e => e.Original); var incoming = edges.ToLookup(e => e.Candidate);
                    var pairs = edges.Where(e => outgoing[e.Original].Count() == 1 && incoming[e.Candidate].Count() == 1).ToArray();
                    if (pairs.Length == 0) break;
                    foreach (var pair in pairs) Accept(pair);
                }
            }
        }
        return [.. result];
    }
}

namespace Cpp2Cs;

record GeneratedBody(string Key, string Owner, string Kind, string Signature, HashSet<string> Callees, HashSet<string> Witnesses)
{
    public string Modes { get; init; } = "";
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

    internal static IEnumerable<GeneratedPair> Creations(MethodContract owner, MethodContract[] originals,
        GeneratedBody[] expected, CilFamily family, GeneratedPair[] matched)
    {
        if (family.Bodies.Where(b => b.Identity.OwnerKey == null).ToArray() is not [var parent] ||
            parent.Delegates.Length == 0) yield break;

        static string Constructor(string signature) => CalleeEquivalence.NormalizeBcl(CallSite.Signature(signature));

        string[]? Targets(MethodContract body, string ctor)
        {
            if (!body.CompleteExtent || body.OpaqueHandler || ControlFlow.HasCycle(body.Flow)) return null;
            var calls = body.Calls.Where(c => c.Candidates.Any(n => Constructor(n) == ctor)).ToArray();
            if (calls.Length == 0 || calls.Any(c => c.Candidates.Length != 1)) return null;
            if (calls.Length > 1)
            {
                if (TruthArms.UnavoidableOrder(body, calls) is not { } ordered) return null;
                calls = ordered;
            }
            List<string> targets = [];
            foreach (var call in calls)
            {
                var bindings = body.Delegates.Where(d => d.Site == call.Site && Constructor(d.Constructor) == ctor).ToArray();
                if (bindings is [var binding] && body.Delegates.Count(d => d.Method == binding.Method) == 1)
                    targets.Add(binding.Method);
                else if (ReferenceEquals(body, owner) && bindings.Length == 0 && call.Arguments is
                    [{ Role: "receiver" }, _, { Value: { Kind: "method" or "method pointer" } pointer }] &&
                    originals.Where(b => pointer.Text == b.Signature || pointer.Text == $"{b.Signature} [0x{b.Identity.Token:X8}]")
                        .ToArray() is [var target] &&
                    body.Calls.Count(c => c.Arguments.Any(a => a.Value == pointer)) == 1)
                    targets.Add(target.Signature);
                else return null;
            }
            return targets.Distinct().Count() == targets.Count ? [.. targets] : null;
        }

        List<GeneratedPair> proposals = [];
        foreach (string ctor in parent.Delegates.Select(d => Constructor(d.Constructor)).Distinct())
        {
            if (Targets(owner, ctor) is not { } left || Targets(parent, ctor) is not { } right || left.Length != right.Length) continue;
            List<GeneratedPair> pairs = [];
            foreach (var (before, after) in left.Zip(right))
            {
                if (originals.Where(b => b.Signature == before).ToArray() is not [var source] ||
                    family.Bodies.Where(b => b.Signature == after).ToArray() is not [var target] ||
                    expected.SingleOrDefault(g => g.Key == source.Key) is not { Kind: "lambda" or "local" } x ||
                    family.Generated.SingleOrDefault(g => g.Key == target.Key) is not { Kind: "lambda" or "local" } y ||
                    x.Owner != y.Owner || x.Signature != y.Signature || x.Modes != y.Modes ||
                    source.Identity.GenericArity != target.Identity.GenericArity ||
                    matched.Any(p => (p.Original == x) != (p.Candidate == y))) break;
                pairs.Add(new(x, y));
            }
            if (pairs.Count == left.Length) proposals.AddRange(pairs.Except(matched));
        }
        var outgoing = proposals.ToLookup(p => p.Original.Key);
        var incoming = proposals.ToLookup(p => p.Candidate.Key);
        foreach (var pair in proposals)
            if (outgoing[pair.Original.Key].Count() == 1 && incoming[pair.Candidate.Key].Count() == 1)
                yield return pair;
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

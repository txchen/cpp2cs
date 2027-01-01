using System.Globalization;

namespace Cpp2Cs;

static class ReturnParity
{
    static Dictionary<ulong, decimal>? Values(MethodContract body, string type, string storage)
    {
        if (!body.CompleteExtent || body.OpaqueHandler || body.Flow.Length == 0) return null;
        var blocks = body.Flow.ToDictionary(b => b.Start);
        HashSet<ulong> reachable = [];
        Stack<ulong> pending = new([body.Entry]);
        Dictionary<ulong, decimal> values = [];
        while (pending.TryPop(out var start))
        {
            if (!reachable.Add(start)) continue;
            if (!blocks.TryGetValue(start, out var block)) return null;
            if (block.Edges.Length == 0)
            {
                if (type == "System.Boolean" && body.Predicates.Any(p => p.IsNullTrap &&
                    (p.Condition == Iced.Intel.Mnemonic.Je ? p.Taken : p.Fallthrough) == start)) continue;
                var result = body.Returns.FirstOrDefault(r => r.Site == block.Sites.LastOrDefault());
                if (result?.Type != type || IntegralValue.Read(storage, result.Value) is not decimal value) return null;
                values.Add(start, value);
            }
            foreach (var edge in block.Edges) pending.Push(edge.Target);
        }
        var degrees = reachable.ToDictionary(b => b, _ => 0);
        foreach (var start in reachable) foreach (var edge in blocks[start].Edges) degrees[edge.Target]++;
        Queue<ulong> ready = new(degrees.Where(p => p.Value == 0).Select(p => p.Key));
        int visited = 0;
        while (ready.TryDequeue(out var start))
        {
            visited++;
            foreach (var edge in blocks[start].Edges) if (--degrees[edge.Target] == 0) ready.Enqueue(edge.Target);
        }
        return visited == reachable.Count ? values : null;
    }

    public static Finding[] Compare(MethodContract original, MethodContract candidate)
    {
        if (original.Returns.FirstOrDefault() is not { } witness || Values(original, witness.Type, witness.StorageType ?? witness.Type) is not { Count: > 0 } before || Values(candidate, witness.Type, witness.StorageType ?? witness.Type) is not { Count: > 0 } after) return [];
        var missing = before.Values.Except(after.Values).Order().ToArray();
        if (missing.Length == 0 && !after.Values.Except(before.Values).Any()) return [];
        bool table = original.Switches.Any(s => s.Arms.Any(a => before.TryGetValue(a.Target, out decimal value) && value >= 2 && missing.Contains(value)));
        string code = witness.Type == "System.Boolean" ? "BOOL_RETURN_MISMATCH" : before.Count == 1 ? "CONST_INT_RETURN_MISMATCH" : table ? "SWITCH_INT_RETURN_MISSING" : "BRANCH_INT_RETURN_MISMATCH";
        string Set(IEnumerable<decimal> values) => string.Join(", ", values.Distinct().Order().Select(n => n.ToString(CultureInfo.InvariantCulture)));
        string expected = Set(before.Values), actual = Set(after.Values);
        return [new(code, "HIGH", null, expected, actual, Reports.Fingerprint(new[] { original.Key, code, expected, actual }), false)];
    }
}

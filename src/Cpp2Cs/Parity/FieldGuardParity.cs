using Iced.Intel;

namespace Cpp2Cs;

static class FieldGuardParity
{
    public static int Reverse(int mask) => (mask & 10) | ((mask & 1) << 2) | ((mask & 4) >> 2);

    static string? Exit(MethodContract body, ulong target)
    {
        var block = body.Flow.FirstOrDefault(b => b.Start == target);
        if (block is not { Edges.Length: 0, Sites.Length: > 0 }) return null;
        var result = body.Returns.FirstOrDefault(r => r.Site == block.Sites[^1]);
        if (result == null) return null;
        var effects = body.Calls.Where(c => block.Sites.Contains(c.Site) && c.Candidates.Length == 1 && c.Result?.Type == "System.Void").Select(c => c.Candidates[0].Split(" slot ", 2)[0]).ToArray();
        if (effects.Length != 0) return string.Join(';', effects);
        if (body.ScalarOperations.Any(op => block.Sites.Contains(op.Site))) return "computed " + result.Type;
        return result.Value;
    }

    static bool? Snapshot(MethodContract body, FieldTest test)
    {
        var block = body.Flow.FirstOrDefault(b => b.Sites.Contains(test.Site));
        if (block == null || !block.Sites.Contains(test.Read)) return null;
        var writes = body.Fields.Where(f => f.Access == OpAccess.Write && f.Type == test.Type && f.Receiver + "." + f.Field == test.Field && block.Sites.Contains(f.Site) && f.Site < test.Site).ToArray();
        return writes is [var write] ? test.Read < write.Site : null;
    }

    public static IEnumerable<Finding> Compare(MethodContract original, MethodContract candidate, ulong imageBase)
    {
        if (!original.CompleteExtent || !candidate.CompleteExtent || original.OpaqueHandler || candidate.OpaqueHandler) yield break;
        foreach (var test in original.FieldTests)
        {
            Finding Difference(string code, string severity, string expected, string actual) => new(code, severity, $"0x{test.Site - imageBase:X8}", $"{test.Field}: {expected}", actual, Reports.Fingerprint(new[] { original.Key, code, test.Field, expected, actual }), false);
            bool Same(FieldTest t) => test.Field == t.Field && test.Type == t.Type && test.Constant == t.Constant;
            if (original.FieldTests.Count(Same) != 1) continue;
            if (candidate.FieldTests.Where(Same).ToArray() is not [var peer])
            {
                bool id = int.TryParse(test.Constant, out int value) && value is >= 2 and <= 0x0fffffff && test.Type is not ("System.Single" or "System.Double");
                if (id && candidate.FieldTests.Where(t => t.Field == test.Field && t.Type == test.Type).ToArray() is [{ Constant: { } changed }] && int.TryParse(changed, out _))
                {
                    yield return Difference("FIELD_ID_COMPARE_MISSING", "HIGH", $"compare with {value}", $"compare with {changed}");
                    continue;
                }
                if (candidate.Flow is not [{ Edges.Length: 0 }] || candidate.Predicates.Length != 0 || candidate.Operations.Any(op => op.Operator is not ("add" or "sub" or "mul" or "div")) || candidate.Calls.Any(c => c.Candidates is not [var name] || c.Result?.Type != "System.Void" || !original.Calls.Any(o => o.Candidates.Contains(name)))) continue;
                bool effect = original.Predicates.FirstOrDefault(p => p.Site == test.Site) is { } guard && original.Flow.Where(b => b.Start == guard.Taken || b.Start == guard.Fallthrough).Any(b => original.Calls.Any(c => b.Sites.Contains(c.Site) && c.Result?.Type == "System.Void") || original.Fields.Any(f => b.Sites.Contains(f.Site) && f.Access == OpAccess.Write));
                if (test.Constant == "0" && test.Type is "System.Single" or "System.Double") yield return Difference("FLOAT_ZERO_GUARD_MISSING", effect ? "HIGH" : "MEDIUM", "compare with zero", "no guard");
                else if (id) yield return Difference("FIELD_ID_COMPARE_MISSING", "HIGH", $"compare with {value}", "no guard");
                else if (effect && Snapshot(original, test) == true) yield return Difference("EDGE_GUARD_MISSING", "HIGH", "compare the pre-write value", "no guard");
                continue;
            }
            if (Snapshot(original, test) == true && Snapshot(candidate, peer) == false) yield return Difference("EDGE_GUARD_MISSING", "HIGH", "read before write", "read after write");
            if (test.Constant == null || test.Type is not ("System.Single" or "System.Double")) continue;
            var a = original.Predicates.FirstOrDefault(p => p.Site == test.Site); var b = candidate.Predicates.FirstOrDefault(p => p.Site == peer.Site);
            if (a == null || b == null) continue;
            string? taken = Exit(original, a.Taken), other = Exit(original, a.Fallthrough);
            if (taken == null || other == null || taken == other) continue;
            string? yes = Exit(candidate, b.Taken), no = Exit(candidate, b.Fallthrough);
            int outcomes = yes == taken && no == other ? peer.Outcomes : yes == other && no == taken ? peer.Outcomes ^ 15 : -1;
            if (outcomes >= 0 && outcomes != test.Outcomes) yield return Difference("NUMERIC_CMP_OP_MISMATCH", "HIGH", $"outcome mask {test.Outcomes}", $"outcome mask {outcomes}");
        }
    }
}

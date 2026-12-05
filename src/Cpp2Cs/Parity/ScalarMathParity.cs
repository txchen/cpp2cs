namespace Cpp2Cs;

static class ScalarMathParity
{
    static double Value(ScalarOperation op) => op.Width == 4 ? BitConverter.UInt32BitsToSingle((uint)op.Bits) : BitConverter.UInt64BitsToDouble(op.Bits);

    public static bool Equivalent(ScalarOperation a, ScalarOperation b)
    {
        if (a.Operand != b.Operand || a.Width != b.Width) return false;
        if (a.RightOperand != null || b.RightOperand != null) return a.Operator == b.Operator && a.RightOperand == b.RightOperand;
        if (a.Operator == b.Operator) return a.Bits == b.Bits;
        double x = Value(a), y = Value(b);
        if (!double.IsFinite(x) || !double.IsFinite(y) || x == 0 || y == 0) return false;
        if ((a.Operator, b.Operator) is ("add", "sub") or ("sub", "add")) return x == -y;
        if (a.Operator == "mul" && b.Operator == "div") return Equivalent(b, a);
        return a.Operator == "div" && b.Operator == "mul" && (a.Width == 4 ? 1f / (float)x : 1d / x) == y;
    }

    public static IEnumerable<Finding> Compare(MethodContract original, MethodContract candidate, ulong imageBase)
    {
        if (!original.CompleteExtent || !candidate.CompleteExtent || original.OpaqueHandler || candidate.OpaqueHandler || original.Flow.Sum(b => b.Sites.Length) > 120 || candidate.Flow.Sum(b => b.Sites.Length) > 80 || candidate.Operations.Any(op => op.Operator is "neg" or "rem" or "rem.un")) yield break;
        var nativeCalls = original.Calls.SelectMany(c => c.Candidates).Select(n => n.Split(" slot ", 2)[0]).ToHashSet();
        if (candidate.Calls.Any(c => c.Candidates is not [var target] || !nativeCalls.Contains(target) || target.Contains("::op_Division(", StringComparison.Ordinal))) yield break;
        if (candidate.Operations.Any(op => op.Operator is "add" or "sub" or "mul" or "div" && !candidate.ScalarOperations.Any(s => s.Site == op.Site))) yield break;
        static string? Path(MethodContract body, ulong site) => body.Flow.Any(b => b.Start == body.Entry && b.Sites.Contains(site)) ? "entry" : TruthArms.At(body, site) is { } arm ? $"{arm.Predicate}:{arm.Value}" : null;
        var available = candidate.ScalarOperations.ToList();
        List<ScalarOperation> unmatched = [];
        foreach (var op in original.ScalarOperations)
        {
            string? path = Path(original, op.Site);
            if (path == null || available.Any(peer => Path(candidate, peer.Site) == null)) continue;
            int match = available.FindIndex(peer => Path(candidate, peer.Site) == path && Equivalent(op, peer));
            if (match < 0) unmatched.Add(op);
            else available.RemoveAt(match);
        }
        foreach (var op in unmatched)
        {
            string? code = op.Operator switch
            {
                "div" when !available.Any(peer => peer.Operator == "div" && op.Operand == peer.Operand) => "DIV_OP_MISSING",
                "add" or "sub" when original.ScalarOperations.All(p => p.Operator == op.Operator) && candidate.ScalarOperations.Length != 0 && candidate.ScalarOperations.All(p => p.Operator == (op.Operator == "add" ? "sub" : "add")) => "ARITH_SIGN_MISMATCH",
                _ => null
            };
            if (code == null) continue;
            string expected = $"{op.Operator}({op.Operand}, {op.RightOperand ?? $"0x{op.Bits:X}"})";
            yield return new(code, "HIGH", $"0x{op.Site - imageBase:X8}", expected, "no equivalent operation", Reports.Fingerprint(new[] { original.Key, code, expected }), false);
        }
    }
}

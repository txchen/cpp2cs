namespace Cpp2Cs;

static class BoolTailParity
{
    record Tail(TruthArm Guard, bool Early, string Call);

    static Tail? Read(MethodContract body)
    {
        if (!body.CompleteExtent || body.OpaqueHandler || body.Returns.Length != 2 || body.Returns.Any(r => r.Type != "System.Boolean")) return null;
        if (body.Returns.Where(r => r.Value is "0" or "1").ToArray() is not [var early] || body.Returns.Where(r => r.SourceCall.HasValue).ToArray() is not [var computed]) return null;
        if (TruthArms.At(body, early.Site) is not { } guard || TruthArms.At(body, computed.Site) != (guard with { Value = !guard.Value })) return null;
        var call = body.Calls.FirstOrDefault(c => c.Site == computed.SourceCall);
        return call is { Result.Type: "System.Boolean", Candidates: [var target] } && TruthArms.At(body, call.Site) == (guard with { Value = !guard.Value }) ? new(guard, early.Value == "1", target.Split(" slot ", 2)[0]) : null;
    }

    public static Finding[] Compare(MethodContract original, MethodContract candidate)
    {
        if (original.CompleteExtent && candidate.CompleteExtent && !original.OpaqueHandler && !candidate.OpaqueHandler && original.BitTestReturn is { } operands && candidate.Returns is [{ Type: "System.Boolean", Value: { } value }] && (value == $"ceq({operands.Left},{operands.Right})" || value == $"ceq({operands.Right},{operands.Left})"))
        {
            const string bitCode = "TEST_BITAND_VS_CMP_MISMATCH";
            return [new(bitCode, "HIGH", null, "false for (false, false)", "true for (false, false)", Reports.Fingerprint(new[] { original.Key, bitCode, operands.Left, operands.Right }), false)];
        }
        if (Read(original) is not { } before || Read(candidate) is not { } after || before.Guard.Predicate != after.Guard.Predicate || before.Call != after.Call || before.Early == after.Early) return [];
        string? code = before.Guard.Value == after.Guard.Value ? "BOOL_GUARD_POLARITY_MISMATCH" : before.Guard.Value == before.Early && after.Guard.Value == after.Early ? "BOOL_SHORTCIRCUIT_INVERSION" : null;
        if (code == null) return [];
        string Explain(Tail tail) => $"Return {tail.Early} when {tail.Guard.Predicate} is {tail.Guard.Value}; otherwise return {tail.Call}.";
        string expected = Explain(before), actual = Explain(after);
        return [new(code, "HIGH", null, expected, actual, Reports.Fingerprint(new[] { original.Key, code, expected, actual }), false)];
    }
}

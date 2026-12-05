using Iced.Intel;

namespace Cpp2Cs;

static class DispatchParity
{
    public static IEnumerable<Finding> Compare(MethodContract original, CilBody candidate, bool instance)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || candidate.Regions.Length != 0) yield break;
        Register input = instance ? Register.EDX : Register.ECX;
        Finding? Check(string code, int id, int expected)
        {
            if (IntegerPredicate.Evaluate(candidate.Instructions, [id], instance) is not { } result || result.Result == expected) return null;
            string before = $"{id}: {expected}", after = $"{id}: {result.Result}";
            return new(code, "HIGH", null, before, after, Reports.Fingerprint(new[] { original.Key, code, before, after }), false);
        }
        var blocks = original.Blocks.ToDictionary(b => b.Start);
        if (!blocks.TryGetValue(original.Entry, out var block)) yield break;
        if (original.ValueSwitches is [var mask] && original.Blocks.Length == 1 && block.Instructions is [var norm, .., var set, var ret] && norm.Mnemonic == Mnemonic.Lea && norm.MemoryBase == input.GetFullRegister() && norm.MemoryIndex == Register.None && set.IP == mask.Site && mask.Destination == Register.AL && ret.Code == Code.Retnq && original.Returns is [{ Type: "System.Boolean" }])
            foreach (long value in mask.Cases.Where(c => c is >= 2 and <= int.MaxValue))
                if (Check("BITMASK_SWITCH_MISMATCH", (int)value, mask.CaseValue ? 1 : 0) is { } finding) yield return finding;
        Dictionary<int, int> cases = [];
        HashSet<ulong> seen = [];
        while (seen.Add(block.Start) && block.Instructions is [var cmp, var jump] && cmp.Mnemonic == Mnemonic.Cmp && cmp.Op0Kind == OpKind.Register && cmp.Op0Register == input && cmp.Op1Kind is OpKind.Immediate32 or OpKind.Immediate8to32 && jump.Mnemonic is Mnemonic.Je or Mnemonic.Jne)
        {
            int id = (int)cmp.GetImmediate(1);
            if (id < 100 || !blocks.TryGetValue(jump.Mnemonic == Mnemonic.Je ? jump.NearBranchTarget : jump.NextIP, out var arm) || arm.Edges.Length != 0 || original.Returns.FirstOrDefault(r => r.Site == arm.Instructions[^1].IP) is not { Type: "System.Int32", Value: { } text } || !int.TryParse(text, out int value) || !cases.TryAdd(id, value)) yield break;
            if (!blocks.TryGetValue(jump.Mnemonic == Mnemonic.Je ? jump.NextIP : jump.NearBranchTarget, out block)) yield break;
        }
        if (cases.Count >= 4 && block.Edges.Length == 0 && original.Returns.FirstOrDefault(r => r.Site == block.Instructions[^1].IP) is { Value: { } fallback } && int.TryParse(fallback, out int defaultValue))
            foreach (var (id, value) in cases)
                if (value != defaultValue && IntegerPredicate.Evaluate(candidate.Instructions, [id], instance)?.Result == defaultValue && Check("SWITCH_CASE_ID_MISSING", id, value) is { } finding) yield return finding;
    }
}

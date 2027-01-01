using Iced.Intel;

namespace Cpp2Cs;

static class FieldGuardParity
{
    public static int Reverse(int mask) => (mask & 10) | ((mask & 1) << 2) | ((mask & 4) >> 2);

    internal static string? Exit(MethodContract body, ulong target)
    {
        var block = body.Flow.FirstOrDefault(b => b.Start == target);
        if (block is not { Edges.Length: 0, Sites.Length: > 0 }) return null;
        var result = body.Returns.FirstOrDefault(r => r.Site == block.Sites[^1]);
        if (result == null) return null;
        var effects = body.Calls.Where(c => block.Sites.Contains(c.Site) && c.Candidates.Length == 1 && c.Result?.Type == "System.Void").Select(c => CallSite.Signature(c.Candidates[0])).ToArray();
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

    internal static IEnumerable<Finding> EqualitySet(MethodContract native, MethodContract cil, CilBody body, ulong imageBase)
    {
        if (!cil.CompleteExtent || cil.OpaqueHandler) return [];
        return EqualityPairs(native, cil, body, imageBase, cil.FieldTests);
    }

    internal static IEnumerable<Finding> EarlyEqualityExit(MethodContract native, MethodContract cil, CilBody body, ulong imageBase)
    {
        if (body.Regions.Length == 0 || cil.FieldTests.Length == 0 || body.Regions.Any(r => r.Kind == System.Reflection.Metadata.ExceptionRegionKind.Filter) ||
            cil.Unknowns.Any(o => !body.Regions.Any(r => (ulong)r.HandlerOffset == o.Site))) return [];
        int boundary = body.Regions.Min(r => Math.Min(r.TryOffset, r.HandlerOffset));
        var il = body.Instructions;
        foreach (var test in cil.FieldTests)
        {
            int index = Array.FindIndex(il, i => (ulong)i.Offset == test.Site);
            if (index < 3 || index + 2 >= il.Length || il[index + 2].Offset >= boundary ||
                il[index - 3] is not { Op.Name: "ldarg.0" } || il[index - 2].Op.Name != "ldfld" ||
                (ulong)il[index - 2].Offset != test.Read || il[index - 1].Int32Constant == null ||
                il[index] is not { Op.Name: "beq" or "beq.s", Targets: [var next] } ||
                il[index + 1].Op.Name != "ret" || il[index + 2].Offset != next ||
                il.Any(i => i.Targets.Any(t => t <= i.Offset && t < next))) continue;
            if (cil.Fields.Any(f => f.Receiver + "." + f.Field == test.Field && f.Site != test.Read)) continue;
            return EqualityPairs(native, cil, body, imageBase, [test]);
        }
        return [];
    }

    static IEnumerable<Finding> EqualityPairs(MethodContract native, MethodContract cil, CilBody body, ulong imageBase, FieldTest[] tests)
    {
        if (!native.CompleteExtent || tests.Length == 0 || body.Instructions.Any(i => i.Op.Name is "switch" or "calli")) yield break;
        var matched = CilClosure.MatchedSites(native, cil, exactReceiver: true);
        if (cil.Calls.Any(c => c.Candidates.Length != 1 || !matched.Contains(c.Site) && c.Arguments.Any(a => a.Value?.Origin == "this"))) yield break;
        foreach (var block in native.Blocks)
        {
            if (block.Instructions is not [.., { Code: Code.Mov_r32_rm32 } load, { Mnemonic: Mnemonic.Cmp } first,
                    { Mnemonic: Mnemonic.Jne } branch] || first.Op0Register != load.Op0Register || first.Op1Kind is not (OpKind.Immediate8to32 or OpKind.Immediate32) ||
                native.Blocks.FirstOrDefault(b => b.Start == branch.NearBranchTarget) is not { Instructions: [{ Mnemonic: Mnemonic.Cmp } second, { Mnemonic: Mnemonic.Sete } set], Edges: [var join] } ||
                second.Op0Register != load.Op0Register || second.Op1Kind is not (OpKind.Immediate8to32 or OpKind.Immediate32) || set.Op0Kind != OpKind.Register ||
                native.Blocks.FirstOrDefault(b => b.Start == branch.NextIP) is not { Instructions: [{ Code: Code.Mov_r32_imm32, Immediate32: 1 } yes, { Mnemonic: Mnemonic.Jmp }], Edges: [var same] } ||
                yes.Op0Register.GetFullRegister() != set.Op0Register.GetFullRegister() || same.Target != join.Target ||
                native.Blocks.FirstOrDefault(b => b.Start == join.Target) is not { Instructions: [{ Mnemonic: Mnemonic.Test } test, { Mnemonic: Mnemonic.Je or Mnemonic.Jne }] } ||
                test.Op0Register != set.Op0Register || test.Op1Register != set.Op0Register ||
                native.Fields.FirstOrDefault(f => f.Site == load.IP && f.Receiver == "this" && f.StorageType == "System.Int32") is not { } field) continue;
            int kept = unchecked((int)first.GetImmediate(1)), missing = unchecked((int)second.GetImmediate(1));
            string path = field.Receiver + "." + field.Field;
            if (missing is < 2 or > 0x0fffffff || kept == missing ||
                !cil.Fields.Any(f => f.DeclaringType == field.DeclaringType && f.Field == field.Field && f.Type == field.Type && f.Receiver == field.Receiver) ||
                !tests.Any(t => t.Field == path && t.Type == field.Type && t.Constant == kept.ToString()) ||
                cil.FieldTests.Any(t => t.Field == path && t.Type == field.Type && t.Constant == missing.ToString()) ||
                cil.Fields.Any(f => f.Receiver == field.Receiver && f.Field == field.Field && !cil.FieldTests.Any(t => t.Read == f.Site)) ||
                native.FieldTests.Any(t => t.Field == path && t.Constant == missing.ToString())) continue;
            string expected = $"{path}: equality with {kept} or {missing}";
            yield return new("FIELD_ID_COMPARE_MISSING", "HIGH", $"0x{second.IP - imageBase:X8}", expected, $"missing {missing}",
                Reports.Fingerprint(new[] { native.Key, "FIELD_ID_COMPARE_MISSING", expected }), false);
        }
    }

    public static IEnumerable<Finding> Compare(MethodContract original, MethodContract candidate, ulong imageBase)
    {
        if (!original.CompleteExtent || !candidate.CompleteExtent || original.OpaqueHandler || candidate.OpaqueHandler) yield break;
        var compared = candidate.FieldTests.ToLookup(t => (t.Field, t.Type, t.Constant));
        foreach (var group in original.FieldTests.GroupBy(t => (t.Field, t.Type, t.Constant)))
        {
            var test = group.First();
            Finding Difference(string code, string severity, string expected, string actual) => new(code, severity, $"0x{test.Site - imageBase:X8}", $"{test.Field}: {expected}", actual, Reports.Fingerprint(new[] { original.Key, code, test.Field, expected, actual }), false);
            var matches = compared[group.Key];
            bool id = int.TryParse(test.Constant, out int value) && value is >= 2 and <= 0x0fffffff && test.Type is not ("System.Single" or "System.Double");
            if (!matches.Any())
            {
                if (id)
                {
                    var values = candidate.FieldTests.Where(t => t.Field == test.Field && t.Type == test.Type && int.TryParse(t.Constant, out _))
                        .Select(t => t.Constant).Distinct().Order(StringComparer.Ordinal).ToArray();
                    if (values.Length != 0)
                    {
                        yield return Difference("FIELD_ID_COMPARE_MISSING", "HIGH", $"compare with {value}", $"compare with {string.Join(", ", values)}");
                        continue;
                    }
                }
                else if (group.Count() != 1) continue;
                if (candidate.Flow is not [{ Edges.Length: 0 }] || candidate.Predicates.Length != 0 || candidate.Operations.Any(op => op.Operator is not ("add" or "sub" or "mul" or "div")) || candidate.Calls.Any(c => c.Candidates is not [var name] || c.Result?.Type != "System.Void" || !original.Calls.Any(o => o.Candidates.Contains(name)))) continue;
                bool effect = original.Predicates.FirstOrDefault(p => p.Site == test.Site) is { } guard && original.Flow.Where(b => b.Start == guard.Taken || b.Start == guard.Fallthrough).Any(b => original.Calls.Any(c => b.Sites.Contains(c.Site) && c.Result?.Type == "System.Void") || original.Fields.Any(f => b.Sites.Contains(f.Site) && f.Access == OpAccess.Write));
                if (test.Constant == "0" && test.Type is "System.Single" or "System.Double") yield return Difference("FLOAT_ZERO_GUARD_MISSING", effect ? "HIGH" : "MEDIUM", "compare with zero", "no guard");
                else if (id) yield return Difference("FIELD_ID_COMPARE_MISSING", "HIGH", $"compare with {value}", "no guard");
                else if (effect && Snapshot(original, test) == true) yield return Difference("EDGE_GUARD_MISSING", "HIGH", "compare the pre-write value", "no guard");
                continue;
            }
            if (group.Count() != 1 || matches.Count() != 1) continue;
            var peer = matches.Single();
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
        foreach (var finding in CompareThresholdCompares(original, candidate, imageBase))
            yield return finding;
    }

    static bool IsPreWrite(MethodContract body, string fieldName, ulong readSite)
    {
        if (body.Flow.Length == 0) return false;
        var writeSites = body.Fields.Where(f => f.Access == OpAccess.Write && f.Receiver + "." + f.Field == fieldName).Select(f => f.Site).ToHashSet();
        if (writeSites.Count == 0) return false;
        var blocks = body.Flow.ToDictionary(b => b.Start);
        var readBlock = body.Flow.FirstOrDefault(b => b.Sites.Contains(readSite));
        if (readBlock == null) return false;

        // 1. Reject if any write of fieldName can reach readSite (including via sibling branches or loop back edges).
        HashSet<ulong> afterWriteBlocks = [];
        Queue<ulong> writeQueue = new();
        foreach (var block in body.Flow)
        {
            bool sawWrite = false;
            foreach (ulong site in block.Sites)
            {
                if (sawWrite && site == readSite) return false;
                if (writeSites.Contains(site)) sawWrite = true;
            }
            if (sawWrite)
                foreach (var edge in block.Edges)
                    if (blocks.ContainsKey(edge.Target)) writeQueue.Enqueue(edge.Target);
        }
        while (writeQueue.TryDequeue(out ulong start))
        {
            if (!blocks.TryGetValue(start, out var block) || !afterWriteBlocks.Add(start)) continue;
            if (block.Sites.Contains(readSite)) return false;
            foreach (var edge in block.Edges)
                if (blocks.ContainsKey(edge.Target)) writeQueue.Enqueue(edge.Target);
        }

        // 2. Require that at least one write of fieldName is reachable from readSite (not on a disjoint return path).
        bool pastRead = false;
        foreach (ulong site in readBlock.Sites)
        {
            if (pastRead && writeSites.Contains(site)) return true;
            if (site == readSite) pastRead = true;
        }
        HashSet<ulong> fromRead = [];
        Queue<ulong> readQueue = new();
        foreach (var edge in readBlock.Edges)
            if (blocks.ContainsKey(edge.Target)) readQueue.Enqueue(edge.Target);
        while (readQueue.TryDequeue(out ulong start))
        {
            if (!blocks.TryGetValue(start, out var block) || !fromRead.Add(start)) continue;
            if (block.Sites.Any(writeSites.Contains)) return true;
            foreach (var edge in block.Edges)
                if (blocks.ContainsKey(edge.Target)) readQueue.Enqueue(edge.Target);
        }
        return false;
    }

    static IEnumerable<Finding> CompareThresholdCompares(MethodContract original, MethodContract candidate, ulong imageBase)
    {
        if (original.FloatThresholdCompares.Length == 0) yield break;
        static double ScalarValue(FloatThresholdCompare c) => c.Width == 4 ? BitConverter.UInt32BitsToSingle((uint)c.Bits) : BitConverter.UInt64BitsToDouble(c.Bits);
        static bool Near(double a, double b) => Math.Abs(a - b) <= Math.Abs(a) * 0.0001;
        var candWritten = candidate.Fields.Where(f => f.Access == OpAccess.Write).Select(f => f.Receiver + "." + f.Field).ToHashSet(StringComparer.Ordinal);
        foreach (var group in original.FloatThresholdCompares.Where(c => c.Field.StartsWith("this.", StringComparison.Ordinal) && candWritten.Contains(c.Field)).GroupBy(c => (c.Field, c.Width, c.Bits)))
        {
            var preWrites = group.Where(c => IsPreWrite(original, c.Field, c.Read)).ToArray();
            if (preWrites.Length == 0) continue;
            var first = preWrites[0];
            double expected = ScalarValue(first);
            var matching = candidate.FloatThresholdCompares.Where(c => c.Field == first.Field && (first.Width == 4 || c.Width == 8) && Near(expected, ScalarValue(c))).ToArray();
            if (matching.Any(c => IsPreWrite(candidate, c.Field, c.Read))) continue;
            string expectedText = $"{first.Field}: pre-write compare with {first.Text}";
            string actualText = matching.Length == 0 ? "no threshold compare" : "only post-write compare";
            yield return new("FLOAT_THRESHOLD_COMPARE_MISSING", "HIGH", $"0x{first.Site - imageBase:X8}", expectedText, actualText,
                Reports.Fingerprint(new[] { original.Key, "FLOAT_THRESHOLD_COMPARE_MISSING", first.Field, first.Text }), false);
        }
    }
}

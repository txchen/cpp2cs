using Iced.Intel;

namespace Cpp2Cs;

static class EffectParity
{
    public static IEnumerable<Finding> Compare(MethodContract original, MethodContract candidate, ulong imageBase, bool canReuse)
    {
        if (!original.CompleteExtent || !candidate.CompleteExtent || original.OpaqueHandler || candidate.OpaqueHandler) yield break;
        Finding Difference(string code, ulong site, string expected, string actual) => new(code, "HIGH", $"0x{site - imageBase:X8}", expected, actual, Reports.Fingerprint(new[] { original.Key, code, expected, actual }), false);
        if (original.Vectors is [var vector] && original.Calls.SingleOrDefault(c => c.Site == vector.Site) is { Candidates: [var getter] } && candidate.Calls.Where(c => c.Candidates is [var name] && name == getter.Split(" slot ", 2)[0]).ToArray() is [var call] && candidate.Returns is [{ Type: "System.Single", Value: { } returned }])
        {
            string receiver = $"call:{call.Site}";
            if (candidate.Fields.Where(f => f.DeclaringType == call.Result?.Type && f.Receiver == receiver && f.Access == OpAccess.Read && f.Type == "System.Single" && returned == receiver + "." + f.Field).ToArray() is [{ Field: "x" or "y" or "z" } lane] && vector.Axis != lane.Field) yield return Difference("VECTOR_COMPONENT_MISMATCH", vector.Site, vector.Axis, lane.Field);
        }
        if (original.Flow.Length != 1 || candidate.Flow.Length != 1) yield break;
        foreach (var group in original.Fields.Where(f => f.DeclaringType != null && f.Receiver != "?" && !f.Receiver.StartsWith("join:", StringComparison.Ordinal)).GroupBy(f => (f.Receiver, f.DeclaringType, f.Field, f.Access)))
        {
            var field = group.First();
            var peers = candidate.Fields.Where(f => (f.Receiver, f.DeclaringType, f.Field, f.Access) == group.Key).ToArray();
            if (field.Access == OpAccess.Read && group.Count() > 1 && field.DeclaringType != original.Identity.DeclaringType && peers.Length == 1 && !canReuse && !candidate.Calls.Any()) yield return Difference("FIELD_MULTIPLICITY_MISMATCH", field.Site, $"{field.Field}: {group.Count()} reads", "one read");
            if (field.Access != OpAccess.Write || group.Count() != 1 || peers.Length != 1) continue;
            foreach (var clear in original.Calls.Where(c => c.Candidates is [var target] && target.EndsWith("::Clear()->System.Void", StringComparison.Ordinal) && target.Contains("!System.Collections.Generic.", StringComparison.Ordinal)))
            {
                string name = clear.Candidates[0];
                if (original.Calls.Count(c => c.Candidates.Contains(name)) != 1 || candidate.Calls.Where(c => c.Candidates is [var target] && target == name).ToArray() is not [var reset]) continue;
                if ((field.Site < clear.Site) != (peers[0].Site < reset.Site)) yield return Difference("ORDER_MISMATCH", clear.Site, $"{field.Field} {(field.Site < clear.Site ? "before" : "after")} {name}", "reversed");
            }
        }
    }
}

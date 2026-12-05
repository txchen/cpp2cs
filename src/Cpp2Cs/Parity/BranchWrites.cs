using System.Globalization;
using Iced.Intel;

namespace Cpp2Cs;

static class BranchWrites
{
    public static IEnumerable<Finding> Compare(MethodContract original, MethodContract candidate, ulong imageBase)
    {
        if (!original.CompleteExtent || !candidate.CompleteExtent || original.OpaqueHandler || candidate.OpaqueHandler) yield break;
        static bool Known(FieldAccess f, out double value) => double.TryParse(f.Value?.TrimEnd('f', 'd'), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        foreach (var field in original.Fields)
        {
            if (field.Access != OpAccess.Write || field.Receiver != "this" || field.DeclaringType == null || field.Type is not ("System.Single" or "System.Double") || !Known(field, out double expected)) continue;
            var arm = TruthArms.At(original, field.Site);
            if (arm == null) continue;
            bool SameSlot(FieldAccess f) => f.Access == OpAccess.Write && f.DeclaringType == field.DeclaringType && f.Receiver == field.Receiver && f.Field == field.Field && f.Type == field.Type;
            if (original.Fields.Count(f => SameSlot(f) && TruthArms.At(original, f.Site) == arm) != 1) continue;
            if (candidate.Fields.Where(f => SameSlot(f) && TruthArms.At(candidate, f.Site) == arm).ToArray() is not [var peer] || !Known(peer, out double actual) || Math.Abs(expected - actual) <= 0.001) continue;
            const string code = "FLOAT_FIELD_WRITE_MISMATCH";
            string subject = $"{field.DeclaringType}::{field.Field} when {arm.Predicate} is {arm.Value}";
            yield return new(code, "HIGH", $"0x{field.Site - imageBase:X8}", $"{subject}: {field.Value}", peer.Value!, Reports.Fingerprint(new[] { original.Key, code, subject, field.Value!, peer.Value! }), false);
        }
    }
}

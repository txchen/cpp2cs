namespace Cpp2Cs;

static class OpenEvidence
{
    public static IEnumerable<string> For(MethodContract c, bool table, bool provenBody = false)
    {
        if (c.OpaqueHandler) yield return "M3: pair the exception regions.";
        if (!c.CompleteExtent) yield return "M3: check the missing native extent and truncated effects.";
        if (!provenBody)
        {
            if (c.Calls.Length != 0) yield return "M3: reconcile call sites with managed inlining and check argument values.";
            if (table || c.Delegates.Length != 0) yield return "M3: pair the delegate receivers and compare captured state.";
            if (c.Predicates.Length != 0 || c.Switches.Length != 0) yield return "M3: compare reachable arms and their return values.";
            if (c.Fields.Length != 0) yield return "M3: compare the receiver, order and width of each field access.";
            if (c.Vectors.Length != 0) yield return "M3: compare vector consumer lanes.";
            if (c.Literals.Length != 0 || c.Usages.Any(u => u.Usage.Kind == 5)) yield return "M3: compare functional literal uses after guard projection.";
        }
        var unknowns = c.Unknowns.Where(u => !provenBody || u.Reason != "return value" ||
            !c.Returns.Any(r => r.Site == u.Site && r.Value == null));
        foreach (var reason in unknowns.Select(u => u.Reason).Distinct(StringComparer.Ordinal)) yield return reason;
    }
}

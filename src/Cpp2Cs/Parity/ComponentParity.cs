namespace Cpp2Cs;

static class ComponentParity
{
    static string? Lookup(string target)
    {
        int generic = target.IndexOf('<');
        if (generic < 0 || !target.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.", StringComparison.Ordinal)) return null;
        string prefix = target[..generic];
        string method = prefix[(prefix.LastIndexOf("::", StringComparison.Ordinal) + 2)..];
        if (method is not ("GetComponent" or "GetComponentInChildren" or "GetComponentInParent")) return null;
        int start = target.IndexOf('(', generic), end = target.IndexOf("->", generic, StringComparison.Ordinal);
        return start > generic && end > start ? prefix + target[start..end] : null;
    }

    static string? Family(string name) => Lookup(name) != null ? "component lookup" : name.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.Object::Instantiate(", StringComparison.Ordinal) || name.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.Object::Instantiate<", StringComparison.Ordinal) ? "instantiate" : null;

    public static IEnumerable<Finding> Compare(MethodContract original, MethodContract candidate, IReadOnlySet<string> closure, ulong imageBase)
    {
        if (!original.CompleteExtent || !candidate.CompleteExtent || original.OpaqueHandler || candidate.OpaqueHandler) yield break;
        Finding Difference(string code, CallSite call, string expected, string actual) => new(code, "HIGH", $"0x{call.Site - imageBase:X8}", expected, actual, Reports.Fingerprint(new[] { original.Key, code, expected, actual }), false);
        foreach (var call in original.Calls.Where(c => c.Candidates.Length == 1 && c.Result != null))
        {
            string target = call.Candidates[0].Split(" slot ", 2)[0];
            if (closure.Contains(target)) continue;
            if (call.GenericArguments is [var type] && Lookup(target) is { } lookup && original.Calls.Count(c => c.Candidates is [var t] && Lookup(t) == lookup) == 1 && candidate.Calls.Where(c => c.Candidates is [var t] && Lookup(t) == lookup).ToArray() is [{ GenericArguments: [var other] }] && type != other)
                yield return Difference("GENERIC_COMP_MISMATCH", call, type, other);
            if (Family(target) is { } family && original.Calls.Count(c => c.Candidates is [var n] && Family(n) == family) == 1 && candidate.Calls.Where(c => c.Candidates is [var n] && Family(n) == family).ToArray() is [var replacement] && call.GenericArguments.SequenceEqual(replacement.GenericArguments) && replacement.Candidates[0] != target && (family != "instantiate" || call.Arguments.Any(a => a.Type == "UnityEngine.Transform") != replacement.Arguments.Any(a => a.Type == "UnityEngine.Transform")))
                yield return Difference("UNITY_LIFECYCLE_OVERLOAD_MISMATCH", call, target, replacement.Candidates[0]);
            if (target == "UnityEngine.CoreModule.dll!UnityEngine.Events.UnityEvent::AddListener(UnityEngine.Events.UnityAction)->System.Void" && original.Calls.Any(c => c.Candidates is ["UnityEngine.UI.dll!UnityEngine.UI.Button::get_onClick()->UnityEngine.UI.Button+ButtonClickedEvent"]))
                yield return Difference("BUTTON_LISTENER_MISSING", call, target, "absent");
        }
    }
}

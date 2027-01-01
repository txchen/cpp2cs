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

    public static IEnumerable<Finding> Compare(MethodContract original, MethodContract candidate, IReadOnlySet<string> closure, ulong imageBase, bool complete = true, Func<ExpandedBody[]>? expand = null)
    {
        if (!original.CompleteExtent || !candidate.CompleteExtent || original.OpaqueHandler || candidate.OpaqueHandler) yield break;
        const string listener = "UnityEngine.CoreModule.dll!UnityEngine.Events.UnityEvent::AddListener(UnityEngine.Events.UnityAction)->System.Void";
        bool Covered(string? button, string? click)
        {
            bool NeedsBody(CallSite call, bool root)
            {
                string name = call.Candidates[0];
                if (name.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.Events.UnityAction", StringComparison.Ordinal) &&
                    name.EndsWith("::.ctor(System.Object,System.IntPtr)->System.Void", StringComparison.Ordinal)) return false;
                return name.StartsWith(candidate.Identity.Image + "!", StringComparison.Ordinal) ||
                    call.Arguments.Any(a => a.Value?.Origin is "this" or null or "?" || a.Value.Origin == button || a.Value.Origin == click);
            }
            return (complete || expand != null) && CilClosure.CoversHelpers(original, candidate, expand?.Invoke(), NeedsBody,
                c => c.Candidates.Contains(listener));
        }
        Finding Difference(string code, CallSite call, string expected, string actual) => new(code, "HIGH", $"0x{call.Site - imageBase:X8}", expected, actual, Reports.Fingerprint(new[] { original.Key, code, expected, actual }), false);
        foreach (var call in original.Calls.Where(c => c.Candidates.Length == 1 && c.Result != null))
        {
            string target = CallSite.Signature(call.Candidates[0]);
            if (target == listener &&
                call.Arguments.FirstOrDefault(a => a.Role == "receiver")?.Value is { Origin: var origin } &&
                original.Fields.FirstOrDefault(f => !f.IsWrite && f.DeclaringType == "UnityEngine.UI.Button" && f.Field == "m_OnClick" &&
                    f.Type == "UnityEngine.UI.Button+ButtonClickedEvent" && origin == f.Receiver + "." + f.Field) is { } click &&
                original.Fields.Any(f => f.Type == click.DeclaringType && f.Receiver + "." + f.Field == click.Receiver &&
                    candidate.Fields.Any(peer => peer.Receiver == f.Receiver && peer.DeclaringType == f.DeclaringType && peer.Type == f.Type && peer.Field == f.Field)) &&
                !closure.Contains(target))
            {
                if (!candidate.Calls.Any(c => c.Arguments.Any(a => a.Value?.Origin == click.Receiver || a.Value?.Origin == origin) &&
                    c.Candidates is not ["UnityEngine.CoreModule.dll!UnityEngine.Component::get_gameObject()->UnityEngine.GameObject"]) &&
                    Covered(click.Receiver, origin))
                    yield return Difference("BUTTON_LISTENER_MISSING", call, $"{origin}: {target}", "absent");
                continue;
            }
            if (!complete || closure.Contains(target)) continue;
            if (call.GenericArguments is [var type] && Lookup(target) is { } lookup && original.Calls.Count(c => c.Candidates is [var t] && Lookup(t) == lookup) == 1 && candidate.Calls.Where(c => c.Candidates is [var t] && Lookup(t) == lookup).ToArray() is [{ GenericArguments: [var other] }] && type != other)
                yield return Difference("GENERIC_COMP_MISMATCH", call, type, other);
            if (Family(target) is { } family && original.Calls.Count(c => c.Candidates is [var n] && Family(n) == family) == 1 && candidate.Calls.Where(c => c.Candidates is [var n] && Family(n) == family).ToArray() is [var replacement] && call.GenericArguments.SequenceEqual(replacement.GenericArguments) && replacement.Candidates[0] != target && (family != "instantiate" || call.Arguments.Any(a => a.Type == "UnityEngine.Transform") != replacement.Arguments.Any(a => a.Type == "UnityEngine.Transform")))
                yield return Difference("UNITY_LIFECYCLE_OVERLOAD_MISMATCH", call, target, replacement.Candidates[0]);
            if (target == listener && original.Calls.Any(c => c.Candidates is ["UnityEngine.UI.dll!UnityEngine.UI.Button::get_onClick()->UnityEngine.UI.Button+ButtonClickedEvent"]) &&
                Covered(null, null))
                yield return Difference("BUTTON_LISTENER_MISSING", call, target, "absent");
        }
    }
}

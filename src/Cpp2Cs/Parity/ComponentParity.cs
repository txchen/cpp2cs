namespace Cpp2Cs;

static class ComponentParity
{
    internal static string? Operation(string target)
    {
        if (!target.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.", StringComparison.Ordinal)) return null;
        int sep = target.IndexOf("::", StringComparison.Ordinal);
        if (sep < 0 || target[..sep] is not ("UnityEngine.CoreModule.dll!UnityEngine.Component" or
            "UnityEngine.CoreModule.dll!UnityEngine.GameObject")) return null;
        int end = target.IndexOfAny(['<', '('], sep);
        return end > sep && target[(sep + 2)..end] is "GetComponent" or "GetComponentInChildren" or
            "GetComponentInParent" or "GetComponents" or "GetComponentsInChildren" or "TryGetComponent" or "AddComponent"
            ? target[..end] : null;
    }

    static string? Lookup(string target)
    {
        if (Operation(target) is not string operation || target[operation.Length] != '<') return null;
        int start = target.IndexOf('('), end = target.IndexOf("->", StringComparison.Ordinal);
        if (start <= operation.Length + 2 || end <= start || target[start - 1] != '>') return null;
        string type = target[(operation.Length + 1)..(start - 1)];
        return operation + target[start..end].Replace("<" + type + ">", "<T>", StringComparison.Ordinal)
            .Replace("(" + type + "&)", "(T&)", StringComparison.Ordinal);
    }

    static string Normalize(string type) => type.StartsWith("UnityEngine.Experimental.Rendering.Universal.", StringComparison.Ordinal)
        ? "UnityEngine.Rendering.Universal." + type["UnityEngine.Experimental.Rendering.Universal.".Length..] : type;

    static IEnumerable<(CallSite Site, string Expected, string Actual)> Differences(MethodContract original, MethodContract candidate, IReadOnlySet<string> closure)
    {
        if (!original.Calls.Any(c => c.Candidates is [var name] && Operation(name) != null)) yield break;
        var native = original.Calls.Where(c => !c.IsRuntimeHelper).ToArray();
        if (native.Any(c => c.Candidates.Length == 0) || candidate.Calls.Any(c => c.Candidates.Length != 1)) yield break;
        static string? Key(CallSite c) => c.Candidates is [var name] ? Lookup(CallSite.Signature(name)) : null;
        static bool Closed(CallSite c) => c.Result != null && c.GenericArguments is [{ Length: > 0 } type] &&
            type.IndexOfAny(['!', '?']) < 0 && c.Candidates[0].Contains("<" + type + ">(", StringComparison.Ordinal);
        foreach (var group in native.GroupBy(Key))
        {
            if (group.Key == null) continue;
            var left = group.ToArray();
            var right = candidate.Calls.Where(c => Key(c) == group.Key).ToArray();
            if (right.Length == 0 || !left.All(Closed) || !right.All(Closed)) continue;
            string? operation = Operation(left[0].Candidates[0]);
            if (native.Any(c => (c.Candidates.Length != 1 || c.Result == null || Key(c) == null) &&
                c.Candidates.Any(n => Operation(n) == operation))) continue;
            if (closure.Any(n => Lookup(n) == group.Key && !right.Any(c => c.Candidates[0] == n))) continue;
            string Type(CallSite c) => Normalize(c.GenericArguments[0]);
            var expected = left.Select(Type).Order(StringComparer.Ordinal).ToArray();
            var actual = right.Select(Type).Order(StringComparer.Ordinal).ToArray();
            if (expected.SequenceEqual(actual)) continue;
            if (left.Length != right.Length && (!expected.Except(actual).Any() || !actual.Except(expected).Any())) continue;
            var counts = actual.CountBy(t => t).ToDictionary();
            var deficit = expected.CountBy(t => t).First(pair => pair.Value > counts.GetValueOrDefault(pair.Key));
            var site = left.First(c => Type(c) == deficit.Key);
            if (left.Length == 1 && right.Length == 1)
                yield return (site, left[0].GenericArguments[0], right[0].GenericArguments[0]);
            else
                yield return (site, $"{group.Key}: [{string.Join(", ", expected)}]", $"[{string.Join(", ", actual)}]");
        }
    }

    internal static bool Migrated(string target, IReadOnlySet<string> calls)
    {
        if (Lookup(target) == null) return false;
        string updated = target.Replace("UnityEngine.Experimental.Rendering.Universal.", "UnityEngine.Rendering.Universal.", StringComparison.Ordinal);
        return target != updated && calls.Contains(updated);
    }

    static string? Family(string name)
    {
        if (Lookup(name) != null && (name.Contains("::GetComponent<", StringComparison.Ordinal) ||
            name.Contains("::GetComponentInChildren<", StringComparison.Ordinal) ||
            name.Contains("::GetComponentInParent<", StringComparison.Ordinal))) return "component lookup";
        return name.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.Object::Instantiate(", StringComparison.Ordinal) ||
            name.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.Object::Instantiate<", StringComparison.Ordinal) ? "instantiate" : null;
    }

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
        if (complete)
            foreach (var (site, expected, actual) in Differences(original, candidate, closure))
                yield return Difference("GENERIC_COMP_MISMATCH", site, expected, actual);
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
            if (Family(target) is { } family && original.Calls.Count(c => c.Candidates is [var n] && Family(n) == family) == 1 && candidate.Calls.Where(c => c.Candidates is [var n] && Family(n) == family).ToArray() is [var replacement] && call.GenericArguments.SequenceEqual(replacement.GenericArguments) && replacement.Candidates[0] != target && (family != "instantiate" || call.Arguments.Any(a => a.Type == "UnityEngine.Transform") != replacement.Arguments.Any(a => a.Type == "UnityEngine.Transform")))
                yield return Difference("UNITY_LIFECYCLE_OVERLOAD_MISMATCH", call, target, replacement.Candidates[0]);
            if (target == listener && original.Calls.Any(c => c.Candidates is ["UnityEngine.UI.dll!UnityEngine.UI.Button::get_onClick()->UnityEngine.UI.Button+ButtonClickedEvent"]) &&
                Covered(null, null))
                yield return Difference("BUTTON_LISTENER_MISSING", call, target, "absent");
        }
    }
}

using Iced.Intel;

namespace Cpp2Cs;

static class ValueOriginParity
{
    internal static string? Target(CallSite call) =>
        !call.IsRuntimeHelper && call.Candidates is [var name] ? CallSite.Signature(name) : null;

    internal static CallSite? Producer(MethodContract body, string origin) =>
        body.Calls.FirstOrDefault(c => origin == $"result:{c.Site:X}" || origin == $"call:{c.Site}");

    internal static string? Root(MethodContract body, string origin)
    {
        if (origin == "this" || origin.StartsWith("arg", StringComparison.Ordinal) && origin.Length > 3 &&
            origin.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0) return origin;
        if (!origin.StartsWith("this.", StringComparison.Ordinal) && !origin.StartsWith("static.", StringComparison.Ordinal)) return null;
        var fields = body.Fields.Where(f => f.Receiver is "this" or "static" && origin == f.Receiver + "." + f.Field).ToArray();
        if (fields.Length == 0 || fields.Any(f => f.Access != OpAccess.Read || f.DeclaringType == null ||
            f.DeclaringType.Contains('<') || f.Field.Contains('<')) ||
            fields.Select(f => (f.DeclaringType, f.Type)).Distinct().Count() != 1) return null;
        return $"{origin} ({fields[0].DeclaringType}:{fields[0].Type})";
    }

    internal static string? Path(MethodContract body, FrameValue? value, int depth = 0, bool ordered = false)
    {
        if (value == null || depth > 4) return null;
        if (value.Kind == "parameter") return Root(body, value.Text);
        if (value.Kind is not ("receiver" or "result" or "scalar field")) return null;
        if (Root(body, value.Origin) is string root) return root;
        var producer = Producer(body, value.Origin);
        if (producer == null || Target(producer) is not string name || name.Contains("::.ctor(", StringComparison.Ordinal) ||
            producer.GenericArguments.Length != 0 && !(ordered && producer.GenericDefinition != null &&
                name.Contains($"<{string.Join(',', producer.GenericArguments)}>::", StringComparison.Ordinal)) ||
            ordered && (producer.Dispatch != null || producer.Result == null) || body.Calls.Any(c => c.Candidates.Length > 1 && c.Candidates.Any(n => CallSite.Signature(n) == name))) return null;
        List<string> inputs = [];
        foreach (var arg in producer.Arguments.Where(a => a.Role != "result"))
        {
            string? input = arg.Value is { Kind: "usage", Text: var text } && arg.Type == "System.String"
                ? System.Text.Json.JsonSerializer.Serialize(text)
                : ordered && arg.Value is { Kind: "integer" } literal && IntegralValue.Read(arg.Type, literal.Text) is decimal number
                    ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : Path(body, arg.Value, depth + 1, ordered);
            if (input == null) return null;
            inputs.Add(input);
        }
        return $"{name} [{string.Join(", ", inputs)}]";
    }

    internal static Finding Difference(MethodContract body, ulong imageBase, ulong site, string code, string expected, string actual) =>
        new(code, "HIGH", $"0x{site - imageBase:X}", expected, actual,
            Reports.Fingerprint(new[] { body.Key, code, expected, actual }), false);

    internal static Finding? Compare(MethodContract native, MethodContract cil, ulong imageBase, Action<string>? compared = null)
    {
        const string code = "VALUE_ORIGIN_PATH_MISMATCH";
        if (!native.CompleteExtent || !cil.CompleteExtent || native.OpaqueHandler || cil.OpaqueHandler ||
            native.Calls.Length == 0 || cil.Calls.Length == 0 || native.Identity.DeclaringType.Contains('<') ||
            cil.Identity.DeclaringType.Contains('<') || ControlFlow.HasCycle(native.Flow) || ControlFlow.HasCycle(cil.Flow)) return null;
        var left = native.Calls.ToLookup(Target);
        var right = cil.Calls.ToLookup(Target);
        if (right.Contains(null) || left[null].Any(c => !c.IsRuntimeHelper && c.Candidates.Length == 0)) return null;
        foreach (var group in left)
        {
            if (group.Key is not string target || target.Contains("::op_", StringComparison.Ordinal) ||
                target.Contains("::Equals(", StringComparison.Ordinal) || target.Contains("::ReferenceEquals(", StringComparison.Ordinal) ||
                target.Contains("::.ctor(", StringComparison.Ordinal) || target.Contains("::get_", StringComparison.Ordinal) ||
                left[null].Any(c => c.Candidates.Any(n => CallSite.Signature(n) == target)) ||
                group.Count() != right[target].Count()) continue;
            var ordered = group.Count() == 1 ? group.ToArray() : TruthArms.UnavoidableOrder(native, [.. group]);
            var peers = group.Count() == 1 ? right[target].ToArray() : TruthArms.UnavoidableOrder(cil, [.. right[target]]);
            if (ordered == null || peers == null) continue;
            foreach (var (call, peer) in ordered.Zip(peers))
            {
                var args = call.Arguments.Where(a => a.Role != "result").ToArray();
                if (args.Length == 0 || args.Length != peer.Arguments.Length ||
                    args.Zip(peer.Arguments).Any(p => (p.First.Role == "receiver") != (p.Second.Role == "receiver") ||
                        p.First.Role != "receiver" && p.First.Type != p.Second.Type)) continue;
                if (group.Count() > 1 && !args.Zip(peer.Arguments).Any(p => p.First.Value is { Kind: "usage" } literal &&
                    p.First.Type == "System.String" && p.Second.Value is { Kind: "usage" } v && literal.Text == v.Text)) continue;
                List<(int Slot, string Before, string After)> differences = [];
                for (int i = 0; i < args.Length; i++)
                {
                    if (Path(native, args[i].Value) is not string a || Path(cil, peer.Arguments[i].Value) is not string b) continue;
                    compared?.Invoke(code);
                    if (a != b) differences.Add((i, a, b));
                }
                if (differences is not [var change]) continue;
                int slot = change.Slot;
                string label = args[slot].Role == "receiver" ? "receiver" : $"argument {slot - (args[0].Role == "receiver" ? 1 : 0)}";
                bool resultA = args[slot].Value is { } original && Producer(native, original.Origin) != null;
                bool resultB = peer.Arguments[slot].Value is { } actual && Producer(cil, actual.Origin) != null;
                if (resultA || resultB)
                {
                    if (resultA == resultB) continue;
                    var body = resultA ? native : cil;
                    var receiver = resultA ? args[slot] : peer.Arguments[slot];
                    if (Producer(body, receiver.Value!.Origin) is not { } parent || Target(parent) is not string producer) continue;
                    if (producer == target)
                    {
                        if (group.Count() < 2 || parent.Arguments.FirstOrDefault(a => a.Role == "receiver") is not { } root ||
                            Path(body, root.Value) != (resultA ? change.After : change.Before)) continue;
                    }
                    else
                    {
                        if (group.Count() != 1 || args.Length != 1 || producer.Contains("::get_", StringComparison.Ordinal) ||
                            left[producer].ToArray() is not [var first] || right[producer].ToArray() is not [var second] ||
                            first.Site >= call.Site || second.Site >= peer.Site || native.Flow.Length != 1 || cil.Flow.Length != 1 ||
                            Path(native, new("result", producer, Origin: $"result:{first.Site:X}")) !=
                            Path(cil, new("result", producer, Origin: $"call:{second.Site}"))) continue;
                    }
                }
                else if (group.Count() != 1 || !args.Any(a => a.Role == "receiver") && args.Length > 1 ||
                    TruthArms.At(native, call.Site) != TruthArms.At(cil, peer.Site)) continue;
                return Difference(native, imageBase, call.Site, code, $"{target} {label}: {change.Before}", $"{target} {label}: {change.After}");
            }
        }
        return null;
    }
}

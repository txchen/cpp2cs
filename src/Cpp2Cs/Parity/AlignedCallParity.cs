namespace Cpp2Cs;

static class AlignedCallParity
{
    const string UnityObjectImplicitBool = "!UnityEngine.Object::op_Implicit(UnityEngine.Object)->System.Boolean";
    static string? Name(CallSite site) => site.Candidates is [var name] ? ParentingCall.Normalize(CallSite.Signature(name)) : null;
    static bool IsUnityObjectImplicitBool(FrameValue value) =>
        value.Kind == "result" && value.Text.EndsWith(UnityObjectImplicitBool, StringComparison.Ordinal);
    static bool IsEligibleRefArgType(BoundArgument arg) =>
        !arg.IsEnum &&
        arg.Type.Length != 0 &&
        arg.Type != "System.String" &&
        !arg.Type.Contains('[', StringComparison.Ordinal) &&
        !arg.Type.EndsWith('&') &&
        !arg.Type.EndsWith('*') &&
        arg.Type is not (
            "System.Boolean" or "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16" or
            "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Single" or
            "System.Double" or "System.Char" or "System.IntPtr" or "System.UIntPtr" or "System.Decimal" or "System.Void") &&
        !arg.Type.StartsWith("System.Nullable`1<", StringComparison.Ordinal);
    static bool IsProvenNonNullRef(FrameValue value) =>
        value.Kind is "receiver" or "delegate" or "result" or "parameter" or "new" or "field" or "this" &&
        !string.Equals(value.Text, "unknown", StringComparison.Ordinal) &&
        !string.Equals(value.Text, "null", StringComparison.Ordinal);
    internal static bool IsSymmetricNullEquality(string callee, BoundArgument[] parameters)
    {
        if (parameters.Length != 2 || parameters[0].Type != parameters[1].Type) return false;
        if (callee.Contains("::op_Equality(", StringComparison.Ordinal) ||
            callee.Contains("::op_Inequality(", StringComparison.Ordinal))
            return true;
        string bcl = CalleeEquivalence.NormalizeBcl(callee);
        return bcl == "mscorlib.dll!System.Object::Equals(System.Object,System.Object)->System.Boolean" ||
               bcl == "mscorlib.dll!System.Object::ReferenceEquals(System.Object,System.Object)->System.Boolean";
    }

    static bool NearSingle(ulong expected, ulong actual)
    {
        float left = BitConverter.UInt32BitsToSingle((uint)expected), right = BitConverter.UInt32BitsToSingle((uint)actual);
        return float.IsNormal(left) && Math.Abs((double)left - right) <= Math.Abs(left) * 0.0001;
    }

    static string MethodPrefix(string signature)
    {
        string head = CallSite.Signature(signature);
        int paren = head.IndexOf('(');
        if (paren > 0) head = head[..paren];
        int sep = head.IndexOf("::", StringComparison.Ordinal);
        if (sep > 0)
        {
            int lt = head.IndexOf('<', sep + 2);
            if (lt > sep + 2) head = head[..lt];
        }
        return head;
    }

    internal static bool DistinctDirectTargets(MethodContract body, CallSite[] calls, IEnumerable<CallSite> unresolved)
    {
        var instructions = body.Blocks.SelectMany(b => b.Instructions).ToDictionary(i => i.IP);
        return instructions.TryGetValue(calls[0].Site, out var target) && target.FlowControl == Iced.Intel.FlowControl.Call &&
            calls.All(c => instructions.TryGetValue(c.Site, out var op) && op.FlowControl == Iced.Intel.FlowControl.Call &&
                op.NearBranchTarget == target.NearBranchTarget) &&
            unresolved.All(c => instructions.TryGetValue(c.Site, out var op) &&
                op.FlowControl == Iced.Intel.FlowControl.Call && op.NearBranchTarget != target.NearBranchTarget);
    }

    static bool MayAliasUnresolved(CallSite unresolved, string key, string keyPrefix)
    {
        if (unresolved.Candidates.Length == 0) return true;
        foreach (string raw in unresolved.Candidates)
        {
            string normalized = ParentingCall.Normalize(CallSite.Signature(raw));
            if (normalized == key || MethodPrefix(normalized) == keyPrefix)
                return true;
        }
        return false;
    }

    static (string Expected, string Actual)? OffsetDifference(MethodContract original, MethodContract candidate, FrameValue? native, FrameValue? cil)
    {
        if (native == null || cil == null || native.Kind != "index offset" && cil.Kind != "expression") return null;
        string source = native.Origin.Length == 0 ? native.Text : native.Origin;
        int? delta = native.Kind switch
        {
            "parameter" or "scalar field" or "native result" => 0,
            "index offset" when native.Text == "+1" => 1,
            "index offset" when native.Text == "-1" => -1,
            _ => null
        };
        if (delta == null || !CilContract.TryParseIntegerOffset(cil, out string other, out int actual, includeResults: true) ||
            delta == actual || ControlFlow.HasCycle(original.Flow) || ControlFlow.HasCycle(candidate.Flow)) return null;
        if (source.StartsWith("result:", StringComparison.Ordinal))
        {
            var producer = original.Calls.FirstOrDefault(c => source == $"result:{c.Site:X}");
            if (producer?.Result?.Type != "System.Int32" || Name(producer) is not { } name ||
                original.Calls.Count(c => Name(c) == name) != 1 ||
                candidate.Calls.Where(c => Name(c) == name).ToArray() is not [var peer] || other != $"call:{peer.Site}") return null;
            source = name;
        }
        else if (source != other || source.Contains('?') ||
            !(source.StartsWith("arg", StringComparison.Ordinal) || source.StartsWith("this.", StringComparison.Ordinal) ||
              source.StartsWith("static.", StringComparison.Ordinal))) return null;
        else if ((source.StartsWith("this.", StringComparison.Ordinal) || source.StartsWith("static.", StringComparison.Ordinal)) &&
            original.Fields.Concat(candidate.Fields).Any(f => f.IsWrite && f.Receiver + "." + f.Field == source)) return null;
        string Format(int offset) => source + (offset == 0 ? "" : offset > 0 ? " + 1" : " - 1");
        return (Format(delta.Value), Format(actual));
    }

    static (string Slot, string Expected, string Actual)? Swap(MethodContract native, CallSite call, MethodContract cil, CallSite peer)
    {
        if (call.Arguments.Length < 2 || peer.Arguments.Length != 2 ||
            call.Candidates is not [var target] || peer.Candidates is not [var other] ||
            CallSite.Signature(target) != other || peer.Result == null || call.GenericArguments.Length != 0) return null;
        var left = call.Arguments.Where(a => a.Role != "result").ToArray();
        var right = peer.Arguments;
        if (left.Length != 2 || left[0].Type != left[1].Type ||
            left[1].Type != right[1].Type || !IsEligibleRefArgType(left[1])) return null;
        bool instance = left[0].Role == "receiver";
        if (instance != (right[0].Role == "receiver") || !instance && left[0].Type != right[0].Type) return null;
        int sep = other.IndexOf("::", StringComparison.Ordinal), end = other.IndexOf('(');
        if (sep < 0 || end <= sep + 2) return null;
        string method = other[(sep + 2)..end];
        if (method.StartsWith("op_", StringComparison.Ordinal) || method is "Equals" or "ReferenceEquals" or
            "Min" or "Max" or "Dot" or "Angle" or "Approximately" or "SetEquals" or "Overlaps" or "IsTouching" ||
            !instance && method is not ("Compare" or "Subtract" or "Divide" or "Copy" or "Move" or "Transfer")) return null;

        string? Origin(MethodContract body, FrameValue? value, bool managed)
        {
            if (value is not { Origin.Length: > 0, Kind: "receiver" or "result", Bits: 0 }) return null;
            string source = value.Origin;
            if (value.Kind == "receiver" && value.Text == left[0].Type)
            {
                if (source == "this" || source.StartsWith("arg", StringComparison.Ordinal) &&
                    source.Length > 3 && source.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0) return source;
                if (source.StartsWith("this.", StringComparison.Ordinal))
                {
                    var fields = body.Fields.Where(f => f.Receiver == "this" && source == "this." + f.Field).ToArray();
                    if (fields.Any(f => f.IsWrite || f.Type != value.Text) ||
                        fields.Select(f => f.DeclaringType).Distinct().ToArray() is not [string owner]) return null;
                    return owner + ":" + source;
                }
            }
            var producer = body.Calls.FirstOrDefault(c => source == (managed ? $"call:{c.Site}" : $"result:{c.Site:X}"));
            if (producer is not { Candidates: [var name], GenericArguments: [var type], Result: not null } ||
                ComponentParity.Operation(name) == null || !name.Contains("->", StringComparison.Ordinal) || type != left[0].Type || producer.Result.Type != type ||
                value.Text != (managed ? name : type) || body.Calls.Count(c => Name(c) == name) != 1 ||
                body.Calls.Any(c => c.Candidates.Length > 1 && c.Candidates.Any(n => ComponentParity.Operation(n) == ComponentParity.Operation(name)))) return null;
            return name;
        }
        if (Origin(native, left[0].Value, false) is not string a || Origin(native, left[1].Value, false) is not string b ||
            a == b || Origin(cil, right[0].Value, true) != b || Origin(cil, right[1].Value, true) != a ||
            ControlFlow.HasCycle(native.Flow) || ControlFlow.HasCycle(cil.Flow)) return null;
        static string Label(string origin)
        {
            int field = origin.IndexOf(":this.", StringComparison.Ordinal);
            if (field >= 0) return origin[(field + 1)..];
            return ComponentParity.Operation(origin) == null ? origin : origin[(origin.IndexOf("::", StringComparison.Ordinal) + 2)..origin.IndexOf("->", StringComparison.Ordinal)];
        }
        string first = Label(a), second = Label(b);
        if (first == second) return null;
        return (instance ? "receiver, argument 0" : "arguments 0, 1", $"({first}, {second})", $"({second}, {first})");
    }

    static bool AlignedStackCall(MethodContract native, CallSite call, MethodContract cil, CallSite peer)
    {
        var before = TruthArms.At(native, call.Site);
        var after = TruthArms.At(cil, peer.Site);
        if (before == after) return true;
        if (before != null && after != null) return false;
        return (before ?? after)?.Predicate.EndsWith(UnityObjectImplicitBool, StringComparison.Ordinal) == true &&
            call.Arguments.Count(a => a is { Position: >= 4, Type: "System.Boolean", Value: { Kind: "integer", Bits: <= 1 } } &&
                peer.Arguments.Any(b => b.Position == a.Position && b.Type == a.Type && b.Value is { Kind: "integer" } v && v.Bits == a.Value.Bits)) >= 2;
    }

    public static IEnumerable<Finding> Compare(MethodContract original, MethodContract candidate, ulong imageBase, ParityOptions? options = null, MethodContract? root = null)
    {
        if (!original.CompleteExtent || !candidate.CompleteExtent || original.OpaqueHandler || candidate.OpaqueHandler) yield break;
        var left = original.Calls.Where(c => !c.IsRuntimeHelper).ToLookup(Name);
        var right = candidate.Calls.ToLookup(Name);
        if (right.Contains(null)) yield break;
        var unresolvedLeft = left[null].ToArray();
        bool hasStrictUnresolvedLeft = unresolvedLeft.Length != 0;
        HashSet<FrameValue> branchedResults = [.. candidate.StringReads];
        bool IsInlineImplicitBoolArg(FrameValue value) => IsUnityObjectImplicitBool(value) && !branchedResults.Contains(value);
        HashSet<string> implicitArgOrigins = [];
        foreach (var call in candidate.Calls)
            foreach (var arg in call.Arguments)
                if (arg.Role is not ("receiver" or "result") && arg.Type == "System.Boolean" && arg.Value is { } v && IsInlineImplicitBoolArg(v) && v.Origin.Length != 0)
                    implicitArgOrigins.Add(v.Origin);
        var candidateWithoutImplicitArgs = implicitArgOrigins.Count == 0 ? candidate : candidate with { Calls = [.. candidate.Calls.Where(c => !implicitArgOrigins.Contains($"call:{c.Site}"))] };
        foreach (var group in left)
        {
            if (group.Key == null) continue;
            string keyPrefix = MethodPrefix(group.Key);
            bool isClosedGenericStatic = hasStrictUnresolvedLeft && group.Count() == 1 &&
                group.First() is { GenericArguments.Length: > 0 } single &&
                !single.Arguments.Any(a => a.Role == "receiver") &&
                original.Usages.Count(u => u.Usage.Kind == 6 && u.Usage.Value.StartsWith(group.Key + " ", StringComparison.Ordinal)) <= 1;
            bool MayAlias(CallSite unresolved) => !(isClosedGenericStatic && unresolved.Candidates.Length == 0) &&
                MayAliasUnresolved(unresolved, group.Key, keyPrefix);
            bool aliases = unresolvedLeft.Any(MayAlias);
            if (group.Count() == 1 && group.First() is { Result: not null } singleCall &&
                singleCall.Arguments.Any(a => a is { Position: >= 4, Type: "System.Single", Value: { Kind: "scalar", Bits: 0 } }) &&
                !singleCall.Arguments.Any(a => a.Role == "result") &&
                right[group.Key].ToArray() is [var singlePeer] &&
                singleCall.Arguments.Where(a => a.Role != "receiver").Select(a => (a.Position, a.Type))
                    .SequenceEqual(singlePeer.Arguments.Where(a => a.Role != "receiver").Select(a => (a.Position, a.Type))) &&
                (!aliases || !unresolvedLeft.Any(c => c.Candidates.Length != 0 && MayAlias(c)) &&
                    DistinctDirectTargets(original, [singleCall], unresolvedLeft.Where(MayAlias))) &&
                AlignedStackCall(original, singleCall, candidate, singlePeer))
            {
                foreach (var slot in singleCall.Arguments.Where(a => a is { Position: >= 4, Type: "System.Single", Value: { Kind: "scalar", Bits: 0 } }))
                {
                    if (singlePeer.Arguments.FirstOrDefault(a => a.Position == slot.Position && a.Type == slot.Type)?.Value is not
                        { Kind: "scalar field", Origin: var origin, Bits: var read } ||
                        !candidate.Fields.Any(f => f.Site == read && !f.IsWrite && f.Type == slot.Type && f.Receiver + "." + f.Field == origin)) continue;
                    string expected = $"{group.Key} slot {slot.Position}: 0f";
                    yield return new("CALL_FLOAT_ARG_MISMATCH", "HIGH", $"0x{singleCall.Site - imageBase:X8}", expected, origin,
                        Reports.Fingerprint(new[] { original.Key, "CALL_FLOAT_ARG_MISMATCH", expected, origin }), false);
                }
            }
            bool allowOnlyEnumCheck = false;
            CallSite[]? normalOrder = null;
            if (hasStrictUnresolvedLeft)
            {
                if (aliases)
                {
                    if (group.Count() < 2 || group.Any(c => c.Slot != null || c.Result == null) ||
                        !group.First().Arguments.Any(a => a.IsEnum)) continue;
                    normalOrder = TruthArms.NormalOrder(original, [.. group], original.Entry);
                    if (normalOrder == null || !DistinctDirectTargets(original, normalOrder, unresolvedLeft)) continue;
                }
                allowOnlyEnumCheck = true;
            }
            foreach (var before in group)
            {
                if (before.Result == null) continue;
                var peers = right[group.Key].ToArray();
                if (peers.Length == 0) continue;
                var arm = TruthArms.At(original, before.Site);
                var candidateForArm = arm?.Predicate.EndsWith(UnityObjectImplicitBool, StringComparison.Ordinal) == true ? candidateWithoutImplicitArgs : candidate;
                int? occurrence = null;
                if (group.Count() != 1 || peers.Length != 1)
                {
                    if (group.Count() == peers.Length && (normalOrder ?? TruthArms.UnavoidableOrder(original, [.. group])) is { } ordered && TruthArms.UnavoidableOrder(candidate, peers) is { } aligned)
                    {
                        occurrence = Array.IndexOf(ordered, before);
                        peers = [aligned[occurrence.Value]];
                    }
                    else
                    {
                        if (arm == null || group.Any(c => TruthArms.At(original, c.Site)?.Predicate != arm.Predicate) || peers.Any(c => TruthArms.At(candidateForArm, c.Site)?.Predicate != arm.Predicate) || group.Count(c => TruthArms.At(original, c.Site) == arm) != 1) continue;
                        peers = [.. peers.Where(c => TruthArms.At(candidateForArm, c.Site) == arm)];
                    }
                }
                if (peers is not [var after]) continue;
                string site = $"0x{before.Site - imageBase:X8}";
                string subject = arm == null ? group.Key : $"{group.Key} when {arm.Predicate} is {(arm.Value ? "true" : "false")}";
                if (occurrence != null) subject += $" call {occurrence.Value + 1}";
                Finding Difference(string code, string slot, string expected, string actual) => new(code, "HIGH", site, $"{subject} {slot}: {expected}", $"{slot}: {actual}", Reports.Fingerprint(new[] { original.Key, code, subject, slot, expected, actual }), false);
                var peerArm = TruthArms.At(candidateForArm, after.Site);
                if (arm != peerArm)
                {
                    if (!allowOnlyEnumCheck && arm != null && peerArm?.Predicate == arm.Predicate && before.Result.Type == "System.Void") yield return Difference("BRANCH_CALL_POLARITY_MISMATCH", arm.Predicate, arm.Value.ToString(), peerArm.Value.ToString());
                    continue;
                }
                if (!aliases && group.Count() == 1 && right[group.Key].Count() == 1 &&
                    (root == null || root.Calls.Contains(after)) && Swap(original, before, root ?? candidate, after) is { } swap)
                    yield return Difference("CALL_ORIGIN_SWAP", swap.Slot, swap.Expected, swap.Actual);
                var receiver = before.Arguments.FirstOrDefault(a => a.Role == "receiver")?.Value;
                var peer = after.Arguments.FirstOrDefault(a => a.Role == "receiver")?.Value;
                bool KnownRoot(string origin) => origin is "this" or "static" || origin.StartsWith("arg", StringComparison.Ordinal) || original.Calls.Any(c => c.Result != null && c.Candidates is [var n] && n.Contains("::get_", StringComparison.Ordinal) && (origin == $"result:{c.Site:X}" || origin == $"call:{c.Site}"));
                if (!allowOnlyEnumCheck && group.Key.Contains("::get_", StringComparison.Ordinal) && receiver is { Kind: "receiver" } && peer is { Kind: "receiver" } && (peer.Origin == "this" || peer.Origin.StartsWith("arg", StringComparison.Ordinal) && !peer.Origin.Contains('.')) && original.Fields.Any(f => f.Access == Iced.Intel.OpAccess.Read && f.DeclaringType != null && f.Receiver + "." + f.Field == receiver.Origin && KnownRoot(f.Receiver)))
                    yield return Difference("INLINED_FOREIGN_FIELD_READ_MISSING", "receiver", receiver.Origin, peer.Origin);
                if (!allowOnlyEnumCheck && group.Key.Contains("!System.Int32::ToString(", StringComparison.Ordinal) &&
                    OffsetDifference(original, candidate, receiver?.IntegerValue, peer?.IntegerValue) is { } number)
                    yield return Difference("CALL_SMALL_INT_ARG_MISMATCH", "receiver", number.Expected, number.Actual);
                static BoundArgument[] Parameters(CallSite call) => [.. call.Arguments.Where(a => a.Role is not ("receiver" or "result")).OrderBy(a => a.Position)];
                var a = Parameters(before);
                var b = Parameters(after);
                if (!a.Select(p => p.Type).SequenceEqual(b.Select(p => p.Type))) continue;
                bool reportedString = false;
                for (int i = 0; i < a.Length; i++)
                {
                    if (a[i].Value is not { } x || b[i].Value is not { } y) continue;
                    if (allowOnlyEnumCheck)
                    {
                        if (a[i].IsEnum && x.Kind == "integer" && y.Kind == "integer" && x.Bits != y.Bits && x.Bits <= 0x0fffffff && x.Bits < 100)
                            yield return Difference("ENUM_ARG_MISMATCH", $"argument {i}", x.Text, y.Text);
                        continue;
                    }
                    if (a[i].Type == "System.Int32" && !a[i].IsEnum && OffsetDifference(original, candidate, x, y) is { } offset)
                        yield return Difference("CALL_SMALL_INT_ARG_MISMATCH", $"argument {i}", offset.Expected, offset.Actual);
                    if (a[i].Type == "System.Boolean" && x.Kind == "integer" && x.Bits <= 1 && IsInlineImplicitBoolArg(y))
                    {
                        yield return Difference("STACK_BOOL_ARG_MISMATCH", $"argument {i}", $"{(x.Bits == 0 ? "false" : "true")} ({x.Bits})", "UnityEngine.Object::op_Implicit(UnityEngine.Object)");
                        continue;
                    }
                    if (IsEligibleRefArgType(a[i]) && y.Kind == "null" && IsProvenNonNullRef(x))
                    {
                        if (IsSymmetricNullEquality(group.Key, a) &&
                            a[1 - i].Value is { Kind: "null" } or { Kind: "integer", Bits: 0 } &&
                            b[1 - i].Value is { } other && IsProvenNonNullRef(other))
                            continue;
                        string expectedRef = x.Origin.Length != 0 ? $"{x.Text} ({x.Origin})" : x.Text;
                        yield return Difference("DROPPED_NULL_REF_ARG", $"argument {i}", expectedRef, "null");
                        continue;
                    }
                    string? code = a[i].Type switch
                    {
                        _ when a[i].IsEnum && x.Kind == "integer" && y.Kind == "integer" && x.Bits != y.Bits && x.Bits <= 0x0fffffff => x.Bits >= 100 ? "CALL_INT_ID_MISSING" : "ENUM_ARG_MISMATCH",
                        "System.Int32" when x.Kind == "integer" && y.Kind == "integer" && (int)x.Bits != (int)y.Bits && x.Bits <= 0x0fffffff => x.Bits >= 100 ? "CALL_INT_ID_MISSING" : "CALL_SMALL_INT_ARG_MISMATCH",
                        "System.Boolean" when x.Kind == "integer" && y.Kind == "integer" && x.Bits <= 1 && y.Bits <= 1 && x.Bits != y.Bits => a[i].Position >= 4 ? "STACK_BOOL_ARG_MISMATCH" : "BOOL_ARG_INVERSION",
                        "System.String" when !reportedString && x.Kind is "usage" or "string" && y.Kind is "usage" or "string" && x.Text.Length != 0 && y.Text.Length != 0 && x.Text != y.Text && (a.Count(p => p.Type == "System.String") == 1 || options?.StringCalls.Contains(group.Key) == true) => "CALL_STRING_ARG_MISMATCH",
                        "System.Single" when x.Kind == "scalar" && y.Kind == "scalar" && x.Bits != y.Bits &&
                            !NearSingle(x.Bits, y.Bits) => "CALL_FLOAT_ARG_MISMATCH",
                        "System.Double" when x.Kind == "scalar" && y.Kind == "scalar" && x.Bits != y.Bits => "CALL_FLOAT_ARG_MISMATCH",
                        _ => null
                    };
                    if (code == "CALL_STRING_ARG_MISMATCH") reportedString = true;
                    if (code != null) yield return Difference(code, $"argument {i}", x.Text, y.Text);
                }
            }
        }
    }
}

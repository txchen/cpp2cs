using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class ExpressionParity
{
    internal static IEnumerable<Finding> OrderedArguments(MethodContract native, MethodContract cil, CilBody decoded,
        PEReader pe, ulong imageBase, Action<string>? compared = null)
    {
        if (!native.CompleteExtent || !cil.CompleteExtent || native.OpaqueHandler || cil.OpaqueHandler ||
            native.Calls.Length == 0 || cil.Calls.Length == 0 || ControlFlow.HasCycle(native.Flow) || ControlFlow.HasCycle(cil.Flow) ||
            native.Calls.Any(c => !c.IsRuntimeHelper && c.Candidates.Length == 0) || cil.Calls.Any(c => Target(c) == null)) yield break;
        var reader = pe.GetMetadataReader();
        var left = native.Calls.ToLookup(Target);
        var right = cil.Calls.ToLookup(Target);
        foreach (var call in native.Calls)
        {
            if (Target(call) is not string target || call.Result == null || call.GenericArguments.Length != 0 || call.Dispatch != null ||
                left[target].Count() != 1 || left[null].Any(c => c.Candidates.Any(n => CallSite.Signature(n) == target)) ||
                right[target].ToArray() is not [var peer] || TruthArms.At(native, call.Site) != TruthArms.At(cil, peer.Site) ||
                target.Contains("::op_", StringComparison.Ordinal) || target.Contains("::.ctor(", StringComparison.Ordinal)) continue;
            var args = call.Arguments.Where(p => p.Role != "result").ToArray();
            var other = peer.Arguments;
            if (args.Length == 0 || args.Length != other.Length || AlignedCallParity.IsSymmetricNullEquality(target, args)) continue;
            int first = args[0].Role == "receiver" ? 1 : 0;
            if ((first == 1) != (other[0].Role == "receiver") || first == 1 &&
                (Path(native, args[0].Value) is not string receiver || Path(cil, other[0].Value) != receiver)) continue;
            if (!args.Skip(first).Select(p => p.Type).SequenceEqual(other.Skip(first).Select(p => p.Type))) continue;
            var instruction = decoded.Instructions.FirstOrDefault(i => (ulong)i.Offset == peer.Site);
            if (instruction == null || instruction.Op.Name is not ("call" or "callvirt")) continue;
            List<(int Index, string Before, string After)> changes = [];
            bool complete = true;
            for (int i = first; i < args.Length; i++)
            {
                int slot = i - first;
                var arg = args[i];
                var value = other[i].Value;
                if (arg.Value is { Kind: "null" } or { Kind: "integer", Bits: 0 } &&
                    ReferenceParameter(reader, instruction.Member, slot))
                {
                    if (value?.Kind == "null") continue;
                    complete = false;
                    if (NonNull(pe, cil, decoded, value) is not string source) continue;
                    const string code = "VALUE_ORIGIN_PATH_MISMATCH";
                    compared?.Invoke(code);
                    string label = $"{target} argument {slot}";
                    yield return Difference(native, imageBase, call.Site, code, $"{label}: null", $"{label}: {source}");
                    continue;
                }
                if (arg.Value is { Kind: "integer" or "scalar" or "usage" } literal && value?.Kind == literal.Kind &&
                    (literal.Kind == "usage" ? literal.Text == value.Text : literal.Bits == value.Bits)) continue;
                string? before = native.Layout?.Sizes.ContainsKey(arg.Type) == true
                    ? Win64StructFlow.Argument(native, call, arg) : Path(native, arg.Value);
                string? after = Path(cil, value);
                if (before == null || after == null || arg.Type.EndsWith('&') || arg.Type.EndsWith('*')) complete = false;
                else if (before != after) changes.Add((slot, before, after));
            }
            if (!complete || changes is not [var a, var b] || a.Before != b.After || a.After != b.Before ||
                args[first + a.Index].Type != args[first + b.Index].Type || instruction.Member.Kind != HandleKind.MethodDefinition ||
                !DistinctRoles(pe, (MethodDefinitionHandle)instruction.Member, a.Index, b.Index)) continue;
            const string swap = "CALL_ORIGIN_SWAP";
            compared?.Invoke(swap);
            yield return Difference(native, imageBase, call.Site, swap,
                $"{target} arguments {a.Index}, {b.Index}: ({a.Before}, {b.Before})", $"({a.After}, {b.After})");
        }
    }

    static Finding? StringPayload(MethodContract native, CallSite call, MethodContract cil, CallSite peer,
        BoundArgument[] args, string target, ulong imageBase, Action<string>? compared)
    {
        const string code = "CALL_STRING_ARG_MISMATCH";
        static bool Proven(MethodContract body, FrameValue value) => body.Usages.Any(u =>
            u.Usage.Kind == 5 && (uint)u.Usage.Index == value.Bits && u.Usage.Value == value.Text);

        if (call.Slot != null || peer.Callvirt || !native.Blocks.Any(block => block.Instructions.Any(i =>
            i.IP == call.Site && i.Code is Iced.Intel.Code.Call_rel32_64 or Iced.Intel.Code.Jmp_rel32_64))) return null;
        bool matched = false;
        int slot = -1;
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            var b = peer.Arguments[i];
            if (!CallEvidence.SameSlot(a, b)) return null;
            if (a.Type == "System.String" && !a.IsImplicit && !b.IsImplicit &&
                a.Value is { Kind: "usage", Text.Length: > 0 } x && b.Value is { Kind: "usage", Text.Length: > 0 } y &&
                Proven(native, x) && Proven(cil, y))
            {
                matched = true;
                if (x.Text != y.Text && slot < 0) slot = i;
            }
            else if (CallEvidence.Input(native, a, a.IsEnum) is not string input ||
                CallEvidence.Input(cil, b, a.IsEnum) != input) return null;
        }
        if (!matched || !CallEvidence.Unambiguous(native, [call], target) ||
            !CallEvidence.OutsideHandlers(native, call.Site) || !CallEvidence.SameArm(native, call, cil, peer) ||
            CallEvidence.Prefix(native, call.Site) == null || CallEvidence.Prefix(cil, peer.Site) == null) return null;
        compared?.Invoke(code);
        if (slot < 0) return null;
        string label = $"{target} argument {slot - (args[0].Role == "receiver" ? 1 : 0)}";
        return Difference(native, imageBase, call.Site, code,
            $"{label}: {CallEvidence.Literal(args[slot], false)}", $"{label}: {CallEvidence.Literal(peer.Arguments[slot], false)}");
    }

    internal static IEnumerable<Finding> OrderedPayloads(MethodContract native, MethodContract cil, CilBody il,
        ulong imageBase, Action<string>? compared = null)
    {
        if (!native.CompleteExtent || native.Calls.Length == 0 || cil.Calls.Length == 0) yield break;
        var left = native.Calls.ToLookup(Target);
        var right = cil.Calls.ToLookup(Target);
        if (right.Contains(null)) yield break;
        foreach (var call in native.Calls)
        {
            if (!CallEvidence.Direct(call) || Target(call) is not string target || left[target].Count() != 1 ||
                right[target].ToArray() is not [var peer] || !CallEvidence.Direct(peer) ||
                !CallEvidence.BeforeHandlers(cil, il, peer.Site)) continue;
            var args = call.Arguments.Where(a => a.Role != "result").ToArray();
            if (args.Length == 0 || args.Length != peer.Arguments.Length) continue;
            if (args.Any(a => a.Type == "System.String" && a.Value?.Kind == "usage") &&
                StringPayload(native, call, cil, peer, args, target, imageBase, compared) is { } text) yield return text;
            if (!args.Zip(peer.Arguments).Any(pair =>
                pair.First.Type == "System.Object[]" && pair.Second.Value?.Kind == "object array" ||
                pair.First.Value is { Kind: "integer" } x && pair.Second.Value is { Kind: "integer" } y && x.Bits != y.Bits)) continue;
            int changed = -1;
            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i];
                var b = peer.Arguments[i];
                if (!CallEvidence.SameSlot(a, b)) { changed = -1; break; }
                if (CallEvidence.Input(native, a, a.IsEnum) is string input &&
                    CallEvidence.Input(cil, b, a.IsEnum) == input) continue;
                if (changed >= 0 || a.IsImplicit || b.IsImplicit ||
                    !(a.Type == "System.Object[]" && b.Value?.Kind == "object array" ||
                      a.Value?.Kind == "integer" && b.Value?.Kind == "integer"))
                {
                    changed = -1;
                    break;
                }
                changed = i;
            }
            if (changed < 0 || !CallEvidence.OutsideHandlers(native, call.Site) || !CallEvidence.Unambiguous(native, [call], target) ||
                !CallEvidence.SameArm(native, call, cil, peer)) continue;
            var original = args[changed];
            var candidate = peer.Arguments[changed];
            string label = $"{target} argument {changed - (args[0].Role == "receiver" ? 1 : 0)}";
            if (original.Type == "System.Object[]")
            {
                if (ArrayInitializerParity.Compare(native, call, original, cil, peer, candidate, label, imageBase, compared) is { } swap)
                    yield return swap;
                continue;
            }
            if (CallEvidence.Literal(original, original.IsEnum) is not string before ||
                CallEvidence.Literal(candidate, original.IsEnum) is not string after || before == after ||
                !CallEvidence.Immediate(native, call, original) || CallEvidence.Prefix(native, call.Site) == null ||
                CallEvidence.Prefix(cil, peer.Site) == null) continue;
            string code = original.Type switch
            {
                "System.Boolean" => "BOOL_ARG_INVERSION",
                _ when original.Value!.Bits is >= 100 and <= 0x0FFFFFFF => "CALL_INT_ID_MISSING",
                _ when original.IsEnum => "ENUM_ARG_MISMATCH",
                _ => "CALL_SMALL_INT_ARG_MISMATCH"
            };
            compared?.Invoke(code);
            yield return Difference(native, imageBase, call.Site, code, $"{label}: {before}", $"{label}: {after}");
        }
    }

    static bool ReferenceParameter(MetadataReader reader, EntityHandle member, int slot)
    {
        var provider = CilContract.ReferenceKind.Instance;
        var signature = member.Kind switch
        {
            HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)member).DecodeSignature(provider, null),
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)member).DecodeMethodSignature(provider, null),
            _ => default
        };
        return !signature.ParameterTypes.IsDefault && slot < signature.ParameterTypes.Length && signature.ParameterTypes[slot];
    }

    static string? NonNull(PEReader pe, MethodContract cil, CilBody decoded, FrameValue? value, bool follow = true)
    {
        if (value is { Kind: "usage" }) return System.Text.Json.JsonSerializer.Serialize(value.Text);
        if (value is { Kind: "receiver", Origin: "this", Bits: 0 }) return "this";
        if (value is not { Kind: "result" } || Producer(cil, value.Origin) is not { } source ||
            decoded.Instructions.FirstOrDefault(i => (ulong)i.Offset == source.Site) is not { } instruction) return null;
        if (instruction.Op.Name == "newobj") return Target(source);
        if (!follow || instruction.Op.Name != "call" || instruction.Member.Kind != HandleKind.MethodDefinition) return null;
        var handle = (MethodDefinitionHandle)instruction.Member;
        var reader = pe.GetMetadataReader();
        var method = reader.GetMethodDefinition(handle);
        if (method.RelativeVirtualAddress == 0 || !method.DecodeSignature(CilContract.ReferenceKind.Instance, null).ReturnType) return null;
        var body = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
        var provider = CilContract.Read(pe, handle, decoded: body);
        return provider.CompleteExtent && provider.Returns.Length > 0 && provider.Returns.All(r =>
            NonNull(pe, provider, body, r.StringValue, false) != null) ? Target(source) : null;
    }

    static bool DistinctRoles(PEReader pe, MethodDefinitionHandle handle, int first, int second)
    {
        var reader = pe.GetMetadataReader();
        var method = reader.GetMethodDefinition(handle);
        if (method.RelativeVirtualAddress == 0 || (method.Attributes & (MethodAttributes.Virtual | MethodAttributes.Final)) == MethodAttributes.Virtual) return false;
        var decoded = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
        if (decoded.Regions.Length != 0 || decoded.Blocks().Any(b => b.Edges.Length > 1) || ManagedFlow(pe, handle, decoded, CilContract.Read(pe, handle, decoded: decoded)) is not { } flow ||
            flow.Facts.Guards.Count != 0) return false;
        string x = $"arg{first}", y = $"arg{second}";
        foreach (var use in Uses(flow.Facts).Values)
        {
            if (use.Sink != "return" && !use.Sink.StartsWith("write this.", StringComparison.Ordinal)) continue;
            if (use.Expression is not { Pure: true } value) continue;
            if (value.Op == "arg" && (value.Name == x || value.Name == y)) return true;
            if (value.Op is "-" or "/" && (value.A?.Text == x && value.B?.Text == y || value.A?.Text == y && value.B?.Text == x)) return true;
        }
        return false;
    }
}

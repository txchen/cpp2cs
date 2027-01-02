using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class ExpressionParity
{
    static bool UnitComparison(Value value) => value is { Op: "compare", Pure: true, A: { } a, B: { } b } &&
        a.Type == b.Type && a.Type is Bool or Int && value.Name == $"mscorlib.dll!{a.Type}::CompareTo({a.Type})->{Int}";

    static Value? PrimaryComparison(Value value)
    {
        if (UnitComparison(value)) return value;
        if (value is not { Op: "+" or "-", A: { } left, B: { } right }) return null;
        bool negative = value.Op == "-";
        if (left.Op == "*")
        {
            (left, right) = (right, left);
            negative = false;
        }
        if (!UnitComparison(left) || right is not { Op: "*", A: { } primary, B: { } scale }) return null;
        if (primary.Op == "number") (primary, scale) = (scale, primary);
        // The secondary result is at most one in magnitude. Leave room for it on both sides.
        if (!UnitComparison(primary) || scale is not { Op: "number", Type: Int } || !int.TryParse(scale.Name, out int weight) ||
            Math.Abs((long)weight) is < 2 or >= int.MaxValue) return null;
        return negative != (weight < 0) ? Node("neg", Int, primary) : primary;
    }

    static bool OppositeOrder(Value left, Value right)
    {
        if (left is { Op: "-", A: { Type: Int } x, B: { Type: Int } y } && right is { Op: "-", A: { } u, B: { } v } &&
            Origin(x) && Origin(y) && x.Op == y.Op && x.Op is "arg" or "field" &&
            (x.Nodes().Last().Name, y.Nodes().Last().Name) is ("arg0", "arg1") or ("arg1", "arg0"))
            return SameProducer(x, v) && SameProducer(y, u);
        return PrimaryComparison(left) is { } a && PrimaryComparison(right) is { } b && Reversed(a, b);
    }

    internal static Finding? RegisteredOrder(MethodContract parent, MethodContract cil, CilBody il, PEReader pe,
        ulong imageBase, Slice? metadata, Func<string, MethodContract?> resolve, Action<string>? compared)
    {
        const string prefix = "mscorlib.dll!System.Comparison`1<";
        if (!parent.CompleteExtent || cil.Delegates.Length < 2) return null;
        var reader = pe.GetMetadataReader();
        var names = new CallNames(reader);
        foreach (var group in cil.Delegates.GroupBy(d => CalleeEquivalence.NormalizeBcl(d.Constructor)))
        {
            if (!group.Key.StartsWith(prefix, StringComparison.Ordinal) || group.Count() < 2) continue;
            var sites = parent.Calls.Where(c => c.Candidates.Any(n => CalleeEquivalence.NormalizeBcl(CallSite.Signature(n)) == group.Key)).ToArray();
            if (sites.Length != group.Count() || cil.Calls.Count(c => Target(c) is string t && CalleeEquivalence.NormalizeBcl(t) == group.Key) != sites.Length) continue;
            MethodContract? common = null;
            foreach (var site in sites)
            {
                if (site is not { Candidates.Length: 1, Arguments: [_, _, { Value: { Kind: "method" or "method pointer" } pointer }] } ||
                    resolve(pointer.Text.Split(" [")[0]) is not { CompleteExtent: true, OpaqueHandler: false, Entry: not 0 } body ||
                    body.Layout == null || body.Flow.Length == 0 || body.Signature.IndexOf('(') <= 0 ||
                    common != null && (common.Entry != body.Entry || !common.Layout!.Inputs.SequenceEqual(body.Layout.Inputs) ||
                        !common.Signature.EndsWith(body.Signature[body.Signature.IndexOf('(')..], StringComparison.Ordinal))) return null;
                common = body;
            }
            // Equal native entries make the comparison independent of sibling numbering.
            if (common == null || NativeFlow(common, Int, false, metadata) is not { } native ||
                native.Facts.Uses.Where(u => u.Sink == "return").ToArray() is not [{ Expression: { Pure: true } expected }] ||
                expected.Nodes().Any(v => v.Op == "arg" && v.Name == "this")) continue;
            foreach (var binding in group)
            {
                int at = Array.FindIndex(il.Instructions, i => (ulong)i.Offset == binding.Site);
                if (!binding.DirectPointer || at < 1 || il.Instructions[at - 1] is not { Op.Name: "ldftn", Member.Kind: HandleKind.MethodDefinition } load ||
                    names.Method(load.Member) != binding.Method) continue;
                var handle = (MethodDefinitionHandle)load.Member;
                var def = reader.GetMethodDefinition(handle);
                if (def.RelativeVirtualAddress == 0 || def.DecodeSignature(names, default) is not { ReturnType: Int, ParameterTypes: [var x, var y] } ||
                    x != y || !group.Key.StartsWith(prefix + x + ">::", StringComparison.Ordinal) ||
                    !common.Signature.EndsWith($"({x},{x})->{Int}", StringComparison.Ordinal)) continue;
                var code = CilBody.Read(pe.GetMethodBody(def.RelativeVirtualAddress), reader);
                if (code.Regions.Length != 0 || ManagedFlow(pe, handle, code, CilContract.Read(pe, handle, decoded: code)) is not { } managed ||
                    managed.Facts.Uses.Where(u => u.Sink == "return").ToArray() is not [{ Expression: { Pure: true } actual }]) continue;
                compared?.Invoke(Direction);
                if (OppositeOrder(expected, actual))
                    return Difference(parent, imageBase, sites.Min(c => c.Site), Direction, $"all registrations: {expected.Text}", $"one registration: {actual.Text}");
            }
        }
        return null;
    }
}

using System.Reflection.Metadata;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class ExpressionParity
{
    const string ReturnConstant = "RETURN_CONST_MISMATCH";

    static bool SameProducer(Value? x, Value? y)
    {
        if (x == null || y == null) return x == y;
        if (x.Op == "number" && y.Op == "number" && x.Type is Int or "System.Byte" && y.Type is Int or "System.Byte")
            return x.Name == y.Name;
        return x.Pure && y.Pure && x.Op == y.Op && x.Type == y.Type && x.Name == y.Name &&
            SameProducer(x.A, y.A) && SameProducer(x.B, y.B);
    }

    static IEnumerable<Guard> ExitGuards(MethodContract body, Flow flow)
    {
        foreach (var guard in flow.Facts.Guards)
            if (guard.Yes != guard.No && guard.Test.Pure) yield return guard;

        // A shared test can consume a different call result on each incoming edge.
        foreach (var call in body.Calls)
        {
            if (call.Result?.Type != Bool || Target(call) == null ||
                !flow.Facts.Calls.ContainsKey(call.Site) ||
                flow.Blocks.Values.FirstOrDefault(b => b.Sites.Contains(call.Site)) is not { Edges: [{ Kind: not "tail call" }] } block ||
                flow.Trace(block.Start)?.Guards is not [{ Test.Pure: true } g] || g.Yes == g.No ||
                !g.Test.Nodes().Any(n => n.Op == "call" && n.Site == call.Site) ||
                flow.Facts.Guards.Any(other => other.Site == g.Site)) continue;
            yield return g;
        }
    }

    static bool ProvenTest(MethodContract body, Value test)
    {
        if (!test.Nodes().Any(v => v.Op is "arg" or "call")) return false;
        foreach (var v in test.Nodes())
        {
            if (v.Type is Float or Double || v.Op is not ("!" or "==" or "!=" or "<" or ">" or "<=" or ">=" or
                "arg" or "number" or "field" or "args" or "literal" or "call")) return false;
            if (v.Op != "call") continue;
            if (body.Calls.Where(c => Target(c) is string name && CalleeEquivalence.NormalizeBcl(name) == v.Name).ToArray()
                is not [{ Dispatch: null, Slot: null } source] || source.Site != v.Site ||
                !CallEvidence.Unambiguous(body, [source], Target(source)!)) return false;
        }
        return true;
    }

    static int? ExitConstant(Facts? arm, string type)
    {
        if (arm is not { Barriers.Count: 0, Stores.Count: 0, Returns.Count: 1, Uses: [{ Sink: "return", Expression: { Op: "number" } value }] } ||
            !int.TryParse(value.Name, out int n)) return null;
        return type == Bool ? n is 0 or 1 ? n : null : value.Type == Int && n is >= sbyte.MinValue and <= sbyte.MaxValue ? n : null;
    }

    static IEnumerable<Finding> LocalChanges(MethodContract native, MethodContract cil, CilBody il, Anchor[] anchors,
        System.Reflection.Metadata.MethodSignature<string> sig, Flow a, Flow b, ulong imageBase, Action<string>? compared)
    {
        if (native.OpaqueHandler && native.TryBlocks.Length == 0 || il.Regions.Any(r => r.Kind != ExceptionRegionKind.Finally) ||
            !cil.CompleteExtent && il.Regions.Length == 0) yield break;
        bool comparator = sig is { ReturnType: Int, ParameterTypes: [var first, var second] } && first == second;
        if (comparator && a.Facts.Uses.Where(u => u.Sink == "return").ToArray() is [{ Expression: { } expected } result] &&
            b.Facts.Uses.Where(u => u.Sink == "return").ToArray() is [{ Expression: { } actual }])
        {
            compared?.Invoke(Direction);
            if (OppositeOrder(expected, actual))
                yield return Difference(native, imageBase, result.Site, Direction, expected.Text, actual.Text);
        }
        foreach (var change in LocalArguments(native, cil, a, b, anchors, imageBase, compared)) yield return change;
        if (sig.ReturnType is not (Bool or Int)) yield break;
        var left = ExitGuards(native, a).ToArray();
        var right = ExitGuards(cil, b).ToArray();
        foreach (var guard in left)
        {
            var inverse = Not(guard.Test);
            bool Match(Guard g) => SameProducer(g.Test, guard.Test) || SameProducer(g.Test, inverse);
            if (right.Where(Match).Take(2).ToArray() is not [var other] || left.Count(Match) != 1 ||
                !CallEvidence.OutsideHandlers(native, guard.Site) || !CallEvidence.BeforeHandlers(cil, il, other.Site) ||
                !ProvenTest(native, guard.Test) || !ProvenTest(cil, other.Test)) continue;
            bool same = SameProducer(guard.Test, other.Test);
            foreach (bool yes in new[] { true, false })
            {
                var before = a.Trace(yes ? guard.Yes : guard.No, fresh: true);
                var after = b.Trace(yes == same ? other.Yes : other.No, fresh: true);
                int? old = ExitConstant(before, sig.ReturnType), current = ExitConstant(after, sig.ReturnType);
                if (old == null && current == null) continue;
                string code = ReturnConstant;
                if (old == null || current == null)
                {
                    var path = old == null ? before : after;
                    var opposite = old == null ? b.Trace(yes == same ? other.No : other.Yes) : a.Trace(yes ? guard.No : guard.Yes);
                    if (path == null || opposite == null || !anchors.Any(p => p.Left.Result?.Type == "System.Void" && SameInputs(p) &&
                        path.Calls.ContainsKey(old == null ? p.Left.Site : p.Right.Site) &&
                        opposite.Calls.ContainsKey(old == null ? p.Right.Site : p.Left.Site))) continue;
                    code = Predicate;
                }
                else if (comparator && old is -1 or 1 && current == -old) code = Direction;
                compared?.Invoke(code);
                if (old == current) continue;
                string Describe(int? n) => $"{guard.Test.Text} = {yes}: " + (n == null ? "continue to call" : $"return {n}");
                yield return Difference(native, imageBase, guard.Site, code, Describe(old), Describe(current));
                break;
            }
        }
    }
}

using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class ExpressionParity
{
    sealed record Induction(Value Index, Value Bound, bool Ascending, HashSet<ulong> Sites);

    static Induction? Traversal(Flow flow)
    {
        if (flow.Inductions is not [var binding]) return null;
        var (index, start, back) = binding;
        ulong header = index.Site;
        bool ascending = start.Op == "number";
        var cycle = flow.Blocks.Values.Where(b => flow.Reaches(header, b.Start) && flow.Reaches(b.Start, header)).ToArray();
        if (cycle.Where(b => b.Edges.Length != 1).ToArray() is not [var test] ||
            test.Start != header && test.Start != back || test.Edges.Length != 2 ||
            flow.Facts.Guards.FirstOrDefault(g => test.Sites.Contains(g.Site)) is not { } guard) return null;
        bool taken = flow.Reaches(guard.Yes, header);
        if (taken == flow.Reaches(guard.No, header)) return null;
        var condition = taken ? guard.Test : Not(guard.Test);
        if (condition is not { A: { } left, B: { } right }) return null;
        bool rotated = test.Start == back;
        var expected = rotated ? Binary(ascending ? "+" : "-", index, Number(1)) : index;
        string op = condition.Op;
        if (right == expected) (left, right, op) = (right, left, Reverse(op));
        if (left != expected || (ascending ? op != "<" : op != ">=" || right != Number(0))) return null;
        var bound = ascending ? right : start.A!;
        if (bound is not { Type: Int, Pure: true } || bound is not ({ Op: "arg" } or { Op: "length", A.Op: "arg" } or
            { Op: "call", A: { A.Op: "arg", B: null } }) || bound.Op == "call" && !bound.Name.Contains("::get_Count()", StringComparison.Ordinal)) return null;
        if (rotated && !flow.Facts.Guards.Any(g => flow.AtEffect(g, header) is { } entry &&
            (entry.Op == ">" && entry.A == bound && entry.B == Number(0) ||
                !ascending && entry.Op == ">=" && entry.A == start && entry.B == Number(0)))) return null;
        return new(index, bound, ascending, [.. cycle.SelectMany(b => b.Sites)]);
    }

    static bool IndexedEffect(Value? first, Value? second, Induction x, Induction y)
    {
        if (first == x.Index && second == y.Index) return true;
        if (first is { Op: "at", A.Op: "arg" } && second is { Op: "at" })
            return first.A == second.A && first.B == x.Index && second.B == y.Index;
        return first is { Op: "call", A: { A.Op: "arg", B: { B: null } left } } &&
            second is { Op: "call", A: { B: { B: null } right } } && first.Name == second.Name &&
            first.Name.StartsWith("mscorlib.dll!System.Collections.Generic.List`1<", StringComparison.Ordinal) &&
            first.Name.Contains(">::get_Item(System.Int32)", StringComparison.Ordinal) &&
            first.A.A == second.A.A && left.A == x.Index && right.A == y.Index;
    }

    static Finding? LoopDirection(MethodContract native, Flow a, Flow b, Anchor[] anchors, ulong imageBase, Action<string>? compared)
    {
        const string code = "COLLECTION_ORDER_MISMATCH";
        if (Traversal(a) is not { } x || Traversal(b) is not { } y || x.Bound.Text != y.Bound.Text || x.Bound.Op != y.Bound.Op) return null;
        foreach (var anchor in anchors)
        {
            if (!x.Sites.Contains(anchor.Left.Site) || !y.Sites.Contains(anchor.Right.Site) ||
                anchor.Left.Result!.Type != "System.Void" || anchor.Name.Contains("::set_", StringComparison.Ordinal)) continue;
            for (int i = 0; i < anchor.Before.Length; i++)
            {
                if (anchor.Right.Arguments[i].Role == "receiver" || !SameInputs(anchor, i)) continue;
                if (!IndexedEffect(anchor.Before[i], anchor.After[i], x, y)) continue;
                compared?.Invoke(code);
                if (x.Ascending == y.Ascending) return null;
                string Order(Induction loop) => loop.Ascending ? $"0 to {loop.Bound.Text} - 1" : $"{loop.Bound.Text} - 1 to 0";
                return Difference(native, imageBase, anchor.Left.Site, code, $"{anchor.Name}: {Order(x)}", $"{anchor.Name}: {Order(y)}");
            }
        }
        return null;
    }
}

using Iced.Intel;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static class VectorRangeParity
{
    const string Code = "PREDICATE_EFFECT_MISMATCH";

    record RangeTest(FloatCut Low, FloatCut High)
    {
        internal bool Contains(double value) =>
            (value > Low.Limit || value == Low.Limit && Low.Outcomes == 6) &&
            (value < High.Limit || value == High.Limit && High.Outcomes == 3);

        public override string ToString() => FormattableString.Invariant(
            $"{Low.Limit:R} {(Low.Outcomes == 6 ? "<=" : "<")} {Low.Key} {(High.Outcomes == 3 ? "<=" : "<")} {High.Limit:R} ({(Low.Width == 8 ? "Double" : "Single")})");
    }

    internal static Finding? Compare(MethodContract native, MethodContract cil, CilBody decoded, ulong imageBase, Action<string>? compared)
    {
        if (!native.CompleteExtent || !cil.CompleteExtent || native.OpaqueHandler || cil.OpaqueHandler ||
            cil.FloatCuts.Length < 2 || native.Predicates.Length < 2) return null;
        var candidates = Ranges(cil, cil.FloatCuts, decoded).ToLookup(r => r.Low.Key);
        if (candidates.Count == 0) return null;
        var cuts = Win64FloatCuts.Read(native);
        foreach (var range in Ranges(native, cuts, null))
        {
            var lo = range.Low;
            var hi = range.High;
            if (lo.Key.Contains('.') && !SameField(native, cil, lo) || candidates[lo.Key].ToArray() is not [var other] || lo.Type != other.Low.Type ||
                cuts.Count(c => c.Key == lo.Key) != 2 || cil.FloatCuts.Count(c => c.Key == lo.Key) != 2) continue;
            bool single = lo.Type == "System.Single";
            double Round(double value) => single ? (float)value : value;
            double a = Round(lo.Limit), b = Round(hi.Limit);
            if (!double.IsFinite(a) || !double.IsFinite(b) || a >= b ||
                a != Round(other.Low.Limit) || b != Round(other.High.Limit)) continue;
            compared?.Invoke(Code);
            if (range.Contains(a) == other.Contains(a) && range.Contains(b) == other.Contains(b)) continue;
            return Difference(native, imageBase, lo.Site, Code, range.ToString(), other.ToString());
        }
        return null;
    }

    static bool SameField(MethodContract native, MethodContract cil, FloatCut cut)
    {
        var parts = cut.Key.Split('.');
        if (parts.Length is not (2 or 3) || parts[0] is not ("this" or "static")) return false;
        var fields = parts.Length == 2 ? native.Fields : native.Layout?.Members.Where(m => m.Name == parts[2] && m.Type == cut.Type)
            .Select(m => m.Field) ?? [];
        if (fields.Where(f => f.Receiver == parts[0] && f.Field == parts[1])
            .DistinctBy(f => (f.DeclaringType, f.Type, f.IsWrite)).ToArray() is not [var field]) return false;
        var matches = cil.Fields.Where(f => f.Receiver == field.Receiver && f.Field == field.Field).ToArray();
        if (matches.Length == 0 || matches.Any(f => f.DeclaringType != field.DeclaringType || f.Type != field.Type) ||
            matches.Count(f => f.IsWrite) != (field.IsWrite ? 1 : 0)) return false;
        if (parts.Length == 2) return field.Type == cut.Type;
        return cil.Fields.Any(f => f.Receiver == parts[0] + "." + parts[1] && f.Field == parts[2] &&
            f.DeclaringType == field.Type && f.Type == cut.Type && !f.IsWrite);
    }

    static IEnumerable<RangeTest> Ranges(MethodContract body, FloatCut[] cuts, CilBody? il)
    {
        var blocks = body.Flow.ToDictionary(b => b.Start);
        var parents = body.Flow.SelectMany(b => b.Edges).CountBy(e => e.Target).ToDictionary();
        foreach (var first in cuts)
        {
            if (body.Predicates.FirstOrDefault(p => p.Site == first.Site) is not { } p) continue;
            foreach (bool taken in new[] { false, true })
            {
                ulong next = taken ? p.Taken : p.Fallthrough, fail = taken ? p.Fallthrough : p.Taken;
                if (next == fail || parents.GetValueOrDefault(next) != 1 || !blocks.TryGetValue(next, out var second) ||
                    cuts.Where(c => second.Sites.Contains(c.Site)).ToArray() is not [var last] ||
                    first.Key != last.Key || first.Type != last.Type || first.Width != last.Width ||
                    body.Calls.Any(c => second.Sites.Contains(c.Site)) || body.Fields.Any(f => f.IsWrite && second.Sites.Contains(f.Site))) continue;
                var a = first with { Outcomes = taken ? first.Outcomes : first.Outcomes ^ 15 };
                int mask;
                if (body.Predicates.FirstOrDefault(x => x.Site == last.Site) is { } q)
                {
                    if ((q.Taken == fail) == (q.Fallthrough == fail)) continue;
                    mask = q.Taken == fail ? last.Outcomes ^ 15 : last.Outcomes;
                }
                else if (il != null && blocks.TryGetValue(fail, out var zero) &&
                    second.Edges is [var pass] && zero.Edges is [var reject] && pass.Target == reject.Target &&
                    BooleanResult(il, zero, null, 0) == 0 &&
                    BooleanResult(il, second, last.Site, 0) is int off && BooleanResult(il, second, last.Site, 1) == 1 - off)
                    mask = off == 0 ? last.Outcomes : last.Outcomes ^ 15;
                else continue;
                var b = last with { Outcomes = mask };
                if (a.Limit > b.Limit) (a, b) = (b, a);
                if (a.Outcomes is 4 or 6 && b.Outcomes is 1 or 3 && a.Limit < b.Limit) yield return new(a, b);
            }
        }
    }

    static int? BooleanResult(CilBody body, ContractBlock block, ulong? comparison, int input)
    {
        Stack<int> stack = [];
        foreach (var i in body.Instructions.Where(i => block.Sites.Contains((ulong)i.Offset)))
        {
            if (comparison != null && (ulong)i.Offset < comparison) continue;
            if ((ulong)i.Offset == comparison) stack.Push(input);
            else if (i.Int32Constant is 0 or 1) stack.Push(i.Int32Constant.Value);
            else if (i.Op.Name == "ceq" && stack.Count >= 2) stack.Push(stack.Pop() == stack.Pop() ? 1 : 0);
            else if (i.Op.Name is not ("br" or "br.s" or "nop")) return null;
        }
        return stack.Count == 1 ? stack.Pop() : null;
    }
}

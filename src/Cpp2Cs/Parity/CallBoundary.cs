using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class ExpressionParity
{
    static Value? BoundRead(FieldAccess read, string receiver)
    {
        string root = receiver.Split('.')[0];
        if (read is not { Access: OpAccess.Read, DeclaringType: not null, Coalesced: false, Type: Float or Double } ||
            root != "this" && !(root.StartsWith("arg", StringComparison.Ordinal) && int.TryParse(root.AsSpan(3), out _))) return null;
        return new("read", read.Type, $"{receiver}.{read.DeclaringType}::{read.Field}", Site: read.Site);
    }

    sealed record BoundPath(Guard Guard, Value Call, Value Read, string Op, bool Unordered, double Low, double High);

    static BoundPath? BoundOperand(MethodContract body, Flow flow, CallSite source)
    {
        var end = body.Flow.FirstOrDefault(b => b.Sites.Contains(source.Site));
        if (end?.Edges.Length != 2) return null;
        BoundPath? result = null;
        var parents = body.Flow.SelectMany(b => b.Edges.Select(e => (e.Target, Block: b))).ToLookup(p => p.Target, p => p.Block);
        var reads = body.Fields.Where(f => f.Type == source.Result!.Type && f.Access == OpAccess.Read).ToLookup(f => f.Site);
        Stack<ContractBlock[]> pending = new([[end]]);
        int budget = 48;
        while (pending.TryPop(out var path))
        {
            if (--budget < 0) return null;
            if (path[0].Sites.Any(reads.Contains) && TryPath(path) is { } match)
            {
                if (result != null) return null;
                result = match;
                continue;
            }
            if (path.Length >= 6) continue;
            foreach (var parent in parents[path[0].Start])
                if (!path.Contains(parent)) pending.Push([parent, .. path]);
        }

        return result;

        BoundPath? TryPath(ContractBlock[] path)
        {
            var facts = flow.Replay(path);
            if (facts.Guards.LastOrDefault() is not { Test: { A: { } x, B: { } y } test } guard ||
                guard.Site != end.Sites[^1] || test.Op is not ("<" or "<=" or ">" or ">=")) return null;
            string op = test.Op;
            if (x.Op == "read") (x, y, op) = (y, x, Reverse(op));
            if (x.Op != "call" || x.Site != source.Site || y.Op != "read" || x.Type != y.Type ||
                !path[0].Sites.Contains(y.Site) || x.Nodes().Any(n => n.Op is not ("call" or "number" or "args") ||
                    n.Op == "call" && n.Site != x.Site)) return null;
            if (path.SelectMany(b => b.Sites).SkipWhile(s => s != y.Site)
                .Any(s => facts.Barriers.Contains(s) && !facts.Calls.ContainsKey(s) || facts.Stores.Any(store => store.Site == s))) return null;
            double low = double.NegativeInfinity, high = double.PositiveInfinity;
            foreach (var (i, block) in path[..^1].Index())
            {
                if (block.Edges.Length == 1) continue;
                if (facts.Guards.FirstOrDefault(g => g.Site == block.Sites[^1]) is not { } branch || branch.Yes == branch.No ||
                    (branch.Yes == path[i + 1].Start ? branch.Test : Not(branch.Test)) is not
                        { A: { } input, B: { Op: "number" } constant } condition || input != y || constant.Type != y.Type ||
                    !double.TryParse(constant.Name, System.Globalization.CultureInfo.InvariantCulture, out double limit) || !double.IsFinite(limit)) return null;
                if (y.Type == Float) limit = (float)limit;
                if (condition.Op is ">" or ">=")
                    low = Math.Max(low, condition.Op == ">=" ? limit : y.Type == Float ? MathF.BitIncrement((float)limit) : Math.BitIncrement(limit));
                else if (condition.Op is "<" or "<=")
                    high = Math.Min(high, condition.Op == "<=" ? limit : y.Type == Float ? MathF.BitDecrement((float)limit) : Math.BitDecrement(limit));
                else return null;
            }
            double next = y.Type == Float ? MathF.BitIncrement((float)low) : Math.BitIncrement(low);
            return next < high ? new(guard, x, y, op, test.Name == "unordered", low, high) : null;
        }
    }

    static bool? Enabled(MethodContract body, Guard guard, ulong site)
    {
        var blocks = body.Flow.ToDictionary(b => b.Start);
        var branch = body.Flow.First(b => b.Sites.Contains(guard.Site));
        bool Reaches(ulong start) => BranchPolarityParity.MayReach(blocks, start, site, branch.Start);
        if (!blocks.ContainsKey(guard.Yes) || !blocks.ContainsKey(guard.No) ||
            !BranchPolarityParity.MayReach(blocks, body.Entry, guard.Site, ulong.MaxValue)) return null;
        bool yes = Reaches(guard.Yes);
        return yes == Reaches(guard.No) || Reaches(body.Entry) ? null : yes;
    }

    internal static Finding? CallBoundary(MethodContract native, MethodContract cil, CilBody il, PEReader pe,
        MethodDefinitionHandle method, ulong imageBase, Action<string>? compared)
    {
        if (!native.CompleteExtent || native.Layout == null || !native.Fields.Any(f => f.Type is Float or Double) ||
            native.OpaqueHandler && native.TryBlocks.Length == 0 || !cil.CompleteExtent && il.Regions.Length == 0 ||
            il.Regions.Any(r => r.Kind == ExceptionRegionKind.Filter) ||
            cil.Unknowns.Any(u => !il.Regions.Any(r => (ulong)r.HandlerOffset == u.Site))) return null;
        static string? Normal(CallSite c) => Target(c) is { } name ? CalleeEquivalence.NormalizeBcl(name) : null;
        var peers = cil.Calls.ToLookup(Normal);
        Flow? a = null, b = null;
        foreach (var source in native.Calls)
        {
            if (source.Result?.Type is not (Float or Double) || !CallEvidence.Direct(source) || Normal(source) is not { } name ||
                !native.Blocks.Any(block => block.Edges.Length == 2 && block.Instructions.Any(i => i.IP == source.Site && i.Code == Code.Call_rel32_64)) ||
                native.Calls.Count(c => c.Candidates.Any(n => CalleeEquivalence.NormalizeBcl(CallSite.Signature(n)) == name)) != 1 ||
                !CallEvidence.Unambiguous(native, [source], Target(source)!) ||
                peers[name].ToArray() is not [var peer] || !CallEvidence.Direct(peer) ||
                !il.Instructions.Any(i => (ulong)i.Offset == peer.Site && i.Op.Name == "call")) continue;
            a ??= NativeFlow(native, "System.Void", false, null, replay: true);
            b ??= ManagedFlow(pe, method, il, cil, replay: true);
            if (a == null || b == null || BoundOperand(native, a, source) is not { } x ||
                BoundOperand(cil, b, peer) is not { } y || x.Call.Text != y.Call.Text ||
                x.Read.Type != y.Read.Type || x.Read.Name != y.Read.Name || x.Low != y.Low || x.High != y.High) continue;
            foreach (var call in native.Calls)
            {
                if (call is not { Result.Type: "System.Void", Dispatch: null, Slot: null } || Normal(call) is not { } target || target.Contains("::.ctor(", StringComparison.Ordinal) ||
                    native.Calls.Count(c => c.Candidates.Any(n => CalleeEquivalence.NormalizeBcl(CallSite.Signature(n)) == target)) != 1 ||
                    !CallEvidence.Unambiguous(native, [call], Target(call)!) ||
                    peers[target].ToArray() is not [var other] || Enabled(native, x.Guard, call.Site) is not bool first ||
                    Enabled(cil, y.Guard, other.Site) is not bool second) continue;
                string before = first ? x.Op : Complement(x.Op), after = second ? y.Op : Complement(y.Op);
                compared?.Invoke(Direction);
                if (before[0] == after[0] && before != after && (first == x.Unordered) == (second == y.Unordered))
                    return Difference(native, imageBase, x.Guard.Site, Direction,
                        $"{x.Call.Text} {before} {x.Read.Text} enables {target}", $"{y.Call.Text} {after} {y.Read.Text} enables {target}");
            }
        }
        return null;
    }
}

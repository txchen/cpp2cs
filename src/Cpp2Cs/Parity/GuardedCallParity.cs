using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class PredicateEffectParity
{
    static CallSite? ArmCall(MethodContract body, Dictionary<ulong, ContractBlock> blocks, Test test, bool yes, string name)
    {
        ulong next = yes ? test.Yes : test.No;
        HashSet<ulong> seen = [];
        while (seen.Add(next) && blocks.TryGetValue(next, out var block))
        {
            foreach (ulong site in block.Sites)
            {
                if (body.Fields.Any(f => f.Site == site && f.IsWrite) || body.ElementWrites.Any(e => e.Site == site)) return null;
                if (body.Calls.FirstOrDefault(c => c.Site == site) is not { } call) continue;
                return Target(call) == name && Never(body, blocks, test, yes ? test.No : test.Yes, site) ? call : null;
            }
            if (block.Edges is [var edge]) next = edge.Target;
            else if (body.Predicates.FirstOrDefault(p => block.Sites.Contains(p.Site)) is
                { IsNullTrap: true, Condition: Iced.Intel.Mnemonic.Je } trap) next = trap.Fallthrough;
            else break;
        }
        return null;
    }

    internal static Finding? GuardedCall(MethodContract native, MethodContract cil, CilBody il, ulong imageBase, Action<string>? compared = null)
    {
        if (!native.CompleteExtent || !cil.CompleteExtent || native.OpaqueHandler || cil.OpaqueHandler ||
            native.Flow.Length > 200 || cil.Flow.Length > 200 || native.Predicates.Length == 0 || cil.Predicates.Length == 0 || native.Calls.Length < 2 || cil.Calls.Length < 2 ||
            native.Calls.Any(c => !c.IsRuntimeHelper && c.Candidates.Length == 0) || cil.Calls.Any(c => Target(c) == null) ||
            ControlFlow.HasCycle(native.Flow) || ControlFlow.HasCycle(cil.Flow)) return null;
        var peers = cil.Calls.ToLookup(Target);
        var targets = native.Calls.GroupBy(Target).Where(g => g.Key != null && g.Count() == 2 && g.All(CallEvidence.Direct) &&
            peers[g.Key].Count() == 2 && peers[g.Key].All(CallEvidence.Direct) && CallEvidence.Unambiguous(native, [.. g], g.Key)).ToArray();
        if (targets.Length == 0) return null;
        var left = native.Flow.ToDictionary(b => b.Start);
        var right = cil.Flow.ToDictionary(b => b.Start);
        var a = Tests(native, null).Concat(BitTests(native)).ToLookup(t => (t.Source, t.Relation));
        var b = Tests(cil, il).Concat(BitTests(cil)).ToLookup(t => (t.Source, t.Relation));
        foreach (var group in a)
        {
            if (group.ToArray() is not [var x] || b[group.Key].ToArray() is not [var y] ||
                CallEvidence.Prefix(native, x.Site) == null || CallEvidence.Prefix(cil, y.Site) == null) continue;
            foreach (var target in targets)
            {
                string name = target.Key!;
                if (ArmCall(native, left, x, true, name) is not { } first || ArmCall(native, left, x, false, name) is not { } second ||
                    ArmCall(cil, right, y, true, name) is not { } third || ArmCall(cil, right, y, false, name) is not { } fourth) continue;
                var rows = new[] { first, second, third, fourth }.Select(c => c.Arguments.Where(p => p.Role != "result").ToArray()).ToArray();
                if (rows.Any(r => r.Length != rows[0].Length)) continue;
                (string Slot, string Yes, string No)? swap = null;
                bool valid = true;
                for (int i = 0; i < rows[0].Length; i++)
                {
                    var arg = rows[0][i];
                    if (rows.Any(r => !CallEvidence.SameSlot(arg, r[i]))) { valid = false; break; }
                    string? Read(int row) => CallEvidence.Input(row < 2 ? native : cil, rows[row][i], arg.IsEnum);
                    if (Read(0) is not string u || Read(1) is not string v || Read(2) is not string w || Read(3) is not string z)
                    { valid = false; break; }
                    if (u == w && v == z)
                    {
                        if (u != v) { valid = false; break; }
                        continue;
                    }
                    bool receiver = arg.Role == "receiver";
                    bool Proven(int row) => receiver
                        ? rows[row][i].Value is { Kind: "receiver", Bits: 0 } value && Root(row < 2 ? native : cil, value.Origin) != null
                        : CallEvidence.Literal(rows[row][i], arg.IsEnum) != null;
                    if (swap != null || u != z || v != w || !Enumerable.Range(0, rows.Length).All(Proven))
                    { valid = false; break; }
                    swap = (receiver ? "receiver" : $"argument {i - (rows[0][0].Role == "receiver" ? 1 : 0)}", u, v);
                }
                if (!valid) continue;
                compared?.Invoke(Code);
                if (swap is { } change)
                    return Difference(native, imageBase, x.Site, Code, $"{x.Source} {x.Relation}: {name} {change.Slot} true={change.Yes}, false={change.No}",
                        $"true={change.No}, false={change.Yes}");
            }
        }
        return null;
    }
}

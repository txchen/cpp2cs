using Iced.Intel;

namespace Cpp2Cs;

static class DictionaryLookup
{
    const string Prefix = "mscorlib.dll!System.Collections.Generic.Dictionary`2<";

    public static bool Matches(string expected, MethodContract native, MethodContract cil, CilBody decoded, Func<ExpandedBody[]> expand)
    {
        expected = CalleeEquivalence.NormalizeBcl(expected);
        if (!expected.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        int end = expected.IndexOf(">::", Prefix.Length, StringComparison.Ordinal);
        if (end < 0) return false;
        string owner = expected[..(end + 1)];
        bool reverse = expected.AsSpan(end + 3).StartsWith("TryGetValue(", StringComparison.Ordinal);
        var single = reverse ? native : cil;
        var pair = reverse ? cil : native;
        if (Calls(single, owner + "::TryGetValue(") is not [var lookup] || lookup.Arguments is not [{ Role: "receiver" }, var key, var output] ||
            !output.Type.EndsWith('&') || output.Value is not { Kind: "buffer" } buffer) return false;
        string value = output.Type[..^1];
        string contains = $"{owner}::ContainsKey({key.Type})->System.Boolean";
        string item = $"{owner}::get_Item({key.Type})->{value}";
        string tryGet = $"{owner}::TryGetValue({key.Type},{value}&)->System.Boolean";
        if (owner != $"{Prefix}{key.Type},{value}>" || owner.AsSpan(Prefix.Length).Contains('!') ||
            (reverse ? expected != tryGet : expected != contains && expected != item) || !Exact(lookup, tryGet) ||
            Calls(pair, tryGet).Length != 0 || Calls(single, contains).Length != 0 || Calls(single, item).Length != 0 ||
            Calls(pair, contains) is not [var test] || !Exact(test, contains) ||
            Calls(pair, item) is not [var fetch] || !Exact(fetch, item) ||
            test.Arguments is not [{ Role: "receiver" }, _] || fetch.Arguments is not [{ Role: "receiver" }, _]) return false;

        for (int i = 0; i < 2; i++)
        {
            var source = Origin(pair, test.Arguments[i].Value);
            if (source == null || source != Origin(pair, fetch.Arguments[i].Value) || source != Origin(single, lookup.Arguments[i].Value)) return false;
        }
        if (Guard(pair, test) is not { } split || Guard(single, lookup) is not { } joined ||
            !GuardedFetch(pair, split, fetch) || DifferentFallback(pair, split, single, joined) ||
            decoded.Instructions.Any(i => i.Op.Name is "starg" or "starg.s" or "ldarga" or "ldarga.s")) return false;
        return reverse ? NativeOutput(native, lookup, joined, buffer) : LocalOutput(cil, decoded, lookup, joined, buffer);

        string? Origin(MethodContract body, FrameValue? argument)
        {
            if (argument == null) return null;
            if (argument.Kind == "integer") return "integer:" + argument.Bits;
            if (argument.Kind == "usage") return "string:" + argument.Text;
            if (argument.Kind is not ("parameter" or "receiver" or "scalar field" or "result")) return null;
            string path = argument.Kind == "parameter" ? argument.Text : argument.Origin;
            var fields = body.Fields;
            if (ReferenceEquals(body, cil) && argument.Kind == "result" && expand().FirstOrDefault(b =>
                b.Path is [var edge] && path == $"call:{edge.Offset}" && b.SmallHelper && b.Contract.Calls.Length == 0 &&
                b.Contract.Fields.Length == 1) is { } getter)
            {
                fields = getter.Contract.Fields;
                path = fields[0].Receiver + "." + fields[0].Field;
            }
            int dot = path.LastIndexOf('.');
            string root = dot < 0 ? path : path[..dot];
            if (root != "this" && !IsArgument(root) && !(root == "static" && dot >= 0)) return null;
            if (dot < 0) return root;
            string field = path[(dot + 1)..];
            var reads = fields.Where(f => !f.IsWrite && f.Receiver == root && f.Field == field)
                .Select(f => (f.DeclaringType, f.Type)).Distinct().ToArray();
            return reads is [(string ownerType, var type)] ? $"{root}:{ownerType}::{field}:{type}" : null;
        }
    }

    static bool IsArgument(string name) => name.StartsWith("arg", StringComparison.Ordinal) &&
        name.Length > 3 && !name.AsSpan(3).ContainsAnyExceptInRange('0', '9');

    static CallSite[] Calls(MethodContract body, string prefix) => [.. body.Calls.Where(c =>
        c.Candidates.Any(name => CalleeEquivalence.NormalizeBcl(name).StartsWith(prefix, StringComparison.Ordinal)))];

    static bool Exact(CallSite site, string name) => site.Result != null && site.Candidates is [var target] &&
        CalleeEquivalence.NormalizeBcl(target) == name;

    static BoolGuardBranch? Guard(MethodContract body, CallSite call)
    {
        if (body.BoolGuardBranches.Where(g => g.Kind == "call" && g.Key == call.Candidates[0]).ToArray() is not [var branch] ||
            branch.TrueTarget == branch.FalseTarget) return null;
        var block = body.Flow.FirstOrDefault(b => b.Sites.Contains(call.Site));
        if (block?.Sites.Length is not >= 2 || block.Sites[^1] != branch.Site ||
            block.Sites[^2] != call.Site && (block.Sites.Length < 3 || block.Sites[^3] != call.Site) ||
            !block.Edges.Any(e => e.Target == branch.TrueTarget) || !block.Edges.Any(e => e.Target == branch.FalseTarget)) return null;
        return BranchPolarityParity.MayReach(body.Flow.ToDictionary(b => b.Start), body.Entry, call.Site, ulong.MaxValue) ? branch : null;
    }

    static bool DifferentFallback(MethodContract pair, BoolGuardBranch split, MethodContract single, BoolGuardBranch joined)
    {
        static long? Constant(MethodContract body, ulong start)
        {
            var miss = body.Flow.FirstOrDefault(b => b.Start == start);
            var result = body.Returns.FirstOrDefault(r => miss?.Sites.Contains(r.Site) == true);
            return long.TryParse(result?.Value, out long value) ? value : null;
        }
        return Constant(pair, split.FalseTarget) is long left && Constant(single, joined.FalseTarget) is long right && left != right;
    }

    static bool GuardedFetch(MethodContract body, BoolGuardBranch guard, CallSite fetch)
    {
        var blocks = body.Flow.ToDictionary(b => b.Start);
        var branch = body.Flow.First(b => b.Sites.Contains(guard.Site));
        if (BranchPolarityParity.MayReach(blocks, body.Entry, fetch.Site, branch.Start) ||
            BranchPolarityParity.MayReach(blocks, guard.FalseTarget, fetch.Site, branch.Start)) return false;
        ulong next = guard.TrueTarget;
        HashSet<ulong> seen = [];
        while (seen.Add(next) && blocks.TryGetValue(next, out var block))
        {
            foreach (ulong site in block.Sites)
            {
                if (site == fetch.Site) return true;
                if (body.Calls.Any(c => c.Site == site) || body.Fields.Any(f => f.Site == site && f.IsWrite)) return false;
            }
            if (block.Edges is [var edge] && edge.Kind != "tail call") next = edge.Target;
            else if (body.Predicates.FirstOrDefault(p => p.Site == block.Sites[^1] && p.IsNullTrap) is { } trap)
                next = trap.Condition == Mnemonic.Je ? trap.Fallthrough : trap.Taken;
            else return false;
        }
        return false;
    }

    static bool LocalOutput(MethodContract body, CilBody decoded, CallSite lookup, BoolGuardBranch guard, FrameValue buffer)
    {
        var ops = decoded.Instructions;
        int at = Array.FindIndex(ops, i => (ulong)i.Offset == lookup.Site);
        if (at < 1 || ops[at - 1].AddressedLocal is not int local || buffer.Origin != $"local{local}" ||
            ops.Count(i => i.AddressedLocal == local) != 1) return false;
        var blocks = body.Flow.ToDictionary(b => b.Start);
        var bySite = ops.ToDictionary(i => (ulong)i.Offset);
        if (!blocks.TryGetValue(guard.TrueTarget, out var hit)) return false;
        var use = hit.Sites.Select(s => bySite[s]).FirstOrDefault(i => i.StoredLocal == local || i.LoadedLocal == local);
        if (use?.LoadedLocal != local) return false;
        int consumer = Array.IndexOf(ops, use) + 1;
        if (consumer >= ops.Length || ops[consumer].Op.Name == "pop") return false;
        var branch = body.Flow.First(b => b.Sites.Contains(guard.Site));
        if (BranchPolarityParity.MayReach(blocks, body.Entry, (ulong)use.Offset, branch.Start)) return false;
        // A miss may assign a fallback to the same local before joining the success path.
        Stack<ulong> pending = new([guard.FalseTarget]);
        HashSet<ulong> seen = [branch.Start];
        while (pending.TryPop(out ulong start))
        {
            if (!seen.Add(start)) continue;
            if (!blocks.TryGetValue(start, out var block)) return false;
            var access = block.Sites.Select(s => bySite[s]).FirstOrDefault(i => i.StoredLocal == local || i.LoadedLocal == local);
            if (access?.LoadedLocal == local) return false;
            if (access == null) foreach (var edge in block.Edges) pending.Push(edge.Target);
        }
        return true;
    }

    static bool NativeOutput(MethodContract native, CallSite lookup, BoolGuardBranch guard, FrameValue buffer)
    {
        if (!buffer.Text.StartsWith("stack[", StringComparison.Ordinal)) return false;
        string origin = $"out:{lookup.Site:X}:1";
        var hit = native.Flow.FirstOrDefault(b => b.Start == guard.TrueTarget);
        if (hit == null) return false;
        var blocks = native.Flow.ToDictionary(b => b.Start);
        var branch = native.Flow.First(b => b.Sites.Contains(guard.Site));
        bool Uses(ulong site) => native.Fields.Any(f => f.Site == site && f.Receiver == origin) ||
            native.Calls.Any(c => c.Site == site && c.Arguments.Any(a => a.Value?.Origin == origin));
        return hit.Sites.Any(Uses) && !BranchPolarityParity.MayReach(blocks, native.Entry, hit.Start, branch.Start) &&
            !native.Flow.SelectMany(b => b.Sites).Any(s => Uses(s) && BranchPolarityParity.MayReach(blocks, guard.FalseTarget, s, branch.Start));
    }
}

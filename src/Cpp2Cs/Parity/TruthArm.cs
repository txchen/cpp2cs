using Iced.Intel;

namespace Cpp2Cs;

record TruthArm(string Predicate, bool Value);

static class TruthArms
{
    public static CallSite[]? NormalOrder(MethodContract body, CallSite[] calls, ulong entry)
    {
        var blocks = body.Flow.ToDictionary(b => b.Start);
        if (ControlFlow.HasCycle(body.Flow) || body.Flow.SelectMany(b => b.Edges).Any(e => !blocks.ContainsKey(e.Target))) return null;
        if (!blocks.ContainsKey(entry)) return null;
        HashSet<ulong> reached = [];
        Stack<ulong> pending = new([entry]);
        while (pending.TryPop(out ulong start))
            if (reached.Add(start))
                foreach (var edge in blocks[start].Edges) pending.Push(edge.Target);

        // A terminal trap cannot contribute a call to a normally returning path.
        foreach (var block in body.Blocks.Where(b => reached.Contains(b.Start) && b.Edges.Length == 0))
        {
            if (block.Instructions is not [.., var last]) return null;
            if (last.FlowControl == FlowControl.Return) pending.Push(block.Start);
            else if (last.Code is not (Code.Int3 or Code.Ud2)) return null;
        }
        var predecessors = body.Flow.SelectMany(b => b.Edges.Select(e => (e.Target, b.Start))).ToLookup(p => p.Target, p => p.Start);
        HashSet<ulong> live = [];
        while (pending.TryPop(out ulong current))
            if (reached.Contains(current) && live.Add(current))
                foreach (ulong parent in predecessors[current]) pending.Push(parent);
        var flow = body.Flow.Where(b => live.Contains(b.Start)).Select(b => b with { Edges = [.. b.Edges.Where(e => live.Contains(e.Target))] });
        return UnavoidableOrder(body with { Entry = entry, Flow = [.. flow] }, calls);
    }

    public static CallSite[]? UnavoidableOrder(MethodContract body, CallSite[] calls)
    {
        var blocks = body.Flow.ToDictionary(b => b.Start);
        var degrees = blocks.Keys.ToDictionary(start => start, _ => 0);
        foreach (var edge in body.Flow.SelectMany(b => b.Edges))
        {
            if (!degrees.ContainsKey(edge.Target)) return null;
            degrees[edge.Target]++;
        }
        if (!degrees.TryGetValue(body.Entry, out int parents) || parents != 0) return null;
        var bySite = calls.ToDictionary(c => c.Site);
        Dictionary<ulong, int> prefixes = new() { [body.Entry] = 0 };
        Queue<ulong> ready = new([body.Entry]);
        List<CallSite> ordered = [];
        int visited = 0;
        while (ready.TryDequeue(out ulong start))
        {
            var block = blocks[start];
            int prefix = prefixes[start];
            visited++;
            foreach (ulong site in block.Sites)
                if (bySite.TryGetValue(site, out var call))
                {
                    if (prefix != ordered.Count) return null;
                    ordered.Add(call); prefix++;
                }
            if (block.Edges.Length == 0 && prefix != calls.Length) return null;
            foreach (var edge in block.Edges)
            {
                if (!prefixes.TryAdd(edge.Target, prefix) && prefixes[edge.Target] != prefix) return null;
                if (--degrees[edge.Target] == 0) ready.Enqueue(edge.Target);
            }
        }
        return visited == blocks.Count && ordered.Count == calls.Length ? [.. ordered] : null;
    }

    public static TruthArm? At(MethodContract body, ulong site)
    {
        if (body.Predicates.Length == 0) return null;
        var blocks = body.Flow.ToDictionary(b => b.Start);
        TruthArm? result = null;
        foreach (var predicate in body.Predicates)
        {
            if (predicate.BoolCall is not { } name || predicate.Condition is not (Mnemonic.Je or Mnemonic.Jne)) continue;
            if (body.Calls.Count(c => c.Candidates is [var target] && target.Split(" slot ", 2)[0] == name) != 1) continue;
            var guard = body.Flow.FirstOrDefault(b => b.Sites.Contains(predicate.Site));
            if (guard == null || guard.Edges.Length != 2 || !guard.Edges.Any(e => e.Target == predicate.Taken) || !guard.Edges.Any(e => e.Target == predicate.Fallthrough)) continue;
            bool? Reach(ulong start, bool stopAtGuard)
            {
                HashSet<ulong> visited = [];
                Stack<ulong> pending = new([start]);
                bool found = false;
                while (pending.TryPop(out ulong address))
                {
                    if (address == guard.Start) { if (stopAtGuard) continue; return null; }
                    if (!blocks.TryGetValue(address, out var block)) return null;
                    if (!visited.Add(address)) continue;
                    found |= block.Sites.Contains(site);
                    foreach (var edge in block.Edges) pending.Push(edge.Target);
                }
                return found;
            }
            if (Reach(body.Entry, true) != false || Reach(predicate.Taken, false) is not bool taken || Reach(predicate.Fallthrough, false) is not bool other || taken == other) continue;
            if (result != null) return null;
            result = new(name, taken == (predicate.Condition == Mnemonic.Jne));
        }
        return result;
    }
}

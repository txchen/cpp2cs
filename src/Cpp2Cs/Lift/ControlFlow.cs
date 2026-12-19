using Iced.Intel;

namespace Cpp2Cs;

record FlowEdge(string Kind, ulong Target, long[] Cases);
record SwitchRange(long Low, int MaximumIndex, ulong Outside);
record BasicBlock(ulong Start, Instruction[] Instructions, FlowEdge[] Edges)
{
    public SwitchRange? Range { get; init; }
}

static class ControlFlow
{
    public static MethodContract Linear(MethodContract contract)
    {
        if (contract.Blocks.Length < 2) return contract;
        var blocks = contract.Blocks.ToDictionary(b => b.Start);
        List<Instruction> ops = [];
        ulong next = contract.Entry;
        while (blocks.Remove(next, out var block))
        {
            ops.AddRange(block.Instructions);
            if (blocks.Count == 0 && block.Edges is [] or [{ Kind: "tail call" }])
                return contract with { Blocks = [new(contract.Entry, [.. ops], block.Edges)] };
            if (block.Edges is not [{ Kind: "next" or "goto" } edge]) break;
            if (block.Instructions is [.., { FlowControl: FlowControl.UnconditionalBranch }]) ops.RemoveAt(ops.Count - 1);
            next = edge.Target;
        }
        return contract;
    }

    public static bool HasCycle(ContractBlock[] blocks)
    {
        var incoming = blocks.ToDictionary(b => b.Start, _ => 0);
        var edges = blocks.ToDictionary(b => b.Start, b => b.Edges.Select(e => e.Target).Where(incoming.ContainsKey).ToArray());
        foreach (var targets in edges.Values)
            foreach (ulong target in targets) incoming[target]++;
        var ready = new Queue<ulong>(incoming.Keys.Where(k => incoming[k] == 0));
        int visited = 0;
        while (ready.TryDequeue(out ulong block))
        {
            visited++;
            foreach (ulong target in edges[block]) if (--incoming[target] == 0) ready.Enqueue(target);
        }
        return visited != blocks.Length;
    }

    public static BasicBlock[] Split(PhysicalMethod body, ulong entry, IReadOnlySet<ulong> entries, Func<ulong, bool>? isTailTarget = null)
    {
        HashSet<ulong> starts = [entry];
        var tables = body.Tables.ToDictionary(t => t.Site);
        foreach (var table in tables.Values)
            starts.UnionWith(table.Targets);
        foreach (var i in body.Instructions)
            if (i.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch)
            {
                starts.Add(i.NearBranchTarget);
                starts.Add(i.NextIP);
            }
        List<BasicBlock> blocks = [];
        for (int start = 0; start < body.Instructions.Length;)
        {
            int end = start;
            while (end + 1 < body.Instructions.Length && body.Instructions[end].FlowControl is FlowControl.Next or FlowControl.Call or FlowControl.IndirectCall
                && body.Instructions[end].NextIP == body.Instructions[end + 1].IP && !starts.Contains(body.Instructions[end + 1].IP)) end++;
            var last = body.Instructions[end];
            FlowEdge Edge(string kind, ulong target) => new(kind, target, []);
            FlowEdge[] edges = last.FlowControl switch
            {
                FlowControl.ConditionalBranch => [Edge("taken", last.NearBranchTarget), Edge("otherwise", last.NextIP)],
                FlowControl.UnconditionalBranch => [Edge(last.NearBranchTarget != entry && (entries.Contains(last.NearBranchTarget) || isTailTarget?.Invoke(last.NearBranchTarget) == true) ? "tail call" : "goto", last.NearBranchTarget)],
                FlowControl.Next or FlowControl.Call or FlowControl.IndirectCall => [Edge("next", last.NextIP)],
                FlowControl.IndirectBranch when body.TailTargets.TryGetValue(last.IP, out ulong tail) => [Edge("tail call", tail)],
                FlowControl.IndirectBranch when tables.TryGetValue(last.IP, out var t) => t.Targets.Select((target, index) => (target, label: t.Low + index)).GroupBy(x => x.target).Select(g => new FlowEdge("case", g.Key, g.Select(x => x.label).ToArray())).ToArray(),
                _ => []
            };
            blocks.Add(new(body.Instructions[start].IP, body.Instructions[start..(end + 1)], edges));
            start = end + 1;
        }
        return blocks.ToArray();
    }
}

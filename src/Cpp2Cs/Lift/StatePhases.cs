namespace Cpp2Cs;

static class StatePhases
{
    public static Dictionary<ulong, string> Classify(MethodContract body, StateDispatch dispatch)
    {
        var blocks = body.Blocks.ToDictionary(b => b.Start);
        Dictionary<ulong, string> phases = [];
        Queue<(ulong Start, string Phase)> work = [];
        foreach (long state in dispatch.OrderedStates) work.Enqueue((dispatch.Entries[state], $"state {state}"));
        foreach (var site in body.CallSites)
            if (site.LandingPad != 0) work.Enqueue((site.LandingPad, "handlers"));
        foreach (var handler in body.TryBlocks.SelectMany(t => t.Handlers)) work.Enqueue((handler.Funclet, "handlers"));
        var entries = dispatch.Entries.Values.ToHashSet();
        foreach (ulong start in dispatch.HeaderBlocks)
        {
            phases[start] = "dispatch";
            if (blocks.TryGetValue(start, out var header))
                foreach (var edge in header.Edges)
                    if (!entries.Contains(edge.Target) && edge.Kind != "tail call") work.Enqueue((edge.Target, "unassigned"));
        }
        while (work.TryDequeue(out var item))
        {
            var (start, phase) = item;
            if (phase == "unassigned" && entries.Contains(start)) continue;
            if (!blocks.TryGetValue(start, out var block)) continue;
            if (phases.TryGetValue(start, out var prior))
            {
                if (prior == phase || prior is "dispatch" or "shared") continue;
                phase = "shared";
            }
            phases[start] = phase;
            foreach (var edge in block.Edges)
                if (edge.Kind != "tail call") work.Enqueue((edge.Target, phase));
        }
        foreach (var block in body.Blocks) phases.TryAdd(block.Start, "unassigned");
        return phases;
    }
}

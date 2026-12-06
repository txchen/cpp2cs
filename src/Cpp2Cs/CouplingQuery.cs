using Iced.Intel;

namespace Cpp2Cs;

static class CouplingQuery
{
    public sealed record ClosureEntry(int Distance, string MethodKey, string CoupledTarget);
    public sealed record CouplingResult(string[] Assemblies, string[] DirectMethods, ClosureEntry[] Closure);

    public static CouplingResult Compute(
        IBinaryImage image,
        Metadata metadata,
        Registration registration,
        RuntimeTypes types,
        SortedSet<string> filters,
        IReadOnlyList<string> prefixes)
    {
        if (prefixes.Count == 0 || prefixes.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Supply a non-empty --coupling prefix.");

        bool Matches(string value) =>
            prefixes.Any(p => value.StartsWith(p, StringComparison.OrdinalIgnoreCase));

        string MethodKey(int m) =>
            $"{metadata.Images[metadata.TypeImages[metadata.Methods[m].Owner]].Name}!0x{metadata.Methods[m].Token:X8}";

        var coupledAssemblies = new SortedSet<string>(StringComparer.Ordinal);
        var directMethods = new Dictionary<int, string>();

        // Build native entry lookup (ordinary methods + generic specializations) and reverse call graph
        var entriesByAddress = Enumerable.Range(0, metadata.Methods.Length)
            .Where(m => registration.Entries[m] != 0)
            .Select(m => (Addr: registration.Entries[m], Method: m))
            .Concat(Enumerable.Range(0, registration.Specs.Length)
                .Where(s => registration.SpecEntries[s] != 0)
                .Select(s => (Addr: registration.SpecEntries[s], Method: registration.Specs[s].Method)))
            .ToLookup(p => p.Addr, p => p.Method);
        var sorted = registration.Entries.Concat(registration.SpecEntries).Where(a => a != 0).Distinct().Order().ToArray();

        // Check assembly references & type/method metadata
        for (int imgIdx = 0; imgIdx < metadata.Images.Length; imgIdx++)
        {
            var img = metadata.Images[imgIdx];
            if (filters.Count != 0 && !filters.Contains(img.Name)) continue;

            var asm = metadata.Assemblies[img.Assembly];
            for (int r = asm.References.Start; r < asm.References.Start + asm.References.Count; r++)
            {
                int refIdx = metadata.ReferencedAssemblies[r];
                if ((uint)refIdx < metadata.Assemblies.Length && Matches(metadata.Assemblies[refIdx].Name))
                    coupledAssemblies.Add(img.Name);
            }
            if (Matches(img.Name) || Matches(asm.Name))
                coupledAssemblies.Add(img.Name);

            for (int t = img.Types.Start; t < img.Types.Start + img.Types.Count; t++)
            {
                var td = metadata.Types[t];
                string typeName = types.Name(t);
                if (Matches(typeName) || (td.Parent >= 0 && Matches(types.Type(td.Parent))))
                    coupledAssemblies.Add(img.Name);

                for (int f = td.Fields.Start; f < td.Fields.Start + td.Fields.Count; f++)
                    if (Matches(types.Type(metadata.Fields[f].Type)))
                        coupledAssemblies.Add(img.Name);

                for (int m = td.Methods.Start; m < td.Methods.Start + td.Methods.Count; m++)
                {
                    var method = metadata.Methods[m];
                    string? hit = null;
                    if (Matches(typeName)) hit = typeName;
                    else if (Matches(types.Type(method.Result))) hit = types.Type(method.Result);
                    else
                    {
                        for (int p = method.Parameters.Start; p < method.Parameters.Start + method.Parameters.Count; p++)
                        {
                            string pt = types.Type(metadata.Parameters[p].Type);
                            if (Matches(pt)) { hit = pt; break; }
                        }
                    }
                    if (hit != null)
                    {
                        coupledAssemblies.Add(img.Name);
                        directMethods.TryAdd(m, hit);
                    }
                }
            }
        }

        // Build reverse call graph and scan native usage slots & calls (ordinary + generic specializations)
        var reverseEdges = new Dictionary<int, HashSet<int>>();
        var traceCache = new Dictionary<ulong, PhysicalMethod>();

        void ScanBody(int m, string imgName, ulong entry)
        {
            if (entry == 0) return;
            if (!traceCache.TryGetValue(entry, out var trace))
                traceCache[entry] = trace = PhysicalMethods.Trace(image, entry, sorted);

            void RecordCallee(ulong target)
            {
                foreach (int callee in entriesByAddress[target])
                {
                    if (callee == m) continue;
                    if (!reverseEdges.TryGetValue(callee, out var callers))
                        reverseEdges[callee] = callers = [];
                    callers.Add(m);

                    string calleeType = types.Name(metadata.Methods[callee].Owner);
                    string calleeImg = metadata.Images[metadata.TypeImages[metadata.Methods[callee].Owner]].Name;
                    if (Matches(calleeType) || Matches(calleeImg))
                    {
                        coupledAssemblies.Add(imgName);
                        directMethods.TryAdd(m, calleeType);
                    }
                }
            }

            foreach (var op in trace.Instructions)
            {
                // Exclude string literals (Kind == 5); only couple on Type (1,2), Method (3), or GenericSpec (6).
                if (op.Code == Code.Mov_r64_rm64 && op.IsIPRelativeMemoryOperand &&
                    types.Slot(op.IPRelativeMemoryAddress) is { Kind: 1 or 2 or 3 or 6 } slot && Matches(slot.Value))
                {
                    coupledAssemblies.Add(imgName);
                    directMethods.TryAdd(m, slot.Value);
                }
                if (op.FlowControl == FlowControl.Call)
                    RecordCallee(op.NearBranchTarget);
            }
            foreach (ulong tail in trace.TailTargets.Values)
                RecordCallee(tail);
        }

        for (int m = 0; m < metadata.Methods.Length; m++)
        {
            string imgName = metadata.Images[metadata.TypeImages[metadata.Methods[m].Owner]].Name;
            if (filters.Count != 0 && !filters.Contains(imgName)) continue;
            ScanBody(m, imgName, registration.Entries[m]);
        }
        for (int s = 0; s < registration.Specs.Length; s++)
        {
            int m = registration.Specs[s].Method;
            string imgName = metadata.Images[metadata.TypeImages[metadata.Methods[m].Owner]].Name;
            if (filters.Count != 0 && !filters.Contains(imgName)) continue;
            ScanBody(m, imgName, registration.SpecEntries[s]);
        }

        // Reverse BFS from directMethods over reverseEdges
        var distance = new Dictionary<int, int>();
        var targetLabel = new Dictionary<int, string>();
        var queue = new Queue<int>();

        foreach (var (m, target) in directMethods.OrderBy(kv => MethodKey(kv.Key), StringComparer.Ordinal))
        {
            distance[m] = 0;
            targetLabel[m] = target;
            queue.Enqueue(m);
        }

        while (queue.TryDequeue(out int current))
        {
            if (!reverseEdges.TryGetValue(current, out var callers)) continue;
            int nextDist = distance[current] + 1;
            foreach (int caller in callers.OrderBy(MethodKey, StringComparer.Ordinal))
            {
                if (distance.ContainsKey(caller)) continue;
                distance[caller] = nextDist;
                targetLabel[caller] = targetLabel[current];
                queue.Enqueue(caller);
            }
        }

        var directKeys = directMethods.Keys.Select(MethodKey).Order(StringComparer.Ordinal).ToArray();
        var closure = distance
            .Select(kv => new ClosureEntry(kv.Value, MethodKey(kv.Key), targetLabel[kv.Key]))
            .OrderBy(e => e.Distance)
            .ThenBy(e => e.MethodKey, StringComparer.Ordinal)
            .ToArray();

        return new(coupledAssemblies.ToArray(), directKeys, closure);
    }

    public static void Write(TextWriter output, CouplingResult result)
    {
        output.WriteLine("Coupling:");
        output.WriteLine($"  assemblies ({result.Assemblies.Length}): {(result.Assemblies.Length == 0 ? "none" : string.Join(", ", result.Assemblies))}");
        output.WriteLine($"  direct methods ({result.DirectMethods.Length}):");
        foreach (string key in result.DirectMethods)
            output.WriteLine($"    {key}");
        output.WriteLine($"  caller closure ({result.Closure.Length}):");
        foreach (var entry in result.Closure)
            output.WriteLine($"    distance {entry.Distance} {entry.MethodKey} -> {entry.CoupledTarget}");
    }
}

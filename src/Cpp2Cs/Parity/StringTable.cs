using System.Reflection.Metadata;

namespace Cpp2Cs;

static class StringTable
{
    public static IEnumerable<(string Target, int Parameter, string Text)> Matches(
        MethodContract native, ExpandedBody root, MetadataReader reader, MethodDefinitionHandle method)
    {
        if (!native.CompleteExtent || native.OpaqueHandler || native.FloatBranches.Length is < 1 or > 15 ||
            root.Decoded.Regions.Length != 0 || !root.Contract.CompleteExtent) yield break;
        var ops = root.Decoded.Instructions;
        int size = native.FloatBranches.Length + 1;
        if (ops.Length < size * 4 || !ops.Any(i => i.Op.Name == "ldelem.ref")) yield break;
        var names = new CallNames(reader);
        var sig = reader.GetMethodDefinition(method).DecodeSignature(names, default);
        if (sig.ParameterTypes is not ["System.Single"]) yield break;
        int join = Array.FindIndex(ops, i => i.StoredLocal != null);
        if (join < 0 || ops[join].StoredLocal is not int index ||
            (uint)index >= root.Decoded.Locals.Length || root.Decoded.Locals[index] != "System.Int32" ||
            ops.Skip(join + 1).Any(i => i.Targets.Length != 0 || i.StoredLocal == index || i.AddressedLocal == index)) yield break;

        var arms = Thresholds(native, ops, join, sig.Header.IsInstance);
        if (arms == null) yield break;
        var blocks = native.Flow.ToDictionary(b => b.Start);
        for (int i = join + 1; i + 4 * size + 5 < ops.Length; i++)
        {
            if (ops[i].Int32Constant != size || ops[i + 1].Op.Name != "newarr" || names.Owner(ops[i + 1].Member) != "System.String") continue;
            int end = i + 2 + 4 * size;
            if (ops[end].LoadedLocal != index || ops[end + 1].Op.Name != "ldelem.ref" ||
                ops[end + 2].StoredLocal is not int suffix || !Enumerable.Range(0, size).All(k =>
                    ops[i + 2 + 4 * k].Op.Name == "dup" && ops[i + 3 + 4 * k].Int32Constant == k &&
                    ops[i + 4 + 4 * k].Op.Name == "ldstr" && ops[i + 5 + 4 * k].Op.Name == "stelem.ref")) continue;
            for (int j = end + 3; j + 2 < ops.Length; j++)
            {
                if (ops[j].StoredLocal == suffix || ops[j].AddressedLocal == suffix) break;
                if (ops[j] is not { Op.Name: "ldstr", Text: { } prefix } || ops[j + 1].LoadedLocal != suffix ||
                    ops[j + 2].Op.Name != "call" || names.Method(ops[j + 2].Member) is not string concat ||
                    CalleeEquivalence.NormalizeBcl(concat) != "mscorlib.dll!System.String::Concat(System.String,System.String)->System.String") continue;
                string result = $"call:{ops[j + 2].Offset}";
                foreach (var sink in root.Contract.Calls)
                {
                    if (sink.Candidates is not [var target] || root.Contract.Calls.Count(c => c.Candidates.Contains(target)) != 1) continue;
                    var args = sink.Arguments.Where(a => a.Role is not ("receiver" or "result")).ToArray();
                    int slot = Array.FindIndex(args, a => a.Type == "System.String" && a.Value?.Origin == result);
                    if (slot < 0) continue;
                    var calls = native.Calls.Where(c => c.Candidates is [var name] && name == target).ToArray();
                    if (calls.Length != size) continue;
                    var texts = Enumerable.Range(0, size).Select(k => prefix + ops[i + 4 + 4 * k].Text).ToArray();
                    if (texts.Distinct().Count() != size || !arms.All(a =>
                        calls.Where(c => BranchPolarityParity.MayReach(blocks, a.Value, c.Site, ulong.MaxValue)).ToArray() is [var call] &&
                        call.Arguments.Where(p => p.Role is not ("receiver" or "result")).ElementAtOrDefault(slot)
                            is { Type: "System.String", Value: { Kind: "usage", Text: var text } } && texts[a.Key] == text)) continue;
                    foreach (string text in texts) yield return (target, slot, text);
                }
            }
        }
    }

    static Dictionary<int, ulong>? Thresholds(MethodContract native, CilInstruction[] ops, int join, bool instance)
    {
        var flow = native.Flow.ToDictionary(b => b.Start);
        if (native.Flow.Length == 0) return null;
        var block = native.Flow[0];
        HashSet<ulong> visited = [];
        while (block.Edges is [var next])
        {
            if (!visited.Add(block.Start) || !flow.TryGetValue(next.Target, out block)) return null;
        }

        Dictionary<int, ulong> arms = [];
        int count = native.FloatBranches.Length;
        bool Bind(int i, ulong address)
        {
            if (i < 0 || i >= join || ops[i].Int32Constant is not int index || (uint)index > count) return false;
            return (i + 1 == join || JumpToJoin(ops[i + 1])) && arms.TryAdd(index, address);
        }
        bool JumpToJoin(CilInstruction op) => op.Op.Name is "br" or "br.s" && op.Targets is [var dest] && dest == ops[join].Offset;

        for (int n = 0; n < count; n++)
        {
            int i = 3 * n;
            if (i + 3 >= join || ops[i].Op.Name != (instance ? "ldarg.1" : "ldarg.0") || ops[i + 1].Op.Name != "ldc.r4" ||
                block.Edges is not [{ Kind: "taken" } yes, { Kind: "otherwise" } no] ||
                native.FloatBranches.FirstOrDefault(t => t.Site == block.Sites.LastOrDefault()) is not { } test) return null;
            string bits = $"#{(uint)ops[i + 1].Bits:X8}";
            if (!(test.Left == "arg0" && test.Right == bits && test.Outcomes == 1 ||
                  test.Right == "arg0" && test.Left == bits && test.Outcomes == 4)) return null;

            // A final clt can supply indices 1 and 0 without a branch.
            if (n == count - 1 && ops[i + 2].Op.Name == "clt" && JumpToJoin(ops[i + 3]))
                return arms.TryAdd(1, yes.Target) && arms.TryAdd(0, no.Target) ? arms : null;
            if (ops[i + 2].Op.Name is not ("blt" or "blt.s") || ops[i + 2].Targets is not [int target] ||
                !Bind(Array.FindIndex(ops, op => op.Offset == target), yes.Target)) return null;
            if (n == count - 1) return Bind(i + 3, no.Target) ? arms : null;
            if (!visited.Add(block.Start) || !flow.TryGetValue(no.Target, out block)) return null;
        }
        return null;
    }
}

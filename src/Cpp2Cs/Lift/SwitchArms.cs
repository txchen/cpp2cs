using Iced.Intel;

namespace Cpp2Cs;

record SwitchMap(ulong Site, FlowEdge[] Arms, ulong Default);

static class SwitchArms
{
    public static SwitchMap[] Read(BasicBlock[] blocks, TableDispatch[] tables)
    {
        var byStart = blocks.ToDictionary(b => b.Start);
        List<SwitchMap> maps = [];
        foreach (var b in blocks)
        {
            var last = b.Instructions[^1];
            if (tables.FirstOrDefault(t => t.Site == last.IP) is { } table)
            {
                maps.Add(new(last.IP, b.Edges, table.Default));
                continue;
            }
            if (b.Edges is not [{ Kind: "case" } arm, { Kind: "default" } other]) continue;
            if (byStart.TryGetValue(arm.Target, out var exclude) && exclude.Instructions is [var cmp, var jump] && exclude.Edges.Length == 2 && cmp.Mnemonic == Mnemonic.Cmp && cmp.Op0Kind == OpKind.Register && cmp.Op1Kind is OpKind.Immediate8to32 or OpKind.Immediate32 && jump.Mnemonic is Mnemonic.Je or Mnemonic.Jne)
            {
                var norm = b.Instructions.LastOrDefault(i => i.Mnemonic == Mnemonic.Lea);
                if (norm.Mnemonic == Mnemonic.Lea && norm.MemoryBase == cmp.Op0Register.GetFullRegister() && norm.Op0Register.GetFullRegister() != norm.MemoryBase && norm.MemoryIndex == Register.None && b.Instructions is [.., var lea, var test, _] && lea == norm && test.Mnemonic == Mnemonic.Test && test.Op0Register == lea.Op0Register && exclude.Edges[jump.Mnemonic == Mnemonic.Je ? 0 : 1].Target == other.Target)
                {
                    var cases = arm.Cases.Where(c => c != (int)cmp.GetImmediate(1)).ToArray();
                    arm = arm with { Cases = cases, Target = exclude.Edges[jump.Mnemonic == Mnemonic.Je ? 1 : 0].Target };
                }
            }
            if (b.Range is { } range && range.Outside != other.Target)
            {
                var clear = Enumerable.Range(0, range.MaximumIndex + 1).Select(n => range.Low + n).Except(arm.Cases).ToArray();
                maps.Add(new(last.IP, [arm, new("case", other.Target, clear)], range.Outside));
            }
            else maps.Add(new(last.IP, [arm], other.Target));
        }
        return maps.ToArray();
    }
}

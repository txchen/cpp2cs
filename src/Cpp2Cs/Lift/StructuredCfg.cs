using Iced.Intel;

namespace Cpp2Cs;

abstract record Region;
record BlockRegion(Instruction[] Instructions) : Region;
record ReturnRegion(Instruction[] Instructions, bool TailCall) : Region;
record EarlyReturnRegion(Instruction Branch, bool ExitWhenTaken, Region[] Exit, Region[] Continuation) : Region;
record IfThenRegion(Instruction Branch, bool BodyWhenTaken, Region[] Body, ulong Join) : Region;
record IfElseRegion(Instruction Branch, Region[] Taken, Region[] Otherwise, ulong Join) : Region;
record SwitchArm(long[] Cases, bool Default, Region[] Body);
record SwitchRegion(Register Index, Register[] Clobbered, SwitchArm[] Arms, ulong Join) : Region;

static class StructuredCfg
{
    const ulong Exit = ulong.MaxValue;

    public static HashSet<Register> LiveInputs(MethodContract contract, ulong start, Register result)
    {
        var blocks = contract.Blocks.ToDictionary(b => b.Start);
        var info = new InstructionInfoFactory();
        Dictionary<ulong, HashSet<Register>> live = [];
        HashSet<Register> Inputs(ulong node)
        {
            if (live.TryGetValue(node, out var known)) return known;
            var block = blocks[node];
            HashSet<Register> inputs = [];
            foreach (var edge in block.Edges)
                if (edge.Kind != "tail call") inputs.UnionWith(Inputs(edge.Target));
            foreach (var op in block.Instructions.Reverse())
            {
                if (TypedReturn.IsReturn(op)) inputs.Add(result);
                if (contract.Calls.FirstOrDefault(c => c.Site == op.IP) is { } call)
                {
                    var abi = new Win64();
                    foreach (var r in abi.VolatileRegisters) inputs.Remove(r.GetFullRegister());
                    foreach (var arg in call.Arguments)
                        inputs.Add(abi.Argument(arg.Position, arg.Type is "System.Single" or "System.Double").Register.GetFullRegister());
                }
                var used = info.GetInfo(op).GetUsedRegisters().ToArray();
                foreach (var r in used)
                    if (r.Access == OpAccess.Write) inputs.Remove(r.Register.GetFullRegister());
                foreach (var r in used)
                    if (r.Access != OpAccess.Write) inputs.Add(r.Register.GetFullRegister());
            }
            return live[node] = inputs;
        }
        return Inputs(start);
    }

    internal static bool OverBudget(MethodContract contract) => contract.Blocks.Length > 32 ||
        contract.Blocks.Sum(b => b.Instructions.Length) > 160 || contract.Calls.Count(c => !TypedReturn.IsWriteBarrierHelper(c.RuntimeHelper)) > 12;

    public static Region[]? Build(MethodContract contract) => Build(contract, out _, out _);

    public static Region[]? Build(MethodContract contract, out HashSet<ulong> nullTrapBranches, out HashSet<ulong> nullTrapSites)
    {
        nullTrapBranches = [];
        nullTrapSites = [];
        if (!contract.CompleteExtent || contract.OpaqueHandler || contract.Blocks.Length == 0 || OverBudget(contract))
            return null;
        var blocks = contract.Blocks.ToDictionary(b => b.Start);
        HashSet<ulong> traps = [];
        foreach (var block in contract.Blocks)
        {
            if (block.Instructions is not [.., var test, { Mnemonic: Mnemonic.Je or Mnemonic.Jne } branch] ||
                !RuntimeGuards.IsNullTest(test, out _) || block.Edges is not [{ Kind: "taken" } yes, { Kind: "otherwise" } no] ||
                yes.Target != branch.NearBranchTarget || no.Target != branch.NextIP) continue;
            var (cold, live) = branch.Mnemonic == Mnemonic.Je ? (yes, no) : (no, yes);
            if (!blocks.TryGetValue(cold.Target, out var trap) || !TypedReturn.IsNullTrapBlock(contract, trap)) continue;
            nullTrapBranches.Add(branch.IP);
            foreach (var op in trap.Instructions) nullTrapSites.Add(op.IP);
            traps.Add(trap.Start);
            blocks[block.Start] = block with { Edges = [new("next", live.Target, [])] };
        }
        foreach (ulong trap in traps) blocks.Remove(trap);
        Dictionary<ulong, (Register Index, Register[] Clobbered)> switches = [];
        foreach (var map in contract.Switches)
            if (!NormalizeSwitch(blocks, map, switches)) return null;
        if (blocks.Values.Count(b => b.Edges.Length >= 2) is < 1 or > 6) return null;

        Dictionary<ulong, HashSet<ulong>> post = new() { [Exit] = [Exit] };
        Dictionary<ulong, ulong> merge = [];
        HashSet<ulong> visited = [];
        bool Visit(ulong start)
        {
            if (post.ContainsKey(start)) return true;
            if (!visited.Add(start) || !blocks.TryGetValue(start, out var block)) return false;
            HashSet<ulong>? common = null;
            foreach (var edge in block.Edges)
            {
                if (edge.Kind == "tail call") continue;
                if (edge.Target == Exit || !Visit(edge.Target)) return false;
                if (common == null) common = [.. post[edge.Target]];
                else common.IntersectWith(post[edge.Target]);
            }
            common ??= [Exit];
            merge[start] = common.MaxBy(n => post[n].Count);
            common.Add(start);
            post[start] = common;
            return true;
        }
        if (!Visit(contract.Entry) || visited.Count != blocks.Count) return null;

        Region[]? Sequence(ulong start, ulong stop)
        {
            List<Region> regions = [];
            List<Instruction> prefix = [];
            while (start != stop)
            {
                if (!post[start].Contains(stop)) return null;
                var block = blocks[start];
                var ops = block.Instructions;
                if (!visited.Remove(start) && (block.Edges.Length != 0 || ops is not [.., var ret] ||
                    !TypedReturn.IsReturn(ret) || ops[..^1].Any(i => i.FlowControl != FlowControl.Next || i.Op0Kind == OpKind.Memory))) return null;
                if (block.Edges is [{ Kind: "next" or "goto" } edge])
                {
                    prefix.AddRange(ops is [.., { FlowControl: FlowControl.UnconditionalBranch }] ? ops[..^1] : ops);
                    start = edge.Target;
                    continue;
                }
                if (block.Edges is [] or [{ Kind: "tail call" }])
                {
                    if (ops is not [.., var last] || (block.Edges.Length == 0 ? !TypedReturn.IsReturn(last) : last.FlowControl != FlowControl.UnconditionalBranch)) return null;
                    prefix.AddRange(ops[..^1]);
                    if (block.Edges.Length != 0) prefix.Add(last);
                    regions.Add(new ReturnRegion([.. prefix], block.Edges.Length != 0));
                    return [.. regions];
                }
                ulong join = merge[start];
                bool dispatch = switches.TryGetValue(start, out var selector);
                if (!dispatch && ops.Length == 0) return null;
                prefix.AddRange(dispatch ? ops : ops[..^1]);
                if (prefix.Count != 0) regions.Add(new BlockRegion([.. prefix]));
                prefix.Clear();
                if (dispatch)
                {
                    List<SwitchArm> arms = [];
                    foreach (var group in block.Edges.GroupBy(e => e.Target))
                    {
                        if (Sequence(group.Key, join) is not { } arm) return null;
                        arms.Add(new([.. group.SelectMany(e => e.Cases)], group.Any(e => e.Kind == "default"), arm));
                    }
                    regions.Add(new SwitchRegion(selector.Index, selector.Clobbered, [.. arms], join));
                }
                else
                {
                    var branch = ops[^1];
                    if (branch.FlowControl != FlowControl.ConditionalBranch || block.Edges is not [{ Kind: "taken" } yes, { Kind: "otherwise" } no] ||
                        yes.Target != branch.NearBranchTarget || no.Target != branch.NextIP || yes.Target == no.Target ||
                        Sequence(yes.Target, join) is not { } taken || Sequence(no.Target, join) is not { } other) return null;
                    bool Short(Region[] arm) => arm is [ReturnRegion { TailCall: false } ret] &&
                        ret.Instructions.All(i => i.FlowControl == FlowControl.Next && i.Op0Kind != OpKind.Memory);
                    if (join == Exit && Short(taken) != Short(other))
                        regions.Add(new EarlyReturnRegion(branch, Short(taken), Short(taken) ? taken : other, Short(taken) ? other : taken));
                    else if (taken.Length == 0 || other.Length == 0)
                    {
                        var body = taken.Length == 0 ? other : taken;
                        var end = blocks[join].Instructions;
                        bool cleanup = end is [.., { Code: Code.Retnq }] && end[..^1].All(i =>
                            i.Mnemonic == Mnemonic.Pop || i.Mnemonic == Mnemonic.Add && i.Op0Register == Register.RSP ||
                            i.Mnemonic is Mnemonic.Mov or Mnemonic.Movaps && i.Op1Kind == OpKind.Memory && i.MemoryBase == Register.RSP);
                        if (cleanup)
                            regions.Add(new EarlyReturnRegion(branch, taken.Length == 0, [new ReturnRegion(end[..^1], false)], body));
                        else regions.Add(new IfThenRegion(branch, taken.Length != 0, body, join));
                    }
                    else regions.Add(new IfElseRegion(branch, taken, other, join));
                }
                start = join;
            }
            if (prefix.Count != 0) regions.Add(new BlockRegion([.. prefix]));
            return [.. regions];
        }
        var result = Sequence(contract.Entry, Exit);
        return visited.Count == 0 ? result : null;
    }

    static bool NormalizeSwitch(Dictionary<ulong, BasicBlock> blocks, SwitchMap map,
        Dictionary<ulong, (Register, Register[])> switches)
    {
        if (blocks.Values.FirstOrDefault(b => b.Instructions is [.., var last] && last.IP == map.Site) is not { } dispatch ||
            map.Arms.Length == 0 || map.Arms.Any(e => e.Cases.Length == 0)) return false;
        var ops = dispatch.Instructions;
        var root = dispatch;
        Register index;
        Register[] killed;
        Instruction[] prefix;
        long low = 0;
        if (ops is [.., { Mnemonic: Mnemonic.Test } test, _] && dispatch.Edges is [{ Kind: "case" }, { Kind: "default" }])
        {
            if (ops.Length < 3 || test.Op0Register.GetSize() != 4) return false;
            index = test.Op0Register;
            prefix = ops[..^2];
            killed = [];
            low = map.Arms.SelectMany(e => e.Cases).Min();
        }
        else
        {
            if (blocks.Values.Where(b => b.Edges.Any(e => e.Target == dispatch.Start)).ToArray() is not [var parent] ||
                parent.Instructions is not [.., { Mnemonic: Mnemonic.Cmp } cmp, { Mnemonic: Mnemonic.Ja } guard] ||
                guard.NextIP != dispatch.Start || guard.NearBranchTarget != map.Default || cmp.Op0Kind != OpKind.Register ||
                cmp.Op1Kind is not (OpKind.Immediate8to32 or OpKind.Immediate32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)) return false;
            index = cmp.Op0Register;
            var tableIndex = index.GetFullRegister();
            Register copied = Register.None;
            if (ops is [{ Mnemonic: Mnemonic.Lea }, { Mnemonic: Mnemonic.Cdqe }, _, _, _] && tableIndex == Register.RAX)
                ops = [ops[0], .. ops[2..]];
            else if (ops is [{ Mnemonic: Mnemonic.Mov or Mnemonic.Movsxd, Op1Kind: OpKind.Register } copy, _, _, _, _] &&
                copy.Op1Register == index && copy.Op0Register.GetSize() >= 4)
            {
                copied = tableIndex = copy.Op0Register.GetFullRegister();
                ops = ops[1..];
            }
            if (ops is [{ Mnemonic: Mnemonic.Lea } address, { Mnemonic: Mnemonic.Mov or Mnemonic.Movsxd } load,
                { Mnemonic: Mnemonic.Add } add, { FlowControl: FlowControl.IndirectBranch }] &&
                load.MemoryIndex == tableIndex && address.Op0Register.GetFullRegister() != tableIndex &&
                load.Op0Kind == OpKind.Register && add.Op0Kind == OpKind.Register && add.Op1Kind == OpKind.Register)
            {
                low = map.Arms.SelectMany(e => e.Cases).Min();
                if (cmp.GetImmediate(1) + 1 != (ulong)map.Arms.Sum(e => e.Cases.Length)) return false;
                killed = [address.Op0Register, load.Op0Register, add.Op0Register];
                if (copied != Register.None) killed = [.. killed, copied];
            }
            else if (dispatch.Range is { } range && ops is [.., { Mnemonic: Mnemonic.Bt } bit, _] &&
                (ops.Length == 2 || ops is [{ Mnemonic: Mnemonic.Mov, Op1Kind: OpKind.Immediate64 }, _, _]))
            {
                low = range.Low;
                killed = [bit.Op0Register];
            }
            else return false;
            root = parent;
            prefix = parent.Instructions[..^2];
            blocks.Remove(dispatch.Start);
        }
        FlowEdge[] edges = [.. map.Arms.Select(e => e with { Cases = [.. e.Cases.Select(n => n - low)] }), new("default", map.Default, [])];
        blocks[root.Start] = root with { Instructions = prefix, Edges = edges };
        return switches.TryAdd(root.Start, (index.GetFullRegister(), killed));
    }
}

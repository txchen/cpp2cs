using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Cpp2Cs;

record CilInstruction(int Offset, OpCode Op, EntityHandle Member, string? Text, long Bits, int[] Targets)
{
    internal int? Int32Constant => Op.Name switch
    {
        "ldc.i4.m1" => -1, "ldc.i4.0" => 0, "ldc.i4.1" => 1, "ldc.i4.2" => 2, "ldc.i4.3" => 3,
        "ldc.i4.4" => 4, "ldc.i4.5" => 5, "ldc.i4.6" => 6, "ldc.i4.7" => 7, "ldc.i4.8" => 8,
        "ldc.i4.s" or "ldc.i4" => unchecked((int)Bits),
        _ => null
    };

    internal int? AddressedLocal => Op.Name is "ldloca" or "ldloca.s" ? (int)Bits : null;

    public int? LoadedLocal => Op.Name switch
    {
        "ldloc.0" => 0, "ldloc.1" => 1, "ldloc.2" => 2, "ldloc.3" => 3,
        "ldloc.s" or "ldloc" => (int)Bits,
        _ => null
    };

    public int? StoredLocal => Op.Name switch
    {
        "stloc.0" => 0, "stloc.1" => 1, "stloc.2" => 2, "stloc.3" => 3,
        "stloc.s" or "stloc" => (int)Bits,
        _ => null
    };
}

record CilBody(CilInstruction[] Instructions, string[] Locals, ExceptionRegion[] Regions)
{
    static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields().Select(f => (OpCode)f.GetValue(null)!).ToDictionary(op => op.Value);

    public ContractBlock[] Blocks()
    {
        var starts = Instructions.SelectMany(i => i.Targets).ToHashSet();
        foreach (var region in Regions)
        {
            starts.Add(region.TryOffset); starts.Add(region.TryOffset + region.TryLength);
            starts.Add(region.HandlerOffset); starts.Add(region.HandlerOffset + region.HandlerLength);
            if (region.Kind == ExceptionRegionKind.Filter) starts.Add(region.FilterOffset);
        }
        List<ContractBlock> blocks = [];
        for (int start = 0; start < Instructions.Length;)
        {
            int end = start;
            while (end + 1 < Instructions.Length && !starts.Contains(Instructions[end + 1].Offset) && Instructions[end].Op.FlowControl is FlowControl.Next or FlowControl.Call or FlowControl.Meta or FlowControl.Break && Instructions[end].Op != OpCodes.Jmp) end++;
            var last = Instructions[end];
            FlowEdge Edge(string kind, int target) => new(kind, (ulong)target, []);
            FlowEdge[] edges = last.Op.FlowControl switch
            {
                _ when last.Op == OpCodes.Jmp || Regions.Length != 0 && (last.Op == OpCodes.Leave || last.Op == OpCodes.Leave_S) => [],
                FlowControl.Branch when last.Targets is [int target] => [Edge("goto", target)],
                FlowControl.Cond_Branch when last.Op == OpCodes.Switch => [.. last.Targets.Select((t, i) => (t, i)).GroupBy(p => p.t).Select(g => new FlowEdge("case", (ulong)g.Key, [.. g.Select(p => (long)p.i)])), Edge("otherwise", Instructions[end + 1].Offset)],
                FlowControl.Cond_Branch => [Edge("taken", last.Targets[0]), Edge("otherwise", Instructions[end + 1].Offset)],
                FlowControl.Return or FlowControl.Throw => [],
                _ when end + 1 < Instructions.Length => [Edge("next", Instructions[end + 1].Offset)],
                _ => []
            };
            blocks.Add(new((ulong)Instructions[start].Offset, [.. Instructions[start..(end + 1)].Select(i => (ulong)i.Offset)], edges));
            start = end + 1;
        }
        return [.. blocks];
    }

    public string? LoadedType(CilInstruction op, MetadataReader reader, CallNames names, MethodDefinitionHandle method)
    {
        if (op.LoadedLocal is int local) return (uint)local < Locals.Length ? Locals[local] : null;
        switch (op.Op.Name)
        {
            case "ldarg": case "ldarg.s": case "ldarg.0": case "ldarg.1": case "ldarg.2": case "ldarg.3":
                int index = op.Op.Name switch
                {
                    "ldarg.0" => 0, "ldarg.1" => 1, "ldarg.2" => 2, "ldarg.3" => 3, _ => (int)op.Bits
                };
                var signature = reader.GetMethodDefinition(method).DecodeSignature(names, default);
                if (signature.Header.IsInstance) index--;
                return (uint)index < signature.ParameterTypes.Length ? signature.ParameterTypes[index] : null;
            case "ldfld": case "ldsfld":
                if (op.Member.Kind == HandleKind.FieldDefinition) return reader.GetFieldDefinition((FieldDefinitionHandle)op.Member).DecodeSignature(names, default);
                var field = reader.GetMemberReference((MemberReferenceHandle)op.Member);
                return field.DecodeFieldSignature(names, (names.TypeInstance(field.Parent).Arguments, []));
            case "call": case "callvirt": return names.Signature(op.Member)?.ReturnType;
            case "castclass": case "isinst": return names.Owner(op.Member);
            default: return null;
        }
    }

    public IEnumerable<CilInstruction> ThrowSources(MetadataReader reader, CallNames names, int maxStack)
    {
        // Follow the thrown stack slot back through all incoming branches, not just the last instruction.
        Stack<(int Index, int Above)> pending = [];
        foreach (var (index, op) in Instructions.Index())
            if (op.Op == OpCodes.Throw) pending.Push((index, 0));
        if (pending.Count == 0) yield break;

        var branches = Instructions.Index().SelectMany(p => p.Item.Targets.Select(target => (target, p.Index)))
            .ToLookup(p => p.target, p => p.Index);
        IEnumerable<int> Predecessors(int index)
        {
            if (index > 0 && Instructions[index - 1].Op.FlowControl is FlowControl.Next or FlowControl.Call or
                FlowControl.Meta or FlowControl.Break or FlowControl.Cond_Branch) yield return index - 1;
            foreach (int from in branches[Instructions[index].Offset]) yield return from;
        }

        HashSet<(int Index, int Above)> seen = [];
        while (pending.TryPop(out var state))
        {
            if (state.Above >= maxStack || !seen.Add(state)) continue;
            foreach (int from in Predecessors(state.Index))
            {
                var op = Instructions[from];
                if (op.Op.Name is "leave" or "leave.s" or "jmp") continue;
                if (op.Op == OpCodes.Dup)
                {
                    pending.Push((from, Math.Max(0, state.Above - 1)));
                    continue;
                }
                int pops, pushes;
                if (op.Op.Name is "call" or "callvirt" or "newobj" or "calli")
                {
                    var signature = op.Op == OpCodes.Calli
                        ? reader.GetStandaloneSignature((StandaloneSignatureHandle)op.Member).DecodeMethodSignature(names, default)
                        : names.Signature(op.Member) ?? throw new BadImageFormatException("Invalid CIL call signature.");
                    pops = signature.ParameterTypes.Length + (signature.Header.IsInstance && op.Op != OpCodes.Newobj ? 1 : 0)
                        + (op.Op == OpCodes.Calli ? 1 : 0);
                    pushes = op.Op == OpCodes.Newobj || signature.ReturnType != "System.Void" ? 1 : 0;
                }
                else
                {
                    pops = op.Op.StackBehaviourPop == StackBehaviour.Pop0 ? 0 : op.Op.StackBehaviourPop.ToString().Split('_').Length;
                    pushes = op.Op.StackBehaviourPush == StackBehaviour.Push0 ? 0 : 1;
                }
                if (state.Above < pushes) yield return op;
                else pending.Push((from, state.Above - pushes + pops));
            }
        }
    }

    public bool IsNotImplementedStub(MetadataReader metadata)
    {
        if (Regions.Length != 0 || Instructions.Length == 0) return false;
        var ops = Instructions.Where(i => i.Op != OpCodes.Nop).ToArray();
        if (ops.Length < 2) return false;
        if (ops[^1].Op != OpCodes.Throw || ops[^2].Op != OpCodes.Newobj) return false;
        var names = new CallNames(metadata);
        string? throwCtor = names.Method(ops[^2].Member);
        if (throwCtor == null || !throwCtor.EndsWith("!System.NotImplementedException::.ctor()->System.Void", StringComparison.Ordinal))
            return false;

        int prefixLen = ops.Length - 2;
        if (prefixLen == 0) return true;
        // Constructor stub with StubInitializer: ldarg.0; newobj NotImplementedException(); throw
        if (prefixLen == 1 && ops[0].Op == OpCodes.Ldarg_0) return true;
        // Static property stub (`_ = field; throw new NotImplementedException();`): ldsfld; pop
        if (prefixLen == 2 && ops[0].Op == OpCodes.Ldsfld && ops[1].Op == OpCodes.Pop) return true;
        // Instance property stub (`_ = field; throw new NotImplementedException();`): ldarg.0; ldfld; pop
        if (prefixLen == 3 && ops[0].Op == OpCodes.Ldarg_0 && ops[1].Op == OpCodes.Ldfld && ops[2].Op == OpCodes.Pop) return true;
        // Parameterless base constructor stub: ldarg.0; call Base::.ctor()->System.Void; newobj NotImplementedException(); throw
        if (prefixLen == 2 && ops[0].Op == OpCodes.Ldarg_0 && ops[1].Op == OpCodes.Call)
        {
            string? baseCtor = names.Method(ops[1].Member);
            return baseCtor != null && baseCtor.EndsWith("::.ctor()->System.Void", StringComparison.Ordinal);
        }
        return false;
    }

    public static CilBody Read(MethodBodyBlock body, MetadataReader metadata)
    {
        var locals = body.LocalSignature.IsNil ? [] : metadata.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(new CallNames(metadata), default).ToArray();
        var il = body.GetILReader();
        List<CilInstruction> instructions = [];
        while (il.RemainingBytes > 0)
        {
            int offset = il.Offset;
            int code = il.ReadByte();
            if (code == 0xfe) code = code << 8 | il.ReadByte();
            if (!Codes.TryGetValue(unchecked((short)code), out var op)) throw new BadImageFormatException("Unknown CIL opcode.");
            EntityHandle member = default;
            string? text = null;
            long bits = 0;
            int[] targets = [];
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.InlineSig: case OperandType.InlineField: case OperandType.InlineMethod: case OperandType.InlineType: case OperandType.InlineTok:
                    member = MetadataTokens.EntityHandle(il.ReadInt32()); break;
                case OperandType.InlineString:
                    bits = il.ReadInt32() & 0xffffff;
                    text = metadata.GetUserString(MetadataTokens.UserStringHandle((int)bits)); break;
                case OperandType.ShortInlineVar: bits = il.ReadByte(); break;
                case OperandType.ShortInlineI: bits = il.ReadSByte(); break;
                case OperandType.InlineVar: bits = il.ReadUInt16(); break;
                case OperandType.InlineI: case OperandType.ShortInlineR: bits = il.ReadInt32(); break;
                case OperandType.InlineI8: case OperandType.InlineR: bits = il.ReadInt64(); break;
                case OperandType.ShortInlineBrTarget: targets = [il.ReadSByte() + il.Offset]; break;
                case OperandType.InlineBrTarget: targets = [il.ReadInt32() + il.Offset]; break;
                case OperandType.InlineSwitch:
                    int count = il.ReadInt32();
                    if (count < 0 || count > il.RemainingBytes / 4) throw new BadImageFormatException("Invalid CIL switch size.");
                    int end = il.Offset + count * 4;
                    targets = new int[count];
                    for (int i = 0; i < count; i++) targets[i] = end + il.ReadInt32();
                    break;
                default: throw new BadImageFormatException("Unknown CIL operand.");
            }
            instructions.Add(new(offset, op, member, text, bits, targets));
        }
        if (instructions.Count != 0 && instructions[^1].Op.FlowControl == FlowControl.Cond_Branch) throw new BadImageFormatException("Missing CIL fallthrough target.");
        var offsets = instructions.Select(i => i.Offset).ToHashSet();
        if (instructions.SelectMany(i => i.Targets).Any(t => !offsets.Contains(t))) throw new BadImageFormatException("Invalid CIL branch target.");
        return new([.. instructions], locals, [.. body.ExceptionRegions]);
    }
}

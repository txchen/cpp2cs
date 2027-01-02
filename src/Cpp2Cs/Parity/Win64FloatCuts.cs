using Iced.Intel;

namespace Cpp2Cs;

static class Win64FloatCuts
{
    record Scalar(string Key, string Type, int Width, double? Literal = null, ulong? Load = null);
    static int Width(string type) => type switch { "System.Single" => 4, "System.Double" => 8, _ => 0 };

    internal static FloatCut[] Read(MethodContract body)
    {
        List<FloatCut> cuts = [];
        var info = new InstructionInfoFactory();
        var parents = body.Blocks.SelectMany(b => b.Edges.Select(e => (e.Target, Block: b))).ToLookup(x => x.Target, x => x.Block);
        var members = body.Layout?.Members ?? [];
        var nested = members.Select(m => new FieldAccess(m.Field.Site, m.Field.Receiver + "." + m.Field.Field,
            m.Name, m.Type, m.Field.Access, null) { DeclaringType = m.Field.Type });
        var fields = body.Fields.Where(f => Width(f.Type) != 0).Concat(nested).ToLookup(f => f.Site);
        bool Unique(FieldAccess access, int writes) => fields.SelectMany(g => g).Count(f => f.IsWrite &&
            f.Receiver == access.Receiver && f.Field == access.Field) == writes;
        var literals = body.Literals.ToLookup(l => l.Site);
        foreach (var block in body.Blocks)
        {
            if (body.Predicates.FirstOrDefault(p => block.Instructions.Any(i => i.IP == p.Site)) is not
                { Flags: { Mnemonic: Mnemonic.Comiss or Mnemonic.Ucomiss or Mnemonic.Comisd or Mnemonic.Ucomisd } cmp } branch) continue;
            int mask = NumericTestParity.FloatOutcomes(branch.Condition);
            int width = cmp.Mnemonic is Mnemonic.Comiss or Mnemonic.Ucomiss ? 4 : 8;
            Dictionary<Register, Scalar> regs = [];
            Stack<BasicBlock> path = [];
            HashSet<ulong> seen = [];
            var current = block;
            while (seen.Add(current.Start))
            {
                path.Push(current);
                if (current.Start == body.Entry || parents[current.Start].ToArray() is not [var parent]) break;
                current = parent;
            }
            if (current.Start == body.Entry && !parents.Contains(current.Start) && body.Layout != null)
                foreach (var arg in body.Layout.Inputs.Where(a => Width(a.Type) > 0))
                    regs[arg.Register.GetFullRegister()] = new(arg.Origin, arg.Type, Width(arg.Type));

            Scalar? Source(Instruction op, int index)
            {
                if (op.GetOpKind(index) == OpKind.Register) return regs.GetValueOrDefault(op.GetOpRegister(index).GetFullRegister());
                if (op.GetOpKind(index) != OpKind.Memory || op.MemoryIndex != Register.None || op.SegmentPrefix != Register.None) return null;
                int bytes = op.MemorySize.GetSize();
                if (literals[op.IP].ToArray() is [var literal] && literal.Width == bytes && bytes is 4 or 8)
                    return new("", "", bytes, bytes == 4 ? BitConverter.UInt32BitsToSingle((uint)literal.Bits) :
                        BitConverter.UInt64BitsToDouble(literal.Bits));
                if (fields[op.IP].ToArray() is [{ Access: OpAccess.Read, DeclaringType: not null } read] &&
                    Width(read.Type) == bytes && Unique(read, 0))
                    return new(read.Receiver + "." + read.Field, read.Type, bytes);
                return null;
            }

            foreach (var op in path.SelectMany(b => b.Instructions))
            {
                if (op.IP == cmp.IP)
                {
                    var left = Source(op, 0);
                    var right = Source(op, 1);
                    if (left?.Literal != null) (left, right, mask) = (right, left, FieldGuardParity.Reverse(mask));
                    if (left is { Literal: null, Key.Length: > 0 } && right?.Literal is double bound && left.Width == width && right.Width == width)
                        cuts.Add(new(branch.Site, left.Key, left.Type, mask, bound, width));
                    break;
                }
                if (op.Mnemonic == Mnemonic.Call) { regs.Clear(); continue; }
                Scalar? value = null;
                if (op.Mnemonic is Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Movaps or Mnemonic.Movups or Mnemonic.Movapd or Mnemonic.Movupd &&
                    op.Op0Kind == OpKind.Register && op.Op1Kind is OpKind.Register or OpKind.Memory)
                {
                    value = Source(op, 1);
                    if (value == null && op.Op1Kind == OpKind.Memory && op.MemorySize.GetSize() >= 4)
                        value = new("", "", 4, Load: op.IP);
                    if (op.Mnemonic == Mnemonic.Movss && value?.Width != 4) value = null;
                }
                if (op.Mnemonic == Mnemonic.Cvtss2sd && Source(op, 1) is { Width: 4 } source)
                    value = source with { Width = 8 };
                if (op.Op0Kind == OpKind.Memory && op.Mnemonic is Mnemonic.Movss or Mnemonic.Movsd &&
                    op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None &&
                    fields[op.IP].ToArray() is [{ Access: OpAccess.Write, DeclaringType: not null } field] && Unique(field, 1))
                {
                    string key = field.Receiver + "." + field.Field;
                    string type = field.Type;
                    if (Width(type) == op.MemorySize.GetSize())
                    {
                        var src = op.Op1Register.GetFullRegister();
                        if (regs.GetValueOrDefault(src) is { Load: { } load, Width: 4 } && Width(type) == 4)
                            foreach (var reg in regs.Keys.ToArray())
                                if (regs[reg].Load == load) regs[reg] = regs[reg] with { Key = key, Type = type };
                        regs[src] = new(key, type, Width(type));
                    }
                }
                foreach (var reg in info.GetInfo(op).GetUsedRegisters())
                    if (reg.Access is not (OpAccess.Read or OpAccess.CondRead)) regs.Remove(reg.Register.GetFullRegister());
                if (value != null) regs[op.Op0Register.GetFullRegister()] = value;
            }
        }
        return [.. cuts];
    }
}

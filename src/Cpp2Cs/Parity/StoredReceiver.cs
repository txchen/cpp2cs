using Iced.Intel;

namespace Cpp2Cs;

static class StoredReceiver
{
    public static bool Matches(MethodContract native, ExpandedBody root, FieldAccess read, System.Collections.Immutable.ImmutableArray<string> parameters)
    {
        if (read.Receiver.Split('.') is not ["this", var cursor, var link] || read.Type != read.DeclaringType ||
            native.Blocks.Length == 0 || root.Decoded.Regions.Length != 0) return false;
        var uses = native.Fields.Where(f => f.Receiver == read.Receiver && f.Field == read.Field && f.DeclaringType == read.DeclaringType).ToArray();
        if (uses is not [var only] || only != read) return false;
        var end = native.Blocks.FirstOrDefault(b => b.Start == read.Site);
        if (end?.Instructions is not [{ Code: Code.Mov_r64_rm64 } load, { Code: Code.Mov_rm64_r64 } save, ..] ||
            load.Op0Register != save.Op1Register || load.MemoryIndex != Register.None ||
            Field(save) is not { IsWrite: true, Receiver: "this" } sink || sink.Type != read.Type || sink.Field == cursor) return false;
        var value = load.MemoryBase;
        // The loop exit uses the very register stored into the cursor. No call or merge can intervene.
        BasicBlock? Parent(BasicBlock block) => native.Blocks.Where(b => b.Edges.Any(e => e.Target == block.Start)).ToArray() is [var p] ? p : null;
        var parent = Parent(end);
        if (parent?.Instructions is [{ Code: Code.Mov_rm64_r64 } copy] && copy.Op1Register == value &&
            Field(copy) is { IsWrite: true, Receiver: "this" } other && other.Field != cursor) parent = Parent(parent);
        if (parent?.Instructions is not [{ Code: Code.Mov_r64_rm64 } step, .., { Code: Code.Mov_rm64_r64 } store,
            { Mnemonic: Mnemonic.Cmp }, { FlowControl: FlowControl.ConditionalBranch }] ops ||
            step.Op0Register != value || store.Op1Register != value || store.MemoryBase == value ||
            Field(step) is not { Access: OpAccess.Read } input || input.Receiver != "this." + cursor || input.Field != link ||
            input.Type != read.DeclaringType || input.DeclaringType != read.DeclaringType ||
            Field(store) is not { IsWrite: true, Receiver: "this" } updated || updated.Field != cursor || updated.Type != read.Type) return false;
        if (ops[1..^3].Any(i => i.Mnemonic is not (Mnemonic.Add or Mnemonic.Sub) || i.Op0Kind != OpKind.Register ||
            i.Op0Register.GetFullRegister() == value || i.Op1Kind == OpKind.Memory)) return false;
        if (Selector(native, step.IP) is not { } selector || selector.Position > parameters.Length ||
            parameters[selector.Position - 1] != "System.Boolean") return false;
        return Candidate(root, updated, input, read, sink, selector);

        FieldAccess? Field(Instruction i) => native.Fields.FirstOrDefault(f => f.Site == i.IP);
    }

    static (int Position, bool Direction)? Selector(MethodContract native, ulong site)
    {
        if (native.Flow.Length == 0) return null;
        var blocks = native.Flow.ToDictionary(b => b.Start);
        var info = new InstructionInfoFactory();
        bool Writes(Instruction i, Register register) => info.GetInfo(i).GetUsedRegisters().Any(r =>
            r.Register.GetFullRegister() == register && r.Access != OpAccess.Read);
        foreach (var copy in native.Blocks[0].Instructions)
        {
            if (copy.Code != Code.Movzx_r32_rm8 || copy.Op1Kind != OpKind.Register ||
                copy.Op0Register.GetFullRegister() is not (Register.RBX or Register.RSI or Register.RDI or Register.R12 or Register.R13 or Register.R14 or Register.R15)) continue;
            int position = copy.Op1Register switch { Register.DL => 1, Register.R8L => 2, Register.R9L => 3, _ => -1 };
            if (position < 0 || native.Blocks[0].Instructions.TakeWhile(i => i.IP != copy.IP).Any(i =>
                i.FlowControl != FlowControl.Next || Writes(i, copy.Op1Register.GetFullRegister()))) continue;
            var saved = copy.Op0Register.GetFullRegister();
            foreach (var block in native.Blocks)
            {
                if (block.Instructions is not [.., { Code: Code.Test_rm8_r8 } test, { Mnemonic: Mnemonic.Je or Mnemonic.Jne } branch] ||
                    test.Op0Register != test.Op1Register || test.Op0Register.GetFullRegister() != saved ||
                    BranchPolarityParity.MayReach(blocks, native.Entry, site, block.Start)) continue;
                bool Reaches(ulong start) => BranchPolarityParity.MayReach(blocks, start, site, block.Start);
                bool taken = Reaches(branch.NearBranchTarget);
                if (taken == Reaches(branch.NextIP) || native.Blocks.Any(b => b.Instructions.Any(i => i.IP != copy.IP && Writes(i, saved) &&
                    (b == block ? i.IP < test.IP : BranchPolarityParity.MayReach(blocks, b.Start, test.IP, ulong.MaxValue))))) continue;
                return (position, taken == (branch.Mnemonic == Mnemonic.Jne));
            }
        }
        return null;
    }

    static bool Candidate(ExpandedBody root, FieldAccess cursor, FieldAccess step, FieldAccess read, FieldAccess sink,
        (int Position, bool Direction) selector)
    {
        var il = root.Decoded.Instructions;
        var fields = root.Contract.Fields.ToDictionary(f => f.Site);
        bool Is(CilInstruction i, FieldAccess expected, bool write = false) => i.Op.Name == (write ? "stfld" : "ldfld") &&
            fields.TryGetValue((ulong)i.Offset, out var f) && f.Receiver == expected.Receiver && f.Field == expected.Field &&
            f.Type == expected.Type && f.DeclaringType == expected.DeclaringType;
        if (il.Any(i => i.Op.Name is "starg" or "starg.s" or "ldarga" or "ldarga.s" or "ldflda")) return false;
        var blocks = root.Contract.Flow.ToDictionary(b => b.Start);
        var bySite = il.ToDictionary(i => (ulong)i.Offset);
        // Follow the same unmodified Boolean argument at the update and at the exit, independent of branch layout.
        foreach (var branch in blocks.Values)
        {
            if (branch.Sites is not [.., var arg, var site] || bySite[arg].Op.Name != $"ldarg.{selector.Position}" ||
                !IsTest(bySite[site])) continue;
            foreach (var edge in branch.Edges)
            {
                if (Truth(bySite[site], edge) != selector.Direction || !blocks.TryGetValue(edge.Target, out var arm) || arm.Edges is not [var next] ||
                    arm.Sites.Select(s => bySite[s]).ToArray() is not [{ Op.Name: "ldarg.0" }, var start, var advance, ..] update ||
                    !Is(start, cursor) || !Is(advance, step) || !(update.Length == 3 || update is [_, _, _, { Op.Name: "br" or "br.s" }]) ||
                    !blocks.TryGetValue(next.Target, out var join) || !Is(bySite[join.Sites[0]], cursor, true)) continue;
                foreach (var exit in blocks.Values)
                {
                    if (exit.Sites is not [var condition, var test] || !IsTest(bySite[test]) || bySite[condition].Op != bySite[arg].Op ||
                        !BranchPolarityParity.MayReach(blocks, join.Start, test, branch.Start) || Interrupted(join, exit)) continue;
                    foreach (var path in exit.Edges.Where(e => Truth(bySite[test], e) == selector.Direction))
                    {
                        if (!blocks.TryGetValue(path.Target, out var result)) continue;
                        var body = result.Sites.Select(s => bySite[s]).ToArray();
                        for (int i = 0; i + 4 < body.Length; i++)
                        {
                            if (body[i].Op.Name is "call" or "callvirt" or "newobj" || Is(body[i], cursor, true)) break;
                            if (body[i].Op.Name == "ldarg.0" && body[i + 1].Op.Name == "ldarg.0" && Is(body[i + 2], cursor) &&
                                Is(body[i + 3], read with { Receiver = step.Receiver }) && Is(body[i + 4], sink, true)) return true;
                        }
                    }
                }
            }
        }
        return false;

        bool Interrupted(ContractBlock join, ContractBlock exit)
        {
            foreach (var b in blocks.Values)
            {
                if (!b.Sites.Any(s => s != join.Start && bySite[s].Op.Name is "call" or "callvirt" or "newobj" or "stfld" or "stsfld")) continue;
                if (b == join || BranchPolarityParity.MayReach(blocks, join.Start, b.Start, exit.Start) &&
                    BranchPolarityParity.MayReach(blocks, b.Start, exit.Start, join.Start)) return true;
            }
            return false;
        }

        static bool IsTest(CilInstruction test) =>
            test.Op.Name is "brtrue" or "brtrue.s" or "brfalse" or "brfalse.s";
        static bool Truth(CilInstruction test, FlowEdge edge) => (test.Op.Name is "brtrue" or "brtrue.s") == (edge.Target == (ulong)test.Targets[0]);
    }
}

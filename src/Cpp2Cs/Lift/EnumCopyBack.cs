using Iced.Intel;

namespace Cpp2Cs;

sealed partial class Slice
{
    readonly Lazy<ulong?> objectUnbox = new(() => RuntimeExports.Entry(image, "il2cpp_object_unbox"));

    void MarkEnumCopyBacks(BasicBlock[] blocks, List<FieldAccess> fields, List<SlotUse> usages)
    {
        bool EnumStore(FieldAccess f) => f.Access == OpAccess.Write && f.StorageType is "System.Int32" or "System.UInt32" &&
            !f.Coalesced && EnumOwner(f.Type) != null;
        if (!fields.Any(EnumStore) ||
            vtableBase.Value is not ulong table || !owners.TryGetValue("System.Object", out int owner) ||
            valueBox.Value is not ulong box || objectUnbox.Value is not ulong unbox) return;
        var methods = metadata.Types[owner].Methods;
        var slots = Enumerable.Range(methods.Start, methods.Count).Select(i => metadata.Methods[i])
            .Where(m => m.Name == "ToString" && m.Parameters.Count == 0 && m.Slot != ushort.MaxValue &&
                types.Type(m.Result) == "System.String").ToArray();
        if (slots is not [var method]) return;
        ulong offset = table + 16UL * method.Slot;
        var parents = blocks.SelectMany(b => b.Edges.Select(e => (e.Target, Block: b))).ToLookup(p => p.Target, p => p.Block);
        foreach (var block in blocks)
        {
            var ops = block.Instructions;
            int store = CopyBackStore(ops);
            if (ops.Length <= store || ops[3 + Spill(ops)].FlowControl != FlowControl.IndirectCall ||
                parents[block.Start].ToArray() is not [var parent]) continue;
            int index = fields.FindIndex(f => f.Site == ops[store].IP && EnumStore(f));
            if (index >= 0 && IsEnumCopyBack(parent.Instructions, ops, fields[index], usages, offset, box, unbox))
                fields[index] = fields[index] with { EnumStringCopyBack = true };
        }
    }

    static int Spill(Instruction[] ops) =>
        ops.Length > 2 && ops[2] is { Code: Code.Mov_rm64_r64, Op0Kind: OpKind.Memory, MemoryBase: Register.RSP,
            MemoryIndex: Register.None, SegmentPrefix: Register.None, MemoryDisplacement64: >= 32 } ? 1 : 0;

    static int CopyBackStore(Instruction[] ops)
    {
        // The next call can set up arguments before the unboxed load. Preserve RAX and all saved registers.
        int start = 7 + Spill(ops);
        int i = start;
        while (i < ops.Length && i < start + 3 && ops[i] is
            { Code: Code.Mov_r32_imm32, Op0Register: Register.EDX } or
            { Code: Code.Mov_r64_rm64, Op0Register: Register.RDX or Register.R9, Op1Kind: OpKind.Register } or
            { Code: Code.Xor_rm32_r32 or Code.Xor_r32_rm32, Op0Register: Register.R8D, Op1Register: Register.R8D } or
            { Code: Code.Mov_rm64_imm32, MemoryBase: Register.RSP, MemoryIndex: Register.None,
                SegmentPrefix: Register.None, MemoryDisplacement64: 32, Immediate32: 0 }) i++;
        return i + 1;
    }

    internal static bool IsEnumCopyBack(Instruction[] before, Instruction[] after, FieldAccess field,
        List<SlotUse> usages, ulong slot, ulong box, ulong unbox)
    {
        // The boxed receiver survives the virtual call in a Win64 nonvolatile register.
        static bool Saved(Register reg) => reg is Register.RBX or Register.RBP or Register.RSI or Register.RDI or
            Register.R12 or Register.R13 or Register.R14 or Register.R15;
        static bool At(Instruction i, Register reg, ulong offset = 0) => i.MemoryBase == reg &&
            i.MemoryDisplacement64 == offset && i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None;
        static bool Move(Instruction i, Register source) => i.Mnemonic == Mnemonic.Mov &&
            i.Op0Kind == OpKind.Register && i.Op1Kind == OpKind.Register && i.Op1Register == source;

        int spill = Spill(after);
        if (after.Length < 9 + spill) return false;
        var klass = after[0];
        var receiver = after[1];
        var info = after[2 + spill];
        var call = after[3 + spill];
        var restore = after[4 + spill];
        var result = after[5 + spill];
        var unpack = after[6 + spill];
        if (before is not [.., var pack, var save, var test, var branch] ||
            pack.Code != Code.Call_rel32_64 || pack.NearBranchTarget != box ||
            !Move(save, Register.RAX) || !Saved(save.Op0Register) ||
            !RuntimeGuards.IsNullTest(test, out var tested) || tested != Register.RAX ||
            branch.Mnemonic != Mnemonic.Je ||
            branch.NextIP != klass.IP || klass.Code != Code.Mov_r64_rm64 || !At(klass, Register.RAX) ||
            klass.Op0Register != Register.R8 || !Move(receiver, Register.RAX) || receiver.Op0Register != Register.RCX ||
            info.Code != Code.Mov_r64_rm64 || info.Op0Register != Register.RDX || !At(info, Register.R8, slot + 8) ||
            call.Code != Code.Call_rm64 || !At(call, Register.R8, slot) ||
            !Move(restore, save.Op0Register) || restore.Op0Register != Register.RCX ||
            !Move(result, Register.RAX) || !Saved(result.Op0Register) ||
            unpack.Code != Code.Call_rel32_64 || unpack.NearBranchTarget != unbox) return false;

        int n = CopyBackStore(after);
        if (after.Length <= n) return false;
        var load = after[n - 1];
        var store = after[n];
        if (store.IP != field.Site || load.Code != Code.Mov_r32_rm32 || !At(load, Register.RAX) ||
            store.Code != Code.Mov_rm32_r32 || store.Op1Register != load.Op0Register ||
            store.MemoryIndex != Register.None || store.SegmentPrefix != Register.None ||
            !Saved(store.MemoryBase) || store.MemoryBase == save.Op0Register || store.MemoryBase == result.Op0Register) return false;

        int k = before.Length - 5;
        while (k >= 0 && k >= before.Length - 7 && before[k].Mnemonic == Mnemonic.Mov &&
            before[k].Op0Kind == OpKind.Register && Saved(before[k].Op0Register) && before[k].Op0Register != store.MemoryBase) k--;
        if (k < 1) return false;
        var address = before[k];
        var type = before[k - 1];
        if (type.Mnemonic == Mnemonic.Lea) (type, address) = (address, type);
        return address is { Code: Code.Lea_r64_m, Op0Register: Register.RDX } &&
            At(address, store.MemoryBase, store.MemoryDisplacement64) &&
            type is { Code: Code.Mov_r64_rm64, Op0Register: Register.RCX, IsIPRelativeMemoryOperand: true } &&
            usages.Any(u => u.Site == type.IP && u.Usage.Kind == 1 && u.Usage.Value == field.Type);
    }
}

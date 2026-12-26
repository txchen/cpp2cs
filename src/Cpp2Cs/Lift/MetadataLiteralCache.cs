using Iced.Intel;
using static Iced.Intel.Register;

namespace Cpp2Cs;

static class MetadataLiteralCache
{
    static bool Pair(Instruction op, Mnemonic mnemonic, Register dest, Register source) =>
        op.Mnemonic == mnemonic && op.Op0Register == dest && op.Op1Register == source;

    static bool Memory(Instruction op, Code code, Register reg, Register basis, ulong displacement = 0, Register index = None, int scale = 1) =>
        op.Code == code && (op.Op0Kind == OpKind.Memory ? op.Op1Register : op.Op0Register) == reg &&
        op.MemoryBase == basis && op.MemoryIndex == index && op.MemoryIndexScale == scale && op.MemoryDisplacement64 == displacement;

    static bool Global(Instruction op, Register dest) =>
        op.Code == Code.Mov_r64_rm64 && op.Op0Register == dest && op.MemoryBase == RIP;

    public static ulong? Store(BasicBlock[] blocks, Func<ulong, bool> createsString, Func<ulong, bool> writable)
    {
        var incoming = blocks.SelectMany(b => b.Edges).ToLookup(e => e.Target);
        var byStart = blocks.ToDictionary(b => b.Start);
        if (blocks.Length == 0 || blocks[0].Instructions is not [.., var read, var copy, var invert, var test, var tagged] ||
            blocks[0].Instructions[..^5].Any(op => op.Mnemonic is not (Mnemonic.Push or Mnemonic.Sub or Mnemonic.Mov or Mnemonic.Movzx or Mnemonic.Xor) ||
                op.Op0Kind == OpKind.Memory || op.Op1Kind == OpKind.Memory) ||
            !Memory(read, Code.Xadd_rm64_r64, RCX, RDI) || !read.HasLockPrefix ||
            !Pair(copy, Mnemonic.Movzx, R8D, CL) || invert is not { Code: Code.Not_rm8, Op0Register: R8L } ||
            test is not { Code: Code.Test_rm8_imm8, Op0Register: R8L, Immediate8: 1 } || tagged.Mnemonic != Mnemonic.Je ||
            !byStart.TryGetValue(tagged.NearBranchTarget, out var decode) || incoming[decode.Start].Count() != 1 ||
            decode.Instructions is not [var index, var tag, var shift, var mask, var kind, var adjust, var bound, var outside] ||
            !Pair(index, Mnemonic.Mov, R8D, ECX) || !Pair(tag, Mnemonic.Mov, EAX, ECX) ||
            shift is not { Code: Code.Shr_rm32_1, Op0Register: R8D } || mask is not { Code: Code.And_rm32_imm32, Op0Register: R8D, Immediate32: 0x0fffffff } ||
            kind is not { Code: Code.Shr_rm32_imm8, Op0Register: EAX, Immediate8: 29 } || adjust is not { Code: Code.Dec_rm32, Op0Register: EAX } ||
            bound is not { Code: Code.Cmp_rm32_imm8, Op0Register: EAX, Immediate8: 5 } || outside.Mnemonic != Mnemonic.Ja ||
            !byStart.TryGetValue(outside.NextIP, out var dispatch) || incoming[dispatch.Start].Count() != 1 ||
            dispatch.Instructions is not [{ Code: Code.Lea_r64_m, Op0Register: R11, MemoryBase: RIP }, { Code: Code.Cdqe }, var save,
                { Code: Code.Mov_r32_rm32, Op0Register: EDX, MemoryBase: R11, MemoryIndex: RAX, MemoryIndexScale: 4 }, var add, { Mnemonic: Mnemonic.Jmp, Op0Register: RDX }] ||
            !Memory(save, Code.Mov_rm64_r64, RBX, RSP, 48) || !Pair(add, Mnemonic.Add, RDX, R11) ||
            dispatch.Edges.FirstOrDefault(e => e.Kind == "case" && e.Cases is [4]) is not { } literal ||
            !byStart.TryGetValue(literal.Target, out var lookup) || incoming[lookup.Start].Count() != 1) return null;

        if (lookup.Instructions is not [var cache, var offset, var load, var check, var hit] || !Global(cache, RAX) ||
            !Memory(offset, Code.Lea_r64_m, RBX, None, 0, R8, 8) || !Memory(load, Code.Mov_r64_rm64, R9, RBX, 0, RAX) ||
            !Pair(check, Mnemonic.Test, R9, R9) || hit.Mnemonic != Mnemonic.Jne ||
            !byStart.TryGetValue(hit.NextIP, out var miss) || incoming[miss.Start].Count() != 1 ||
            miss.Instructions is not [var data, var header, var table, var blob, var entry, var start, var position, var length, var address,
                { Code: Code.Call_rel32_64 } create, var result, var reload, var store] ||
            !Global(data, R8) || !Global(header, RAX) || !Memory(table, Code.Movsxd_r64_rm32, RDX, RAX, 8) ||
            !Memory(blob, Code.Movsxd_r64_rm32, RAX, RAX, 16) || !Pair(entry, Mnemonic.Add, RDX, RBX) || !Pair(start, Mnemonic.Add, RAX, R8) ||
            !Memory(position, Code.Movsxd_r64_rm32, RCX, RDX, 4, R8) || !Memory(length, Code.Mov_r32_rm32, EDX, RDX, 0, R8) ||
            !Pair(address, Mnemonic.Add, RCX, RAX) || !createsString(create.NearBranchTarget) || !Pair(result, Mnemonic.Mov, R9, RAX) ||
            !Global(reload, RAX) || reload.IPRelativeMemoryAddress != cache.IPRelativeMemoryAddress ||
            !Memory(store, Code.Mov_rm64_r64, R9, RBX, 0, RAX) ||
            !byStart.TryGetValue(store.NextIP, out var publish) || publish.Instructions is not [var ready, var skip] ||
            !Pair(ready, Mnemonic.Test, R9, R9) || skip.Mnemonic != Mnemonic.Je || skip.NextIP != hit.NearBranchTarget ||
            !byStart.TryGetValue(skip.NextIP, out var write) || write.Instructions is not [var slot] ||
            !Memory(slot, Code.Mov_rm64_r64, R9, RDI) || skip.NearBranchTarget != slot.NextIP) return null;

        ulong[] globals = [cache.IPRelativeMemoryAddress, data.IPRelativeMemoryAddress, header.IPRelativeMemoryAddress];
        if (globals.Distinct().Count() != 3 || globals.Any(a => (a & 7) != 0 || !writable(a))) return null;
        if (blocks.SelectMany(b => b.Instructions).Any(op => op.SegmentPrefix != None || op.HasRepPrefix || op.HasRepnePrefix ||
            op.HasLockPrefix && op.IP != read.IP)) return null;
        return store.IP;
    }
}

using System.Buffers.Binary;
using Iced.Intel;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class RuntimeExports
{
    public static Instruction[] Instructions(IBinaryImage pe, ulong entry, ulong[] entries, bool conditional = false, bool indirectCalls = false, int limit = 12)
    {
        int index = Array.BinarySearch(entries, entry);
        if (index >= 0) return [];
        var region = pe.Region(entry);
        if (region.Owner?.HasHandler == true) return [];
        ulong end = ~index < entries.Length ? Math.Min(region.End, entries[~index]) : region.End;
        List<Instruction> ops = [];
        for (ulong ip = entry; ip < end && ops.Count < limit;)
        {
            int length = (int)Math.Min(15, end - ip);
            ReadOnlySpan<byte> code = [];
            while (length > 0)
            {
                try { code = pe.Read(ip, length, SectionCharacteristics.MemExecute); break; }
                catch (InvalidDataException) { length--; }
            }
            if (length == 0) break;
            var op = new Amd64().Decode(code, ip);
            if (op.IsInvalid) break;
            ops.Add(op);
            if (op.FlowControl is not (FlowControl.Next or FlowControl.Call) &&
                !(conditional && op.FlowControl == FlowControl.ConditionalBranch) &&
                !(indirectCalls && op.FlowControl == FlowControl.IndirectCall)) return ops.ToArray();
            ip = op.NextIP;
        }
        return [];
    }

    public static bool ResolvesTypeSlot(IBinaryImage pe, ulong entry, ulong[] entries, ulong types)
    {
        bool Slot(Instruction op) => op.MemoryBase == Register.RCX && op.MemoryIndex == Register.None && op.MemoryDisplacement64 == 0 && op.SegmentPrefix == Register.None;
        var ops = Instructions(pe, entry, entries, conditional: true);
        return ops is [var read, var tag, var skip, var shift, var mask, var table, var descriptor, var store, var ret] &&
            read is { Code: Code.Mov_r64_rm64, Op0Register: Register.RAX } && Slot(read) &&
            tag is { Code: Code.Test_AL_imm8, Immediate8: 1 } && skip.Mnemonic == Mnemonic.Je && skip.NearBranchTarget == ret.IP &&
            shift is { Code: Code.Shr_rm32_1, Op0Register: Register.EAX } && mask is { Code: Code.And_EAX_imm32, Immediate32: 0x0fffffff } &&
            table is { Code: Code.Lea_r64_m, Op0Register: Register.RDX, IsIPRelativeMemoryOperand: true, SegmentPrefix: Register.None } && table.IPRelativeMemoryAddress == types &&
            descriptor is { Code: Code.Mov_r64_rm64, Op0Register: Register.RAX, MemoryBase: Register.RDX, MemoryIndex: Register.RAX, MemoryIndexScale: 8, MemoryDisplacement64: 0, SegmentPrefix: Register.None } &&
            store is { Code: Code.Mov_rm64_r64, Op1Register: Register.RAX } && Slot(store) && ret.Code == Code.Retnq;
    }

    public static ulong? StaticFieldsOffset(IBinaryImage pe, ulong[] entries)
    {
        if (Entry(pe, "il2cpp_class_get_static_field_data") is not ulong entry) return null;
        var arg0 = Abi.For(pe.Format).Argument(0, false).Register;
        var trace = PhysicalMethods.Trace(pe, entry, entries.Append(entry).Distinct().Order().ToArray());
        return trace.Complete && !trace.Handler && trace.Instructions is [{ Code: Iced.Intel.Code.Mov_r64_rm64, Op0Register: Iced.Intel.Register.RAX, MemoryIndex: Iced.Intel.Register.None, SegmentPrefix: Iced.Intel.Register.None } read, { Code: Iced.Intel.Code.Retnq }] && read.MemoryBase == arg0 ? read.MemoryDisplacement64 : null;
    }

    static ulong? Tail(IBinaryImage pe, ulong entry, ReadOnlySpan<byte> prefix, ulong[] entries)
    {
        try
        {
            int length = prefix.Length + 5;
            var code = pe.Read(entry, length, SectionCharacteristics.MemExecute);
            int index = Array.BinarySearch(entries, entry);
            if (index >= 0 || ~index < entries.Length && entries[~index] < entry + (uint)length ||
                pe.Region(entry) is var region && (region.Owner?.HasHandler == true || region.End < entry + (uint)length) ||
                !code.StartsWith(prefix) || code[prefix.Length] != 0xe9) return null;
            ulong target = unchecked(entry + (uint)length + (ulong)BinaryPrimitives.ReadInt32LittleEndian(code[^4..]));
            pe.Read(target, 1, SectionCharacteristics.MemExecute);
            return Array.BinarySearch(entries, target) < 0 ? target : null;
        }
        catch (InvalidDataException) { return null; }
    }

    public static bool PlainReferenceStores(IBinaryImage pe, ulong[] entries)
    {
        return Abi.For(pe.Format) is Win64 &&
            Entry(pe, "il2cpp_gc_has_strict_wbarriers") is ulong strict &&
            Instructions(pe, strict, entries) is
                [{ Mnemonic: Mnemonic.Xor, Op0Register: Register.AL, Op1Register: Register.AL, Length: 2 }, { Code: Code.Retnq, Length: 1 }] &&
            Entry(pe, "il2cpp_gc_wbarrier_set_field") is ulong setter &&
            Instructions(pe, setter, entries) is
                [{ Code: Code.Mov_rm64_r64, MemoryBase: Register.RDX, MemoryIndex: Register.None, MemoryDisplacement64: 0,
                    Op1Register: Register.R8, Length: 3 }, { Code: Code.Retnq, Length: 1 }];
    }

    public static ulong? BarrierMark(IBinaryImage pe, ulong export, ulong[] entries)
    {
        var store = Tail(pe, export, [0x48, 0x8b, 0xca, 0x49, 0x8b, 0xd0], entries);
        return store is ulong entry ? Tail(pe, entry, [0x48, 0x89, 0x11], entries) : null;
    }

    public static ulong? CardTable(IBinaryImage pe, ulong mark, ulong[] entries)
    {
        try
        {
            var bytes = pe.Read(mark, 22, SectionCharacteristics.MemExecute);
            int index = Array.BinarySearch(entries, mark);
            if (index >= 0 || ~index < entries.Length && entries[~index] < mark + 22 || pe.Region(mark).End < mark + 22 || pe.Region(mark).Owner?.HasHandler == true ||
                !bytes[..7].SequenceEqual((ReadOnlySpan<byte>)[0x48, 0xc1, 0xe9, 11, 0x48, 0x8b, 0x05]) ||
                !bytes[11..].SequenceEqual((ReadOnlySpan<byte>)[0x80, 0x3c, 0x08, 0, 0x75, 4, 0xc6, 4, 8, 1, 0xc3])) return null;
            return unchecked(mark + 11 + (ulong)BinaryPrimitives.ReadInt32LittleEndian(bytes[7..]));
        }
        catch (InvalidDataException) { return null; }
    }

    public static bool ForwardsTo(IBinaryImage pe, ulong entry, ulong? target, ulong[] entries)
    {
        if (target == null || Array.BinarySearch(entries, entry) >= 0) return false;
        for (int i = 0; i <= 2; i++)
        {
            if (entry == target) return true;
            if (i == 2 || Tail(pe, entry, [], entries) is not ulong next) break;
            entry = next;
        }
        return false;
    }

    public static ulong ResolveThunk(IBinaryImage pe, ulong entry, ulong[] entries)
    {
        for (int i = 0; i < 2; i++)
        {
            if (Array.BinarySearch(entries, entry) >= 0 || Tail(pe, entry, [], entries) is not ulong next) break;
            entry = next;
        }
        return entry;
    }

    public static bool UsesNoCallerStackArgs(IBinaryImage pe, ulong entry, ulong[] entries)
    {
        ulong resolved = ResolveThunk(pe, entry, entries);
        if (Array.BinarySearch(entries, resolved) >= 0) return false;
        PhysicalMethod trace;
        try { trace = PhysicalMethods.Trace(pe, resolved, entries.Append(resolved).Order().ToArray()); }
        catch (InvalidDataException) { return false; }
        if (!trace.Complete || trace.Handler || trace.Instructions.Length is 0 or > 256) return false;
        var blocks = ControlFlow.Split(trace, resolved, entries.ToHashSet()).ToDictionary(b => b.Start);
        long callerArgStart = Abi.For(pe.Format) is Win64 ? 0x28 : 0x08;
        var info = new InstructionInfoFactory();
        Dictionary<ulong, long> depths = new() { [resolved] = 0 };
        Queue<ulong> work = new([resolved]);
        while (work.TryDequeue(out ulong start))
        {
            if (!blocks.TryGetValue(start, out var block)) continue;
            long depth = depths[start];
            foreach (var op in block.Instructions)
            {
                if (op.FlowControl is FlowControl.IndirectBranch or FlowControl.IndirectCall) return false;
                if (op.MemoryBase == Register.RBP || op.MemoryIndex == Register.RBP || op.MemoryIndex == Register.RSP) return false;
                if (op.Mnemonic == Mnemonic.Lea && op.MemoryBase == Register.RSP) return false;
                if (op.MemoryBase == Register.RSP)
                {
                    if (op.MemoryIndex != Register.None) return false;
                    int accessSize = op.MemorySize.GetSize();
                    if (accessSize <= 0 || depth + (long)op.MemoryDisplacement64 + accessSize > callerArgStart) return false;
                }
                bool rspAdjust = op.Op0Register == Register.RSP && op.Mnemonic is Mnemonic.Sub or Mnemonic.Add && op.Op1Kind is OpKind.Immediate8to64 or OpKind.Immediate32to64;
                bool stackOp = (op.Code == Code.Push_r64 && op.Op0Register != Register.RSP) || op.Code is Code.Pushq_imm8 or Code.Pushq_imm32 || (op.Code == Code.Pop_r64 && op.Op0Register != Register.RSP);
                if (op.FlowControl == FlowControl.Next && !rspAdjust && !stackOp)
                {
                    for (int k = 0; k < op.OpCount; k++)
                        if (op.GetOpKind(k) == OpKind.Register && op.GetOpRegister(k).GetFullRegister() == Register.RSP)
                            return false;
                    foreach (var r in info.GetInfo(op).GetUsedRegisters())
                    {
                        if (r.Register.GetFullRegister() != Register.RSP) continue;
                        if (r.Access != OpAccess.Read || op.MemoryBase != Register.RSP) return false;
                    }
                }
                if (op.FlowControl == FlowControl.Next)
                {
                    if (rspAdjust) depth += (op.Mnemonic == Mnemonic.Sub ? -1 : 1) * (long)op.GetImmediate(1);
                    else if (op.Code is Code.Push_r64 or Code.Pushq_imm8 or Code.Pushq_imm32) depth -= 8;
                    else if (op.Code == Code.Pop_r64 && op.Op0Register != Register.RSP) depth += 8;
                }
            }
            foreach (var edge in block.Edges)
            {
                if (edge.Kind == "tail call" || !blocks.ContainsKey(edge.Target)) return false;
                if (!depths.TryGetValue(edge.Target, out long prev))
                {
                    depths[edge.Target] = depth;
                    work.Enqueue(edge.Target);
                }
                else if (prev != depth) return false;
            }
        }
        return true;
    }

    public static ulong? InnerRaise(IBinaryImage pe, ulong export, ulong[] entries)
    {
        var ops = Instructions(pe, export, entries);
        return ops is [
            { Code: Code.Sub_rm64_imm8, Op0Register: Register.RSP, Immediate8: 40 },
            { Mnemonic: Mnemonic.Xor, Op0Register: Register.EDX, Op1Register: Register.EDX },
            { Code: Code.Call_rel32_64 } next,
            { Mnemonic: Mnemonic.Int3 or Mnemonic.Ud2 }
        ] ? next.NearBranchTarget : null;
    }

    public static ulong? InnerObjectNew(IBinaryImage pe, ulong export, ulong[] entries)
    {
        ulong resolved = ResolveThunk(pe, export, entries);
        try
        {
            var code = pe.Read(resolved, 32, SectionCharacteristics.MemExecute);
            var decoder = Decoder.Create(64, code.ToArray(), resolved);
            var first = decoder.Decode();
            var second = decoder.Decode();
            var third = decoder.Decode();
            if (first is not { Code: Code.Sub_rm64_imm8, Op0Register: Register.RSP, Immediate8: 40 } || second.Code != Code.Call_rel32_64)
                return resolved != export ? resolved : null;
            static bool Epilogue(Instruction add, Instruction ret) =>
                add is { Code: Code.Add_rm64_imm8, Op0Register: Register.RSP, Immediate8: 40 } && ret.Code == Code.Retnq;
            if (Epilogue(third, decoder.Decode()))
                return second.NearBranchTarget;
            if (third.FlowControl == FlowControl.UnconditionalBranch)
            {
                var tailCode = pe.Read(third.NearBranchTarget, 16, SectionCharacteristics.MemExecute);
                var tailDecoder = Decoder.Create(64, tailCode.ToArray(), third.NearBranchTarget);
                if (Epilogue(tailDecoder.Decode(), tailDecoder.Decode()))
                    return second.NearBranchTarget;
            }
        }
        catch (InvalidDataException) { }
        return resolved != export ? resolved : null;
    }

    public static bool IsRaiseExceptionWrapper(IBinaryImage pe, ulong target, ulong? raiseExport, ulong? innerRaise, ulong[] entries)
    {
        if (raiseExport == null && innerRaise == null) return false;
        if (ForwardsTo(pe, target, raiseExport, entries) || ForwardsTo(pe, target, innerRaise, entries)) return true;
        ulong resolved = ResolveThunk(pe, target, entries);
        if (Array.BinarySearch(entries, resolved) >= 0) return false;
        var ops = Instructions(pe, resolved, entries, limit: 24);
        if (ops.Length is < 2 or > 24 || ops.Any(i => i.FlowControl == FlowControl.Return)) return false;
        var last = ops[^1];
        if (last.Mnemonic is Mnemonic.Int3 or Mnemonic.Ud2)
        {
            var call = ops[^2];
            return call.FlowControl is FlowControl.Call or FlowControl.UnconditionalBranch &&
                (ForwardsTo(pe, call.NearBranchTarget, raiseExport, entries) || ForwardsTo(pe, call.NearBranchTarget, innerRaise, entries));
        }
        return last.FlowControl == FlowControl.UnconditionalBranch &&
            (ForwardsTo(pe, last.NearBranchTarget, raiseExport, entries) || ForwardsTo(pe, last.NearBranchTarget, innerRaise, entries));
    }

    public static bool IsCompareExchangeHelper(IBinaryImage pe, ulong target, ulong? mark, ulong[] entries)
    {
        ulong resolved = ResolveThunk(pe, target, entries);
        if (Array.BinarySearch(entries, resolved) >= 0) return false;
        ulong? resolvedMark = mark is ulong m ? ResolveThunk(pe, m, entries) : null;
        bool IsMark(ulong addr) =>
            (mark != null && ForwardsTo(pe, addr, mark, entries)) ||
            (resolvedMark != null && (addr == resolvedMark || ForwardsTo(pe, addr, resolvedMark, entries)));
        if (pe.Format != BinaryFormat.Pe64Win64 || mark == null) return false;
        var ops = Instructions(pe, resolved, entries, limit: 12);
        if (ops is not [var push, var sub, var save, var load, var cas, var select, var call, var result, var add, var pop, var ret])
            return false;

        static bool Copy(Instruction op, Register dest, Register source) =>
            op.Mnemonic == Mnemonic.Mov && op.Op0Register == dest && op.Op1Register == source;
        var saved = push.Op0Register;
        return push.Mnemonic == Mnemonic.Push && TypedReturn.IsNonvolatile(saved) &&
            sub.Code == Code.Sub_rm64_imm8 && sub.Op0Register == Register.RSP && sub.Immediate8 == 32 &&
            Copy(save, saved, Register.R8) && Copy(load, Register.RAX, Register.R8) &&
            cas.HasLockPrefix && cas.Code == Code.Cmpxchg_rm64_r64 && cas.Op0Kind == OpKind.Memory &&
            cas.MemoryBase == Register.RCX && cas.MemoryIndex == Register.None && cas.MemoryDisplacement64 == 0 &&
            cas.SegmentPrefix == Register.None && cas.Op1Register == Register.RDX &&
            select.Mnemonic == Mnemonic.Cmovne && select.Op0Register == saved && select.Op1Register == Register.RAX &&
            call.Code == Code.Call_rel32_64 && IsMark(call.NearBranchTarget) &&
            Copy(result, Register.RAX, saved) &&
            add.Code == Code.Add_rm64_imm8 && add.Op0Register == Register.RSP && add.Immediate8 == 32 &&
            pop.Mnemonic == Mnemonic.Pop && pop.Op0Register == saved && TypedReturn.IsReturn(ret);
    }

    public static ulong? Entry(IBinaryImage pe, string exportName) => pe.TryResolveSymbol(exportName);
}

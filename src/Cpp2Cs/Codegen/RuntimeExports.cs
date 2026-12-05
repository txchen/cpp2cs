using System.Buffers.Binary;
using Iced.Intel;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class RuntimeExports
{
    public static Instruction[] Instructions(PeImage pe, ulong entry, ulong[] entries, bool conditional = false)
    {
        int index = Array.BinarySearch(entries, entry);
        if (index >= 0) return [];
        var region = pe.Region(entry);
        if (region.Owner?.HasHandler == true) return [];
        ulong end = ~index < entries.Length ? Math.Min(region.End, entries[~index]) : region.End;
        List<Instruction> ops = [];
        for (ulong ip = entry; ip < end && ops.Count < 12;)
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
            if (op.FlowControl is not (FlowControl.Next or FlowControl.Call) && !(conditional && op.FlowControl == FlowControl.ConditionalBranch)) return ops.ToArray();
            ip = op.NextIP;
        }
        return [];
    }

    public static bool ResolvesTypeSlot(PeImage pe, ulong entry, ulong[] entries, ulong types)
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

    public static ulong? StaticFieldsOffset(PeImage pe, ulong[] entries)
    {
        if (Entry(pe, "il2cpp_class_get_static_field_data") is not ulong entry) return null;
        var trace = PhysicalMethods.Trace(pe, entry, entries.Append(entry).Distinct().Order().ToArray());
        return trace.Complete && !trace.Handler && trace.Instructions is [{ Code: Iced.Intel.Code.Mov_r64_rm64, Op0Register: Iced.Intel.Register.RAX, MemoryBase: Iced.Intel.Register.RCX, MemoryIndex: Iced.Intel.Register.None, SegmentPrefix: Iced.Intel.Register.None } read, { Code: Iced.Intel.Code.Retnq }] ? read.MemoryDisplacement64 : null;
    }

    static ulong? Tail(PeImage pe, ulong entry, ReadOnlySpan<byte> prefix, ulong[] entries)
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

    public static ulong? BarrierMark(PeImage pe, ulong export, ulong[] entries)
    {
        var store = Tail(pe, export, [0x48, 0x8b, 0xca, 0x49, 0x8b, 0xd0], entries);
        return store is ulong entry ? Tail(pe, entry, [0x48, 0x89, 0x11], entries) : null;
    }

    public static ulong? CardTable(PeImage pe, ulong mark, ulong[] entries)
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

    public static bool ForwardsTo(PeImage pe, ulong entry, ulong? target, ulong[] entries)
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

    public static ulong? Entry(PeImage pe, string exportName)
    {
        var directory = pe.Exports;
        if (directory.RelativeVirtualAddress <= 0 || directory.Size < 40) return null;
        ulong start = pe.Base + (uint)directory.RelativeVirtualAddress;
        const SectionCharacteristics read = SectionCharacteristics.MemRead;
        uint Word(ulong address) => BinaryPrimitives.ReadUInt32LittleEndian(pe.Read(address, 4, read));
        uint functions = Word(start + 20), count = Word(start + 24);
        if (count > 100000 || functions > 100000) return null;
        ulong entries = pe.Base + Word(start + 28), names = pe.Base + Word(start + 32), ordinals = pe.Base + Word(start + 36);
        ulong? found = null;
        var name = System.Text.Encoding.ASCII.GetBytes(exportName + "\0");
        for (uint i = 0; i < count; i++)
        {
            ulong p = pe.Base + Word(names + 4 * i);
            int n = 0;
            while (n < name.Length && pe.Read(p + (uint)n, 1, read)[0] == name[n]) n++;
            if (n != name.Length) continue;
            ushort ordinal = BinaryPrimitives.ReadUInt16LittleEndian(pe.Read(ordinals + 2 * i, 2, read));
            if (ordinal >= functions || found != null) return null;
            ulong target = pe.Base + Word(entries + 4u * ordinal);
            if (target >= start && target - start < (uint)directory.Size) return null;
            pe.Read(target, 1, SectionCharacteristics.MemExecute);
            found = target;
        }
        return found;
    }
}

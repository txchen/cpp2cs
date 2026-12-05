using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class RuntimeExports
{
    public static ulong? StaticFieldsOffset(PeImage pe, ulong[] entries)
    {
        if (Entry(pe, "il2cpp_class_get_static_field_data") is not ulong entry) return null;
        var trace = PhysicalMethods.Trace(pe, entry, entries.Append(entry).Distinct().Order().ToArray());
        return trace.Complete && !trace.Handler && trace.Instructions is [{ Code: Iced.Intel.Code.Mov_r64_rm64, Op0Register: Iced.Intel.Register.RAX, MemoryBase: Iced.Intel.Register.RCX, MemoryIndex: Iced.Intel.Register.None, SegmentPrefix: Iced.Intel.Register.None } read, { Code: Iced.Intel.Code.Retnq }] ? read.MemoryDisplacement64 : null;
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

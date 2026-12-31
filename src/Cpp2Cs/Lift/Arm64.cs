using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class Arm64
{
    internal static string? Trace(IBinaryImage image, ulong entry, ulong[] entries, Func<ulong, string?> call, Func<ulong, string?> slot)
    {
        int index = Array.BinarySearch(entries, entry);
        if ((entry & 3) != 0) return "incomplete_extent";
        int next = index < 0 ? ~index : index + 1;
        ulong end = next < entries.Length ? entries[next] : ulong.MaxValue;
        HashSet<ulong> visited = [];
        Stack<ulong> pending = new();
        pending.Push(entry);
        while (pending.TryPop(out ulong pc))
        {
            if (!visited.Add(pc)) continue;
            if (pc < entry || pc >= end || visited.Count > 4096 || pc - entry >= 65536)
                return "incomplete_extent";
            uint op;
            try { op = BinaryPrimitives.ReadUInt32LittleEndian(image.Read(pc, 4, SectionCharacteristics.MemExecute)); }
            catch (InvalidDataException) { return "incomplete_extent"; }
            if (op == 0xd65f03c0) continue;
            if ((op & 0xfffffc1f) is 0xd63f0000 or 0xd61f0000) return "external_call";
            if ((op & 0xfc000000) == 0x94000000)
            {
                ulong target = Target(pc, op, 26);
                if (target == pc + 4) return "external_call";
                if (call(target) is { } failure) return failure;
                pending.Push(pc + 4);
                continue;
            }
            if ((op & 0x9f000000) == 0x90000000)
            {
                uint load;
                try { load = BinaryPrimitives.ReadUInt32LittleEndian(image.Read(pc + 4, 4, SectionCharacteristics.MemExecute)); }
                catch (InvalidDataException) { return "incomplete_extent"; }
                if ((load & 0xffc00000) is not (0xf9400000 or 0x91000000) ||
                    ((load >> 5) & 31) != (op & 31)) return "global_access";
                if (slot(PageAddress(pc, op, load)) is { } failure) return failure;
                pending.Push(pc + 4);
                continue;
            }
            if ((op & 0xfc000000) == 0x14000000)
            {
                ulong target = Target(pc, op, 26);
                if (target != entry && Array.BinarySearch(entries, target) >= 0) return "external_call";
                pending.Push(target);
                continue;
            }
            if ((op & 0xff000010) == 0x54000000 || (op & 0x7e000000) == 0x34000000)
                pending.Push(Target(pc, op >> 5, 19));
            else if ((op & 0x7e000000) == 0x36000000)
                pending.Push(Target(pc, op >> 5, 14));
            else if (Reject(op) is string reason) return reason;
            pending.Push(pc + 4);
        }
        return null;
    }

    internal static ulong PageAddress(ulong pc, uint adrp, uint load)
    {
        int pages = (int)((((adrp >> 5) & 0x7ffff) << 2 | (adrp >> 29 & 3)) << 11) >> 11;
        uint scale = (load & 0xffc00000) == 0xf9400000 ? 8u : 1u;
        return unchecked((pc & ~4095UL) + (ulong)(pages * 4096L) + (load >> 10 & 4095) * scale);
    }

    static ulong Target(ulong pc, uint bits, int width) =>
        unchecked(pc + (ulong)((int)(bits << (32 - width)) >> (30 - width)));

    internal static string? Reject(uint op)
    {
        if ((op & 0x1f000000) == 0x10000000 || (op & 0x3b000000) == 0x18000000)
            return "global_access";
        if (op == 0xd503201f) return null;
        if ((op & 0x3a000000) is 0x28000000 or 0x38000000)
            return null;
        if ((op & 0x1f000000) is 0x11000000 or 0x12000000 or 0x13000000 or
            0x0a000000 or 0x0b000000 or 0x1a000000 or 0x1b000000) return null;
        if ((op & 0x9e000000) == 0x0e000000 || (op & 0xfe000000) is 0x1e000000 or 0x5e000000 or 0x7e000000 ||
            (op & 0xff000000) == 0x9e000000)
            return null;
        return "unsupported_instruction";
    }
}

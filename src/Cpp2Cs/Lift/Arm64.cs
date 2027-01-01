using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class Arm64
{
    internal static string? Trace(IBinaryImage image, ulong entry, ulong[] entries, Func<ulong, string?> call,
        NativeAccess access, Dictionary<int, NativeValue> arguments)
    {
        int index = Array.BinarySearch(entries, entry);
        if ((entry & 3) != 0) return "incomplete_extent";
        int next = index < 0 ? ~index : index + 1;
        ulong end = next < entries.Length ? entries[next] : ulong.MaxValue;
        SortedDictionary<ulong, uint> code = [];
        HashSet<ulong> targets = [];
        Stack<ulong> pending = new();
        void Branch(ulong address)
        {
            targets.Add(address);
            pending.Push(address);
        }
        pending.Push(entry);
        while (pending.TryPop(out ulong pc))
        {
            if (code.ContainsKey(pc)) continue;
            if (pc < entry || pc >= end || code.Count >= 4096 || pc - entry >= 65536)
                return "incomplete_extent";
            uint op;
            try { op = BinaryPrimitives.ReadUInt32LittleEndian(image.Read(pc, 4, SectionCharacteristics.MemExecute)); }
            catch (InvalidDataException) { return "incomplete_extent"; }
            code.Add(pc, op);
            if (op == 0xd65f03c0) continue;
            if ((op & 0xfffffc1f) == 0xd61f0000) return "external_call";
            if ((op & 0xfc000000) == 0x14000000)
            {
                ulong target = Target(pc, op, 26);
                if (target != entry && Array.BinarySearch(entries, target) >= 0) return "external_call";
                Branch(target);
                continue;
            }
            if ((op & 0xff000010) == 0x54000000 || (op & 0x7e000000) == 0x34000000)
                Branch(Target(pc, op >> 5, 19));
            else if ((op & 0x7e000000) == 0x36000000) Branch(Target(pc, op >> 5, 14));
            else if ((op & 0xfc000000) != 0x94000000 && (op & 0xfffffc1f) != 0xd63f0000 && !Supported(op))
                return "unsupported_instruction";
            pending.Push(pc + 4);
        }

        return Analyze(code, entry, targets, call, access, arguments);
    }

    static string? Analyze(SortedDictionary<ulong, uint> code, ulong entry, HashSet<ulong> targets,
        Func<ulong, string?> call, NativeAccess access, Dictionary<int, NativeValue> arguments)
    {
        var registers = new NativeValue[32];
        foreach (var (id, value) in arguments) registers[id - Arm64Call.X0] = value;
        ulong fallthrough = entry;
        HashSet<uint> unusedPages = [];
        foreach (var (pc, op) in code)
        {
            if (pc != fallthrough || targets.Contains(pc))
            {
                if (unusedPages.Count != 0 || pc == fallthrough && registers.Any(v => v.ImageDerived)) return "global_access";
                Array.Clear(registers);
            }
            fallthrough = pc + 4;
            uint rd = op & 31, rn = (op >> 5) & 31;
            var source = registers[rn];
            if ((op & 0xfc000000) == 0x94000000 || (op & 0xfffffc1f) == 0xd63f0000)
            {
                if (unusedPages.Count != 0 || registers.Any(v => v.Kind == Origin.Tainted)) return "global_access";
                if ((op & 0xfc000000) == 0x94000000)
                {
                    ulong target = Target(pc, op, 26);
                    if (target == pc + 4) return "external_call";
                    if (call(target) is { } failure) return failure;
                }
                else if (access.VirtualCall(source, registers[0], pc, Arm64Call.GuestRegister(rn)) is { } failure) return failure;
                Array.Clear(registers);
                continue;
            }
            if (op == 0xd65f03c0 || op == 0xd503201f) continue;
            if ((op & 0x1c000000) == 0x14000000)
            {
                if (registers.Any(v => v.ImageDerived)) return "global_access";
                continue;
            }
            if ((op & 0x3fe00000) == 0x3a400000) continue;
            if ((op & 0x1e000000) is 0x0e000000 or 0x1e000000)
            {
                if (WritesGeneralRegister(op)) registers[rd] = default;
                else if (source.ImageDerived && CopiesFromGeneralRegister(op)) return "global_access";
                continue;
            }
            bool vector = (op & 0x04000000) != 0;
            NativeValue assigned = default;
            if ((op & 0x1f000000) == 0x10000000)
            {
                if (rd == 31) return "global_access";
                if ((op >> 31) != 0)
                {
                    if (!unusedPages.Add(rd)) return "global_access";
                    assigned = new(Origin.Page, PageAddress(pc, op, 0));
                }
                else
                {
                    ulong address = unchecked(pc + (ulong)Immediate(op));
                    if (access.Read(address, 1) is { } failure) return failure;
                    assigned = access.Address(address);
                }
            }
            else if ((op & 0x3b000000) == 0x18000000)
            {
                int kind = (int)(op >> 30);
                if (kind == 3) return "global_access";
                int width = vector ? 4 << kind : kind == 1 ? 8 : 4;
                ulong address = Target(pc, op >> 5, 19);
                if (access.Read(address, width) is { } failure) return failure;
                if (vector) continue;
                if (width == 8) assigned = access.Pointer(address);
            }
            else if ((op & 0xbf800000) == 0x91000000 && source.Kind is Origin.Page or Origin.Image)
            {
                uint delta = (op >> 10 & 4095) << ((op & 0x400000) == 0 ? 0 : 12);
                ulong address = (op & 0x40000000) == 0 ? source.Address + delta : source.Address - delta;
                if (access.Read(address, 1, true) is { } failure) return failure;
                unusedPages.Remove(rn);
                if (rd == 31) return "global_access";
                assigned = access.Address(address);
            }
            else if ((op & 0x3a000000) is 0x28000000 or 0x38000000)
            {
                bool pair = (op & 0x3a000000) == 0x28000000;
                bool load = (op & 0x00400000) != 0;
                int width = 1 << (int)(op >> 30);
                uint offset = (op >> 10 & 4095) * (uint)width;
                bool registerOffset = (op & 0x3b200c00) == 0x38200800;
                if (source.Kind == Origin.Tainted || registerOffset && registers[op >> 16 & 31].ImageDerived)
                    return "global_access";
                if (!vector && !load && (pair || (op & 0x00800000) == 0) &&
                    (registers[rd].ImageDerived || pair && registers[op >> 10 & 31].ImageDerived))
                    return "global_access";
                if (source.Kind == Origin.Slot)
                {
                    if ((op & 0xfffffc00) != 0xf9400000) return "global_access";
                }
                else if (source.Kind is Origin.Page or Origin.Image)
                {
                    bool indexed = (op & 0x3be00c00) == 0x38600800;
                    if (indexed)
                    {
                        var mask = registers[op >> 16 & 31];
                        if (mask.Kind != Origin.Mask || mask.Address > 65535) return "global_access";
                        width += (int)mask.Address * ((op & 0x1000) == 0 ? 1 : width);
                        offset = 0;
                    }
                    else if ((op & 0x3bc00000) != 0x39400000) return "global_access";
                    ulong address = source.Address + offset;
                    bool pointer = !vector && !indexed && width == 8;
                    if (access.Read(address, width, pointer) is { } failure) return failure;
                    if (pointer) assigned = access.Pointer(address);
                    unusedPages.Remove(rn);
                }
                else if ((op & 0x3b000000) == 0x39000000)
                {
                    bool pointer = (op & 0xffc00000) == 0xf9400000;
                    if (vector && (op & 0x00800000) != 0)
                    {
                        width = 16;
                        offset = (op >> 10 & 4095) * 16;
                    }
                    assigned = access.Project(source, offset, width, pointer);
                    if (pointer && assigned.Kind == Origin.Unknown) assigned = source.Load(offset);
                }
                if (pair ? (op & 0x800000) != 0 : (op & 0x01000400) == 0x400) registers[rn] = default;
                if (vector || !load && (pair || (op & 0x00800000) == 0)) continue;
                if (pair) registers[op >> 10 & 31] = default;
            }
            else if ((op & 0xffe0ffe0) == 0xaa0003e0) assigned = registers[op >> 16 & 31];
            else if (UsesImageAddress(op, registers))
            {
                if (rd == 31 && (op & 0x3f000000) == 0x11000000) return "global_access";
                assigned = new(Origin.Tainted);
            }
            else if ((op & 0xffffc000) == 0x12000000)
                assigned = new(Origin.Mask, (1UL << (int)((op >> 10 & 15) + 1)) - 1);
            if (rd != 31) registers[rd] = assigned;
        }
        return unusedPages.Count == 0 ? null : "global_access";
    }

    static bool WritesGeneralRegister(uint op)
    {
        // UMOV and SMOV copy one vector lane. Scalar conversions and FMOV share the integer conversion encoding.
        if ((op & 0xbfe0fc00) is 0x0e003c00 or 0x0e002c00) return true;
        if ((op & 0x5f200000) == 0x1e000000) return (op >> 16 & 7) <= 1;
        return (op & 0x5f20fc00) == 0x1e200000 && (op >> 16 & 7) is 0 or 1 or 4 or 5 or 6;
    }

    static bool CopiesFromGeneralRegister(uint op) =>
        (op & 0x5f27fc00) == 0x1e270000 || (op & 0xbfe0fc00) is 0x0e000c00 or 0x0e001c00;

    static bool UsesImageAddress(uint op, NativeValue[] registers)
    {
        if ((op & 0x1f800000) == 0x12800000)
            return (op & 0x60000000) == 0x60000000 && registers[op & 31].ImageDerived;
        if (registers[op >> 5 & 31].ImageDerived) return true;
        if ((op & 0x1f800000) == 0x13000000)
            return (op & 0x60000000) == 0x20000000 && registers[op & 31].ImageDerived;
        uint family = op & 0x1f000000;
        if (family is 0x11000000 or 0x12000000) return false;
        return registers[op >> 16 & 31].ImageDerived || family == 0x1b000000 && registers[op >> 10 & 31].ImageDerived;
    }

    static int Immediate(uint op) => (int)((((op >> 5) & 0x7ffff) << 2 | (op >> 29 & 3)) << 11) >> 11;

    internal static ulong PageAddress(ulong pc, uint adrp, uint load)
    {
        uint scale = (load & 0xffc00000) == 0xf9400000 ? 8u : 1u;
        return unchecked((pc & ~4095UL) + (ulong)(Immediate(adrp) * 4096L) + (load >> 10 & 4095) * scale);
    }

    static ulong Target(ulong pc, uint bits, int width) =>
        unchecked(pc + (ulong)((int)(bits << (32 - width)) >> (30 - width)));

    static bool Supported(uint op) => op == 0xd503201f || (op & 0x1f000000) == 0x10000000 ||
        (op & 0x3b000000) == 0x18000000 || (op & 0x3a000000) is 0x28000000 or 0x38000000 ||
        (op & 0x1f000000) is 0x11000000 or 0x12000000 or 0x13000000 or 0x0a000000 or 0x0b000000 or 0x1a000000 or 0x1b000000 ||
        (op & 0x9e000000) == 0x0e000000 || (op & 0xfe000000) is 0x1e000000 or 0x5e000000 or 0x7e000000 ||
        (op & 0xff000000) == 0x9e000000;
}

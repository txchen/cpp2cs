using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

readonly record struct RuntimeFunction(uint Begin, uint End, uint Unwind);

readonly record struct EhCallSite(ulong Start, ulong End, ulong LandingPad, uint Action);

sealed record FunctionExtent(RuntimeFunction Root, RuntimeFunction[] Fragments, bool HasHandler)
{
    public EhCallSite[] CallSites { get; init; } = [];
}

static class PeUnwind
{
    static RuntimeFunction Triple(ReadOnlySpan<byte> bytes) => new(
        BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]),
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..])
    );

    public static FunctionExtent[] Read(PeImage image, DirectoryEntry directory)
    {
        if (directory.Size == 0 && directory.RelativeVirtualAddress == 0)
            return [];
        if (directory.Size <= 0 || directory.Size % 12 != 0 || directory.RelativeVirtualAddress <= 0)
            throw new InvalidDataException("Invalid PE exception directory.");
        ReadOnlySpan<byte> Data(uint rva, int size) =>
            image.Read(image.Base + rva, size, SectionCharacteristics.MemRead);
        var rows = Data((uint)directory.RelativeVirtualAddress, directory.Size);
        Dictionary<RuntimeFunction, RuntimeFunction?> parents = [];
        HashSet<RuntimeFunction> handlers = [];
        Dictionary<RuntimeFunction, EhCallSite[]> scopeTables = [];
        HashSet<ulong> cHandlerSlots = image.ImportSlots("__C_specific_handler", _ => true);
        cHandlerSlots.UnionWith(image.ImportSlots("__C_specific_handler_noexcept", _ => true));
        ulong? cHandlerExport = image.TryResolveSymbol("__C_specific_handler") ?? image.TryResolveSymbol("__C_specific_handler_noexcept");
        uint previousEnd = 0;
        for (int offset = 0; offset < rows.Length; offset += 12)
        {
            var row = Triple(rows[offset..]);
            if (row.Begin < previousEnd || row.End <= row.Begin || row.End - row.Begin > int.MaxValue)
                throw new InvalidDataException("Invalid runtime function range.");
            previousEnd = row.End;
            image.Read(image.Base + row.Begin, (int)(row.End - row.Begin), SectionCharacteristics.MemExecute);
            ReadOnlySpan<byte> Info(int size, int? version)
            {
                try { return Data(row.Unwind, size); }
                catch (InvalidDataException error)
                {
                    throw new InvalidDataException($"Invalid exception directory row {offset / 12}: unwind RVA 0x{row.Unwind:X8}, version {version?.ToString() ?? "unknown"}, required bytes {size}.", error);
                }
            }
            var header = Info(4, null);
            int flags = header[0] >> 3;
            int version = header[0] & 7;
            if ((row.Unwind & 3) != 0 || version is not (1 or 2) || flags > 4)
                throw new InvalidDataException($"Invalid exception directory row {offset / 12}: unwind RVA 0x{row.Unwind:X8}, version {version}, flags {flags}.");
            int trailer = 4 + 2 * ((header[2] + 1) & ~1);
            var info = Info(flags == 0 ? 4 + 2 * header[2] : trailer + (flags == 4 ? 12 : 4), version);
            parents.Add(row, flags == 4 ? Triple(info[trailer..]) : null);
            if ((flags & 3) != 0)
            {
                uint handler = BinaryPrimitives.ReadUInt32LittleEndian(info[trailer..]);
                image.Read(image.Base + handler, 1, SectionCharacteristics.MemExecute);
                handlers.Add(row);
                if (IsCSpecificHandler(image, image.Base + handler, cHandlerSlots, cHandlerExport))
                {
                    var sites = TryReadScopeTable(image, row, row.Unwind + (uint)trailer + 4);
                    if (sites.Length != 0) scopeTables[row] = sites;
                }
            }
        }
        Dictionary<RuntimeFunction, RuntimeFunction> roots = [];
        foreach (var row in parents.Keys)
        {
            var current = row;
            HashSet<RuntimeFunction> path = [];
            while (!roots.ContainsKey(current))
            {
                if (!path.Add(current) || !parents.TryGetValue(current, out var parent))
                    throw new InvalidDataException("Invalid unwind chain.");
                if (parent is null)
                    break;
                current = parent.Value;
            }
            var root = roots.GetValueOrDefault(current, current);
            foreach (var fragment in path)
                roots.Add(fragment, root);
        }
        return parents.Keys.GroupBy(row => roots[row])
            .Select(group => new FunctionExtent(group.Key, group.ToArray(), group.Any(handlers.Contains))
            {
                CallSites = group.SelectMany(row => scopeTables.GetValueOrDefault(row, [])).ToArray()
            })
            .ToArray();
    }

    static bool IsCSpecificHandler(PeImage image, ulong handlerAddress, HashSet<ulong> importSlots, ulong? exportAddress)
    {
        if (exportAddress == handlerAddress) return true;
        if (importSlots.Count == 0) return false;
        try
        {
            var code = image.Read(handlerAddress, 6, SectionCharacteristics.MemExecute);
            if (code[0] == 0xFF && code[1] == 0x25)
            {
                ulong targetSlot = unchecked(handlerAddress + 6 + (ulong)BinaryPrimitives.ReadInt32LittleEndian(code[2..]));
                return importSlots.Contains(targetSlot);
            }
        }
        catch (InvalidDataException) { }
        return false;
    }

    static EhCallSite[] TryReadScopeTable(PeImage image, RuntimeFunction row, ulong scopeOffset)
    {
        if (scopeOffset > uint.MaxValue - 4) return [];
        try
        {
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(image.Read(image.Base + scopeOffset, 4, SectionCharacteristics.MemRead));
            if (count == 0 || count > 4096) return [];
            ulong byteCount = (ulong)count * 16;
            if (byteCount > int.MaxValue || scopeOffset + 4 > uint.MaxValue - byteCount) return [];
            var table = image.Read(image.Base + scopeOffset + 4, (int)byteCount, SectionCharacteristics.MemRead);
            List<EhCallSite> sites = new((int)count);
            for (int i = 0; i < count; i++)
            {
                var entry = table.Slice(i * 16, 16);
                uint begin = BinaryPrimitives.ReadUInt32LittleEndian(entry);
                uint end = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
                uint handler = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
                uint jump = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
                if (begin >= end || begin < row.Begin || end > row.End) return [];
                if (jump != 0)
                {
                    if (jump < row.Begin || jump >= row.End) return [];
                    image.Read(image.Base + jump, 1, SectionCharacteristics.MemExecute);
                }
                if (handler > 1) image.Read(image.Base + handler, 1, SectionCharacteristics.MemExecute);
                ulong landingPad = jump != 0 ? image.Base + jump : (handler > 1 ? image.Base + handler : 0);
                sites.Add(new(image.Base + begin, image.Base + end, landingPad, handler));
            }
            return sites.ToArray();
        }
        catch (InvalidDataException)
        {
            return [];
        }
    }
}

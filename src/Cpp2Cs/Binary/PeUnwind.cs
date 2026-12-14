using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Cpp2Cs;

readonly record struct RuntimeFunction(uint Begin, uint End, uint Unwind);

readonly record struct EhCallSite(ulong Start, ulong End, ulong LandingPad, uint Action);

readonly record struct EhRange(ulong Start, ulong End);

readonly record struct EhCall(ulong Site, string Target);

sealed record EhHandler(
    ulong Funclet,
    ulong[] Continuations,
    string? CppType,
    string[] CatchTypes,
    bool IsCatchAll,
    uint Adjectives)
{
    public bool HasTypeDescriptor { get; init; }
    public bool IsFinallyLowering { get; init; }
    public EhCall[] Calls { get; init; } = [];
}

sealed record EhTryBlock(uint TryLow, uint TryHigh, EhRange[] Ranges, EhHandler[] Handlers);

sealed record FunctionExtent(RuntimeFunction Root, RuntimeFunction[] Fragments, bool HasHandler)
{
    public EhCallSite[] CallSites { get; init; } = [];
    public EhTryBlock[] TryBlocks { get; init; } = [];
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
        Dictionary<RuntimeFunction, EhTryBlock[]> fh4Tables = [];
        List<(RuntimeFunction Row, uint Handler, ulong HandlerDataOffset)> fh4Candidates = [];
        Dictionary<uint, uint> fragmentEnds = [];
        HashSet<ulong> cHandlerSlots = image.ImportSlots("__C_specific_handler", _ => true);
        cHandlerSlots.UnionWith(image.ImportSlots("__C_specific_handler_noexcept", _ => true));
        ulong? cHandlerExport = image.TryResolveSymbol("__C_specific_handler") ?? image.TryResolveSymbol("__C_specific_handler_noexcept");
        HashSet<ulong> fh4Slots = image.ImportSlots("__CxxFrameHandler4", _ => true);
        ulong? fh4Export = image.TryResolveSymbol("__CxxFrameHandler4");
        uint previousEnd = 0;
        for (int offset = 0; offset < rows.Length; offset += 12)
        {
            var row = Triple(rows[offset..]);
            if (row.Begin < previousEnd || row.End <= row.Begin || row.End - row.Begin > int.MaxValue)
                throw new InvalidDataException("Invalid runtime function range.");
            previousEnd = row.End;
            fragmentEnds[row.Begin] = row.End;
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
                ulong handlerDataOffset = row.Unwind + (uint)trailer + 4;
                if (MatchesHandler(image, image.Base + handler, cHandlerSlots, cHandlerExport))
                {
                    var sites = TryReadScopeTable(image, row, handlerDataOffset);
                    if (sites.Length != 0) scopeTables[row] = sites;
                }
                else
                {
                    fh4Candidates.Add((row, handler, handlerDataOffset));
                }
            }
        }
        foreach (var (row, handler, handlerDataOffset) in fh4Candidates)
        {
            bool knownFh4 = MatchesHandler(image, image.Base + handler, fh4Slots, fh4Export);
            var tryBlocks = TryReadFh4TryBlocks(image, row, handlerDataOffset, knownFh4, fragmentEnds);
            if (tryBlocks.Length != 0) fh4Tables[row] = tryBlocks;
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
                CallSites = group.SelectMany(row => scopeTables.GetValueOrDefault(row, [])).ToArray(),
                TryBlocks = group.SelectMany(row => fh4Tables.GetValueOrDefault(row, [])).ToArray()
            })
            .ToArray();
    }

    static bool MatchesHandler(PeImage image, ulong handlerAddress, HashSet<ulong> importSlots, ulong? exportAddress)
    {
        if (exportAddress == handlerAddress) return true;
        if (importSlots.Count == 0 && exportAddress == null) return false;
        ulong current = handlerAddress;
        for (int depth = 0; depth < 2; depth++)
        {
            var code = image.ReadAvailable(current, 6, SectionCharacteristics.MemExecute);
            if (code.Length >= 6 && code[0] == 0xFF && code[1] == 0x25)
            {
                ulong targetSlot = unchecked(current + 6 + (ulong)BinaryPrimitives.ReadInt32LittleEndian(code[2..]));
                return importSlots.Contains(targetSlot);
            }
            if (code.Length >= 5 && code[0] == 0xE9)
            {
                current = unchecked(current + 5 + (ulong)BinaryPrimitives.ReadInt32LittleEndian(code[1..]));
                if (exportAddress == current) return true;
                continue;
            }
            break;
        }
        return false;
    }

    static bool TryReadFh4Unsigned(ReadOnlySpan<byte> data, ref int pos, out uint value)
    {
        value = 0;
        if (pos >= data.Length) return false;
        byte b0 = data[pos];
        if ((b0 & 1) == 0)
        {
            value = (uint)(b0 >> 1);
            pos += 1;
            return true;
        }
        if ((b0 & 3) == 1)
        {
            if (pos + 2 > data.Length) return false;
            value = (uint)(BinaryPrimitives.ReadUInt16LittleEndian(data[pos..]) >> 2);
            pos += 2;
            return true;
        }
        if ((b0 & 7) == 3)
        {
            if (pos + 3 > data.Length) return false;
            uint raw = (uint)(data[pos] | (data[pos + 1] << 8) | (data[pos + 2] << 16));
            value = raw >> 3;
            pos += 3;
            return true;
        }
        if ((b0 & 15) == 7)
        {
            if (pos + 4 > data.Length) return false;
            value = BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]) >> 4;
            pos += 4;
            return true;
        }
        if (pos + 5 > data.Length) return false;
        value = BinaryPrimitives.ReadUInt32LittleEndian(data[(pos + 1)..]);
        pos += 5;
        return true;
    }

    static bool TryReadUInt32(ReadOnlySpan<byte> data, ref int pos, out uint value)
    {
        value = 0;
        if (pos + 4 > data.Length) return false;
        value = BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]);
        pos += 4;
        return true;
    }

    static string? TryReadCppTypeName(PeImage image, uint typeDescRva)
    {
        if (typeDescRva == 0 || typeDescRva > uint.MaxValue - 16) return null;
        var nameBytes = image.ReadAvailable(image.Base + typeDescRva + 16, 128, SectionCharacteristics.MemRead);
        if (nameBytes.Length == 0) return null;
        int end = nameBytes.IndexOf((byte)0);
        if (end <= 0) return null;
        for (int i = 0; i < end; i++)
            if (nameBytes[i] < 0x20 || nameBytes[i] > 0x7E) return null;
        return Encoding.ASCII.GetString(nameBytes[..end]);
    }

    static bool TryReadIpToStateSegment(PeImage image, uint mapRva, uint segBegin, uint segEnd, bool requireReadOnly, List<(uint Begin, uint End, int State)> intervals)
    {
        if (mapRva == 0 || segEnd <= segBegin) return false;
        var mapData = image.ReadAvailable(image.Base + mapRva, 4096, SectionCharacteristics.MemRead, requireReadOnly);
        if (mapData.Length == 0) return false;
        int pos = 0;
        if (!TryReadFh4Unsigned(mapData, ref pos, out uint count) || count == 0 || count > 2048)
            return false;
        uint curRva = segBegin;
        var points = new (uint Rva, int State)[count];
        for (int i = 0; i < count; i++)
        {
            if (!TryReadFh4Unsigned(mapData, ref pos, out uint delta) ||
                !TryReadFh4Unsigned(mapData, ref pos, out uint rawState))
                return false;
            if ((ulong)curRva + delta > segEnd) return false;
            curRva += delta;
            int state = unchecked((int)rawState) - 1;
            if (state < -1 || state > 4096) return false;
            points[i] = (curRva, state);
        }
        for (int i = 0; i < count; i++)
        {
            uint start = points[i].Rva;
            uint end = i + 1 < count ? points[i + 1].Rva : segEnd;
            if (end > start)
                intervals.Add((start, end, points[i].State));
        }
        return true;
    }

    static EhTryBlock[] TryReadFh4TryBlocks(PeImage image, RuntimeFunction row, ulong handlerDataOffset, bool knownFh4, Dictionary<uint, uint> fragmentEnds)
    {
        if (handlerDataOffset > uint.MaxValue - 4) return [];
        var rvaSpan = image.ReadAvailable(image.Base + handlerDataOffset, 4, SectionCharacteristics.MemRead);
        if (rvaSpan.Length < 4) return [];
        uint funcInfoRva = BinaryPrimitives.ReadUInt32LittleEndian(rvaSpan);
        if (funcInfoRva == 0) return [];

        bool requireReadOnly = !knownFh4;
        var funcData = image.ReadAvailable(image.Base + funcInfoRva, 64, SectionCharacteristics.MemRead, requireReadOnly);
        if (funcData.Length < 5) return [];
        uint possibleFh3Magic = BinaryPrimitives.ReadUInt32LittleEndian(funcData);
        if (possibleFh3Magic is 0x19930520 or 0x19930521 or 0x19930522)
            return [];

        int pos = 0;
        byte header = funcData[pos++];
        if ((header & 0x80) != 0) return [];
        bool isCatch = (header & 0x01) != 0;
        bool isSeparated = (header & 0x02) != 0;
        bool hasBbt = (header & 0x04) != 0;
        bool hasUnwindMap = (header & 0x08) != 0;
        bool hasTryBlockMap = (header & 0x10) != 0;
        if (!hasTryBlockMap) return [];

        if (hasBbt && !TryReadFh4Unsigned(funcData, ref pos, out _)) return [];
        if (hasUnwindMap)
        {
            if (!TryReadUInt32(funcData, ref pos, out uint dispUnwind)) return [];
            if (dispUnwind != 0 && image.ReadAvailable(image.Base + dispUnwind, 1, SectionCharacteristics.MemRead, requireReadOnly).Length == 0)
                return [];
        }
        if (!TryReadUInt32(funcData, ref pos, out uint dispTryBlockMap) || dispTryBlockMap == 0) return [];
        if (!TryReadUInt32(funcData, ref pos, out uint dispIpToStateMap) || dispIpToStateMap == 0) return [];
        if (isCatch && !TryReadFh4Unsigned(funcData, ref pos, out _)) return [];

        List<(uint Begin, uint End, int State)> intervals = [];
        if (isSeparated)
        {
            var sepData = image.ReadAvailable(image.Base + dispIpToStateMap, 2048, SectionCharacteristics.MemRead, requireReadOnly);
            int sp = 0;
            if (!TryReadFh4Unsigned(sepData, ref sp, out uint sepCount) || sepCount == 0 || sepCount > 256)
                return [];
            for (int i = 0; i < sepCount; i++)
            {
                if (!TryReadUInt32(sepData, ref sp, out uint segStart) ||
                    !TryReadUInt32(sepData, ref sp, out uint segMapRva))
                    return [];
                if (!fragmentEnds.TryGetValue(segStart, out uint segEnd))
                    return [];
                if (!TryReadIpToStateSegment(image, segMapRva, segStart, segEnd, requireReadOnly, intervals))
                    return [];
            }
        }
        else
        {
            if (!TryReadIpToStateSegment(image, dispIpToStateMap, row.Begin, row.End, requireReadOnly, intervals))
                return [];
        }

        var tryData = image.ReadAvailable(image.Base + dispTryBlockMap, 4096, SectionCharacteristics.MemRead, requireReadOnly);
        int tp = 0;
        if (!TryReadFh4Unsigned(tryData, ref tp, out uint numTryBlocks) || numTryBlocks == 0 || numTryBlocks > 256)
            return [];

        List<EhTryBlock> tryBlocks = new((int)numTryBlocks);
        for (int t = 0; t < numTryBlocks; t++)
        {
            if (!TryReadFh4Unsigned(tryData, ref tp, out uint tryLow) ||
                !TryReadFh4Unsigned(tryData, ref tp, out uint tryHigh) ||
                !TryReadFh4Unsigned(tryData, ref tp, out uint catchHigh) ||
                !TryReadUInt32(tryData, ref tp, out uint dispHandlerArray))
                return [];
            if (tryLow > tryHigh || tryHigh > catchHigh || catchHigh > 4096 || dispHandlerArray == 0)
                return [];

            List<EhRange> ranges = [];
            foreach (var iv in intervals)
            {
                if (iv.State < (int)tryLow || iv.State > (int)tryHigh) continue;
                ulong start = image.Base + iv.Begin;
                ulong end = image.Base + iv.End;
                if (ranges.Count != 0 && ranges[^1].End == start)
                    ranges[^1] = new(ranges[^1].Start, end);
                else
                    ranges.Add(new(start, end));
            }
            if (!knownFh4 && ranges.Count == 0)
                return [];

            var hData = image.ReadAvailable(image.Base + dispHandlerArray, 2048, SectionCharacteristics.MemRead, requireReadOnly);
            int hp = 0;
            if (!TryReadFh4Unsigned(hData, ref hp, out uint numHandlers) || numHandlers == 0 || numHandlers > 64)
                return [];

            List<EhHandler> handlerList = new((int)numHandlers);
            for (int h = 0; h < numHandlers; h++)
            {
                if (hp >= hData.Length) return [];
                byte hHeader = hData[hp++];
                if ((hHeader & 0xC0) != 0) return [];
                uint adjectives = 0;
                if ((hHeader & 0x01) != 0 && !TryReadFh4Unsigned(hData, ref hp, out adjectives)) return [];
                uint dispType = 0;
                if ((hHeader & 0x02) != 0 && !TryReadUInt32(hData, ref hp, out dispType)) return [];
                if ((hHeader & 0x04) != 0 && !TryReadFh4Unsigned(hData, ref hp, out _)) return [];
                if (!TryReadUInt32(hData, ref hp, out uint dispOfHandler) || dispOfHandler == 0) return [];
                if (image.ReadAvailable(image.Base + dispOfHandler, 1, SectionCharacteristics.MemExecute).Length == 0)
                    return [];
                bool contIsRva = (hHeader & 0x08) != 0;
                int contCount = (hHeader >> 4) & 3;
                if (contCount > 2) return [];
                var continuations = new ulong[contCount];
                for (int c = 0; c < contCount; c++)
                {
                    uint contRva;
                    if (contIsRva)
                    {
                        if (!TryReadUInt32(hData, ref hp, out contRva)) return [];
                    }
                    else
                    {
                        if (!TryReadFh4Unsigned(hData, ref hp, out uint contOff)) return [];
                        if ((ulong)row.Begin + contOff > uint.MaxValue) return [];
                        contRva = row.Begin + contOff;
                    }
                    if (contRva == 0 || image.ReadAvailable(image.Base + contRva, 1, SectionCharacteristics.MemExecute).Length == 0)
                        return [];
                    if (!knownFh4 && !(contRva >= row.Begin && contRva < row.End) && !fragmentEnds.Any(p => contRva >= p.Key && contRva < p.Value))
                        return [];
                    continuations[c] = image.Base + contRva;
                }
                string? cppType = dispType != 0 ? TryReadCppTypeName(image, dispType) : null;
                if (dispType != 0 && cppType == null && !knownFh4)
                    return [];
                handlerList.Add(new(image.Base + dispOfHandler, continuations, cppType, [], dispType == 0, adjectives)
                {
                    HasTypeDescriptor = dispType != 0
                });
            }
            tryBlocks.Add(new(tryLow, tryHigh, [.. ranges], [.. handlerList]));
        }
        return [.. tryBlocks];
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

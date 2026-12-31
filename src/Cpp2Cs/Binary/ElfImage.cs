using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Cpp2Cs;

sealed class ElfImage : IBinaryImage
{
    const uint PtLoad = 1;
    const uint PfX = 1;
    const uint PfW = 2;
    const uint PfR = 4;
    const uint ShtSymtab = 2;
    const uint ShtStrtab = 3;
    const uint ShtRela = 4;
    const uint ShtDynsym = 11;
    const uint RX8664Direct64 = 1;
    const uint RX8664GlobDat = 6;
    const uint RX8664JumpSlot = 7;
    const uint RX8664Relative = 8;

    readonly record struct Segment(ulong VAddr, ulong FileOffset, ulong FileSize, ulong MemSize, uint Flags);
    readonly record struct Section(string Name, uint Type, ulong Flags, ulong Addr, ulong Offset, ulong Size, uint Link, ulong EntSize);
    readonly record struct Cie(byte FdeEncoding, byte LsdaEncoding, bool HasAugmentation);

    static readonly byte[] ZeroBuffer = new byte[64];
    readonly MappedFile bytes;
    readonly Segment[] segments;
    readonly (ulong Start, ulong End)[] data;
    readonly (RuntimeFunction Part, FunctionExtent Owner)[] parts;
    readonly uint[] starts;
    readonly Dictionary<string, ulong> symbols;
    readonly Dictionary<string, HashSet<ulong>> importSlots;
    readonly Dictionary<ulong, ulong> relocations;
    readonly Dictionary<ulong, EhCallSite[]> landingPads;

    public BinaryFormat Format { get; }
    public IEnumerable<ImageSegment> Segments => segments.Select(s => new ImageSegment(s.VAddr, bytes,
        (int)s.FileOffset, (int)s.FileSize, s.MemSize, (s.Flags & PfR) != 0, (s.Flags & PfW) != 0, (s.Flags & PfX) != 0));
    public ulong Base { get; }
    public FunctionExtent[] Extents { get; }

    public ElfImage(MappedFile bytes)
    {
        this.bytes = bytes;
        var span = bytes.Bytes;
        if (span.Length < 64 || !span.StartsWith("\u007fELF"u8))
            throw new InvalidDataException("Invalid ELF header.");
        if (span[4] != 2 || span[5] != 1 || span[6] != 1)
            throw new InvalidDataException("Unsupported ELF format: expected 64-bit little-endian ELF.");
        ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(span[18..]);
        Format = machine switch
        {
            62 => BinaryFormat.Elf64SysV,
            183 => BinaryFormat.Elf64Arm,
            _ => throw new InvalidDataException($"Unsupported ELF machine {machine}: expected AMD64 or AArch64.")
        };

        ulong phOff = BinaryPrimitives.ReadUInt64LittleEndian(span[32..]);
        ulong shOff = BinaryPrimitives.ReadUInt64LittleEndian(span[40..]);
        ushort phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(span[54..]);
        ushort phNum = BinaryPrimitives.ReadUInt16LittleEndian(span[56..]);
        ushort shEntSize = BinaryPrimitives.ReadUInt16LittleEndian(span[58..]);
        ushort shNum = BinaryPrimitives.ReadUInt16LittleEndian(span[60..]);
        ushort shStrNdx = BinaryPrimitives.ReadUInt16LittleEndian(span[62..]);

        segments = ReadSegments(span, phOff, phEntSize, phNum);
        if (segments.Length == 0)
            throw new InvalidDataException("ELF image contains no PT_LOAD segments.");
        Base = segments.Min(s => s.VAddr);
        if (Base > ulong.MaxValue - uint.MaxValue)
            throw new InvalidDataException("Invalid ELF image base.");

        data = segments
            .Where(s => (s.Flags & (PfR | PfX)) == PfR && s.FileSize > 0)
            .Select(s => (s.VAddr, s.VAddr + s.FileSize))
            .ToArray();

        var sections = ReadSections(span, shOff, shEntSize, shNum, shStrNdx);
        symbols = new Dictionary<string, ulong>(StringComparer.Ordinal);
        importSlots = new Dictionary<string, HashSet<ulong>>(StringComparer.Ordinal);
        relocations = new Dictionary<ulong, ulong>();
        ReadSymbolsAndRelocations(span, sections);

        landingPads = [];
        Extents = Format == BinaryFormat.Elf64SysV ? ReadEhFrame(span, sections) : [];
        parts = Extents.SelectMany(e => e.Fragments.Select(f => (Part: f, Owner: e))).OrderBy(p => p.Part.Begin).ToArray();
        starts = parts.Select(p => p.Part.Begin).ToArray();
    }

    static Segment[] ReadSegments(ReadOnlySpan<byte> span, ulong phOff, ushort phEntSize, ushort phNum)
    {
        if (phNum == 0) return [];
        if (phEntSize < 56) throw new InvalidDataException("Invalid ELF program header entry size.");
        ulong tableBytes = checked((ulong)phEntSize * phNum);
        if (phOff > (ulong)span.Length || tableBytes > (ulong)span.Length - phOff)
            throw new InvalidDataException("ELF program header table exceeds file bounds.");
        List<Segment> result = [];
        for (int i = 0; i < phNum; i++)
        {
            int pos = checked((int)(phOff + (ulong)i * phEntSize));
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(span[pos..]);
            if (type != PtLoad) continue;
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(span[(pos + 4)..]);
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(span[(pos + 8)..]);
            ulong vaddr = BinaryPrimitives.ReadUInt64LittleEndian(span[(pos + 16)..]);
            ulong filesz = BinaryPrimitives.ReadUInt64LittleEndian(span[(pos + 32)..]);
            ulong memsz = BinaryPrimitives.ReadUInt64LittleEndian(span[(pos + 40)..]);
            if (filesz > memsz || offset > (ulong)span.Length || filesz > (ulong)span.Length - offset ||
                vaddr > ulong.MaxValue - memsz)
                throw new InvalidDataException("Invalid ELF PT_LOAD segment.");
            result.Add(new(vaddr, offset, filesz, memsz, flags));
        }
        return result.ToArray();
    }

    static Section[] ReadSections(ReadOnlySpan<byte> span, ulong shOff, ushort shEntSize, ushort shNum, ushort shStrNdx)
    {
        if (shNum == 0 || shOff == 0) return [];
        if (shEntSize < 64) throw new InvalidDataException("Invalid ELF section header entry size.");
        ulong tableBytes = checked((ulong)shEntSize * shNum);
        if (shOff > (ulong)span.Length || tableBytes > (ulong)span.Length - shOff)
            throw new InvalidDataException("ELF section header table exceeds file bounds.");

        var raw = new (uint NameOff, uint Type, ulong Flags, ulong Addr, ulong Offset, ulong Size, uint Link, ulong EntSize)[shNum];
        for (int i = 0; i < shNum; i++)
        {
            int pos = checked((int)(shOff + (ulong)i * shEntSize));
            uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(span[pos..]);
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(span[(pos + 4)..]);
            ulong flags = BinaryPrimitives.ReadUInt64LittleEndian(span[(pos + 8)..]);
            ulong addr = BinaryPrimitives.ReadUInt64LittleEndian(span[(pos + 16)..]);
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(span[(pos + 24)..]);
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(span[(pos + 32)..]);
            uint link = BinaryPrimitives.ReadUInt32LittleEndian(span[(pos + 40)..]);
            ulong entSize = BinaryPrimitives.ReadUInt64LittleEndian(span[(pos + 56)..]);
            if (type != 8 && (offset > (ulong)span.Length || size > (ulong)span.Length - offset))
                throw new InvalidDataException("ELF section exceeds file bounds.");
            raw[i] = (nameOff, type, flags, addr, offset, size, link, entSize);
        }

        ReadOnlySpan<byte> shstr = shStrNdx < shNum && raw[shStrNdx].Type == ShtStrtab && raw[shStrNdx].Size <= int.MaxValue
            ? span.Slice((int)raw[shStrNdx].Offset, (int)raw[shStrNdx].Size)
            : [];

        var sections = new Section[shNum];
        for (int i = 0; i < shNum; i++)
        {
            var r = raw[i];
            string name = ReadCString(shstr, r.NameOff);
            sections[i] = new(name, r.Type, r.Flags, r.Addr, r.Offset, r.Size, r.Link, r.EntSize);
        }
        return sections;
    }

    static string ReadCString(ReadOnlySpan<byte> table, uint offset)
    {
        if (offset >= (uint)table.Length) return "";
        int start = (int)offset;
        int end = table[start..].IndexOf((byte)0);
        if (end < 0) return "";
        return Encoding.UTF8.GetString(table.Slice(start, end));
    }

    void ReadSymbolsAndRelocations(ReadOnlySpan<byte> span, Section[] sections)
    {
        Dictionary<int, (string Name, ulong Value, ushort Shndx)[]> symTables = [];
        for (int s = 0; s < sections.Length; s++)
        {
            var section = sections[s];
            if (section.Type is not (ShtDynsym or ShtSymtab) || section.Link >= sections.Length) continue;
            var strSection = sections[section.Link];
            if (strSection.Type != ShtStrtab || strSection.Size > int.MaxValue) continue;
            var strTable = span.Slice((int)strSection.Offset, (int)strSection.Size);
            ulong entSize = section.EntSize >= 24 ? section.EntSize : 24;
            ulong count = section.Size / entSize;
            if (count > 2_000_000) continue;
            var entries = new (string Name, ulong Value, ushort Shndx)[(int)count];
            for (ulong i = 0; i < count; i++)
            {
                int pos = checked((int)(section.Offset + i * entSize));
                uint stName = BinaryPrimitives.ReadUInt32LittleEndian(span[pos..]);
                ushort stShndx = BinaryPrimitives.ReadUInt16LittleEndian(span[(pos + 6)..]);
                ulong stValue = BinaryPrimitives.ReadUInt64LittleEndian(span[(pos + 8)..]);
                string name = ReadCString(strTable, stName);
                entries[(int)i] = (name, stValue, stShndx);
                if (name.Length != 0 && stShndx != 0 && stValue != 0 &&
                    !symbols.TryAdd(name, stValue) && Format == BinaryFormat.Elf64Arm && symbols[name] != stValue)
                    symbols[name] = 0;
            }
            symTables[s] = entries;
        }

        foreach (var section in sections)
        {
            if (section.Type != ShtRela) continue;
            symTables.TryGetValue((int)section.Link, out var symEntries);
            ulong entSize = section.EntSize >= 24 ? section.EntSize : 24;
            ulong count = section.Size / entSize;
            if (count > 2_000_000) continue;
            for (ulong i = 0; i < count; i++)
            {
                int pos = checked((int)(section.Offset + i * entSize));
                ulong rOffset = BinaryPrimitives.ReadUInt64LittleEndian(span[pos..]);
                ulong rInfo = BinaryPrimitives.ReadUInt64LittleEndian(span[(pos + 8)..]);
                long rAddend = BinaryPrimitives.ReadInt64LittleEndian(span[(pos + 16)..]);
                uint rType = (uint)rInfo;
                ulong symIndex = rInfo >> 32;

                if (Format == BinaryFormat.Elf64Arm)
                    rType = rType switch
                    {
                        257 => RX8664Direct64,
                        1025 => RX8664GlobDat,
                        1026 => RX8664JumpSlot,
                        1027 => RX8664Relative,
                        _ => 0
                    };
                if (rType == RX8664Relative)
                {
                    // ElfImage maps segments at linked virtual addresses (load bias = 0).
                    if ((rOffset & 7) == 0)
                        relocations[rOffset] = unchecked((ulong)rAddend);
                    continue;
                }
                if (symEntries == null || symIndex >= (ulong)symEntries.Length) continue;
                var sym = symEntries[(int)symIndex];
                if (rType == RX8664Direct64 && sym.Shndx != 0 && sym.Value != 0 && (rOffset & 7) == 0)
                {
                    relocations[rOffset] = unchecked((ulong)((long)sym.Value + rAddend));
                    continue;
                }
                if (rType is not (RX8664JumpSlot or RX8664GlobDat) || sym.Name.Length == 0) continue;
                if (!importSlots.TryGetValue(sym.Name, out var slots)) importSlots[sym.Name] = slots = [];
                slots.Add(rOffset);
            }
        }
    }

    FunctionExtent[] ReadEhFrame(ReadOnlySpan<byte> span, Section[] sections)
    {
        var ehFrame = sections.FirstOrDefault(s => s.Name == ".eh_frame");
        if (ehFrame.Size == 0 || ehFrame.Size > int.MaxValue) return [];
        var data = span.Slice((int)ehFrame.Offset, (int)ehFrame.Size);
        Dictionary<int, Cie> cies = [];
        List<FunctionExtent> extents = [];
        int pos = 0;
        while (pos + 4 <= data.Length)
        {
            int recordStart = pos;
            uint len32 = BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]);
            pos += 4;
            if (len32 == 0) break;
            if (len32 == 0xFFFFFFFF) break;
            if (len32 < 4 || (ulong)pos + len32 > (ulong)data.Length) break;
            int recordEnd = pos + (int)len32;
            uint cieId = BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]);
            pos += 4;
            if (cieId == 0)
            {
                if (TryParseCie(data, pos, recordEnd, out var cie))
                    cies[recordStart] = cie;
            }
            else
            {
                long cieOffset = (long)(recordStart + 4) - cieId;
                if (cieOffset >= 0 && cieOffset < int.MaxValue && cies.TryGetValue((int)cieOffset, out var cie))
                {
                    if (TryParseFde(data, pos, recordEnd, ehFrame.Addr, cie, out ulong pcBegin, out ulong pcRange, out ulong lsda))
                    {
                        if (pcBegin >= Base && pcRange > 0 && pcBegin - Base <= uint.MaxValue &&
                            pcBegin - Base + pcRange <= uint.MaxValue && IsExecutableRange(pcBegin, pcRange))
                        {
                            uint beginRva = (uint)(pcBegin - Base);
                            uint endRva = (uint)(pcBegin - Base + pcRange);
                            var rf = new RuntimeFunction(beginRva, endRva, 0);
                            EhCallSite[] sites = lsda != 0 ? ParseLsda(lsda, pcBegin, pcBegin + pcRange) : [];
                            if (sites.Length != 0) landingPads[pcBegin] = sites;
                            extents.Add(new(rf, [rf], lsda != 0) { CallSites = sites });
                        }
                    }
                }
            }
            pos = recordEnd;
        }
        return extents.OrderBy(e => e.Root.Begin).ToArray();
    }

    static bool TryParseCie(ReadOnlySpan<byte> data, int pos, int end, out Cie cie)
    {
        cie = default;
        if (pos >= end) return false;
        byte version = data[pos++];
        if (version is not (1 or 3)) return false;
        int augStart = pos;
        while (pos < end && data[pos] != 0) pos++;
        if (pos >= end) return false;
        string augmentation = Encoding.ASCII.GetString(data[augStart..pos]);
        pos++;
        if (!TryReadUleb128(data, ref pos, end, out _)) return false;
        if (!TryReadSleb128(data, ref pos, end, out _)) return false;
        if (version == 1) { if (pos >= end) return false; pos++; }
        else if (!TryReadUleb128(data, ref pos, end, out _)) return false;

        byte fdeEncoding = 0x00;
        byte lsdaEncoding = 0xFF;
        bool hasAug = augmentation.StartsWith('z');
        if (hasAug)
        {
            if (!TryReadUleb128(data, ref pos, end, out ulong augLen) || augLen > (ulong)(end - pos)) return false;
            int augEnd = pos + (int)augLen;
            for (int i = 1; i < augmentation.Length && pos < augEnd; i++)
            {
                switch (augmentation[i])
                {
                    case 'L':
                        if (pos >= augEnd) return false;
                        lsdaEncoding = data[pos++];
                        break;
                    case 'P':
                        if (pos >= augEnd) return false;
                        byte persEnc = data[pos++];
                        if (!TrySkipEncoded(data, ref pos, augEnd, persEnc)) return false;
                        break;
                    case 'R':
                        if (pos >= augEnd) return false;
                        fdeEncoding = data[pos++];
                        break;
                    case 'S':
                        break;
                    default:
                        return false;
                }
            }
        }
        cie = new(fdeEncoding, lsdaEncoding, hasAug);
        return true;
    }

    bool TryParseFde(ReadOnlySpan<byte> data, int pos, int end, ulong sectionAddr, Cie cie,
        out ulong pcBegin, out ulong pcRange, out ulong lsda)
    {
        pcBegin = 0; pcRange = 0; lsda = 0;
        if (!TryReadEncoded(data, ref pos, end, cie.FdeEncoding, sectionAddr + (ulong)pos, sectionAddr, out pcBegin))
            return false;
        byte rangeEnc = (byte)(cie.FdeEncoding & 0x0F);
        if (!TryReadEncoded(data, ref pos, end, rangeEnc, 0, 0, out pcRange))
            return false;
        if (cie.HasAugmentation)
        {
            if (!TryReadUleb128(data, ref pos, end, out ulong augLen) || augLen > (ulong)(end - pos))
                return false;
            int augEnd = pos + (int)augLen;
            if (cie.LsdaEncoding != 0xFF && pos < augEnd)
            {
                if (!TryReadEncoded(data, ref pos, augEnd, cie.LsdaEncoding, sectionAddr + (ulong)pos, sectionAddr, out lsda, preserveZero: true))
                    return false;
            }
        }
        return true;
    }

    EhCallSite[] ParseLsda(ulong lsdaAddress, ulong functionStart, ulong functionEnd)
    {
        try
        {
            var seg = segments.FirstOrDefault(s => (s.Flags & PfR) != 0 && lsdaAddress >= s.VAddr && lsdaAddress - s.VAddr < s.FileSize);
            if (seg.FileSize == 0) return [];
            ulong segOff = lsdaAddress - seg.VAddr;
            int available = (int)Math.Min(seg.FileSize - segOff, 65536UL);
            var data = bytes.Bytes.Slice(checked((int)(seg.FileOffset + segOff)), available);
            int pos = 0;
            if (pos >= data.Length) return [];
            byte lpStartEnc = data[pos++];
            ulong landingBase = functionStart;
            if (lpStartEnc != 0xFF && !TryReadEncoded(data, ref pos, data.Length, lpStartEnc, lsdaAddress + (ulong)pos, lsdaAddress, out landingBase))
                return [];
            if (pos >= data.Length) return [];
            byte ttypeEnc = data[pos++];
            if (ttypeEnc != 0xFF && !TryReadUleb128(data, ref pos, data.Length, out _))
                return [];
            if (pos >= data.Length) return [];
            byte siteEnc = data[pos++];
            if (!TryReadUleb128(data, ref pos, data.Length, out ulong tableLen) || tableLen > (ulong)(data.Length - pos))
                return [];
            int tableEnd = pos + (int)tableLen;
            List<EhCallSite> sites = [];
            while (pos < tableEnd)
            {
                if (!TryReadEncoded(data, ref pos, tableEnd, siteEnc, 0, 0, out ulong start) ||
                    !TryReadEncoded(data, ref pos, tableEnd, siteEnc, 0, 0, out ulong length) ||
                    !TryReadEncoded(data, ref pos, tableEnd, siteEnc, 0, 0, out ulong pad) ||
                    !TryReadUleb128(data, ref pos, tableEnd, out ulong action))
                    return [];
                ulong csStart = checked(functionStart + start);
                ulong csEnd = checked(csStart + length);
                ulong lp = pad != 0 ? checked(landingBase + pad) : 0;
                if (csStart < functionStart || csEnd > functionEnd || csEnd < csStart) return [];
                if (lp != 0 && (lp < functionStart || lp >= functionEnd)) return [];
                sites.Add(new(csStart, csEnd, lp, (uint)Math.Min(action, uint.MaxValue)));
            }
            return sites.ToArray();
        }
        catch (Exception error) when (error is InvalidDataException or OverflowException)
        {
            return [];
        }
    }

    static bool TryReadUleb128(ReadOnlySpan<byte> data, ref int pos, int end, out ulong value)
    {
        value = 0;
        int shift = 0;
        while (pos < end && shift < 64)
        {
            byte b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    static bool TryReadSleb128(ReadOnlySpan<byte> data, ref int pos, int end, out long value)
    {
        value = 0;
        int shift = 0;
        byte b;
        do
        {
            if (pos >= end || shift >= 64) return false;
            b = data[pos++];
            value |= (long)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        if (shift < 64 && (b & 0x40) != 0) value |= -(1L << shift);
        return true;
    }

    static bool TrySkipEncoded(ReadOnlySpan<byte> data, ref int pos, int end, byte encoding)
    {
        if (encoding == 0xFF) return true;
        int form = encoding & 0x0F;
        switch (form)
        {
            case 0x01: return TryReadUleb128(data, ref pos, end, out _);
            case 0x09: return TryReadSleb128(data, ref pos, end, out _);
            case 0x02 or 0x0A: if (pos + 2 > end) return false; pos += 2; return true;
            case 0x03 or 0x0B: if (pos + 4 > end) return false; pos += 4; return true;
            case 0x00 or 0x04 or 0x0C: if (pos + 8 > end) return false; pos += 8; return true;
            default: return false;
        }
    }

    bool TryReadEncoded(ReadOnlySpan<byte> data, ref int pos, int end, byte encoding, ulong pcRelBase, ulong dataRelBase, out ulong result, bool preserveZero = false)
    {
        result = 0;
        if (encoding == 0xFF) return true;
        int form = encoding & 0x0F;
        long signed = 0;
        ulong unsigned = 0;
        bool isSigned = false;
        switch (form)
        {
            case 0x00:
            case 0x04:
                if (pos + 8 > end) return false;
                unsigned = BinaryPrimitives.ReadUInt64LittleEndian(data[pos..]);
                pos += 8;
                break;
            case 0x01:
                if (!TryReadUleb128(data, ref pos, end, out unsigned)) return false;
                break;
            case 0x02:
                if (pos + 2 > end) return false;
                unsigned = BinaryPrimitives.ReadUInt16LittleEndian(data[pos..]);
                pos += 2;
                break;
            case 0x03:
                if (pos + 4 > end) return false;
                unsigned = BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]);
                pos += 4;
                break;
            case 0x09:
                if (!TryReadSleb128(data, ref pos, end, out signed)) return false;
                isSigned = true;
                break;
            case 0x0A:
                if (pos + 2 > end) return false;
                signed = BinaryPrimitives.ReadInt16LittleEndian(data[pos..]);
                pos += 2;
                isSigned = true;
                break;
            case 0x0B:
                if (pos + 4 > end) return false;
                signed = BinaryPrimitives.ReadInt32LittleEndian(data[pos..]);
                pos += 4;
                isSigned = true;
                break;
            case 0x0C:
                if (pos + 8 > end) return false;
                signed = BinaryPrimitives.ReadInt64LittleEndian(data[pos..]);
                pos += 8;
                isSigned = true;
                break;
            default:
                return false;
        }

        if (preserveZero && (isSigned ? signed == 0 : unsigned == 0))
        {
            result = 0;
            return true;
        }

        int app = encoding & 0x70;
        ulong computed = app switch
        {
            0x00 => isSigned ? unchecked((ulong)signed) : unsigned,
            0x10 => isSigned ? unchecked((ulong)((long)pcRelBase + signed)) : unchecked(pcRelBase + unsigned),
            0x30 => isSigned ? unchecked((ulong)((long)dataRelBase + signed)) : unchecked(dataRelBase + unsigned),
            _ => 0
        };
        if (app is not (0x00 or 0x10 or 0x30)) return false;
        if ((encoding & 0x80) != 0)
        {
            try { computed = Word(computed); }
            catch (InvalidDataException) { return false; }
        }
        result = computed;
        return true;
    }

    bool IsExecutableRange(ulong address, ulong size)
    {
        foreach (var seg in segments)
        {
            if ((seg.Flags & PfX) == 0 || address < seg.VAddr) continue;
            ulong offset = address - seg.VAddr;
            if (offset <= seg.FileSize && size <= seg.FileSize - offset) return true;
        }
        return false;
    }

    public (FunctionExtent? Owner, ulong End) Region(ulong address)
    {
        if (address < Base || address - Base > uint.MaxValue)
            return (null, 0);
        uint rva = (uint)(address - Base);
        int index = Array.BinarySearch(starts, rva);
        if (index < 0)
            index = ~index - 1;
        if (index >= 0 && rva < parts[index].Part.End)
            return (parts[index].Owner, Base + parts[index].Part.End);
        return (null, index + 1 < starts.Length ? Base + starts[index + 1] : ulong.MaxValue);
    }

    public ReadOnlySpan<byte> Read(ulong address, int size, SectionCharacteristics required, bool literal = false)
    {
        if (size < 0) throw new InvalidDataException("Negative read size.");
        uint needed = 0;
        if (required.HasFlag(SectionCharacteristics.MemRead)) needed |= PfR;
        if (required.HasFlag(SectionCharacteristics.MemWrite)) needed |= PfW;
        if (required.HasFlag(SectionCharacteristics.MemExecute)) needed |= PfX;
        foreach (var seg in segments)
        {
            if (literal && (seg.Flags & PfW) != 0) continue;
            if ((seg.Flags & needed) != needed || address < seg.VAddr) continue;
            ulong offset = address - seg.VAddr;
            if (offset > seg.MemSize || (ulong)size > seg.MemSize - offset) continue;
            if (offset <= seg.FileSize && (ulong)size <= seg.FileSize - offset)
            {
                ulong filePos = seg.FileOffset + offset;
                if (filePos <= (ulong)bytes.Length && (ulong)size <= (ulong)bytes.Length - filePos)
                    return bytes.Bytes.Slice((int)filePos, size);
                continue;
            }
            if (literal || (needed & PfX) != 0 || (seg.Flags & PfX) != 0) continue;
            if (offset >= seg.FileSize)
                return size <= ZeroBuffer.Length ? ZeroBuffer.AsSpan(0, size) : new byte[size];
            int rawPart = checked((int)(seg.FileSize - offset));
            ulong rawPos = seg.FileOffset + offset;
            if (rawPos > (ulong)bytes.Length || (ulong)rawPart > (ulong)bytes.Length - rawPos) continue;
            byte[] combined = new byte[size];
            bytes.Bytes.Slice((int)rawPos, rawPart).CopyTo(combined);
            return combined;
        }
        throw new InvalidDataException("Pointer outside a mapped ELF segment.");
    }

    public ulong Word(ulong address)
    {
        var slice = Read(address, 8, SectionCharacteristics.MemRead);
        return relocations.TryGetValue(address, out ulong relocated)
            ? relocated
            : BinaryPrimitives.ReadUInt64LittleEndian(slice);
    }

    public bool IsWritableFlag(ulong address) => segments.Any(seg =>
        (seg.Flags & (PfW | PfX)) == PfW && address >= seg.VAddr && address - seg.VAddr < seg.MemSize);

    public bool IsWritableRange(ulong address, int size) => size > 0 && segments.Any(seg =>
        (seg.Flags & (PfW | PfX)) == PfW && seg.MemSize >= (ulong)size &&
        address >= seg.VAddr && address - seg.VAddr <= seg.MemSize - (ulong)size);

    public bool IsDataWord(ulong address) =>
        (address & 7) == 0 && data.Any(r => address >= r.Start && address < r.End && r.End - address >= 8);

    public IEnumerable<ulong> DataWords()
    {
        foreach (var range in data)
        {
            ulong skip = (8 - range.Start % 8) % 8;
            if (skip + 8 > range.End - range.Start) continue;
            for (ulong address = range.Start + skip; address <= range.End - 8; address += 8)
                yield return address;
        }
    }

    public IReadOnlyDictionary<string, ulong> Symbols => symbols;
    public ulong? TryResolveSymbol(string name) =>
        symbols.TryGetValue(name, out ulong address) && address != 0 ? address : null;

    public EhCallSite[] LandingPads(ulong functionStart) =>
        landingPads.TryGetValue(functionStart, out var sites) ? sites : [];

    public EhTryBlock[] TryBlocks(ulong functionStart) => [];

    public HashSet<ulong> ImportSlots(string name, Func<string, bool> acceptModule) =>
        importSlots.TryGetValue(name, out var slots) ? new(slots) : [];
}

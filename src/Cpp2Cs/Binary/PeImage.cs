using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

enum BinaryFormat
{
    Pe64Win64,
    Elf64SysV,
    Elf64Arm,
    MachOArm
}

readonly record struct ImageSegment(ulong Address, MappedFile File, int Offset, int Length, ulong Size,
    bool Readable, bool Writable, bool Executable)
{
    public byte[]? Rebased { get; init; }
    public ReadOnlySpan<byte> Bytes => Rebased ?? File.Bytes.Slice(Offset, Length);
}

interface IBinaryImage
{
    BinaryFormat Format { get; }
    IEnumerable<ImageSegment> Segments { get; }
    ulong Base { get; }
    FunctionExtent[] Extents { get; }
    (FunctionExtent? Owner, ulong End) Region(ulong address);
    ReadOnlySpan<byte> Read(
        ulong address,
        int size,
        SectionCharacteristics required,
        bool literal = false
    );
    ulong Word(ulong address);
    bool IsWritableFlag(ulong address);
    bool IsWritableRange(ulong address, int size);
    bool IsDataWord(ulong address);
    IEnumerable<ulong> DataWords();
    IReadOnlyDictionary<string, ulong> Symbols { get; }
    ulong? TryResolveSymbol(string name);
    EhCallSite[] LandingPads(ulong functionStart);
    EhTryBlock[] TryBlocks(ulong functionStart);
    HashSet<ulong> ImportSlots(string name, Func<string, bool> acceptModule);
}

static class BinaryImages
{
    public static IBinaryImage OpenAmd64(MappedFile bytes)
    {
        var image = Open(bytes);
        if (image.Format is BinaryFormat.Elf64Arm or BinaryFormat.MachOArm)
            throw new InvalidDataException("Use verify-dynamic for ARM64 images.");
        return image;
    }

    public static IBinaryImage Open(MappedFile bytes) =>
        bytes.Bytes.StartsWith("\u007fELF"u8) ? new ElfImage(bytes) :
        bytes.Bytes is [0xcf, 0xfa, 0xed, 0xfe, ..] or [0xca, 0xfe, 0xba, 0xbe or 0xbf, ..] ? new MachOImage(bytes) : new PeImage(bytes);
}

sealed class PeImage : IBinaryImage
{
    static readonly byte[] ZeroBuffer = new byte[64];
    readonly MappedFile bytes;
    readonly PEHeaders headers;
    public BinaryFormat Format => BinaryFormat.Pe64Win64;
    public FunctionExtent[] Extents { get; }
    readonly (ulong Start, ulong End)[] data;
    readonly (RuntimeFunction Part, FunctionExtent Owner)[] parts;
    readonly uint[] starts;
    readonly Dictionary<ulong, EhCallSite[]> landingPads;
    readonly Dictionary<ulong, EhTryBlock[]> tryBlocks;
    public ulong Base => headers.PEHeader!.ImageBase;
    public IEnumerable<ImageSegment> Segments
    {
        get
        {
            foreach (var section in headers.SectionHeaders)
            {
                int length = Math.Min(section.SizeOfRawData, section.VirtualSize);
                int offset = section.PointerToRawData;
                if (length < 0 || offset < 0 || offset > bytes.Length - length)
                    throw new InvalidDataException("Invalid PE section bounds.");
                var flags = section.SectionCharacteristics;
                yield return new(Base + (uint)section.VirtualAddress, bytes, offset, length, (uint)section.VirtualSize,
                    flags.HasFlag(SectionCharacteristics.MemRead), flags.HasFlag(SectionCharacteristics.MemWrite),
                    flags.HasFlag(SectionCharacteristics.MemExecute));
            }
        }
    }
    public DirectoryEntry Exports => headers.PEHeader!.ExportTableDirectory;

    public EhCallSite[] LandingPads(ulong functionStart) =>
        landingPads.TryGetValue(functionStart, out var sites) ? sites : [];

    public EhTryBlock[] TryBlocks(ulong functionStart) =>
        tryBlocks.TryGetValue(functionStart, out var blocks) ? blocks : [];

    bool MatchesName(ulong address, byte[] expected)
    {
        for (int i = 0; i < expected.Length; i++)
            if (Read(address + (uint)i, 1, SectionCharacteristics.MemRead)[0] != expected[i]) return false;
        return true;
    }

    Dictionary<string, ulong>? symbols;
    public IReadOnlyDictionary<string, ulong> Symbols => symbols ??= ReadExports();
    public ulong? TryResolveSymbol(string name) => Symbols.TryGetValue(name, out ulong value) && value != 0 ? value : null;

    Dictionary<string, ulong> ReadExports()
    {
        Dictionary<string, ulong> result = [];
        var directory = Exports;
        if (directory.RelativeVirtualAddress <= 0 || directory.Size < 40) return result;
        ulong start = Base + (uint)directory.RelativeVirtualAddress;
        const SectionCharacteristics read = SectionCharacteristics.MemRead;
        uint ReadWord(ulong address) => BinaryPrimitives.ReadUInt32LittleEndian(Read(address, 4, read));
        try
        {
            uint functions = ReadWord(start + 20), count = ReadWord(start + 24);
            if (count > 100000 || functions > 100000) return result;
            ulong entries = Base + ReadWord(start + 28), names = Base + ReadWord(start + 32), ordinals = Base + ReadWord(start + 36);
            Span<byte> buffer = stackalloc byte[512];
            for (uint i = 0; i < count; i++)
            {
                ulong p = Base + ReadWord(names + 4 * i);
                int length = 0;
                while (length < buffer.Length)
                {
                    byte next = Read(p + (uint)length, 1, read)[0];
                    if (next == 0) break;
                    buffer[length++] = next;
                }
                if (length == 0 || length == buffer.Length) continue;
                ushort ordinal = BinaryPrimitives.ReadUInt16LittleEndian(Read(ordinals + 2 * i, 2, read));
                if (ordinal >= functions) continue;
                ulong target = Base + ReadWord(entries + 4u * ordinal);
                if (target >= start && target - start < (uint)directory.Size) continue;
                try { Read(target, 1, SectionCharacteristics.MemExecute); }
                catch (InvalidDataException) { continue; }
                string name = System.Text.Encoding.ASCII.GetString(buffer[..length]);
                if (!result.TryAdd(name, target)) result[name] = 0;
            }
        }
        catch (InvalidDataException) { return []; }
        return result;
    }

    public HashSet<ulong> ImportSlots(string name, Func<string, bool> acceptModule)
    {
        HashSet<ulong> result = [];
        var directory = headers.PEHeader!.ImportTableDirectory;
        if (directory.RelativeVirtualAddress <= 0 || directory.Size < 20) return result;
        ulong start = Base + (uint)directory.RelativeVirtualAddress;
        byte[] expected = System.Text.Encoding.ASCII.GetBytes(name + "\0");
        Span<byte> moduleName = stackalloc byte[128];
        try
        {
            for (int offset = 0; offset <= directory.Size - 20 && offset < 20 * 4096; offset += 20)
            {
                var descriptor = Read(start + (uint)offset, 20, SectionCharacteristics.MemRead);
                uint lookup = BinaryPrimitives.ReadUInt32LittleEndian(descriptor);
                uint imports = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[16..]);
                if (imports == 0) break;
                uint module = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[12..]);
                if (module == 0) continue;
                int length = 0;
                while (length < moduleName.Length)
                {
                    byte character = Read(Base + module + (uint)length, 1, SectionCharacteristics.MemRead)[0];
                    if (character == 0) break;
                    moduleName[length++] = character;
                }
                if (length == moduleName.Length || !acceptModule(System.Text.Encoding.ASCII.GetString(moduleName[..length]))) continue;
                if (lookup == 0) lookup = imports;
                for (uint slot = 0; slot < 65536; slot++)
                {
                    ulong entry = Word(Base + lookup + slot * 8);
                    if (entry == 0) break;
                    if (entry > uint.MaxValue - 2) continue;
                    if (MatchesName(Base + entry + 2, expected)) result.Add(Base + imports + slot * 8);
                }
            }
        }
        catch (InvalidDataException) { }
        return result;
    }

    public unsafe PeImage(MappedFile bytes)
    {
        this.bytes = bytes;
        if (bytes.Bytes.StartsWith("\u007fELF"u8)) throw new InvalidDataException("Unsupported binary format: ELF. Expected an AMD64 PE32+ image.");
        fixed (byte* pointer = bytes.Bytes)
        {
            using var pe = new PEReader(pointer, bytes.Length);
            headers = pe.PEHeaders;
        }
        if (
            headers.CoffHeader.Machine != Machine.Amd64
            || headers.PEHeader?.Magic != PEMagic.PE32Plus
        )
            throw new InvalidDataException(
                "Expected an AMD64 PE32+ image."
            );
        if (Base > ulong.MaxValue - uint.MaxValue)
            throw new InvalidDataException("Invalid PE image base.");
        data = headers.SectionHeaders
            .Where(s => (s.Name is ".rdata" or ".data") && s.SectionCharacteristics.HasFlag(SectionCharacteristics.MemRead))
            .Select(s =>
            {
                int size = Math.Min(s.SizeOfRawData,s.VirtualSize);
                ulong start = Base + (uint)s.VirtualAddress;
                if (size<0 || (long)(uint)s.VirtualAddress + size > uint.MaxValue) throw new InvalidDataException("Invalid PE data section.");
                return (start, start+(uint)size);
            }).ToArray();
        Extents = PeUnwind.Read(this, headers.PEHeader.ExceptionTableDirectory);
        parts = Extents.SelectMany(e => e.Fragments.Select(f => (Part: f, Owner: e))).OrderBy(p => p.Part.Begin).ToArray();
        starts = parts.Select(p => p.Part.Begin).ToArray();
        landingPads = Extents.Where(e => e.CallSites.Length != 0).ToDictionary(e => Base + e.Root.Begin, e => e.CallSites);
        tryBlocks = Extents.Where(e => e.TryBlocks.Length != 0).ToDictionary(e => Base + e.Root.Begin, e => e.TryBlocks);
    }

    internal ReadOnlySpan<byte> ReadAvailable(ulong address, int maxSize, SectionCharacteristics required, bool readOnly = false)
    {
        if (maxSize <= 0) return [];
        foreach (var section in headers.SectionHeaders)
        {
            if (readOnly && (section.SectionCharacteristics & SectionCharacteristics.MemWrite) != 0)
                continue;
            ulong start = Base + (uint)section.VirtualAddress;
            if (address < start || (section.SectionCharacteristics & required) != required)
                continue;
            ulong offset = address - start;
            if (section.SizeOfRawData < 0 || offset > int.MaxValue || (long)offset >= section.VirtualSize)
                continue;
            int rawAvailable = section.SizeOfRawData - (int)offset;
            if (rawAvailable <= 0) continue;
            int length = Math.Min(maxSize, Math.Min(rawAvailable, section.VirtualSize - (int)offset));
            long file = section.PointerToRawData + (long)offset;
            if (file >= 0 && file + length <= bytes.Length)
                return bytes.Bytes.Slice((int)file, length);
        }
        return [];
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

    public ReadOnlySpan<byte> Read(
        ulong address,
        int size,
        SectionCharacteristics required,
        bool literal = false
    )
    {
        foreach (var section in headers.SectionHeaders)
        {
            if (
                literal
                && (
                    section.Name != ".rdata"
                    || (section.SectionCharacteristics & SectionCharacteristics.MemWrite) != 0
                )
            )
                continue;
            ulong start = Base + (uint)section.VirtualAddress;
            if (address < start || (section.SectionCharacteristics & required) != required)
                continue;
            ulong offset = address - start;
            if (
                size < 0
                || section.SizeOfRawData < 0
                || offset > int.MaxValue
                || (long)offset + size > section.VirtualSize
            )
                continue;
            if ((long)offset + size <= section.SizeOfRawData)
            {
                long file = section.PointerToRawData + (long)offset;
                if (file >= 0 && file + size <= bytes.Length)
                    return bytes.Bytes.Slice((int)file, size);
                continue;
            }
            if (
                literal
                || (required & SectionCharacteristics.MemExecute) != 0
                || (section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0
            )
                continue;
            if (offset >= (uint)section.SizeOfRawData)
                return size <= ZeroBuffer.Length ? ZeroBuffer.AsSpan(0, size) : new byte[size];
            int rawPart = section.SizeOfRawData - (int)offset;
            long rawFile = section.PointerToRawData + (long)offset;
            if (rawFile < 0 || rawFile + rawPart > bytes.Length)
                continue;
            byte[] combined = new byte[size];
            bytes.Bytes.Slice((int)rawFile, rawPart).CopyTo(combined);
            return combined;
        }
        throw new InvalidDataException("Pointer outside a mapped PE section.");
    }

    public ulong Word(ulong address) =>
        BinaryPrimitives.ReadUInt64LittleEndian(Read(address, 8, SectionCharacteristics.MemRead));

    public bool IsWritableFlag(ulong address) => headers.SectionHeaders.Any(s => s.Name is ".data" or ".bss" &&
        (s.SectionCharacteristics & (SectionCharacteristics.MemWrite | SectionCharacteristics.MemExecute)) == SectionCharacteristics.MemWrite &&
        address >= Base + (uint)s.VirtualAddress && address - (Base + (uint)s.VirtualAddress) < (uint)s.VirtualSize);

    public bool IsWritableRange(ulong address, int size) => size > 0 && headers.SectionHeaders.Any(section =>
        (section.SectionCharacteristics & (SectionCharacteristics.MemWrite | SectionCharacteristics.MemExecute)) == SectionCharacteristics.MemWrite &&
        section.VirtualSize >= size && address >= Base + (uint)section.VirtualAddress &&
        address - (Base + (uint)section.VirtualAddress) <= (uint)(section.VirtualSize - size));

    public bool IsDataWord(ulong address) => (address & 7)==0 && data.Any(r => address>=r.Start && address<r.End && r.End-address>=8);

    public IEnumerable<ulong> DataWords()
    {
        foreach (var range in data)
        {
            ulong skip = (8 - range.Start % 8) % 8;
            if (skip+8 > range.End-range.Start) continue;
            for (ulong address=range.Start+skip;address<=range.End-8;address+=8)
                yield return address;
        }
    }
}

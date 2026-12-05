using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

interface IBinaryImage
{
    ReadOnlySpan<byte> Read(
        ulong address,
        int size,
        SectionCharacteristics required,
        bool literal = false
    );
}

sealed class PeImage : IBinaryImage
{
    readonly MappedFile bytes;
    readonly PEHeaders headers;
    public FunctionExtent[] Extents { get; }
    readonly (ulong Start, ulong End)[] data;
    readonly (RuntimeFunction Part, FunctionExtent Owner)[] parts;
    readonly uint[] starts;
    public ulong Base => headers.PEHeader!.ImageBase;
    public DirectoryEntry Exports => headers.PEHeader!.ExportTableDirectory;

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
                || offset > int.MaxValue
                || (long)offset + size > Math.Min(section.SizeOfRawData, section.VirtualSize)
            )
                continue;
            long file = section.PointerToRawData + (long)offset;
            if (file >= 0 && file + size <= bytes.Length)
                return bytes.Bytes.Slice((int)file, size);
        }
        throw new InvalidDataException("Pointer outside a mapped PE section.");
    }

    public ulong Word(ulong address) =>
        BinaryPrimitives.ReadUInt64LittleEndian(Read(address, 8, SectionCharacteristics.MemRead));

    public bool IsWritableFlag(ulong address) => headers.SectionHeaders.Any(s => s.Name is ".data" or ".bss" &&
        (s.SectionCharacteristics & (SectionCharacteristics.MemWrite | SectionCharacteristics.MemExecute)) == SectionCharacteristics.MemWrite &&
        address >= Base + (uint)s.VirtualAddress && address - (Base + (uint)s.VirtualAddress) < (uint)s.VirtualSize);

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

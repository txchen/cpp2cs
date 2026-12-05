using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;
using Iced.Intel;

namespace Cpp2Cs;

record Getter(
    string Image,
    string Namespace,
    string Type,
    string Name,
    uint Token,
    ulong Address,
    int Rva,
    double Value
)
{
    public string Key => $"{Image}!0x{Token:X8}";
}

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
    public ulong Base => headers.PEHeader!.ImageBase;

    public unsafe PeImage(MappedFile bytes)
    {
        this.bytes = bytes;
        fixed (byte* pointer = bytes.Bytes)
        {
            using var pe = new PEReader(pointer, bytes.Length);
            headers = pe.PEHeaders;
        }
        if (
            headers.CoffHeader.Machine != Machine.Amd64
            || headers.PEHeader?.Magic != PEMagic.PE32Plus
            || headers.PEHeader.ExceptionTableDirectory.Size != 0
        )
            throw new InvalidDataException(
                "M1 requires an AMD64 PE32+ image with leaf methods and no exception table."
            );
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

    public IEnumerable<ulong> DataWords() =>
        headers
            .SectionHeaders.Where(s => s.Name is ".data" or ".rdata")
            .SelectMany(s =>
                Enumerable
                    .Range(0, Math.Min(s.VirtualSize, s.SizeOfRawData) / 8)
                    .Select(i => Base + (uint)s.VirtualAddress + (uint)(8 * i))
            );
}

interface INativeDisassembler
{
    Instruction[] Decode(IBinaryImage image, ulong address);
}

sealed class Amd64 : INativeDisassembler
{
    public Instruction[] Decode(IBinaryImage image, ulong address)
    {
        var decoder = Iced.Intel.Decoder.Create(
            64,
            image.Read(address, 9, SectionCharacteristics.MemExecute).ToArray(),
            address
        );
        return [decoder.Decode(), decoder.Decode()];
    }
}

interface IAbiLowering
{
    double ReturnValue(IBinaryImage image, Instruction[] instructions);
}

sealed class Win64 : IAbiLowering
{
    public double ReturnValue(IBinaryImage image, Instruction[] instructions)
    {
        var load = instructions[0];
        if (
            load.Code != Code.Movsd_xmm_xmmm64
            || load.Op0Register != Register.XMM0
            || load.Op1Kind != OpKind.Memory
            || load.MemoryBase != Register.RIP
            || load.SegmentPrefix != Register.None
            || instructions[1].Code != Code.Retnq
        )
            throw new InvalidDataException("Unsupported native double return.");
        return BinaryPrimitives.ReadDoubleLittleEndian(
            image.Read(load.IPRelativeMemoryAddress, 8, SectionCharacteristics.MemRead, true)
        );
    }
}

static class Native
{
    public static Getter Read(
        MappedFile binary,
        MappedFile metadata,
        INativeDisassembler decoder,
        IAbiLowering abi
    )
    {
        int Int(int offset) =>
            BinaryPrimitives.ReadInt32LittleEndian(metadata.Bytes.Slice(offset, 4));
        if (metadata.Length < 8 || Int(0) != unchecked((int)0xFAB11BAF))
            throw new InvalidDataException("Invalid metadata header magic.");
        if (Int(4) != 27 || metadata.Length < 256)
            throw new InvalidDataException("Unsupported metadata header layout.");
        (int Start, int Size) Table(int field, string name, int stride)
        {
            int start = Int(field),
                size = Int(field + 4);
            if (
                start < 0
                || size < 0
                || (long)start + size > metadata.Length
                || size % stride != 0
                || (size > 0 && start < 256)
            )
                throw new InvalidDataException($"Invalid {name} table range.");
            return (start, size);
        }
        var heap = Table(24, "strings", 1);
        string Name(int row)
        {
            int index = Int(row);
            if ((uint)index >= heap.Size)
                throw new InvalidDataException("Invalid strings table index.");
            var span = metadata.Bytes.Slice(heap.Start + index, heap.Size - index);
            int end = span.IndexOf((byte)0);
            if (end < 0)
                throw new InvalidDataException("Unterminated strings table entry.");
            return new UTF8Encoding(false, true).GetString(span[..end]);
        }
        var (method, methodSize) = Table(48, "methods", 32);
        var (type, typeSize) = Table(160, "types", 88);
        var (imageRow, imageSize) = Table(168, "images", 40);
        string[] tables =
        [
            "string literals",
            "literal data",
            "strings",
            "events",
            "properties",
            "methods",
            "parameter defaults",
            "field defaults",
            "default data",
            "marshaled sizes",
            "parameters",
            "fields",
            "generic parameters",
            "generic constraints",
            "generic containers",
            "nested types",
            "interfaces",
            "vtable",
            "interface offsets",
            "types",
            "images",
            "assemblies",
            "field references",
            "referenced assemblies",
            "attribute ranges",
            "attribute types",
            "virtual call parameters",
            "virtual call ranges",
            "runtime names",
            "runtime strings",
            "exported types",
        ];
        for (int n = 0; n < tables.Length; n++)
            Table(8 + 8 * n, tables[n], 1);
        if (
            Int(8) != 256
            || methodSize != 32
            || typeSize != 88
            || imageSize != 40
            || Int(imageRow + 8) != 0
            || Int(imageRow + 12) != 1
            || Int(type + 36) != 0
            || BinaryPrimitives.ReadUInt16LittleEndian(metadata.Bytes[(type + 64)..]) != 1
            || Int(method + 4) != 0
            || Int(method + 20) != 0x06000001
            || BinaryPrimitives.ReadUInt16LittleEndian(metadata.Bytes[(method + 30)..]) != 0
        )
            throw new InvalidDataException("Unsupported image, type or method layout.");
        var (_, assemblyBytes) = Table(176, "assemblies", 64);
        if ((uint)Int(imageRow + 4) >= assemblyBytes / 64)
            throw new InvalidDataException("Image index outside the assemblies table.");
        if (
            Int(type + 12) != -1
            || Int(type + 24) != -1
            || (Int(type + 28) & 0x1A7) != 0x181
            || Int(type + 84) != 0x02000001
            || Int(method + 16) != -1
            || Int(method + 24) != 0x96
            || metadata.Bytes.Slice(type + 66, 14).ContainsAnyExcept((byte)0)
        )
            throw new InvalidDataException("Unsupported type or method declaration.");
        string image = Name(imageRow);
        uint token = (uint)Int(method + 20);
        uint slot = (token & 0xFFFFFF) - 1;
        var imageName = Encoding.UTF8.GetBytes(image + "\0");
        var pe = new PeImage(binary);
        List<ulong> modules = [],
            registrations = [];
        foreach (ulong site in pe.DataWords())
        {
            if (pe.Word(site) != 1)
                continue;
            try
            {
                ulong module = pe.Word(pe.Word(site + 8));
                if (
                    pe.Word(module + 8) == 1
                    && pe.Read(pe.Word(module), imageName.Length, SectionCharacteristics.MemRead)
                        .SequenceEqual(imageName)
                )
                {
                    ulong entry = pe.Word(pe.Word(module + 16) + 8 * slot);
                    pe.Read(entry, 1, SectionCharacteristics.MemExecute);
                    modules.Add(entry);
                }
            }
            catch (InvalidDataException) { }
            try
            {
                ulong start = site - 80;
                if (pe.Word(site + 16) != 1)
                    continue;
                for (uint pair = 0; pair < 7; pair++)
                {
                    ulong count = pe.Word(start + 16 * pair),
                        ptr = pe.Word(start + 16 * pair + 8);
                    if (count > int.MaxValue / 16)
                        throw new InvalidDataException();
                    if (count != 0)
                        pe.Read(
                            ptr,
                            (int)count * (pair is 2 or 4 ? 12 : 8),
                            SectionCharacteristics.MemRead
                        );
                }
                bool TypeMatches(int index, byte kind, bool checkOwner = false)
                {
                    if ((uint)index >= pe.Word(start + 48))
                        return false;
                    ulong descriptor = pe.Word(pe.Word(start + 56) + 8UL * (uint)index);
                    uint flags = BinaryPrimitives.ReadUInt32LittleEndian(
                        pe.Read(descriptor + 8, 4, SectionCharacteristics.MemRead)
                    );
                    return (flags >> 16) == kind && (!checkOwner || pe.Word(descriptor) == 0);
                }
                if (
                    TypeMatches(Int(method + 8), 0x0D)
                    && TypeMatches(Int(type + 8), 0x12, true)
                    && TypeMatches(Int(type + 16), 0x1C)
                )
                    registrations.Add(start);
            }
            catch (InvalidDataException) { }
        }
        if (modules.Count != 1 || registrations.Count != 1)
            throw new InvalidDataException("Missing or ambiguous module or metadata registration.");
        ulong address = modules[0];
        return new(
            image,
            Name(type + 4),
            Name(type),
            Name(method),
            token,
            address,
            checked((int)(address - pe.Base)),
            abi.ReturnValue(pe, decoder.Decode(pe, address))
        );
    }
}

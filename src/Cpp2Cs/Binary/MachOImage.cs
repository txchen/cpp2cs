using System.Reflection.PortableExecutable;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Cpp2Cs;

sealed partial class MachOImage : IBinaryImage
{
    readonly List<ImageSegment> segments = [];
    readonly Dictionary<string, ulong> symbols = [];
    public IEnumerable<ImageSegment> Segments => segments;
    public BinaryFormat Format => BinaryFormat.MachOArm;
    public ulong Base { get; }
    public FunctionExtent[] Extents => [];

    static (int Offset, int Size) ArmSlice(ReadOnlySpan<byte> file)
    {
        if (file.Length < 8 || ReadUInt32BigEndian(file) is not (0xcafebabe or 0xcafebabf))
            return (0, file.Length);
        bool wide = file[3] == 0xbf;
        int stride = wide ? 32 : 20;
        uint count = ReadUInt32BigEndian(file[4..]);
        if (count > 4096 || count > (file.Length - 8) / stride)
            throw new InvalidDataException("Invalid universal Mach-O architecture table.");
        List<(int Offset, int Size)> slices = [];
        int selected = -1, priority = 0;
        for (int i = 0; i < count; i++)
        {
            var row = file[(8 + i * stride)..];
            ulong offset = wide ? ReadUInt64BigEndian(row[8..]) : ReadUInt32BigEndian(row[8..]);
            ulong size = wide ? ReadUInt64BigEndian(row[16..]) : ReadUInt32BigEndian(row[12..]);
            uint align = ReadUInt32BigEndian(row[(wide ? 24 : 16)..]);
            if (offset < 8 + count * (uint)stride || offset > (ulong)file.Length || size == 0 ||
                size > (ulong)file.Length - offset || align > 31 || offset % (1UL << (int)align) != 0)
                throw new InvalidDataException("Invalid universal Mach-O slice.");
            slices.Add(((int)offset, (int)size));
            if (ReadUInt32BigEndian(row) != 0x0100000c) continue;
            int rank = (ReadUInt32BigEndian(row[4..]) & 0xffffff) == 0 ? 2 : 1;
            if (rank > priority) (selected, priority) = (i, rank);
            else if (rank == priority) selected = -1;
        }
        int end = 0;
        foreach (var slice in slices.OrderBy(s => s.Offset))
        {
            if (slice.Offset < end) throw new InvalidDataException("Overlapping universal Mach-O slices.");
            end = slice.Offset + slice.Size;
        }
        return selected >= 0 ? slices[selected] : throw new InvalidDataException("No unique arm64 Mach-O slice.");
    }

    public MachOImage(MappedFile file)
    {
        var slice = ArmSlice(file.Bytes);
        var bytes = file.Bytes.Slice(slice.Offset, slice.Size);
        List<ImageSegment> loadOrder = [];
        ReadOnlySpan<byte> fixups = [];
        if (bytes.Length < 32 || ReadUInt32LittleEndian(bytes) != 0xfeedfacf ||
            ReadUInt32LittleEndian(bytes[4..]) != 0x0100000c)
            throw new InvalidDataException("Expected a 64-bit arm64 Mach-O image.");
        uint count = ReadUInt32LittleEndian(bytes[16..]), size = ReadUInt32LittleEndian(bytes[20..]);
        if (size > bytes.Length - 32 || count > size / 8)
            throw new InvalidDataException("Invalid Mach-O command table.");
        var commands = bytes.Slice(32, (int)size);
        for (int i = 0; i < count; i++)
        {
            if (commands.Length < 8) throw new InvalidDataException("Truncated Mach-O command.");
            uint length = ReadUInt32LittleEndian(commands[4..]);
            if (length < 8 || (length & 7) != 0 || length > commands.Length)
                throw new InvalidDataException("Invalid Mach-O command size.");
            var command = commands[..(int)length];
            commands = commands[(int)length..];
            if (ReadUInt32LittleEndian(command) == 0x80000034)
            {
                if (length != 16 || !fixups.IsEmpty) throw InvalidFixups();
                uint start = ReadUInt32LittleEndian(command[8..]), lengthInFile = ReadUInt32LittleEndian(command[12..]);
                if (lengthInFile < 28 || (ulong)start + lengthInFile > (uint)bytes.Length) throw InvalidFixups();
                fixups = bytes.Slice((int)start, (int)lengthInFile);
                continue;
            }
            if (ReadUInt32LittleEndian(command) == 2)
            {
                if (length != 24) throw new InvalidDataException("Invalid LC_SYMTAB.");
                uint start = ReadUInt32LittleEndian(command[8..]), entries = ReadUInt32LittleEndian(command[12..]);
                uint strings = ReadUInt32LittleEndian(command[16..]), limit = ReadUInt32LittleEndian(command[20..]);
                if (start + 16UL * entries > (ulong)bytes.Length || (ulong)strings + limit > (ulong)bytes.Length)
                    throw new InvalidDataException("Invalid Mach-O symbol bounds.");
                var table = bytes.Slice((int)strings, (int)limit);
                for (int j = 0; j < entries; j++)
                {
                    var symbol = bytes.Slice((int)start + j * 16, 16);
                    uint index = ReadUInt32LittleEndian(symbol);
                    if ((symbol[4] & 0xee) != 0x0e || symbol[5] == 0 || index >= limit) continue;
                    var name = table[(int)index..];
                    int end = name[..Math.Min(name.Length, 128)].IndexOf((byte)0);
                    if (end <= 1 || name[0] != '_') continue;
                    string key = System.Text.Encoding.UTF8.GetString(name[1..end]);
                    ulong value = ReadUInt64LittleEndian(symbol[8..]);
                    if (value != 0 && !symbols.TryAdd(key, value) && symbols[key] != value) symbols[key] = 0;
                }
                continue;
            }
            if (ReadUInt32LittleEndian(command) != 0x19) continue;
            if (length < 72 || ReadUInt32LittleEndian(command[64..]) > (length - 72) / 80)
                throw new InvalidDataException("Invalid LC_SEGMENT_64.");
            ulong address = ReadUInt64LittleEndian(command[24..]), memory = ReadUInt64LittleEndian(command[32..]);
            ulong offset = ReadUInt64LittleEndian(command[40..]), data = ReadUInt64LittleEndian(command[48..]);
            uint flags = ReadUInt32LittleEndian(command[60..]);
            uint segmentFlags = ReadUInt32LittleEndian(command[68..]);
            if (address > ulong.MaxValue - memory || offset > (ulong)bytes.Length ||
                data > (ulong)bytes.Length - offset || data > memory)
                throw new InvalidDataException("Invalid Mach-O segment bounds.");
            loadOrder.Add(new(address, file, slice.Offset + (int)offset, (int)data, memory,
                (flags & 1) != 0, (flags & 2) != 0 && (segmentFlags & 0x10) == 0, (flags & 4) != 0));
        }
        foreach (var segment in loadOrder)
            if (segment.Size != 0 && (segment.Readable || segment.Writable || segment.Executable)) segments.Add(segment);
        segments.Sort((a, b) => a.Address.CompareTo(b.Address));
        if (!commands.IsEmpty || !segments.Any(s => s.Executable))
            throw new InvalidDataException("Invalid Mach-O image.");
        Base = segments[0].Address;
        for (int i = 1; i < segments.Count; i++)
            if (segments[i].Address - segments[i - 1].Address < segments[i - 1].Size)
                throw new InvalidDataException("Overlapping Mach-O segments.");
        if (!fixups.IsEmpty)
        {
            int end = 0;
            foreach (var segment in segments.Where(s => s.Length != 0).OrderBy(s => s.Offset))
            {
                if (segment.Offset < end) throw InvalidFixups();
                end = segment.Offset + segment.Length;
            }
            ApplyFixups(fixups, loadOrder);
        }
    }

    public ReadOnlySpan<byte> Read(ulong address, int size, SectionCharacteristics required, bool literal = false)
    {
        foreach (var segment in segments)
        {
            if (address < segment.Address || size < 0 || (uint)size > segment.Size ||
                address - segment.Address > segment.Size - (uint)size ||
                required.HasFlag(SectionCharacteristics.MemRead) && !segment.Readable ||
                required.HasFlag(SectionCharacteristics.MemExecute) && !segment.Executable ||
                required.HasFlag(SectionCharacteristics.MemWrite) && !segment.Writable ||
                literal && segment.Writable) continue;
            ulong offset = address - segment.Address;
            if (offset + (uint)size <= (uint)segment.Length)
                return segment.Bytes.Slice((int)offset, size);
            if (literal || segment.Executable) continue;
            var result = new byte[size];
            if (offset < (uint)segment.Length) segment.Bytes[(int)offset..].CopyTo(result);
            return result;
        }
        throw new InvalidDataException("Pointer outside a mapped Mach-O segment.");
    }

    public ulong Word(ulong address) => ReadUInt64LittleEndian(Read(address, 8, SectionCharacteristics.MemRead));
    public bool IsWritableFlag(ulong address) => IsWritableRange(address, 1);
    public bool IsWritableRange(ulong address, int size) => size > 0 && segments.Any(s =>
        s.Writable && !s.Executable && s.Size >= (uint)size && address >= s.Address && address - s.Address <= s.Size - (uint)size);
    public bool IsDataWord(ulong address) => (address & 7) == 0 && segments.Any(s => s.Readable && !s.Executable &&
        address >= s.Address && s.Length >= 8 && address - s.Address <= (uint)(s.Length - 8));
    public IEnumerable<ulong> DataWords()
    {
        foreach (var segment in segments.Where(s => s.Readable && !s.Executable))
            for (int i = (int)((8 - segment.Address % 8) % 8); i <= segment.Length - 8; i += 8)
                yield return segment.Address + (uint)i;
    }

    public (FunctionExtent? Owner, ulong End) Region(ulong address) => (null, ulong.MaxValue);
    public IReadOnlyDictionary<string, ulong> Symbols => symbols;
    public ulong? TryResolveSymbol(string name) =>
        symbols.TryGetValue(name, out ulong address) && address != 0 ? address : null;
    public EhCallSite[] LandingPads(ulong functionStart) => [];
    public EhTryBlock[] TryBlocks(ulong functionStart) => [];
    public HashSet<ulong> ImportSlots(string name, Func<string, bool> acceptModule) =>
        imports.TryGetValue(name, out var slots) ? new(slots) : [];
}

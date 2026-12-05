using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

readonly record struct RuntimeFunction(uint Begin, uint End, uint Unwind);

sealed record FunctionExtent(RuntimeFunction Root, RuntimeFunction[] Fragments, bool HasHandler);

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
            .Select(group => new FunctionExtent(group.Key, group.ToArray(), group.Any(handlers.Contains)))
            .ToArray();
    }
}

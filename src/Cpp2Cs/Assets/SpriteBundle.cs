namespace Cpp2Cs.Assets;

internal static class SpriteBundle
{
    private readonly record struct Block(long Start, long End, long FileOffset, uint Stored, int Codec);

    internal readonly record struct Payload(int Length, byte[]? Data);
    internal delegate Payload? ReadResource(string name, ulong offset, uint size, bool lengthOnly);

    public static void Read(Stream file, Action<(string, long), float[]> add) =>
        ReadNodes(file, (stream, _, _) => SpriteBinary.Read(stream, add));

    internal static void ReadNodes(Stream file, Action<SerializedFile, string, ReadResource> onSerializedFile)
    {
        void SkipString()
        {
            for (int i = 0; i < 4096; i++)
            {
                int b = file.ReadByte();
                if (b == 0) return;
                if (b < 0) break;
            }
            throw new InvalidDataException("Invalid bundle header string.");
        }
        file.Position = 8;
        int version = new SpriteReader(SpriteBinary.Slice(file, 8, 4), true).Int();
        SkipString(); SkipString();
        var header = new SpriteReader(SpriteBinary.Slice(file, file.Position, 20), true);
        if (header.Long() != file.Length) throw new InvalidDataException("Invalid bundle size.");
        int stored = header.Int(), size = header.Int(), flags = header.Int();
        long start = file.Position;
        if (version >= 7) start = checked(start + 15) & ~15L;
        if ((uint)stored > file.Length - start) throw new InvalidDataException("Invalid bundle directory size.");
        bool atEnd = (flags & 128) != 0;
        long directoryOffset = atEnd ? file.Length - stored : start;
        if ((flags & 63) is not (0 or 2 or 3)) return;
        var info = new SpriteReader(Decode(SpriteBinary.Slice(file, directoryOffset, stored), size, flags), true);
        if (!atEnd) start += stored;
        if ((flags & 512) != 0) start = checked(start + 15) & ~15L;
        long limit = atEnd ? directoryOffset : file.Length;
        if (start > limit) throw new InvalidDataException("Invalid bundle block offset.");
        info.Take(16);
        var blocks = new Block[info.Count(10)];
        long total = 0;
        for (int i = 0; i < blocks.Length; i++)
        {
            uint length = (uint)info.Int();
            uint compressed = (uint)info.Int(); int codec = info.Short() & 63;
            if (compressed > limit - start) throw new InvalidDataException("Invalid bundle block range.");
            blocks[i] = new(total, total + length, start, compressed, codec);
            total += length; start += compressed;
        }
        int count = info.Count(21);
        List<(long Offset, long End, string Name)> nodes = [];
        Dictionary<string, (long Offset, long End)> resourceNodes = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            long offset = info.Long(), length = info.Long(); int nodeFlags = info.Int(); string nodeName = info.TerminatedString().Replace('\\', '/').TrimStart('/');
            if (offset < 0 || offset > total || length < 0 || length > total - offset) throw new InvalidDataException("Invalid bundle node range.");
            if ((nodeFlags & 4) != 0 && length >= 48) nodes.Add((offset, offset + length, nodeName));
            else if (length > 0 && nodeName.Length != 0) resourceNodes.TryAdd(nodeName, (offset, offset + length));
        }
        int cached = -1; ReadOnlyMemory<byte> decoded = default;
        byte[]? ReadRange(long rangeStart, long rangeEnd, bool validateOnly = false)
        {
            if (rangeEnd < rangeStart) throw new InvalidDataException("Invalid bundle range.");
            if (!validateOnly && rangeEnd - rangeStart > SpriteBinary.MaxSlice)
                throw new InvalidDataException("Bundle slice exceeds the reader limit.");
            if (rangeStart == rangeEnd) return [];
            int first = 0, high = blocks.Length;
            while (first < high)
            {
                int mid = first + (high - first) / 2;
                if (blocks[mid].End <= rangeStart) first = mid + 1; else high = mid;
            }
            int last = first;
            while (last < blocks.Length && blocks[last].Start < rangeEnd && blocks[last].Codec is 0 or 2 or 3) last++;
            if (last == first || blocks[last - 1].End < rangeEnd) return null;
            byte[] data = validateOnly ? [] : new byte[(int)(rangeEnd - rangeStart)];
            for (int i = first; i < last; i++)
            {
                var block = blocks[i];
                long from = Math.Max(rangeStart, block.Start), to = Math.Min(rangeEnd, block.End);
                if (from == to) continue;
                int length = (int)(to - from), destination = (int)(from - rangeStart);
                if (block.Codec == 0)
                {
                    if (block.End - block.Start != block.Stored) throw new InvalidDataException("Invalid uncompressed block size.");
                    if (validateOnly) continue;
                    file.Position = block.FileOffset + (from - block.Start);
                    file.ReadExactly(data.AsSpan(destination, length));
                    continue;
                }
                if (cached != i)
                {
                    if (block.Stored > SpriteBinary.MaxSlice || block.End - block.Start > SpriteBinary.MaxSlice) throw new InvalidDataException("Compressed block exceeds the sprite reader limit.");
                    decoded = Decode(SpriteBinary.Slice(file, block.FileOffset, (int)block.Stored), (int)(block.End - block.Start), block.Codec);
                    cached = i;
                }
                if (!validateOnly) decoded.Span.Slice((int)(from - block.Start), length).CopyTo(data.AsSpan(destination));
            }
            return data;
        }
        HashSet<(long Offset, long End)> validated = [];
        Payload? Resource(string name, ulong offset, uint size, bool lengthOnly)
        {
            if (!resourceNodes.TryGetValue(name, out var node)) return null;
            if (!validated.Contains(node))
            {
                if (ReadRange(node.Offset, node.End, validateOnly: true) == null) return null;
                validated.Add(node);
            }
            if (size > SpriteBinary.MaxSlice || offset > (ulong)(node.End - node.Offset) || size > (ulong)(node.End - node.Offset) - offset)
                return new(0, null);
            long start = node.Offset + (long)offset;
            return new((int)size, lengthOnly ? null : ReadRange(start, start + size));
        }
        foreach (var node in nodes.OrderBy(n => n.Offset))
        {
            if (ReadRange(node.Offset, node.End, validateOnly: true) == null) continue;
            long length = node.End - node.Offset;
            byte[] Slice(long offset, int count)
            {
                if (offset < 0 || offset > length || count < 0 || count > length - offset)
                    throw new InvalidDataException("Invalid serialized node slice.");
                return ReadRange(node.Offset + offset, node.Offset + offset + count)!;
            }
            onSerializedFile(new(length, Slice), node.Name, Resource);
        }
    }

    private static ReadOnlyMemory<byte> Decode(ReadOnlyMemory<byte> input, int size, int flags)
    {
        int codec = flags & 63;
        if (codec == 0 && input.Length == size) return input;
        if (codec is not (2 or 3)) throw new InvalidDataException("Unsupported bundle block.");
        return DecodeLz4(input, size);
    }

    internal static byte[] DecodeLz4(ReadOnlyMemory<byte> input, int size)
    {
        if ((uint)size > SpriteBinary.MaxSlice || size > 255L * input.Length) throw new InvalidDataException("Invalid LZ4 block size.");
        var r = new SpriteReader(input); var output = new byte[size]; int pos = 0;
        int Length(int nibble)
        {
            int length = nibble;
            if (length == 15)
            {
                byte next;
                do { next = r.Byte(); length = checked(length + next); } while (next == 255);
            }
            return length;
        }
        while (r.Left > 0)
        {
            int token = r.Byte(), literals = Length(token >> 4);
            if (literals > size - pos) throw new InvalidDataException("Invalid LZ4 literal count.");
            r.Take(literals).Span.CopyTo(output.AsSpan(pos)); pos += literals;
            if (r.Left == 0) break;
            int distance = r.Byte() | (r.Byte() << 8), match = checked(4 + Length(token & 15));
            if (distance == 0 || distance > pos || match > size - pos) throw new InvalidDataException("Invalid LZ4 match.");
            for (int i = 0; i < match; i++, pos++) output[pos] = output[pos - distance];
        }
        if (pos != size) throw new InvalidDataException("Incomplete LZ4 block.");
        return output;
    }
}

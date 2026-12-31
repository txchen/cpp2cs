using static System.Buffers.Binary.BinaryPrimitives;

namespace Cpp2Cs;

sealed partial class MachOImage
{
    enum PointerKind : ushort { Arm64E = 1, Pointer64 = 2, Offset64 = 6, Userland = 9, Userland24 = 12 }

    readonly Dictionary<string, HashSet<ulong>> imports = [];
    readonly HashSet<ulong> binds = [];

    internal bool HasBind(ulong address, int width)
    {
        if (binds.Count == 0) return false;
        for (int i = -7; i < width; i++)
            if (binds.Contains(unchecked(address + (ulong)i))) return true;
        return false;
    }

    static InvalidDataException InvalidFixups() => new("Invalid Mach-O chained fixups.");

    void ApplyFixups(ReadOnlySpan<byte> data, List<ImageSegment> loadOrder)
    {
        uint start = ReadUInt32LittleEndian(data[4..]);
        uint importsStart = ReadUInt32LittleEndian(data[8..]), names = ReadUInt32LittleEndian(data[12..]);
        uint count = ReadUInt32LittleEndian(data[16..]), format = ReadUInt32LittleEndian(data[20..]);
        int stride = format switch { 1 => 4, 2 => 8, 3 => 16, _ => 0 };
        if (ReadUInt32LittleEndian(data) != 0 || start < 28 || start > data.Length - 4 ||
            count != 0 && (stride == 0 || importsStart < 28 || names >= data.Length ||
                importsStart + (ulong)stride * count > names || ReadUInt32LittleEndian(data[24..]) != 0))
            throw InvalidFixups();
        int limit = count == 0 ? data.Length : (int)importsStart;
        if (start > limit - 4) throw InvalidFixups();
        var starts = data[(int)start..limit];
        var importTable = count == 0 ? default : data[(int)importsStart..(int)names];
        var strings = count == 0 ? default : data[(int)names..];
        uint segmentsCount = ReadUInt32LittleEndian(starts);
        if (segmentsCount > loadOrder.Count || segmentsCount > (starts.Length - 4) / 4) throw InvalidFixups();
        for (int i = 0; i < segmentsCount; i++)
        {
            uint offset = ReadUInt32LittleEndian(starts[(4 + 4 * i)..]);
            if (offset == 0) continue;
            if (offset < 4 + 4 * segmentsCount || offset > starts.Length - 22) throw InvalidFixups();
            var info = starts[(int)offset..];
            uint size = ReadUInt32LittleEndian(info);
            int pageSize = ReadUInt16LittleEndian(info[4..]);
            var kind = (PointerKind)ReadUInt16LittleEndian(info[6..]);
            ulong relative = ReadUInt64LittleEndian(info[8..]);
            int pages = ReadUInt16LittleEndian(info[20..]);
            var segment = loadOrder[i];
            if (size < 22 + 2 * pages || size > info.Length || pageSize is not (4096 or 16384) ||
                !Enum.IsDefined(kind) || segment.Address < Base || relative != segment.Address - Base ||
                pages != 0 && (ulong)(pages - 1) * (uint)pageSize >= segment.Size || !segment.Readable)
                throw InvalidFixups();
            var entries = info[22..(int)size];
            byte[] bytes = segment.Bytes.ToArray();
            bool arm = kind is PointerKind.Arm64E or PointerKind.Userland or PointerKind.Userland24;
            int step = arm ? 8 : 4;
            for (int page = 0; page < pages; page++)
            {
                int first = ReadUInt16LittleEndian(entries[(2 * page)..]);
                if (first == 0xffff) continue;
                int extra = (first & 0x8000) == 0 ? -1 : first & 0x7fff;
                int previousEnd = 0;
                int pageStart = page * pageSize;
                do
                {
                    if (extra >= 0)
                    {
                        if (extra < pages || extra >= entries.Length / 2) throw InvalidFixups();
                        first = ReadUInt16LittleEndian(entries[(2 * extra++)..]);
                        if ((first & 0x8000) != 0) extra = -1;
                    }
                    int pos = first & 0x7fff;
                    while (true)
                    {
                        if (pos < previousEnd || pos % step != 0 || pos > pageSize - 8 || pageStart + pos > bytes.Length - 8)
                            throw InvalidFixups();
                        previousEnd = pos + 8;
                        var field = bytes.AsSpan(pageStart + pos, 8);
                        ulong raw = ReadUInt64LittleEndian(field);
                        int next = (int)(raw >> 51) & (arm ? 0x7ff : 0xfff);
                        if ((raw & (1UL << (arm ? 62 : 63))) != 0)
                        {
                            uint mask = arm && kind != PointerKind.Userland24 ? 0xffffu : 0xffffffu;
                            uint ordinal = (uint)raw & mask;
                            if (ordinal >= count) throw InvalidFixups();
                            var import = importTable.Slice((int)ordinal * stride, stride);
                            Bind(segment.Address + (uint)(pageStart + pos), raw, arm, import, strings);
                            field.Clear();
                        }
                        else WriteUInt64LittleEndian(field, Rebase(raw, arm, kind));
                        if (next == 0) break;
                        pos += next * step;
                    }
                } while (extra >= 0);
            }
            int index = segments.IndexOf(segment);
            if (index < 0) throw InvalidFixups();
            segments[index] = segment with { Rebased = bytes };
        }
    }

    void Bind(ulong address, ulong raw, bool arm, ReadOnlySpan<byte> import, ReadOnlySpan<byte> strings)
    {
        binds.Add(address);
        uint name = import.Length == 16 ? ReadUInt32LittleEndian(import[4..]) : ReadUInt32LittleEndian(import) >> 9;
        if (name >= strings.Length) throw InvalidFixups();
        if (!arm && (raw >> 24 & 255) != 0 || arm && raw >> 63 == 0 && (raw >> 32 & 0x7ffff) != 0 ||
            import.Length == 8 && ReadUInt32LittleEndian(import[4..]) != 0 ||
            import.Length == 16 && ReadUInt64LittleEndian(import[8..]) != 0) return;
        var text = strings[(int)name..];
        int end = text[..Math.Min(text.Length, 128)].IndexOf((byte)0);
        if (end <= 1 || text[0] != '_') return;
        string key = System.Text.Encoding.UTF8.GetString(text[1..end]);
        if (!imports.TryGetValue(key, out var slots)) imports.Add(key, slots = []);
        slots.Add(address);
    }

    ulong Rebase(ulong raw, bool arm, PointerKind kind)
    {
        bool authenticated = arm && raw >> 63 != 0;
        int bits = arm ? 43 : 36;
        ulong target = authenticated ? (uint)raw : raw & ((1UL << bits) - 1);
        if (authenticated || kind is PointerKind.Offset64 or PointerKind.Userland or PointerKind.Userland24)
        {
            if (target > ulong.MaxValue - Base) throw InvalidFixups();
            target += Base;
        }
        return authenticated ? target : target | (raw >> bits & 255) << 56;
    }
}

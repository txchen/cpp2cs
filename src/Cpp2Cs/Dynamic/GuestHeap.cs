namespace Cpp2Cs;

sealed class GuestHeap(Sandbox guest)
{
    internal const ulong Start = 0x600000000000;
    internal const int Capacity = 1 << 20;
    internal const ulong ClassStart = Start - Capacity - 4096;
    internal const int VtableOffset = 0x138;
    static readonly byte[] Zeroes = new byte[Capacity];
    static readonly ValueLayout StringLayout = new("System.String", 8, 14, []);
    readonly Dictionary<(string Name, string? Image), ulong> classes = [];
    readonly Dictionary<ulong, ValueLayout> layouts = [];
    readonly Dictionary<ulong, (ulong Class, int Length, ulong Bounds, int[]? Shape)> objects = [];
    Dictionary<int, Dictionary<int, ulong>> tables = [];
    int classBytes;
    int cursor;

    public void Reset(Dictionary<int, Dictionary<int, ulong>>? vtables = null)
    {
        if (classBytes > 0) guest.WriteMemory(ClassStart, Zeroes.AsSpan(0, classBytes));
        classBytes = 0;
        tables = vtables ?? [];
        if (cursor > 0) guest.WriteMemory(Start, Zeroes.AsSpan(0, cursor));
        cursor = 0;
        objects.Clear();
        classes.Clear();
        layouts.Clear();
    }

    public ulong Allocate(int size)
    {
        if (size <= 0 || size > Capacity - cursor) throw new InvalidOperationException("Guest heap budget exhausted.");
        ulong address = Start + (uint)cursor;
        cursor += (size + 15) & ~15;
        return address;
    }

    public ulong Class(ValueLayout layout)
    {
        var key = (layout.Name, layout.Element?.Image ?? layout.Image);
        if (classes.TryGetValue(key, out ulong address)) return address;
        var slots = tables.GetValueOrDefault(layout.Definition);
        int size = VtableOffset + 8 + (slots == null ? 0 : 16 * (slots.Keys.Max() + 1));
        if (size > Capacity - classBytes) throw new InvalidOperationException("Guest class budget exhausted.");
        address = ClassStart + (uint)classBytes;
        classBytes += size;
        if (slots != null)
            foreach (var (slot, target) in slots)
                guest.WriteMemory(address + VtableOffset + 16u * (uint)slot, BitConverter.GetBytes(target));
        classes.Add(key, address);
        layouts.Add(address, layout);
        return address;
    }

    ulong Object(ulong klass, int size, int length, ulong bounds = 0, int[]? shape = null)
    {
        ulong address = Allocate(size);
        objects.Add(address, (klass, length, bounds, shape));
        guest.WriteMemory(address, BitConverter.GetBytes(klass));
        return address;
    }

    public ulong New(ulong klass, bool array, ulong length)
    {
        if (!layouts.TryGetValue(klass, out var layout) || layout.Code != (array ? 0x1d : 0x12))
            throw new InvalidOperationException("Unknown guest class.");
        if (!array) return Object(klass, layout.InstanceSize, 0);
        return NewArray(klass, layout, length, null);
    }

    public ulong NewFull(ulong klass, ulong lengths, ulong lowerBounds)
    {
        if (!layouts.TryGetValue(klass, out var layout) || layout.Code != 0x14 || lengths == 0)
            throw new InvalidOperationException("Invalid guest rectangular array.");
        if (lengths > ulong.MaxValue - 8u * (uint)layout.Rank ||
            lowerBounds != 0 && lowerBounds > ulong.MaxValue - 4u * (uint)layout.Rank)
            throw new InvalidOperationException("Invalid guest array bounds.");
        var shape = new int[layout.Rank];
        for (uint i = 0; i < shape.Length; i++)
        {
            ulong size = guest.Word(lengths + 8 * i);
            if (size > 65536 || lowerBounds != 0 && BitConverter.ToInt32(guest.Bytes(lowerBounds + 4 * i, 4)) != 0)
                throw new InvalidOperationException("Unsupported guest array bounds.");
            shape[i] = (int)size;
        }
        return Rectangular(klass, layout, shape);
    }

    ulong Rectangular(ulong klass, ValueLayout layout, int[] shape)
    {
        ulong length = 1;
        foreach (int dimension in shape) length *= (uint)dimension;
        return NewArray(klass, layout, length, shape);
    }

    ulong NewArray(ulong klass, ValueLayout layout, ulong length, int[]? shape)
    {
        int stride = layout.Element!.Size;
        if (length > 65536 || length > (ulong)((Capacity - 32) / stride))
            throw new InvalidOperationException("Guest array length exceeds the budget.");
        ulong bounds = shape == null ? 0 : Allocate(16 * shape.Length);
        ulong address = Object(klass, 32 + (int)length * stride, (int)length, bounds, shape);
        if (shape != null)
        {
            guest.WriteMemory(address + 16, BitConverter.GetBytes(bounds));
            for (uint i = 0; i < shape.Length; i++)
                guest.WriteMemory(bounds + 16 * i, BitConverter.GetBytes((ulong)shape[i]));
        }
        guest.WriteMemory(address + 24, BitConverter.GetBytes(length));
        return address;
    }

    public ulong NewString(byte[] text)
    {
        int length = text.Length / 2;
        ulong address = Object(Class(StringLayout), 22 + text.Length, length);
        guest.WriteMemory(address + 16, BitConverter.GetBytes(length));
        if (length != 0) guest.WriteMemory(address + 20, text);
        return address;
    }

    public byte[] Encode(ValueLayout layout, CaseValue value)
    {
        if (layout.ByRef)
        {
            ulong storage = Allocate(layout.Size);
            guest.WriteMemory(storage, value.Data);
            return BitConverter.GetBytes(storage);
        }
        if (!layout.Reference) return value.Data;
        if (value.IsNull) return new byte[8];
        if (layout.Code == 14) return BitConverter.GetBytes(NewString(value.Data));
        var items = value.Items!;
        ulong address = value.Shape == null ? New(Class(layout), layout.Element != null, (ulong)items.Length)
            : Rectangular(Class(layout), layout, value.Shape);
        for (int i = 0; i < items.Length; i++)
        {
            var child = layout.Element ?? layout.Fields[i].Layout;
            int offset = layout.Element != null ? 32 + i * child.Size : layout.Fields[i].Offset;
            guest.WriteMemory(address + (uint)offset, Encode(child, items[i]));
        }
        return BitConverter.GetBytes(address);
    }

    public CaseValue Decode(ValueLayout layout, byte[] bytes)
    {
        if (layout.ByRef) return new(guest.Bytes(BitConverter.ToUInt64(bytes), layout.Size));
        if (!layout.Reference) return new(bytes);
        ulong address = BitConverter.ToUInt64(bytes);
        if (address == 0) return CaseValue.Null;
        if (!objects.TryGetValue(address, out var info) || info.Class != Class(layout) ||
            guest.Word(address) != info.Class || guest.Word(address + 8) != 0)
            throw new InvalidOperationException("Invalid guest object header.");
        if (layout.Code == 14)
        {
            if (BitConverter.ToInt32(guest.Bytes(address + 16, 4)) != info.Length ||
                BitConverter.ToUInt16(guest.Bytes(address + 20 + 2u * (uint)info.Length, 2)) != 0)
                throw new InvalidOperationException("Invalid guest string.");
            return new(guest.Bytes(address + 20, info.Length * 2));
        }
        if (layout.Element != null && (guest.Word(address + 16) != info.Bounds || guest.Word(address + 24) != (ulong)info.Length))
            throw new InvalidOperationException("Invalid guest array header.");
        if (info.Shape != null)
            for (uint i = 0; i < info.Shape.Length; i++)
                if (guest.Word(info.Bounds + 16 * i) != (ulong)info.Shape[i] || guest.Word(info.Bounds + 16 * i + 8) != 0)
                    throw new InvalidOperationException("Invalid guest array bounds.");
        var items = new CaseValue[layout.Element == null ? layout.Fields.Length : info.Length];
        for (int i = 0; i < items.Length; i++)
        {
            var child = layout.Element ?? layout.Fields[i].Layout;
            int offset = layout.Element != null ? 32 + i * child.Size : layout.Fields[i].Offset;
            items[i] = Decode(child, guest.Bytes(address + (uint)offset, child.Size));
        }
        return new([], items, Shape: info.Shape);
    }
}

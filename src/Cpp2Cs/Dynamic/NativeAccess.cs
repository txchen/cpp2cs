namespace Cpp2Cs;

record VirtualSite(int Input, int Register, bool Memory, ulong Target);

enum Origin { Unknown, Receiver, Projected, Descriptor, StaticBlock, Class, Method, Image, Page, Slot, Tainted, Mask }

readonly record struct NativeValue(Origin Kind, ulong Address = 0, int Input = -1)
{
    public bool ImageDerived => Kind is Origin.Image or Origin.Page or Origin.Slot or Origin.Tainted;

    public NativeValue Load(ulong offset) => Kind switch
    {
        Origin.Receiver when offset == 0 => new(Origin.Class, Input: Input),
        Origin.Class => new(Origin.Method, offset, Input),
        _ => default
    };
}

sealed class NativeAccess(IBinaryImage image, Leaf leaf, RuntimeTypes types, Func<ulong, bool, string?> slot,
    Func<NativeValue, ulong, int, bool, string?> dispatch)
{
    public string? VirtualCall(NativeValue method, NativeValue receiver, ulong pc, int register, bool memory = false) =>
        method.Kind != Origin.Method ? "external_call" :
        receiver.Kind != Origin.Receiver || method.Input != receiver.Input ? "virtual_call" : dispatch(method, pc, register, memory);

    readonly ulong first = image.Segments.Min(s => s.Address);
    readonly ulong limit = image.Segments.Max(s => s.Address + s.Size);

    public NativeValue Immediate(ulong value) =>
        value >= first && value < limit ? new(Origin.Image, value) : default;

    public NativeValue Address(ulong address) => new(leaf.Classes.ContainsKey(address) ? Origin.Slot : Origin.Image, address);

    public NativeValue Pointer(ulong address) => leaf.Classes.TryGetValue(address, out var type)
        ? new(Origin.Descriptor, address, type.Definition)
        : leaf.Literals.ContainsKey(address) ? default : Immediate(image.Word(address));

    public NativeValue Project(NativeValue source, ulong offset, int width, bool pointerLoad)
    {
        if (offset >= 4112) return default;
        if (source.Kind is Origin.Receiver or Origin.Projected && offset >= 16)
        {
            int owner = source.Kind == Origin.Receiver ? leaf.Inputs[source.Input].Definition : source.Input;
            leaf.Accesses.Add((owner, (int)offset, width));
            if (owner >= 0 && pointerLoad && types.ReferenceFieldAt(owner, offset, false) is { } member &&
                types.DeclarationSignature(member.Field.Type) is { Code: 0x12 } child)
                return new(Origin.Projected, Input: child.Definition);
        }
        if (source.Kind == Origin.Descriptor && offset == leaf.StaticOffset && pointerLoad)
            return new(Origin.StaticBlock, source.Address, source.Input);
        if (source.Kind == Origin.StaticBlock && source.Input >= 0)
        {
            leaf.StaticAccesses.Add((source.Input, (int)offset));
            if (pointerLoad)
            {
                var descriptor = leaf.Classes[source.Address];
                if (descriptor.TypeArgument >= 0 && offset == 0)
                    return new(Origin.Projected, Input: descriptor.TypeArgument);
                if (types.ReferenceFieldAt(source.Input, offset, true) is { } field &&
                    types.DeclarationSignature(field.Field.Type) is { Code: 0x12 } child)
                    return new(Origin.Projected, Input: child.Definition);
            }
        }
        return default;
    }

    public string? Read(ulong address, int width, bool typeSlot = false)
    {
        if (width <= 0 || address > ulong.MaxValue - (uint)width ||
            image is MachOImage mach && mach.HasBind(address, width)) return "global_access";
        foreach (var segment in image.Segments)
        {
            if (!segment.Readable || address < segment.Address || segment.Length < width ||
                address - segment.Address > (uint)(segment.Length - width)) continue;
            if (segment.Writable && (!typeSlot || segment.Executable || !image.IsWritableRange(address, 8)))
                return "global_access";
            return typeSlot ? slot(address, segment.Writable) : null;
        }
        return "global_access";
    }
}

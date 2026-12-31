namespace Cpp2Cs;

record VirtualSite(int Input, int Register, bool Memory, ulong Target);

enum Origin { Unknown, Receiver, Class, Method, Image, Page, Slot, Tainted, Mask }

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

sealed class NativeAccess(IBinaryImage image, Dictionary<ulong, ValueLayout> classes, Func<ulong, bool, string?> slot,
    Func<NativeValue, ulong, int, bool, string?> dispatch)
{
    public string? VirtualCall(NativeValue method, NativeValue receiver, ulong pc, int register, bool memory = false) =>
        method.Kind != Origin.Method ? "external_call" :
        receiver.Kind != Origin.Receiver || method.Input != receiver.Input ? "virtual_call" : dispatch(method, pc, register, memory);

    readonly ulong first = image.Segments.Min(s => s.Address);
    readonly ulong limit = image.Segments.Max(s => s.Address + s.Size);

    public NativeValue Immediate(ulong value) =>
        value >= first && value < limit ? new(Origin.Image, value) : default;

    public NativeValue Address(ulong address) => new(classes.ContainsKey(address) ? Origin.Slot : Origin.Image, address);

    public NativeValue Pointer(ulong address) => classes.ContainsKey(address) ? default : Immediate(image.Word(address));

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

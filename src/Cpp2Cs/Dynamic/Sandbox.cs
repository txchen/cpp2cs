using System.Runtime.InteropServices;

namespace Cpp2Cs;

sealed unsafe class Sandbox : IDisposable
{
    const int Arm64 = 2, X86 = 4, ArmMode = 0, Mode64 = 8;
    const int ArmPc = 260, Rip = 41;
    const uint Read = 1, Write = 2, Execute = 4;
    const ulong Page = 4096;
    const int MemoryReadWrite = (1 << 10) | (1 << 11);
    const ulong Stack = 0x700000000000;
    const int StackSize = 128 * 1024;
    internal const ulong StackTop = Stack + StackSize;
    internal const ulong Sentinel = StackTop + Page;
    static readonly byte[] EmptyStack = new byte[StackSize];
    readonly Unicorn api;
    readonly nint engine, initial;
    readonly int pc;
    readonly bool arm;
    readonly GuestHeap heap;
    readonly HashSet<ulong> hooks = [];
    readonly HashSet<ulong> extraPages = [];
    readonly List<(ulong Start, ulong End)> imageRanges = [];
    Leaf? active;
    readonly IBinaryImage image;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void CodeHook(nint engine, ulong address, uint size, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void MemoryHook(nint engine, int type, ulong address, int size, long value, nint data);
    readonly MemoryHook memory;
    readonly CodeHook intercept;
    Exception? fault;

    public Sandbox(Unicorn api, IBinaryImage image)
    {
        this.api = api;
        this.image = image;
        heap = new(this);
        intercept = Intercept;
        memory = CheckMemory;
        arm = image.Format is BinaryFormat.Elf64Arm or BinaryFormat.MachOArm;
        pc = arm ? ArmPc : Rip;
        nint handle;
        api.Check(api.Open(arm ? Arm64 : X86, arm ? ArmMode : Mode64, &handle));
        engine = handle;
        try
        {
            MapImage(image);
            api.Check(api.Map(engine, GuestHeap.ClassStart, GuestHeap.Capacity, Read));
            api.Check(api.Map(engine, GuestHeap.Start, GuestHeap.Capacity, Read | Write));
            nint hook;
            api.Check(api.Hook(engine, &hook, MemoryReadWrite, Marshal.GetFunctionPointerForDelegate(memory),
                0, GuestHeap.ClassStart, GuestHeap.Start + GuestHeap.Capacity - 1));
            api.Check(api.Map(engine, Stack, StackSize, Read | Write));
            api.Check(api.Map(engine, Sentinel, Page, Read | Execute));
            nint context;
            api.Check(api.Allocate(engine, &context));
            initial = context;
            api.Check(api.Save(engine, initial));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    void MapImage(IBinaryImage image)
    {
        ulong end = 0, dataEnd = 0;
        uint previous = 0;
        foreach (var segment in image.Segments.OrderBy(s => s.Address))
        {
            ulong segmentEnd = checked(segment.Address + segment.Size);
            if (segment.Address < Sentinel + Page && segmentEnd > Stack - Page ||
                segment.Address < GuestHeap.Start + GuestHeap.Capacity + Page && segmentEnd > GuestHeap.ClassStart - Page)
                throw new InvalidDataException("Image overlaps guest memory.");
            if (segment.Length == 0 || !segment.Executable && (!segment.Readable || segment.Writable)) continue;
            ulong start = segment.Address & ~(Page - 1);
            ulong limit = checked(segment.Address + (uint)segment.Length + Page - 1) & ~(Page - 1);
            uint flags = segment.Executable ? Read | Execute : Read;
            if (segment.Address < dataEnd || start < end && flags != previous)
                throw new InvalidDataException("Overlapping guest pages with incompatible permissions.");
            start = Math.Max(start, end);
            if (limit > start)
            {
                api.Check(api.Map(engine, start, limit - start, flags));
                imageRanges.Add((start, limit));
            }
            WriteMemory(segment.Address, segment.Bytes);
            dataEnd = segment.Address + (uint)segment.Length;
            end = Math.Max(limit, end);
            previous = flags;
        }
    }

    internal void WriteMemory(ulong address, ReadOnlySpan<byte> data)
    {
        fixed (byte* bytes = data) api.Check(api.Write(engine, address, bytes, (uint)data.Length));
    }

    internal void ReadMemory(ulong address, Span<byte> data)
    {
        fixed (byte* bytes = data) api.Check(api.Read(engine, address, bytes, (uint)data.Length));
    }

    internal void WriteRegister(int register, ReadOnlySpan<byte> data)
    {
        Span<byte> buffer = stackalloc byte[16];
        buffer.Clear();
        data.CopyTo(buffer);
        fixed (byte* bytes = buffer) api.Check(api.WriteRegister(engine, register, bytes));
    }

    internal void ReadRegister(int register, Span<byte> data)
    {
        Span<byte> buffer = stackalloc byte[16];
        fixed (byte* bytes = buffer) api.Check(api.ReadRegister(engine, register, bytes));
        buffer[..data.Length].CopyTo(data);
    }

    internal byte[] Bytes(ulong address, int count)
    {
        var bytes = new byte[count];
        if (count != 0) ReadMemory(address, bytes);
        return bytes;
    }

    internal ulong Word(ulong address) => BitConverter.ToUInt64(Bytes(address, 8));

    ulong Register(int register)
    {
        ulong value;
        api.Check(api.ReadRegister(engine, register, &value));
        return value;
    }

    internal ulong Argument(int index) => Register(arm ? Arm64Call.X0 + index : index switch
    {
        0 => Win64Call.Rcx, 1 => Win64Call.Rdx, 2 => Win64Call.R8, _ => throw new ArgumentOutOfRangeException(nameof(index))
    });

    internal int FloatRegister => arm ? Arm64Call.Q0 : Win64Call.Xmm0;
    internal void Return(ulong value) => WriteRegister(arm ? Arm64Call.X0 : 35, BitConverter.GetBytes(value));

    void CheckMemory(nint handle, int type, ulong address, int size, long value, nint data)
    {
        const int memoryWrite = 17;
        if (heap.Allowed(address, size, type == memoryWrite)) return;
        if (type != memoryWrite && active != null &&
            (size == 1 && active.Initialized.Contains(address) ||
             size == 8 && (active.Classes.ContainsKey(address) || active.Literals.ContainsKey(address)))) return;
        fault = new InvalidOperationException("unmodeled_access");
        api.Stop(handle);
    }

    void Intercept(nint handle, ulong address, uint size, nint data)
    {
        try
        {
            if (active == null) return;
            if (active.VirtualSites.TryGetValue(address, out var site))
            {
                ulong klass = heap.Class(active.Inputs[site.Input]);
                if (Word(Argument(0)) != klass || Register(site.Register) != (site.Memory ? klass : site.Target))
                    throw new InvalidOperationException("Unexpected virtual call target.");
                return;
            }
            if (!active.Helpers.TryGetValue(address, out var helper)) return;
            helper(this, heap);
            if (active.ImportReturns.TryGetValue(address, out ulong continuation))
            {
                WriteRegister(pc, BitConverter.GetBytes(continuation));
                return;
            }
            ulong target;
            if (arm) target = Register(2);
            else
            {
                ulong sp = Register(44);
                target = Word(sp);
                WriteRegister(44, BitConverter.GetBytes(sp + 8));
            }
            WriteRegister(pc, BitConverter.GetBytes(target));
        }
        catch (Exception ex)
        {
            fault = ex;
            api.Stop(handle);
        }
    }

    void Prepare(Leaf leaf)
    {
        if (active != null && !ReferenceEquals(active, leaf))
        {
            foreach (ulong slot in active.Classes.Keys.Concat(active.Literals.Keys))
                WriteMemory(slot, BitConverter.GetBytes(image.IsWritableRange(slot, 8) ? 0UL : image.Word(slot)));
            foreach (ulong flag in active.Initialized) WriteMemory(flag, [0]);
        }
        active = leaf;
        foreach (var address in leaf.Helpers.Keys.Concat(leaf.VirtualSites.Keys))
        {
            if (!hooks.Add(address)) continue;
            nint hook;
            api.Check(api.Hook(engine, &hook, 4, Marshal.GetFunctionPointerForDelegate(intercept), 0, address, address));
        }
        foreach (ulong address in leaf.Classes.Keys.Concat(leaf.Literals.Keys).Concat(leaf.Initialized))
        {
            if (!image.IsWritableRange(address, 1)) continue;
            ulong page = address & ~(Page - 1);
            if (extraPages.Add(page) && !imageRanges.Any(range => page >= range.Start && page < range.End))
            {
                api.Check(api.Map(engine, page, Page, Read));
                nint hook;
                api.Check(api.Hook(engine, &hook, MemoryReadWrite, Marshal.GetFunctionPointerForDelegate(memory),
                    0, page, page + Page - 1));
            }
        }
        foreach (ulong flag in leaf.Initialized) WriteMemory(flag, [1]);
        foreach (var (address, layout) in leaf.Classes)
            WriteMemory(address, BitConverter.GetBytes(heap.Class(layout)));
        heap.InitializeClasses(leaf);
        foreach (var (address, text) in leaf.Literals)
            WriteMemory(address, BitConverter.GetBytes(heap.NewString(CaseValue.Text(text).Data)));
    }

    public Observation Run(ulong entry, Leaf leaf, CaseValue[] inputs, int budget)
    {
        api.Check(api.Restore(engine, initial));
        WriteMemory(Stack, EmptyStack);
        heap.Reset(leaf.Vtables);
        fault = null;
        Prepare(leaf);
        var args = inputs.Select((v, i) => heap.Encode(leaf.Inputs[i], v)).ToArray();
        var globals = heap.PrepareStatics(leaf, args);
        leaf.Plan.Prepare(this, args);
        int error = api.Start(engine, entry, Sentinel, 0, checked((nuint)budget));
        if (fault != null) throw new InvalidOperationException(fault.Message, fault);
        api.Check(error);
        if (Register(pc) != Sentinel) throw new InvalidOperationException("Instruction budget exhausted before return.");
        var result = heap.Decode(leaf.Result, leaf.Plan.Result(this));
        for (int i = 0; i < globals.Length; i++)
            args[leaf.ArgumentCount + i] = Bytes(globals[i], leaf.Statics[i].Layout.Size);
        return new(result, args.Select((a, i) => i >= leaf.ArgumentCount || leaf.Inputs[i].Mutable ? heap.Decode(leaf.Inputs[i], a) : inputs[i]).ToArray());
    }

    public void Dispose()
    {
        if (initial != 0) api.Free(initial);
        api.Close(engine);
        GC.KeepAlive(intercept);
        GC.KeepAlive(memory);
    }
}

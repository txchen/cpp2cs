using System.Reflection.PortableExecutable;
using System.Text;

namespace Cpp2Cs;

delegate void GuestHelper(Sandbox guest, GuestHeap heap);
record RuntimeHelper(GuestHelper? Handler, string Reason = "runtime_metadata");

sealed class RuntimeHelpersTable
{
    readonly IBinaryImage image;
    readonly Dictionary<ulong, RuntimeHelper> symbols = [];
    readonly Dictionary<ulong, RuntimeHelper> imports = [];

    public RuntimeHelpersTable(IBinaryImage image)
    {
        this.image = image;
        void Add(RuntimeHelper helper, params string[] names)
        {
            foreach (string name in names)
            {
                if (image.TryResolveSymbol(name) is ulong address)
                    Register(symbols, address, helper);
                foreach (ulong slot in image.ImportSlots(name, _ => true)) Register(imports, slot, helper);
            }
        }
        Add(new((_, _) => { }), "il2cpp_codegen_initialize_runtime_metadata", "il2cpp_codegen_initialize_method",
            "il2cpp_runtime_class_init", "il2cpp_codegen_runtime_class_init");
        Add(new((g, h) => g.Return(h.New(g.Argument(0), false, 0))), "il2cpp_object_new", "il2cpp_codegen_object_new");
        Add(new((g, h) => g.Return(h.New(g.Argument(0), true, g.Argument(1)))), "SZArrayNew", "il2cpp_array_new_specific");
        Add(new((g, h) => String(g, h, true, true)), "il2cpp_string_new_utf16");
        Add(new((g, h) => String(g, h, false, true)), "il2cpp_string_new_len");
        Add(new((g, h) => String(g, h, false, false)), "il2cpp_string_new");
        Add(new(null, "icall"), "il2cpp_resolve_icall", "il2cpp_codegen_resolve_icall");
        foreach (var (name, address) in image.Symbols)
            if (address != 0 && name.StartsWith("il2cpp_", StringComparison.Ordinal))
                symbols.TryAdd(address, new(null));
    }

    static void Register(Dictionary<ulong, RuntimeHelper> table, ulong address, RuntimeHelper helper)
    {
        if (!table.TryAdd(address, helper) && table[address] != helper) table[address] = new(null);
    }

    public RuntimeHelper? Resolve(ulong address)
    {
        if (symbols.TryGetValue(address, out var helper)) return helper;
        if (imports.Count == 0) return null;
        try
        {
            if (image.Format == BinaryFormat.Pe64Win64)
            {
                var bytes = image.Read(address, 6, SectionCharacteristics.MemExecute);
                if (bytes[0] == 0xff && bytes[1] == 0x25)
                    return imports.GetValueOrDefault(unchecked(address + 6 + (ulong)BitConverter.ToInt32(bytes[2..])));
            }
            else
            {
                var bytes = image.Read(address, 16, SectionCharacteristics.MemExecute);
                uint page = BitConverter.ToUInt32(bytes), load = BitConverter.ToUInt32(bytes[4..]);
                uint add = BitConverter.ToUInt32(bytes[8..]), branch = BitConverter.ToUInt32(bytes[12..]);
                if ((page & 0x9f00001f) == 0x90000010 && (load & 0xffc003ff) == 0xf9400211 &&
                    (add & 0xffc003ff) == 0x91000210 && branch == 0xd61f0220 &&
                    (load >> 10 & 4095) * 8 == (add >> 10 & 4095))
                    return imports.GetValueOrDefault(Arm64.PageAddress(address, page, load));
            }
        }
        catch (InvalidDataException) { }
        return null;
    }

    static void String(Sandbox guest, GuestHeap heap, bool wide, bool counted)
    {
        ulong source = guest.Argument(0);
        if (source == 0) throw new InvalidOperationException("Null guest string pointer.");
        ulong length = counted ? (uint)guest.Argument(1) : 0;
        if (!counted)
            while (length <= 65536 && guest.Bytes(source + length, 1)[0] != 0) length++;
        if (length > 65536) throw new InvalidOperationException("Guest string length exceeds the budget.");
        byte[] data = guest.Bytes(source, (int)length * (wide ? 2 : 1));
        if (!wide) data = Encoding.Unicode.GetBytes(new UTF8Encoding(false, true).GetString(data));
        guest.Return(heap.NewString(data));
    }
}

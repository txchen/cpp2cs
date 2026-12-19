using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Cpp2Cs;

record MethodSpec(int Method, int ClassInst, int MethodInst);
record GenericFunction(int Spec, int Function, int Invoker, int Thunk);
record Registration(ulong MetadataAddress, ulong CodeCountAddress, ulong Types, int TypeCount, ulong Instances, int InstanceCount, MethodSpec[] Specs, ulong[] Entries, ulong[] SpecEntries, int[][] FieldOffsets, int ByRefBit, int GenericStride, int PointerOffset, ulong TypeSizes = 0);

static class Registrations
{
    const SectionCharacteristics Read = SectionCharacteristics.MemRead;
    static InvalidDataException Invalid(string table) => new($"Invalid {table} table.");
    static int Integer(IBinaryImage pe, ulong address) => BinaryPrimitives.ReadInt32LittleEndian(pe.Read(address, 4, Read));
    static int Array(IBinaryImage pe, ulong count, ulong pointer, int stride, string table)
    {
        if (count > int.MaxValue / (uint)stride)
            throw Invalid(table);
        if (count != 0 || pointer != 0)
        {
            try
            {
                pe.Read(pointer, Math.Max(1, (int)count * stride), Read);
            }
            catch (InvalidDataException) { throw Invalid(table); }
        }
        return (int)count;
    }
    public static Registration Find(IBinaryImage pe, Metadata metadata)
    {
        List<(ulong Hit, ulong[] Entries)> modules = [];
        List<Registration> registrations = [];
        SortedSet<string> reasons = new(StringComparer.Ordinal);
        var names = metadata.Images.Select(i => Encoding.UTF8.GetBytes(i.Name + "\0")).ToArray();
        foreach (ulong hit in pe.DataWords())
        {
            ulong count = pe.Word(hit);
            if (count == 0)
                continue;
            if (count == (uint)metadata.Images.Length)
            {
                try
                {
                    modules.Add((hit, ReadModules(pe, metadata, names, hit, count)));
                }
                catch (InvalidDataException error) { reasons.Add(error.Message); }
            }
            if (count == (uint)metadata.Types.Length)
            {
                try
                {
                    if (pe.Word(hit + 16) == count)
                        registrations.Add(ReadMetadata(pe, metadata, hit));
                }
                catch (InvalidDataException error) { reasons.Add(error.Message); }
            }
        }
        List<Registration> valid = [];
        foreach (var registration in registrations)
        {
            foreach (var code in modules)
            {
                ResolveFunctions(pe, metadata, registration, code, valid, reasons);
                if (valid.Count > 1)
                    throw new InvalidDataException("Ambiguous code or metadata registration.");
            }
        }
        if (valid.Count == 0)
            throw new InvalidDataException("Missing valid code or metadata registration. " + string.Join(" ", reasons));
        return valid[0];
    }

    static ulong[] ReadModules(IBinaryImage pe, Metadata m, byte[][] imageNames, ulong hit, ulong value)
    {
        var modulesPointer = pe.Word(hit + 8);
        Array(pe, value, modulesPointer, 8, "modules");
        Dictionary<int, (ulong Pointer, int Count)> arrays = [];
        for (int i = 0; i < (int)value; i++)
        {
            ulong module = pe.Word(modulesPointer + 8u * (uint)i), name = pe.Word(module);
            int image = -1;
            for (int j = 0; j < imageNames.Length; j++)
            {
                if (!arrays.ContainsKey(j) && Matches(pe, name, imageNames[j]))
                {
                    image = j;
                    break;
                }
            }
            if (image < 0)
                throw Invalid("module names");
            ulong pointer = pe.Word(module + 16);
            int count = Array(pe, pe.Word(module + 8), pointer, 8, "method pointers");
            for (int slot = 0; slot < count; slot++)
            {
                ulong target = pe.Word(pointer + 8UL * (uint)slot);
                if (target != 0)
                    pe.Read(target, 1, SectionCharacteristics.MemExecute);
            }
            arrays.Add(image, (pointer, count));
        }
        ulong[] entries = new ulong[m.Methods.Length];
        for (int n = 0; n < entries.Length; n++)
        {
            var method = m.Methods[n];
            var a = arrays[m.TypeImages[method.Owner]];
            uint slot = (method.Token & 0xffffff) - 1;
            if (slot >= a.Count)
                throw Invalid("method pointers");
            entries[n] = pe.Word(a.Pointer + 8UL * slot);
            if (entries[n] != 0)
                pe.Read(entries[n], 1, SectionCharacteristics.MemExecute);
        }
        return entries;
    }

    static Registration ReadMetadata(IBinaryImage pe, Metadata m, ulong hit)
    {
        bool v108 = m.Version == 108;
        ulong start = hit - (v108 ? 48u : 80u);
        int[] counts = new int[7];
        ulong[] pointers = new ulong[7];
        for (int i = 0; i < 7; i++)
        {
            ulong q = start + (uint)i * 16;
            pointers[i] = pe.Word(q + 8);
            counts[i] = Array(pe, pe.Word(q), pointers[i], !v108 && i is (2 or 4) ? 12 : 8, "metadata registration");
        }
        int typeCount = counts[v108 ? 2 : 3];
        ulong types = pointers[v108 ? 2 : 3], fields = pointers[v108 ? 3 : 5], sizes = pointers[v108 ? 4 : 6];
        if (m.Version >= 39 && m.TypeIndexSize > 0 && Metadata.IndexSize(typeCount) != m.TypeIndexSize)
            throw Invalid("runtime types");
        if (m.GenericInstIndexSize > 0 && Metadata.IndexSize(counts[1]) != m.GenericInstIndexSize)
            throw Invalid("generic instances");
        HashSet<int> usedTypes = [];
        void Type(int index, bool optional = false)
        {
            if (optional && index == -1)
                return;
            if ((uint)index >= typeCount)
                throw Invalid("runtime types");
            usedTypes.Add(index);
        }
        int[][] offsets = new int[m.Types.Length][];
        for (int i = 0; i < m.Types.Length; i++)
        {
            var t = m.Types[i];
            Type(t.Self);
            Type(t.Parent, true);
            Type(t.Declaring, true);
            Type(t.Element, true);
            ulong self = pe.Word(types + 8UL * (uint)t.Self);
            int kind = (Integer(pe, self + 8) >> 16) & 255;
            if (kind is 0x11 or 0x12 && Integer(pe, self) != i)
                throw Invalid("runtime types");
            ulong pointer = pe.Word(fields + 8u * (uint)i);
            Array(pe, (uint)t.Fields.Count, pointer, 4, "field offsets");
            offsets[i] = Enumerable.Range(0, t.Fields.Count).Select(j => Integer(pe, pointer + 4u * (uint)j)).ToArray();
            pe.Read(pe.Word(sizes + 8u * (uint)i), 16, Read);
        }
        foreach (var f in m.Fields.Concat(m.Parameters))
            Type(f.Type);
        foreach (var d in m.FieldDefaults.Concat(m.ParameterDefaults))
            Type(d.Type);
        foreach (var i in m.Interfaces.Concat(m.Constraints))
            Type(i);
        foreach (var offset in m.InterfaceOffsets)
            Type(offset.Type);
        foreach (var e in m.Events)
            Type(e.Type);
        foreach (var method in m.Methods)
            Type(method.Result);
        var specs = m.MethodSpecs;
        if (!v108)
        {
            specs = new MethodSpec[counts[4]];
            for (int i = 0; i < specs.Length; i++)
            {
                ulong p = pointers[4] + 12u * (uint)i;
                specs[i] = new(Integer(pe, p), Integer(pe, p + 4), Integer(pe, p + 8));
            }
        }
        foreach (var spec in specs)
            if ((uint)spec.Method >= m.Methods.Length || spec.ClassInst < -1 || spec.ClassInst >= counts[1] || spec.MethodInst < -1 || spec.MethodInst >= counts[1])
                throw Invalid("method specs");
        bool valueTypeFlag = false;
        for (int i = 0; i < typeCount; i++)
        {
            ulong descriptor = pe.Word(types + 8UL * (uint)i);
            valueTypeFlag |= (Integer(pe, descriptor + 8) & int.MinValue) != 0;
        }
        var candidate = new Registration(start, 0, types, typeCount, pointers[1], counts[1], specs, [], [], offsets, m.Version >= 29 || valueTypeFlag ? 29 : 30, 0, 0, sizes);
        var runtime = new RuntimeTypes(pe, m, candidate);
        foreach (int index in usedTypes)
            runtime.Type(index);
        for (int owner = 0; owner < m.Types.Length; owner++)
        {
            var range = m.Types[owner].Nested;
            for (int i = range.Start; i < range.Start + range.Count; i++)
            {
                int nested = m.Nested[i];
                if (runtime.Declaring(nested) != owner || m.TypeImages[nested] != m.TypeImages[owner])
                    throw Invalid("nested types");
            }
        }
        foreach (var spec in specs)
            runtime.Method(spec.Method, spec.ClassInst, spec.MethodInst);
        return candidate;
    }

    static void ResolveFunctions(IBinaryImage pe, Metadata metadata, Registration meta, (ulong Hit, ulong[] Entries) code, List<Registration> valid, SortedSet<string> reasons)
    {
        var basis = meta with
        {
            CodeCountAddress = code.Hit,
            Entries = code.Entries
        };
        if (metadata.Version == 108)
        {
            try { valid.Add(ResolveMetadataFunctions(pe, metadata, basis)); }
            catch (InvalidDataException e) { reasons.Add(e.Message); }
            return;
        }
        int count = (int)pe.Word(meta.MetadataAddress + 32);
        ulong rows = pe.Word(meta.MetadataAddress + 40);
        if (count == 0)
        {
            valid.Add(basis with
            {
                SpecEntries = new ulong[meta.Specs.Length]
            });
            return;
        }
        foreach (int stride in new[] { 12, 16 })
            try
            {
                Array(pe, (uint)count, rows, stride, "generic functions");
                HashSet<int> used = [];
                List<GenericFunction> functions = [];
                for (int i = 0; i < count; i++)
                {
                    ulong p = rows + (uint)(stride * i);
                    var f = new GenericFunction(Integer(pe, p), Integer(pe, p + 4), Integer(pe, p + 8), stride == 16 ? Integer(pe, p + 12) : -1);
                    if ((uint)f.Spec >= meta.Specs.Length || !used.Add(f.Spec) || f.Function < -1 || f.Invoker < -1 || f.Thunk < -1)
                        throw Invalid("generic functions");
                    functions.Add(f);
                }
                int highest = functions.Max(f => f.Function);
                if (highest < 0)
                {
                    valid.Add(basis with
                    {
                        GenericStride = stride,
                        SpecEntries = new ulong[meta.Specs.Length]
                    });
                    continue;
                }
                uint[] offsets = stride == 12 && metadata.Version == 27 ? [80, 88, 104] : [88, 104];
                foreach (uint offset in offsets)
                    try
                    {
                        ulong n = pe.Word(code.Hit - offset), pointer = pe.Word(code.Hit - offset + 8);
                        if (n > 2_000_000 || (ulong)highest >= n)
                            throw Invalid("generic method pointers");
                        Array(pe, n, pointer, 8, "generic method pointers");
                        ulong[] entries = new ulong[meta.Specs.Length];
                        foreach (var f in functions.Where(f => f.Function >= 0))
                        {
                            entries[f.Spec] = Target(pe, pointer, f.Function);
                        }
                        valid.Add(basis with
                        {
                            GenericStride = stride,
                            PointerOffset = -(int)offset,
                            SpecEntries = entries
                        });
                    }
                    catch (InvalidDataException e) { reasons.Add(e.Message); }
            }
            catch (InvalidDataException e) { reasons.Add(e.Message); }
    }

    static ulong Target(IBinaryImage pe, ulong pointer, int index)
    {
        ulong target = pe.Word(pointer + 8UL * (uint)index);
        if (target != 0) pe.Read(target, 1, SectionCharacteristics.MemExecute);
        return target;
    }

    static Registration ResolveMetadataFunctions(IBinaryImage pe, Metadata metadata, Registration basis)
    {
        ulong hit = basis.CodeCountAddress;
        ulong methods = pe.Word(hit - 96), thunks = pe.Word(hit - 88), invokers = pe.Word(hit - 72);
        ulong methodCount = pe.Word(hit - 104), invokerCount = pe.Word(hit - 80);
        if (methodCount > 2_000_000 || invokerCount > 2_000_000) throw Invalid("generic method pointers");
        int pointerCount = Array(pe, methodCount, methods, 8, "generic method pointers");
        int invokerPointerCount = Array(pe, invokerCount, invokers, 8, "invoker pointers");
        var functions = metadata.ReadGenericFunctions(Metadata.IndexSize(pointerCount), Metadata.IndexSize(invokerPointerCount));
        int maxThunk = -1;
        foreach (var f in functions) maxThunk = Math.Max(maxThunk, f.Thunk);
        if (maxThunk >= 0) Array(pe, (uint)maxThunk + 1, thunks, 8, "adjustor thunks");
        ulong[] entries = new ulong[basis.Specs.Length];
        HashSet<int> used = [];
        foreach (var f in functions)
        {
            if ((uint)f.Spec >= entries.Length || !used.Add(f.Spec) || f.Function < -1 || f.Function >= pointerCount ||
                f.Invoker < -1 || f.Invoker >= invokerPointerCount)
                throw Invalid("generic functions");
            if (f.Function >= 0) entries[f.Spec] = Target(pe, methods, f.Function);
            if (f.Invoker >= 0) Target(pe, invokers, f.Invoker);
            if (f.Thunk >= 0) Target(pe, thunks, f.Thunk);
        }
        return basis with
        {
            GenericStride = metadata.GenericStride,
            PointerOffset = functions.Length == 0 ? 0 : -104,
            SpecEntries = entries
        };
    }

    static bool Matches(IBinaryImage pe, ulong address, byte[] name)
    {
        try
        {
            return pe.Read(address, name.Length, Read).SequenceEqual(name);
        }
        catch (InvalidDataException) { return false; }
    }
}

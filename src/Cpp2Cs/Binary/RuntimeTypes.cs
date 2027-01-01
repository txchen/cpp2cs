using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

record Usage(int Kind, int Index, string Value);
record StorageType(byte Code, int Definition = -1, StorageType[]? Arguments = null, int Rank = 0, int[]? Sizes = null, int[]? LowerBounds = null);
record MethodSignature(string Name, string[] Parameters, string Result, string[] Arguments)
{
    public override string ToString() => $"{Name}({string.Join(",", Parameters)})->{Result}";
}

sealed class RuntimeTypes(IBinaryImage pe, Metadata metadata, Registration registration)
{
    readonly Lazy<ulong[]> nativeEntries = new(() => registration.Entries.Concat(registration.SpecEntries).Where(e => e != 0).Distinct().Order().ToArray());
    readonly Lazy<ulong?> storeLastError = new(() => RuntimeExports.Entry(pe, "il2cpp_codegen_marshal_store_last_error"));
    static bool KernelModule(string module) => module.Equals("kernel32.dll", StringComparison.OrdinalIgnoreCase) ||
        module.Equals("kernelbase.dll", StringComparison.OrdinalIgnoreCase);

    readonly Lazy<HashSet<ulong>> lastErrorImports = new(() => pe.ImportSlots("GetLastError", module =>
        KernelModule(module) || module.StartsWith("api-ms-win-core-errorhandling-", StringComparison.OrdinalIgnoreCase)));
    readonly Lazy<HashSet<ulong>> tlsImports = new(() => pe.ImportSlots("TlsGetValue", module =>
        KernelModule(module) || module.StartsWith("api-ms-win-core-processthreads-", StringComparison.OrdinalIgnoreCase)));
    readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, bool?> lastErrorHelpers = [];
    readonly System.Collections.Concurrent.ConcurrentDictionary<int, PInvokeInfo?> imports = [];

    Dictionary<(string Image, string Type), int>? typeIndexByKey;
    Dictionary<(string Image, string Type), int> TypeIndexByKey() => typeIndexByKey ??=
        Enumerable.Range(0, metadata.Types.Length)
            .GroupBy(t => (metadata.Images[metadata.TypeImages[t]].Name, Name(t)))
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single());

    public bool SameVirtualSlot(string expectedCall, string candidateCall)
    {
        string exp = CalleeEquivalence.NormalizeBcl(expectedCall);
        string cand = CalleeEquivalence.NormalizeBcl(candidateCall);
        if (!SplitCall(exp, out string expImg, out string expType, out string expSig) ||
            !SplitCall(cand, out string candImg, out string candType, out string candSig) ||
            expSig != candSig)
            return false;
        if (expImg == candImg && expType == candType) return true;
        return IsDevirtualizedCall(exp, cand) || IsDevirtualizedCall(cand, exp);
    }

    public bool IsDevirtualizedCall(string derivedCall, string baseCall)
    {
        string derived = CalleeEquivalence.NormalizeBcl(derivedCall);
        string ancestor = CalleeEquivalence.NormalizeBcl(baseCall);
        if (!SplitCall(derived, out string derImg, out string derType, out string derSig) ||
            !SplitCall(ancestor, out string baseImg, out string baseType, out string baseSig) ||
            derSig != baseSig)
            return false;
        if (derImg == baseImg && derType == baseType) return false;
        if (!TryResolveType(derImg, derType, out int derIdx, out string[] derArgs) ||
            !TryResolveType(baseImg, baseType, out int baseIdx, out string[] baseArgs))
            return false;
        if (derIdx == baseIdx) return false;
        if (!SplitMethodGenericArgs(derSig, out string[] methodArgs))
            return false;

        bool isInterface = (metadata.Types[baseIdx].Flags & 0x20) != 0;
        if (isInterface)
            return MatchesInterfaceImplementation(derIdx, derArgs, derSig, baseIdx, baseType, baseArgs, baseSig, methodArgs);

        if (!InheritsClosedType(derIdx, derArgs, baseIdx, baseType))
            return false;
        var der = ResolveVirtualMethod(derIdx, derArgs, derSig, methodArgs, stopAtIdx: baseIdx);
        var anc = ResolveVirtualMethod(baseIdx, baseArgs, baseSig, methodArgs);
        return der is { BlockedNewSlot: false } d && anc is { } b && d.Slot == b.Slot;
    }

    bool TryResolveType(string image, string closedType, out int typeIdx, out string[] typeArgs)
    {
        var map = TypeIndexByKey();
        string openType = CalleeEquivalence.StripTopLevelGenericArgs(closedType, out typeArgs);
        if (map.TryGetValue((image, openType), out typeIdx)) return true;
        if (image.StartsWith("System.", StringComparison.Ordinal) && map.TryGetValue(("mscorlib.dll", openType), out typeIdx))
            return true;
        typeIdx = -1;
        return false;
    }

    static bool SplitMethodGenericArgs(string sig, out string[] methodArgs)
    {
        methodArgs = [];
        int paren = sig.IndexOf('(');
        if (paren <= 2) return false;
        var head = sig.AsSpan(2, paren - 2);
        int lt = head.IndexOf('<');
        if (lt < 0) return true;
        if (head[^1] != '>') return false;
        methodArgs = CalleeEquivalence.SplitTopLevelParams(head[(lt + 1)..^1]);
        return true;
    }

    Dictionary<int, string> BindTypeArgs(int typeIdx, string[] actuals)
    {
        Dictionary<int, string> map = [];
        int container = metadata.Types[typeIdx].Container;
        if (container < 0 || actuals.Length == 0) return map;
        var formals = metadata.Containers[container].Parameters;
        if (formals.Count != actuals.Length) return map;
        for (int i = 0; i < formals.Count; i++)
            map[formals.Start + i] = actuals[i];
        return map;
    }

    bool MatchesClosedDescriptor(int typeDescIndex, int targetIdx, string targetClosedType, Dictionary<int, string> currentArgs)
    {
        ulong desc = Descriptor(typeDescIndex);
        if (Definition(desc) != targetIdx) return false;
        if (!targetClosedType.Contains('<')) return true;
        return Decode(desc, [], currentArgs) == targetClosedType;
    }

    bool InheritsClosedType(int derivedIdx, string[] derivedArgs, int ancestorIdx, string ancestorClosedType)
    {
        int current = derivedIdx;
        var currentArgs = BindTypeArgs(derivedIdx, derivedArgs);
        for (int depth = 0; depth < 32; depth++)
        {
            int parent = metadata.Types[current].Parent;
            if (parent < 0) return false;
            ulong desc = Descriptor(parent);
            int next = Definition(desc);
            if (next == ancestorIdx && MatchesClosedDescriptor(parent, ancestorIdx, ancestorClosedType, currentArgs))
                return true;
            if (next == current) return false;
            string parentClosed = Decode(desc, [], currentArgs);
            CalleeEquivalence.StripTopLevelGenericArgs(parentClosed, out string[] nextArgs);
            current = next;
            currentArgs = BindTypeArgs(current, nextArgs);
        }
        return false;
    }

    bool MatchesInterfaceImplementation(int derIdx, string[] derArgs, string derSig, int ifaceIdx, string ifaceClosedType, string[] ifaceArgs, string ifaceSig, string[] methodArgs)
    {
        int? ifaceSlot = InterfaceMethodSlot(ifaceIdx, ifaceArgs, ifaceSig, methodArgs);
        if (ifaceSlot is not int slot) return false;

        int current = derIdx;
        var currentArgs = BindTypeArgs(derIdx, derArgs);
        bool implemented = false;
        int? vtableOffset = null;
        for (int depth = 0; depth < 32; depth++)
        {
            var row = metadata.Types[current];
            for (int i = row.InterfaceOffsets.Start; i < row.InterfaceOffsets.Start + row.InterfaceOffsets.Count; i++)
            {
                var entry = metadata.InterfaceOffsets[i];
                if (MatchesClosedDescriptor(entry.Type, ifaceIdx, ifaceClosedType, currentArgs))
                {
                    implemented = true;
                    if (current == derIdx) vtableOffset = entry.Offset;
                    break;
                }
            }
            if (!implemented)
            {
                for (int i = row.Interfaces.Start; i < row.Interfaces.Start + row.Interfaces.Count; i++)
                {
                    if (MatchesClosedDescriptor(metadata.Interfaces[i], ifaceIdx, ifaceClosedType, currentArgs))
                    {
                        implemented = true;
                        break;
                    }
                }
            }
            if (implemented) break;
            int parent = row.Parent;
            if (parent < 0) break;
            ulong desc = Descriptor(parent);
            int next = Definition(desc);
            if (next == current) break;
            string parentClosed = Decode(desc, [], currentArgs);
            CalleeEquivalence.StripTopLevelGenericArgs(parentClosed, out string[] nextArgs);
            current = next;
            currentArgs = BindTypeArgs(current, nextArgs);
        }
        if (!implemented) return false;

        if (ResolveVirtualMethod(derIdx, derArgs, derSig, methodArgs) is not { } resolved)
            return false;

        var derRow = metadata.Types[derIdx];
        if (vtableOffset is int offset && offset >= 0 && offset + slot < derRow.Vtable.Count)
        {
            uint raw = metadata.Vtable[derRow.Vtable.Start + offset + slot];
            int kind = metadata.CanonicalUsageKind((int)(raw >> 29));
            int index = (int)((raw & 0x1ffffffe) >> 1);
            if (kind == 3)
                return index == resolved.Method;
            if (kind == 6 && (uint)index < (uint)registration.Specs.Length)
            {
                var spec = registration.Specs[index];
                if (spec.Method != resolved.Method) return false;
                string full = Method(spec.Method, spec.ClassInst, spec.MethodInst);
                int sep = full.IndexOf("::", StringComparison.Ordinal);
                return sep >= 0 && full[sep..] == derSig;
            }
            return false;
        }
        return vtableOffset is not int off || resolved.Slot == off + slot;
    }

    int? InterfaceMethodSlot(int ifaceIdx, string[] ifaceArgs, string ifaceSig, string[] methodArgs)
    {
        var members = metadata.Types[ifaceIdx].Methods;
        var typeMap = BindTypeArgs(ifaceIdx, ifaceArgs);
        int? found = null;
        for (int m = members.Start; m < members.Start + members.Count; m++)
        {
            var mr = metadata.Methods[m];
            if ((mr.Flags & 0x50) != 0x40 || mr.Slot == ushort.MaxValue) continue;
            if (!MethodRowMatchesSignature(m, typeMap, methodArgs, ifaceSig)) continue;
            if (found.HasValue && found.Value != mr.Slot) return null;
            found = mr.Slot;
        }
        return found;
    }

    HashSet<int>? parentTypes;

    HashSet<int> ParentTypes()
    {
        HashSet<int> parents = [];
        foreach (var type in metadata.Types)
        {
            if (type.Parent < 0) continue;
            ulong descriptor = Descriptor(type.Parent);
            byte code = (byte)(Integer(descriptor + 8) >> 16);
            if (code is 0x11 or 0x12 or 0x15) parents.Add(Definition(descriptor));
        }
        return parents;
    }

    internal int? ConcreteVirtualMethod(int owner, int slot)
    {
        var type = metadata.Types[owner];
        if (metadata.Version is < 27 or > 31 || slot == ushort.MaxValue || (type.Flags & 0xa0) != 0 ||
            (type.Flags & 0x100) == 0 && (parentTypes ??= ParentTypes()).Contains(owner)) return null;
        int? target = null;
        for (int i = type.Methods.Start; i < type.Methods.Start + type.Methods.Count; i++)
        {
            var row = metadata.Methods[i];
            if (row.Slot != slot || (row.Flags & 0x50) != 0x40) continue;
            if (target != null || row.Owner != owner || (row.Flags & 0x400) != 0 || row.Container >= 0) return null;
            target = i;
        }
        if (target == null) return null;
        if (type.Vtable.Count == 0) return type.Interfaces.Count == 0 ? target : null;
        if (slot >= type.Vtable.Count) return null;
        uint raw = metadata.Vtable[type.Vtable.Start + slot];
        return metadata.CanonicalUsageKind((int)(raw >> 29)) == 3 && (raw & 0x1ffffffe) >> 1 == target ? target : null;
    }

    (int Method, int Slot, bool BlockedNewSlot)? ResolveVirtualMethod(int typeIdx, string[] typeArgs, string sig, string[] methodArgs, int stopAtIdx = -1)
    {
        int current = typeIdx;
        var currentArgs = BindTypeArgs(typeIdx, typeArgs);
        bool blockedNewSlot = false;
        for (int depth = 0; depth < 32; depth++)
        {
            var members = metadata.Types[current].Methods;
            (int Method, int Slot, bool BlockedNewSlot)? found = null;
            for (int m = members.Start; m < members.Start + members.Count; m++)
            {
                if (!MethodRowMatchesSignature(m, currentArgs, methodArgs, sig)) continue;
                var mr = metadata.Methods[m];
                if ((mr.Flags & 0x50) != 0x40 || mr.Slot == ushort.MaxValue) return null;
                blockedNewSlot |= current != stopAtIdx && (mr.Flags & 0x100) != 0;
                if (found.HasValue && found.Value.Slot != mr.Slot) return null;
                found = (m, mr.Slot, blockedNewSlot);
            }
            if (found.HasValue) return found;
            if (current == stopAtIdx) break;
            int parent = metadata.Types[current].Parent;
            if (parent < 0) break;
            ulong desc = Descriptor(parent);
            int next = Definition(desc);
            if (next == current) break;
            string parentClosed = Decode(desc, [], currentArgs);
            CalleeEquivalence.StripTopLevelGenericArgs(parentClosed, out string[] nextArgs);
            current = next;
            currentArgs = BindTypeArgs(current, nextArgs);
        }
        return null;
    }

    bool MethodRowMatchesSignature(int methodIndex, Dictionary<int, string> typeMap, string[] methodArgs, string expectedSig)
    {
        var m = metadata.Methods[methodIndex];
        Dictionary<int, string> args = new(typeMap);
        string methodGen = "";
        if (m.Container >= 0)
        {
            var formals = metadata.Containers[m.Container].Parameters;
            if (formals.Count != methodArgs.Length) return false;
            for (int i = 0; i < formals.Count; i++)
                args[formals.Start + i] = methodArgs[i];
            methodGen = Format(methodArgs);
        }
        else if (methodArgs.Length != 0) return false;
        string Bound(int i) => Decode(Descriptor(i), [], args);
        var parameters = Enumerable.Range(Math.Max(0, m.Parameters.Start), m.Parameters.Count)
            .Select(i => Bound(metadata.Parameters[i].Type));
        string actual = $"::{m.Name}{methodGen}({string.Join(",", parameters)})->{Bound(m.Result)}";
        return actual == expectedSig;
    }

    static bool SplitCall(string call, out string image, out string type, out string sig)
    {
        int bang = call.IndexOf('!');
        int sep = call.IndexOf("::", StringComparison.Ordinal);
        if (bang < 0 || sep <= bang) { image = type = sig = ""; return false; }
        image = call[..bang];
        type = call[(bang + 1)..sep];
        sig = call[sep..];
        return true;
    }

    public bool IsExceptionOrObjectType(string typeName)
    {
        if (typeName is "System.Object" or "System.Exception") return true;
        int exceptionIdx = -1;
        for (int t = 0; t < metadata.Types.Length; t++)
        {
            var row = metadata.Types[t];
            if (row.Namespace == "System" && row.Name == "Exception" && row.Declaring < 0)
            {
                exceptionIdx = t;
                break;
            }
        }
        if (exceptionIdx < 0) return false;
        for (int t = 0; t < metadata.Types.Length; t++)
            if (Name(t) == typeName && InheritsType(t, exceptionIdx))
                return true;
        return false;
    }

    public (int ObjectArgs, int RefArgs, int TotalArgs) InstantiationRank(int classInst, int methodInst)
    {
        int obj = 0, refs = 0, total = 0;
        void Inspect(int inst)
        {
            if (inst < 0 || (uint)inst >= registration.InstanceCount) return;
            ulong p = pe.Word(registration.Instances + 8UL * (uint)inst);
            int count = Integer(p);
            if (count <= 0 || count > 65535) return;
            ulong array = pe.Word(p + 8);
            for (int i = 0; i < count; i++)
            {
                total++;
                ulong desc = pe.Word(array + 8u * (uint)i);
                uint bits = (uint)Integer(desc + 8);
                if ((bits & (1u << registration.ByRefBit)) != 0) continue;
                uint kind = (bits >> 16) & 255;
                if (kind == 0x1c)
                {
                    obj++;
                    refs++;
                }
                else if (kind is 0x0e or 0x12 or 0x14 or 0x1d || kind == 0x15 && (metadata.Types[Definition(desc)].Bits & 1) == 0)
                {
                    refs++;
                }
            }
        }
        Inspect(classInst);
        Inspect(methodInst);
        return (obj, refs, total);
    }

    bool InheritsType(int derived, int ancestor)
    {
        if (derived == ancestor) return true;
        int current = derived;
        for (int depth = 0; depth < 32; depth++)
        {
            int parent = metadata.Types[current].Parent;
            if (parent < 0) return false;
            ulong desc = Descriptor(parent);
            byte code = (byte)((Integer(desc + 8) >> 16) & 255);
            if (code == 0x15) return false;
            int next = Definition(desc);
            if (next == ancestor) return true;
            if (next == current) return false;
            current = next;
        }
        return false;
    }

    public PInvokeInfo? PInvoke(int index, PhysicalMethod? physical = null)
    {
        if (pe.Format is BinaryFormat.Elf64Arm or BinaryFormat.MachOArm ||
            ((System.Reflection.MethodAttributes)metadata.Methods[index].Flags & System.Reflection.MethodAttributes.PinvokeImpl) == 0 ||
            (uint)index >= registration.Entries.Length || registration.Entries[index] == 0) return null;
        return imports.GetOrAdd(index, m => PInvokeMetadata.For(pe,
            (physical ?? PhysicalMethods.Trace(pe, registration.Entries[m], nativeEntries.Value)).Instructions,
            address => lastErrorHelpers.GetOrAdd(address, target => target == storeLastError.Value ? true :
                pe.Format == BinaryFormat.Pe64Win64 ? PInvokeMetadata.StoresWin64LastError(pe, nativeEntries.Value, target, lastErrorImports.Value, tlsImports.Value) : null)));
    }

    static InvalidDataException Invalid(string table) => new($"Invalid {table} index or type cycle.");

    public int Declaring(int index) => metadata.Types[index].Declaring < 0 ? -1 : Definition(Descriptor(metadata.Types[index].Declaring));

    public string Name(int type)
    {
        HashSet<int> path = [];
        string Visit(int i)
        {
            if ((uint)i >= metadata.Types.Length || path.Count >= 128 || !path.Add(i))
                throw Invalid("types");
            var t = metadata.Types[i];
            if (t.Declaring >= 0)
                return Visit(Declaring(i)) + "+" + t.Name;
            return t.Namespace.Length == 0 ? t.Name : t.Namespace + "." + t.Name;
        }
        return Visit(type);
    }

    int Definition(ulong descriptor)
    {
        HashSet<ulong> path = [];
        while (path.Count < 128 && path.Add(descriptor))
        {
            switch ((Integer(descriptor + 8) >> 16) & 255)
            {
                case >= 1 and <= 0x0e:
                case 0x11 or 0x12 or 0x16 or 0x18 or 0x19 or 0x1c:
                    int index = Integer(descriptor);
                    if ((uint)index >= metadata.Types.Length) throw Invalid("declaring types");
                    return index;
                case 0x15:
                    descriptor = pe.Word(pe.Word(descriptor));
                    break;
                default:
                    throw Invalid("declaring types");
            }
        }
        throw Invalid("declaring types");
    }

    int Integer(ulong p) => BinaryPrimitives.ReadInt32LittleEndian(pe.Read(p, 4, SectionCharacteristics.MemRead));
    ulong Descriptor(int i) => (uint)i < registration.TypeCount ? pe.Word(registration.Types + 8UL * (uint)i) : throw Invalid("runtime types");
    public string Type(int i) => Decode(Descriptor(i), [], []);

    public StorageType DeclarationSignature(int type) => ReadSignature(Descriptor(type), true) ?? throw Invalid("declaration signatures");
    public StorageType? StorageSignature(int type) => ReadSignature(Descriptor(type), false);

    public StorageType ConstructedType(int definition, int classInst)
    {
        int container = metadata.Types[definition].Container;
        if (container < 0 || (uint)classInst >= registration.InstanceCount) throw Invalid("generic instances");
        ulong instance = pe.Word(registration.Instances + 8UL * (uint)classInst);
        int count = Integer(instance);
        if (count < 1 || count != metadata.Containers[container].Parameters.Count) throw Invalid("generic instances");
        ulong array = pe.Word(instance + 8);
        var args = new StorageType[count];
        for (int i = 0; i < count; i++)
            args[i] = ReadSignature(pe.Word(array + 8u * (uint)i), true) ?? throw Invalid("generic arguments");
        return new(0x15, definition, args);
    }

    StorageType? ReadSignature(ulong root, bool declaration)
    {
        int visited = 0;
        StorageType? Read(ulong descriptor, int depth)
        {
            if (depth > 32 || ++visited > 256) return null;
            uint flags = (uint)Integer(descriptor + 8);
            bool byRef = (flags & 1u << registration.ByRefBit) != 0;
            if (byRef && !declaration) return null;
            StorageType? result = Element(descriptor, (byte)(flags >> 16), depth);
            return byRef && result != null ? new(0x10, Arguments: [result]) : result;
        }
        StorageType? Element(ulong descriptor, byte code, int depth)
        {
            if (code is >= 1 and <= 14 or 28 || declaration && code is 0x16 or 0x18 or 0x19)
            {
                if (!declaration) return new(code);
                int i = Integer(descriptor);
                return new(code, (uint)i < metadata.Types.Length && metadata.Types[i].Namespace == "System" && Name(i) == Decode(descriptor, [], []).TrimEnd('&') ? i : -1);
            }
            if (declaration && code is 0xf or 0x10 && Read(pe.Word(descriptor), depth + 1) is { } target) return new(code, Arguments: [target]);
            if (declaration && code is 0x13 or 0x1e)
            {
                int i = Integer(descriptor);
                if ((uint)i >= metadata.GenericParameters.Length) return null;
                var p = metadata.GenericParameters[i];
                return metadata.Containers[p.Container].IsMethod == (code == 0x1e) ? new(code, p.Position) : null;
            }
            if (code is 0x11 or 0x12) return new(code, Definition(descriptor));
            if (code == 0x1d && Read(pe.Word(descriptor), depth + 1) is { } element) return new(code, Arguments: [element]);
            if (code == 0x14)
            {
                ulong shape = pe.Word(descriptor);
                var counts = pe.Read(shape + 8, 3, SectionCharacteristics.MemRead);
                int rank = counts[0], sizes = counts[1], bounds = counts[2];
                if (rank is < 1 or > 32 || sizes > rank || bounds > rank || Read(pe.Word(shape), depth + 1) is not { } item) return null;
                int[] Values(int offset, int count)
                {
                    ulong data = pe.Word(shape + (uint)offset);
                    return Enumerable.Range(0, count).Select(i => Integer(data + 4u * (uint)i)).ToArray();
                }
                var lengths = Values(16, sizes);
                return lengths.Any(n => n < 0) ? null : new(code, Arguments: [item], Rank: rank, Sizes: lengths, LowerBounds: Values(24, bounds));
            }
            if (code != 0x15) return null;
            ulong generic = pe.Word(descriptor), instance = pe.Word(generic + 8);
            if (Read(pe.Word(generic), depth + 1) is not { Code: 0x11 or 0x12 } definition) return null;
            int count = Integer(instance);
            int container = metadata.Types[definition.Definition].Container;
            if (count is < 1 or > 32 || container < 0 || metadata.Containers[container].Parameters.Count != count) return null;
            var args = new StorageType[count];
            ulong array = pe.Word(instance + 8);
            for (int i = 0; i < count; i++)
            {
                if (Read(pe.Word(array + 8u * (uint)i), depth + 1) is not { } argument) return null;
                args[i] = argument;
            }
            return new(code, definition.Definition, args);
        }
        return Read(root, 0);
    }

    public bool IsReference(int type)
    {
        ulong descriptor = Descriptor(type);
        uint bits = (uint)Integer(descriptor + 8);
        if ((bits & (1u << registration.ByRefBit)) != 0) return false;
        uint kind = bits >> 16 & 255;
        return kind is 0x0e or 0x12 or 0x14 or 0x1c or 0x1d || kind == 0x15 && (metadata.Types[Definition(descriptor)].Bits & 1) == 0;
    }

    public bool? NeedsBuffer(int type)
    {
        var descriptor = Descriptor(type);
        uint bits = (uint)Integer(descriptor + 8);
        if ((bits & (1u << registration.ByRefBit)) != 0) return false;
        uint kind = bits >> 16 & 255;
        if (kind is 0x13 or 0x1e or 0x16) return null;
        if (kind is not (0x11 or 0x15)) return false;
        int definition = Definition(descriptor);
        if ((uint)definition >= metadata.Types.Length) throw Invalid("type definitions");
        if ((metadata.Types[definition].Bits & 1) == 0) return false;
        if (kind == 0x15) return null;
        return ValueSize(definition) is int size ? Abi.For(pe.Format).UsesHiddenBuffer(size) : null;
    }

    public int? ValueSize(int definition) => (metadata.Types[definition].Bits & 1) == 0 ? null : DeclarationSize(definition);

    public int? DeclarationSize(int definition) => InstanceSize(definition) is int boxed && boxed > 16 ? boxed - 16 : null;

    public int? InstanceSize(int definition)
    {
        ulong sizes = registration.TypeSizes;
        ulong row = pe.Word(sizes + 8u * (uint)definition);
        if (row == 0) return null;
        return Integer(row);
    }

    public (int Owner, int Instance)? InterfaceType(int type)
    {
        ulong descriptor = Descriptor(type);
        int kind = (Integer(descriptor + 8) >> 16) & 255;
        if (kind is not (0x12 or 0x15)) return null;
        int owner = Definition(descriptor);
        if ((uint)owner >= metadata.Types.Length || (metadata.Types[owner].Flags & 32) == 0) return null;
        if (kind == 0x12) return (owner,-1);
        ulong inst = pe.Word(pe.Word(descriptor) + 8);
        for (int n = 0; n < registration.InstanceCount; n++)
            if (pe.Word(registration.Instances + 8UL * (uint)n) == inst) return (owner,n);
        return null;
    }

    public ushort Attributes(int type) => (ushort)Integer(Descriptor(type) + 8);
    public int FieldOffset(int owner, int member)
    {
        int offset = registration.FieldOffsets[owner][member];
        var type = metadata.Types[owner];
        return (type.Bits & 1) != 0 && !IsStaticField(metadata.Fields[type.Fields.Start + member].Type) ? checked(offset - 16) : offset;
    }

    public (int Owner, MemberRow Field)? ReferenceFieldAt(int owner, ulong offset, bool isStatic) =>
        FieldInHierarchy(owner, offset, isStatic) is { } match && IsReference(match.Field.Type) ? match : null;

    public (int Owner, MemberRow Field)? FieldInHierarchy(int owner, ulong offset, bool isStatic)
    {
        for (int depth = 0; depth < 32 && metadata.Types[owner].Container < 0; depth++)
        {
            if (FieldAt(owner, offset, isStatic) is { } field)
                return (owner, field);
            int parent = metadata.Types[owner].Parent;
            if (isStatic || parent < 0 || (metadata.Types[owner].Bits & 1) != 0) break;
            var descriptor = Descriptor(parent);
            if (((Integer(descriptor + 8) >> 16) & 255) != 0x12) break;
            owner = Definition(descriptor);
        }
        return null;
    }

    public MemberRow? FieldAt(int owner, ulong offset, bool isStatic)
    {
        var type = metadata.Types[owner];
        if (offset > int.MaxValue || offset == 0 && (type.Container >= 0 || !isStatic && (type.Bits & 1) == 0)) return null;
        MemberRow? match = null;
        for (int i = 0; i < type.Fields.Count; i++)
        {
            if (FieldOffset(owner, i) != (int)offset) continue;
            var field = metadata.Fields[type.Fields.Start + i];
            if (IsStaticField(field.Type) != isStatic) continue;
            if (isStatic && (Attributes(field.Type) & 0x40) != 0) continue;
            if (match != null) return null;
            match = field;
        }
        return match;
    }

    public (MemberRow Field, int RelativeOffset)[] FieldsInRange(int owner, ulong offset, int width, bool isStatic)
    {
        if (width <= 1 || offset > int.MaxValue || offset + (ulong)width > int.MaxValue) return [];
        var type = metadata.Types[owner];
        if ((type.Flags & 0x18) == 0x10 || type.Container >= 0) return [];
        if (offset == 0 && !isStatic && (type.Bits & 1) == 0) return [];
        int start = (int)offset;
        int end = (int)(offset + (ulong)width);
        List<(MemberRow Field, int RelativeOffset)> matches = [];
        HashSet<int> seenOffsets = [];
        for (int i = 0; i < type.Fields.Count; i++)
        {
            var field = metadata.Fields[type.Fields.Start + i];
            if (IsStaticField(field.Type) != isStatic) continue;
            if (isStatic && (Attributes(field.Type) & 0x40) != 0) continue;
            int fieldOff = FieldOffset(owner, i);
            if (fieldOff < start || fieldOff >= end) continue;
            if (!seenOffsets.Add(fieldOff)) return [];
            matches.Add((field, fieldOff - start));
        }
        matches.Sort((a, b) => a.RelativeOffset.CompareTo(b.RelativeOffset));
        return [.. matches];
    }

    public (string? FieldName, string Axis)? VectorComponentAt(int owner, ulong offset, bool isStatic)
    {
        if (offset > int.MaxValue) return null;
        int off = (int)offset;
        string ownerName = Name(owner);
        if (!isStatic && ownerName is "UnityEngine.Vector2" or "UnityEngine.Vector3")
        {
            return off switch
            {
                0 => (null, "x"),
                4 => (null, "y"),
                8 when ownerName == "UnityEngine.Vector3" => (null, "z"),
                _ => null
            };
        }
        var type = metadata.Types[owner];
        if (off == 0 && (type.Container >= 0 || !isStatic && (type.Bits & 1) == 0)) return null;
        (string? FieldName, string Axis)? match = null;
        for (int i = 0; i < type.Fields.Count; i++)
        {
            var field = metadata.Fields[type.Fields.Start + i];
            if (IsStaticField(field.Type) != isStatic) continue;
            string fieldType = Type(field.Type);
            if (fieldType is not ("UnityEngine.Vector2" or "UnityEngine.Vector3")) continue;
            int fieldOff = FieldOffset(owner, i);
            int delta = off - fieldOff;
            string? axis = delta switch
            {
                0 => "x",
                4 => "y",
                8 when fieldType == "UnityEngine.Vector3" => "z",
                _ => null
            };
            if (axis == null) continue;
            if (match != null) return null;
            match = (field.Name, axis);
        }
        return match;
    }

    public static int FloatStructSize(string type) => type switch
    {
        "UnityEngine.Vector2" => 8,
        "UnityEngine.Vector3" => 12,
        "UnityEngine.Vector4" or "UnityEngine.Quaternion" or "UnityEngine.Color" => 16,
        _ => 0
    };

    public bool IsFloatStructComponentAt(int owner, ulong offset, bool isStatic)
    {
        if (offset > int.MaxValue || (offset & 3) != 0) return false;
        int off = (int)offset;
        if (!isStatic && FloatStructSize(Name(owner)) is int ownerSize && ownerSize > 0)
            return off < ownerSize;
        var type = metadata.Types[owner];
        if ((type.Flags & 0x18) == 0x10) return false;
        if (off == 0 && (type.Container >= 0 || !isStatic && (type.Bits & 1) == 0)) return false;
        bool matched = false;
        for (int i = 0; i < type.Fields.Count; i++)
        {
            var field = metadata.Fields[type.Fields.Start + i];
            if (IsStaticField(field.Type) != isStatic) continue;
            int fieldSize = FloatStructSize(Type(field.Type));
            if (fieldSize == 0) continue;
            int delta = off - FieldOffset(owner, i);
            if (delta < 0 || delta >= fieldSize || (delta & 3) != 0) continue;
            if (matched) return false;
            matched = true;
        }
        return matched;
    }

    public bool IsStaticField(int type) => (Integer(Descriptor(type) + 8) & 16) != 0;

    public string StorageType(int type)
    {
        ulong descriptor = Descriptor(type);
        if (((Integer(descriptor + 8) >> 16) & 255) == 0x11)
        {
            int index = Integer(descriptor);
            if ((uint)index >= metadata.Types.Length) throw Invalid("types");
            var definition = metadata.Types[index];
            if ((definition.Bits & 2) != 0) return Type(definition.Element);
        }
        return Type(type);
    }

    public object? Default(DefaultRow row)
    {
        ulong descriptor = Descriptor(row.Type);
        int code = (Integer(descriptor + 8) >> 16) & 255;
        if (code == 0x11)
        {
            int index = Integer(descriptor);
            if ((uint)index >= metadata.Types.Length)
                throw Invalid("types");
            if ((metadata.Types[index].Bits & 2) != 0)
                code = (Integer(Descriptor(metadata.Types[index].Element) + 8) >> 16) & 255;
        }
        return DefaultValues.Read(metadata, row, code);
    }

    string Decode(ulong p, HashSet<ulong> path, Dictionary<int, string> arguments, bool open = false)
    {
        if (path.Count >= 128 || !path.Add(p))
            throw Invalid("runtime types");
        try
        {
            uint bits = (uint)Integer(p + 8);
            string Element() => Decode(pe.Word(p), path, arguments, open);
            string Parameter(bool method)
            {
                int index = Integer(p);
                if ((uint)index >= metadata.GenericParameters.Length)
                    throw Invalid("generic parameters");
                var parameter = metadata.GenericParameters[index];
                if (metadata.Containers[parameter.Container].IsMethod != method)
                    throw Invalid("generic parameters");
                if (arguments.TryGetValue(index, out string? value)) return value;
                if (open) throw Invalid("generic parameters");
                return parameter.Name;
            }
            string ArrayType()
            {
                ulong array = pe.Word(p);
                int rank = pe.Read(array + 8, 1, SectionCharacteristics.MemRead)[0];
                if (rank is < 1 or > 32)
                    throw Invalid("array types");
                return Decode(pe.Word(array), path, arguments, open) + "[" + (rank == 1 ? "*" : new string(',', rank - 1)) + "]";
            }
            string Generic()
            {
                ulong generic = pe.Word(p);
                string definition = Decode(pe.Word(generic), path, arguments, open);
                return definition + Format(Arguments(pe.Word(generic + 8), path, arguments, open));
            }
            string value = ((bits >> 16) & 255) switch
            {
                1 => "System.Void",
                2 => "System.Boolean",
                3 => "System.Char",
                4 => "System.SByte",
                5 => "System.Byte",
                6 => "System.Int16",
                7 => "System.UInt16",
                8 => "System.Int32",
                9 => "System.UInt32",
                10 => "System.Int64",
                11 => "System.UInt64",
                12 => "System.Single",
                13 => "System.Double",
                14 => "System.String",
                0x14 => ArrayType(),
                0x16 => "System.TypedReference",
                24 => "System.IntPtr",
                25 => "System.UIntPtr",
                28 => "System.Object",
                0x11 or 0x12 => Name(Integer(p)),
                0x1d => Element() + "[]",
                0xf => Element() + "*",
                0x10 => Element() + "&",
                0x13 => Parameter(false),
                0x1e => Parameter(true),
                0x15 => Generic(),
                _ => throw new InvalidDataException("Unsupported runtime type.")
            };
            return (bits & (1u << registration.ByRefBit)) == 0 ? value : value + "&";
        }
        finally { path.Remove(p); }
    }

    static string Format(string[] args) => args.Length == 0 ? "" : "<" + string.Join(",", args) + ">";

    string[] Arguments(ulong p, HashSet<ulong> path, Dictionary<int, string> arguments, bool open = false)
    {
        int count = Integer(p);
        if (count <= 0 || count > 65535)
            throw Invalid("generic instances");
        ulong array = pe.Word(p + 8);
        pe.Read(array, count * 8, SectionCharacteristics.MemRead);
        return Enumerable.Range(0, count).Select(i => Decode(pe.Word(array + 8u * (uint)i), path, arguments, open)).ToArray();
    }

    string Bind(int instance, int container, Dictionary<int, string> arguments)
    {
        if (instance == -1)
        {
            if (container == -1) return "";
            var open=metadata.Containers[container].Parameters;
            return Format(Enumerable.Range(Math.Max(0,open.Start),open.Count).Select(i=>metadata.GenericParameters[i].Name).ToArray());
        }
        if ((uint)instance >= registration.InstanceCount || (uint)container >= metadata.Containers.Length)
            throw Invalid("generic instances");
        var actuals = Arguments(pe.Word(registration.Instances + 8UL * (uint)instance), [], arguments);
        var formals = metadata.Containers[container].Parameters;
        if (formals.Count != actuals.Length)
            throw Invalid("generic instances");
        for (int i = 0; i < formals.Count; i++)
            arguments.Add(formals.Start + i, actuals[i]);
        return Format(actuals);
    }

    public int SpecMethod(int index) => (uint)index < registration.Specs.Length ? registration.Specs[index].Method : throw Invalid("method specifications");

    public string Method(int index, int classInst = -1, int methodInst = -1) => Signature(index,classInst,methodInst).ToString();

    Dictionary<int, string> OpenArguments(int owner, int methodContainer = -1)
    {
        Dictionary<int, string> arguments = [];
        void BindOpen(int container, string prefix)
        {
            if (container < 0) return;
            var parameters = metadata.Containers[container].Parameters;
            for (int i = 0; i < parameters.Count; i++)
                arguments.Add(parameters.Start + i, prefix + i);
        }
        HashSet<int> path = [];
        int type = owner;
        do
        {
            if ((uint)type >= metadata.Types.Length || path.Count >= 128 || !path.Add(type))
                throw Invalid("types");
            BindOpen(metadata.Types[type].Container, "!");
            type = Declaring(type);
        } while (type >= 0);
        BindOpen(methodContainer, "!!");
        return arguments;
    }

    public string OpenType(int owner, int type) => Decode(Descriptor(type), [], OpenArguments(owner), open: true);

    public string OpenMethod(int index) => OpenSignature(index).ToString();

    public MethodSignature OpenSignature(int index)
    {
        if ((uint)index >= metadata.Methods.Length)
            throw Invalid("methods");
        var m = metadata.Methods[index];
        return DecodeMethod(m, Name(m.Owner), m.Name, OpenArguments(m.Owner, m.Container), open: true);
    }

    public MethodSignature Signature(int index, int classInst = -1, int methodInst = -1)
    {
        if ((uint)index >= metadata.Methods.Length)
            throw Invalid("methods");
        var m = metadata.Methods[index];
        Dictionary<int, string> arguments = [];
        string classArguments = Bind(classInst, metadata.Types[m.Owner].Container, arguments);
        string methodArguments = Bind(methodInst, m.Container, arguments);
        return DecodeMethod(m, Name(m.Owner) + classArguments, m.Name + methodArguments, arguments);
    }

    MethodSignature DecodeMethod(MethodRow m, string owner, string method, Dictionary<int, string> arguments, bool open = false)
    {
        var image = metadata.Images[metadata.TypeImages[m.Owner]];
        string Bound(int i) => Decode(Descriptor(i), [], arguments, open);
        var parameters = Enumerable.Range(Math.Max(0, m.Parameters.Start), m.Parameters.Count).Select(i => Bound(metadata.Parameters[i].Type));
        return new($"{image.Name}!{owner}::{method}", parameters.ToArray(), Bound(m.Result), arguments.Values.ToArray());
    }

    public Usage? Slot(ulong address)
    {
        if (!pe.IsDataWord(address)) return null;
        ulong raw = pe.Word(address);
        if (raw >> 32 != 0 || (raw & 1) == 0)
            return null;
        int kind = metadata.CanonicalUsageKind((int)(raw >> 29)), index = (int)((raw & 0x1ffffffe) >> 1);
        try { return UsageAt(kind, index); }
        catch (InvalidDataException) { return null; }
    }

    Usage? UsageAt(int kind, int index)
    {
        string Identity(int i, int c = -1, int m = -1) => Method(i, c, m) + $" [0x{metadata.Methods[i].Token:X8}]";
        switch (kind)
        {
            case 1:
            case 2:
                return new(kind, index, Type(index));
            case 3:
                return new(kind, index, Identity(index));
            case 5:
                return new(kind, index, metadata.Literal(index));
            case 6:
                if ((uint)index >= registration.Specs.Length)
                    return null;
                var s = registration.Specs[index];
                return new(kind, index, Identity(s.Method, s.ClassInst, s.MethodInst));
            default:
                return null;
        }
    }
}

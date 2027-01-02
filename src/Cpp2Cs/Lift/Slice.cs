using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Iced.Intel;

namespace Cpp2Cs;

sealed partial class Slice(IBinaryImage image, Metadata metadata, Registration reg, RuntimeTypes types, IReadOnlySet<string>? vectorConsumers = null, IReadOnlySet<string>? assemblies = null)
{
    static readonly (Register, int)[] Win64Inputs =
    [
        (Register.RCX, 8), (Register.RDX, 8), (Register.R8, 8), (Register.R9, 8),
        (Register.ZMM0, 8), (Register.ZMM1, 8), (Register.ZMM2, 8), (Register.ZMM3, 8)
    ];
    readonly Dictionary<string, int> indices = Enumerable.Range(0, metadata.Methods.Length)
        .Where(m => InScope(metadata, m, assemblies)).ToDictionary(m => Key(metadata, m));
    static bool InScope(Metadata metadata, int method, IReadOnlySet<string>? assemblies) =>
        assemblies is not { Count: > 0 } || assemblies.Contains(metadata.Images[metadata.TypeImages[metadata.Methods[method].Owner]].Name);

    readonly Lazy<ILookup<string, int>> constructors = new(() => Enumerable.Range(0, metadata.Methods.Length)
        .Where(m => metadata.Methods[m].Name == ".ctor").ToLookup(m => types.Method(m), StringComparer.Ordinal));
    readonly ILookup<ulong, NativeTarget> targets = reg.Entries.Select((address, m) => (address, target: new NativeTarget(m)))
        .Concat(reg.Specs.Select((s, n) => (address: reg.SpecEntries[n], target: new NativeTarget(s.Method, s.ClassInst, s.MethodInst, n))))
        .Where(p => p.address != 0).ToLookup(p => p.address, p => p.target);
    readonly HashSet<ulong> entries = reg.Entries.Concat(reg.SpecEntries).Where(a => a != 0).ToHashSet();
    readonly ulong[] sorted = reg.Entries.Concat(reg.SpecEntries).Where(a => a != 0).Distinct().Order().ToArray();
    readonly Dictionary<string, int> owners = Enumerable.Range(0, metadata.Types.Length).GroupBy(types.Name).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
    readonly ILookup<string, int> typesByName = Enumerable.Range(0, metadata.Types.Length).ToLookup(types.Name, StringComparer.Ordinal);
    readonly ILookup<(int Owner,string Name),int> generated = Generated(metadata,types);

    readonly Dictionary<int, int[]> interfaceMethods = [];
    int[] InterfaceMethods(int owner)
    {
        var members = metadata.Types[owner].Methods;
        if (!interfaceMethods.TryGetValue(owner, out var slots))
            interfaceMethods.Add(owner, slots = Enumerable.Range(Math.Max(0, members.Start), members.Count).Where(m => (metadata.Methods[m].Flags & 0x50) == 0x40).ToArray());
        return slots;
    }

    static readonly JsonSerializerOptions RelaxedJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static string FormatText(string value) => JsonSerializer.Serialize(value, RelaxedJson);

    readonly Dictionary<ulong, PhysicalMethod> traces = [];
    public PhysicalMethod Trace(int method)
    {
        if (!InScope(metadata, method, assemblies)) throw new InvalidDataException("Method outside selected images.");
        return TraceEntry(reg.Entries[method]);
    }

    PhysicalMethod TraceEntry(ulong entry)
    {
        if (!traces.TryGetValue(entry, out var trace)) traces.Add(entry, trace = PhysicalMethods.Trace(image, entry, sorted, IsWriteBarrierOrMarkTarget));
        return trace;
    }

    internal (string Name, string Type, int Width)? ExpressionField(string type, ulong offset)
    {
        if (!owners.TryGetValue(type, out int owner) || metadata.Types[owner].Container >= 0 ||
            (metadata.Types[owner].Flags & 0x18) == 0x10 || types.FieldAt(owner, offset, false) is not { } field) return null;
        int width = types.IsReference(field.Type) ? 8 : types.StorageType(field.Type) switch
        {
            "System.Boolean" or "System.Byte" or "System.SByte" => 1,
            "System.Int16" or "System.UInt16" or "System.Char" => 2,
            "System.Int32" or "System.UInt32" or "System.Single" => 4,
            "System.Int64" or "System.UInt64" or "System.Double" => 8,
            "System.Decimal" => 16, _ => 0
        };
        return width == 0 ? null : (field.Name, types.Type(field.Type), width);
    }

    readonly Dictionary<string, (ulong Offset, string Signature)?> countGetters = [];

    internal string? CountGetter(string type, ulong offset)
    {
        int bracket = type.IndexOf('<');
        if (bracket <= 0 || !owners.TryGetValue(type[..bracket], out int owner)) return null;
        if (!countGetters.TryGetValue(type, out var match))
        {
            countGetters[type] = null;
            var methods = metadata.Types[owner].Methods;
            foreach (int m in Enumerable.Range(Math.Max(0, methods.Start), methods.Count))
            {
                var method = metadata.Methods[m];
                if (method.Name != "get_Count" || method.Parameters.Count != 0 || (method.Flags & 16) != 0) continue;
                foreach (int n in specsByMethod.Value[m])
                {
                    var spec = reg.Specs[n];
                    var sig = types.Signature(m, spec.ClassInst, spec.MethodInst);
                    if (sig.Result != "System.Int32" || !sig.Name.EndsWith("!" + type + "::get_Count", StringComparison.Ordinal)) continue;
                    var trace = TraceEntry(reg.SpecEntries[n]);
                    if (trace is not { Complete: true, Handler: false }) return null;
                    var code = trace.Instructions.Where(i => i.Mnemonic != Mnemonic.Nop).ToArray();
                    if (code is not [{ Code: Code.Mov_r32_rm32, Op0Register: Register.EAX, Op1Kind: OpKind.Memory,
                        MemoryBase: Register.RCX, MemoryIndex: Register.None } read, { Mnemonic: Mnemonic.Ret }]) return null;
                    countGetters[type] = match = (read.MemoryDisplacement64, sig.ToString());
                    break;
                }
            }
        }
        return match?.Offset == offset ? match.Value.Signature : null;
    }

    internal MethodSignature? InstanceTarget(int spec, ulong address)
    {
        if ((uint)spec >= reg.SpecEntries.Length || address == 0 || reg.SpecEntries[spec] == 0) return null;
        var row = reg.Specs[spec];
        if (reg.SpecEntries[spec] != address)
        {
            if (entries.Contains(address)) return null;
            var canonical = TraceEntry(reg.SpecEntries[spec]);
            if (!canonical.Complete || canonical.Handler || canonical.Instructions.Length is 0 or > 48) return null;
            PhysicalMethod copy;
            try { copy = PhysicalMethods.TraceFunclet(image, address, sorted); }
            catch (InvalidDataException) { return null; }
            if (!copy.Complete || copy.Handler || canonical.Instructions.Length != copy.Instructions.Length) return null;
            foreach (var (original, other) in canonical.Instructions.Zip(copy.Instructions))
            {
                var op = other;
                if (op.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch &&
                    copy.Instructions.Any(i => i.IP == op.NearBranchTarget))
                    op.NearBranch64 = op.NearBranchTarget - address + reg.SpecEntries[spec];
                if (op != original) return null;
            }
        }
        return (metadata.Methods[row.Method].Flags & 16) == 0
            ? types.Signature(row.Method, row.ClassInst, row.MethodInst) : null;
    }

    internal FieldAccess[] StaticRootedFields(MethodContract body)
    {
        if (staticFields.Value is not ulong offset || !indices.TryGetValue(body.Key, out int method)) return [];
        List<FieldAccess> fields = [];
        var info = new InstructionInfoFactory();
        CallAnalysis.Analyze(metadata, types, reg, method, body.RawBlocks, [], targets, owners, InterfaceMethods, (i, frame) =>
        {
            if (i.MemoryIndex != Register.None || i.SegmentPrefix != Register.None ||
                frame.Value(i.MemoryBase) is not { Kind: "receiver" or "static fields" } receiver ||
                !(receiver.Origin == "static" || receiver.Origin.StartsWith("static.", StringComparison.Ordinal)) ||
                !owners.TryGetValue(receiver.Text, out int owner) || metadata.Types[owner].Container >= 0 ||
                types.FieldAt(owner, i.MemoryDisplacement64, receiver.Kind == "static fields") is not { } field ||
                info.GetInfo(i).GetUsedMemory().ToArray() is not [var memory]) return;
            fields.Add(new(i.IP, receiver.Origin, field.Name, types.Type(field.Type), memory.Access, null) { DeclaringType = receiver.Text });
        }, offset, Abi.For(image.Format));
        return [.. fields];
    }

    string? EquivalentGetter(CallSite call, Instruction instruction)
    {
        if (call.Result?.Type is not ("UnityEngine.Vector2" or "UnityEngine.Vector3" or "UnityEngine.Quaternion") ||
            call.Candidates is not [var name] || instruction.FlowControl != FlowControl.Call || !entries.Contains(instruction.NearBranchTarget) ||
            !owners.TryGetValue(call.Result.Type, out int owner)) return null;
        string member = call.Result.Type == "UnityEngine.Quaternion" ? "get_identity" : "get_zero";
        string getter = $"UnityEngine.CoreModule.dll!{call.Result.Type}::{member}()->{call.Result.Type}";
        if (name == getter) return null;
        var methods = metadata.Types[owner].Methods;
        foreach (int m in Enumerable.Range(methods.Start, methods.Count))
            if (metadata.Methods[m].Name == member && types.Method(m) == getter && reg.Entries[m] != 0 &&
                ConstantGetter.Matches(TraceEntry(instruction.NearBranchTarget), TraceEntry(reg.Entries[m]))) return getter;
        return null;
    }

    readonly Lazy<ILookup<int, int>> specsByMethod = new(() => Enumerable.Range(0, reg.Specs.Length)
        .Where(n => reg.SpecEntries[n] != 0)
        .ToLookup(n => reg.Specs[n].Method));
    readonly Lazy<Dictionary<ulong, int>> specEntryCounts = new(() => reg.SpecEntries
        .Where(a => a != 0)
        .GroupBy(a => a)
        .ToDictionary(g => g.Key, g => g.Count()));
    readonly Lazy<HashSet<ulong>> cxxThrowSlots = new(() => image.ImportSlots("_CxxThrowException", _ => true));
    HashSet<ulong>? rethrowExportSet;
    HashSet<ulong> RethrowExports() => rethrowExportSet ??= new[]
    {
        "il2cpp_codegen_rethrow_exception",
        "il2cpp_raise_exception"
    }.Select(name => RuntimeExports.Entry(image, name))
        .OfType<ulong>()
        .SelectMany(e => new[] { e, RuntimeExports.ResolveThunk(image, e, sorted) })
        .ToHashSet();

    int? ResolveSharedGenericSpec(int m)
    {
        var candidates = specsByMethod.Value[m].ToArray();
        if (candidates.Length == 0) return null;
        int best = -1;
        (bool AllObj, int Obj, bool AllRef, int Refs, int Shared, string Sig, int Index) bestKey = default;
        foreach (int n in candidates)
        {
            var spec = reg.Specs[n];
            var (obj, refs, total) = types.InstantiationRank(spec.ClassInst, spec.MethodInst);
            bool allObj = total > 0 && obj == total;
            bool allRef = total > 0 && refs == total;
            int shared = specEntryCounts.Value.GetValueOrDefault(reg.SpecEntries[n]);
            string sig = types.Method(m, spec.ClassInst, spec.MethodInst);
            var key = (allObj, obj, allRef, refs, shared, sig, n);
            if (best < 0 || CompareSpecKey(key, bestKey) < 0)
            {
                best = n;
                bestKey = key;
            }
        }
        return best;
    }

    static int CompareSpecKey(
        (bool AllObj, int Obj, bool AllRef, int Refs, int Shared, string Sig, int Index) left,
        (bool AllObj, int Obj, bool AllRef, int Refs, int Shared, string Sig, int Index) right)
    {
        int c = right.AllObj.CompareTo(left.AllObj);
        if (c != 0) return c;
        c = right.Obj.CompareTo(left.Obj);
        if (c != 0) return c;
        c = right.AllRef.CompareTo(left.AllRef);
        if (c != 0) return c;
        c = right.Refs.CompareTo(left.Refs);
        if (c != 0) return c;
        c = right.Shared.CompareTo(left.Shared);
        if (c != 0) return c;
        c = string.CompareOrdinal(left.Sig, right.Sig);
        return c != 0 ? c : left.Index.CompareTo(right.Index);
    }

    readonly Dictionary<ulong, bool> rethrowCache = [];

    bool IsRethrowTarget(ulong target, int depth = 0)
    {
        if (rethrowCache.TryGetValue(target, out bool cached)) return cached;
        rethrowCache[target] = false;
        bool result = CheckRethrowTarget(target, depth);
        rethrowCache[target] = result;
        return result;
    }

    bool CheckRethrowTarget(ulong target, int depth)
    {
        var exports = RethrowExports();
        if (exports.Contains(target)) return true;
        ulong resolved = RuntimeExports.ResolveThunk(image, target, sorted);
        if (exports.Contains(resolved)) return true;
        if (cxxThrowSlots.Value.Count != 0)
        {
            foreach (ulong addr in new[] { target, resolved })
            {
                try
                {
                    var code = image.Read(addr, 6, SectionCharacteristics.MemExecute);
                    if (code[0] == 0xFF && code[1] == 0x25)
                    {
                        ulong slot = unchecked(addr + 6 + (ulong)BinaryPrimitives.ReadInt32LittleEndian(code[2..]));
                        if (cxxThrowSlots.Value.Contains(slot)) return true;
                    }
                }
                catch (InvalidDataException) { }
            }
        }
        if (entries.Contains(target) || entries.Contains(resolved)) return false;
        try
        {
            var trace = PhysicalMethods.TraceFunclet(image, resolved, sorted);
            var insns = trace.Instructions;
            if (insns.Length == 0) return false;
            // Statically-linked MSVC _CxxThrowException loads EH_MAGIC_NUMBER1 (0x19930520).
            for (int i = 0; i < insns.Length && i < 16; i++)
            {
                var ins = insns[i];
                if (ins.Mnemonic == Mnemonic.Mov && ins.Op1Kind is OpKind.Immediate32 or OpKind.Immediate32to64 &&
                    unchecked((uint)ins.GetImmediate(1)) == 0x19930520u)
                    return true;
            }
            if (depth < 2 && insns.Length <= 16 && !insns.Any(i => i.FlowControl == FlowControl.Return))
            {
                foreach (var ins in insns)
                {
                    if (ins.FlowControl is FlowControl.Call or FlowControl.UnconditionalBranch &&
                        ins.NearBranchTarget != target && ins.NearBranchTarget != resolved &&
                        IsRethrowTarget(ins.NearBranchTarget, depth + 1))
                        return true;
                }
            }
        }
        catch (InvalidDataException) { }
        return false;
    }

    bool MatchesHelperExport(ulong target, ulong? exportAddress)
    {
        if (exportAddress is not ulong export) return false;
        ulong resolvedTarget = RuntimeExports.ResolveThunk(image, target, sorted);
        ulong resolvedExport = RuntimeExports.ResolveThunk(image, export, sorted);
        return target == export || target == resolvedExport || resolvedTarget == export || resolvedTarget == resolvedExport;
    }

    string? ResolveUniqueManagedCall(ulong target)
    {
        if (IsKnownRuntimeHelper(target)) return null;
        var resolved = targets[target]
            .Select(t => types.Method(t.Method, t.ClassInstance, t.MethodInstance))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return resolved.Length == 1 ? resolved[0] : null;
    }

    enum FuncletValKind { TypeSlotAddress, TypeInfo }

    readonly Dictionary<(ulong Target, bool Project), bool> metadataSlotResolvers = [];
    bool objectClassResolved;
    ulong? objectClassGlobal;

    ulong? ObjectClassGlobal()
    {
        if (!objectClassResolved)
        {
            objectClassResolved = true;
            objectClassGlobal = FindObjectClassGlobal();
        }
        return objectClassGlobal;
    }

    bool IsMetadataSlotResolver(ulong target, bool project = false)
    {
        if (metadataSlotResolvers.TryGetValue((target, project), out bool cached)) return cached;
        metadataSlotResolvers[(target, project)] = false;
        return metadataSlotResolvers[(target, project)] = CheckMetadataSlotResolver(target, project);
    }

    bool CheckMetadataSlotResolver(ulong target, bool project)
    {
        if (IsObjectNewTarget(target) || MatchesHelperExport(target, assignable.Value))
            return false;
        var abi = Abi.For(image.Format);
        var arg0Reg = abi.Argument(0, false).Register.GetFullRegister();
        ulong cur = target;
        PhysicalMethod? trace = null;
        bool bindsDl = false;
        for (int hop = 0; hop < 4; hop++)
        {
            cur = RuntimeExports.ResolveThunk(image, cur, sorted);
            if (entries.Contains(cur) || IsObjectNewTarget(cur) || MatchesHelperExport(cur, assignable.Value)) return false;
            if (ResolvesTypes(cur)) return !project;
            try { trace = PhysicalMethods.TraceFunclet(image, cur, sorted); }
            catch (InvalidDataException) { return false; }
            var ops = trace.Instructions;
            if (ops.Length == 0) return false;
            if (ops.Length <= 6 && ops[^1].FlowControl == FlowControl.UnconditionalBranch &&
                ops[^1].NearBranchTarget != cur &&
                !ops[..^1].Any(o => o.Op0Kind == OpKind.Register && o.Op0Register.GetFullRegister() == arg0Reg && o.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Push)))
            {
                if (project && ops is not [{ Code: Code.Mov_r8_imm8, Op0Register: Register.DL, Immediate8: 1 }, _]) return false;
                bindsDl = true;
                cur = ops[^1].NearBranchTarget;
                continue;
            }
            if (ops.Length is >= 2 and <= 8 && ops[^1].FlowControl == FlowControl.Return)
            {
                if (project && ops is not [
                    { Code: Code.Sub_rm64_imm8, Op0Register: Register.RSP, Immediate8: 40 },
                    { Code: Code.Call_rel32_64 },
                    { Mnemonic: Mnemonic.Or, HasLockPrefix: true, MemoryBase: Register.RSP, MemoryIndex: Register.None,
                        SegmentPrefix: Register.None, MemoryDisplacement64: 0, Op1Kind: OpKind.Immediate8to32, Immediate8: 0 },
                    { Code: Code.Add_rm64_imm8, Op0Register: Register.RSP, Immediate8: 40 }, { Code: Code.Retnq }]) return false;
                int callIdx = -1;
                bool ok = true;
                for (int idx = 0; idx < ops.Length - 1; idx++)
                {
                    var op = ops[idx];
                    if (op.FlowControl == FlowControl.Call && callIdx < 0 && op.NearBranchTarget != cur)
                        callIdx = idx;
                    else if (op.FlowControl != FlowControl.Next) { ok = false; break; }
                    else if (callIdx < 0 && op.Op0Kind == OpKind.Register && op.Op0Register.GetFullRegister() == arg0Reg && op.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Push))
                    { ok = false; break; }
                    else if (callIdx >= 0 && op.Op0Kind == OpKind.Register && op.Op0Register.GetFullRegister() == Register.RAX)
                    { ok = false; break; }
                }
                if (ok && callIdx >= 0)
                {
                    cur = ops[callIdx].NearBranchTarget;
                    continue;
                }
            }
            break;
        }
        if (trace == null || trace.Instructions.Length == 0) return false;
        if (ResolvesTypes(cur)) return !project;
        if (trace.Instructions[0].IP != cur) return false;

        if (project && (!trace.Complete || trace.Handler || trace.Instructions.Any(op =>
            op.FlowControl == FlowControl.IndirectCall || op.FlowControl == FlowControl.Call && entries.Contains(op.NearBranchTarget)))) return false;
        var resolverBlocks = ControlFlow.Split(trace, cur, entries);
        if (project && !bindsDl && !RuntimeGuards.MetadataContinuation(resolverBlocks, cur, "System.Void", abi, preserved: [arg0Reg])) return false;
        ulong? literalStore = project && abi is Win64 && metadata.Version is >= 27 and <= 31 && trace.Tables.Length == 1 &&
            RuntimeExports.Entry(image, "il2cpp_string_new_len") is ulong create
            ? MetadataLiteralCache.Store(resolverBlocks, a => MatchesHelperExport(a, create), a => image.IsWritableRange(a, 8))
            : null;
        var blocks = resolverBlocks.ToDictionary(b => b.Start);
        if (!blocks.ContainsKey(cur)) return false;
        var volatileFull = abi.VolatileRegisters.Select(r => r.GetFullRegister()).ToHashSet();

        bool loadedFromSlot = false;
        bool testedTagBit = false;
        bool decodedSlotTag = false;
        bool returnsLoadedSlot = false;
        bool storedSlot = false;

        var queue = new Queue<(ulong Start, HashSet<Register> AddrRegs, HashSet<Register> ValRegs, HashSet<Register> TagRegs, bool Loaded, bool Tested)>();
        var visited = new HashSet<ulong>();
        queue.Enqueue((cur, [arg0Reg], [], [], false, false));

        while (queue.TryDequeue(out var st))
        {
            if (!visited.Add(st.Start) || !blocks.TryGetValue(st.Start, out var blk)) continue;
            var addrRegs = new HashSet<Register>(st.AddrRegs);
            var valRegs = new HashSet<Register>(st.ValRegs);
            var tagRegs = new HashSet<Register>(st.TagRegs);
            bool loaded = st.Loaded;
            bool tested = st.Tested;

            foreach (var op in blk.Instructions)
            {
                if (op.Mnemonic == Mnemonic.Xadd && op.Op0Kind == OpKind.Memory &&
                    op.MemoryIndex == Register.None && op.MemoryDisplacement64 == 0 &&
                    addrRegs.Contains(op.MemoryBase.GetFullRegister()) &&
                    op.Op1Kind == OpKind.Register && op.Op1Register.GetSize() == 8)
                {
                    if (project && (!op.MemoryBase.IsGPR64() || !op.HasLockPrefix || op.SegmentPrefix != Register.None ||
                        !AddsZero(blk.Instructions, op))) return false;
                    var dst = op.Op1Register.GetFullRegister();
                    valRegs.Add(dst);
                    tagRegs.Add(dst);
                    addrRegs.Remove(dst);
                    loaded = true;
                    loadedFromSlot = true;
                    continue;
                }
                if (project && op.Op0Kind == OpKind.Memory && op.MemoryBase != Register.RSP &&
                    op.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Cmpxchg))
                {
                    if (op.IP == literalStore && tested && decodedSlotTag && addrRegs.Contains(Register.RDI)) continue;
                    if (!tested || op.Code != Code.Mov_rm64_r64 || !addrRegs.Contains(op.MemoryBase) ||
                        op.MemoryIndex != Register.None || op.MemoryDisplacement64 != 0 || op.SegmentPrefix != Register.None) return false;
                    storedSlot = true;
                }
                if (op.Mnemonic == Mnemonic.Mov && op.Op0Kind == OpKind.Register && op.Op0Register.GetSize() == 8 &&
                    op.Op1Kind == OpKind.Memory && op.MemoryIndex == Register.None && op.MemoryDisplacement64 == 0 &&
                    (!project || op.MemoryBase.IsGPR64() && op.SegmentPrefix == Register.None) && addrRegs.Contains(op.MemoryBase.GetFullRegister()))
                {
                    var dst = op.Op0Register.GetFullRegister();
                    valRegs.Add(dst);
                    tagRegs.Add(dst);
                    addrRegs.Remove(dst);
                    loaded = true;
                    loadedFromSlot = true;
                    continue;
                }
                if (op.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx && op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Register)
                {
                    var dst = op.Op0Register.GetFullRegister();
                    var src = op.Op1Register.GetFullRegister();
                    if (op.Mnemonic == Mnemonic.Mov && op.Op0Register.GetSize() == 8 && addrRegs.Contains(src)) addrRegs.Add(dst); else addrRegs.Remove(dst);
                    if (op.Mnemonic == Mnemonic.Mov && op.Op0Register.GetSize() == 8 && valRegs.Contains(src)) valRegs.Add(dst); else valRegs.Remove(dst);
                    if (tagRegs.Contains(src)) tagRegs.Add(dst); else tagRegs.Remove(dst);
                    continue;
                }
                if (op.Mnemonic == Mnemonic.Not && op.Op0Kind == OpKind.Register)
                {
                    var dst = op.Op0Register.GetFullRegister();
                    addrRegs.Remove(dst);
                    valRegs.Remove(dst);
                    continue;
                }
                if (op.Mnemonic == Mnemonic.Shr && op.Op0Kind == OpKind.Register && tagRegs.Contains(op.Op0Register.GetFullRegister()))
                {
                    var dst = op.Op0Register.GetFullRegister();
                    if (op.Op1Kind == OpKind.Immediate8 && op.Immediate8 == 29 && (!project || tested))
                        decodedSlotTag = true;
                    addrRegs.Remove(dst);
                    valRegs.Remove(dst);
                    if (!(op.Op1Kind == OpKind.Immediate8 && op.Immediate8 == 1))
                        tagRegs.Remove(dst);
                    continue;
                }
                if (op.Mnemonic == Mnemonic.And && op.Op0Kind == OpKind.Register && tagRegs.Contains(op.Op0Register.GetFullRegister()) &&
                    op.Op1Kind is OpKind.Immediate32 or OpKind.Immediate32to64 && unchecked((uint)op.GetImmediate(1)) == 0x0FFFFFFFu)
                {
                    var dst = op.Op0Register.GetFullRegister();
                    if (!project) decodedSlotTag = true;
                    addrRegs.Remove(dst);
                    valRegs.Remove(dst);
                    tagRegs.Remove(dst);
                    continue;
                }
                if ((op.Mnemonic == Mnemonic.Test && op.Op0Kind == OpKind.Register && tagRegs.Contains(op.Op0Register.GetFullRegister()) &&
                        op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate32 or OpKind.Immediate32to64 && (project ? op.GetImmediate(1) == 1 : (op.GetImmediate(1) & 1UL) == 1UL)) ||
                    (op.Mnemonic == Mnemonic.Bt && op.Op0Kind == OpKind.Register && tagRegs.Contains(op.Op0Register.GetFullRegister()) &&
                        op.Op1Kind == OpKind.Immediate8 && op.Immediate8 == 0))
                {
                    tested = true;
                    testedTagBit = true;
                    continue;
                }
                if (op.FlowControl == FlowControl.Return)
                {
                    if (loaded && (!project || tested) && valRegs.Contains(Register.RAX))
                        returnsLoadedSlot = true;
                    continue;
                }
                if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
                {
                    foreach (var vr in volatileFull) { addrRegs.Remove(vr); valRegs.Remove(vr); tagRegs.Remove(vr); }
                    continue;
                }
                if (op.Op0Kind == OpKind.Register && op.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Push))
                {
                    var dst = op.Op0Register.GetFullRegister();
                    addrRegs.Remove(dst);
                    valRegs.Remove(dst);
                    tagRegs.Remove(dst);
                }
            }

            foreach (var edge in blk.Edges)
                if (edge.Kind != "tail call" && blocks.ContainsKey(edge.Target))
                    queue.Enqueue((edge.Target, addrRegs, valRegs, tagRegs, loaded, tested));
        }

        return loadedFromSlot && testedTagBit && decodedSlotTag && returnsLoadedSlot && (!project || storedSlot);
    }

    static bool AddsZero(Instruction[] ops, Instruction add)
    {
        var info = new InstructionInfoFactory();
        var source = add.Op1Register;
        for (int i = Array.IndexOf(ops, add) - 1; i >= 0; i--)
        {
            var op = ops[i];
            if (op.FlowControl != FlowControl.Next) return false;
            if (!info.GetInfo(op).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == source && r.Access != OpAccess.Read)) continue;
            if (op.Op0Register.GetFullRegister() != source || op.Op0Register.GetSize() < 4) return false;
            if (op.Mnemonic == Mnemonic.Xor && op.Op0Register == op.Op1Register) return true;
            if (op.Mnemonic != Mnemonic.Mov) return false;
            if (op.Op1Kind is OpKind.Immediate32 or OpKind.Immediate32to64 or OpKind.Immediate64) return op.GetImmediate(1) == 0;
            if (op.Op1Kind != OpKind.Register) return false;
            source = op.Op1Register.GetFullRegister();
        }
        return false;
    }

    ulong? FindObjectClassGlobal()
    {
        if (assignable.Value is not ulong exportAddr) return null;
        ulong impl = RuntimeExports.ResolveThunk(image, exportAddr, sorted);
        if (entries.Contains(impl)) return null;
        PhysicalMethod trace;
        try { trace = PhysicalMethods.TraceFunclet(image, impl, sorted); }
        catch (InvalidDataException) { return null; }
        if (trace.Instructions.Length == 0) return null;

        var blocks = ControlFlow.Split(trace, impl, entries).ToDictionary(b => b.Start);
        if (!blocks.ContainsKey(impl)) return null;

        bool ReturnsTrueBlock(ulong target)
        {
            ulong cur = target;
            bool setOne = false;
            HashSet<ulong> seen = [];
            for (int step = 0; step < 4 && seen.Add(cur) && blocks.TryGetValue(cur, out var tb); step++)
            {
                foreach (var op in tb.Instructions)
                {
                    if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall) return false;
                    if (op.Mnemonic == Mnemonic.Mov && op.Op0Kind == OpKind.Register &&
                        op.Op0Register is Register.AL or Register.EAX or Register.RAX &&
                        op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate32 or OpKind.Immediate32to64 &&
                        op.GetImmediate(1) == 1)
                    {
                        setOne = true;
                        continue;
                    }
                    if (op.FlowControl == FlowControl.Return) return setOne;
                    if (op.Op0Kind == OpKind.Register && op.Op0Register.GetFullRegister() == Register.RAX &&
                        op.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Push))
                        setOne = false;
                }
                if (tb.Edges is [{ Kind: "next" or "goto" } edge])
                    cur = edge.Target;
                else
                    return false;
            }
            return false;
        }

        var abi = Abi.For(image.Format);
        var arg0Reg = abi.Argument(0, false).Register.GetFullRegister();
        var volatileFull = abi.VolatileRegisters.Select(r => r.GetFullRegister()).ToHashSet();
        HashSet<ulong> candidates = [];
        var queue = new Queue<(ulong Start, HashSet<Register> KlassRegs, Dictionary<Register, ulong> Globals)>();
        var visited = new HashSet<ulong>();
        queue.Enqueue((impl, [arg0Reg], []));

        while (queue.TryDequeue(out var st))
        {
            if (!visited.Add(st.Start) || !blocks.TryGetValue(st.Start, out var blk)) continue;
            var klassRegs = new HashSet<Register>(st.KlassRegs);
            var globals = new Dictionary<Register, ulong>(st.Globals);
            var ops = blk.Instructions;
            for (int i = 0; i < ops.Length; i++)
            {
                var op = ops[i];
                if (op.Mnemonic == Mnemonic.Mov && op.Op0Kind == OpKind.Register && op.Op0Register.GetSize() == 8)
                {
                    var dst = op.Op0Register.GetFullRegister();
                    if (op.Op1Kind == OpKind.Register)
                    {
                        var src = op.Op1Register.GetFullRegister();
                        if (klassRegs.Contains(src)) klassRegs.Add(dst); else klassRegs.Remove(dst);
                        if (globals.TryGetValue(src, out ulong ga)) globals[dst] = ga; else globals.Remove(dst);
                    }
                    else if (op.IsIPRelativeMemoryOperand && types.Slot(op.IPRelativeMemoryAddress) == null &&
                        image.IsWritableRange(op.IPRelativeMemoryAddress, 8))
                    {
                        klassRegs.Remove(dst);
                        globals[dst] = op.IPRelativeMemoryAddress;
                    }
                    else
                    {
                        klassRegs.Remove(dst);
                        globals.Remove(dst);
                    }
                    continue;
                }
                if (op.Mnemonic == Mnemonic.Cmp && i + 1 < ops.Length && ops[i + 1].Mnemonic == Mnemonic.Je &&
                    ReturnsTrueBlock(ops[i + 1].NearBranchTarget))
                {
                    ulong? matchedAddr = null;
                    if (op.Op0Kind == OpKind.Register && klassRegs.Contains(op.Op0Register.GetFullRegister()) &&
                        op.IsIPRelativeMemoryOperand && types.Slot(op.IPRelativeMemoryAddress) == null &&
                        image.IsWritableRange(op.IPRelativeMemoryAddress, 8))
                    {
                        matchedAddr = op.IPRelativeMemoryAddress;
                    }
                    else if (op.Op1Kind == OpKind.Register && klassRegs.Contains(op.Op1Register.GetFullRegister()) &&
                        op.IsIPRelativeMemoryOperand && types.Slot(op.IPRelativeMemoryAddress) == null &&
                        image.IsWritableRange(op.IPRelativeMemoryAddress, 8))
                    {
                        matchedAddr = op.IPRelativeMemoryAddress;
                    }
                    else if (op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Register)
                    {
                        var r0 = op.Op0Register.GetFullRegister();
                        var r1 = op.Op1Register.GetFullRegister();
                        if (klassRegs.Contains(r0) && globals.TryGetValue(r1, out ulong a1)) matchedAddr = a1;
                        else if (klassRegs.Contains(r1) && globals.TryGetValue(r0, out ulong a0)) matchedAddr = a0;
                    }
                    if (matchedAddr is ulong addr)
                        candidates.Add(addr);
                    continue;
                }
                if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
                {
                    foreach (var vr in volatileFull) { klassRegs.Remove(vr); globals.Remove(vr); }
                    continue;
                }
                if (op.Op0Kind == OpKind.Register && op.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Push))
                {
                    var dst = op.Op0Register.GetFullRegister();
                    klassRegs.Remove(dst);
                    globals.Remove(dst);
                }
            }
            foreach (var edge in blk.Edges)
                if (edge.Kind != "tail call" && blocks.ContainsKey(edge.Target))
                    queue.Enqueue((edge.Target, klassRegs, globals));
        }

        if (candidates.Count == 1) return candidates.First();
        if (candidates.Count > 1 && RuntimeExports.Entry(image, "il2cpp_get_corlib") is ulong corlibExport)
        {
            ulong corlibImpl = RuntimeExports.ResolveThunk(image, corlibExport, sorted);
            var ops = RuntimeExports.Instructions(image, corlibImpl, sorted);
            if (ops is [{ Code: Code.Mov_r64_rm64, Op0Register: Register.RAX, IsIPRelativeMemoryOperand: true } load, { Code: Code.Retnq }])
            {
                ulong corlibAddr = load.IPRelativeMemoryAddress;
                var narrowed = candidates.Where(a => a == corlibAddr + 8 || a == corlibAddr + 16).ToArray();
                if (narrowed.Length == 1) return narrowed[0];
            }
        }
        return null;
    }

    bool ContinuationRethrowsSavedException(ulong cont, BasicBlock[] allBlocks, HashSet<ulong> savedExceptionOffsets, Register arg0Reg, Register arg1Reg, HashSet<Register> volatileFull)
    {
        if (savedExceptionOffsets.Count == 0 || allBlocks.Length == 0) return false;
        Dictionary<ulong, BasicBlock> byStart = [];
        foreach (var b in allBlocks) byStart.TryAdd(b.Start, b);

        (BasicBlock Blk, int Idx)? Locate(ulong addr)
        {
            if (byStart.TryGetValue(addr, out var exact))
                return (exact, 0);
            foreach (var b in allBlocks)
            {
                for (int i = 0; i < b.Instructions.Length; i++)
                    if (b.Instructions[i].IP == addr)
                        return (b, i);
            }
            return null;
        }

        if (Locate(cont) is not { } startLoc) return false;

        var queue = new Queue<(BasicBlock Blk, int FromIdx, HashSet<Register> SavedRegs, HashSet<Register> ZeroRegs)>();
        var visited = new HashSet<ulong>();
        queue.Enqueue((startLoc.Blk, startLoc.Idx, [], []));
        visited.Add(cont);

        while (queue.TryDequeue(out var st))
        {
            var savedRegs = new HashSet<Register>(st.SavedRegs);
            var zeroRegs = new HashSet<Register>(st.ZeroRegs);
            var ops = st.Blk.Instructions;
            for (int i = st.FromIdx; i < ops.Length; i++)
            {
                var op = ops[i];
                if (op.Mnemonic == Mnemonic.Xor && op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Register &&
                    op.Op0Register == op.Op1Register && op.Op0Register.GetSize() >= 4)
                {
                    var dst = op.Op0Register.GetFullRegister();
                    savedRegs.Remove(dst);
                    zeroRegs.Add(dst);
                    continue;
                }
                if (op.Mnemonic == Mnemonic.Mov && op.Op0Kind == OpKind.Register)
                {
                    var dst = op.Op0Register.GetFullRegister();
                    if (op.Op0Register.GetSize() >= 4 && op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate32 or OpKind.Immediate32to64 or OpKind.Immediate64 && op.GetImmediate(1) == 0)
                    {
                        savedRegs.Remove(dst);
                        zeroRegs.Add(dst);
                    }
                    else if (op.Op0Register.GetSize() == 8 && op.Op1Kind == OpKind.Memory && op.MemoryIndex == Register.None &&
                        op.MemoryBase.GetFullRegister() is Register.RSP or Register.RBP &&
                        savedExceptionOffsets.Contains(op.MemoryDisplacement64))
                    {
                        savedRegs.Add(dst);
                        zeroRegs.Remove(dst);
                    }
                    else if (op.Op0Register.GetSize() == 8 && op.Op1Kind == OpKind.Register)
                    {
                        var src = op.Op1Register.GetFullRegister();
                        if (savedRegs.Contains(src)) savedRegs.Add(dst); else savedRegs.Remove(dst);
                        if (zeroRegs.Contains(src)) zeroRegs.Add(dst); else zeroRegs.Remove(dst);
                    }
                    else
                    {
                        savedRegs.Remove(dst);
                        zeroRegs.Remove(dst);
                    }
                    continue;
                }
                if (op.FlowControl is FlowControl.Call or FlowControl.UnconditionalBranch)
                {
                    if (IsRethrowTarget(op.NearBranchTarget) &&
                        (savedRegs.Contains(arg0Reg) || (zeroRegs.Contains(arg0Reg) && zeroRegs.Contains(arg1Reg))))
                        return true;
                    if (op.FlowControl == FlowControl.Call)
                        foreach (var vr in volatileFull) { savedRegs.Remove(vr); zeroRegs.Remove(vr); }
                    continue;
                }
                if (op.Op0Kind == OpKind.Register && op.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Push))
                {
                    var dst = op.Op0Register.GetFullRegister();
                    savedRegs.Remove(dst);
                    zeroRegs.Remove(dst);
                }
            }
            foreach (var edge in st.Blk.Edges)
            {
                if (edge.Kind == "tail call") continue;
                if (Locate(edge.Target) is { } sl && visited.Add(edge.Target))
                    queue.Enqueue((sl.Blk, sl.Idx, new(savedRegs), new(zeroRegs)));
            }
        }
        return false;
    }

    EhTryBlock[] EnrichTryBlocks(ulong entry, EhTryBlock[] rawTryBlocks, BasicBlock[] normalBlocks, Dictionary<ulong, PhysicalMethod>? handlerTraces)
    {
        if (rawTryBlocks.Length == 0) return [];
        var normalReachable = normalBlocks.Select(b => b.Start).ToHashSet();
        var normalSites = normalBlocks.SelectMany(b => b.Instructions).Select(i => i.IP).ToHashSet();
        var parentOwner = image.Region(entry).Owner;
        var abi = Abi.For(image.Format);
        var volatileFull = abi.VolatileRegisters.Select(r => r.GetFullRegister()).ToHashSet();
        var arg0Reg = abi.Argument(0, false).Register.GetFullRegister();
        var arg1Reg = abi.Argument(1, false).Register.GetFullRegister();
        List<EhTryBlock> enriched = new(rawTryBlocks.Length);
        foreach (var tb in rawTryBlocks)
        {
            List<EhHandler> handlers = new(tb.Handlers.Length);
            foreach (var h in tb.Handlers)
            {
                bool invalidTypeDesc = h.HasTypeDescriptor && h.CppType == null;
                bool isIl2CppWrapper = !invalidTypeDesc && (!h.HasTypeDescriptor || h.CppType!.Contains("Il2CppExceptionWrapper", StringComparison.Ordinal));
                var funclet = PhysicalMethods.TraceFunclet(image, h.Funclet, sorted);
                handlerTraces?.TryAdd(h.Funclet, funclet);
                List<string> catchTypes = [];
                HashSet<string> seenTypes = new(StringComparer.Ordinal);
                List<ulong> continuations = [.. h.Continuations];
                List<EhCall> ehCalls = [];
                HashSet<(ulong Site, string Target)> seenCalls = [];
                bool sawRethrow = false;
                bool sawAssignableCheck = false;
                bool savesExceptionToFrame = false;
                HashSet<ulong> savedExceptionOffsets = [];
                Dictionary<Register, (FuncletValKind Kind, string TypeName)> regVals = [];
                Dictionary<Register, int> excRegs = [];
                Register frameBaseReg = Register.RDX;
                var insns = funclet.Instructions;
                for (int k = 0; k < insns.Length; k++)
                {
                    var ins = insns[k];
                    if (ins.Mnemonic == Mnemonic.Lea && ins.Op0Kind == OpKind.Register && ins.IsIPRelativeMemoryOperand)
                    {
                        var dst = ins.Op0Register.GetFullRegister();
                        excRegs.Remove(dst);
                        if (types.Slot(ins.IPRelativeMemoryAddress) is { Kind: 1 or 2 } slotUsage &&
                            types.IsExceptionOrObjectType(slotUsage.Value))
                        {
                            regVals[dst] = (FuncletValKind.TypeSlotAddress, slotUsage.Value);
                        }
                        else
                        {
                            regVals.Remove(dst);
                            if (dst == Register.RAX && parentOwner != null &&
                                image.Region(ins.IPRelativeMemoryAddress).Owner == parentOwner)
                            {
                                bool beforeRet = false;
                                for (int look = k + 1; look < insns.Length && look <= k + 8; look++)
                                {
                                    if (insns[look].FlowControl == FlowControl.Return) { beforeRet = true; break; }
                                    if (insns[look].FlowControl is not FlowControl.Next) break;
                                }
                                if (beforeRet && !continuations.Contains(ins.IPRelativeMemoryAddress))
                                    continuations.Add(ins.IPRelativeMemoryAddress);
                            }
                        }
                        continue;
                    }
                    if (ins.Mnemonic == Mnemonic.Mov && ins.Op0Kind == OpKind.Register && ins.Op0Register.GetSize() == 8)
                    {
                        var dst = ins.Op0Register.GetFullRegister();
                        if (ins.Op1Kind == OpKind.Register)
                        {
                            var src = ins.Op1Register.GetFullRegister();
                            if (src == frameBaseReg && dst is Register.RBP or Register.RBX or Register.RDI or Register.RSI)
                                frameBaseReg = dst;
                            if (regVals.TryGetValue(src, out var val)) regVals[dst] = val;
                            else regVals.Remove(dst);
                            if (excRegs.TryGetValue(src, out int lv)) excRegs[dst] = lv;
                            else excRegs.Remove(dst);
                        }
                        else if (ins.IsIPRelativeMemoryOperand)
                        {
                            excRegs.Remove(dst);
                            ulong addr = ins.IPRelativeMemoryAddress;
                            if (types.Slot(addr) is { Kind: 1 or 2 } usage && types.IsExceptionOrObjectType(usage.Value))
                                regVals[dst] = (FuncletValKind.TypeInfo, usage.Value);
                            else if (ObjectClassGlobal() is ulong objAddr && addr == objAddr)
                                regVals[dst] = (FuncletValKind.TypeInfo, "System.Object");
                            else
                                regVals.Remove(dst);
                        }
                        else if (ins.Op1Kind == OpKind.Memory && ins.MemoryIndex == Register.None)
                        {
                            regVals.Remove(dst);
                            var memBase = ins.MemoryBase.GetFullRegister();
                            if (memBase == frameBaseReg)
                                excRegs[dst] = 1;
                            else if (ins.MemoryDisplacement64 == 0 && excRegs.TryGetValue(memBase, out int lv) && lv >= 1)
                                excRegs[dst] = 2;
                            else
                                excRegs.Remove(dst);
                        }
                        else
                        {
                            regVals.Remove(dst);
                            excRegs.Remove(dst);
                        }
                        continue;
                    }
                    if (ins.Mnemonic == Mnemonic.Mov && ins.Op0Kind == OpKind.Memory &&
                        ins.MemoryIndex == Register.None && ins.MemoryBase.GetFullRegister() == frameBaseReg &&
                        ins.Op1Kind == OpKind.Register && ins.Op1Register.GetSize() == 8)
                    {
                        if (excRegs.ContainsKey(ins.Op1Register.GetFullRegister()))
                        {
                            savesExceptionToFrame = true;
                            savedExceptionOffsets.Add(ins.MemoryDisplacement64);
                        }
                        continue;
                    }
                    if (ins.FlowControl is FlowControl.Call or FlowControl.UnconditionalBranch)
                    {
                        ulong target = ins.NearBranchTarget;
                        if (MatchesHelperExport(target, assignable.Value))
                        {
                            sawAssignableCheck = true;
                            if (isIl2CppWrapper && regVals.TryGetValue(arg0Reg, out var arg0) &&
                                arg0.Kind == FuncletValKind.TypeInfo && seenTypes.Add(arg0.TypeName))
                                catchTypes.Add(arg0.TypeName);
                        }
                        else if (IsRethrowTarget(target))
                        {
                            sawRethrow = true;
                        }
                        else if (ResolveUniqueManagedCall(target) is { } callee)
                        {
                            if (seenCalls.Add((ins.IP, callee)))
                                ehCalls.Add(new(ins.IP, callee));
                        }
                        else if (regVals.TryGetValue(arg0Reg, out var slotArg) &&
                            slotArg.Kind == FuncletValKind.TypeSlotAddress &&
                            IsMetadataSlotResolver(target))
                        {
                            if (ins.FlowControl == FlowControl.Call)
                                foreach (var vr in volatileFull) { regVals.Remove(vr); excRegs.Remove(vr); }
                            regVals[Register.RAX] = (FuncletValKind.TypeInfo, slotArg.TypeName);
                            continue;
                        }
                        if (ins.FlowControl == FlowControl.Call)
                            foreach (var vr in volatileFull) { regVals.Remove(vr); excRegs.Remove(vr); }
                        continue;
                    }
                    if (ins.Op0Kind == OpKind.Register && ins.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Push))
                    {
                        var dst = ins.Op0Register.GetFullRegister();
                        regVals.Remove(dst);
                        excRegs.Remove(dst);
                    }
                }

                bool contHasRethrow = false;
                foreach (ulong cont in continuations)
                {
                    if (normalReachable.Contains(cont) || normalSites.Contains(cont))
                    {
                        if (savesExceptionToFrame && ContinuationRethrowsSavedException(cont, normalBlocks, savedExceptionOffsets, arg0Reg, arg1Reg, volatileFull))
                            contHasRethrow = true;
                        continue;
                    }
                    var contTrace = PhysicalMethods.TraceFunclet(image, cont, sorted);
                    handlerTraces?.TryAdd(cont, contTrace);
                    if (contTrace.Instructions.Length == 0) continue;
                    var contBlockArr = ControlFlow.Split(contTrace, cont, entries);
                    var contBlocks = contBlockArr.ToDictionary(b => b.Start);
                    Queue<ulong> work = new();
                    HashSet<ulong> visited = [];
                    if (contBlocks.ContainsKey(cont) && visited.Add(cont))
                        work.Enqueue(cont);
                    while (work.TryDequeue(out ulong blkStart))
                    {
                        if (normalReachable.Contains(blkStart) || normalSites.Contains(blkStart)) continue;
                        var blk = contBlocks[blkStart];
                        bool stoppedAtNormal = false;
                        foreach (var ins in blk.Instructions)
                        {
                            if (normalSites.Contains(ins.IP)) { stoppedAtNormal = true; break; }
                            if (ins.FlowControl is FlowControl.Call or FlowControl.UnconditionalBranch)
                            {
                                ulong target = ins.NearBranchTarget;
                                if (!IsRethrowTarget(target) && ResolveUniqueManagedCall(target) is { } callee && seenCalls.Add((ins.IP, callee)))
                                    ehCalls.Add(new(ins.IP, callee));
                            }
                        }
                        if (stoppedAtNormal) continue;
                        foreach (var edge in blk.Edges)
                        {
                            if (edge.Kind == "tail call") continue;
                            if (!normalReachable.Contains(edge.Target) && !normalSites.Contains(edge.Target) &&
                                contBlocks.ContainsKey(edge.Target) && visited.Add(edge.Target))
                                work.Enqueue(edge.Target);
                        }
                    }
                    if (!contHasRethrow && savesExceptionToFrame &&
                        ContinuationRethrowsSavedException(cont, [.. contBlockArr, .. normalBlocks], savedExceptionOffsets, arg0Reg, arg1Reg, volatileFull))
                        contHasRethrow = true;
                }

                bool isCatchAll = false;
                bool isFinallyLowering = false;
                if (invalidTypeDesc)
                {
                    catchTypes.Clear();
                    ehCalls.Clear();
                }
                else if (catchTypes.Count != 0)
                {
                    isCatchAll = catchTypes.Contains("System.Object");
                }
                else if (isIl2CppWrapper && !sawAssignableCheck && (sawRethrow || (savesExceptionToFrame && contHasRethrow)))
                {
                    isFinallyLowering = true;
                    ehCalls.Clear();
                }
                handlers.Add(h with
                {
                    Continuations = [.. continuations],
                    CatchTypes = [.. catchTypes],
                    IsCatchAll = isCatchAll,
                    IsFinallyLowering = isFinallyLowering,
                    Calls = [.. ehCalls]
                });
            }
            enriched.Add(tb with { Handlers = [.. handlers] });
        }
        return [.. enriched];
    }

    static ILookup<(int,string),int> Generated(Metadata metadata, RuntimeTypes types)
    {
        IEnumerable<((int,string) Parent,int Child)> Pairs()
        {
            for (int m = 0; m < metadata.Methods.Length; m++)
            {
                var child = metadata.Methods[m];
                string type = metadata.Types[child.Owner].Name;
                bool state = child.Name == "MoveNext";
                string name = state ? type : child.Name;
                if (!name.StartsWith('<')) continue;
                int end = name.LastIndexOf('>');
                if (end < 1) continue;
                string suffix = name[(end + 1)..], parent = name[1..name.IndexOf('>')].TrimStart('<');
                int declaring = types.Declaring(child.Owner);
                if (state && suffix.StartsWith("d__",StringComparison.Ordinal) && declaring >= 0) yield return ((declaring,parent),m);
                if (state || !(suffix.StartsWith("g__",StringComparison.Ordinal) || suffix.StartsWith("b__",StringComparison.Ordinal))) continue;
                yield return ((child.Owner,parent),m);
                if (declaring >= 0 && (type == "<>c" || type.StartsWith("<>c__",StringComparison.Ordinal) || type.StartsWith("<>c`",StringComparison.Ordinal))) yield return ((declaring,parent),m);
            }
        }
        return Pairs().ToLookup(p => p.Parent,p => p.Child);
    }

    readonly Lazy<ulong?> staticFields = new(() => RuntimeExports.StaticFieldsOffset(image, reg.Entries.Concat(reg.SpecEntries).Where(e => e != 0).Distinct().Order().ToArray()));
    readonly Lazy<ulong?> vtableBase = new(() => CalibrateVtableBase(image, metadata, reg, reg.Entries.Concat(reg.SpecEntries).Where(e => e != 0).Distinct().Order().ToArray()));

    static ulong? CalibrateVtableBase(IBinaryImage image, Metadata metadata, Registration reg, ulong[] sorted)
    {
        int objectType = -1;
        for (int t = 0; t < metadata.Types.Length; t++)
        {
            var row = metadata.Types[t];
            if (row.Namespace == "System" && row.Name == "Object" && row.Declaring < 0)
            {
                objectType = t;
                break;
            }
        }
        if (objectType < 0) return null;
        var members = metadata.Types[objectType].Methods;
        int virtualEquals = -1, staticEquals = -1;
        for (int m = members.Start; m < members.Start + members.Count; m++)
        {
            var row = metadata.Methods[m];
            if (row.Name != "Equals") continue;
            if ((row.Flags & 0x50) == 0x40 && row.Parameters.Count == 1 && row.Slot != ushort.MaxValue) virtualEquals = m;
            else if ((row.Flags & 0x10) != 0 && row.Parameters.Count == 2 && (uint)m < reg.Entries.Length && reg.Entries[m] != 0) staticEquals = m;
        }
        if (virtualEquals < 0 || staticEquals < 0) return null;
        ulong entry = reg.Entries[staticEquals];
        var physical = PhysicalMethods.Trace(image, entry, sorted);
        if (physical.Instructions.Length == 0) return null;
        var blocks = ControlFlow.Split(physical, entry, sorted.ToHashSet());
        var byStart = blocks.ToDictionary(b => b.Start);
        var abi = Abi.For(image.Format);
        var arg0Reg = abi.Argument(0, false).Register.GetFullRegister();
        var infoReg = abi.Argument(2, false).Register.GetFullRegister();
        var info = new InstructionInfoFactory();
        ulong relative = 16UL * metadata.Methods[virtualEquals].Slot;
        HashSet<ulong> candidates = [];

        var states = new Dictionary<ulong, (HashSet<Register> Recv, HashSet<Register> Klass, Dictionary<Register, ulong> Member)>
        {
            [entry] = ([arg0Reg], [], [])
        };
        (HashSet<Register> Recv, HashSet<Register> Klass, Dictionary<Register, ulong> Member) StepBlock(
            BasicBlock block,
            (HashSet<Register> Recv, HashSet<Register> Klass, Dictionary<Register, ulong> Member) input,
            HashSet<ulong>? collect)
        {
            var recv = new HashSet<Register>(input.Recv);
            var klass = new HashSet<Register>(input.Klass);
            var member = new Dictionary<Register, ulong>(input.Member);
            foreach (var op in block.Instructions)
            {
                if (collect != null && op.FlowControl is FlowControl.IndirectCall or FlowControl.IndirectBranch)
                {
                    ulong? disp = op.Op0Kind == OpKind.Register && member.TryGetValue(op.Op0Register.GetFullRegister(), out ulong d) ? d
                        : op.Op0Kind == OpKind.Memory && op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None && klass.Contains(op.MemoryBase.GetFullRegister()) ? op.MemoryDisplacement64
                        : null;
                    if (disp is ulong offset && (offset & 7) == 0 && offset >= relative &&
                        recv.Contains(arg0Reg) &&
                        member.TryGetValue(infoReg, out ulong miOffset) && miOffset == offset + 8)
                    {
                        ulong baseOff = offset - relative;
                        if (baseOff is >= 0x80 and <= 0x400) collect.Add(baseOff);
                    }
                }
                if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
                {
                    foreach (var v in abi.VolatileRegisters)
                    {
                        var r = v.GetFullRegister();
                        recv.Remove(r); klass.Remove(r); member.Remove(r);
                    }
                    continue;
                }
                bool isDstRecv = false, isDstKlass = false;
                ulong? dstMember = null;
                Register dst = Register.None;
                if (op.Code == Code.Mov_r64_rm64 && op.Op0Kind == OpKind.Register)
                {
                    dst = op.Op0Register.GetFullRegister();
                    if (op.Op1Kind == OpKind.Register)
                    {
                        var src = op.Op1Register.GetFullRegister();
                        isDstRecv = recv.Contains(src);
                        isDstKlass = klass.Contains(src);
                        if (member.TryGetValue(src, out ulong mOff)) dstMember = mOff;
                    }
                    else if (op.Op1Kind == OpKind.Memory && op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None && op.MemoryBase != Register.RSP)
                    {
                        var memBase = op.MemoryBase.GetFullRegister();
                        if (op.MemoryDisplacement64 == 0 && recv.Contains(memBase)) isDstKlass = true;
                        else if (klass.Contains(memBase)) dstMember = op.MemoryDisplacement64;
                    }
                }
                foreach (var u in info.GetInfo(op).GetUsedRegisters())
                {
                    if (u.Access is OpAccess.Read or OpAccess.CondRead) continue;
                    var r = u.Register.GetFullRegister();
                    recv.Remove(r); klass.Remove(r); member.Remove(r);
                }
                if (dst != Register.None)
                {
                    if (isDstRecv) recv.Add(dst);
                    if (isDstKlass) klass.Add(dst);
                    if (dstMember is ulong mo) member[dst] = mo;
                }
            }
            return (recv, klass, member);
        }

        Queue<ulong> work = new([entry]);
        while (work.TryDequeue(out ulong start))
        {
            if (!byStart.TryGetValue(start, out var block)) continue;
            var (recv, klass, member) = StepBlock(block, states[start], collect: null);
            foreach (var edge in block.Edges)
            {
                if (!byStart.ContainsKey(edge.Target)) continue;
                if (!states.TryGetValue(edge.Target, out var prev))
                {
                    states[edge.Target] = (new(recv), new(klass), new(member));
                    work.Enqueue(edge.Target);
                }
                else
                {
                    int c1 = prev.Recv.Count, c2 = prev.Klass.Count, c3 = prev.Member.Count;
                    prev.Recv.IntersectWith(recv);
                    prev.Klass.IntersectWith(klass);
                    foreach (var k in prev.Member.Keys.ToArray())
                        if (!member.TryGetValue(k, out ulong mv) || mv != prev.Member[k]) prev.Member.Remove(k);
                    if (prev.Recv.Count != c1 || prev.Klass.Count != c2 || prev.Member.Count != c3)
                        work.Enqueue(edge.Target);
                }
            }
        }
        foreach (var (start, state) in states)
            if (byStart.TryGetValue(start, out var block))
                StepBlock(block, state, candidates);
        return candidates.Count == 1 ? candidates.Single() : null;
    }
    readonly Lazy<ulong?> arrayNew = new(() => RuntimeExports.Entry(image, "il2cpp_array_new"));
    readonly Lazy<ulong?> arrayNewSpecific = new(() => RuntimeExports.Entry(image, "il2cpp_array_new_specific"));
    readonly Lazy<ulong?> assignable = new(() => RuntimeExports.Entry(image, "il2cpp_class_is_assignable_from"));
    readonly Lazy<ulong?> metadataInit = new(() => RuntimeExports.Entry(image, "il2cpp_codegen_initialize_runtime_metadata"));
    readonly Lazy<ulong?> objectNew = new(() => RuntimeExports.Entry(image, "il2cpp_object_new"));
    readonly Lazy<ulong?> raiseException = new(() => RuntimeExports.Entry(image, "il2cpp_raise_exception"));
    readonly Lazy<ulong?> valueBox = new(() => RuntimeExports.Entry(image, "il2cpp_value_box"));
    readonly Lazy<ulong?> writeBarrier = new(() => RuntimeExports.Entry(image, "il2cpp_gc_wbarrier_set_field"));
    readonly Lazy<ulong?> barrierMark = new(() => RuntimeExports.Entry(image, "il2cpp_gc_wbarrier_set_field") is ulong wb ? RuntimeExports.BarrierMark(image, wb, reg.Entries.Concat(reg.SpecEntries).Where(e => e != 0).Distinct().Order().ToArray()) : null);
    readonly Lazy<ulong?> innerObjectNew = new(() => RuntimeExports.Entry(image, "il2cpp_object_new") is ulong on ? RuntimeExports.InnerObjectNew(image, on, reg.Entries.Concat(reg.SpecEntries).Where(e => e != 0).Distinct().Order().ToArray()) : null);
    readonly Lazy<ulong?> innerArrayNew = new(() => RuntimeExports.Entry(image, "il2cpp_array_new") is ulong an ? RuntimeExports.InnerObjectNew(image, an, reg.Entries.Concat(reg.SpecEntries).Where(e => e != 0).Distinct().Order().ToArray()) : null);
    readonly Lazy<ulong?> innerArrayNewSpecific = new(() => RuntimeExports.Entry(image, "il2cpp_array_new_specific") is ulong ans ? RuntimeExports.InnerObjectNew(image, ans, reg.Entries.Concat(reg.SpecEntries).Where(e => e != 0).Distinct().Order().ToArray()) : null);
    readonly Lazy<ulong?> innerRaise = new(() => RuntimeExports.Entry(image, "il2cpp_raise_exception") is ulong re ? RuntimeExports.InnerRaise(image, re, reg.Entries.Concat(reg.SpecEntries).Where(e => e != 0).Distinct().Order().ToArray()) : null);
    readonly Dictionary<ulong, bool> raiseWrapperCache = [];
    readonly Dictionary<ulong, bool> registerOnlyHelperCache = [];
    HashSet<ulong>? resolvedRegisterHelpers;
    bool IsBarrierMarkTarget(ulong target) => barrierMark.Value is ulong m && RuntimeExports.ForwardsTo(image, target, m, sorted);
    bool IsWriteBarrierOrMarkTarget(ulong target) => IsWriteBarrierTarget(target) || IsBarrierMarkTarget(target);
    bool IsObjectNewTarget(ulong target) =>
        MatchesHelperExport(target, objectNew.Value) ||
        innerObjectNew.Value is ulong inn && RuntimeExports.ForwardsTo(image, target, inn, sorted);
    bool IsArrayNewTarget(ulong target, out bool specific)
    {
        if (MatchesHelperExport(target, arrayNew.Value) || innerArrayNew.Value is ulong inn && RuntimeExports.ForwardsTo(image, target, inn, sorted))
        {
            specific = false;
            return true;
        }
        if (MatchesHelperExport(target, arrayNewSpecific.Value) || innerArrayNewSpecific.Value is ulong inns &&
            (RuntimeExports.ForwardsTo(image, target, inns, sorted) || Abi.For(image.Format) is Win64 &&
             RuntimeExports.Instructions(image, target, sorted, limit: 2) is [
                 { Mnemonic: Mnemonic.Mov, Op0Register: Register.EDX, Op1Register: Register.EDX },
                 { FlowControl: FlowControl.UnconditionalBranch } jump] && RuntimeExports.ForwardsTo(image, jump.NearBranchTarget, inns, sorted)))
        {
            specific = true;
            return true;
        }
        specific = false;
        return false;
    }
    bool IsRaiseExceptionTarget(ulong target)
    {
        if (raiseWrapperCache.TryGetValue(target, out bool cached)) return cached;
        return raiseWrapperCache[target] = RuntimeExports.IsRaiseExceptionWrapper(image, target, raiseException.Value, innerRaise.Value, sorted);
    }
    bool IsMetadataInitTarget(ulong target) =>
        RuntimeExports.ForwardsTo(image, target, metadataInit.Value, sorted) || IsMetadataSlotResolver(target);

    (string Label, FrameValue? Result)? ResolveRuntimeHelper(ulong site, ulong target, CallFrame frame, IAbiLowering abi)
    {
        if (entries.Contains(target)) return null;
        if (IsWriteBarrierTarget(target))
        {
            string detail = frame.Argument(abi, 1, false) is { Kind: "field address" } fld ? $"({fld.Origin}.{fld.Text})" : "";
            return ($"helper il2cpp_gc_wbarrier_set_field{detail}", null);
        }
        if (IsBarrierMarkTarget(target))
        {
            string detail = frame.Argument(abi, 0, false) is { Kind: "field address" } fld ? $"({fld.Origin}.{fld.Text})" : "";
            return ($"helper il2cpp_gc_wbarrier_mark{detail}", null);
        }
        if (IsObjectNewTarget(target))
        {
            if (frame.Argument(abi, 0, false) is { Kind: "type", Text.Length: > 0 } typeArg)
                return ($"helper il2cpp_object_new({typeArg.Text})", new FrameValue("receiver", typeArg.Text, Origin: $"new:{site:X}"));
            return ("helper il2cpp_object_new", null);
        }
        if (IsArrayNewTarget(target, out bool specific))
        {
            string helperName = specific ? "il2cpp_array_new_specific" : "il2cpp_array_new";
            if (frame.Argument(abi, 0, false) is { Kind: "type", Text.Length: > 0 } typeArg)
            {
                string arrayType = specific || typeArg.Text.EndsWith("[]", StringComparison.Ordinal) ? typeArg.Text : typeArg.Text + "[]";
                var length = frame.Argument(abi, 1, false);
                string len = length is { Kind: "integer" } ? $", {length.Text}" : "";
                return ($"helper {helperName}({typeArg.Text}{len})", new FrameValue("receiver", arrayType, Origin: $"new:{site:X}")
                {
                    ArrayLength = length is { Kind: "integer", Bits: <= int.MaxValue } ? (int)length.Bits : null
                });
            }
            return ($"helper {helperName}", null);
        }
        if ((exceptions ??= new(image, sorted)).NullThrow(target))
            return ("helper il2cpp_raise_null_reference_exception", null);
        if (exceptions.BoundsThrow(target))
            return ("helper il2cpp_raise_index_out_of_range_exception", null);
        if (IsRaiseExceptionTarget(target))
        {
            string detail = frame.Argument(abi, 0, false) is { Kind: "receiver", Text.Length: > 0 } exc ? $"({exc.Text})" : "";
            return ($"helper il2cpp_raise_exception{detail}", null);
        }
        if (MatchesHelperExport(target, classInit.Value))
        {
            string detail = frame.Argument(abi, 0, false) is { Kind: "type", Text.Length: > 0 } cls ? $"({cls.Text})" : "";
            return ($"helper il2cpp_runtime_class_init{detail}", null);
        }
        if (IsMetadataInitTarget(target))
        {
            if (frame.Argument(abi, 0, false) is { Kind: "slot address" } slotArg)
            {
                int kind = (int)(slotArg.Bits >> 32);
                uint idx = (uint)(slotArg.Bits & 0xFFFFFFFF);
                string valKind = CallFrame.UsageKind(kind);
                string display = kind == 5 ? FormatText(slotArg.Text) : slotArg.Text;
                return ($"helper il2cpp_metadata_init({display})", new FrameValue(valKind, slotArg.Text, idx));
            }
            return ("helper il2cpp_metadata_init", null);
        }
        return null;
    }

    bool IsRegisterOnlyRuntimeHelper(ulong target)
    {
        if (entries.Contains(target)) return false;
        if (!registerOnlyHelperCache.TryGetValue(target, out bool ok))
        {
            resolvedRegisterHelpers ??= new[] { writeBarrier.Value, barrierMark.Value, valueBox.Value, classInit.Value, objectNew.Value, innerObjectNew.Value, metadataInit.Value, arrayNew.Value, innerArrayNew.Value, arrayNewSpecific.Value, innerArrayNewSpecific.Value, assignable.Value }
                .OfType<ulong>()
                .SelectMany(e => new[] { e, RuntimeExports.ResolveThunk(image, e, sorted) })
                .ToHashSet();
            ulong resolved = RuntimeExports.ResolveThunk(image, target, sorted);
            ok = resolvedRegisterHelpers.Contains(target) || resolvedRegisterHelpers.Contains(resolved) ||
                 IsBarrierMarkTarget(target) || IsMetadataSlotResolver(target) ||
                 RuntimeExports.UsesNoCallerStackArgs(image, resolved, sorted);
            registerOnlyHelperCache[target] = ok;
        }
        return ok;
    }
    bool IsKnownRuntimeSwitchHelper(ulong target)
    {
        if (entries.Contains(target)) return false;
        resolvedRegisterHelpers ??= new[] { writeBarrier.Value, barrierMark.Value, valueBox.Value, classInit.Value, objectNew.Value, innerObjectNew.Value, metadataInit.Value, arrayNew.Value, innerArrayNew.Value, arrayNewSpecific.Value, innerArrayNewSpecific.Value, assignable.Value }
            .OfType<ulong>()
            .SelectMany(e => new[] { e, RuntimeExports.ResolveThunk(image, e, sorted) })
            .ToHashSet();
        ulong resolved = RuntimeExports.ResolveThunk(image, target, sorted);
        return resolvedRegisterHelpers.Contains(target) || resolvedRegisterHelpers.Contains(resolved) ||
            IsBarrierMarkTarget(target) || ResolvesTypes(target) || ResolvesTypes(resolved) || IsMetadataSlotResolver(target);
    }

    readonly Dictionary<ulong, bool> knownRuntimeHelperCache = [];
    HashSet<ulong>? extraRuntimeHelpers;
    bool IsKnownRuntimeHelper(ulong target)
    {
        if (entries.Contains(target)) return false;
        if (!knownRuntimeHelperCache.TryGetValue(target, out bool ok))
        {
            if (IsKnownRuntimeSwitchHelper(target) || RuntimeExports.ForwardsTo(image, target, metadataInit.Value, sorted) ||
                IsObjectNewTarget(target) || IsArrayNewTarget(target, out _) || IsRaiseExceptionTarget(target))
                ok = true;
            else
            {
                extraRuntimeHelpers ??= new[]
                {
                    "il2cpp_codegen_raise_null_reference_exception",
                    "il2cpp_raise_exception",
                    "il2cpp_exception_from_name_msg",
                    "il2cpp_get_corlib",
                    "il2cpp_class_from_name",
                    "il2cpp_codegen_marshal_store_last_error",
                    "il2cpp_string_new",
                    "il2cpp_string_new_len",
                    "il2cpp_string_new_utf16",
                    "il2cpp_array_new_specific",
                    "il2cpp_class_from_il2cpp_type",
                    "il2cpp_type_get_object",
                }.Select(name => RuntimeExports.Entry(image, name))
                    .OfType<ulong>()
                    .SelectMany(e => new[] { e, RuntimeExports.ResolveThunk(image, e, sorted) })
                    .ToHashSet();
                ulong resolved = RuntimeExports.ResolveThunk(image, target, sorted);
                ok = extraRuntimeHelpers.Contains(target) || extraRuntimeHelpers.Contains(resolved) ||
                    (exceptions ??= new(image, sorted)).NullThrow(target) || exceptions.BoundsThrow(target);
            }
            knownRuntimeHelperCache[target] = ok;
        }
        return ok;
    }

    bool IsWriteBarrierTarget(ulong target)
    {
        if (writeBarrier.Value is not ulong wb) return false;
        ulong resolvedTarget = RuntimeExports.ResolveThunk(image, target, sorted);
        ulong resolvedWb = RuntimeExports.ResolveThunk(image, wb, sorted);
        return target == wb || target == resolvedWb || resolvedTarget == wb || resolvedTarget == resolvedWb;
    }

    readonly Dictionary<ulong, bool> typeResolvers = [];
    bool ResolvesTypes(ulong helper)
    {
        if (!typeResolvers.TryGetValue(helper, out bool result))
            typeResolvers.Add(helper, result = RuntimeExports.ResolvesTypeSlot(image, helper, sorted, reg.Types));
        return result;
    }

    ExceptionExports? exceptions;
    bool TriggersClassInit(Usage slot, Instruction use)
    {
        if (!owners.TryGetValue(slot.Value, out int owner) || types.StorageSignature(slot.Index)?.Definition != owner ||
            metadata.Types[owner] is not { Container: < 0 } type ||
            ((TypeAttributes)type.Flags & TypeAttributes.BeforeFieldInit) != 0 || (type.Bits & 8) == 0) return false;
        if (use.FlowControl == FlowControl.Next)
            return types.FieldAt(owner, use.MemoryDisplacement64, true) != null;
        return targets[use.NearBranchTarget].Take(2).ToArray() is [{ Spec: < 0 } target] &&
            metadata.Methods[target.Method] is { Container: < 0 } row && row.Owner == owner && row.Name != ".cctor" &&
            ((MethodAttributes)row.Flags & MethodAttributes.Static) != 0;
    }

    readonly Lazy<ulong?> classInit = new(() => RuntimeExports.Entry(image, "il2cpp_runtime_class_init"));

    public bool HasGeneratedChildren(int index) => generated.Contains((metadata.Methods[index].Owner,metadata.Methods[index].Name));

    static string Key(Metadata metadata, int m) => $"{metadata.Images[metadata.TypeImages[metadata.Methods[m].Owner]].Name}!0x{metadata.Methods[m].Token:X8}";
    public static string? Immediate(string type, ulong bits, int width) => (type, width) switch
    {
        ("System.Single", 4) => BitConverter.Int32BitsToSingle((int)bits).ToString("R", CultureInfo.InvariantCulture) + "f",
        ("System.Double", 8) => BitConverter.Int64BitsToDouble((long)bits).ToString("R", CultureInfo.InvariantCulture) + "d",
        ("System.Int32", 4) => ((int)bits).ToString(CultureInfo.InvariantCulture),
        ("System.Int16", 2) => ((short)bits).ToString(CultureInfo.InvariantCulture),
        ("System.SByte", 1) => ((sbyte)bits).ToString(CultureInfo.InvariantCulture),
        ("System.Int64", 8) => ((long)bits).ToString(CultureInfo.InvariantCulture),
        ("System.Boolean", 1) when bits <= 1 => bits == 0 ? "false" : "true",
        ("System.UInt64", 8) => bits.ToString(CultureInfo.InvariantCulture),
        ("System.UInt32", 4) => ((uint)bits).ToString(CultureInfo.InvariantCulture),
        ("System.UInt16", 2) => ((ushort)bits).ToString(CultureInfo.InvariantCulture),
        ("System.Byte", 1) => ((byte)bits).ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    internal static bool GuardProtectsTrap(ulong entry, (ulong From, ulong To) guard, BasicBlock trapBlock, ulong trapSite,
        ILookup<ulong, BasicBlock> predecessors, Func<Instruction, bool> mayMutate)
    {
        if (trapBlock.Instructions.TakeWhile(i => i.IP != trapSite).Any(mayMutate)) return false;
        // Only the first visit stops at the trap. A back-edge crosses the entire previous iteration.
        HashSet<ulong> seen = [];
        Stack<ulong> pending = new([trapBlock.Start]);
        bool crossed = false;
        while (pending.TryPop(out ulong start))
        {
            if (start == entry) return false;
            foreach (var parent in predecessors[start])
            {
                if ((parent.Start, start) == guard) crossed = true;
                else if (seen.Add(parent.Start))
                {
                    if (parent.Instructions.Any(mayMutate)) return false;
                    pending.Push(parent.Start);
                }
            }
        }
        return crossed;
    }

    internal static NullBranch[] LiveNullBranches(List<NullBranch> branches, HashSet<ulong> live) =>
        [.. branches.Where(b => live.Contains(b.Site)).Distinct()];

    public static MethodContract[] Extract(IBinaryImage image, Metadata metadata, Registration reg, RuntimeTypes types, string key, bool resolveGenericSpecialization = false) =>
        new Slice(image, metadata, reg, types).Extract(key, resolveGenericSpecialization);

    public bool Contains(string key) => indices.ContainsKey(key);

    public MethodContract[] Extract(string key, bool resolveGenericSpecialization = false, bool evidence = false)
    {
        if (!indices.TryGetValue(key, out int index)) throw new InvalidDataException($"Unknown method key: {key}.");
        List<MethodContract> contracts = [];
        void Body(int m)
        {
            var method = metadata.Methods[m];
            var identity = new BodyIdentity(metadata.Images[metadata.TypeImages[method.Owner]].Name, types.Name(method.Owner), method.Token, method.Container < 0 ? 0 : metadata.Containers[method.Container].Parameters.Count, m == index ? null : key);
            ulong entry = reg.Entries[m];
            GenericSpecialization? specialization = null;
            MethodSignature? closedSig = null;
            if (entry == 0 && resolveGenericSpecialization && ResolveSharedGenericSpec(m) is int specIndex)
            {
                var signature = Signature(m, specIndex);
                entry = reg.SpecEntries[specIndex];
                specialization = new(signature.ToString(), entry, specIndex);
                if (evidence) closedSig = signature;
            }
            if (entry == 0)
            {
                contracts.Add(new(Key(metadata, m), types.Method(m), 0, identity) { Unknowns = [new(0, "no native entry")] });
                return;
            }
            var physical = TraceEntry(entry);
            var import = specialization == null ? types.PInvoke(m, physical) : null;
            var rawBlocks = ControlFlow.Split(physical, entry, entries, IsWriteBarrierOrMarkTarget);
            var blocks = rawBlocks.ToArray();
            SparseSwitch.Annotate(blocks);
            List<LiteralUse> literals = [];
            List<FieldAccess> fields = [];
            List<ScalarMember> members = [];
            var abi = Abi.For(image.Format);
            bool range = abi is Win64 && physical.Instructions.Count(i =>
                i.Mnemonic is Mnemonic.Comiss or Mnemonic.Comisd or Mnemonic.Ucomiss or Mnemonic.Ucomisd) >= 2;
            List<ReturnSite> returns = [];
            List<SlotUse> usages = [];
            List<SlotUse> slotAddresses = [];
            List<VectorUse> vectors = [];
            List<ScalarOperation> scalarOperations = [];
            List<ArrayIndexLoad> arrayIndexLoads = [];
            List<ulong> absoluteValues = [];
            Dictionary<ulong, BoolOperands> signedMasks = [];
            List<NumericTest> maskTests = [];
            Dictionary<ulong, BoolOperands> floatOperands = [];
            List<NumericTest> floatBranches = [];
            BoolOperands? bitTestReturn = null;
            bool BoolParameter(FrameValue value) => value.Kind == "parameter" && value.Text.StartsWith("arg", StringComparison.Ordinal) && int.TryParse(value.Text.AsSpan(3), out int index) && (uint)index < method.Parameters.Count && types.Type(metadata.Parameters[method.Parameters.Start + index].Type) == "System.Boolean";
            List<Obligation> unknowns = [];
            if (import?.SetLastError == null && ((MethodAttributes)method.Flags & MethodAttributes.PinvokeImpl) != 0)
                unknowns.Add(new(entry, "P/Invoke metadata is unresolved"));
            List<Predicate> predicates = [];
            List<FieldTest> tests = [];
            List<FloatThresholdCompare> thresholdCompares = [];
            HashSet<ulong> signNegationSites32 = [];
            HashSet<ulong> signNegationSites64 = [];
            Dictionary<ulong, (string Key, string StorageType)> fieldKeyByReadSite = [];
            Dictionary<ulong, CompareDirectionParity.RawCompare> rawNumericCompares = [];
            List<(ArithmeticOp Op, Register DstReg)> rawArithmeticOps = [];
            Dictionary<ulong, (FrameValue Field, string? Constant, bool Reversed)> floatTests = [];
            Dictionary<ulong, (string LeftSource, string LeftAxis, string RightSource, string RightAxis)> vectorCompares = [];
            List<(ulong Site, (string LeftSource, string LeftAxis, string RightSource, string RightAxis) Cmp, string Relation, Register Dest)> vectorSetccs = [];
            List<(ulong Site, (string LeftSource, string LeftAxis, string RightSource, string RightAxis) Cmp, string Relation, ulong Taken, ulong Fallthrough)> vectorBranches = [];
            HashSet<ulong> receiverTests = [];
            Dictionary<ulong, int> arrayTests = [];
            var info = new InstructionInfoFactory();
            foreach (var block in blocks)
            {
                foreach (var i in block.Instructions)
                {
                    if (i.Code == Code.Mov_r64_rm64 && i.IsIPRelativeMemoryOperand && types.Slot(i.IPRelativeMemoryAddress) is { } usage) usages.Add(new(i.IP, usage));
                    else if (i.Code == Code.Lea_r64_m && i.IsIPRelativeMemoryOperand && types.Slot(i.IPRelativeMemoryAddress) is { } leaUsage) slotAddresses.Add(new(i.IP, leaUsage));
                    if (i.Mnemonic is Mnemonic.Andps or Mnemonic.Andpd && i.IsIPRelativeMemoryOperand && i.SegmentPrefix == Register.None)
                    {
                        try
                        {
                            var mask = image.Read(i.IPRelativeMemoryAddress, 16, SectionCharacteristics.MemRead, true);
                            if (IsAbsoluteMask(i.Mnemonic, mask)) absoluteValues.Add(i.IP);
                        }
                        catch (InvalidDataException) { unknowns.Add(new(i.IP, "unreadable packed mask")); }
                    }
                    if (i.Mnemonic is Mnemonic.Xorps or Mnemonic.Xorpd && i.IsIPRelativeMemoryOperand && i.SegmentPrefix == Register.None)
                    {
                        try
                        {
                            var mask = image.Read(i.IPRelativeMemoryAddress, 16, SectionCharacteristics.MemRead, true);
                            if (IsSignMask32(mask)) signNegationSites32.Add(i.IP);
                            if (IsSignMask64(mask)) signNegationSites64.Add(i.IP);
                        }
                        catch (InvalidDataException) { }
                    }
                    int width = i.MemorySize.GetSize();
                    if (i.Mnemonic is Mnemonic.Movsd or Mnemonic.Addsd or Mnemonic.Subsd or Mnemonic.Mulsd or Mnemonic.Divsd or Mnemonic.Movss or Mnemonic.Addss or Mnemonic.Subss or Mnemonic.Mulss or Mnemonic.Divss or Mnemonic.Minss or Mnemonic.Maxss or Mnemonic.Ucomiss or Mnemonic.Ucomisd or Mnemonic.Comiss or Mnemonic.Comisd && i.Op1Kind == OpKind.Memory && i.IsIPRelativeMemoryOperand && i.SegmentPrefix == Register.None && width is 4 or 8)
                    {
                        try
                        {
                            var data = image.Read(i.IPRelativeMemoryAddress, width, SectionCharacteristics.MemRead, true);
                            ulong bits = width == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt64LittleEndian(data);
                            literals.Add(new(i.IP, width, bits, Immediate(width == 4 ? "System.Single" : "System.Double", bits, width)!));
                        }
                        catch (InvalidDataException) { unknowns.Add(new(i.IP, "unreadable scalar literal")); }
                    }

                }
            }
            var firstArgReg = abi.Argument(0, false).Register;
            (Register, int)[] CallInputs(Instruction op)
            {
                if (abi is not Win64) return [.. abi.VolatileRegisters.Select(r => (r, 8))];
                if (op.FlowControl == FlowControl.IndirectCall) return Win64Inputs;
                ulong target = op.NearBranchTarget;
                if (!targets.Contains(target))
                {
                    exceptions ??= new(image, sorted);
                    if (exceptions.NullThrow(target) || exceptions.BoundsThrow(target)) return [];
                    if (MatchesHelperExport(target, classInit.Value) || IsBarrierMarkTarget(target) || IsObjectNewTarget(target) ||
                        MatchesHelperExport(target, metadataInit.Value) || ResolvesTypes(target) || IsMetadataSlotResolver(target, project: true))
                        return [(firstArgReg, 8)];
                    if (IsArrayNewTarget(target, out _) || MatchesHelperExport(target, assignable.Value) || MatchesHelperExport(target, valueBox.Value))
                        return [(Register.RCX, 8), (Register.RDX, 8)];
                    if (IsWriteBarrierTarget(target)) return [(Register.RCX, 8), (Register.RDX, 8), (Register.R8, 8)];
                    return Win64Inputs;
                }
                if (image.Read(target, 1, SectionCharacteristics.MemExecute)[0] == 0xc3) return [];
                Dictionary<Register, int> inputs = [];
                foreach (var t in targets[target])
                {
                    var row = metadata.Methods[t.Method];
                    var sig = types.Signature(t.Method, t.ClassInstance, t.MethodInstance);
                    var cursor = new AbiCursor(abi);
                    void Add(ParamClass kind = ParamClass.Integer, int width = 8)
                    {
                        var register = cursor.Next(kind).Location.Register.GetFullRegister();
                        if (register != Register.None) inputs[register] = Math.Max(inputs.GetValueOrDefault(register), width);
                    }
                    if (CallAnalysis.NeedsBuffer(metadata, types, owners, t.Method, sig) != false) Add();
                    if ((row.Flags & 16) == 0) Add();
                    foreach (var parameter in sig.Parameters)
                        Add(parameter is "System.Single" or "System.Double" ? ParamClass.Float : ParamClass.Integer, RuntimeGuards.ValueWidth(parameter));
                    if (t.Spec >= 0 || row.Container >= 0) Add();
                }
                return [.. inputs.Select(p => (p.Key, p.Value))];
            }
            var init = RuntimeGuards.Find(blocks, physical.Handler, a => !entries.Contains(a), types.Slot, _ => false, classInit.Value,
                forwardsToClassInit: a => MatchesHelperExport(a, classInit.Value), receiver: firstArgReg, staticFieldsOffset: abi is Win64 ? staticFields.Value : null, classUse: TriggersClassInit)
                .Where(g => RuntimeGuards.MetadataContinuation(blocks, g.UserPath, types.Type(method.Result), abi, CallInputs,
                    g.PreservedRegister == Register.None ? null : [g.PreservedRegister])).ToList();
            var metadataGuards = RuntimeGuards.MetadataGuards(blocks, image.IsWritableFlag, a => types.Slot(a) != null, a => !entries.Contains(a)).ToArray();
            foreach (var guard in metadataGuards)
            {
                if (!physical.Handler && guard.TaggedSlots && guard.Slots.All(a => image.IsWritableFlag(a) && image.IsWritableFlag(a + 7)) &&
                    (MatchesHelperExport(guard.Helper, metadataInit.Value) || abi is Win64 && IsMetadataSlotResolver(guard.Helper, project: true) ||
                     ResolvesTypes(guard.Helper) && guard.Slots.All(a => types.Slot(a)?.Kind == 2)) &&
                    RuntimeGuards.MetadataContinuation(blocks, guard.Projection.UserPath, types.Type(method.Result), abi, CallInputs))
                    init.Add(guard.Projection);
                else
                    foreach (ulong site in guard.Calls) unknowns.Add(new(site, "prove the metadata initialization helper and its effects"));
            }
            var initProjected = RuntimeGuards.Project(blocks, [.. init], entry);
            HashSet<ulong> staticLoads = [];
            var branches = blocks.Where(b => b.Instructions[^1].FlowControl == FlowControl.ConditionalBranch).ToDictionary(b => b.Instructions[^1].IP, b => b.Edges);
            var nullTrapBlocks = blocks.Where(b => RuntimeGuards.IsNullTrapBlock(b, a => !entries.Contains(a), firstArgReg, forwardsToNullThrow: a => (exceptions ??= new(image, sorted)).NullThrow(a))).Select(b => b.Start).ToHashSet();
            Dictionary<ulong, string?> nullTestOrigins = [];
            Dictionary<ulong, string?> memoryNullTestOrigins = [];
            List<NullTrapCheck> nullTraps = [];
            List<NullBranch> nullBranches = [];
            static bool TrackedNullOrigin(string origin) => origin.StartsWith("arg", StringComparison.Ordinal) || origin.StartsWith("this.", StringComparison.Ordinal);
            var literalBySite = literals.ToDictionary(l => l.Site);
            var literalSites = literals.Select(l => l.Site).ToHashSet();
            Dictionary<ulong, (long Address, uint Bits)> stackImm32BySite = [];
            Dictionary<ulong, (long Address, int Width)> stackWritesBySite = [];
            void RecordInlineFloatLiteral(ulong site, uint bits)
            {
                if (!literalSites.Add(site)) return;
                float decoded = BitConverter.UInt32BitsToSingle(bits);
                if (!float.IsFinite(decoded) || decoded != 0f && !float.IsNormal(decoded)) return;
                literals.Add(new(site, 4, bits, Immediate("System.Single", bits, 4)!));
            }
            var blockStarts = blocks.Select(b => b.Start).ToHashSet();
            Dictionary<ulong, Dictionary<Register, int>> blockEntryInts = [];
            List<(ulong Site, string Origin, string DelegateType)> rawDelegateInvokes = [];
            string Storage(string type) => EnumOwner(type) is int owner && metadata.Types[owner].Element >= 0
                ? types.Type(metadata.Types[owner].Element) : type;

            FrameValue? ComparisonValue(CallFrame frame, Register register)
            {
                var value = frame.Value(register);
                if (value is { Kind: "parameter" } && value.Text.StartsWith("arg", StringComparison.Ordinal) &&
                    int.TryParse(value.Text.AsSpan(3), out int p) && (uint)p < method.Parameters.Count)
                {
                    string type = closedSig?.Parameters[p] ?? types.Type(metadata.Parameters[method.Parameters.Start + p].Type);
                    if (register.GetSize() < RuntimeGuards.ValueWidth(Storage(type))) return null;
                }
                return value;
            }

            Dictionary<ulong, (FrameValue?, FrameValue?)>? comparisons = null;
            Dictionary<ulong, BitCondition> bitConditions = [];
            List<ArrayElement> initializers = [];
            var calls = CallAnalysis.Analyze(metadata, types, reg, m, initProjected, literalBySite, targets, owners, InterfaceMethods, (i, frame) =>
            {
                if (i.Code == Code.Mov_r64_rm64 && i.Op1Kind == OpKind.Memory && i.MemoryIndex == Register.None &&
                    i.SegmentPrefix == Register.None && i.MemoryDisplacement64 == staticFields.Value && frame.Value(i.MemoryBase)?.Kind == "type")
                    staticLoads.Add(i.IP);
                if (blockStarts.Contains(i.IP) && !blockEntryInts.ContainsKey(i.IP))
                {
                    Dictionary<Register, int> ints = [];
                    foreach (var r in GeneralRegisters)
                        if (frame.Value(r) is { Kind: "integer" } iv)
                            ints[r] = unchecked((int)iv.Bits);
                    blockEntryInts[i.IP] = ints;
                }
                if (i.Mnemonic is Mnemonic.Addss or Mnemonic.Addsd or Mnemonic.Subss or Mnemonic.Subsd or Mnemonic.Mulss or Mnemonic.Mulsd or Mnemonic.Divss or Mnemonic.Divsd && frame.Value(i.Op0Register) is { Kind: "parameter" or "scalar field" } lhs)
                {
                    string operand = lhs.Kind == "parameter" ? lhs.Text : lhs.Origin;
                    string operation = i.Mnemonic.ToString()[..3].ToLowerInvariant();
                    int width = i.Mnemonic is Mnemonic.Addss or Mnemonic.Subss or Mnemonic.Mulss or Mnemonic.Divss ? 4 : 8;
                    if (literalBySite.TryGetValue(i.IP, out var constant)) scalarOperations.Add(new(i.IP, operation, operand, width, constant.Bits));
                    else if (i.Op1Kind == OpKind.Register && frame.Value(i.Op1Register) is { } rhs)
                    {
                        if (rhs.Kind == "scalar") scalarOperations.Add(new(i.IP, operation, operand, width, rhs.Bits) { LiteralSite = rhs.LiteralSite });
                        else if (rhs.Kind is "parameter" or "scalar field") scalarOperations.Add(new(i.IP, operation, operand, width, 0) { RightOperand = rhs.Kind == "parameter" ? rhs.Text : rhs.Origin });
                    }
                }
                if (blocks is [{ Instructions: [var test, var set, var ret] }] && i.IP == test.IP && test.Code == Code.Test_rm8_r8 && test.Op0Kind == OpKind.Register && set.Code == Code.Setne_rm8 && set.Op0Register == Register.AL && ret.FlowControl == FlowControl.Return && types.Type(method.Result) == "System.Boolean" && test.Op0Register is not (Register.AH or Register.BH or Register.CH or Register.DH) && test.Op1Register is not (Register.AH or Register.BH or Register.CH or Register.DH) && frame.Value(test.Op0Register) is { } left && frame.Value(test.Op1Register) is { } right && BoolParameter(left) && BoolParameter(right) && left.Text != right.Text)
                    bitTestReturn = new(left.Text, right.Text);
                if (i.Mnemonic == Mnemonic.Test && i.Op0Kind is OpKind.Register or OpKind.Memory)
                {
                    int width = i.Op0Kind == OpKind.Register ? i.Op0Register.GetSize() : i.MemorySize.GetSize();
                    string storage = width == 4 ? "System.Int32" : "System.Int64";
                    string? SignedOperand(int n)
                    {
                        if (i.GetOpKind(n) == OpKind.Memory && i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None &&
                            frame.Value(i.MemoryBase) is { Kind: "receiver" } receiver && owners.TryGetValue(receiver.Text, out int owner) &&
                            metadata.Types[owner].Container < 0 && types.FieldAt(owner, i.MemoryDisplacement64, false) is { } field &&
                            types.StorageType(field.Type) == storage) return receiver.Origin + "." + field.Name;
                        if (i.GetOpKind(n) is OpKind.Immediate32 or OpKind.Immediate32to64)
                        {
                            long signed = width == 4 ? unchecked((int)i.GetImmediate(n)) : unchecked((long)i.GetImmediate(n));
                            return signed < 0 ? signed.ToString(CultureInfo.InvariantCulture) : null;
                        }
                        if (i.GetOpKind(n) != OpKind.Register) return null;
                        var value = frame.Value(i.GetOpRegister(n));
                        if (value is { Kind: "scalar field" } && value.Text == storage) return value.Origin;
                        if (value is { Kind: "parameter" } && value.Text.StartsWith("arg", StringComparison.Ordinal) &&
                            int.TryParse(value.Text.AsSpan(3), out int pos) && (uint)pos < method.Parameters.Count &&
                            types.StorageType(metadata.Parameters[method.Parameters.Start + pos].Type) == storage) return value.Text;
                        return null;
                    }
                    if (width is 4 or 8 && SignedOperand(0) is string x && SignedOperand(1) is string y && x != y)
                        signedMasks[i.IP] = new(x, y);
                }
                if (i.Mnemonic is Mnemonic.Setne or Mnemonic.Seta && i.Op0Register == Register.AL &&
                    frame.Flags is { } maskFlags && signedMasks.TryGetValue(maskFlags.IP, out var operands) &&
                    blocks is [{ Instructions: [.., var setter, { FlowControl: FlowControl.Return }] }] && setter.IP == i.IP &&
                    types.Type(method.Result) == "System.Boolean")
                    maskTests.Add(new(i.IP, operands.Left, operands.Right, 0));
                if (i.Mnemonic is Mnemonic.Ucomiss or Mnemonic.Ucomisd or Mnemonic.Comiss or Mnemonic.Comisd or Mnemonic.Minss or Mnemonic.Maxss)
                {
                    var a = frame.Value(i.Op0Register);
                    FrameValue? b = null;
                    if (i.Op1Kind == OpKind.Register)
                        b = frame.Value(i.Op1Register);
                    else if (i.Op1Kind == OpKind.Memory)
                    {
                        if (literalBySite.TryGetValue(i.IP, out var lit))
                            b = new("scalar", lit.Text, lit.Bits, LiteralSite: lit.Site);
                        else if (i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None)
                        {
                            var memBase = frame.Value(i.MemoryBase);
                            if (memBase is { Kind: "receiver" or "static fields" } cmpSrc &&
                                owners.TryGetValue(cmpSrc.Text, out int cmpDecl) && metadata.Types[cmpDecl].Container < 0)
                            {
                                if (types.FieldAt(cmpDecl, i.MemoryDisplacement64, cmpSrc.Kind == "static fields") is { } cmpFld &&
                                    types.Type(cmpFld.Type) is "System.Single" or "System.Double")
                                    b = new("scalar field", types.Type(cmpFld.Type), i.IP, cmpSrc.Origin + "." + cmpFld.Name);
                                else if (i.Mnemonic is Mnemonic.Ucomiss or Mnemonic.Comiss &&
                                    types.VectorComponentAt(cmpDecl, i.MemoryDisplacement64, cmpSrc.Kind == "static fields") is { } vec)
                                    b = new("vector axis", vec.Axis, i.IP, vec.FieldName == null ? cmpSrc.Origin : cmpSrc.Origin + "." + vec.FieldName);
                            }
                            else if (i.Mnemonic is Mnemonic.Ucomiss or Mnemonic.Comiss && memBase is { Kind: "parameter" } cmpParam &&
                                cmpParam.Text.StartsWith("arg", StringComparison.Ordinal) &&
                                int.TryParse(cmpParam.Text.AsSpan(3), out int cmpParamIdx) && (uint)cmpParamIdx < method.Parameters.Count &&
                                types.Type(metadata.Parameters[method.Parameters.Start + cmpParamIdx].Type) == "UnityEngine.Vector3" &&
                                i.MemoryDisplacement64 is 0 or 4 or 8)
                            {
                                b = new("vector axis", i.MemoryDisplacement64 switch { 0 => "x", 4 => "y", _ => "z" }, i.IP, cmpParam.Text);
                            }
                            if (b == null && i.Mnemonic is Mnemonic.Ucomiss or Mnemonic.Comiss)
                                b = frame.StackSlot(i);
                        }
                    }
                    if (NumericTestParity.Operand(a) is string first && NumericTestParity.Operand(b) is string second)
                    {
                        if (i.Mnemonic is Mnemonic.Minss or Mnemonic.Maxss)
                            scalarOperations.Add(new(i.IP, i.Mnemonic == Mnemonic.Minss ? "Min" : "Max", first, 4, 0) { RightOperand = second });
                        else floatOperands[i.IP] = new(first, second);
                    }
                    if (i.Mnemonic is Mnemonic.Ucomiss or Mnemonic.Comiss)
                    {
                        static (string Source, string Axis)? AsVectorOperand(FrameValue? v) => v switch
                        {
                            { Kind: "vector axis", Origin.Length: > 0 } => (v.Origin, v.Text),
                            { Kind: "vector xy", Origin.Length: > 0 } => (v.Origin, "x"),
                            { Kind: "scalar field", Origin.Length: > 0 } => (v.Origin, ""),
                            { Kind: "parameter", Text.Length: > 0 } => (v.Text, ""),
                            { Kind: "scalar", Text.Length: > 0 } => (v.Text, ""),
                            { Kind: "zero vector" } => ("0f", ""),
                            _ => null
                        };
                        if (AsVectorOperand(a) is { } va && AsVectorOperand(b) is { } vb && (va.Axis.Length != 0 || vb.Axis.Length != 0))
                            vectorCompares[i.IP] = (va.Source, va.Axis, vb.Source, vb.Axis);
                    }
                    bool Zero(FrameValue? v) => v is { Kind: "zero vector" } or { Kind: "scalar", Bits: 0 };
                    if (i.Op1Kind == OpKind.Register && i.Mnemonic is not (Mnemonic.Minss or Mnemonic.Maxss))
                    {
                        if (a is { Kind: "scalar field" }) floatTests[i.IP] = (a, Zero(b) ? "0" : null, false);
                        else if (b is { Kind: "scalar field" }) floatTests[i.IP] = (b, Zero(a) ? "0" : null, true);
                    }
                    var (fldOp, constOp) = a is { Kind: "scalar field" } && b is { Kind: "scalar" } ? (a, b)
                        : b is { Kind: "scalar field" } && a is { Kind: "scalar" } ? (b, a) : (null, null);
                    if (fldOp != null && constOp != null && i.Mnemonic is not (Mnemonic.Minss or Mnemonic.Maxss))
                    {
                        int cmpWidth = i.Mnemonic is Mnemonic.Ucomiss or Mnemonic.Comiss ? 4 : 8;
                        double cmpVal = cmpWidth == 4 ? BitConverter.UInt32BitsToSingle((uint)constOp.Bits) : BitConverter.UInt64BitsToDouble(constOp.Bits);
                        if (double.IsFinite(cmpVal) && cmpVal is not (0 or 1 or -1))
                            thresholdCompares.Add(new(i.IP, fldOp.Bits, fldOp.Origin, fldOp.Text, cmpWidth, constOp.Bits, constOp.Text));
                    }
                    if (i.Mnemonic is Mnemonic.Ucomiss or Mnemonic.Ucomisd or Mnemonic.Comiss or Mnemonic.Comisd)
                    {
                        int cmpWidth = i.Mnemonic is Mnemonic.Ucomiss or Mnemonic.Comiss ? 4 : 8;
                        var lhsOp = ToNativeFloatOperand(a, cmpWidth, null);
                        (string Key, string DeclField, string Storage)? memField = null;
                        if (i.Op1Kind == OpKind.Memory && i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None && !i.IsIPRelativeMemoryOperand)
                            memField = ResolveNativeMemField(i, frame);
                        var rhsOp = ToNativeFloatOperand(b, cmpWidth, memField);
                        rawNumericCompares[i.IP] = new(i.IP, lhsOp, rhsOp, IsFloat: true);
                    }
                }
                if (abi is Win64 && i.Mnemonic is Mnemonic.Test or Mnemonic.And &&
                    BitCondition.Native(i, frame.Value(i.Op0Register)) is { } condition)
                {
                    if (condition.Parameter is not string arg ||
                        int.TryParse(arg.AsSpan(3), out int slot) && (uint)slot < method.Parameters.Count &&
                        Storage(closedSig?.Parameters[slot] ?? types.Type(metadata.Parameters[method.Parameters.Start + slot].Type))
                            is "System.Int32" or "System.UInt32")
                        bitConditions[i.IP] = condition;
                }
                if (abi is Win64 && i.Code == Code.Mov_rm64_r64 && i.Op0Kind == OpKind.Memory &&
                    i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None &&
                    i.MemoryDisplacement64 is >= 32 and <= int.MaxValue && i.MemoryDisplacement64 % 8 == 0 &&
                    frame.Value(i.MemoryBase) is { Kind: "receiver", Text: "System.Object[]", Origin: var array } &&
                    array.StartsWith("new:", StringComparison.Ordinal) &&
                    ulong.TryParse(array.AsSpan(4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong arraySite))
                    initializers.Add(new(i.IP, arraySite, ((int)i.MemoryDisplacement64 - 32) / 8, frame.Value(i.Op1Register)));
                if (evidence && i.Mnemonic is Mnemonic.Cmp or Mnemonic.Test)
                    (comparisons ??= [])[i.IP] = (ComparisonValue(frame, i.Op0Register), ComparisonValue(frame, i.Op1Register));
                if (i.Mnemonic == Mnemonic.Cmp && i.OpCount == 2)
                {
                    RecordNativeIntCompare(i, frame);
                }
                else if (i.Mnemonic == Mnemonic.Test && i.Op0Kind == OpKind.Register && i.Op1Kind == OpKind.Register &&
                    i.Op0Register == i.Op1Register && i.Op0Register.GetSize() is 4 or 8)
                {
                    var testedVal = frame.Value(i.Op0Register);
                    if (testedVal?.Kind is not ("receiver" or "class" or "type" or "buffer" or "static fields" or "member"))
                    {
                        var tested = ToNativeIntOperand(testedVal, null);
                        if (tested.Kind is "field" or "param" || i.Op0Register.GetSize() == 4 && tested.Kind == "other")
                            rawNumericCompares[i.IP] = new(i.IP, tested, new("int-const", "", false, false, false, 0, 0, "0"), IsFloat: false);
                    }
                }
                RecordNativeArithmetic(i, frame);
                if (RuntimeGuards.IsNullTest(i, out var nullTestedReg))
                {
                    string? testedOrigin = frame.Value(nullTestedReg) is { Kind: "receiver", Origin.Length: > 0 } tested && TrackedNullOrigin(tested.Origin) ? tested.Origin : null;
                    if (!nullTestOrigins.TryGetValue(i.IP, out var prior)) nullTestOrigins[i.IP] = testedOrigin;
                    else if (prior != testedOrigin) nullTestOrigins[i.IP] = null;
                }
                else if (i.Mnemonic == Mnemonic.Cmp && i.Op0Kind == OpKind.Memory && i.MemorySize.GetSize() == 8 &&
                    i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None &&
                    (i.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to64 or OpKind.Immediate32to64 && i.GetImmediate(1) == 0 ||
                     i.Op1Kind == OpKind.Register && i.Op1Register.IsGPR64() && frame.Value(i.Op1Register) is { Kind: "integer", Bits: 0 }) &&
                    frame.Value(i.MemoryBase) is { Kind: "receiver" } cmpSource &&
                    owners.TryGetValue(cmpSource.Text, out int cmpDeclaring) && metadata.Types[cmpDeclaring].Container < 0 &&
                    types.FieldAt(cmpDeclaring, i.MemoryDisplacement64, false) is { } cmpField && types.IsReference(cmpField.Type))
                {
                    string cmpOrigin = cmpSource.Origin + "." + cmpField.Name;
                    string? testedOrigin = TrackedNullOrigin(cmpOrigin) ? cmpOrigin : null;
                    if (!memoryNullTestOrigins.TryGetValue(i.IP, out var prior)) memoryNullTestOrigins[i.IP] = testedOrigin;
                    else if (prior != testedOrigin) memoryNullTestOrigins[i.IP] = null;
                }
                if (branches.TryGetValue(i.IP, out var edges))
                {
                    var flags = frame.Flags;
                    if (flags is { } f && ((f.RflagsWritten | f.RflagsSet | f.RflagsCleared) & i.RflagsRead) != i.RflagsRead) flags = null;
                    bool isNullTrap = false;
                    if (flags is { } nf && i.Mnemonic is Mnemonic.Je or Mnemonic.Jne)
                    {
                        ulong nullTarget = i.Mnemonic == Mnemonic.Je ? i.NearBranchTarget : i.NextIP;
                        ulong nonNullTarget = i.Mnemonic == Mnemonic.Je ? i.NextIP : i.NearBranchTarget;
                        if (RuntimeGuards.IsNullTest(nf, out _))
                        {
                            isNullTrap = nullTrapBlocks.Contains(nullTarget);
                            if (nullTestOrigins.TryGetValue(nf.IP, out var testedOrigin) && testedOrigin != null)
                            {
                                if (isNullTrap) nullTraps.Add(new(i.IP, testedOrigin));
                                else nullBranches.Add(new(i.IP, testedOrigin, nullTarget, nonNullTarget));
                            }
                        }
                        else if (memoryNullTestOrigins.TryGetValue(nf.IP, out var memOrigin) && memOrigin != null)
                        {
                            isNullTrap = nullTrapBlocks.Contains(nullTarget);
                            if (isNullTrap) nullTraps.Add(new(i.IP, memOrigin));
                            else nullBranches.Add(new(i.IP, memOrigin, nullTarget, nonNullTarget));
                        }
                    }
                    string? flagParameter = flags is { Code: Code.Test_rm8_r8, Op0Kind: OpKind.Register } testArg &&
                        testArg.NextIP == i.IP && testArg.Op0Register == testArg.Op1Register &&
                        testArg.Op0Register is not (Register.AH or Register.BH or Register.CH or Register.DH) &&
                        frame.Value(testArg.Op0Register) is { } flagArg && BoolParameter(flagArg) ? flagArg.Text : null;
                    predicates.Add(new(i.IP, flags, i.Mnemonic, i.NearBranchTarget, i.NextIP, edges)
                    {
                        IsNullTrap = isNullTrap,
                        Bits = flags is { } sourceFlags ? bitConditions.GetValueOrDefault(sourceFlags.IP) : null,
                        BoolParameter = flagParameter
                    });
                    if (flags is { Mnemonic: Mnemonic.Cmp, Op0Kind: OpKind.Memory } idTest && i.Mnemonic is Mnemonic.Je or Mnemonic.Jne && idTest.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 && fields.FirstOrDefault(f => f.Site == idTest.IP && f.Access == OpAccess.Read) is { } idField && owners.TryGetValue(idField.Type, out int enumType) && (metadata.Types[enumType].Bits & 2) != 0 && idTest.GetImmediate(1) is >= 2 and <= 0x0fffffff)
                        tests.Add(new(i.IP, idTest.IP, idField.Receiver + "." + idField.Field, idField.Type, idTest.GetImmediate(1).ToString(System.Globalization.CultureInfo.InvariantCulture), i.Mnemonic == Mnemonic.Je ? 2 : 5));
                    if (flags is { } producer && signedMasks.TryGetValue(producer.IP, out var bits) && i.Mnemonic is Mnemonic.Jne or Mnemonic.Je)
                        maskTests.Add(new(i.IP, bits.Left, bits.Right, i.Mnemonic == Mnemonic.Jne ? 6 : 1));
                    if (flags is { } fp && floatOperands.TryGetValue(fp.IP, out var pair) &&
                        NumericTestParity.FloatOutcomes(i.Mnemonic) is int outcomes and not 0)
                        floatBranches.Add(new(i.IP, pair.Left, pair.Right, outcomes));
                    if (flags is { } compare && floatTests.TryGetValue(compare.IP, out var evidence))
                    {
                        int mask = NumericTestParity.FloatOutcomes(i.Mnemonic);
                        if (mask != 0) tests.Add(new(i.IP, evidence.Field.Bits, evidence.Field.Origin, evidence.Field.Text, evidence.Constant, evidence.Reversed ? FieldGuardParity.Reverse(mask) : mask));
                    }
                    if (flags is { } vCmp && vectorCompares.TryGetValue(vCmp.IP, out var vOperands))
                    {
                        string? rel = i.Mnemonic switch { Mnemonic.Ja => ">", Mnemonic.Jae => ">=", Mnemonic.Jb => "<", Mnemonic.Jbe => "<=", _ => null };
                        if (rel != null) vectorBranches.Add((i.IP, vOperands, rel, i.NearBranchTarget, i.NextIP));
                    }
                }
                if (i.Mnemonic is Mnemonic.Seta or Mnemonic.Setae or Mnemonic.Setb or Mnemonic.Setbe && i.Op0Kind == OpKind.Register &&
                    frame.Flags is { } setFlags && ((setFlags.RflagsWritten | setFlags.RflagsSet | setFlags.RflagsCleared) & i.RflagsRead) == i.RflagsRead &&
                    vectorCompares.TryGetValue(setFlags.IP, out var setOperands))
                {
                    string rel = i.Mnemonic switch { Mnemonic.Seta => ">", Mnemonic.Setae => ">=", Mnemonic.Setb => "<", _ => "<=" };
                    vectorSetccs.Add((i.IP, setOperands, rel, i.Op0Register));
                }
                if (i.Op1Kind == OpKind.Memory && i.Mnemonic is Mnemonic.Mov or Mnemonic.Movsx or Mnemonic.Movsxd or Mnemonic.Movzx or Mnemonic.Movss or Mnemonic.Movsd &&
                    i.MemoryBase != Register.None && i.MemoryIndex != Register.None &&
                    frame.Value(i.MemoryBase) is { Kind: "receiver", Origin.Length: > 0 } arrayBase && arrayBase.Text.EndsWith("[]", StringComparison.Ordinal))
                {
                    int scale = i.MemoryIndexScale;
                    int memSize = i.MemorySize.GetSize();
                    int expectedScale = arrayBase.Text[..^2] switch
                    {
                        "System.Boolean" or "System.Byte" or "System.SByte" => 1,
                        "System.Char" or "System.Int16" or "System.UInt16" => 2,
                        "System.Int32" or "System.UInt32" or "System.Single" => 4,
                        "System.Int64" or "System.UInt64" or "System.Double" or "System.IntPtr" or "System.UIntPtr" or "System.String" or "System.Object" => 8,
                        _ => 0
                    };
                    bool scaleMatches = expectedScale > 0
                        ? scale == expectedScale && memSize == expectedScale
                        : scale == memSize && scale is 1 or 2 or 4 or 8;
                    long disp = unchecked((long)i.MemoryDisplacement64);
                    var indexVal = frame.Value(i.MemoryIndex);
                    ArrayIndexLoad? parsed = null;
                    if (scaleMatches)
                    {
                        if (indexVal is { Kind: "parameter" or "scalar field" })
                        {
                            string indexOrigin = indexVal.Origin.Length != 0 ? indexVal.Origin : indexVal.Text;
                            int? offset = disp == 0x20 ? 0 : disp == 0x20 - scale ? -1 : disp == 0x20 + scale ? 1 : null;
                            if (offset is int foundOffset) parsed = new(i.IP, arrayBase.Origin, indexOrigin, foundOffset);
                        }
                        else if (indexVal is { Kind: "index offset", Origin.Length: > 0 } && disp == 0x20 && indexVal.Text is "+1" or "-1")
                        {
                            parsed = new(i.IP, arrayBase.Origin, indexVal.Origin, indexVal.Text == "+1" ? 1 : -1);
                        }
                    }
                    arrayIndexLoads.Add(parsed ?? new(i.IP, arrayBase.Origin, "?", 0));
                }
                if (i.Code == Code.Cmp_r64_rm64 && frame.Value(i.MemoryBase) is { Kind: "receiver", Origin: var origin } && origin.StartsWith("arg", StringComparison.Ordinal) &&
                    int.TryParse(origin.AsSpan(3), out int parameter) && (uint)parameter < method.Parameters.Count &&
                    types.StorageSignature(metadata.Parameters[method.Parameters.Start + parameter].Type) is { Code: 0x1d, Arguments: [var element] })
                    arrayTests[i.IP] = element.Code switch
                    {
                        2 or 4 or 5 => 1,
                        3 or 6 or 7 => 2,
                        8 or 9 => 4,
                        10 or 11 or 14 or 28 => 8,
                        _ => 0
                    };
                if (RuntimeGuards.IsNullTest(i, out var receiverReg) && frame.Value(receiverReg)?.Kind == "receiver") receiverTests.Add(i.IP);
                if (i.FlowControl == FlowControl.Return)
                {
                    string result = closedSig?.Result ?? types.Type(method.Result);
                    string storage = closedSig == null ? types.StorageType(method.Result) : Storage(result);
                    var returned = result == "System.Boolean" ? frame.LowByteBoolValue(Register.AL) ?? frame.Value(Register.RAX) :
                        frame.Value(result is "System.Double" or "System.Single" ? Register.XMM0 : Register.RAX);
                    string? expression = result == "System.Void" ? "" : returned?.Kind switch
                    {
                        "scalar" when result == "System.Double" && returned.Text.EndsWith('d') || result == "System.Single" && returned.Text.EndsWith('f') => returned.Text,
                        "integer" when result == "System.Boolean" && returned.Bits <= 1 => returned.Bits == 0 ? "0" : "1",
                        "integer" => Immediate(storage, returned.Bits, storage switch { "System.Int64" or "System.UInt64" => 8, "System.Int16" or "System.UInt16" => 2, "System.SByte" or "System.Byte" => 1, _ => 4 }),
                        _ => null
                    };
                    returns.Add(new(i.IP, result, expression) { StorageType = storage,
                        StringValue = result == "System.String" && returned?.Kind == "usage" ? returned : null,
                        SourceCall = returned is { Kind: "native result" } && returned.Origin.StartsWith("result:", StringComparison.Ordinal) && ulong.TryParse(returned.Origin.AsSpan(7), System.Globalization.NumberStyles.HexNumber, null, out ulong source) ? source : null });
                    if (expression == null) unknowns.Add(new(i.IP, "return value"));
                }
                if (i.FlowControl is FlowControl.Call or FlowControl.UnconditionalBranch && IsWriteBarrierTarget(i.NearBranchTarget) &&
                    frame.Argument(abi, 0, false) is { Kind: "receiver" } wbObj &&
                    frame.Argument(abi, 1, false) is { Kind: "field address" } wbField &&
                    wbField.Origin == wbObj.Origin &&
                    owners.TryGetValue(wbObj.Text, out int wbType))
                {
                    var wbRow = metadata.Types[wbType];
                    string wbFieldType = "System.Object";
                    string wbStorageType = "System.Object";
                    for (int fi = 0; fi < wbRow.Fields.Count; fi++)
                    {
                        var candidateField = metadata.Fields[wbRow.Fields.Start + fi];
                        if (candidateField.Name == wbField.Text && !types.IsStaticField(candidateField.Type))
                        {
                            wbFieldType = types.Type(candidateField.Type);
                            wbStorageType = types.StorageType(candidateField.Type);
                            break;
                        }
                    }
                    string? allocation = frame.Argument(abi, 2, false) is { Kind: "receiver" } source && source.Origin.StartsWith("new:", StringComparison.Ordinal) ? source.Origin : null;
                    fields.Add(new(i.IP, wbObj.Origin, wbField.Text, wbFieldType, OpAccess.Write, allocation) { DeclaringType = types.Name(wbType), StorageType = wbStorageType });
                }
                if (info.GetInfo(i).GetUsedMemory().Any(m => m.Access is not (OpAccess.Read or OpAccess.CondRead)) &&
                    frame.TryGetStackAddress(i, out long writtenStackAddr))
                {
                    int writtenWidth = Math.Max(1, i.MemorySize.GetSize());
                    stackWritesBySite[i.IP] = (writtenStackAddr, writtenWidth);
                }
                if (i.Mnemonic == Mnemonic.Mov && i.Op0Kind == OpKind.Memory &&
                    i.Op1Kind is OpKind.Immediate32 or OpKind.Immediate32to64 &&
                    i.MemorySize.GetSize() == 4 && i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None)
                {
                    uint immBits = unchecked((uint)i.GetImmediate(1));
                    var memBase = frame.Value(i.MemoryBase);
                    if (memBase is { Kind: "buffer", Text: "result" })
                    {
                        int retSize = RuntimeTypes.FloatStructSize(types.Type(method.Result));
                        if (retSize > 0 && i.MemoryDisplacement64 < (ulong)retSize && (i.MemoryDisplacement64 & 3) == 0)
                            RecordInlineFloatLiteral(i.IP, immBits);
                    }
                    else if (memBase is { Kind: "parameter" } p && p.Text.StartsWith("arg", StringComparison.Ordinal) &&
                        int.TryParse(p.Text.AsSpan(3), out int pIdx) && (uint)pIdx < method.Parameters.Count)
                    {
                        string pType = types.Type(metadata.Parameters[method.Parameters.Start + pIdx].Type);
                        if (pType.EndsWith('&')) pType = pType[..^1];
                        int pSize = RuntimeTypes.FloatStructSize(pType);
                        if (pSize > 0 && i.MemoryDisplacement64 < (ulong)pSize && (i.MemoryDisplacement64 & 3) == 0)
                            RecordInlineFloatLiteral(i.IP, immBits);
                    }
                    else if (memBase is { Kind: "receiver" or "static fields" } memReceiver && owners.TryGetValue(memReceiver.Text, out int memOwner))
                    {
                        bool isStaticMem = memReceiver.Kind == "static fields";
                        if (types.FieldAt(memOwner, i.MemoryDisplacement64, isStaticMem) is { } memField)
                        {
                            if (types.StorageType(memField.Type) == "System.Single" ||
                                RuntimeTypes.FloatStructSize(types.Type(memField.Type)) > 0 && (metadata.Types[memOwner].Flags & 0x18) != 0x10)
                                RecordInlineFloatLiteral(i.IP, immBits);
                        }
                        else if (types.IsFloatStructComponentAt(memOwner, i.MemoryDisplacement64, isStaticMem))
                        {
                            RecordInlineFloatLiteral(i.IP, immBits);
                        }
                    }
                    else if (frame.TryGetStackAddress(i, out long stackAddr))
                    {
                        stackImm32BySite[i.IP] = (stackAddr, immBits);
                    }
                }
                if (i.FlowControl is FlowControl.IndirectCall or FlowControl.IndirectBranch && i.Op0Kind == OpKind.Register &&
                    frame.Value(i.Op0Register) is { Kind: "delegate invoke", Origin.Length: > 0 } delInv)
                {
                    rawDelegateInvokes.Add((i.IP, delInv.Origin, delInv.Text));
                }
                else if (i.FlowControl is FlowControl.IndirectCall or FlowControl.IndirectBranch && i.Op0Kind == OpKind.Memory &&
                    i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None &&
                    i.MemoryDisplacement64 is 0x10 or 0x18 &&
                    frame.Value(i.MemoryBase) is { Kind: "receiver", Origin.Length: > 0 } delRecv &&
                    CallAnalysis.IsDelegateType(metadata, types, owners, delRecv.Text))
                {
                    rawDelegateInvokes.Add((i.IP, delRecv.Origin, delRecv.Text));
                }
                if (i.Mnemonic == Mnemonic.Mov && i.Op0Kind == OpKind.Memory &&
                    i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None &&
                    i.MemoryDisplacement64 == 0 && i.MemorySize.GetSize() == 8 &&
                    frame.Value(i.MemoryBase) is { Kind: "field address" } fieldAddr)
                {
                    int decl = (int)(fieldAddr.Bits & 0xFFFFFFFF);
                    bool isStaticAddr = (fieldAddr.Bits >> 32) != 0;
                    if ((uint)decl < (uint)metadata.Types.Length)
                    {
                        var declRow = metadata.Types[decl];
                        for (int fi = 0; fi < declRow.Fields.Count; fi++)
                        {
                            var candidateField = metadata.Fields[declRow.Fields.Start + fi];
                            if (candidateField.Name == fieldAddr.Text && types.IsStaticField(candidateField.Type) == isStaticAddr)
                            {
                                string? storedValue = null;
                                if (i.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate32to64 && i.GetImmediate(1) == 0)
                                    storedValue = "null";
                                else if (i.Op1Kind == OpKind.Register && frame.Value(i.Op1Register) is { } sv)
                                {
                                    storedValue = sv switch
                                    {
                                        { Kind: "integer", Bits: 0 } => "null",
                                        { Kind: "receiver", Origin.Length: > 0 } => sv.Origin,
                                        { Kind: "parameter", Text.Length: > 0 } => sv.Text,
                                        { Kind: "usage" } => FormatText(sv.Text),
                                        _ => null
                                    };
                                }
                                fields.Add(new(i.IP, fieldAddr.Origin, candidateField.Name, types.Type(candidateField.Type), OpAccess.Write, storedValue) { DeclaringType = types.Name(decl), StorageType = types.StorageType(candidateField.Type) });
                                return;
                            }
                        }
                    }
                }
                if (frame.Value(i.MemoryBase) is not { Kind: "receiver" or "static fields" } receiver || !owners.TryGetValue(receiver.Text, out int t) || i.MemoryIndex != Register.None || i.SegmentPrefix != Register.None) return;
                var owner = metadata.Types[t];
                int memWidth = i.MemorySize.GetSize();
                if (owner.Container >= 0 && i.MemoryDisplacement64 == 0 || receiver.Kind == "receiver" && i.MemoryDisplacement64 == 0 && ((owner.Bits & 1) == 0 || types.ValueSize(t) is not int size || size < memWidth)) return;
                var memory = info.GetInfo(i).GetUsedMemory().ToArray();
                if (memory.Length != 1) return;
                bool isStaticField = receiver.Kind == "static fields";
                if (range && receiver.Origin == "this" && !isStaticField && owner.Container < 0 &&
                    (owner.Flags & 0x18) != 0x10 && i.MemoryDisplacement64 <= int.MaxValue &&
                    i.Mnemonic is Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Comiss or Mnemonic.Comisd or Mnemonic.Ucomiss or Mnemonic.Ucomisd)
                {
                    for (int n = 0; n < owner.Fields.Count; n++)
                    {
                        var outer = metadata.Fields[owner.Fields.Start + n];
                        if (types.IsStaticField(outer.Type)) continue;
                        int delta = (int)i.MemoryDisplacement64 - types.FieldOffset(t, n);
                        if (delta < 0 || types.Type(outer.Type) is "System.Single" or "System.Double" ||
                            !owners.TryGetValue(types.Type(outer.Type), out int inner) ||
                            metadata.Types[inner].Container >= 0 || (metadata.Types[inner].Bits & 3) != 1 ||
                            (metadata.Types[inner].Flags & 0x18) == 0x10 || types.ValueSize(inner) is not int bytes ||
                            delta > bytes - memWidth || types.FieldAt(inner, (ulong)delta, false) is not { } member ||
                            types.Type(member.Type) is not ("System.Single" or "System.Double")) continue;
                        var access = new FieldAccess(i.IP, receiver.Origin, outer.Name, types.Name(inner), memory[0].Access, null)
                            { DeclaringType = types.Name(t) };
                        members.Add(new(access, member.Name, types.Type(member.Type)));
                    }
                }
                if (i.Op0Kind == OpKind.Memory && memory[0].Access == OpAccess.Write && memWidth >= 2)
                {
                    var ranged = types.FieldsInRange(t, i.MemoryDisplacement64, memWidth, isStaticField);
                    if (ranged.Length >= 2 || ranged.Length == 1 && ranged[0].RelativeOffset > 0)
                    {
                        ulong? rawBits = null;
                        if (i.Mnemonic == Mnemonic.Mov && i.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate32to64)
                            rawBits = i.GetImmediate(1);
                        else if (i.Mnemonic == Mnemonic.Mov && i.Op1Kind == OpKind.Register && frame.Value(i.Op1Register) is { Kind: "integer" } storedInt)
                            rawBits = storedInt.Bits;
                        string ownerName = types.Name(t);
                        foreach (var (rangedField, relOff) in ranged)
                        {
                            string fieldStorage = types.StorageType(rangedField.Type);
                            string? subValue = null;
                            if (rawBits is ulong bits)
                            {
                                int fw = fieldStorage switch
                                {
                                    "System.Boolean" or "System.Byte" or "System.SByte" => 1,
                                    "System.Int16" or "System.UInt16" or "System.Char" => 2,
                                    "System.Int32" or "System.UInt32" or "System.Single" => 4,
                                    "System.Int64" or "System.UInt64" or "System.Double" => 8,
                                    _ => 0
                                };
                                if (fw > 0 && relOff + fw <= memWidth && relOff * 8 < 64)
                                {
                                    ulong mask = fw == 8 ? ulong.MaxValue : (1UL << (fw * 8)) - 1;
                                    subValue = Immediate(fieldStorage, (bits >> (relOff * 8)) & mask, fw);
                                }
                            }
                            fields.Add(new(i.IP, receiver.Origin, rangedField.Name, types.Type(rangedField.Type), OpAccess.Write, subValue) { DeclaringType = ownerName, StorageType = fieldStorage, Coalesced = true });
                        }
                        return;
                    }
                }
                var declared = types.FieldAt(t, i.MemoryDisplacement64, isStaticField);
                if (declared == null && !isStaticField && memWidth == 4 && receiver.Origin == "this" && memory[0].Access == OpAccess.Write &&
                    types.FieldInHierarchy(t, i.MemoryDisplacement64, false) is (var baseOwner, var inherited) &&
                    types.StorageType(inherited.Type) == "System.Single")
                {
                    t = baseOwner;
                    declared = inherited;
                }
                if (declared is not { } field) return;
                string fieldStorageType = types.StorageType(field.Type);
                string? value = null;
                if (i.Mnemonic == Mnemonic.Mov && i.Op0Kind == OpKind.Memory && i.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate32to64)
                    value = Immediate(fieldStorageType, i.GetImmediate(1), memWidth);
                else if (i.Op0Kind == OpKind.Memory && i.Op1Kind == OpKind.Register && frame.Value(i.Op1Register) is { Kind: "integer" or "scalar" } stored && i.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd)
                    value = Immediate(fieldStorageType, stored.Bits, memWidth);
                else if (i.Code == Code.Mov_rm64_r64 && i.Op0Kind == OpKind.Memory && frame.Value(i.Op1Register) is { Kind: "receiver" } allocated && allocated.Origin.StartsWith("new:", StringComparison.Ordinal))
                    value = allocated.Origin;
                string? rmwOp = null;
                if (i.Op0Kind == OpKind.Memory && IsNumericRmwType(fieldStorageType))
                {
                    if (memory[0].Access == OpAccess.ReadWrite)
                        rmwOp = NativeRmwDirection(i, frame, memWidth);
                    else if (memory[0].Access == OpAccess.Write && i.Op1Kind == OpKind.Register && i.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd)
                    {
                        string fieldOrigin = receiver.Origin + "." + field.Name;
                        var srcVal = frame.Value(i.Op1Register);
                        if (srcVal is { Kind: "index offset" } idx && idx.Origin == fieldOrigin)
                            rmwOp = idx.Text == "+1" ? "add" : "sub";
                        else if (srcVal is { Kind: "field rmw" } rmw && rmw.Origin == fieldOrigin)
                            rmwOp = rmw.Text;
                    }
                }
                fields.Add(new(i.IP, receiver.Origin, field.Name, types.Type(field.Type), memory[0].Access, value) { DeclaringType = types.Name(t), StorageType = fieldStorageType, RmwOp = rmwOp });
                if (memory[0].Access == OpAccess.Read && !CompareDirectionParity.IsInfrastructureField(field.Name) &&
                    CompareDirectionParity.IsCanonicalReceiver(receiver.Origin) &&
                    CompareDirectionParity.IsNumericNonBoolType(fieldStorageType))
                    fieldKeyByReadSite[i.IP] = (isStaticField ? $"static:{types.Name(t)}::{field.Name}" : $"{receiver.Origin}.{field.Name}", fieldStorageType);
            }, staticFields.Value, abi, vtableBase.Value, IsRegisterOnlyRuntimeHelper, IsKnownRuntimeHelper, (site, target, frame) => ResolveRuntimeHelper(site, target, frame, abi), evidence ? entry : null, closedSig);

            (string Key, string DeclField, string Storage)? ResolveNativeMemField(Instruction ins, CallFrame curFrame)
            {
                if (ins.MemoryIndex != Register.None || ins.SegmentPrefix != Register.None || ins.IsIPRelativeMemoryOperand)
                    return null;
                if (curFrame.Value(ins.MemoryBase) is not { Kind: "receiver" or "static fields" } recv)
                    return null;
                if (!CompareDirectionParity.IsCanonicalReceiver(recv.Origin)) return null;
                if (!owners.TryGetValue(recv.Text, out int decl) || metadata.Types[decl].Container >= 0) return null;
                bool isStatic = recv.Kind == "static fields";
                if (types.FieldAt(decl, ins.MemoryDisplacement64, isStatic) is not { } fld) return null;
                if (CompareDirectionParity.IsInfrastructureField(fld.Name)) return null;
                string storage = types.StorageType(fld.Type);
                if (!CompareDirectionParity.IsNumericNonBoolType(storage)) return null;
                string declField = $"{types.Name(decl)}::{fld.Name}";
                return (isStatic ? $"static:{declField}" : $"{recv.Origin}.{fld.Name}", declField, storage);
            }

            string? ParameterNumericStorage(string paramText)
            {
                if (!paramText.StartsWith("arg", StringComparison.Ordinal) ||
                    !int.TryParse(paramText.AsSpan(3), CultureInfo.InvariantCulture, out int pIdx) ||
                    (uint)pIdx >= method.Parameters.Count)
                    return null;
                string storage = types.StorageType(metadata.Parameters[method.Parameters.Start + pIdx].Type);
                return CompareDirectionParity.IsNumericNonBoolType(storage) ? storage : null;
            }

            CompareDirectionParity.RawOperand ToNativeFloatOperand(FrameValue? v, int width, (string Key, string DeclField, string Storage)? memField)
            {
                if (memField is var (mKey, _, mStorage) && mStorage is "System.Single" or "System.Double")
                    return new("field", mKey, true, false, false, 0, 0, "");
                if (v == null) return new("other", "", true, false, false, 0, 0, "");
                if (v.Kind == "zero vector")
                    return new("float-const", "", true, false, false, 0.0, 0, width == 4 ? "0f" : "0d");
                if (v.Kind == "scalar")
                {
                    double dv = width == 4 ? BitConverter.UInt32BitsToSingle((uint)v.Bits) : BitConverter.UInt64BitsToDouble(v.Bits);
                    return new("float-const", "", true, false, false, dv, 0, v.Text);
                }
                if (v.Kind == "scalar field" && fieldKeyByReadSite.TryGetValue(v.Bits, out var fk) && fk.StorageType is "System.Single" or "System.Double")
                    return new("field", fk.Key, true, false, false, 0, 0, "");
                if (v.Kind == "parameter" && ParameterNumericStorage(v.Text) is "System.Single" or "System.Double")
                    return new("param", v.Text, true, false, false, 0, 0, "");
                if (v.Kind == "negated")
                {
                    bool isSignNeg = v.LiteralSite == null ||
                        (width == 4 ? signNegationSites32 : signNegationSites64).Contains(v.LiteralSite.Value);
                    if (!isSignNeg) return new("blocked", "", true, false, false, 0, 0, "");
                    if (v.Origin.StartsWith("field:", StringComparison.Ordinal) && fieldKeyByReadSite.TryGetValue(v.Bits, out var nfk) && nfk.StorageType is "System.Single" or "System.Double")
                        return new("field", nfk.Key, true, false, true, 0, 0, "");
                    if (v.Origin.StartsWith("param:", StringComparison.Ordinal) && ParameterNumericStorage(v.Text) is "System.Single" or "System.Double")
                        return new("param", v.Text, true, false, true, 0, 0, "");
                    return new("other", "", true, false, true, 0, 0, "");
                }
                return new("other", "", true, false, false, 0, 0, "");
            }

            CompareDirectionParity.RawOperand ToNativeIntOperand(FrameValue? v, (string Key, string DeclField, string Storage)? memField)
            {
                if (memField is var (mKey, _, mStorage) && mStorage is not ("System.Single" or "System.Double"))
                    return new("field", mKey, false, CompareDirectionParity.IsUnsignedIntType(mStorage), false, 0, 0, "");
                if (v == null) return new("other", "", false, false, false, 0, 0, "");
                if (v.Kind == "scalar field" && fieldKeyByReadSite.TryGetValue(v.Bits, out var fk) && fk.StorageType is not ("System.Single" or "System.Double"))
                    return new("field", fk.Key, false, CompareDirectionParity.IsUnsignedIntType(fk.StorageType), false, 0, 0, "");
                if (v.Kind == "parameter" && ParameterNumericStorage(v.Text) is string ps && ps is not ("System.Single" or "System.Double"))
                    return new("param", v.Text, false, CompareDirectionParity.IsUnsignedIntType(ps), false, 0, 0, "");
                if (v.Kind == "negated" && v.LiteralSite == null)
                {
                    if (v.Origin.StartsWith("field:", StringComparison.Ordinal) && fieldKeyByReadSite.TryGetValue(v.Bits, out var nfk) && nfk.StorageType is not ("System.Single" or "System.Double"))
                        return new("field", nfk.Key, false, CompareDirectionParity.IsUnsignedIntType(nfk.StorageType), true, 0, 0, "");
                    if (v.Origin.StartsWith("param:", StringComparison.Ordinal) && ParameterNumericStorage(v.Text) is string nps && nps is not ("System.Single" or "System.Double"))
                        return new("param", v.Text, false, CompareDirectionParity.IsUnsignedIntType(nps), true, 0, 0, "");
                    return new("other", "", false, false, true, 0, 0, "");
                }
                return new("other", "", false, false, false, 0, 0, "");
            }

            static long DecodeIntImm(ulong raw, int width, bool unsigned) => width switch
            {
                1 => unsigned ? (byte)raw : unchecked((sbyte)raw),
                2 => unsigned ? (ushort)raw : unchecked((short)raw),
                4 => unsigned ? (uint)raw : unchecked((int)raw),
                _ => unchecked((long)raw)
            };

            void RecordNativeIntCompare(Instruction ins, CallFrame curFrame)
            {
                int width = ins.Op0Kind == OpKind.Register ? ins.Op0Register.GetSize() : ins.Op0Kind == OpKind.Memory ? ins.MemorySize.GetSize() : 0;
                if (width is not (1 or 2 or 4 or 8)) return;

                (string Key, string DeclField, string Storage)? mem0 = ins.Op0Kind == OpKind.Memory ? ResolveNativeMemField(ins, curFrame) : null;
                (string Key, string DeclField, string Storage)? mem1 = ins.Op1Kind == OpKind.Memory ? ResolveNativeMemField(ins, curFrame) : null;
                var val0 = ins.Op0Kind == OpKind.Register ? curFrame.Value(ins.Op0Register) : null;
                var val1 = ins.Op1Kind == OpKind.Register ? curFrame.Value(ins.Op1Register) : null;

                // Reject pointer / reference / null comparisons.
                if (val0?.Kind is "receiver" or "class" or "type" or "buffer" or "static fields" or "member") return;
                if (val1?.Kind is "receiver" or "class" or "type" or "buffer" or "static fields" or "member") return;

                var leftOp = ToNativeIntOperand(val0, mem0);
                CompareDirectionParity.RawOperand rightOp;
                if (ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate8to16 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)
                {
                    if (width == 8 && leftOp.Kind is not ("field" or "param")) return;
                    if (width == 1 && leftOp.Kind is not ("field" or "param")) return;
                    long imm = DecodeIntImm(ins.GetImmediate(1), width, leftOp.IsUnsigned);
                    rightOp = new("int-const", "", false, leftOp.IsUnsigned, false, 0, imm, imm.ToString(CultureInfo.InvariantCulture));
                }
                else if (val1 is { Kind: "integer" })
                {
                    if (width == 8 && leftOp.Kind is not ("field" or "param")) return;
                    if (width == 1 && leftOp.Kind is not ("field" or "param")) return;
                    long imm = DecodeIntImm(val1.Bits, width, leftOp.IsUnsigned);
                    rightOp = new("int-const", "", false, leftOp.IsUnsigned, false, 0, imm, imm.ToString(CultureInfo.InvariantCulture));
                }
                else if (val0 is { Kind: "integer" })
                {
                    rightOp = ToNativeIntOperand(val1, mem1);
                    if (width == 8 && rightOp.Kind is not ("field" or "param")) return;
                    if (width == 1 && rightOp.Kind is not ("field" or "param")) return;
                    long imm = DecodeIntImm(val0.Bits, width, rightOp.IsUnsigned);
                    leftOp = new("int-const", "", false, rightOp.IsUnsigned, false, 0, imm, imm.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    rightOp = ToNativeIntOperand(val1, mem1);
                    if (leftOp.Kind != "field" || rightOp.Kind != "field") return;
                }

                rawNumericCompares[ins.IP] = new(ins.IP, leftOp, rightOp, IsFloat: false);
            }

            void RecordNativeArithmetic(Instruction ins, CallFrame curFrame)
            {
                if (ins.Mnemonic is Mnemonic.Addss or Mnemonic.Addsd or Mnemonic.Subss or Mnemonic.Subsd or Mnemonic.Mulss or Mnemonic.Mulsd or Mnemonic.Divss or Mnemonic.Divsd)
                {
                    int width = ins.Mnemonic is Mnemonic.Addss or Mnemonic.Subss or Mnemonic.Mulss or Mnemonic.Divss ? 4 : 8;
                    string rawOp = ins.Mnemonic.ToString()[..3].ToLowerInvariant();
                    string family = rawOp is "add" or "sub" ? "addsub" : "muldiv";
                    var a = curFrame.Value(ins.Op0Register);
                    FrameValue? b = null;
                    (string Key, string DeclField, string Storage)? memB = null;
                    if (ins.Op1Kind == OpKind.Register)
                        b = curFrame.Value(ins.Op1Register);
                    else if (ins.Op1Kind == OpKind.Memory)
                    {
                        if (literalBySite.TryGetValue(ins.IP, out var lit))
                            b = new("scalar", lit.Text, lit.Bits, LiteralSite: lit.Site);
                        else
                        {
                            memB = ResolveNativeMemField(ins, curFrame);
                            if (memB == null) b = curFrame.StackSlot(ins);
                        }
                    }
                    var lhs = ToNativeFloatOperand(a, width, null);
                    var rhs = ToNativeFloatOperand(b, width, memB);
                    bool lhsNeg = a?.Kind == "negated";
                    bool rhsNeg = b?.Kind == "negated";
                    ArithmeticOp? built = null;
                    if (rhs.Kind == "float-const" && lhs.Kind != "float-const")
                        built = ArithmeticOpParity.BuildFloatConst(ins.IP, family, rawOp, lhs.Kind is "field" or "param" ? lhs.Key : "", rhs.FloatValue, rhs.Text, constOnLeft: false, operandNegated: lhsNeg);
                    else if (lhs.Kind == "float-const" && rhs.Kind != "float-const")
                        built = ArithmeticOpParity.BuildFloatConst(ins.IP, family, rawOp, rhs.Kind is "field" or "param" ? rhs.Key : "", lhs.FloatValue, lhs.Text, constOnLeft: true, operandNegated: rhsNeg);
                    else if (lhs.Kind == "field" && rhs.Kind == "field")
                        built = ArithmeticOpParity.BuildFieldPair(ins.IP, family, rawOp, lhs.Key, rhs.Key, lhsNeg, rhsNeg);
                    if (built != null) rawArithmeticOps.Add((built, ins.Op0Register));
                    return;
                }

                if (ins.Mnemonic is Mnemonic.Add or Mnemonic.Sub)
                {
                    string rawOp = ins.Mnemonic == Mnemonic.Add ? "add" : "sub";
                    if (ins.Op0Kind == OpKind.Memory &&
                        ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate8to16 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64 &&
                        ResolveNativeMemField(ins, curFrame) is var (mKey, mDeclField, mStorage) && mStorage is not ("System.Single" or "System.Double"))
                    {
                        int mw = ins.MemorySize.GetSize();
                        if (mw is 4 or 8)
                        {
                            long imm = mw == 4 ? unchecked((int)ins.GetImmediate(1)) : unchecked((long)ins.GetImmediate(1));
                            if (ArithmeticOpParity.BuildIntConst(ins.IP, "addsub", rawOp, mKey, imm, constOnLeft: false, operandNegated: false, rmwFieldKey: mDeclField) is { } memBuilt)
                                rawArithmeticOps.Add((memBuilt, Register.None));
                        }
                        return;
                    }
                    if (ins.Op0Kind != OpKind.Register) return;
                    var full0 = ins.Op0Register.GetFullRegister();
                    if (full0 is Register.RSP or Register.RBP) return;
                    var val0 = curFrame.Value(ins.Op0Register);
                    if (val0?.Kind is "receiver" or "class" or "type" or "buffer" or "static fields" or "member") return;
                    int w = ins.Op0Register.GetSize();
                    if (w != 4 && !(w == 8 && ToNativeIntOperand(val0, null).Kind is "field" or "param")) return;
                    var lhs = ToNativeIntOperand(val0, null);
                    bool lhsNeg = val0?.Kind == "negated";
                    ArithmeticOp? built = null;
                    if (ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32 or OpKind.Immediate32to64)
                    {
                        if (val0?.Kind == "integer") return;
                        long imm = w == 4 ? unchecked((int)ins.GetImmediate(1)) : unchecked((long)ins.GetImmediate(1));
                        built = ArithmeticOpParity.BuildIntConst(ins.IP, "addsub", rawOp, lhs.Kind is "field" or "param" ? lhs.Key : "", imm, constOnLeft: false, operandNegated: lhsNeg);
                    }
                    else if (ins.Op1Kind == OpKind.Register)
                    {
                        var val1 = curFrame.Value(ins.Op1Register);
                        if (val1?.Kind is "receiver" or "class" or "type" or "buffer" or "static fields" or "member") return;
                        if (val1 is { Kind: "integer" })
                        {
                            if (val0?.Kind == "integer") return;
                            long imm = w == 4 ? unchecked((int)val1.Bits) : unchecked((long)val1.Bits);
                            built = ArithmeticOpParity.BuildIntConst(ins.IP, "addsub", rawOp, lhs.Kind is "field" or "param" ? lhs.Key : "", imm, constOnLeft: false, operandNegated: lhsNeg);
                        }
                        else if (val0 is { Kind: "integer" })
                        {
                            var rhs = ToNativeIntOperand(val1, null);
                            long imm = w == 4 ? unchecked((int)val0.Bits) : unchecked((long)val0.Bits);
                            built = ArithmeticOpParity.BuildIntConst(ins.IP, "addsub", rawOp, rhs.Kind is "field" or "param" ? rhs.Key : "", imm, constOnLeft: true, operandNegated: val1?.Kind == "negated");
                        }
                        else
                        {
                            var rhs = ToNativeIntOperand(val1, null);
                            if (lhs.Kind == "field" && rhs.Kind == "field")
                                built = ArithmeticOpParity.BuildFieldPair(ins.IP, "addsub", rawOp, lhs.Key, rhs.Key, lhsNeg, val1?.Kind == "negated");
                        }
                    }
                    else if (ins.Op1Kind == OpKind.Memory &&
                        ResolveNativeMemField(ins, curFrame) is var (memKey, _, memStorage) &&
                        memStorage is not ("System.Single" or "System.Double"))
                    {
                        if (val0 is { Kind: "integer" })
                        {
                            long imm = w == 4 ? unchecked((int)val0.Bits) : unchecked((long)val0.Bits);
                            built = ArithmeticOpParity.BuildIntConst(ins.IP, "addsub", rawOp, memKey, imm, constOnLeft: true, operandNegated: false);
                        }
                        else if (lhs.Kind == "field")
                        {
                            built = ArithmeticOpParity.BuildFieldPair(ins.IP, "addsub", rawOp, lhs.Key, memKey, lhsNeg, false);
                        }
                    }
                    if (built != null) rawArithmeticOps.Add((built, ins.Op0Register));
                    return;
                }

                if (ins.Mnemonic == Mnemonic.Lea && ins.Op0Kind == OpKind.Register && ins.Op0Register.IsGPR32() &&
                    ins.Op1Kind == OpKind.Memory && !ins.IsIPRelativeMemoryOperand &&
                    ins.MemoryBase != Register.None && ins.MemoryIndex == Register.None && ins.SegmentPrefix == Register.None)
                {
                    var fullBase = ins.MemoryBase.GetFullRegister();
                    if (fullBase is Register.RSP or Register.RBP) return;
                    var baseVal = curFrame.Value(ins.MemoryBase);
                    if (baseVal?.Kind is "receiver" or "class" or "type" or "buffer" or "static fields" or "member" or "negated" or "integer") return;
                    long disp = unchecked((int)ins.MemoryDisplacement64);
                    var baseOp = ToNativeIntOperand(baseVal, null);
                    if (ArithmeticOpParity.BuildIntConst(ins.IP, "addsub", "add", baseOp.Kind is "field" or "param" ? baseOp.Key : "", disp, constOnLeft: false, operandNegated: false) is { } leaBuilt)
                        rawArithmeticOps.Add((leaBuilt, ins.Op0Register));
                    return;
                }

                if (ins.Mnemonic == Mnemonic.Imul && ins.Op0Kind == OpKind.Register && ins.Op0Register.IsGPR32())
                {
                    ArithmeticOp? built = null;
                    if (ins.OpCount == 3 && ins.Op2Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32)
                    {
                        var srcVal = ins.Op1Kind == OpKind.Register ? curFrame.Value(ins.Op1Register) : null;
                        var srcMem = ins.Op1Kind == OpKind.Memory ? ResolveNativeMemField(ins, curFrame) : null;
                        var srcOp = ToNativeIntOperand(srcVal, srcMem);
                        long imm = unchecked((int)ins.GetImmediate(2));
                        built = ArithmeticOpParity.BuildIntConst(ins.IP, "muldiv", "mul", srcOp.Kind is "field" or "param" ? srcOp.Key : "", imm, constOnLeft: false, operandNegated: srcVal?.Kind == "negated");
                    }
                    else if (ins.OpCount == 2)
                    {
                        var val0 = curFrame.Value(ins.Op0Register);
                        var lhs = ToNativeIntOperand(val0, null);
                        if (ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32)
                        {
                            long imm = unchecked((int)ins.GetImmediate(1));
                            built = ArithmeticOpParity.BuildIntConst(ins.IP, "muldiv", "mul", lhs.Kind is "field" or "param" ? lhs.Key : "", imm, constOnLeft: false, operandNegated: val0?.Kind == "negated");
                        }
                        else if (ins.Op1Kind == OpKind.Register)
                        {
                            var val1 = curFrame.Value(ins.Op1Register);
                            if (val1 is { Kind: "integer" })
                                built = ArithmeticOpParity.BuildIntConst(ins.IP, "muldiv", "mul", lhs.Kind is "field" or "param" ? lhs.Key : "", unchecked((int)val1.Bits), constOnLeft: false, operandNegated: val0?.Kind == "negated");
                            else if (val0 is { Kind: "integer" })
                            {
                                var rhs = ToNativeIntOperand(val1, null);
                                built = ArithmeticOpParity.BuildIntConst(ins.IP, "muldiv", "mul", rhs.Kind is "field" or "param" ? rhs.Key : "", unchecked((int)val0.Bits), constOnLeft: true, operandNegated: val1?.Kind == "negated");
                            }
                            else
                            {
                                var rhs = ToNativeIntOperand(val1, null);
                                if (lhs.Kind == "field" && rhs.Kind == "field")
                                    built = ArithmeticOpParity.BuildFieldPair(ins.IP, "muldiv", "mul", lhs.Key, rhs.Key, val0?.Kind == "negated", val1?.Kind == "negated");
                            }
                        }
                        else if (ins.Op1Kind == OpKind.Memory &&
                            ResolveNativeMemField(ins, curFrame) is var (memKey, _, memStorage) &&
                            memStorage is not ("System.Single" or "System.Double"))
                        {
                            if (val0 is { Kind: "integer" })
                                built = ArithmeticOpParity.BuildIntConst(ins.IP, "muldiv", "mul", memKey, unchecked((int)val0.Bits), constOnLeft: true, operandNegated: false);
                            else if (lhs.Kind == "field")
                                built = ArithmeticOpParity.BuildFieldPair(ins.IP, "muldiv", "mul", lhs.Key, memKey, val0?.Kind == "negated", false);
                        }
                    }
                    if (built != null) rawArithmeticOps.Add((built, ins.Op0Register));
                    return;
                }

                if (ins.Mnemonic is Mnemonic.Idiv or Mnemonic.Div && ins.OpCount == 1 &&
                    (ins.Op0Kind == OpKind.Register && ins.Op0Register.IsGPR32() || ins.Op0Kind == OpKind.Memory && ins.MemorySize.GetSize() == 4))
                {
                    var dividendVal = curFrame.Value(Register.RAX);
                    var dividendOp = ToNativeIntOperand(dividendVal, null);
                    ArithmeticOp? built = null;
                    if (ins.Op0Kind == OpKind.Register)
                    {
                        var divisorVal = curFrame.Value(ins.Op0Register);
                        if (divisorVal is { Kind: "integer" })
                        {
                            long imm = ins.Mnemonic == Mnemonic.Div ? (uint)divisorVal.Bits : unchecked((int)divisorVal.Bits);
                            built = ArithmeticOpParity.BuildIntConst(ins.IP, "muldiv", "div", dividendOp.Kind is "field" or "param" ? dividendOp.Key : "", imm, constOnLeft: false, operandNegated: dividendVal?.Kind == "negated");
                        }
                        else
                        {
                            var divisorOp = ToNativeIntOperand(divisorVal, null);
                            if (dividendOp.Kind == "field" && divisorOp.Kind == "field")
                                built = ArithmeticOpParity.BuildFieldPair(ins.IP, "muldiv", "div", dividendOp.Key, divisorOp.Key, dividendVal?.Kind == "negated", divisorVal?.Kind == "negated");
                        }
                    }
                    else if (ResolveNativeMemField(ins, curFrame) is var (memKey, _, memStorage) &&
                        memStorage is not ("System.Single" or "System.Double"))
                    {
                        if (dividendVal is { Kind: "integer" })
                        {
                            long imm = ins.Mnemonic == Mnemonic.Div ? (uint)dividendVal.Bits : unchecked((int)dividendVal.Bits);
                            built = ArithmeticOpParity.BuildIntConst(ins.IP, "muldiv", "div", memKey, imm, constOnLeft: true, operandNegated: false);
                        }
                        else if (dividendOp.Kind == "field")
                        {
                            built = ArithmeticOpParity.BuildFieldPair(ins.IP, "muldiv", "div", dividendOp.Key, memKey, dividendVal?.Kind == "negated", false);
                        }
                    }
                    if (built != null) rawArithmeticOps.Add((built, Register.EAX));
                }
            }
            if (stackImm32BySite.Count != 0)
            {
                var rawBlockBySite = blocks.SelectMany(b => b.Instructions.Select(ins => (ins.IP, Block: b))).ToDictionary(p => p.IP, p => p.Block);
                var rawPreds = blocks.ToDictionary(b => b.Start, _ => new List<BasicBlock>());
                foreach (var b in blocks)
                    foreach (var edge in b.Edges)
                        if (edge.Kind != "tail call" && rawPreds.TryGetValue(edge.Target, out var list))
                            list.Add(b);
                Dictionary<ulong, List<(long BaseAddr, int Size)>> callStackBuffersBySite = [];
                foreach (var call in calls)
                {
                    List<(long BaseAddr, int Size)>? bufs = null;
                    foreach (var arg in call.Arguments)
                    {
                        if (arg.Value is not { Kind: "buffer" } argBuf || !CallFrame.TryParseStackAddress(argBuf.Text, out long argBase)) continue;
                        string rawArgType = arg.Type.EndsWith('&') ? arg.Type[..^1] : arg.Type;
                        int bufSize = RuntimeTypes.FloatStructSize(rawArgType);
                        if (bufSize == 0) bufSize = 32;
                        (bufs ??= []).Add((argBase, bufSize));
                    }
                    if (bufs != null) callStackBuffersBySite[call.Site] = bufs;
                }
                foreach (var call in calls)
                {
                    if (call.Candidates.Length != 1 || !rawBlockBySite.TryGetValue(call.Site, out var callBlock)) continue;
                    int callIdx = Array.FindIndex(callBlock.Instructions, ins => ins.IP == call.Site);
                    if (callIdx < 0) continue;
                    foreach (var arg in call.Arguments)
                    {
                        if (arg.Role == "result") continue;
                        string argType = arg.Type.EndsWith('&') ? arg.Type[..^1] : arg.Type;
                        int structSize = RuntimeTypes.FloatStructSize(argType);
                        if (structSize <= 0 || arg.Value is not { Kind: "buffer" } buf || !CallFrame.TryParseStackAddress(buf.Text, out long baseAddr))
                            continue;
                        for (int laneOffset = 0; laneOffset < structSize; laneOffset += 4)
                        {
                            long laneAddr = baseAddr + laneOffset;
                            Queue<(BasicBlock Block, int Index)> work = [];
                            HashSet<ulong> seenBlocks = [];
                            work.Enqueue((callBlock, callIdx - 1));
                            int steps = 0;
                            while (work.TryDequeue(out var item) && ++steps <= 32)
                            {
                                var (curBlock, startIdx) = item;
                                bool killed = false;
                                for (int k = startIdx; k >= 0; k--)
                                {
                                    var ins = curBlock.Instructions[k];
                                    if (stackImm32BySite.TryGetValue(ins.IP, out var immWrite) && immWrite.Address == laneAddr)
                                    {
                                        RecordInlineFloatLiteral(ins.IP, immWrite.Bits);
                                        killed = true;
                                        break;
                                    }
                                    if (stackWritesBySite.TryGetValue(ins.IP, out var sw) && sw.Address < laneAddr + 4 && sw.Address + sw.Width > laneAddr)
                                    {
                                        killed = true;
                                        break;
                                    }
                                    if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall &&
                                        callStackBuffersBySite.TryGetValue(ins.IP, out var callBufs) &&
                                        callBufs.Any(cb => cb.BaseAddr < laneAddr + 4 && cb.BaseAddr + cb.Size > laneAddr))
                                    {
                                        killed = true;
                                        break;
                                    }
                                }
                                if (killed) continue;
                                foreach (var pred in rawPreds[curBlock.Start])
                                    if (seenBlocks.Add(pred.Start))
                                        work.Enqueue((pred, pred.Instructions.Length - 1));
                            }
                        }
                    }
                }
            }
            bool VectorResult(CallSite call)
            {
                if (call.Result is not { Type: var result, Indirect: true, Buffer.Kind: "buffer" } || !owners.TryGetValue(result, out int vector) || types.ValueSize(vector) != 12) return false;
                if (result == "UnityEngine.Vector3") return true;
                if (call.Candidates is not [var signature] || vectorConsumers?.Contains(CallSite.Signature(signature)) != true) return false;
                var members = metadata.Types[vector].Fields;
                return new[] { "x", "y", "z" }.Index().All(p => Enumerable.Range(0, members.Count).Any(n => metadata.Fields[members.Start + n] is var field && field.Name == p.Item && types.Type(field.Type) == "System.Single" && !types.IsStaticField(field.Type) && types.FieldOffset(vector, n) == p.Index * 4));
            }
            var getters = calls.Where(VectorResult).Select(c => c.Site).ToHashSet();
            if (getters.Count != 0)
                foreach (var block in blocks)
                    for (int n = 0; n < block.Instructions.Length; n++)
                        if (getters.Contains(block.Instructions[n].IP) && VectorLanes.Read(block.Instructions.AsSpan(n + 1)) is string axis) vectors.Add(new(block.Instructions[n].IP, axis));
            var memoryFacts = fields.Select(f => f.Site).Concat(literals.Select(l => l.Site)).Concat(usages.Select(s => s.Site)).ToHashSet();
            foreach (var table in physical.Tables)
                if (table.LoadSite is ulong site) memoryFacts.Add(site);
            foreach (var i in physical.Instructions.Where(i => i.FlowControl == FlowControl.Next))
            {
                if (i.Mnemonic == Mnemonic.Nop || memoryFacts.Contains(i.IP) || staticLoads.Contains(i.IP) ||
                    i.Code == Code.Cdqe && physical.Tables.Any(t => t.LoadSite == i.NextIP)) continue;
                if (i.Mnemonic is Mnemonic.Xorps or Mnemonic.Xorpd && i.Op0Register == i.Op1Register && i.Op1Kind == OpKind.Register) continue;
                if (i.Mnemonic == Mnemonic.Movaps && (i.Op0Kind == OpKind.Register && i.Op1Kind == OpKind.Register ||
                    abi is Win64 && i.MemoryBase == Register.RSP && i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None &&
                    (i.Op0Register is >= Register.XMM6 and <= Register.XMM15 || i.Op1Register is >= Register.XMM6 and <= Register.XMM15))) continue;
                if (info.GetInfo(i).GetUsedMemory().Any(m => m.Base != Register.RSP)) unknowns.Add(new(i.IP, "unresolved memory access"));
                else if (i.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movsx or Mnemonic.Movsxd or Mnemonic.Movzx or Mnemonic.Lea or
                    Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Bt or Mnemonic.Add or Mnemonic.Sub or Mnemonic.Inc or Mnemonic.Dec or
                    Mnemonic.And or Mnemonic.Or or Mnemonic.Xor or Mnemonic.Sete or Mnemonic.Setne or Mnemonic.Setl or Mnemonic.Setle or
                    Mnemonic.Setg or Mnemonic.Setge or Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Comiss or Mnemonic.Ucomiss or
                    Mnemonic.Addss or Mnemonic.Subss or Mnemonic.Mulss or Mnemonic.Divss or Mnemonic.Minss or Mnemonic.Maxss or Mnemonic.Push or Mnemonic.Pop))
                    unknowns.Add(new(i.IP, "unresolved native effect"));
            }
            foreach (var trap in physical.Instructions.Where(i => i.Code is Code.Int3 or Code.Ud2))
                unknowns.Add(new(trap.IP, "identify the cold fault"));
            var faults = RuntimeGuards.Find(initProjected, physical.Handler, a => !entries.Contains(a), types.Slot, i => receiverTests.Contains(i.IP),
                receiver: firstArgReg, receiverCall: op => calls.Any(c => c.Site == op.IP && c.Arguments is [{ Role: "receiver", IsImplicit: true }, ..]), forwardsToNullThrow: a => (exceptions ??= new(image, sorted)).NullThrow(a),
                arrayElementSize: i => arrayTests.GetValueOrDefault(i.IP), boundsThrow: a => (exceptions ??= new(image, sorted)).BoundsThrow(a));
            GuardProjection[] guards = [.. faults, .. init];
            var projected = RuntimeGuards.Project(blocks, guards, entry);
            var live = projected.SelectMany(b => b.Instructions).Select(i => i.IP).ToHashSet();
            calls = calls.Where(c => live.Contains(c.Site)).ToArray();
            for (int n = 0; n < calls.Length; n++)
                if (calls[n].Result?.Type is "UnityEngine.Vector2" or "UnityEngine.Vector3" or "UnityEngine.Quaternion" &&
                    EquivalentGetter(calls[n], physical.Instructions.First(i => i.IP == calls[n].Site)) is string alias)
                    calls[n] = calls[n] with { EquivalentGetter = alias };
            fields.RemoveAll(f => !live.Contains(f.Site));
            predicates.RemoveAll(p => !live.Contains(p.Site));
            foreach (var block in projected)
            {
                if (block.Instructions is not [.., var call, var test, var branch] || test.Code != Code.Test_rm8_r8 || test.Op0Kind != OpKind.Register || test.Op0Register != Register.AL || test.Op1Register != Register.AL || branch.Mnemonic is not (Mnemonic.Je or Mnemonic.Jne)) continue;
                if (calls.FirstOrDefault(c => c.Site == call.IP) is not { Candidates: [var target], Result.Type: "System.Boolean" }) continue;
                int index = predicates.FindIndex(p => p.Site == branch.IP);
                if (index >= 0) predicates[index] = predicates[index] with { BoolCall = CallSite.Signature(target) };
            }
            var boolGuardBranches = BranchPolarityParity.ExtractNative(projected, predicates, calls, fields, info, abi);
            usages.RemoveAll(u => !live.Contains(u.Site));
            slotAddresses.RemoveAll(u => !live.Contains(u.Site));
            returns.RemoveAll(r => !live.Contains(r.Site));
            literals.RemoveAll(l => !live.Contains(l.Site));
            vectors.RemoveAll(v => !live.Contains(v.Site));
            unknowns.RemoveAll(u => !live.Contains(u.Site));
            var delegates = calls.Where(c => c.Candidates.Length == 1 && c.Arguments.Any(a => a.Value?.Kind == "method pointer")).SelectMany(c =>
            {
                if (constructors.Value[c.Candidates[0]].Take(2).ToArray() is not [int constructor]) return Array.Empty<DelegateBinding>();
                var parent = metadata.Types[metadata.Methods[constructor].Owner].Parent;
                if (parent < 0 || types.Type(parent) != "System.MulticastDelegate" || c.Arguments is not [_, var target, { Value.Kind: "method pointer" } function]) return [];
                return [new DelegateBinding(c.Site, c.Candidates[0], target.Value, function.Value!.Text)];
            }).ToArray();
            unknowns.AddRange(calls.SelectMany(c => c.Arguments.Where(a => a.Value == null).Select(a => new Obligation(c.Site, $"unknown {a.Role} at position {a.Position}"))));
            unknowns.AddRange(calls.Where(c => (c.Candidates.Length != 1 || c.Result == null) && c.RuntimeHelper == null).Select(c => new Obligation(c.Site, "unresolved call")));
            if (physical.Handler) unknowns.Add(new(entry, "opaque exception handler"));
            if (!physical.Complete) unknowns.Add(new(entry, "incomplete native extent"));
            var blockBySite = projected.SelectMany(b => b.Instructions.Select(i => (i.IP, Block: b))).ToDictionary(p => p.IP, p => p.Block);
            bool ControlsBranch(ulong callSite)
            {
                if (!blockBySite.TryGetValue(callSite, out var block) || block.Instructions[^1].FlowControl != FlowControl.ConditionalBranch) return false;
                var branch = block.Instructions[^1];
                if (predicates.FirstOrDefault(p => p.Site == branch.IP) is not { IsNullTrap: false, Flags: { } f }) return false;
                if (f.IP <= callSite || !(f.Mnemonic == Mnemonic.Test && f.Op0Kind == OpKind.Register && f.Op0Register == Register.AL && f.Op1Register == Register.AL
                    || f.Mnemonic == Mnemonic.Cmp && f.Op0Kind == OpKind.Register && f.Op0Register == Register.AL && f.Op1Kind == OpKind.Immediate8 && f.GetImmediate(1) == 0))
                    return false;
                foreach (var ins in block.Instructions)
                {
                    if (ins.IP <= callSite || ins.IP >= f.IP) continue;
                    if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall) return false;
                    foreach (var regUse in info.GetInfo(ins).GetUsedRegisters())
                        if (regUse.Access != OpAccess.Read && regUse.Register.GetFullRegister() == Register.RAX) return false;
                }
                return true;
            }
            var liveNullBranches = LiveNullBranches(nullBranches, live);
            List<NullBranch> semanticGuards = [.. liveNullBranches];
            static bool IsNullArg(BoundArgument arg) => arg.Value is { Kind: "integer", Bits: 0 } or { Kind: "null" };
            foreach (var call in calls)
            {
                if (call.Candidates is not [var target] || !ControlsBranch(call.Site)) continue;
                string callee = CallSite.Signature(target);
                string? checkedOrigin = null;
                if (callee.EndsWith("!UnityEngine.Object::op_Implicit(UnityEngine.Object)->System.Boolean", StringComparison.Ordinal))
                {
                    if (call.Arguments.FirstOrDefault(a => a.Value is { Kind: "receiver", Origin.Length: > 0 })?.Value?.Origin is string origin && TrackedNullOrigin(origin))
                        checkedOrigin = origin;
                }
                else if (callee.EndsWith("!UnityEngine.Object::op_Equality(UnityEngine.Object,UnityEngine.Object)->System.Boolean", StringComparison.Ordinal) ||
                    callee.EndsWith("!UnityEngine.Object::op_Inequality(UnityEngine.Object,UnityEngine.Object)->System.Boolean", StringComparison.Ordinal))
                {
                    var operands = call.Arguments.Where(a => a.Role != "method").ToArray();
                    if (operands.Length == 2 && (IsNullArg(operands[0]) ^ IsNullArg(operands[1])))
                    {
                        var nonNull = IsNullArg(operands[0]) ? operands[1] : operands[0];
                        if (nonNull.Value is { Kind: "receiver", Origin.Length: > 0 } recv && TrackedNullOrigin(recv.Origin))
                            checkedOrigin = recv.Origin;
                    }
                }
                if (checkedOrigin == null) continue;
                var branch = blockBySite[call.Site].Instructions[^1];
                if (branch.Mnemonic is not (Mnemonic.Je or Mnemonic.Jne)) continue;
                bool onNull = (branch.Mnemonic == Mnemonic.Jne) == callee.Contains("::op_Equality(", StringComparison.Ordinal);
                semanticGuards.Add(new(branch.IP, checkedOrigin, onNull ? branch.NearBranchTarget : branch.NextIP,
                    onNull ? branch.NextIP : branch.NearBranchTarget, Unity: true));
            }
            // Projection drops the trap branch, not its block or its incoming edges.
            var trapBlocks = new Dictionary<ulong, BasicBlock>();
            if (nullTraps.Count != 0)
            {
                var byStart = projected.ToDictionary(b => b.Start);
                foreach (var block in blocks)
                    if (block.Instructions is [.., var last] && byStart.TryGetValue(block.Start, out var retained))
                        trapBlocks[last.IP] = retained;
            }
            List<GuardedTrap> guardedTraps = [];
            bool ProtectedByNullCheck(NullTrapCheck trap)
            {
                if (semanticGuards.Count == 0 || !trapBlocks.TryGetValue(trap.Site, out var trapBlock)) return false;
                var affectedFields = trap.Origin.Split('.').Skip(1).ToHashSet(StringComparer.Ordinal);
                var resolvedFieldSites = fields.Select(f => f.Site).ToHashSet();
                var writeSites = fields.Where(f => f.IsWrite && affectedFields.Contains(f.Field)).Select(f => f.Site).ToHashSet();
                var callsByIp = calls.ToDictionary(c => c.Site);
                bool MayMutate(Instruction ins)
                {
                    if (writeSites.Contains(ins.IP)) return true;
                    if (affectedFields.Count != 0 && !resolvedFieldSites.Contains(ins.IP) &&
                        info.GetInfo(ins).GetUsedMemory().Any(m => m.Access is not (OpAccess.Read or OpAccess.CondRead) &&
                            m.Base is not (Register.RSP or Register.RBP or Register.RIP) && m.Index == Register.None)) return true;
                    if (!callsByIp.TryGetValue(ins.IP, out var c)) return false;
                    if (ins.FlowControl == FlowControl.Call && classInit.Value is ulong ci && RuntimeExports.ForwardsTo(image, ins.NearBranchTarget, ci, sorted))
                        return false;
                    if (c.Candidates is [var target])
                    {
                        string callee = CallSite.Signature(target);
                        if (callee.Contains("!UnityEngine.Object::op_", StringComparison.Ordinal)) return false;
                    }
                    return true;
                }
                var predecessors = projected.SelectMany(b => b.Edges.Select(e => (Block: b, e.Target))).ToLookup(e => e.Target, e => e.Block);
                foreach (var guard in semanticGuards)
                {
                    if (guard.Origin != trap.Origin || guard.Site >= trap.Site || guard.NullTarget == guard.NonNullTarget ||
                        !blockBySite.TryGetValue(guard.Site, out var guardBlock)) continue;
                    if (!GuardProtectsTrap(entry, (guardBlock.Start, guard.NonNullTarget), trapBlock, trap.Site, predecessors, MayMutate)) continue;
                    if (guard.Unity) guardedTraps.Add(new(guard, trapBlock.Start));
                    return true;
                }
                return false;
            }
            var unresolvedNullTraps = nullTraps.Where(t => !ProtectedByNullCheck(t))
                .Select(t => t with { Block = trapBlocks.GetValueOrDefault(t.Site)?.Start }).Distinct().ToArray();
            if (abi is Win64) MarkEnumCopyBacks(blocks, fields, usages);
            var contractFlow = projected.Select(b => new ContractBlock(b.Start, [.. b.Instructions.Select(i => i.IP)], b.Edges)).ToArray();
            var contractFields = fields.ToArray();
            var contractReturns = returns.ToArray();
            var contractSwitches = SwitchArms.Read(blocks, physical.Tables);
            var (nativeSwitchCases, nativeSwitchDefaults) = ExtractNativeDispatchCases(projected, contractSwitches, abi, info);
            HashSet<ulong> ignoredSwitchCalls = [];
            HashSet<ulong> ignoredSwitchBlocks = [];
            foreach (var guard in metadataGuards)
            {
                foreach (ulong cSite in guard.Calls)
                {
                    ignoredSwitchCalls.Add(cSite);
                    if (blockBySite.TryGetValue(cSite, out var guardBlk))
                        ignoredSwitchBlocks.Add(guardBlk.Start);
                }
            }
            foreach (var blk in projected)
                foreach (var ins in blk.Instructions)
                    if (ins.FlowControl == FlowControl.Call && IsKnownRuntimeSwitchHelper(ins.NearBranchTarget))
                        ignoredSwitchCalls.Add(ins.IP);
            var switchCaseWrites = SwitchFieldWriteParity.ExtractIsolatedCaseWrites(contractFlow, contractFields, calls, types.Name(method.Owner), nativeSwitchCases, nativeSwitchDefaults, ignoredSwitchCalls, ignoredSwitchBlocks);
            List<VectorAxisCompare> vectorAxisCompares = [];
            foreach (var (brSite, cmp, rel, taken, fallthrough) in vectorBranches)
            {
                if (!live.Contains(brSite)) continue;
                var (resolvedRel, isReturnOrGuard) = VectorAxisCompareParity.ResolveBranchPolarity(contractFlow, contractFields, calls, contractReturns, taken, fallthrough, rel);
                vectorAxisCompares.Add(VectorAxisCompareParity.Canonicalize(brSite, cmp.LeftSource, cmp.LeftAxis, cmp.RightSource, cmp.RightAxis, resolvedRel, isReturnOrGuard));
            }
            foreach (var (setSite, cmp, rel, dest) in vectorSetccs)
            {
                if (!live.Contains(setSite)) continue;
                string? resolvedRel = null;
                bool isReturnOrGuard = false;
                if (blockBySite.TryGetValue(setSite, out var setBlock) && setBlock.Instructions[^1].FlowControl == FlowControl.Return && types.Type(method.Result) == "System.Boolean")
                {
                    string curRel = rel;
                    Register tracked = dest.GetFullRegister();
                    bool ok = true;
                    bool pastSet = false;
                    foreach (var ins in setBlock.Instructions)
                    {
                        if (ins.IP == setSite) { pastSet = true; continue; }
                        if (!pastSet || ins.FlowControl == FlowControl.Return) continue;
                        if (ins.FlowControl != FlowControl.Next) { ok = false; break; }
                        if (ins.Mnemonic == Mnemonic.Xor && ins.Op0Kind == OpKind.Register && ins.Op0Register.GetFullRegister() == tracked && ins.Op1Kind == OpKind.Immediate8 && ins.GetImmediate(1) == 1)
                        {
                            curRel = VectorAxisCompareParity.Negate(curRel);
                            continue;
                        }
                        if (ins.Mnemonic is Mnemonic.Movzx or Mnemonic.Mov && ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register && ins.Op1Register.GetFullRegister() == tracked)
                        {
                            tracked = ins.Op0Register.GetFullRegister();
                            continue;
                        }
                        if (info.GetInfo(ins).GetUsedRegisters().Any(r => r.Access != OpAccess.Read && r.Register.GetFullRegister() == tracked))
                        {
                            ok = false;
                            break;
                        }
                    }
                    if (ok && tracked == Register.RAX)
                    {
                        resolvedRel = curRel;
                        isReturnOrGuard = true;
                    }
                }
                vectorAxisCompares.Add(VectorAxisCompareParity.Canonicalize(setSite, cmp.LeftSource, cmp.LeftAxis, cmp.RightSource, cmp.RightAxis, resolvedRel, isReturnOrGuard));
            }
            HashSet<string> openGenericParams = new(StringComparer.Ordinal);
            void CollectContainerParams(int containerIdx)
            {
                if (containerIdx < 0) return;
                var gp = metadata.Containers[containerIdx].Parameters;
                for (int gi = 0; gi < gp.Count; gi++)
                    openGenericParams.Add(metadata.GenericParameters[gp.Start + gi].Name);
            }
            CollectContainerParams(metadata.Types[method.Owner].Container);
            CollectContainerParams(method.Container);
            var (collectionAddLiterals, unresolvedCollectionAddTypes, collectionAddPartial, tailMergeCallArgs, tailMergeReturnValues) = ExtractNativeCallImmediates(
                projected,
                calls,
                abi,
                info,
                blockEntryInts,
                elementType => ClassifyNativeCollectionElement(elementType, openGenericParams),
                types.Type(method.Result),
                physical.Complete && !physical.Handler);
            string methodReturnType = types.Type(method.Result);
            bool completeNonOpaque = physical.Complete && !physical.Handler;
            var guardReturnChoices = GuardReturnAnalysis.Extract(
                projected,
                calls,
                info,
                completeNonOpaque && ClassifyNativeCollectionElement(methodReturnType, openGenericParams) == CollectionElementKind.Tracked);
            bool isSysVSseStructReturn = abi.PacksVector3InXmm && (
                methodReturnType is "UnityEngine.Vector2" or "UnityEngine.Vector3" or "UnityEngine.Quaternion" or "UnityEngine.Color" ||
                (typesByName[methodReturnType].ToArray() is [int retTypeIdx] &&
                    (metadata.Types[retTypeIdx].Bits & 1) != 0 && (metadata.Types[retTypeIdx].Bits & 2) == 0 &&
                    types.ValueSize(retTypeIdx) is > 0 and <= 16));
            bool methodReturnsRax = methodReturnType != "System.Void"
                && methodReturnType is not ("System.Single" or "System.Double")
                && !isSysVSseStructReturn
                && types.NeedsBuffer(method.Result) == false;
            var consumedQueryCalls = ExtractNativeConsumedQueryCalls(
                projected,
                calls,
                info,
                completeNonOpaque,
                methodReturnsRax,
                nullTrapBlocks,
                firstArgReg,
                entries);
            var numericCompares = CompareDirectionParity.ExtractNative(projected, contractFlow, predicates, contractFields, contractReturns.ToList(), rawNumericCompares, fieldKeyByReadSite, info);
            var arithmeticOps = ArithmeticOpParity.FilterNative(projected, rawArithmeticOps, fields, info);
            var tryBlocks = image.TryBlocks(entry);
            Dictionary<ulong, PhysicalMethod>? handlerTraces = evidence && tryBlocks.Length != 0 ? [] : null;
            Win64Layout? Layout()
            {
                if (abi is not Win64 || closedSig != null || types.NeedsBuffer(method.Result) is not bool hidden) return null;
                List<Win64Input> inputs = [];
                Dictionary<string, int> sizes = [];
                int position = 0;
                if (hidden) inputs.Add(new(abi.Argument(position++, false).Register, methodReturnType, "result"));
                if ((method.Flags & 16) == 0) position++;
                for (int n = 0; n < method.Parameters.Count && position < 4; n++)
                {
                    string type = types.Type(metadata.Parameters[method.Parameters.Start + n].Type);
                    inputs.Add(new(abi.Argument(position++, type is "System.Single" or "System.Double").Register, type, $"arg{n}"));
                }
                foreach (string type in calls.SelectMany(c => c.Arguments).Where(a => a.Role != "receiver")
                    .Select(a => a.Type).Append(methodReturnType).Distinct())
                    if (!CallAnalysis.IsPrimitiveScalar(type) && type is not ("System.Single" or "System.Double") &&
                        owners.TryGetValue(type, out int id) && metadata.Types[id].Container < 0 &&
                        (metadata.Types[id].Bits & 3) == 1 && types.ValueSize(id) is int size && size is > 0 and <= 256)
                        sizes[type] = size;
                return new([.. inputs], sizes, [.. members])
                {
                    SingleSignMasks = signNegationSites32,
                    DoubleSignMasks = signNegationSites64
                };
            }
            contracts.Add(new(Key(metadata, m), types.Method(m), entry, identity)
            {
                Layout = Layout(),
                Comparisons = comparisons,
                Initializers = [.. initializers.Where(e => live.Contains(e.Site))],
                Specialization = specialization,
                Flow = contractFlow,
                Operations = [.. projected.SelectMany(b => b.Instructions).Where(i => i.Mnemonic is Mnemonic.Add or Mnemonic.Sub or Mnemonic.Mul or Mnemonic.Imul or Mnemonic.Div or Mnemonic.Idiv or Mnemonic.And or Mnemonic.Or or Mnemonic.Xor or Mnemonic.Shl or Mnemonic.Shr or Mnemonic.Sar).Select(i => new NumericOperation(i.IP, i.Mnemonic switch { Mnemonic.Imul => "mul", Mnemonic.Idiv => "div", Mnemonic.Div => "div.un", Mnemonic.Shr => "shr.un", Mnemonic.Sar => "shr", _ => i.Mnemonic.ToString().ToLowerInvariant() }))],
                PInvoke = import,
                BitTestReturn = bitTestReturn,
                AbsoluteValues = [.. absoluteValues],
                MaskTests = [.. maskTests.Where(t => live.Contains(t.Site))],
                FloatBranches = [.. floatBranches.Where(t => live.Contains(t.Site))],
                ScalarOperations = [.. scalarOperations.Where(op => live.Contains(op.Site))],
                RawBlocks = rawBlocks,
                Blocks = projected,
                Switches = contractSwitches,
                Guards = guards,
                ValueSwitches = SparseSwitch.Values(projected),
                DiagnosticReloads = usages.Count >= 3 ? DiagnosticArray.Read(physical.Instructions, [.. usages], calls, arrayNew.Value, assignable.Value) : [],
                Literals = literals.ToArray(),
                Usages = usages.ToArray(),
                SlotAddresses = slotAddresses.ToArray(),
                Fields = contractFields,
                Calls = calls,
                Delegates = delegates,
                DelegateInvokes = rawDelegateInvokes.Count == 0 ? [] : rawDelegateInvokes
                    .Where(d => live.Contains(d.Site))
                    .SelectMany(d => fields.Where(f => f.Access == OpAccess.Read && f.DeclaringType != null && f.Receiver + "." + f.Field == d.Origin)
                        .Take(1)
                        .Select(f => new DelegateInvokeSite(d.Site, f.DeclaringType!, f.Field, d.DelegateType)))
                    .DistinctBy(d => (d.Site, d.DeclaringType, d.Field))
                    .ToArray(),
                Predicates = predicates.ToArray(),
                BoolGuardBranches = boolGuardBranches,
                NumericCompares = numericCompares,
                ArithmeticOps = arithmeticOps,
                NullTraps = unresolvedNullTraps,
                GuardedTraps = [.. guardedTraps],
                NullBranches = liveNullBranches,
                FieldTests = [.. tests.Where(t => live.Contains(t.Site) && live.Contains(t.Read))],
                FloatThresholdCompares = [.. thresholdCompares.Where(c => live.Contains(c.Site) && live.Contains(c.Read))],
                ArrayIndexLoads = [.. arrayIndexLoads.Where(a => live.Contains(a.Site))],
                SwitchCaseWrites = switchCaseWrites,
                VectorAxisCompares = [.. vectorAxisCompares],
                CollectionAddLiterals = collectionAddLiterals,
                UnresolvedCollectionAddTypes = unresolvedCollectionAddTypes,
                CollectionAddPartial = collectionAddPartial,
                TailMergeCallArgs = tailMergeCallArgs,
                TailMergeReturnValues = tailMergeReturnValues,
                GuardReturnChoices = guardReturnChoices,
                ConsumedQueryCalls = consumedQueryCalls,
                Vectors = vectors.ToArray(),
                Returns = contractReturns,
                Unknowns = unknowns.ToArray(),
                Fragments = physical.Fragments,
                CallSites = image.LandingPads(entry),
                TryBlocks = EnrichTryBlocks(entry, tryBlocks, rawBlocks, handlerTraces),
                HandlerTraces = handlerTraces,
                CompleteExtent = physical.Complete,
                OpaqueHandler = physical.Handler,
                Transitions = method.Name == "MoveNext" ? fields.Where(f => f.Field == "<>1__state" && f.Value != null && f.Receiver == "this").Select(f => new StateTransition(f.Site, f.Value!)).ToArray() : []
            });
        }
        Body(index);
        var parent = metadata.Methods[index];
        var siblings = metadata.Types[parent.Owner].Methods;
        bool unique = Enumerable.Range(siblings.Start, siblings.Count).Count(m => metadata.Methods[m].Name == parent.Name) == 1;
        var root = contracts[0];
        foreach (int m in generated[(parent.Owner,parent.Name)])
        {
            var child = metadata.Methods[m];
            bool state = child.Name == "MoveNext";
            bool witnessed = root.Usages.Any(u => u.Usage.Kind == 3 && u.Usage.Index == m || u.Usage.Kind == 6 && reg.Specs[u.Usage.Index].Method == m || state && u.Usage.Kind is 1 or 2 && u.Usage.Value == types.Name(child.Owner))
                || root.Calls.Any(c => c.Candidates is [var target] && target == types.Method(m)) || root.Delegates.Any(d => d.Method == types.Method(m));
            if (unique || witnessed) Body(m);
        }
        return contracts.ToArray();
    }

    enum CollectionElementKind { Skip, Tracked, Unresolved, OpenGeneric }

    CollectionElementKind ClassifyNativeCollectionElement(string elementType, HashSet<string> openGenericParams)
    {
        if (elementType == "System.Int32") return CollectionElementKind.Tracked;
        if (openGenericParams.Contains(elementType)) return CollectionElementKind.OpenGeneric;
        int[] matching = [.. typesByName[elementType]];
        if (matching.Length == 0)
        {
            if (elementType.StartsWith("System.", StringComparison.Ordinal) || elementType.IndexOfAny(['[', '<', '&', '*']) >= 0)
                return CollectionElementKind.Skip;
            return CollectionElementKind.OpenGeneric;
        }
        if (matching.Length > 1)
            return matching.All(t => (metadata.Types[t].Bits & 2) == 0) ? CollectionElementKind.Skip : CollectionElementKind.Unresolved;
        var row = metadata.Types[matching[0]];
        if ((row.Bits & 2) == 0) return CollectionElementKind.Skip;
        string underlying = row.Element >= 0 ? types.Type(row.Element) : "";
        return underlying is "System.Int32" or "System.UInt32" ? CollectionElementKind.Tracked : CollectionElementKind.Unresolved;
    }

    static readonly Register[] GeneralRegisters =
    [
        Register.RAX, Register.RBX, Register.RCX, Register.RDX,
        Register.RSI, Register.RDI, Register.R8, Register.R9,
        Register.R10, Register.R11, Register.R12, Register.R13,
        Register.R14, Register.R15
    ];

    static (CollectionAddLiteral[] Literals, string[] UnresolvedTypes, bool Partial, TailMergeCallArgs[] TailMergeArgs, int[] TailMergeReturns) ExtractNativeCallImmediates(
        BasicBlock[] projected,
        CallSite[] calls,
        IAbiLowering abi,
        InstructionInfoFactory info,
        Dictionary<ulong, Dictionary<Register, int>> blockEntryInts,
        Func<string, CollectionElementKind> classifyElement,
        string returnType,
        bool completeNonOpaque)
    {
        bool checkReturns = completeNonOpaque &&
            classifyElement(returnType) == CollectionElementKind.Tracked &&
            !projected.Any(b => b.Edges.Any(e => e.Kind == "tail call")) &&
            !projected.Any(b => b.Edges.Length == 0 && (b.Instructions.Length == 0 || b.Instructions[^1].FlowControl != FlowControl.Return));
        if (calls.Length == 0 && !checkReturns) return ([], [], false, [], []);

        var byStart = projected.ToDictionary(b => b.Start);
        var blockBySite = projected.SelectMany(b => b.Instructions.Select(i => (i.IP, Block: b))).ToDictionary(p => p.IP, p => p.Block);
        Dictionary<ulong, HashSet<ulong>> preds = projected.ToDictionary(b => b.Start, _ => new HashSet<ulong>());
        foreach (var b in projected)
            foreach (var e in b.Edges)
                if (e.Kind != "tail call" && preds.TryGetValue(e.Target, out var set))
                    set.Add(b.Start);

        var volatileRegs = abi.VolatileRegisters.Select(r => r.GetFullRegister()).ToHashSet();
        var valueArgReg = abi.Argument(1, false).Register.GetFullRegister();

        static bool WritesRegister(InstructionInfoFactory infoFactory, Instruction ins, Register target) =>
            infoFactory.GetInfo(ins).GetUsedRegisters().Any(r => r.Access is not (OpAccess.Read or OpAccess.CondRead) && r.Register.GetFullRegister() == target);

        bool TryCollectBackwardImmediates(BasicBlock callBlock, int startIndex, Register initialReg, out int[] resolved)
        {
            const int MaxSteps = 16;
            int steps = 0;
            HashSet<(ulong BlockStart, Register Reg)> active = [];
            Dictionary<(ulong BlockStart, Register Reg), int[]> memo = [];

            bool Resolve(BasicBlock block, int fromIdx, Register reg, out int[] values)
            {
                values = [];
                if (++steps > MaxSteps) return false;
                Register cur = reg;
                for (int k = fromIdx; k >= 0; k--)
                {
                    var ins = block.Instructions[k];
                    if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
                    {
                        if (volatileRegs.Contains(cur)) return false;
                        continue;
                    }
                    if (!WritesRegister(info, ins, cur)) continue;
                    if (ins.Mnemonic is Mnemonic.Xor or Mnemonic.Sub &&
                        ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register &&
                        ins.Op0Register == ins.Op1Register && ins.Op0Register.GetSize() >= 4 &&
                        ins.Op0Register.GetFullRegister() == cur)
                    {
                        values = [0];
                        return true;
                    }
                    if (ins.Mnemonic == Mnemonic.Or &&
                        ins.Op0Kind == OpKind.Register && ins.Op0Register.GetSize() >= 4 &&
                        ins.Op0Register.GetFullRegister() == cur &&
                        ins.Op1Kind is OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32 or OpKind.Immediate32to64 &&
                        unchecked((int)ins.GetImmediate(1)) == -1)
                    {
                        values = [-1];
                        return true;
                    }
                    if (ins.Mnemonic == Mnemonic.Mov &&
                        ins.Op0Kind == OpKind.Register && ins.Op0Register.GetSize() >= 4 &&
                        ins.Op0Register.GetFullRegister() == cur &&
                        ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate32to64 or OpKind.Immediate64)
                    {
                        values = [unchecked((int)ins.GetImmediate(1))];
                        return true;
                    }
                    if (ins.Mnemonic is Mnemonic.Mov or Mnemonic.Movsxd &&
                        ins.Op0Kind == OpKind.Register && ins.Op0Register.GetSize() >= 4 &&
                        ins.Op0Register.GetFullRegister() == cur &&
                        ins.Op1Kind == OpKind.Register && ins.Op1Register.GetSize() >= 4)
                    {
                        cur = ins.Op1Register.GetFullRegister();
                        continue;
                    }
                    return false;
                }

                if (blockEntryInts.TryGetValue(block.Start, out var entryInts) && entryInts.TryGetValue(cur, out int entryConst))
                {
                    values = [entryConst];
                    return true;
                }
                if (!preds.TryGetValue(block.Start, out var blockPreds) || blockPreds.Count == 0)
                    return false;

                var key = (block.Start, cur);
                if (memo.TryGetValue(key, out var cached))
                {
                    values = cached;
                    return true;
                }
                if (!active.Add(key)) return false;

                List<int> collected = [];
                foreach (ulong predStart in blockPreds.Order())
                {
                    var predBlock = byStart[predStart];
                    if (!Resolve(predBlock, predBlock.Instructions.Length - 1, cur, out var predValues))
                    {
                        active.Remove(key);
                        return false;
                    }
                    collected.AddRange(predValues);
                }
                active.Remove(key);
                values = [.. collected.Distinct()];
                memo[key] = values;
                return values.Length != 0;
            }

            return Resolve(callBlock, startIndex, initialReg, out resolved);
        }

        List<CollectionAddLiteral> results = [];
        HashSet<string> unresolvedTypes = new(StringComparer.Ordinal);
        bool partial = false;
        List<TailMergeCallArgs> tailMergeResults = [];
        bool isWin64 = abi is Win64;
        foreach (var call in calls)
        {
            if (call.Candidates.Length != 1)
            {
                if (call.Candidates.Any(c => CollectionAddParity.TryGetCollectionAddElementType(c, out _)))
                    partial = true;
                continue;
            }
            if (CollectionAddParity.TryGetCollectionAddElementType(call.Candidates[0], out string? elementType))
            {
                if (elementType == null || call.Result == null)
                {
                    partial = true;
                    continue;
                }

                var kind = classifyElement(elementType);
                if (kind == CollectionElementKind.Skip) continue;
                if (kind == CollectionElementKind.OpenGeneric)
                {
                    partial = true;
                    continue;
                }
                if (kind == CollectionElementKind.Unresolved)
                {
                    unresolvedTypes.Add(elementType);
                    continue;
                }

                var valueArg = call.Arguments.FirstOrDefault(a => !a.IsImplicit);
                if (valueArg is { Value: { Kind: "integer" } direct })
                {
                    results.Add(new(call.Site, elementType, unchecked((int)direct.Bits)));
                    continue;
                }

                if (valueArg is { Value: null } && blockBySite.TryGetValue(call.Site, out var addBlock))
                {
                    int addIndex = Array.FindIndex(addBlock.Instructions, ins => ins.IP == call.Site);
                    if (addIndex >= 0 && TryCollectBackwardImmediates(addBlock, addIndex - 1, valueArgReg, out var resolved))
                    {
                        foreach (int imm in resolved)
                            results.Add(new(call.Site, elementType, imm));
                        continue;
                    }
                }

                unresolvedTypes.Add(elementType);
                continue;
            }

            if (!isWin64 || call.Result == null)
                continue;
            string callee = CallSite.Signature(call.Candidates[0]);
            if (TailMergeCallArgParity.IsExcludedCallee(callee))
                continue;
            if (!blockBySite.TryGetValue(call.Site, out var callBlock))
                continue;
            int callIndex = Array.FindIndex(callBlock.Instructions, ins => ins.IP == call.Site);
            if (callIndex < 0)
                continue;

            int formalSlot = 0;
            foreach (var arg in call.Arguments)
            {
                if (arg.IsImplicit)
                    continue;
                int argSlot = formalSlot++;
                if (arg.Position >= 4 || arg.Value != null)
                    continue;
                if (classifyElement(arg.Type) != CollectionElementKind.Tracked)
                    continue;
                var argReg = abi.Argument(arg.Position, false).Register.GetFullRegister();
                if (TryCollectBackwardImmediates(callBlock, callIndex - 1, argReg, out var resolved) && resolved.Length >= 2)
                    tailMergeResults.Add(new(call.Site, callee, argSlot, [.. resolved.Order()]));
            }
        }

        int[] tailMergeReturnValues = [];
        if (checkReturns)
        {
            var retBlocks = projected.Where(b => b.Instructions.Length > 0 && b.Instructions[^1].FlowControl == FlowControl.Return).ToArray();
            if (retBlocks.Length > 0)
            {
                HashSet<int> returnImmediates = [];
                bool allResolved = true;
                foreach (var retBlock in retBlocks)
                {
                    if (!TryCollectBackwardImmediates(retBlock, retBlock.Instructions.Length - 2, Register.RAX, out var resolved))
                    {
                        allResolved = false;
                        break;
                    }
                    returnImmediates.UnionWith(resolved);
                }
                if (allResolved && returnImmediates.Count >= 2)
                    tailMergeReturnValues = [.. returnImmediates.Order()];
            }
        }

        return ([.. results], [.. unresolvedTypes.Order(StringComparer.Ordinal)], partial, [.. tailMergeResults], tailMergeReturnValues);
    }

    static QueryCallSite[] ExtractNativeConsumedQueryCalls(
        BasicBlock[] projected,
        CallSite[] calls,
        InstructionInfoFactory info,
        bool completeNonOpaque,
        bool methodReturnsRax,
        HashSet<ulong> nullTrapBlocks,
        Register firstArgReg,
        HashSet<ulong> entries)
    {
        if (!completeNonOpaque || calls.Length == 0)
            return [];

        var byStart = projected.ToDictionary(b => b.Start);
        var blockBySite = projected.SelectMany(b => b.Instructions.Select(i => (i.IP, Block: b))).ToDictionary(p => p.IP, p => p.Block);

        static bool IsNullCheckGuard(BasicBlock block, int testIndex, Dictionary<ulong, BasicBlock> byStart, HashSet<ulong> nullTrapBlocks, Register firstArgReg, HashSet<ulong> entries, InstructionInfoFactory info, out ulong nonNullTarget)
        {
            nonNullTarget = 0;
            var test = block.Instructions[testIndex];
            if (!RuntimeGuards.IsNullTest(test, out var testedReg) || testedReg != Register.RAX)
                return false;
            var branch = block.Instructions[^1];
            if (testIndex >= block.Instructions.Length - 1 || branch.Mnemonic is not (Mnemonic.Je or Mnemonic.Jne))
                return false;
            for (int m = testIndex + 1; m < block.Instructions.Length - 1; m++)
            {
                var mid = block.Instructions[m];
                if (mid.FlowControl != FlowControl.Next || mid.RflagsModified != 0 || mid.RflagsRead != 0)
                    return false;
                if (info.GetInfo(mid).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == Register.RAX))
                    return false;
            }
            ulong nullTarget = branch.Mnemonic == Mnemonic.Je ? branch.NearBranchTarget : branch.NextIP;
            nonNullTarget = branch.Mnemonic == Mnemonic.Je ? branch.NextIP : branch.NearBranchTarget;
            if (nullTrapBlocks.Contains(nullTarget))
                return true;
            if (!byStart.TryGetValue(nullTarget, out var trapBlock) || trapBlock.Edges.Length != 0)
                return false;
            if (trapBlock.Instructions is [var raise2, { Mnemonic: Mnemonic.Int3 or Mnemonic.Ud2 }])
                return raise2.FlowControl == FlowControl.Call && !entries.Contains(raise2.NearBranchTarget);
            if (trapBlock.Instructions is [{ Mnemonic: Mnemonic.Xor, Op0Kind: OpKind.Register, Op1Kind: OpKind.Register } zero, var raise3, { Mnemonic: Mnemonic.Int3 or Mnemonic.Ud2 }])
                return zero.Op0Register == zero.Op1Register && zero.Op0Register.GetFullRegister() == firstArgReg.GetFullRegister() &&
                    raise3.FlowControl == FlowControl.Call && !entries.Contains(raise3.NearBranchTarget);
            return false;
        }

        static bool IsRaxConsumed(BasicBlock startBlock, int startIndex, Dictionary<ulong, BasicBlock> byStart, HashSet<ulong> nullTrapBlocks, Register firstArgReg, HashSet<ulong> entries, InstructionInfoFactory info, bool methodReturnsRax)
        {
            Queue<(BasicBlock Block, int Index)> work = [];
            HashSet<ulong> visited = [];
            work.Enqueue((startBlock, startIndex));
            int steps = 0;
            while (work.TryDequeue(out var item) && ++steps <= 16)
            {
                var (block, idx) = item;
                bool clobbered = false;
                for (int k = idx; k < block.Instructions.Length; k++)
                {
                    var ins = block.Instructions[k];
                    if (ins.FlowControl == FlowControl.Return)
                    {
                        if (methodReturnsRax) return true;
                        clobbered = true;
                        break;
                    }
                    if (IsNullCheckGuard(block, k, byStart, nullTrapBlocks, firstArgReg, entries, info, out ulong nonNullTarget))
                    {
                        if (byStart.TryGetValue(nonNullTarget, out var next) && visited.Add(next.Start))
                            work.Enqueue((next, 0));
                        clobbered = true;
                        break;
                    }
                    if ((ins.Mnemonic is Mnemonic.Xor or Mnemonic.Sub or Mnemonic.Sbb &&
                        ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register &&
                        ins.Op0Register == ins.Op1Register && ins.Op0Register.GetFullRegister() == Register.RAX &&
                        ins.Op0Register != Register.AH) ||
                        (ins.Mnemonic == Mnemonic.Or &&
                        ins.Op0Kind == OpKind.Register && ins.Op0Register.GetFullRegister() == Register.RAX &&
                        ins.Op0Register.GetSize() >= 4 && Amd64.TryGetImmediate(ins, 1, out ulong orImm) &&
                        unchecked((int)orImm) == -1))
                    {
                        clobbered = true;
                        break;
                    }
                    var used = info.GetInfo(ins).GetUsedRegisters();
                    bool readsRax = false;
                    bool writesRax = false;
                    foreach (var r in used)
                    {
                        if (r.Register.GetFullRegister() != Register.RAX) continue;
                        if (r.Access is OpAccess.Read or OpAccess.CondRead or OpAccess.ReadWrite or OpAccess.ReadCondWrite)
                            readsRax = true;
                        else if (r.Access == OpAccess.Write && r.Register != Register.AH)
                            writesRax = true;
                    }
                    if (readsRax) return true;
                    if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall || writesRax)
                    {
                        clobbered = true;
                        break;
                    }
                }
                if (clobbered) continue;
                foreach (var edge in block.Edges)
                    if (edge.Kind != "tail call" && byStart.TryGetValue(edge.Target, out var next) && visited.Add(next.Start))
                        work.Enqueue((next, 0));
            }
            return false;
        }

        List<QueryCallSite> results = [];
        foreach (var call in calls)
        {
            if (call.Candidates is not [var rawCallee])
                continue;
            if (call.Result is not { Register: Register.RAX, Indirect: false })
                continue;
            string callee = CallSite.Signature(rawCallee);
            if (!DiscardedQueryParity.IsQueryCallee(callee))
                continue;
            if (call.Arguments.Any(a => !a.IsImplicit && a.Type.EndsWith('&')))
                continue;
            if (!blockBySite.TryGetValue(call.Site, out var callBlock))
                continue;
            int callIndex = Array.FindIndex(callBlock.Instructions, i => i.IP == call.Site);
            if (callIndex < 0)
                continue;

            if (IsRaxConsumed(callBlock, callIndex + 1, byStart, nullTrapBlocks, firstArgReg, entries, info, methodReturnsRax))
                results.Add(new(call.Site, callee));
        }

        return [.. results];
    }

    static (List<(long CaseValue, ulong Target, ulong DispatchSite)> Cases, HashSet<ulong> Defaults) ExtractNativeDispatchCases(BasicBlock[] projected, SwitchMap[] switches, IAbiLowering abi, InstructionInfoFactory info)
    {
        List<(long CaseValue, ulong Target, ulong DispatchSite)> cases = [];
        HashSet<ulong> defaults = [];
        foreach (var map in switches)
        {
            defaults.Add(map.Default);
            foreach (var arm in map.Arms)
                if (arm.Kind == "case" && arm.Cases is [long caseValue])
                    cases.Add((caseValue, arm.Target, map.Site));
        }

        if (projected.Length == 0) return (cases, defaults);
        var byStart = projected.ToDictionary(b => b.Start);
        Dictionary<ulong, int> inDegree = projected.ToDictionary(b => b.Start, _ => 0);
        Dictionary<ulong, List<ulong>> preds = projected.ToDictionary(b => b.Start, _ => new List<ulong>());
        foreach (var b in projected)
        {
            foreach (var e in b.Edges)
            {
                if (inDegree.ContainsKey(e.Target))
                {
                    inDegree[e.Target]++;
                    preds[e.Target].Add(b.Start);
                }
            }
        }
        var volatileRegs = abi.VolatileRegisters.Select(r => r.GetFullRegister()).ToHashSet();
        ulong entryStart = projected[0].Start;

        bool IsCleanChainStart(BasicBlock startBlock, string key)
        {
            if (key.StartsWith("m:", StringComparison.Ordinal))
                return startBlock.Start == entryStart || !preds[startBlock.Start].Any(p => byStart[p].Instructions.Any(ins => ins.Mnemonic is Mnemonic.Sub or Mnemonic.Dec or Mnemonic.Add or Mnemonic.Inc));
            if (!key.StartsWith("r:", StringComparison.Ordinal) || !Enum.TryParse<Register>(key.AsSpan(2), out var targetReg))
                return false;

            for (int idx = startBlock.Instructions.Length - 3; idx >= 0; idx--)
            {
                var ins = startBlock.Instructions[idx];
                if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
                {
                    if (volatileRegs.Contains(targetReg)) return false;
                    continue;
                }
                bool writesReg = info.GetInfo(ins).GetUsedRegisters().Any(r => r.Access is not (OpAccess.Read or OpAccess.CondRead) && r.Register.GetFullRegister() == targetReg);
                if (!writesReg) continue;
                return ins.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx or Mnemonic.Movsx or Mnemonic.Movsxd &&
                    ins.Op0Kind == OpKind.Register && ins.Op0Register.GetFullRegister() == targetReg;
            }

            if (startBlock.Start == entryStart) return true;
            HashSet<ulong> visited = [];
            Queue<ulong> back = new();
            foreach (ulong p in preds[startBlock.Start]) back.Enqueue(p);
            bool reachedEntry = false;
            while (back.TryDequeue(out ulong cur))
            {
                if (!visited.Add(cur)) continue;
                if (cur == entryStart) reachedEntry = true;
                var blk = byStart[cur];
                foreach (var ins in blk.Instructions)
                {
                    if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
                    {
                        if (volatileRegs.Contains(targetReg)) return false;
                        continue;
                    }
                    if (info.GetInfo(ins).GetUsedRegisters().Any(r => r.Access is not (OpAccess.Read or OpAccess.CondRead) && r.Register.GetFullRegister() == targetReg))
                        return false;
                }
                foreach (ulong p in preds[cur]) back.Enqueue(p);
            }
            return reachedEntry;
        }

        static (string Key, long Value, long NextOffset)? ReadDispatchStep(BasicBlock block, string? expectedKey, long offset)
        {
            if (block.Instructions.Length < 2) return null;
            var jump = block.Instructions[^1];
            if (jump.Mnemonic is not (Mnemonic.Je or Mnemonic.Jne)) return null;
            var test = block.Instructions[^2];
            if (test.Mnemonic == Mnemonic.Cmp && test.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)
            {
                string? key = test.Op0Kind == OpKind.Register
                    ? "r:" + test.Op0Register.GetFullRegister()
                    : test.Op0Kind == OpKind.Memory && test.MemoryIndex == Register.None && test.SegmentPrefix == Register.None && test.MemoryBase != Register.None
                        ? $"m:{test.MemoryBase.GetFullRegister()}:{test.MemoryDisplacement64:X}"
                        : null;
                if (key == null || expectedKey != null && key != expectedKey) return null;
                long imm = unchecked((int)test.GetImmediate(1));
                return (key, offset + imm, offset);
            }
            if (test.Mnemonic == Mnemonic.Test && test.Op0Kind == OpKind.Register && test.Op1Kind == OpKind.Register && test.Op0Register == test.Op1Register)
            {
                string key = "r:" + test.Op0Register.GetFullRegister();
                if (expectedKey != null && key != expectedKey) return null;
                return (key, offset, offset);
            }
            if (test.Op0Kind == OpKind.Register)
            {
                string key = "r:" + test.Op0Register.GetFullRegister();
                if (expectedKey != null && key != expectedKey) return null;
                if (test.Mnemonic == Mnemonic.Dec)
                    return (key, offset + 1, offset + 1);
                if (test.Mnemonic == Mnemonic.Sub && test.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)
                {
                    long delta = unchecked((int)test.GetImmediate(1));
                    if (delta > 0) return (key, offset + delta, offset + delta);
                }
            }
            return null;
        }

        HashSet<ulong> consumedChainBlocks = [];
        foreach (var startBlock in projected)
        {
            if (consumedChainBlocks.Contains(startBlock.Start)) continue;
            if (ReadDispatchStep(startBlock, null, 0) is not { } first) continue;
            if (!IsCleanChainStart(startBlock, first.Key)) continue;
            List<(long CaseValue, ulong Target, ulong DispatchSite)> chain = [];
            HashSet<ulong> visited = [];
            string key = first.Key;
            long offset = 0;
            BasicBlock? cur = startBlock;
            ulong lastElseTarget = 0;
            while (cur != null && visited.Add(cur.Start))
            {
                if (cur != startBlock && (inDegree[cur.Start] != 1 || cur.Instructions.Length > 3)) break;
                if (ReadDispatchStep(cur, key, offset) is not { } step) break;
                var jump = cur.Instructions[^1];
                ulong eqTarget = jump.Mnemonic == Mnemonic.Je ? jump.NearBranchTarget : jump.NextIP;
                ulong neTarget = jump.Mnemonic == Mnemonic.Je ? jump.NextIP : jump.NearBranchTarget;
                chain.Add((step.Value, eqTarget, jump.IP));
                offset = step.NextOffset;
                lastElseTarget = neTarget;
                cur = byStart.TryGetValue(neTarget, out var nextBlock) ? nextBlock : null;
            }
            if (chain.Select(c => c.CaseValue).Distinct().Count() >= 2)
            {
                consumedChainBlocks.UnionWith(visited);
                cases.AddRange(chain);
                if (lastElseTarget != 0) defaults.Add(lastElseTarget);
            }
        }
        return (cases, defaults);
    }

    internal static bool IsAbsoluteMask(Mnemonic op, ReadOnlySpan<byte> mask)
    {
        if (mask.Length != 16 || op is not (Mnemonic.Andps or Mnemonic.Andpd)) return false;
        ulong expected = op == Mnemonic.Andps ? 0x7FFFFFFF7FFFFFFFUL : 0x7FFFFFFFFFFFFFFFUL;
        return BinaryPrimitives.ReadUInt64LittleEndian(mask) == expected && BinaryPrimitives.ReadUInt64LittleEndian(mask[8..]) == expected;
    }

    internal static bool IsSignMask32(ReadOnlySpan<byte> mask) =>
        mask.Length == 16 && BinaryPrimitives.ReadUInt32LittleEndian(mask) == 0x80000000U;

    internal static bool IsSignMask64(ReadOnlySpan<byte> mask) =>
        mask.Length == 16 && BinaryPrimitives.ReadUInt64LittleEndian(mask) == 0x8000000000000000UL;

    internal static string PredicateText(Predicate p, Func<int, string?>? symbol = null)
    {
        if (p.Flags?.Mnemonic is Mnemonic.Comiss or Mnemonic.Ucomiss or Mnemonic.Comisd or Mnemonic.Ucomisd &&
            p.Condition is not (Mnemonic.Jrcxz or Mnemonic.Jecxz or Mnemonic.Loop or Mnemonic.Loope or Mnemonic.Loopne))
        {
            string outcome = (NumericTestParity.FloatOutcomes(p.Condition) & 8) != 0 ? "taken" : "fallthrough";
            return $"if ({p.Condition} flags) [NaN -> {outcome}]";
        }
        if (p.Flags is not { } flags || flags.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test)) return $"if ({p.Condition} flags)";
        string Operand(int n)
        {
            if (symbol?.Invoke(n) is string name) return name;
            var output = new StringOutput();
            new IntelFormatter().FormatOperand(flags, output, n);
            return output.ToString();
        }
        string left = Operand(0), right = Operand(1);
        if (flags.Mnemonic == Mnemonic.Test) { left = $"({left} & {right})"; right = "0"; }
        string relation = p.Condition switch
        {
            Mnemonic.Je => "==",
            Mnemonic.Jne => "!=",
            Mnemonic.Ja or Mnemonic.Jg => ">",
            Mnemonic.Jae or Mnemonic.Jge => ">=",
            Mnemonic.Jb or Mnemonic.Jl => "<",
            Mnemonic.Jbe or Mnemonic.Jle => "<=",
            _ => ""
        };
        if (relation.Length == 0) return $"if ({p.Condition} flags)";
        if (p.Condition is Mnemonic.Ja or Mnemonic.Jae or Mnemonic.Jb or Mnemonic.Jbe) { left = $"unsigned({left})"; right = $"unsigned({right})"; }
        return $"if ({left} {relation} {right})";
    }

    public static string Render(IBinaryImage image, Metadata metadata, Registration reg, RuntimeTypes types, string key) => Render(image.Base, key, Extract(image, metadata, reg, types, key, resolveGenericSpecialization: true));

    public static string Render(ulong imageBase, string key, MethodContract[] contracts, bool compact = false)
    {
        var output = new StringBuilder();
        string Site(ulong ip) => compact ? $"{ip - imageBase:X}" : $"0x{ip - imageBase:X8}";
        foreach (var c in contracts)
        {
            if (c.Key != key) output.AppendLine("generated child");
            output.AppendLine(c.Key).AppendLine(c.Signature);
            if (c.Specialization is { } spec) output.AppendLine($"specialization {spec.Signature} at {Site(spec.Entry)}");
            if (c.PInvoke is { } import) output.AppendLine(import.Describe());
            if (c.Blocks.Length >= 2 && c.Signature.Contains("::MoveNext()->", StringComparison.Ordinal))
            {
                bool isAsync = c.Signature.EndsWith("->System.Void", StringComparison.Ordinal);
                bool isIterator = c.Signature.EndsWith("->System.Boolean", StringComparison.Ordinal);
                if ((isAsync || isIterator) && StateDispatch.TryExtractNative(c, isAsync) is { } dispatch)
                    output.AppendLine("state dispatch: " + string.Join(", ", dispatch.OrderedStates.Select(s => $"{s} -> {Site(dispatch.Entries[s])}")));
            }
            var notes = new Dictionary<ulong, string>();
            void Note(ulong ip, string note) => notes[ip] = notes.TryGetValue(ip, out var prior) ? prior + "; " + note : note;
            if (c.AbsoluteValues.Length != 0)
                foreach (var i in c.Blocks.SelectMany(b => b.Instructions).Where(i => c.AbsoluteValues.Contains(i.IP)))
                    Note(i.IP, $"{i.Op0Register} = {(i.Mnemonic == Mnemonic.Andps ? "Mathf" : "Math")}.Abs({i.Op0Register});");
            foreach (var l in c.Literals) Note(l.Site, $"{l.Text} bits 0x{l.Bits:X}");
            foreach (var f in c.Fields) Note(f.Site, f.Value != null ? $"{f.Receiver}.{f.Field} = {f.Value};" : $"{f.Access} {f.Receiver}.{f.Field}: {f.Type}");
            foreach (var call in c.Calls)
            {
                Note(call.Site, call.Candidates.Length == 1 ? $"call {call.Candidates[0]}" : call.RuntimeHelper ?? "unknown call");
                if (call.Result is { } result && result.Register != Register.None) Note(call.Site, $"{result.Type} in {result.Register}" + (result.Indirect ? $" via {result.Buffer?.Text ?? "unknown buffer"}" : ""));
                foreach (var a in call.Arguments) Note(call.Site, $"{a.Role}@{a.Position}={a.Value?.Text ?? "unknown"}" + (a.SecondValue != null ? $",{a.SecondValue.Text}" : ""));
            }
            foreach (var u in c.Usages) Note(u.Site, FormatText(u.Usage.Value));
            foreach (var u in c.SlotAddresses) Note(u.Site, u.Usage.Kind == 5 ? FormatText(u.Usage.Value) : $"&{FormatText(u.Usage.Value)}");
            foreach (var v in c.ValueSwitches) Note(v.Site, $"{v.Destination} = switch {{ case {string.Join(", ", v.Cases)} => {v.CaseValue}, default => {!v.CaseValue} }}");
            foreach (var v in c.Vectors) Note(v.Site, $"Vector3.{v.Axis}");
            foreach (var r in c.Returns) Note(r.Site, $"return {r.Value ?? "unknown"};");
            foreach (var state in c.Transitions) Note(state.Site, $"state = {state.State}");
            foreach (var p in c.Predicates) Note(p.Site, $"{PredicateText(p)} goto {Site(p.Taken)}; else goto {Site(p.Fallthrough)};" + (p.IsNullTrap ? " [null-trap]" : ""));
            foreach (var d in c.Delegates) Note(d.Site, $"bind {d.Method}");
            var trapBlocks = c.Predicates.Where(p => p.IsNullTrap).Select(p => p.Condition == Mnemonic.Je ? p.Taken : p.Fallthrough).ToHashSet();
            foreach (var b in c.Blocks)
            {
                output.AppendLine(trapBlocks.Contains(b.Start) ? $"block {Site(b.Start)} [null-trap]:" : $"block {Site(b.Start)}:");
                foreach (var i in b.Instructions)
                {
                    if (compact) output.AppendLine($"{Site(i.IP)} {(notes.TryGetValue(i.IP, out var summary) ? summary : i.ToString())}");
                    else output.AppendLine(notes.TryGetValue(i.IP, out var note) ? $"  {Site(i.IP)} {note}  // {i}" : $"  {Site(i.IP)} native({i});");
                }
                foreach (var edge in b.Edges) output.AppendLine($"  {edge.Kind} {string.Join(",", edge.Cases)} -> {Site(edge.Target)}");
            }
            foreach (var g in c.Guards) output.AppendLine($"projected {g.Reason}{(g.Reason == "cold null fault" ? " [null-trap]" : "")} {Site(g.Test)} -> {Site(g.UserPath)}");
            RenderHandlers(output, c, Site);
            foreach (var map in c.Switches)
            {
                output.AppendLine($"switch at {Site(map.Site)} {{");
                foreach (var arm in map.Arms) output.AppendLine($"  case {string.Join(", ", arm.Cases)}: goto {Site(arm.Target)};");
                output.AppendLine($"  default: goto {Site(map.Default)};\n}}");
            }
            foreach (var group in c.Literals.GroupBy(l => (l.Width, l.Bits))) output.AppendLine($"literal {group.First().Text} count {group.Count()}");
            foreach (var u in c.Unknowns) output.AppendLine($"unknown: {u.Reason}" + (u.Site == 0 ? "" : $" at {Site(u.Site)}"));
        }
        return output.ToString();
    }

    internal static void RenderHandlers(StringBuilder output, MethodContract c, Func<ulong, string> Site)
    {
        foreach (var eh in c.CallSites) output.AppendLine($"eh [{Site(eh.Start)}, {Site(eh.End)}) -> {(eh.LandingPad != 0 ? Site(eh.LandingPad) : "none")} action {eh.Action}");
        foreach (var tb in c.TryBlocks)
        {
            string ranges = string.Join(", ", tb.Ranges.Select(r => $"[{Site(r.Start)}, {Site(r.End)})"));
            output.AppendLine($"try {ranges} states [{tb.TryLow}..{tb.TryHigh}]:");
            foreach (var h in tb.Handlers)
            {
                string filter = h.CatchTypes.Length != 0
                    ? string.Join(" | ", h.CatchTypes)
                    : h.IsFinallyLowering ? "finally-cleanup" : "unknown";
                string conts = h.Continuations.Length != 0
                    ? " -> cont " + string.Join(", ", h.Continuations.Select(Site))
                    : "";
                output.AppendLine($"  catch ({filter}) handler {Site(h.Funclet)}{conts}");
                foreach (var call in h.Calls)
                    output.AppendLine($"    {Site(call.Site)} call {call.Target}");
            }
        }
    }

    internal static bool IsNumericRmwType(string type) => type is
        "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16" or
        "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or
        "System.Single" or "System.Double";

    static string? NativeRmwDirection(Instruction i, CallFrame frame, int memWidth)
    {
        if (i.Mnemonic == Mnemonic.Inc) return "add";
        if (i.Mnemonic == Mnemonic.Dec) return "sub";
        if (i.Mnemonic is not (Mnemonic.Add or Mnemonic.Sub)) return null;
        bool isAdd = i.Mnemonic == Mnemonic.Add;
        if (i.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate64
            or OpKind.Immediate8to16 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)
        {
            return NormalizeSignedDelta(i.GetImmediate(1), memWidth, isAdd);
        }
        if (i.Op1Kind == OpKind.Register)
        {
            var rhs = frame.Value(i.Op1Register);
            if (rhs is { Kind: "integer" })
                return NormalizeSignedDelta(rhs.Bits, memWidth, isAdd);
            if (rhs?.Kind == "negated")
                return null;
            return isAdd ? "add" : "sub";
        }
        return null;
    }

    internal static int RmwIntegerWidth(string type) => type switch
    {
        "System.Byte" or "System.SByte" => 1,
        "System.Int16" or "System.UInt16" => 2,
        "System.Int32" or "System.UInt32" => 4,
        "System.Int64" or "System.UInt64" => 8,
        _ => 0
    };

    internal static string? NormalizeSignedDelta(ulong raw, int width, bool isAdd)
    {
        long signed = width switch
        {
            1 => unchecked((sbyte)raw),
            2 => unchecked((short)raw),
            4 => unchecked((int)raw),
            8 => unchecked((long)raw),
            _ => 0
        };
        if (signed == 0) return null;
        if (width == 1 && signed == sbyte.MinValue || width == 2 && signed == short.MinValue ||
            width == 4 && signed == int.MinValue || width == 8 && signed == long.MinValue)
            return null;
        return (signed > 0) == isAdd ? "add" : "sub";
    }
}

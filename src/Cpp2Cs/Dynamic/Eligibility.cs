using System.Reflection;
using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

record Leaf(ValueLayout[] Inputs, ValueLayout Result, CallPlan Plan, bool Instance,
    Dictionary<ulong, GuestHelper> Helpers, Dictionary<ulong, ValueLayout> Classes)
{
    public ValueLayout[] Inputs { get; set; } = Inputs;
    public ValueLayout Result { get; set; } = Result;
    internal void Trap(ulong address) => Helpers[address] = (_, _) => throw new InvalidOperationException("unmodeled_access");

    internal bool HasExceptionTrap { get; set; }
    internal bool Constructor { get; init; }
    internal HashSet<(int Owner, int Offset, int Width)> Accesses { get; } = [];
    internal HashSet<(int Owner, int Offset)> StaticAccesses { get; } = [];
    internal StaticSlot[] Statics { get; set; } = [];
    internal int ArgumentCount => Inputs.Length - Statics.Length;
    internal ulong? StaticOffset { get; init; }
    internal Dictionary<ulong, string> Literals { get; } = [];
    internal HashSet<(ulong Slot, ulong Offset)> ClassChecks { get; } = [];
    internal HashSet<ulong> Initialized { get; } = [];
    internal Dictionary<int, Dictionary<int, ulong>> Vtables { get; } = [];
    internal Dictionary<ulong, ulong> ImportReturns { get; } = [];
    internal Dictionary<ulong, VirtualSite> VirtualSites { get; } = [];
    internal HashSet<string> VirtualMethods { get; } = [];

    internal static string VirtualKey(string signature)
    {
        int end = signature.IndexOf('!');
        return end >= 4 && signature.AsSpan(0, end).EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? signature.Remove(end - 4, 4) : signature;
    }

    internal bool RegisterSite(ulong pc, VirtualSite site)
    {
        if (VirtualSites.TryAdd(pc, site)) return true;
        var existing = VirtualSites[pc];
        return Inputs[existing.Input].Definition == Inputs[site.Input].Definition &&
            existing.Register == site.Register && existing.Memory == site.Memory && existing.Target == site.Target;
    }
}

sealed class Eligibility(IBinaryImage image, Metadata metadata, Registration registration, RuntimeTypes types)
{
    internal const int MaxDepth = 8;
    readonly ulong[] entries = registration.Entries.Concat(registration.SpecEntries).Where(a => a != 0).Distinct().Order().ToArray();
    readonly HashSet<ulong> specializations = registration.SpecEntries.Where(e => e != 0).Except(registration.Entries).ToHashSet();
    readonly RuntimeHelpersTable runtime = new(image);
    ulong? staticOffset;
    bool checkedOffset;
    ExceptionExports? exceptions;
    readonly Lazy<Slice> slice = new(() => new(image, metadata, registration, types));
    readonly Dictionary<ulong, string> blocked = registration.Entries.Select((entry, i) => (entry, i))
        .Where(p => p.entry != 0)
        .Select(p => (p.entry, Reason: Blocked(metadata, metadata.Methods[p.i])))
        .Where(p => p.Reason != null).DistinctBy(p => p.entry).ToDictionary(p => p.entry, p => p.Reason!);

    static string? Blocked(Metadata metadata, MethodRow row)
    {
        if ((row.Implementation & (int)MethodImplAttributes.InternalCall) != 0) return "icall";
        if ((row.Flags & (int)MethodAttributes.PinvokeImpl) != 0) return "external_call";
        if (row.Container >= 0 || metadata.Types[row.Owner].Container >= 0) return "generic_method";
        return null;
    }

    public string? Check(int index, out Leaf? leaf)
    {
        leaf = null;
        var row = metadata.Methods[index];
        if (Blocked(metadata, row) is { } reason) return reason;
        if (row.Name == ".cctor") return "constructor";
        bool instance = (row.Flags & (int)MethodAttributes.Static) == 0;
        ulong entry = registration.Entries[index];
        if (entry == 0) return "missing_entry";
        if (row.Parameters.Count > 256) return "unknown_layout";
        try
        {
            if ((row.Flags & (int)MethodAttributes.Virtual) != 0 && types.ConcreteVirtualMethod(row.Owner, row.Slot) != index)
                return "virtual_call";
            ValueLayout Layout(int type) => ValueLayout.Resolve(metadata, types, type);
            var result = Layout(row.Result);
            if (result.ByRef) return "non_blittable";
            List<ValueLayout> inputs = [];
            if (instance)
            {
                var receiver = Layout(metadata.Types[row.Owner].Self);
                if (receiver.Code != 0x12 && !receiver.Composite) return "unsupported_class";
                inputs.Add(receiver with { ByRef = receiver.Composite });
            }
            for (int i = 0; i < row.Parameters.Count; i++)
            {
                var arg = Layout(metadata.Parameters[row.Parameters.Start + i].Type);
                if (arg.Size == 0) return "unknown_layout";
                inputs.Add(arg);
            }
            bool win = image.Format == BinaryFormat.Pe64Win64;
            if (win && types.NeedsBuffer(row.Result) != Win64Call.Indirect(result)) return "unknown_layout";
            Dictionary<ulong, GuestHelper> helpers = [];
            Dictionary<ulong, ValueLayout> classes = [];
            var arguments = inputs.Select(v => v.Argument).ToArray();
            var plan = win ? Win64Call.Build(arguments, result)
                : Arm64Call.Build(arguments, result, image.Format == BinaryFormat.MachOArm);
            if (win && !checkedOffset)
            {
                staticOffset = RuntimeExports.StaticFieldsOffset(image, entries);
                checkedOffset = true;
            }
            Leaf candidate = new([.. inputs], result, plan, instance, helpers, classes)
            {
                Constructor = row.Name == ".ctor", StaticOffset = staticOffset
            };
            string? Slot(ulong address, bool writable)
            {
                if (types.Slot(address) is not { } usage) return writable ? "global_access" : null;
                if (usage.Kind == 5 && win)
                {
                    candidate.Literals[address] = usage.Value;
                    return null;
                }
                if (usage.Kind == 6 || usage.Kind == 3 && (metadata.Methods[usage.Index].Container >= 0 ||
                    metadata.Types[metadata.Methods[usage.Index].Owner].Container >= 0)) return "generic_method";
                if (usage.Kind == 3) return "runtime_metadata";
                if (usage.Kind != 1) return writable ? "global_access" : "runtime_metadata";
                if (win) classes[address] = ValueLayout.Descriptor(metadata, types, usage);
                else
                {
                    var layout = Layout(usage.Index);
                    if (!layout.Reference) return writable ? "global_access" : "runtime_metadata";
                    classes[address] = layout;
                }
                return null;
            }

            string? Import(Instruction op)
            {
                if (op.Code != Code.Call_rm64 || !op.IsIPRelativeMemoryOperand ||
                    runtime.Import(op.IPRelativeMemoryAddress) is not { } helper) return "external_call";
                if (helper.Handler == null) return helper.Reason;
                helpers[op.IP] = helper.Handler;
                candidate.ImportReturns[op.IP] = op.NextIP;
                return null;
            }

            Dictionary<(ulong Address, int Receiver), int> visited = [];
            HashSet<ulong> active = [];
            string? Trace(ulong address, int depth, int receiver = -1)
            {
                if (specializations.Contains(address)) return "generic_method";
                if (blocked.TryGetValue(address, out var skip)) return skip;
                try { image.Read(address, win ? 1 : 4, SectionCharacteristics.MemExecute); }
                catch (InvalidDataException) { return "external_call"; }
                if (runtime.Resolve(address) is { } helper)
                {
                    if (helper.Handler == null || depth == 0) return helper.Reason;
                    helpers[address] = helper.Handler;
                    return null;
                }
                if (depth > MaxDepth || !active.Add(address)) return "call_depth_exceeded";
                if (visited.GetValueOrDefault((address, receiver), -1) < depth)
                {
                    if (visited.Count >= 256) return "call_depth_exceeded";
                    visited[(address, receiver)] = depth;
                    string? Call(ulong target) => Trace(target, depth + 1);
                    string? Dispatch(NativeValue method, ulong pc, int register, bool memory)
                    {
                        if (method.Address < GuestHeap.VtableOffset || method.Address > GuestHeap.VtableOffset + 16UL * 65534 ||
                            (method.Address - GuestHeap.VtableOffset) % 16 != 0) return "virtual_call";
                        int slot = (int)(method.Address - GuestHeap.VtableOffset) / 16;
                        int owner = inputs[method.Input].Definition;
                        if (owner < 0 || types.ConcreteVirtualMethod(owner, slot) is not int target ||
                            win && types.NeedsBuffer(metadata.Methods[target].Result) != false) return "virtual_call";
                        ulong pointer = registration.Entries[target];
                        if (pointer == 0 || runtime.Resolve(pointer) != null) return "virtual_call";
                        if (!candidate.RegisterSite(pc, new(method.Input, register, memory, pointer))) return "virtual_call";
                        if (!candidate.Vtables.TryGetValue(owner, out var table)) candidate.Vtables.Add(owner, table = []);
                        table[slot] = pointer;
                        candidate.VirtualMethods.Add(Leaf.VirtualKey(types.Method(target)));
                        return Trace(pointer, depth + 1, method.Input);
                    }
                    NativeAccess access = new(image, candidate, types, Slot, Dispatch);
                    Dictionary<int, NativeValue> registers = [];
                    if (depth == 0)
                        foreach (var (location, input, _, _) in plan.Inputs)
                            if (inputs[input].Code == 0x12 && location.Register != 0)
                                registers[location.Register] = new(Origin.Receiver, Input: input);
                    if (receiver >= 0)
                        registers[win ? Win64Call.Rcx : Arm64Call.X0] = new(Origin.Receiver, Input: receiver);
                    string? failure = win ? Amd64(PhysicalMethods.TraceFunclet(image, address, entries), Call, access, registers, Import, candidate)
                        : Arm64.Trace(image, address, entries, Call, access, registers);
                    if (failure != null) return failure;
                }
                active.Remove(address);
                return null;
            }

            if (Trace(entry, 0) is { } failure) return failure;
            if (candidate.Classes.Keys.Concat(candidate.Literals.Keys).Any(slot =>
                candidate.Initialized.Any(flag => unchecked(flag - slot) < 8))) return "global_access";
            if (result.Size == 0 && !inputs.Any(i => i.Mutable) && classes.Count == 0) return "unobservable_void";
            leaf = candidate;
            return null;
        }
        catch (InvalidDataException ex)
        {
            return ex.Message is "non_blittable" or "unsupported_class" or "unsupported_array" or "pointer" or
                "global_access" or "generic_method" or "object_depth_exceeded" ? ex.Message : "unknown_layout";
        }
    }

    string? Amd64(PhysicalMethod method, Func<ulong, string?> call, NativeAccess access,
        Dictionary<int, NativeValue> arguments, Func<Instruction, string?> import, Leaf leaf)
    {
        if (method.Handler) return "incomplete_extent";
        if (method.TailTargets.Count > 0) return "external_call";
        InitializationPath? initialization = null;
        if (method.Instructions.Any(i => i.Code == Code.Cmp_rm8_imm8 && i.IsIPRelativeMemoryOperand ||
            i.Mnemonic == Mnemonic.Cmp && i.MemoryDisplacement64 is 224 or 228))
            initialization = slice.Value.InitializedMetadata(method, leaf);
        var addresses = method.Instructions.Select(i => i.IP).ToHashSet();
        HashSet<ulong> targets = [], loopHeaders = [];
        foreach (var op in method.Instructions)
        {
            if (op.FlowControl is not (FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch) ||
                initialization?.Cold.Contains(op.IP) == true) continue;
            ulong target = initialization?.Next.GetValueOrDefault(op.IP, op.NearBranchTarget) ?? op.NearBranchTarget;
            targets.Add(target);
            if (target <= op.IP) loopHeaders.Add(target);
        }
        var info = new InstructionInfoFactory();
        Dictionary<Register, NativeValue> registers = [];
        Dictionary<ulong, Dictionary<Register, NativeValue>> incoming = [];
        void Merge(ulong address)
        {
            if (!incoming.TryGetValue(address, out var saved))
            {
                incoming[address] = registers.Where(p => p.Value.Kind is Origin.Descriptor or Origin.StaticBlock or Origin.Projected)
                    .ToDictionary();
                return;
            }
            foreach (var (reg, value) in saved)
                if (registers.GetValueOrDefault(reg) != value) saved.Remove(reg);
        }
        ulong? trap = null;
        foreach (var (id, value) in arguments)
            registers[Win64Call.ArgumentRegister(id)] = value;
        NativeValue Value(Register reg) => registers.GetValueOrDefault(reg.GetFullRegister());
        ulong? next = null;
        foreach (var op in method.Instructions)
        {
            if (trap == op.IP || initialization?.Cold.Contains(op.IP) == true) continue;
            if (next != null && next != op.IP || targets.Contains(op.IP))
            {
                if (next == op.IP && registers.Values.Any(v => v.ImageDerived)) return "global_access";
                if (next == op.IP) Merge(op.IP);
                // A single forward pass cannot prove that a back edge preserves a register.
                registers = incoming.Remove(op.IP, out var saved) && !loopHeaders.Contains(op.IP) ? saved : [];
            }
            if (initialization != null && initialization.Next.TryGetValue(op.IP, out ulong join))
            {
                if (registers.Values.Any(v => v.ImageDerived)) return "global_access";
                if (join > op.IP) Merge(join);
                next = 0;
                continue;
            }
            next = op.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch ? 0 : op.NextIP;
            if (initialization?.FlagChecks.Contains(op.IP) == true) continue;
            if (op.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch)
            {
                if (registers.Values.Any(v => v.ImageDerived)) return "global_access";
                if (op.NearBranchTarget > op.IP && addresses.Contains(op.NearBranchTarget)) Merge(op.NearBranchTarget);
            }
            if (op.IsPrivileged || op.Mnemonic is Mnemonic.Syscall or Mnemonic.Sysenter or Mnemonic.Rdtsc or
                Mnemonic.Rdtscp or Mnemonic.Rdrand or Mnemonic.Rdseed or Mnemonic.Cpuid or Mnemonic.Int or Mnemonic.Hlt ||
                op.FlowControl is FlowControl.Interrupt or FlowControl.Exception || op.IsStringInstruction)
                return "unsupported_instruction";
            if (op.FlowControl == FlowControl.IndirectBranch) return "external_call";
            if (op.MemorySegment is Register.FS or Register.GS) return "global_access";
            var source = Value(op.MemoryBase);
            if (initialization != null && initialization.ClassChecks.TryGetValue(op.IP, out var reload))
            {
                if (source.Kind != Origin.Descriptor || reload != null && source.Address != reload)
                    return "runtime_metadata";
                leaf.ClassChecks.Add((source.Address, op.MemoryDisplacement64));
            }
            if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
            {
                if (registers.Values.Any(v => v.Kind == Origin.Tainted)) return "global_access";
                string? reason;
                if (op.FlowControl == FlowControl.Call)
                {
                    if (op.Code != Code.Call_rel32_64 || op.NearBranchTarget == op.NextIP) return "external_call";
                    if (addresses.Contains(op.NextIP) && !targets.Contains(op.NextIP) &&
                        image.Read(op.NextIP, 1, SectionCharacteristics.MemExecute)[0] == 0xcc &&
                        Array.BinarySearch(entries, op.NearBranchTarget) < 0 &&
                        ((exceptions ??= new(image, entries)).NullThrow(op.NearBranchTarget) || exceptions.BoundsThrow(op.NearBranchTarget)))
                    {
                        trap = op.NextIP;
                        leaf.HasExceptionTrap = true;
                        leaf.Trap(op.IP);
                        continue;
                    }
                    reason = call(op.NearBranchTarget);
                }
                else if (op.IsIPRelativeMemoryOperand) reason = import(op);
                else
                {
                    if (op.Code != Code.Call_rm64) return "external_call";
                    var target = op.Op0Kind == OpKind.Register ? Value(op.Op0Register) :
                        op.MemoryBase.IsGPR64() && op.MemoryIndex == Register.None ? source.Load(op.MemoryDisplacement64) : default;
                    bool memory = op.Op0Kind == OpKind.Memory;
                    reason = access.VirtualCall(target, Value(Register.RCX), op.IP,
                        Win64Call.GuestRegister(memory ? op.MemoryBase : op.Op0Register), memory);
                }
                if (reason != null) return reason;
                foreach (var (reg, value) in registers.ToArray())
                {
                    if (reg is Register.RBX or Register.RBP or Register.RDI or Register.RSI or >= Register.R12 and <= Register.R15)
                    {
                        if (value.Kind == Origin.Receiver)
                        {
                            registers[reg] = new(Origin.Projected, Input: leaf.Inputs[value.Input].Definition);
                            continue;
                        }
                        if (value.Kind is Origin.Projected or Origin.StaticBlock or Origin.Descriptor) continue;
                    }
                    registers.Remove(reg);
                }
                continue;
            }
            if (op.FlowControl == FlowControl.UnconditionalBranch && !addresses.Contains(op.NearBranchTarget))
            {
                if (op.Code is not (Code.Jmp_rel32_64 or Code.Jmp_rel8_64)) return "external_call";
                if (call(op.NearBranchTarget) is { } skip) return skip;
                continue;
            }
            var effects = info.GetInfo(op);
            bool memoryOperand = Enumerable.Range(0, op.OpCount).Any(i => op.GetOpKind(i) == OpKind.Memory);
            var index = Value(op.MemoryIndex);
            bool lea = op.Mnemonic == Mnemonic.Lea;
            bool derived = lea && (source.ImageDerived || index.ImageDerived);
            foreach (var used in effects.GetUsedRegisters())
            {
                if (used.Access is OpAccess.Write or OpAccess.CondWrite || !Value(used.Register).ImageDerived) continue;
                if (memoryOperand && used.Access == OpAccess.Read &&
                    (used.Register == op.MemoryBase || used.Register == op.MemoryIndex)) continue;
                derived = true;
            }
            bool writesMemory = effects.GetUsedMemory().Any(m => m.Access is not (OpAccess.Read or OpAccess.CondRead));
            if (derived && writesMemory) return "global_access";
            NativeValue assigned = default;
            if (op.Code is Code.Mov_r64_rm64 or Code.Mov_rm64_r64 && op.Op1Kind == OpKind.Register)
                assigned = Value(op.Op1Register);
            if (op.Mnemonic == Mnemonic.Mov && op.Op0Register.IsGPR64() &&
                op.Op1Kind is OpKind.Immediate64 or OpKind.Immediate32to64)
                assigned = access.Immediate(op.GetImmediate(1));
            if (op.Mnemonic is Mnemonic.Add or Mnemonic.Sub && op.Op0Register.IsGPR64() &&
                op.Op1Kind is OpKind.Immediate8to64 or OpKind.Immediate32to64 &&
                Value(op.Op0Register) is { Kind: Origin.Image } pointer)
                assigned = new(Origin.Image, op.Mnemonic == Mnemonic.Add ? pointer.Address + op.GetImmediate(1)
                    : pointer.Address - op.GetImmediate(1));
            if (!derived && op.Mnemonic == Mnemonic.And && op.Op0Register.IsGPR32() &&
                op.Op1Kind is OpKind.Immediate8to32 or OpKind.Immediate32)
                assigned = new(Origin.Mask, op.GetImmediate(1));
            if (memoryOperand)
            {
                if (!lea && op.MemoryIndex == Register.None)
                    assigned = access.Project(source, op.MemoryDisplacement64, op.MemorySize.GetSize(), op.Code == Code.Mov_r64_rm64);
                if (lea && !op.IsIPRelativeMemoryOperand)
                {
                    if (op.Code == Code.Lea_r64_m && source.Kind == Origin.Image && op.MemoryIndex == Register.None)
                        assigned = new(Origin.Image, unchecked(source.Address + op.MemoryDisplacement64));
                }
                else if (source.Kind == Origin.Tainted || index.ImageDerived) return "global_access";
                else if (source.Kind == Origin.Slot)
                {
                    if (op.Code != Code.Mov_r64_rm64 || op.MemoryIndex != Register.None || op.MemoryDisplacement64 != 0)
                        return "global_access";
                    assigned = access.Pointer(source.Address);
                }
                else if (op.IsIPRelativeMemoryOperand || source.Kind == Origin.Image)
                {
                    if (writesMemory || lea && op.Code != Code.Lea_r64_m) return "global_access";
                    ulong address = op.IsIPRelativeMemoryOperand ? op.IPRelativeMemoryAddress :
                        unchecked(source.Address + op.MemoryDisplacement64);
                    int width = lea ? 1 : op.MemorySize.GetSize();
                    if (op.MemoryIndex != Register.None)
                    {
                        if (index.Kind != Origin.Mask || index.Address > 65535) return "global_access";
                        width += (int)index.Address * op.MemoryIndexScale;
                    }
                    bool slot = op.IsIPRelativeMemoryOperand && (lea || op.Code == Code.Mov_r64_rm64);
                    if (access.Read(address, width, slot) is { } reason) return reason;
                    if (lea) assigned = access.Address(address);
                    else if (op.Code == Code.Mov_r64_rm64 && op.MemoryIndex == Register.None) assigned = access.Pointer(address);
                }
                else if (op.MemoryBase == Register.None) return "global_access";
                else if (assigned.Kind == Origin.Unknown && op.Code == Code.Mov_r64_rm64 && op.MemoryIndex == Register.None && op.MemoryBase.IsGPR64())
                    assigned = source.Load(op.MemoryDisplacement64);
            }
            foreach (var used in effects.GetUsedRegisters())
            {
                if (used.Access is OpAccess.Read or OpAccess.CondRead) continue;
                var full = used.Register.GetFullRegister();
                bool partial = used.Register.IsGPR8() || used.Register.IsGPR16() || used.Access == OpAccess.CondWrite;
                if (derived || partial && Value(full).ImageDerived)
                {
                    if (!full.IsGPR64() || full == Register.RSP) return "global_access";
                    registers[full] = new(Origin.Tainted);
                }
                else registers.Remove(full);
            }
            if (assigned.Kind != Origin.Unknown && op.Op0Kind == OpKind.Register)
                registers[op.Op0Register.GetFullRegister()] = assigned;
        }
        return method.Complete ? null : "incomplete_extent";
    }
}

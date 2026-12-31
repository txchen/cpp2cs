using System.Reflection;
using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

record Leaf(ValueLayout[] Inputs, ValueLayout Result, CallPlan Plan, bool Instance,
    Dictionary<ulong, GuestHelper> Helpers, Dictionary<ulong, ValueLayout> Classes);

sealed class Eligibility(IBinaryImage image, Metadata metadata, Registration registration, RuntimeTypes types)
{
    internal const int MaxDepth = 8;
    readonly ulong[] entries = registration.Entries.Concat(registration.SpecEntries).Where(a => a != 0).Distinct().Order().ToArray();
    readonly RuntimeHelpersTable runtime = new(image);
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
        if ((row.Flags & (int)MethodAttributes.Virtual) != 0) return "virtual_dispatch";
        if (row.Name is ".ctor" or ".cctor") return "constructor";
        bool instance = (row.Flags & (int)MethodAttributes.Static) == 0;
        ulong entry = registration.Entries[index];
        if (entry == 0) return "missing_entry";
        if (row.Parameters.Count > 256) return "unknown_layout";
        try
        {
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
            if (result.Size == 0 && !inputs.Any(i => i.Mutable)) return "unobservable_void";
            bool win = image.Format == BinaryFormat.Pe64Win64;
            if (win && types.NeedsBuffer(row.Result) != Win64Call.Indirect(result)) return "unknown_layout";
            Dictionary<ulong, GuestHelper> helpers = [];
            Dictionary<ulong, ValueLayout> classes = [];
            string? Slot(ulong address)
            {
                if (types.Slot(address) is not { } usage) return "global_access";
                if (usage.Kind != 1) return "runtime_metadata";
                var layout = Layout(usage.Index);
                if (!layout.Reference) return "runtime_metadata";
                classes[address] = layout;
                return null;
            }

            Dictionary<ulong, int> visited = [];
            HashSet<ulong> active = [];
            string? Trace(ulong address, int depth)
            {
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
                if (visited.GetValueOrDefault(address, -1) < depth)
                {
                    if (visited.Count >= 256) return "call_depth_exceeded";
                    visited[address] = depth;
                    string? Call(ulong target) => Trace(target, depth + 1);
                    string? failure = win ? Amd64(PhysicalMethods.TraceFunclet(image, address, entries), Call, Slot)
                        : Arm64.Trace(image, address, entries, Call, Slot);
                    if (failure != null) return failure;
                }
                active.Remove(address);
                return null;
            }

            if (Trace(entry, 0) is { } failure) return failure;
            var arguments = inputs.Select(v => v.Argument).ToArray();
            var plan = win ? Win64Call.Build(arguments, result)
                : Arm64Call.Build(arguments, result, image.Format == BinaryFormat.MachOArm);
            leaf = new([.. inputs], result, plan, instance, helpers, classes);
            return null;
        }
        catch (InvalidDataException ex)
        {
            return ex.Message is "non_blittable" or "unsupported_class" or "unsupported_array" or "pointer" or
                "global_access" or "generic_method" or "object_depth_exceeded" ? ex.Message : "unknown_layout";
        }
    }

    static string? Amd64(PhysicalMethod method, Func<ulong, string?> call, Func<ulong, string?> slot)
    {
        if (method.Handler) return "incomplete_extent";
        if (method.TailTargets.Count > 0) return "external_call";
        var addresses = method.Instructions.Select(i => i.IP).ToHashSet();
        foreach (var op in method.Instructions)
        {
            if (op.IsPrivileged || op.Mnemonic is Mnemonic.Syscall or Mnemonic.Sysenter or Mnemonic.Rdtsc or
                Mnemonic.Rdtscp or Mnemonic.Rdrand or Mnemonic.Rdseed or Mnemonic.Cpuid or Mnemonic.Int or Mnemonic.Hlt ||
                op.FlowControl is FlowControl.Interrupt or FlowControl.Exception || op.IsStringInstruction)
                return "unsupported_instruction";
            if (op.FlowControl is FlowControl.IndirectBranch or FlowControl.IndirectCall) return "external_call";
            if (op.FlowControl == FlowControl.Call)
            {
                if (op.Code != Code.Call_rel32_64 || op.NearBranchTarget == op.NextIP) return "external_call";
                if (call(op.NearBranchTarget) is { } reason) return reason;
            }
            if (op.FlowControl == FlowControl.UnconditionalBranch && !addresses.Contains(op.NearBranchTarget))
                return "external_call";
            if (op.IsIPRelativeMemoryOperand)
            {
                if (op.Code is not (Code.Mov_r64_rm64 or Code.Lea_r64_m)) return "global_access";
                if (slot(op.IPRelativeMemoryAddress) is { } reason) return reason;
            }
            else if (op.Mnemonic != Mnemonic.Lea && Enumerable.Range(0, op.OpCount).Any(i => op.GetOpKind(i) == OpKind.Memory) &&
                (op.MemoryBase == Register.None || op.MemorySegment is Register.FS or Register.GS)) return "global_access";
        }
        return method.Complete ? null : "incomplete_extent";
    }
}

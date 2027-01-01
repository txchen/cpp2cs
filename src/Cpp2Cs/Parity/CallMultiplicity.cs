using System.Reflection.Metadata;

namespace Cpp2Cs;

static class CallMultiplicity
{
    internal static Finding? PositionReadback(MethodContract native, MethodContract cil, ulong imageBase, Func<ExpandedBody[]>? expand = null)
    {
        const string transform = "UnityEngine.CoreModule.dll!UnityEngine.Component::get_transform()->UnityEngine.Transform";
        const string setter = "UnityEngine.CoreModule.dll!UnityEngine.Transform::set_position(UnityEngine.Vector3)->System.Void";
        const string getter = "UnityEngine.CoreModule.dll!UnityEngine.Transform::get_position()->UnityEngine.Vector3";
        if (native.OpaqueHandler || !cil.CompleteExtent || cil.OpaqueHandler ||
            native.Calls.Where(c => c.Candidates is [setter]).ToArray() is not [var first, var second] ||
            cil.Calls.Where(c => c.Candidates is [setter]).ToArray() is not [var only] ||
            ControlFlow.HasCycle(native.Flow) || ControlFlow.HasCycle(cil.Flow) ||
            cil.Calls.Any(c => c.Candidates is not [var name] || name.Contains("::SetPositionAndRotation(", StringComparison.Ordinal))) return null;
        if (!native.CompleteExtent && !native.Fragments.Any(f => first.Site >= imageBase + f.Begin && second.Site < imageBase + f.End &&
            first.Site < second.Site)) return null;
        static string? Receiver(CallSite call) => call.Arguments.FirstOrDefault(a => a.Role == "receiver")?.Value?.Origin;
        static bool OnSelf(MethodContract m, CallSite write, bool managed) => m.Calls.Any(c => c.Candidates is [transform] &&
            Receiver(c) == "this" && Receiver(write) == (managed ? $"call:{c.Site}" : $"result:{c.Site:X}"));
        if (!OnSelf(native, first, false) || !OnSelf(native, second, false) || !OnSelf(cil, only, true) ||
            native.Calls.Where(c => c.Candidates is [getter] && Receiver(c) == Receiver(second)).ToArray() is not [var read]) return null;

        var blocks = native.Flow.ToDictionary(b => b.Start);
        bool Dominates(ulong start, ulong end)
        {
            var from = native.Flow.FirstOrDefault(b => b.Sites.Contains(start));
            if (from == null || !BranchPolarityParity.MayReach(blocks, native.Entry, end, ulong.MaxValue)) return false;
            return from.Sites.Contains(end) ? start < end : !BranchPolarityParity.MayReach(blocks, native.Entry, end, from.Start);
        }
        if (!Dominates(read.Site, second.Site) || !native.Calls.Any(c => c.Candidates is [var name] && Receiver(c) == "this" &&
            c.Result?.Type == "System.Void" && cil.Calls.Any(p => p.Candidates.Contains(CallSite.Signature(name)) && Receiver(p) == "this") &&
            Dominates(first.Site, c.Site) && Dominates(c.Site, read.Site))) return null;
        var flow = cil.Flow.ToDictionary(b => b.Start);
        bool OnWritePath(CallSite call)
        {
            var block = cil.Flow.FirstOrDefault(b => b.Sites.Contains(call.Site));
            var write = cil.Flow.FirstOrDefault(b => b.Sites.Contains(only.Site));
            return block == null || write == null ||
                BranchPolarityParity.MayReach(flow, block.Start, only.Site, ulong.MaxValue) ||
                BranchPolarityParity.MayReach(flow, write.Start, call.Site, ulong.MaxValue);
        }
        bool NeedsBody(CallSite c, bool root) => c.Candidates is [var name] && name != setter && name != transform && name != getter &&
            !name.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.Vector3::op_", StringComparison.Ordinal) &&
            name != "UnityEngine.CoreModule.dll!UnityEngine.Object::op_Implicit(UnityEngine.Object)->System.Boolean" &&
            (!root || OnWritePath(c));
        if (!CilClosure.CoversHelpers(native, cil, expand?.Invoke(), NeedsBody, c => c.Candidates is [var name] &&
            (name == setter || name.Contains("::SetPositionAndRotation(", StringComparison.Ordinal)))) return null;
        string expected = $"{setter}: two writes to this.transform with a position read between them";
        return new("CALLEE_MISSING", "HIGH", $"0x{second.Site - imageBase:X8}", expected, "1 call",
            Reports.Fingerprint(new[] { native.Key, "CALLEE_MISSING", expected }), false);
    }

    public static Finding[] Compare(MethodContract native, ulong imageBase, MethodContract cil, CilBody body, CallNames names, ParityOptions? options)
    {
        if (!native.CompleteExtent || native.Calls.Length < 2 || native.Flow.Length == 0) return [];
        bool cleanup = native.OpaqueHandler && native.TryBlocks.Length != 0 && native.TryBlocks.Length == body.Regions.Length &&
            native.TryBlocks.All(t => t.Handlers is [{ IsFinallyLowering: true }]) && body.Regions.All(r => r.Kind == ExceptionRegionKind.Finally);
        if (!cleanup && (native.OpaqueHandler || !cil.CompleteExtent || cil.OpaqueHandler ||
            native.Calls.Any(c => !c.IsRuntimeHelper && (c.Candidates.Length != 1 || c.Result == null)))) return [];
        static string? Target(CallSite c) => c.Candidates is [var name] && c.Result != null ? CallSite.Signature(name) : c.RepeatedInterfaceTarget;
        var groups = native.Calls.Where(c => !c.IsRuntimeHelper && (c.Result?.Type == "System.Void" || c.RepeatedInterfaceTarget != null))
            .GroupBy(Target).Where(g => g.Key != null && g.Count() >= 2 && g.Select(c => c.Site).Distinct().Count() == g.Count()).ToArray();
        if (groups.Length == 0 || ControlFlow.HasCycle(native.Flow) || body.Instructions.Any(i => i.Op.Name is "calli" or "jmp" || i.Targets.Any(t => t <= i.Offset))) return [];
        var calls = body.Instructions.Where(i => i.Op.Name is "call" or "callvirt" or "newobj")
            .Select(i => (Instruction: i, Name: names.Method(i.Member))).ToArray();
        var known = native.Calls.Select(Target).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (calls.Any(c => c.Name == null) || !cleanup && calls.Any(c => !known.Contains(c.Name!))) return [];

        bool IsolatedCleanupCalls(string receiver, string owner, string target)
        {
            var factories = calls.Where(c => known.Contains(c.Name!) && c.Name!.EndsWith("->" + receiver, StringComparison.Ordinal)).ToArray();
            if (factories.Length != body.Regions.Length || factories.Length < 2) return false;
            var regions = body.Regions.OrderBy(r => r.TryOffset).ToArray();
            for (int i = 0; i < regions.Length; i++)
                if (factories[i].Instruction.Offset >= regions[i].TryOffset ||
                    i > 0 && regions[i - 1].HandlerOffset + regions[i - 1].HandlerLength > factories[i].Instruction.Offset) return false;
            foreach (var (op, name) in calls)
            {
                if (op.Offset < factories[0].Instruction.Offset || factories.Any(f => f.Instruction.Offset == op.Offset)) continue;
                if (name == target)
                {
                    if (op.Op.Name != "callvirt" || !regions.Any(r => op.Offset >= r.TryOffset && op.Offset < r.TryOffset + r.TryLength)) return false;
                    continue;
                }
                if (known.Contains(name!) && !name!.StartsWith(cil.Identity.Image + "!", StringComparison.Ordinal)) continue;
                if (op.Op.Name == "newobj" && (name!.Contains("+<>c__DisplayClass", StringComparison.Ordinal) ||
                    name.EndsWith("::.ctor(System.Object,System.IntPtr)->System.Void", StringComparison.Ordinal))) continue;
                if (op.Op.Name != "callvirt" || !(name!.Contains("!" + receiver + "::", StringComparison.Ordinal) ||
                    name.Contains("!" + owner + "::", StringComparison.Ordinal) ||
                    name.EndsWith("!System.IDisposable::Dispose()->System.Void", StringComparison.Ordinal))) return false;
            }
            return true;
        }

        List<Finding> findings = [];
        foreach (var group in groups)
        {
            string target = group.Key!;
            int actual = calls.Count(c => c.Name == target);
            if (actual == 0 || actual >= group.Count() || target == cil.Signature) continue;
            if (!cleanup && calls.Any(c => c.Name != target && c.Name!.StartsWith(cil.Identity.Image + "!", StringComparison.Ordinal))) continue;
            if (cleanup)
            {
                if (group.FirstOrDefault(c => c.Dispatch is { TableBase: null })?.Dispatch is not { } witness ||
                    group.Any(c => c.Dispatch?.Receiver.Text != witness.Receiver.Text && c.RepeatedInterfaceTarget == null) ||
                    !IsolatedCleanupCalls(witness.Receiver.Text, witness.Owner, target) ||
                    group.Any(c => !native.TryBlocks.Any(t => t.Ranges.Any(r => r.Start <= c.Site && c.Site < r.End))) ||
                    native.Calls.Where(c => c.Result?.Type == witness.Receiver.Text).OrderBy(c => c.Site).ToArray() is not [var first, ..] factories ||
                    factories.Length != body.Regions.Length ||
                    native.Flow.FirstOrDefault(b => b.Sites.Contains(first.Site)) is not { } start ||
                    TruthArms.NormalOrder(native, [.. group, .. factories], start.Start) == null) continue;
            }
            else if (!group.All(c => c.Dispatch != null) && !EngineEffects.Observable(target) && options?.CriticalCalls.Contains(target) != true ||
                     TruthArms.UnavoidableOrder(native, [.. group]) == null) continue;
            string expected = $"{target}: at least {group.Count()} calls", observed = actual == 1 ? "1 call" : $"{actual} calls";
            const string code = "CALLEE_MISSING";
            findings.Add(new(code, "HIGH", $"0x{group.Min(c => c.Site) - imageBase:X8}", expected, observed,
                Reports.Fingerprint(new[] { native.Key, code, expected, observed }), false));
        }
        return [.. findings];
    }
}

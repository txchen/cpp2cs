using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using static Cpp2Cs.ValueOriginParity;
using static Cpp2Cs.BranchPolarityParity;

namespace Cpp2Cs;

static class LocalEffectParity
{
    const string Code = "EFFECT_ORDER_MISMATCH";

    internal static Finding? Compare(MethodContract native, MethodContract cil, CilBody il, PEReader pe,
        ulong imageBase, Slice? metadata, Action<string>? compared)
    {
        if (!native.CompleteExtent || native.Blocks.Length == 0 || cil.Calls.Length == 0 ||
            il.Regions.Any(r => r.Kind == ExceptionRegionKind.Filter) ||
            cil.Unknowns.Any(u => !il.Regions.Any(r => (ulong)r.HandlerOffset == u.Site))) return null;
        if (cil.CompleteExtent && !native.OpaqueHandler && cil.DelegateInvokes.Length != 0 &&
            CallbackClear(native, cil, il, imageBase, compared) is { } clear) return clear;
        if (!cil.CompleteExtent && !ForeachCleanup.Only(il, cil, new(pe.GetMetadataReader()))) return null;
        if ((!native.OpaqueHandler || native.TryBlocks.Length != 0 && il.Regions.Length != 0) &&
            ResultWrite(native, cil, il, imageBase, metadata, compared) is { } write) return write;
        if (native.OpaqueHandler) return null;
        return GuardedOrder(native, cil, il, pe, imageBase, compared);
    }

    static string? Name(CallSite c) => Target(c) is { } name ? CalleeEquivalence.NormalizeBcl(name) : null;

    static bool Unique(MethodContract body, string name, out CallSite site)
    {
        site = null!;
        if (body.Calls.Where(c => c.Candidates.Any(n => CalleeEquivalence.NormalizeBcl(CallSite.Signature(n)) == name))
            .Take(2).ToArray() is not [{ Candidates.Length: 1, Dispatch: null, Slot: null } call]) return false;
        site = call;
        return true;
    }

    static bool NonNullArm(CilBody il, MethodContract body, ulong load, ulong use, ulong? clear = null)
    {
        var block = body.Flow.FirstOrDefault(b => b.Sites.Contains(load));
        var arm = body.Flow.FirstOrDefault(b => b.Sites.Contains(use));
        if (block?.Edges is not [{ Kind: "taken" } taken, { Kind: "otherwise" } other] || arm == null ||
            body.Flow.Count(b => b.Edges.Any(e => e.Target == arm.Start)) != 1 ||
            clear != null && !block.Sites.Contains(clear.Value)) return false;
        var ops = il.Instructions.Where(i => (ulong)i.Offset > load && block.Sites.Contains((ulong)i.Offset) &&
            i.Op.Name != "nop").ToArray();
        int n = 0;
        bool CopyLocal()
        {
            if (n + 1 >= ops.Length || ops[n].StoredLocal is not int local || ops[n + 1].LoadedLocal != local) return false;
            n += 2;
            return true;
        }
        int? saved = null;
        if (clear != null)
        {
            saved = ops.FirstOrDefault()?.StoredLocal;
            if (saved != null) n++;
            if (ops[n..] is not [{ Op.Name: "ldarg.0" }, { Op.Name: "ldnull" }, { Op.Name: "stfld" } store, ..] ||
                (ulong)store.Offset != clear) return false;
            n += 3;
            if (saved != null && (n >= ops.Length || ops[n++].LoadedLocal != saved)) return false;
        }
        else CopyLocal();
        if (n < ops.Length && ops[n].Op.Name == "dup") n++;
        bool inverted = false;
        if (ops[n..] is [{ Op.Name: "ldnull" }, { Op.Name: "ceq" or "cgt.un" } compare, ..])
        {
            inverted = compare.Op.Name == "ceq";
            n += 2;
            CopyLocal();
        }
        if (ops[n..] is not [var branch] || branch.Op.Name is not ("brtrue" or "brtrue.s" or "brfalse" or "brfalse.s") ||
            (branch.Op.Name.StartsWith("brtrue", StringComparison.Ordinal) != inverted ? taken : other).Target != arm.Start) return false;
        return il.Instructions.Where(i => (ulong)i.Offset < use && arm.Sites.Contains((ulong)i.Offset))
            .All(i => i.LoadedLocal != null || i.Op.Name is "nop" or "ldarg.0");
    }

    static Finding? ResultWrite(MethodContract native, MethodContract cil, CilBody il, ulong imageBase, Slice? metadata,
        Action<string>? compared)
    {
        foreach (var sink in cil.Calls)
        {
            if (sink.Result?.Type != "System.Void" || Name(sink) is not { } consumer ||
                sink.Arguments.Where(a => a.Role != "receiver").ToArray() is not [{ Value: { Kind: "result" } value } arg] ||
                Producer(cil, value.Origin) is not { } origin || origin.Result?.Type != arg.Type || Name(origin) is not { } producer ||
                arg.Position is < 0 or >= 4 || !Unique(cil, producer, out _) || !Unique(cil, consumer, out _) || !Unique(native, producer, out var source) ||
                !Unique(native, consumer, out var use) || source.Result is not { Indirect: false } result || result.Type != arg.Type ||
                use.Arguments.Length != sink.Arguments.Length || !use.Arguments.Zip(sink.Arguments).All(p => CallEvidence.SameSlot(p.First, p.Second)) ||
                cil.Calls.SelectMany(c => c.Arguments).Count(a => a.Value?.Origin == value.Origin) != 1 ||
                cil.Fields.Any(f => f.StoredOrigin == value.Origin || f.IsWrite && f.DeclaringType == arg.Type)) continue;
            if (!NonNullArm(il, cil, origin.Site, sink.Site) ||
                !CallEvidence.Unambiguous(native, [source], Target(source)!) ||
                !CallEvidence.Unambiguous(native, [use], Target(use)!)) continue;

            var slot = new Win64().Argument(arg.Position, false).Register;
            if (StoreBeforeUse(native, source, use, slot, result.Type, metadata) is not { } store) continue;
            compared?.Invoke(Code);
            return Difference(native, imageBase, store.Site, Code,
                $"write {result.Type}::{store.Field} on {producer} result before {consumer}", $"pass {producer} result to {consumer} without write");
        }
        return null;
    }

    static (ulong Site, string Field)? StoreBeforeUse(MethodContract native, CallSite source, CallSite sink,
        Register slot, string type, Slice? metadata)
    {
        var start = native.Blocks.FirstOrDefault(b => b.Instructions.Any(i => i.IP == source.Site));
        if (start == null) return null;
        var ops = start.Instructions.SkipWhile(i => i.IP != source.Site).ToArray();
        if (ops is not [{ Code: Iced.Intel.Code.Call_rel32_64 }, { Code: Iced.Intel.Code.Mov_r64_rm64, Op1Register: Register.RAX } copy,
            { Mnemonic: Mnemonic.Test } check, { Mnemonic: Mnemonic.Je or Mnemonic.Jne } branch]) return null;
        var held = copy.Op0Register;
        if (new Win64().VolatileRegisters.Contains(held) || held == Register.RSP || check.Op0Register != check.Op1Register ||
            check.Op0Register != Register.RAX && check.Op0Register != held) return null;
        ulong at = branch.Mnemonic == Mnemonic.Jne ? branch.NearBranchTarget : branch.NextIP;
        var blocks = native.Blocks.ToDictionary(b => b.Start);
        var info = new InstructionInfoFactory();
        (ulong, string)? store = null;
        bool passed = false;
        HashSet<ulong> seen = [];
        while (seen.Count < 10 && seen.Add(at) && blocks.TryGetValue(at, out var block))
        {
            foreach (var i in block.Instructions)
            {
                if (i.IP == sink.Site) return passed && i.Code == Iced.Intel.Code.Call_rel32_64 ? store : null;
                if (i.Mnemonic == Mnemonic.Call)
                {
                    if (store != null || i.Code != Iced.Intel.Code.Call_rel32_64) return null;
                    passed = false;
                }
                if (i.Op0Kind == OpKind.Memory && i.MemoryBase == held)
                {
                    if (store != null || i.Code != Iced.Intel.Code.Mov_rm64_r64 || i.MemoryIndex != Register.None ||
                        i.SegmentPrefix != Register.None) return null;
                    string? field = metadata?.ExpressionField(type, i.MemoryDisplacement64) is { Width: 8 } member ? member.Name :
                        native.Fields.Where(f => f.Site == i.IP && f.DeclaringType == type && f.Receiver == $"result:{source.Site:X}" &&
                            f.Access == OpAccess.Write && !f.Coalesced).ToArray() is [var known] ? known.Field : null;
                    if (field == null || field.Contains('<')) return null;
                    store = (i.IP, field);
                }
                foreach (var r in info.GetInfo(i).GetUsedRegisters())
                {
                    if (r.Access is OpAccess.Read or OpAccess.CondRead) continue;
                    if (r.Register.GetFullRegister() == held) return null;
                    if (r.Register.GetFullRegister() == slot)
                        passed = i.Code == Iced.Intel.Code.Mov_r64_rm64 && i.Op1Register == held;
                }
            }
            if (block.Edges is [var next]) at = next.Target;
            else if (block.Edges.Length == 2 && block.Instructions is [.., { Mnemonic: Mnemonic.Test } test,
                { Mnemonic: Mnemonic.Je or Mnemonic.Jne } jump] && test.Op0Register == test.Op1Register && test.Op0Register.IsGPR64())
            {
                ulong miss = jump.Mnemonic == Mnemonic.Je ? jump.NearBranchTarget : jump.NextIP;
                if (test.Op0Register != held && (!blocks.TryGetValue(miss, out var trap) || trap.Instructions.Length == 0 ||
                    !native.Calls.Any(c => c.Site == trap.Instructions[0].IP && c.RuntimeHelper == "helper il2cpp_raise_null_reference_exception"))) return null;
                at = jump.Mnemonic == Mnemonic.Jne ? jump.NearBranchTarget : jump.NextIP;
            }
            else return null;
        }
        return null;
    }

    static Finding? GuardedOrder(MethodContract native, MethodContract cil, CilBody il, PEReader pe,
        ulong imageBase, Action<string>? compared)
    {
        static bool Guard(Predicate p) => p.BoolCall != null && p.Condition is Mnemonic.Je or Mnemonic.Jne;
        if (!cil.Predicates.Any(Guard) || !native.Predicates.Any(Guard)) return null;
        var left = native.Flow.ToDictionary(b => b.Start);
        var right = cil.Flow.ToDictionary(b => b.Start);
        var instructions = native.Blocks.SelectMany(b => b.Instructions).ToDictionary(i => i.IP);
        var reader = pe.GetMetadataReader();
        bool HasEffect(CallSite call, bool requireStore)
        {
            var op = il.Instructions.First(i => (ulong)i.Offset == call.Site);
            var method = reader.GetMethodDefinition((MethodDefinitionHandle)op.Member);
            if (method.RelativeVirtualAddress == 0) return false;
            var body = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
            return body.Instructions.Any(i => i.Op.Name is "stfld" or "stsfld" ||
                !requireStore && i.Op.Name is "call" or "callvirt");
        }
        bool Direct(CallSite c)
        {
            var i = il.Instructions.First(op => (ulong)op.Offset == c.Site);
            return i.Member.Kind == HandleKind.MethodDefinition && (i.Op.Name == "call" ||
                i.Op.Name == "callvirt" && !reader.GetMethodDefinition((MethodDefinitionHandle)i.Member).Attributes.HasFlag(System.Reflection.MethodAttributes.Virtual));
        }
        CallSite[]? Effects(string name)
        {
            var original = native.Calls.Where(c => Name(c) == name).ToArray();
            var managed = cil.Calls.Where(c => Name(c) == name).ToArray();
            if (original.Length == 0 || managed.Length == 0 || !original.All(c => CallEvidence.Direct(c) && c.Slot == null &&
                instructions.TryGetValue(c.Site, out var i) && i.Code == Iced.Intel.Code.Call_rel32_64) ||
                !managed.All(Direct) || !CallEvidence.Unambiguous(native, original, name)) return null;
            ulong address = instructions[original[0].Site].NearBranchTarget;
            return original.All(c => instructions[c.Site].NearBranchTarget == address) ? original : null;
        }
        static bool OnTrue(Dictionary<ulong, ContractBlock> blocks, ContractBlock block, Predicate guard, ulong site)
        {
            bool taken = MayReach(blocks, guard.Taken, site, block.Start);
            bool other = MayReach(blocks, guard.Fallthrough, site, block.Start);
            return taken != other && taken == (guard.Condition == Mnemonic.Jne);
        }
        foreach (var guard in cil.Predicates.Where(Guard))
        {
            string key = guard.BoolCall!;
            if (native.Predicates.Where(p => Guard(p) && p.BoolCall == key).ToArray() is not [var original] ||
                !Unique(cil, key, out var check) || !Unique(native, key, out var prior) ||
                check.Arguments is not ([] or [{ Role: "receiver", Value.Origin: "this" }]) ||
                prior.Arguments.Length != check.Arguments.Length || prior.Arguments.Any(a => a.Value?.Origin != "this") ||
                Effects(key) == null) continue;
            var a = native.Flow.FirstOrDefault(b => b.Sites.Contains(original.Site));
            var b = cil.Flow.FirstOrDefault(b => b.Sites.Contains(guard.Site));
            if (a == null || b == null || !a.Sites.Contains(prior.Site) || !b.Sites.Contains(check.Site) ||
                cil.Calls.Where(c => b.Sites.Contains(c.Site) && c.Site < check.Site).MaxBy(c => c.Site) is not { Result.Type: "System.Void" } moved ||
                Name(moved) is not { } name || Effects(name) is not { } after || !HasEffect(moved, false) ||
                after.Length != cil.Calls.Count(c => Name(c) == name) ||
                !after.All(c => MayReach(left, original.Taken, c.Site, a.Start) && MayReach(left, original.Fallthrough, c.Site, a.Start))) continue;
            foreach (var effect in cil.Calls.Where(c => c.Result?.Type == "System.Void" && OnTrue(right, b, guard, c.Site)))
            {
                if (Name(effect) is not { } action || action == name || Effects(action) is not { } guarded ||
                    !HasEffect(effect, true) || !guarded.Any(c => OnTrue(left, a, original, c.Site)) ||
                    !MayReach(left, native.Entry, prior.Site, ulong.MaxValue) || !MayReach(right, cil.Entry, check.Site, ulong.MaxValue) ||
                    guarded.Any(c => MayReach(left, native.Entry, c.Site, a.Start) && OnTrue(left, a, original, c.Site)) ||
                    MayReach(right, cil.Entry, effect.Site, b.Start) ||
                    instructions[after[0].Site].NearBranchTarget == instructions[guarded[0].Site].NearBranchTarget) continue;
                bool After(CallSite first, CallSite second)
                {
                    var block = native.Flow.First(p => p.Sites.Contains(first.Site));
                    if (block.Sites.Contains(second.Site) && Array.IndexOf(block.Sites, first.Site) < Array.IndexOf(block.Sites, second.Site)) return true;
                    return block.Edges.Any(e => MayReach(left, e.Target, second.Site, ulong.MaxValue));
                }
                if (after.Any(first => guarded.Any(second => After(first, second))) ||
                    !guarded.Any(first => OnTrue(left, a, original, first.Site) && after.Any(second => After(first, second)))) continue;
                compared?.Invoke(Code);
                return Difference(native, imageBase, original.Site, Code,
                    $"{key} true: {action} before every {name}", $"{name} before {key} guards {action}");
            }
        }
        return null;
    }

    static bool ZeroBefore(MethodContract body, ulong site, Register register)
    {
        var info = new InstructionInfoFactory();
        var abi = new Win64();
        if (CallEvidence.Prefix(body, site) is not { } path) return false;
        var instructions = body.Blocks.SelectMany(b => b.Instructions).ToDictionary(i => i.IP);
        Dictionary<ulong, bool> incoming = [];
        foreach (var block in path)
        {
            bool zero = incoming.GetValueOrDefault(block.Start);
            foreach (var at in block.Sites)
            {
                if (at == site) return zero;
                if (!instructions.TryGetValue(at, out var op)) return false;
                if (op.Mnemonic == Mnemonic.Call && abi.VolatileRegisters.Contains(register)) zero = false;
                if (!info.GetInfo(op).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == register &&
                    r.Access is not (OpAccess.Read or OpAccess.CondRead))) continue;
                zero = op.Op0Register.GetFullRegister() == register && op.Op0Register.GetSize() >= 4 &&
                    (op.Mnemonic == Mnemonic.Xor && op.Op0Register == op.Op1Register ||
                     op.Mnemonic == Mnemonic.Mov && Amd64.TryGetImmediate(op, 1, out ulong value) && value == 0);
            }
            foreach (var edge in block.Edges)
                incoming[edge.Target] = zero && incoming.GetValueOrDefault(edge.Target, true);
        }
        return false;
    }

    static Finding? CallbackClear(MethodContract native, MethodContract cil, CilBody il, ulong imageBase, Action<string>? compared)
    {
        foreach (var invoke in cil.DelegateInvokes)
        {
            bool Same(FieldAccess f) => f.DeclaringType == invoke.DeclaringType && f.Field == invoke.Field && f.Type == invoke.DelegateType;
            if (cil.Fields.Where(Same).OrderBy(f => f.Site).ToArray() is not
                    [{ Access: OpAccess.Read, Receiver: "this" } load, { Access: OpAccess.Write, Receiver: "this", Value: "null" } clear] ||
                cil.DelegateInvokes.Count(d => d.DeclaringType == invoke.DeclaringType && d.Field == invoke.Field) != 1 ||
                cil.Calls.SingleOrDefault(c => c.Site == invoke.Site) is not { Candidates: [var callee], Arguments: [var receiver] } ||
                receiver.Value?.Origin != "this." + invoke.Field || !callee.EndsWith("::Invoke()->System.Void", StringComparison.Ordinal) ||
                native.Fields.Where(Same).ToArray() is not [_, _] ||
                native.Fields.FirstOrDefault(f => Same(f) && !f.IsWrite) is not { Receiver: "this" } read ||
                native.Fields.FirstOrDefault(f => Same(f) && f.IsWrite) is not { Receiver: "this", Access: OpAccess.Write, Coalesced: false } store) continue;
            var before = native.Blocks.FirstOrDefault(b => b.Instructions.Any(i => i.IP == read.Site));
            if (before?.Instructions is not [.., var move, var test, var branch] || move.IP != read.Site || move.Code != Iced.Intel.Code.Mov_r64_rm64 ||
                move.Op0Register != Register.RCX || test.Mnemonic != Mnemonic.Test || test.Op0Register != Register.RCX || test.Op1Register != Register.RCX ||
                branch.Mnemonic is not (Mnemonic.Je or Mnemonic.Jne) || before.Edges.Length != 2) continue;
            ulong pass = branch.Mnemonic == Mnemonic.Je ? branch.NextIP : branch.NearBranchTarget;
            ulong skip = branch.Mnemonic == Mnemonic.Je ? branch.NearBranchTarget : branch.NextIP;
            var arm = native.Blocks.FirstOrDefault(b => b.Start == pass);
            if (arm?.Instructions is not [.., var call, var write] || write.IP != store.Site || write.Code != Iced.Intel.Code.Mov_rm64_r64 ||
                arm.Edges is not [var next] || next.Target != skip || native.Blocks.Count(b => b.Edges.Any(e => e.Target == pass)) != 1 ||
                call.Code != Iced.Intel.Code.Call_rel32_64 || arm.Instructions[..^2].Any(i => i.Mnemonic != Mnemonic.Nop &&
                    !(i.Mnemonic == Mnemonic.Xor && i.Op0Register == Register.EDX && i.Op1Register == Register.EDX)) ||
                native.Calls.FirstOrDefault(c => c.Site == call.IP) is not { Candidates.Length: > 0 } thunk ||
                !thunk.Candidates.All(n => n.EndsWith("::Invoke()->System.Void", StringComparison.Ordinal)) ||
                thunk.Candidates.Count(n => CalleeEquivalence.NormalizeBcl(n) == CalleeEquivalence.NormalizeBcl(callee)) != 1 ||
                !ZeroBefore(native, write.IP, write.Op1Register)) continue;
            if (!NonNullArm(il, cil, load.Site, invoke.Site, clear.Site)) continue;
            compared?.Invoke(Code);
            string field = invoke.DeclaringType + "::" + invoke.Field;
            return Difference(native, imageBase, store.Site, Code, $"invoke {field} before clear", $"clear {field} before invoke");
        }
        return null;
    }
}

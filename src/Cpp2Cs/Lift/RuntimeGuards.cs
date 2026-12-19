using Iced.Intel;

namespace Cpp2Cs;

record GuardProjection(ulong Test, ulong UserPath, string Reason, ulong? CompareSite = null);
record MetadataGuard(GuardProjection Projection, ulong Helper, ulong[] Slots, ulong[] Calls)
{
    public bool TaggedSlots => Slots.Length == Calls.Length;
}

static class RuntimeGuards
{
    public static bool IsNullTrapBlock(BasicBlock block, Func<ulong, bool> unregistered, Register firstArgRegister, ulong? nullThrow = null, Func<ulong, bool>? forwardsToNullThrow = null)
    {
        if (block.Edges.Length != 0 || block.Instructions is not [.., var raise, var trap]) return false;
        if (raise.FlowControl != FlowControl.Call || !unregistered(raise.NearBranchTarget) || trap.Mnemonic is not (Mnemonic.Int3 or Mnemonic.Ud2)) return false;
        if (!(raise.NearBranchTarget == nullThrow || forwardsToNullThrow?.Invoke(raise.NearBranchTarget) == true)) return false;
        return block.Instructions.Length == 2 ||
            block.Instructions is [{ Mnemonic: Mnemonic.Xor, Op0Kind: OpKind.Register, Op1Kind: OpKind.Register } zero, _, _] &&
            zero.Op0Register == zero.Op1Register && zero.Op0Register.GetFullRegister() == firstArgRegister;
    }

    public static bool IsNullTest(Instruction? flags, out Register register)
    {
        register = Register.None;
        if (flags is not { } f) return false;
        if (f.Mnemonic == Mnemonic.Test && f.Op0Kind == OpKind.Register && f.Op1Kind == OpKind.Register && f.Op0Register == f.Op1Register && f.Op0Register.IsGPR64())
        {
            register = f.Op0Register;
            return true;
        }
        if (f.Mnemonic == Mnemonic.Cmp && f.Op0Kind == OpKind.Register && f.Op0Register.IsGPR64() &&
            f.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to64 or OpKind.Immediate32to64 && f.GetImmediate(1) == 0)
        {
            register = f.Op0Register;
            return true;
        }
        return false;
    }

    public static BasicBlock[] Project(BasicBlock[] blocks, GuardProjection[] guards, ulong entry)
    {
        if (guards.Length == 0) return blocks;
        var byStart = blocks.ToDictionary(b => b.Start);
        foreach (var g in guards)
        {
            var block = byStart[g.Test];
            byStart[g.Test] = block with { Instructions = g.CompareSite is ulong compare ? block.Instructions[..^1].Where(i => i.IP != compare).ToArray() : block.Instructions[..^2], Edges = [new("next", g.UserPath, [])] };
        }
        HashSet<ulong> reached = [];
        Stack<ulong> work = new(); work.Push(entry);
        while (work.TryPop(out ulong start))
            if (byStart.TryGetValue(start, out var b) && reached.Add(start))
                foreach (var e in b.Edges) work.Push(e.Target);
        return blocks.Where(b => reached.Contains(b.Start)).Select(b => byStart[b.Start]).ToArray();
    }

    public static IEnumerable<MetadataGuard> MetadataGuards(BasicBlock[] blocks, Func<ulong, bool> flag, Func<ulong, bool> slot, Func<ulong, bool> unregistered)
    {
        var byStart = blocks.ToDictionary(b => b.Start);
        var incoming = blocks.SelectMany(b => b.Edges).ToLookup(e => e.Target);
        foreach (var block in blocks)
        {
            var ops = block.Instructions;
            if (ops is not [.., var branch] || branch.Mnemonic != Mnemonic.Jne || block.Edges.Length != 2 ||
                !byStart.TryGetValue(branch.NextIP, out var cold) || incoming[cold.Start].Count() != 1 ||
                cold.Edges is not [var join] || join.Target != branch.NearBranchTarget || !byStart.ContainsKey(join.Target)) continue;
            int i = ops.Length - 2;
            while (i >= 0 && ops[i].Mnemonic == Mnemonic.Mov && ops[i].Op0Kind == OpKind.Register && ops[i].Op1Kind == OpKind.Register) i--;
            if (i < 0 || ops[i] is not { Code: Code.Cmp_rm8_imm8, IsIPRelativeMemoryOperand: true, SegmentPrefix: Register.None, Immediate8: 0 } test ||
                !flag(test.IPRelativeMemoryAddress)) continue;
            var work = cold.Instructions;
            if (work.Length < 3 || work.Length % 2 != 1 || work[^1] is not { Code: Code.Mov_rm8_imm8, IsIPRelativeMemoryOperand: true, SegmentPrefix: Register.None, Immediate8: 1 } set ||
                set.IPRelativeMemoryAddress != test.IPRelativeMemoryAddress) continue;
            ulong helper = work[1].NearBranchTarget;
            bool matches = unregistered(helper);
            for (int n = 0; matches && n < work.Length - 1; n += 2)
                matches = work[n + 1].Code == Code.Call_rel32_64 && work[n + 1].NearBranchTarget == helper &&
                    (work[n] is { Code: Code.Lea_r64_m, Op0Register: Register.RCX, IsIPRelativeMemoryOperand: true, SegmentPrefix: Register.None } arg && slot(arg.IPRelativeMemoryAddress) && unchecked(test.IPRelativeMemoryAddress - arg.IPRelativeMemoryAddress) >= 8
                    || work[n] is { Code: Code.Mov_r32_imm32, Op0Register: Register.ECX });
            if (matches)
                yield return new(new(block.Start, join.Target, "runtime metadata init", test.IP), helper,
                    work.Where(op => op.Code == Code.Lea_r64_m).Select(op => op.IPRelativeMemoryAddress).ToArray(),
                    work.Where((_, n) => n % 2 == 1).Select(op => op.IP).ToArray());
        }
    }

    public static bool MetadataContinuation(BasicBlock block, string result) =>
        MetadataContinuation([block], block.Start, result, new Win64());

    public static bool MetadataContinuation(BasicBlock[] blocks, ulong userPath, string result, IAbiLowering abi,
        Func<Instruction, IEnumerable<Register>>? arguments = null)
    {
        if (blocks.Length > 256) return false;
        var byStart = blocks.ToDictionary(b => b.Start);
        var info = new InstructionInfoFactory();
        Dictionary<ulong, (HashSet<Register> Registers, RflagsBits Flags)> seen = [];
        Queue<(ulong Start, HashSet<Register> Registers, RflagsBits Flags)> work = new();
        work.Enqueue((userPath, [.. abi.VolatileRegisters.Select(r => r.GetFullRegister())], ~RflagsBits.None));
        while (work.TryDequeue(out var path))
        {
            if (!byStart.TryGetValue(path.Start, out var block)) return false;
            var changed = path.Registers;
            var flags = path.Flags;
            if (seen.TryGetValue(path.Start, out var prior))
            {
                if (changed.IsSubsetOf(prior.Registers) && (flags & ~prior.Flags) == 0) continue;
                changed.UnionWith(prior.Registers);
                flags |= prior.Flags;
            }
            seen[path.Start] = ([.. changed], flags);
            bool done = false;
            foreach (var op in block.Instructions)
            {
                if (op.Code == Code.Retnq)
                {
                    var ret = result is "System.Single" or "System.Double" ? Register.XMM0 : Register.RAX;
                    if (result != "System.Void" && changed.Contains(ret.GetFullRegister())) return false;
                    done = true;
                    break;
                }
                if ((op.RflagsRead & flags) != 0) return false;
                var used = info.GetInfo(op).GetUsedRegisters().ToArray();
                bool zero = op.Mnemonic is Mnemonic.Xor or Mnemonic.Xorps or Mnemonic.Xorpd &&
                    op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Register && op.Op0Register == op.Op1Register;
                if (!zero && used.Any(r => r.Access != OpAccess.Write && changed.Contains(r.Register.GetFullRegister()))) return false;
                if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall ||
                    op.FlowControl == FlowControl.UnconditionalBranch && block.Edges is [{ Kind: "tail call" }])
                {
                    if (arguments?.Invoke(op).Any(r => changed.Contains(r.GetFullRegister())) == true) return false;
                    done = true;
                    break;
                }
                if (op.FlowControl is not (FlowControl.Next or FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch)) return false;
                foreach (var r in used)
                    if ((r.Access == OpAccess.Write || zero) && r.Register.GetSize() >= 4)
                        changed.Remove(r.Register.GetFullRegister());
                flags &= ~(op.RflagsWritten | op.RflagsSet | op.RflagsCleared);
            }
            if (done) continue;
            if (block.Edges.Length == 0) return false;
            foreach (var edge in block.Edges) work.Enqueue((edge.Target, [.. changed], flags));
        }
        return true;
    }

    static bool Dereferences(BasicBlock block, Register tested, Register receiver, Func<Instruction, bool>? receiverCall)
    {
        Dictionary<Register, ulong> aliases = new() { [tested] = 0 };
        var info = new InstructionInfoFactory();
        foreach (var op in block.Instructions.Take(4))
        {
            if (op.SegmentPrefix != Register.None) return false;
            if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall ||
                op.FlowControl == FlowControl.UnconditionalBranch && block.Edges is [{ Kind: "tail call" }])
                return aliases.TryGetValue(receiver, out var delta) && delta == 0 && receiverCall?.Invoke(op) == true;
            if (op.FlowControl != FlowControl.Next) return false;
            bool address = op.MemoryIndex == Register.None && aliases.ContainsKey(op.MemoryBase);
            if (op.Mnemonic != Mnemonic.Pop && info.GetInfo(op).GetUsedMemory().Any())
                return address && op.MemoryDisplacement64 < 4096 - aliases[op.MemoryBase] &&
                    op.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx or Mnemonic.Movsx or Mnemonic.Movsxd or Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Add or Mnemonic.Sub;
            ulong? copy = op.Mnemonic == Mnemonic.Mov && op.Op1Kind == OpKind.Register && aliases.TryGetValue(op.Op1Register, out var offset) ? offset :
                op.Code == Code.Lea_r64_m && address && op.MemoryDisplacement64 < 4096 - aliases[op.MemoryBase] ? aliases[op.MemoryBase] + op.MemoryDisplacement64 : null;
            foreach (var r in info.GetInfo(op).GetUsedRegisters())
                if (r.Access != OpAccess.Read) aliases.Remove(r.Register.GetFullRegister());
            if (copy.HasValue && op.Op0Register.IsGPR64()) aliases[op.Op0Register] = copy.Value;
        }
        return false;
    }

    public static GuardProjection[] Find(BasicBlock[] blocks, bool handler, Func<ulong, bool> unregistered, Func<ulong, Usage?> usage, Func<Instruction, bool> testedReceiver, ulong? classInit = null, ulong? nullThrow = null, Func<ulong, bool>? forwardsToNullThrow = null, Func<Instruction, int>? arrayElementSize = null, Func<ulong, bool>? boundsThrow = null, Func<ulong, bool>? forwardsToClassInit = null, Func<Instruction, bool>? receiverCall = null, Register receiver = Register.RCX)
    {
        if (handler) return [];
        var byStart = blocks.ToDictionary(b => b.Start);
        var incoming = blocks.SelectMany(b => b.Edges).ToLookup(e => e.Target);
        List<GuardProjection> guards = [];
        static bool CompareZero(Instruction i) => i.Mnemonic == Mnemonic.Cmp && i.Op0Kind == OpKind.Memory && i.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 && i.GetImmediate(1) == 0 && i.SegmentPrefix == Register.None;
        bool Helper(Instruction i) => i.FlowControl == FlowControl.Call && unregistered(i.NearBranchTarget);
        bool Arm(ulong start, out BasicBlock block) => byStart.TryGetValue(start, out block!) && incoming[start].Count() == 1;
        bool Init(Instruction call) => Helper(call) && (call.NearBranchTarget == classInit || forwardsToClassInit?.Invoke(call.NearBranchTarget) == true);
        bool LoadsClass(Instruction[] ops, Register klass)
        {
            var info = new InstructionInfoFactory();
            foreach (var op in ops.SkipLast(2).TakeLast(5).Reverse())
            {
                if (op.FlowControl != FlowControl.Next) return false;
                if (op.Code == Code.Mov_r64_rm64 && op.Op0Register == klass && op.IsIPRelativeMemoryOperand && op.SegmentPrefix == Register.None)
                    return usage(op.IPRelativeMemoryAddress) is { Kind: 1 or 2 };
                if (info.GetInfo(op).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == klass && r.Access != OpAccess.Read)) return false;
            }
            return false;
        }
        foreach (var b in blocks)
        {
            var ops = b.Instructions;
            if (ops.Length < 2 || b.Edges.Length != 2) continue;
            var test = ops[^2]; var jump = ops[^1];
            var klass = test.MemoryBase;
            if (jump.Mnemonic == Mnemonic.Jne && CompareZero(test) && test.MemorySize.GetSize() == 4 &&
                test.MemoryDisplacement64 is 224 or 228 && test.MemoryIndex == Register.None && klass.IsGPR64() &&
                Arm(jump.NextIP, out var coldInit) && coldInit.Edges is [var edge] && edge.Target == jump.NearBranchTarget &&
                byStart.ContainsKey(edge.Target) && LoadsClass(ops, klass))
            {
                var body = coldInit.Instructions;
                if (body is [.., { FlowControl: FlowControl.UnconditionalBranch }]) body = body[..^1];
                if ((body.Length == 1 && klass == receiver || body is [{ Mnemonic: Mnemonic.Mov } arg, _] &&
                    arg.Op0Register == receiver && arg.Op1Register == klass) && Init(body[^1]))
                    guards.Add(new(b.Start, edge.Target, "runtime class init", test.IP));
            }
            if (jump.Mnemonic == Mnemonic.Je && test.Mnemonic == Mnemonic.Test && test.Op0Kind == OpKind.Memory
                && klass.GetSize() == 8 && test.MemoryIndex == Register.None && test.MemoryDisplacement64 == 307
                && test.SegmentPrefix == Register.None && test.Op1Kind == OpKind.Immediate8 && test.Immediate8 == 2
                && ops.Length >= 3 && ops[^3].Code == Code.Mov_r64_rm64 && ops[^3].Op0Register == klass
                && ops[^3].IsIPRelativeMemoryOperand && usage(ops[^3].IPRelativeMemoryAddress) is { Kind: 1 }
                && Arm(jump.NextIP, out var started) && started.Instructions is [var cmp, var skip]
                && CompareZero(cmp) && cmp.MemoryBase == klass && cmp.MemoryIndex == Register.None && cmp.MemorySize.GetSize() == 4 && cmp.MemoryDisplacement64 is 224 or 228
                && skip.Mnemonic == Mnemonic.Jne && skip.NearBranchTarget == jump.NearBranchTarget
                && Arm(skip.NextIP, out var invoke) && invoke.Edges is [var join] && join.Target == skip.NearBranchTarget)
            {
                var work = invoke.Instructions.Where(i => i.FlowControl != FlowControl.UnconditionalBranch).ToArray();
                if (work.Length > 0 && Init(work[^1]) && (work.Length == 1 && klass == receiver
                    || work is [var move, _] && move.Mnemonic == Mnemonic.Mov && move.Op0Register == receiver && move.Op1Register == klass))
                    guards.Add(new(b.Start, join.Target, "runtime class init"));
            }
            if (test.Code == Code.Cmp_r64_rm64 && test.Op1Kind == OpKind.Memory && test.SegmentPrefix == Register.None && test.MemoryIndex == Register.None &&
                test.MemoryDisplacement64 == 24 && jump.Mnemonic is Mnemonic.Jae or Mnemonic.Jb && arrayElementSize?.Invoke(test) is > 0 and var width)
            {
                ulong cold = jump.Mnemonic == Mnemonic.Jae ? jump.NearBranchTarget : jump.NextIP;
                ulong live = jump.Mnemonic == Mnemonic.Jae ? jump.NextIP : jump.NearBranchTarget;
                if (Arm(cold, out var fault) && fault.Instructions is [var raise, var trap] && Helper(raise) && trap.Mnemonic is Mnemonic.Ud2 or Mnemonic.Int3 &&
                    boundsThrow?.Invoke(raise.NearBranchTarget) == true && byStart.TryGetValue(live, out var user) && user.Instructions is [var access, ..] &&
                    access.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx or Mnemonic.Movsx && (access.Op0Kind == OpKind.Memory || access.Op1Kind == OpKind.Memory) &&
                    test.MemoryBase.IsGPR64() && test.Op0Register != test.MemoryBase && access.MemoryBase == test.MemoryBase && access.MemoryIndex == test.Op0Register &&
                    access.MemoryIndexScale == width && access.MemorySize.GetSize() == width && access.MemoryDisplacement64 == 32 && access.SegmentPrefix == Register.None)
                    guards.Add(new(b.Start, live, "cold array bounds fault"));
            }
            if (IsNullTest(test, out var tested) && testedReceiver(test) && jump.Mnemonic is Mnemonic.Je or Mnemonic.Jne)
            {
                ulong cold = jump.Mnemonic == Mnemonic.Je ? jump.NearBranchTarget : jump.NextIP;
                ulong live = jump.Mnemonic == Mnemonic.Je ? jump.NextIP : jump.NearBranchTarget;
                if (byStart.TryGetValue(cold, out var fault) && IsNullTrapBlock(fault, unregistered, receiver, nullThrow, forwardsToNullThrow) &&
                    byStart.TryGetValue(live, out var user) && Dereferences(user, tested, receiver, receiverCall))
                    guards.Add(new(b.Start, live, "cold null fault"));
            }
        }
        return guards.ToArray();
    }
}

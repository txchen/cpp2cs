using Iced.Intel;

namespace Cpp2Cs;

record GuardProjection(ulong Test, ulong UserPath, string Reason, ulong? CompareSite = null, Register PreservedRegister = Register.None);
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

    static int Comparison(Instruction[] ops)
    {
        int i = ops.Length - 2;
        while (i >= 0 && ops[i].FlowControl == FlowControl.Next && ops[i].RflagsModified == 0 && ops[i].RflagsRead == 0) i--;
        return i;
    }

    static bool WritesTest(Instruction op, Instruction test)
    {
        if (op.Op0Kind != OpKind.Memory || op.MemoryBase != test.MemoryBase) return false;
        ulong start = op.MemoryDisplacement64;
        ulong address = test.MemoryDisplacement64;
        return op.MemoryIndex != Register.None || unchecked(start - address) < (uint)test.MemorySize.GetSize() ||
            unchecked(address - start) < (uint)op.MemorySize.GetSize();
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
            int i = Comparison(ops);
            if (i < 0 || ops[i] is not { Code: Code.Cmp_rm8_imm8, IsIPRelativeMemoryOperand: true, SegmentPrefix: Register.None, Immediate8: 0 } test ||
                !flag(test.IPRelativeMemoryAddress) || ops[(i + 1)..^1].Any(op => WritesTest(op, test))) continue;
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

    public static int ValueWidth(string type) => type switch
    {
        "System.Boolean" or "System.Byte" or "System.SByte" => 1,
        "System.Int16" or "System.UInt16" or "System.Char" => 2,
        "System.Int32" or "System.UInt32" or "System.Single" => 4,
        _ => 8
    };

    public static bool MetadataContinuation(BasicBlock block, string result) =>
        MetadataContinuation([block], block.Start, result, new Win64());

    public static bool MetadataContinuation(BasicBlock[] blocks, ulong userPath, string result, IAbiLowering abi,
        Func<Instruction, IEnumerable<(Register Register, int Width)>>? arguments = null, IEnumerable<Register>? preserved = null)
    {
        if (blocks.Length > 256) return false;
        var byStart = blocks.ToDictionary(b => b.Start);
        var info = new InstructionInfoFactory();
        Dictionary<ulong, (Dictionary<Register, int> Registers, RflagsBits Flags)> seen = [];
        Queue<(ulong Start, Dictionary<Register, int> Registers, RflagsBits Flags)> work = new();
        var initial = abi.VolatileRegisters.ToDictionary(r => r.GetFullRegister(), _ => 0);
        foreach (var r in preserved ?? []) initial.Remove(r.GetFullRegister());
        work.Enqueue((userPath, initial, ~RflagsBits.None));
        while (work.TryDequeue(out var path))
        {
            if (!byStart.TryGetValue(path.Start, out var block)) return false;
            var changed = path.Registers;
            bool Missing(Register reg, int width) =>
                changed.TryGetValue(reg.GetFullRegister(), out int defined) && defined < (TypedReturn.IsHigh8(reg) ? 2 : width);
            var flags = path.Flags;
            if (seen.TryGetValue(path.Start, out var prior))
            {
                if ((flags & ~prior.Flags) == 0 && changed.All(p => prior.Registers.TryGetValue(p.Key, out int w) && w <= p.Value)) continue;
                foreach (var (reg, width) in prior.Registers)
                    changed[reg] = Math.Min(width, changed.GetValueOrDefault(reg, width));
                flags |= prior.Flags;
            }
            seen[path.Start] = (new(changed), flags);
            bool done = false;
            foreach (var op in block.Instructions)
            {
                if (op.Code == Code.Retnq)
                {
                    var ret = result is "System.Single" or "System.Double" ? Register.XMM0 : Register.RAX;
                    if (result != "System.Void" && Missing(ret, ValueWidth(result))) return false;
                    done = true;
                    break;
                }
                if ((op.RflagsRead & flags) != 0) return false;
                var used = info.GetInfo(op).GetUsedRegisters().ToArray();
                bool zero = op.Mnemonic is Mnemonic.Xor or Mnemonic.Xorps or Mnemonic.Xorpd &&
                    op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Register && op.Op0Register == op.Op1Register;
                if (!zero && used.Any(r => r.Access != OpAccess.Write && Missing(r.Register, r.Register.GetSize()))) return false;
                if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall ||
                    op.FlowControl == FlowControl.UnconditionalBranch && block.Edges is [{ Kind: "tail call" }])
                {
                    if (arguments?.Invoke(op).Any(r => Missing(r.Register, r.Width)) == true) return false;
                    done = true;
                    break;
                }
                if (op.FlowControl is not (FlowControl.Next or FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch)) return false;
                foreach (var r in used)
                {
                    var full = r.Register.GetFullRegister();
                    if (r.Access != OpAccess.Write && !zero || TypedReturn.IsHigh8(r.Register) || !changed.TryGetValue(full, out int previous)) continue;
                    int width = r.Register.GetSize();
                    if (width >= 8 || width >= 4 && (r.Register.IsGPR() || zero)) changed.Remove(full);
                    else changed[full] = Math.Max(previous, width);
                }
                flags &= ~(op.RflagsWritten | op.RflagsSet | op.RflagsCleared);
            }
            if (done) continue;
            if (block.Edges.Length == 0) return false;
            foreach (var edge in block.Edges) work.Enqueue((edge.Target, new(changed), flags));
        }
        return true;
    }

    static bool Dereferences(BasicBlock block, Register tested, Register receiver, Func<Instruction, bool>? receiverCall, Func<ulong, Usage?> usage)
    {
        Dictionary<Register, ulong> aliases = new() { [tested] = 0 };
        var info = new InstructionInfoFactory();
        bool MethodSlot(Instruction op) => receiver == Register.RCX &&
            op is { Code: Code.Mov_r64_rm64, MemoryBase: Register.RIP, Op0Register: Register.RDX or Register.R8 or Register.R9,
                HasRepPrefix: false, HasRepnePrefix: false, SegmentPrefix: Register.None } &&
            usage(op.IPRelativeMemoryAddress) is { Kind: 3 or 6 };
        var ops = block.Instructions;
        int epilogue = ops switch
        {
            [.., { Code: Code.Add_rm64_imm8, Op0Register: Register.RSP, Immediate8: 40 }, { Code: Code.Jmp_rel32_64 }] => 2,
            [.., { Code: Code.Add_rm64_imm8, Op0Register: Register.RSP, Immediate8: 32 }, { Code: Code.Pop_r64 } pop,
                { Code: Code.Jmp_rel32_64 }] when TypedReturn.IsNonvolatile(pop.Op0Register) => 3,
            _ => 0
        };
        bool tail = receiver == Register.RCX && block.Edges is [{ Kind: "tail call" }] && epilogue != 0;
        int setup = tail ? ops.Length - epilogue : Array.FindIndex(ops, 0, Math.Min(4, ops.Length), op => op.Code == Code.Call_rel32_64);
        bool direct = setup is >= 0 and <= 3 &&
            ops.Take(setup).All(op => op.Op0Kind == OpKind.Register && op.Op0Register.GetFullRegister() != Register.RSP &&
                (op.Mnemonic == Mnemonic.Mov && op.Op1Kind != OpKind.Memory || MethodSlot(op) ||
                 op.Mnemonic == Mnemonic.Xor && op.Op0Register == op.Op1Register));
        foreach (var op in ops.Take(tail && direct ? ops.Length : 4))
        {
            if (op.SegmentPrefix != Register.None) return false;
            if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall ||
                op.FlowControl == FlowControl.UnconditionalBranch && block.Edges is [{ Kind: "tail call" }])
                return aliases.TryGetValue(receiver, out var delta) && delta == 0 && receiverCall?.Invoke(op) == true;
            if (op.FlowControl != FlowControl.Next) return false;
            bool address = op.MemoryIndex == Register.None && aliases.ContainsKey(op.MemoryBase);
            if (op.Mnemonic != Mnemonic.Pop && !(direct && MethodSlot(op)) && info.GetInfo(op).GetUsedMemory().Any())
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

    public static GuardProjection[] Find(BasicBlock[] blocks, bool handler, Func<ulong, bool> unregistered, Func<ulong, Usage?> usage, Func<Instruction, bool> testedReceiver, ulong? classInit = null, ulong? nullThrow = null, Func<ulong, bool>? forwardsToNullThrow = null, Func<Instruction, int>? arrayElementSize = null, Func<ulong, bool>? boundsThrow = null, Func<ulong, bool>? forwardsToClassInit = null, Func<Instruction, bool>? receiverCall = null, Register receiver = Register.RCX, ulong? staticFieldsOffset = null,
        Func<Usage, Instruction, bool>? classUse = null)
    {
        if (handler) return [];
        var byStart = blocks.ToDictionary(b => b.Start);
        var incoming = blocks.SelectMany(b => b.Edges).ToLookup(e => e.Target);
        List<GuardProjection> guards = [];
        static bool CompareZero(Instruction i) => i.Mnemonic == Mnemonic.Cmp && i.Op0Kind == OpKind.Memory && i.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 && i.GetImmediate(1) == 0 && i.SegmentPrefix == Register.None;
        bool Helper(Instruction i) => i.FlowControl == FlowControl.Call && unregistered(i.NearBranchTarget);
        bool Arm(ulong start, out BasicBlock block) => byStart.TryGetValue(start, out block!) && incoming[start].Count() == 1;
        bool Init(Instruction call) => Helper(call) && (call.NearBranchTarget == classInit || forwardsToClassInit?.Invoke(call.NearBranchTarget) == true);
        var info = new InstructionInfoFactory();
        bool Writes(Instruction op, Register reg) => info.GetInfo(op).GetUsedRegisters()
            .Any(r => r.Register.GetFullRegister() == reg && r.Access is not (OpAccess.Read or OpAccess.CondRead));
        static bool Reload(Instruction op, Register klass) => op.Code == Code.Mov_r64_rm64 && op.Op0Register == klass &&
            op.IsIPRelativeMemoryOperand && op.SegmentPrefix == Register.None;
        bool LoadsClass(Instruction[] ops, int before, Register klass, out ulong slotAddress)
        {
            slotAddress = 0;
            for (int i = before - 1; i >= Math.Max(0, before - 8); i--)
            {
                var op = ops[i];
                if (op.FlowControl != FlowControl.Next) return false;
                if (Reload(op, klass))
                {
                    slotAddress = op.IPRelativeMemoryAddress;
                    return usage(slotAddress) is { Kind: 1 or 2 } && !ops[(i + 1)..^1].Any(next => WritesTest(next, op));
                }
                if (Writes(op, klass)) return false;
            }
            return false;
        }
        bool IsZeroedBefore(Instruction[] ops, int before, Register reg)
        {
            bool Zero(Instruction op) => op.Op0Register.GetFullRegister() == reg && op.Op0Register.GetSize() >= 4 &&
                (op.Mnemonic == Mnemonic.Xor && op.Op0Register == op.Op1Register ||
                 op.Mnemonic == Mnemonic.Mov && op.Op1Kind is OpKind.Immediate32 or OpKind.Immediate32to64 or OpKind.Immediate64 && op.GetImmediate(1) == 0);
            bool nonvolatile = TypedReturn.IsNonvolatile(reg) && !(receiver == Register.RDI && reg is Register.RDI or Register.RSI);
            for (int i = before - 1; i >= 0; i--)
            {
                if (Writes(ops[i], reg)) return Zero(ops[i]);
                if (ops[i].FlowControl != FlowControl.Next && !nonvolatile) return false;
            }
            if (ops == blocks[0].Instructions || !nonvolatile || !blocks[0].Instructions.Any(Zero)) return false;
            return blocks.All(b => b.Instructions.All(op => !Writes(op, reg) || Zero(op) ||
                op.Mnemonic == Mnemonic.Pop && b.Edges.Length == 0));
        }
        bool ScheduledLoad(Instruction[] ops, Register klass, ulong join)
        {
            if (classUse == null || receiver != Register.RCX || klass != receiver || ops.Length < 4 ||
                !Reload(ops[^4], klass) || ops[^4].MemoryBase != Register.RIP ||
                usage(ops[^4].IPRelativeMemoryAddress) is not { Kind: 1 } slot ||
                ops[^3] is not { Mnemonic: Mnemonic.Mov, Op0Kind: OpKind.Register, SegmentPrefix: Register.None } move ||
                move.HasRepPrefix || move.HasRepnePrefix || move.HasLockPrefix || !TypedReturn.IsNonvolatile(move.Op0Register) ||
                move.Op1Kind != OpKind.Register ||
                !byStart.TryGetValue(join, out var next)) return false;
            var work = next.Instructions;
            if (work is [{ Code: Code.Mov_r64_rm64, MemoryBase: Register.RCX, MemoryIndex: Register.None, SegmentPrefix: Register.None } storage, var field, ..] &&
                storage.MemoryDisplacement64 == staticFieldsOffset && field.MemoryBase == storage.Op0Register &&
                field.MemoryIndex == Register.None && field.SegmentPrefix == Register.None && field.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx)
                return classUse(slot, field);
            foreach (var op in work)
            {
                if (op.HasRepPrefix || op.HasRepnePrefix || op.HasLockPrefix || op.SegmentPrefix != Register.None) return false;
                if (op.Code == Code.Call_rel32_64 || op.Code == Code.Jmp_rel32_64 && next.Edges is [{ Kind: "tail call" }])
                    return classUse(slot, op);
                if (op.Op0Kind != OpKind.Register ||
                    !(op.Mnemonic == Mnemonic.Mov && op.Op1Kind == OpKind.Register ||
                      op.Mnemonic == Mnemonic.Xor && op.Op0Register == op.Op1Register ||
                      op.Code == Code.Add_rm64_imm8 && op.Op0Register == Register.RSP ||
                      op.Code == Code.Pop_r64 && TypedReturn.IsNonvolatile(op.Op0Register))) return false;
            }
            return false;
        }
        foreach (var b in blocks)
        {
            var ops = b.Instructions;
            if (ops.Length < 2 || b.Edges.Length != 2) continue;
            var test = ops[^2]; var jump = ops[^1];
            var klass = test.MemoryBase;
            int ci = Comparison(ops);
            if (jump.Mnemonic == Mnemonic.Jne && ci >= 0 && ops[ci] is { Mnemonic: Mnemonic.Cmp, Op0Kind: OpKind.Memory,
                MemoryIndex: Register.None, MemoryDisplacement64: 224 or 228, SegmentPrefix: Register.None } check &&
                check.MemorySize.GetSize() == 4 && check.MemoryBase.IsGPR64() &&
                (CompareZero(check) || check.Op1Register.IsGPR32() && IsZeroedBefore(ops, ci, check.Op1Register.GetFullRegister())) &&
                Arm(jump.NextIP, out var coldInit) && coldInit.Edges is [var edge] && edge.Target == jump.NearBranchTarget &&
                byStart.ContainsKey(edge.Target) && LoadsClass(ops, ci, check.MemoryBase, out ulong slot) &&
                !ops[(ci + 1)..^1].Any(op => Writes(op, check.MemoryBase) || WritesTest(op, check)))
            {
                var body = coldInit.Instructions;
                if (body is [.., { FlowControl: FlowControl.UnconditionalBranch }]) body = body[..^1];
                var preserved = Register.None;
                if (body is [.., var reload] && Reload(reload, check.MemoryBase) && reload.IPRelativeMemoryAddress == slot)
                {
                    preserved = check.MemoryBase;
                    body = body[..^1];
                }
                if ((body.Length == 1 && check.MemoryBase == receiver || body is [{ Mnemonic: Mnemonic.Mov } arg, _] &&
                    arg.Op0Register == receiver && arg.Op1Register == check.MemoryBase) && Init(body[^1]))
                    guards.Add(new(b.Start, edge.Target, "runtime class init", check.IP, preserved));
            }
            if (jump.Mnemonic == Mnemonic.Je && test.Mnemonic == Mnemonic.Test && test.Op0Kind == OpKind.Memory
                && klass.GetSize() == 8 && test.MemoryIndex == Register.None && test.MemoryDisplacement64 == 307
                && test.SegmentPrefix == Register.None && test.Op1Kind == OpKind.Immediate8 && test.Immediate8 == 2
                && ops.Length >= 3 && Arm(jump.NextIP, out var started) && started.Instructions is [var cmp, var skip]
                && CompareZero(cmp) && cmp.MemoryBase == klass && cmp.MemoryIndex == Register.None && cmp.MemorySize.GetSize() == 4 && cmp.MemoryDisplacement64 is 224 or 228
                && skip.Mnemonic == Mnemonic.Jne && skip.NearBranchTarget == jump.NearBranchTarget
                && Arm(skip.NextIP, out var invoke) && invoke.Edges is [var join] && join.Target == skip.NearBranchTarget)
            {
                var load = ops[^3];
                if (!Reload(load, klass) || usage(load.IPRelativeMemoryAddress) is not { Kind: 1 })
                {
                    if (!ScheduledLoad(ops, klass, join.Target)) continue;
                    load = ops[^4];
                }
                var work = invoke.Instructions;
                if (work is [.., { FlowControl: FlowControl.UnconditionalBranch }]) work = work[..^1];
                var preserved = Register.None;
                if (work is [.., var reload] && Reload(reload, klass) && reload.MemoryBase == Register.RIP &&
                    reload.IPRelativeMemoryAddress == load.IPRelativeMemoryAddress &&
                    cmp.SegmentPrefix == Register.None && byStart.TryGetValue(join.Target, out var continuation) &&
                    continuation.Instructions is [{ Code: Code.Mov_r64_rm64, MemoryIndex: Register.None, SegmentPrefix: Register.None } storage, ..] &&
                    storage.MemoryBase == klass && storage.MemoryDisplacement64 == staticFieldsOffset)
                {
                    preserved = klass;
                    work = work[..^1];
                }
                if (work.Length > 0 && Init(work[^1]) && (work.Length == 1 && klass == receiver
                    || work is [var move, _] && move.Mnemonic == Mnemonic.Mov && move.Op0Register == receiver && move.Op1Register == klass))
                    guards.Add(new(b.Start, join.Target, "runtime class init", PreservedRegister: preserved));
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
                    byStart.TryGetValue(live, out var user) && Dereferences(user, tested, receiver, receiverCall, usage))
                    guards.Add(new(b.Start, live, "cold null fault"));
            }
        }
        return guards.ToArray();
    }
}

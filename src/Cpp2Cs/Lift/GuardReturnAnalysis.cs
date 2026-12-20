using Iced.Intel;

namespace Cpp2Cs;

static class GuardReturnAnalysis
{
    readonly record struct GuardRegValue(bool HasByte, byte ByteValue, bool HasDword, uint DwordValue)
    {
        public static GuardRegValue FromByte(byte value) => new(true, value, false, 0);
        public static GuardRegValue FromDword(uint value) => new(true, (byte)value, true, value);
        public GuardRegValue WithLowByte(byte value) => HasDword
            ? new(true, value, true, (DwordValue & 0xFFFFFF00u) | value)
            : new(true, value, false, 0);
    }

    sealed class GuardEvalState
    {
        public Dictionary<Register, GuardRegValue> Regs { get; }
        public bool? ZeroFlag { get; set; }
        public bool? CarryFlag { get; set; }

        public GuardEvalState(Dictionary<Register, GuardRegValue>? regs = null, bool? zeroFlag = null, bool? carryFlag = null)
        {
            Regs = regs != null ? new(regs) : [];
            ZeroFlag = zeroFlag;
            CarryFlag = carryFlag;
        }

        public GuardEvalState Clone() => new(Regs, ZeroFlag, CarryFlag);
    }

    static bool StepGuardInstruction(Instruction ins, InstructionInfoFactory info, GuardEvalState state)
    {
        if (ins.Mnemonic == Mnemonic.Nop) return true;

        var usedInfo = info.GetInfo(ins);
        foreach (var mem in usedInfo.GetUsedMemory())
            if (mem.Access is not (OpAccess.Read or OpAccess.CondRead))
                return false;

        void InvalidateWrittenRegs()
        {
            foreach (var r in usedInfo.GetUsedRegisters())
                if (r.Access is not (OpAccess.Read or OpAccess.CondRead))
                    state.Regs.Remove(r.Register.GetFullRegister());
            if (ins.RflagsModified != RflagsBits.None)
            {
                state.ZeroFlag = null;
                state.CarryFlag = null;
            }
        }

        if (ins.Mnemonic == Mnemonic.Pop && ins.Op0Kind == OpKind.Register)
        {
            var full = ins.Op0Register.GetFullRegister();
            if (full == Register.RAX) return false;
            state.Regs.Remove(full);
            return true;
        }

        if (ins.Op0Kind == OpKind.Register && ins.Op0Register.GetFullRegister() == Register.RSP &&
            ins.Mnemonic is Mnemonic.Add or Mnemonic.Sub or Mnemonic.Lea)
        {
            if (ins.Mnemonic != Mnemonic.Lea)
            {
                state.ZeroFlag = null;
                state.CarryFlag = null;
            }
            return true;
        }

        switch (ins.Mnemonic)
        {
            case Mnemonic.Test when ins.Op0Kind == OpKind.Register:
            {
                var full = ins.Op0Register.GetFullRegister();
                int size = ins.Op0Register.GetSize();
                state.ZeroFlag = null;
                state.CarryFlag = false;
                if (ins.Op1Kind == OpKind.Register && ins.Op0Register == ins.Op1Register)
                {
                    if (state.Regs.TryGetValue(full, out var rv))
                    {
                        if (size == 1 && rv.HasByte) state.ZeroFlag = rv.ByteValue == 0;
                        else if (size >= 4 && rv.HasDword) state.ZeroFlag = rv.DwordValue == 0;
                    }
                }
                else if (Amd64.TryGetImmediate(ins, 1, out ulong imm) && state.Regs.TryGetValue(full, out var rv))
                {
                    if (size == 1 && rv.HasByte) state.ZeroFlag = (rv.ByteValue & (byte)imm) == 0;
                    else if (size >= 4 && rv.HasDword) state.ZeroFlag = (rv.DwordValue & (uint)imm) == 0;
                    else if (size >= 4 && (imm & ~0xFFUL) == 0 && rv.HasByte) state.ZeroFlag = (rv.ByteValue & (byte)imm) == 0;
                }
                return true;
            }

            case Mnemonic.Cmp when ins.Op0Kind == OpKind.Register && Amd64.TryGetImmediate(ins, 1, out ulong imm):
            {
                var full = ins.Op0Register.GetFullRegister();
                int size = ins.Op0Register.GetSize();
                state.ZeroFlag = null;
                state.CarryFlag = null;
                if (state.Regs.TryGetValue(full, out var rv))
                {
                    if (size == 1 && rv.HasByte)
                    {
                        byte b = (byte)imm;
                        state.ZeroFlag = rv.ByteValue == b;
                        state.CarryFlag = rv.ByteValue < b;
                    }
                    else if (size >= 4 && rv.HasDword)
                    {
                        uint d = unchecked((uint)imm);
                        state.ZeroFlag = rv.DwordValue == d;
                        state.CarryFlag = rv.DwordValue < d;
                    }
                }
                return true;
            }

            case Mnemonic.Sete or Mnemonic.Setne when ins.Op0Kind == OpKind.Register && ins.Op0Register.GetSize() == 1:
            {
                var full = ins.Op0Register.GetFullRegister();
                if (state.ZeroFlag is bool zf)
                {
                    byte b = (ins.Mnemonic == Mnemonic.Sete ? zf : !zf) ? (byte)1 : (byte)0;
                    state.Regs[full] = state.Regs.TryGetValue(full, out var existing)
                        ? existing.WithLowByte(b)
                        : GuardRegValue.FromByte(b);
                }
                else
                {
                    state.Regs.Remove(full);
                }
                return true;
            }

            case Mnemonic.Neg when ins.Op0Kind == OpKind.Register:
            {
                var full = ins.Op0Register.GetFullRegister();
                int size = ins.Op0Register.GetSize();
                if (state.Regs.TryGetValue(full, out var rv))
                {
                    if (size == 1 && rv.HasByte)
                    {
                        state.CarryFlag = rv.ByteValue != 0;
                        byte r = unchecked((byte)(0 - rv.ByteValue));
                        state.ZeroFlag = r == 0;
                        state.Regs[full] = rv.WithLowByte(r);
                        return true;
                    }
                    if (size >= 4 && rv.HasDword)
                    {
                        state.CarryFlag = rv.DwordValue != 0;
                        uint r = unchecked(0u - rv.DwordValue);
                        state.ZeroFlag = r == 0;
                        state.Regs[full] = GuardRegValue.FromDword(r);
                        return true;
                    }
                }
                InvalidateWrittenRegs();
                return true;
            }

            case Mnemonic.Not when ins.Op0Kind == OpKind.Register:
            {
                var full = ins.Op0Register.GetFullRegister();
                int size = ins.Op0Register.GetSize();
                if (state.Regs.TryGetValue(full, out var rv))
                {
                    if (size == 1 && rv.HasByte)
                    {
                        state.Regs[full] = rv.WithLowByte(unchecked((byte)~rv.ByteValue));
                        return true;
                    }
                    if (size >= 4 && rv.HasDword)
                    {
                        state.Regs[full] = GuardRegValue.FromDword(~rv.DwordValue);
                        return true;
                    }
                }
                InvalidateWrittenRegs();
                return true;
            }

            case Mnemonic.Sbb when ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register &&
                ins.Op0Register == ins.Op1Register && ins.Op0Register.GetSize() >= 4:
            {
                var full = ins.Op0Register.GetFullRegister();
                if (state.CarryFlag is bool cf)
                {
                    uint r = cf ? 0xFFFFFFFFu : 0u;
                    state.Regs[full] = GuardRegValue.FromDword(r);
                    state.ZeroFlag = r == 0;
                    state.CarryFlag = cf;
                }
                else
                {
                    InvalidateWrittenRegs();
                }
                return true;
            }

            case Mnemonic.Mov when ins.Op0Kind == OpKind.Register:
            {
                var dst = ins.Op0Register.GetFullRegister();
                int size = ins.Op0Register.GetSize();
                if (Amd64.TryGetImmediate(ins, 1, out ulong imm))
                {
                    if (size >= 4)
                        state.Regs[dst] = GuardRegValue.FromDword(unchecked((uint)imm));
                    else if (size == 1)
                        state.Regs[dst] = state.Regs.TryGetValue(dst, out var existing)
                            ? existing.WithLowByte((byte)imm)
                            : GuardRegValue.FromByte((byte)imm);
                    else
                        state.Regs.Remove(dst);
                    return true;
                }
                if (ins.Op1Kind == OpKind.Register)
                {
                    var src = ins.Op1Register.GetFullRegister();
                    if (state.Regs.TryGetValue(src, out var srv))
                    {
                        if (size >= 4)
                        {
                            state.Regs[dst] = srv;
                            return true;
                        }
                        if (size == 1 && srv.HasByte)
                        {
                            state.Regs[dst] = state.Regs.TryGetValue(dst, out var existing)
                                ? existing.WithLowByte(srv.ByteValue)
                                : GuardRegValue.FromByte(srv.ByteValue);
                            return true;
                        }
                    }
                }
                state.Regs.Remove(dst);
                return true;
            }

            case Mnemonic.Movzx when ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register &&
                ins.Op0Register.GetSize() >= 4 && ins.Op1Register.GetSize() == 1:
            {
                var dst = ins.Op0Register.GetFullRegister();
                var src = ins.Op1Register.GetFullRegister();
                if (state.Regs.TryGetValue(src, out var srv) && srv.HasByte)
                    state.Regs[dst] = GuardRegValue.FromDword(srv.ByteValue);
                else
                    state.Regs.Remove(dst);
                return true;
            }

            case Mnemonic.Movsx or Mnemonic.Movsxd when ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register &&
                ins.Op0Register.GetSize() >= 4:
            {
                var dst = ins.Op0Register.GetFullRegister();
                var src = ins.Op1Register.GetFullRegister();
                int srcSize = ins.Op1Register.GetSize();
                if (state.Regs.TryGetValue(src, out var srv))
                {
                    if (srcSize == 1 && srv.HasByte)
                    {
                        state.Regs[dst] = GuardRegValue.FromDword(unchecked((uint)(int)(sbyte)srv.ByteValue));
                        return true;
                    }
                    if (srcSize == 4 && srv.HasDword)
                    {
                        state.Regs[dst] = GuardRegValue.FromDword(srv.DwordValue);
                        return true;
                    }
                }
                state.Regs.Remove(dst);
                return true;
            }

            case Mnemonic.Cmove or Mnemonic.Cmovne when ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register &&
                ins.Op0Register.GetSize() >= 4:
            {
                var dst = ins.Op0Register.GetFullRegister();
                var src = ins.Op1Register.GetFullRegister();
                if (state.ZeroFlag is bool zf)
                {
                    bool take = ins.Mnemonic == Mnemonic.Cmove ? zf : !zf;
                    if (take)
                    {
                        if (state.Regs.TryGetValue(src, out var srv)) state.Regs[dst] = srv;
                        else state.Regs.Remove(dst);
                    }
                }
                else
                {
                    state.Regs.Remove(dst);
                }
                return true;
            }

            case Mnemonic.Lea when ins.Op0Kind == OpKind.Register && ins.Op0Register.GetSize() >= 4 && ins.Op1Kind == OpKind.Memory:
            {
                var dst = ins.Op0Register.GetFullRegister();
                if (ins.MemoryBase is Register.RIP or Register.RSP)
                {
                    state.Regs.Remove(dst);
                    return true;
                }
                uint acc = unchecked((uint)ins.MemoryDisplacement64);
                bool ok = true;
                if (ins.MemoryBase != Register.None)
                {
                    if (state.Regs.TryGetValue(ins.MemoryBase.GetFullRegister(), out var bv) && bv.HasDword)
                        acc = unchecked(acc + bv.DwordValue);
                    else
                        ok = false;
                }
                if (ok && ins.MemoryIndex != Register.None)
                {
                    if (state.Regs.TryGetValue(ins.MemoryIndex.GetFullRegister(), out var iv) && iv.HasDword)
                        acc = unchecked(acc + iv.DwordValue * (uint)ins.MemoryIndexScale);
                    else
                        ok = false;
                }
                if (ok) state.Regs[dst] = GuardRegValue.FromDword(acc);
                else state.Regs.Remove(dst);
                return true;
            }

            case Mnemonic.Xor or Mnemonic.Sub when ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register &&
                ins.Op0Register == ins.Op1Register && ins.Op0Register.GetSize() >= 4:
            {
                state.Regs[ins.Op0Register.GetFullRegister()] = GuardRegValue.FromDword(0);
                state.ZeroFlag = true;
                state.CarryFlag = false;
                return true;
            }

            case Mnemonic.Add or Mnemonic.Sub or Mnemonic.And or Mnemonic.Or or Mnemonic.Xor or Mnemonic.Shl or Mnemonic.Shr or Mnemonic.Sar or Mnemonic.Imul or Mnemonic.Inc or Mnemonic.Dec
                when ins.Op0Kind == OpKind.Register:
            {
                var dst = ins.Op0Register.GetFullRegister();
                int size = ins.Op0Register.GetSize();
                bool hasDst = state.Regs.TryGetValue(dst, out var drv);

                if (ins.Mnemonic is Mnemonic.Inc or Mnemonic.Dec)
                {
                    if (hasDst && size >= 4 && drv.HasDword)
                    {
                        uint r = ins.Mnemonic == Mnemonic.Inc ? unchecked(drv.DwordValue + 1u) : unchecked(drv.DwordValue - 1u);
                        state.Regs[dst] = GuardRegValue.FromDword(r);
                        state.ZeroFlag = r == 0;
                        return true;
                    }
                    InvalidateWrittenRegs();
                    return true;
                }

                if (ins.Mnemonic == Mnemonic.Imul && ins.OpCount == 3 && ins.Op1Kind == OpKind.Register && Amd64.TryGetImmediate(ins, 2, out ulong mulImm))
                {
                    var src = ins.Op1Register.GetFullRegister();
                    if (size >= 4 && state.Regs.TryGetValue(src, out var srv) && srv.HasDword)
                        state.Regs[dst] = GuardRegValue.FromDword(unchecked(srv.DwordValue * (uint)mulImm));
                    else
                        state.Regs.Remove(dst);
                    state.ZeroFlag = null;
                    state.CarryFlag = null;
                    return true;
                }

                bool hasRhs = false;
                uint rhsDword = 0;
                byte rhsByte = 0;
                if (Amd64.TryGetImmediate(ins, 1, out ulong immVal))
                {
                    hasRhs = true;
                    rhsDword = unchecked((uint)immVal);
                    rhsByte = (byte)immVal;
                }
                else if (ins.Op1Kind == OpKind.Register && state.Regs.TryGetValue(ins.Op1Register.GetFullRegister(), out var srv))
                {
                    if (size == 1 && srv.HasByte) { hasRhs = true; rhsByte = srv.ByteValue; }
                    else if (size >= 4 && srv.HasDword) { hasRhs = true; rhsDword = srv.DwordValue; }
                }

                if (hasDst && hasRhs && size == 1 && drv.HasByte && ins.Mnemonic is Mnemonic.Add or Mnemonic.Sub or Mnemonic.And or Mnemonic.Or or Mnemonic.Xor)
                {
                    byte r = ins.Mnemonic switch
                    {
                        Mnemonic.Add => unchecked((byte)(drv.ByteValue + rhsByte)),
                        Mnemonic.Sub => unchecked((byte)(drv.ByteValue - rhsByte)),
                        Mnemonic.And => (byte)(drv.ByteValue & rhsByte),
                        Mnemonic.Or => (byte)(drv.ByteValue | rhsByte),
                        _ => (byte)(drv.ByteValue ^ rhsByte),
                    };
                    state.Regs[dst] = drv.WithLowByte(r);
                    state.ZeroFlag = r == 0;
                    state.CarryFlag = ins.Mnemonic switch
                    {
                        Mnemonic.Add => (int)drv.ByteValue + rhsByte > 0xFF,
                        Mnemonic.Sub => drv.ByteValue < rhsByte,
                        _ => false,
                    };
                    return true;
                }

                if (hasDst && hasRhs && size >= 4)
                {
                    if (ins.Mnemonic == Mnemonic.And && !drv.HasDword && drv.HasByte && (rhsDword & ~0xFFu) == 0)
                    {
                        uint r = drv.ByteValue & rhsDword;
                        state.Regs[dst] = GuardRegValue.FromDword(r);
                        state.ZeroFlag = r == 0;
                        state.CarryFlag = false;
                        return true;
                    }
                    if (drv.HasDword)
                    {
                        uint r = ins.Mnemonic switch
                        {
                            Mnemonic.Add => unchecked(drv.DwordValue + rhsDword),
                            Mnemonic.Sub => unchecked(drv.DwordValue - rhsDword),
                            Mnemonic.And => drv.DwordValue & rhsDword,
                            Mnemonic.Or => drv.DwordValue | rhsDword,
                            Mnemonic.Xor => drv.DwordValue ^ rhsDword,
                            Mnemonic.Shl => drv.DwordValue << (int)(rhsDword & 31),
                            Mnemonic.Shr => drv.DwordValue >> (int)(rhsDword & 31),
                            Mnemonic.Sar => unchecked((uint)((int)drv.DwordValue >> (int)(rhsDword & 31))),
                            Mnemonic.Imul => unchecked(drv.DwordValue * rhsDword),
                            _ => drv.DwordValue,
                        };
                        state.Regs[dst] = GuardRegValue.FromDword(r);
                        state.ZeroFlag = ins.Mnemonic == Mnemonic.Imul ? null : r == 0;
                        state.CarryFlag = ins.Mnemonic switch
                        {
                            Mnemonic.Add => (ulong)drv.DwordValue + rhsDword > 0xFFFFFFFFUL,
                            Mnemonic.Sub => drv.DwordValue < rhsDword,
                            Mnemonic.And or Mnemonic.Or or Mnemonic.Xor => false,
                            _ => null,
                        };
                        return true;
                    }
                }

                InvalidateWrittenRegs();
                return true;
            }

            default:
                InvalidateWrittenRegs();
                return true;
        }
    }

    public static GuardReturnChoice[] Extract(
        BasicBlock[] projected,
        CallSite[] calls,
        InstructionInfoFactory info,
        bool checkReturns)
    {
        if (!checkReturns || calls.Length == 0)
            return [];

        var byStart = projected.ToDictionary(b => b.Start);
        var blockBySite = projected.SelectMany(b => b.Instructions.Select(i => (i.IP, Block: b))).ToDictionary(p => p.IP, p => p.Block);

        bool TryEvalStraightToReturn(BasicBlock startBlock, int startIndex, GuardEvalState state, out int retVal)
        {
            retVal = 0;
            var block = startBlock;
            int idx = startIndex;
            HashSet<ulong> visited = [];
            for (int hops = 0; hops < 8; hops++)
            {
                for (int k = idx; k < block.Instructions.Length; k++)
                {
                    var ins = block.Instructions[k];
                    if (ins.FlowControl == FlowControl.Return)
                    {
                        if (state.Regs.TryGetValue(Register.RAX, out var rv) && rv.HasDword)
                        {
                            retVal = unchecked((int)rv.DwordValue);
                            return true;
                        }
                        return false;
                    }
                    if (ins.FlowControl == FlowControl.UnconditionalBranch)
                    {
                        if (block.Edges.FirstOrDefault(e => e.Kind != "tail call") is not { } edge ||
                            !byStart.TryGetValue(edge.Target, out var target) ||
                            !visited.Add(target.Start))
                            return false;
                        block = target;
                        idx = 0;
                        goto NextHop;
                    }
                    if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall or FlowControl.ConditionalBranch or FlowControl.IndirectBranch or FlowControl.Interrupt or FlowControl.Exception)
                        return false;
                    if (!StepGuardInstruction(ins, info, state))
                        return false;
                }
                if (block.Edges.Length == 1 && block.Edges[0].Kind != "tail call" &&
                    byStart.TryGetValue(block.Edges[0].Target, out var fallthrough) &&
                    visited.Add(fallthrough.Start))
                {
                    block = fallthrough;
                    idx = 0;
                    continue;
                }
                return false;
            NextHop:;
            }
            return false;
        }

        List<GuardReturnChoice> results = [];
        foreach (var call in calls)
        {
            if (call.Candidates is not [var rawCallee])
                continue;
            if (call.Result?.Type != "System.Boolean")
                continue;
            string callee = CallSite.Signature(rawCallee);
            if (!blockBySite.TryGetValue(call.Site, out var callBlock))
                continue;
            int callIndex = Array.FindIndex(callBlock.Instructions, i => i.IP == call.Site);
            if (callIndex < 0)
                continue;

            var stateFalse = new GuardEvalState();
            stateFalse.Regs[Register.RAX] = GuardRegValue.FromByte(0);
            var stateTrue = new GuardEvalState();
            stateTrue.Regs[Register.RAX] = GuardRegValue.FromByte(1);

            var block = callBlock;
            int idx = callIndex + 1;
            HashSet<ulong> visited = [];
            for (int hops = 0; hops < 8; hops++)
            {
                for (int k = idx; k < block.Instructions.Length; k++)
                {
                    var ins = block.Instructions[k];
                    if (ins.FlowControl == FlowControl.Return)
                    {
                        if (stateTrue.Regs.TryGetValue(Register.RAX, out var tv) && tv.HasDword &&
                            stateFalse.Regs.TryGetValue(Register.RAX, out var fv) && fv.HasDword &&
                            tv.DwordValue != fv.DwordValue)
                        {
                            results.Add(new(call.Site, callee, unchecked((int)tv.DwordValue), unchecked((int)fv.DwordValue)));
                        }
                        goto NextCall;
                    }
                    if (ins.FlowControl == FlowControl.ConditionalBranch)
                    {
                        if (ins.Mnemonic is Mnemonic.Je or Mnemonic.Jne &&
                            stateTrue.ZeroFlag is bool tz && stateFalse.ZeroFlag is bool fz && tz != fz &&
                            block.Edges.FirstOrDefault(e => e.Kind == "taken") is { } takenEdge &&
                            block.Edges.FirstOrDefault(e => e.Kind == "otherwise") is { } fallEdge &&
                            byStart.TryGetValue(takenEdge.Target, out var takenBlock) &&
                            byStart.TryGetValue(fallEdge.Target, out var fallBlock))
                        {
                            bool trueTakesBranch = ins.Mnemonic == Mnemonic.Je ? tz : !tz;
                            var trueBlock = trueTakesBranch ? takenBlock : fallBlock;
                            var falseBlock = trueTakesBranch ? fallBlock : takenBlock;
                            if (TryEvalStraightToReturn(trueBlock, 0, stateTrue.Clone(), out int trueVal) &&
                                TryEvalStraightToReturn(falseBlock, 0, stateFalse.Clone(), out int falseVal) &&
                                trueVal != falseVal)
                            {
                                results.Add(new(call.Site, callee, trueVal, falseVal));
                            }
                        }
                        goto NextCall;
                    }
                    if (ins.FlowControl == FlowControl.UnconditionalBranch)
                    {
                        if (block.Edges.FirstOrDefault(e => e.Kind != "tail call") is not { } edge ||
                            !byStart.TryGetValue(edge.Target, out var target) ||
                            !visited.Add(target.Start))
                            goto NextCall;
                        block = target;
                        idx = 0;
                        goto NextStep;
                    }
                    if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall or FlowControl.IndirectBranch or FlowControl.Interrupt or FlowControl.Exception)
                        goto NextCall;
                    if (!StepGuardInstruction(ins, info, stateFalse) || !StepGuardInstruction(ins, info, stateTrue))
                        goto NextCall;
                }
                if (block.Edges.Length == 1 && block.Edges[0].Kind != "tail call" &&
                    byStart.TryGetValue(block.Edges[0].Target, out var nextBlock) &&
                    visited.Add(nextBlock.Start))
                {
                    block = nextBlock;
                    idx = 0;
                    continue;
                }
                break;
            NextStep:;
            }
        NextCall:;
        }

        return [.. results];
    }
}

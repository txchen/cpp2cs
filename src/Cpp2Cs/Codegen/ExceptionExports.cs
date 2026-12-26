using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

sealed class ExceptionExports(IBinaryImage pe, ulong[] entries)
{
    readonly ulong? dedicated = RuntimeExports.Entry(pe, "il2cpp_codegen_raise_null_reference_exception");
    readonly ulong? raise = RuntimeExports.Entry(pe, "il2cpp_raise_exception");
    readonly ulong? create = RuntimeExports.Entry(pe, "il2cpp_exception_from_name_msg");
    readonly ulong? core = RuntimeExports.Entry(pe, "il2cpp_get_corlib");
    readonly ulong? classFromName = RuntimeExports.Entry(pe, "il2cpp_class_from_name");
    readonly ulong? objectNew = RuntimeExports.Entry(pe, "il2cpp_object_new");
    readonly ulong? objectInit = RuntimeExports.Entry(pe, "il2cpp_runtime_object_init");
    readonly Dictionary<(ulong Address, bool Bounds), bool> checkedTargets = [];
    ulong? innerRaise, innerObjectNew;
    bool innerRaiseResolved, innerObjectNewResolved;

    ulong? InnerRaise()
    {
        if (innerRaiseResolved) return innerRaise;
        innerRaiseResolved = true;
        if (raise is ulong export)
            innerRaise = RuntimeExports.InnerRaise(pe, export, entries);
        return innerRaise;
    }

    ulong? InnerObjectNew()
    {
        if (innerObjectNewResolved) return innerObjectNew;
        innerObjectNewResolved = true;
        if (objectNew is ulong export)
            innerObjectNew = RuntimeExports.InnerObjectNew(pe, export, entries);
        return innerObjectNew;
    }

    bool IsEmptyStringViewInit(ulong entry)
    {
        var ops = Read(entry);
        return ops is [var zero, var lo, var hi, var retVal, { Code: Code.Retnq }] &&
            Zero(zero, Register.EAX) && lo.SegmentPrefix == Register.None && hi.SegmentPrefix == Register.None &&
            lo is { Mnemonic: Mnemonic.Mov, Op0Kind: OpKind.Memory, MemoryBase: Register.RCX, MemoryIndex: Register.None, MemoryDisplacement64: 0, Op1Register: Register.RAX } &&
            hi is { Mnemonic: Mnemonic.Mov, Op0Kind: OpKind.Memory, MemoryBase: Register.RCX, MemoryIndex: Register.None, MemoryDisplacement64: 8, Op1Register: Register.RAX } &&
            retVal is { Mnemonic: Mnemonic.Mov, Op0Register: Register.RAX, Op1Register: Register.RCX };
    }

    Instruction[] Read(ulong entry) => RuntimeExports.Instructions(pe, entry, entries);

    static bool Frame(Instruction i) => i is { Code: Code.Sub_rm64_imm8, Op0Register: Register.RSP, Immediate8: 40 };
    bool Call(Instruction i, ulong? target) => i.Code == Code.Call_rel32_64 && target is ulong export && (RuntimeExports.ForwardsTo(pe, i.NearBranchTarget, export, entries) || RuntimeExports.ForwardsTo(pe, export, i.NearBranchTarget, entries));
    static bool Result(Instruction i) => i is { Mnemonic: Mnemonic.Mov, Op0Register: Register.RCX, Op1Register: Register.RAX };
    static bool Zero(Instruction i, Register r) => i.Mnemonic == Mnemonic.Xor && i.Op0Register == r && i.Op1Register == r;
    static bool Trap(Instruction i) => i.Mnemonic is Mnemonic.Int3 or Mnemonic.Ud2;

    bool Literal(Instruction op, Register register, ReadOnlySpan<byte> text)
    {
        if (op.Code != Code.Lea_r64_m || op.Op0Register != register || !op.IsIPRelativeMemoryOperand || op.SegmentPrefix != Register.None) return false;
        try { return pe.Read(op.IPRelativeMemoryAddress, text.Length, SectionCharacteristics.MemRead, true).SequenceEqual(text); }
        catch (InvalidDataException) { return false; }
    }

    bool Creates(ReadOnlySpan<Instruction> ops, bool bounds)
    {
        if (ops.Length != 6 || !Call(ops[0], core) || !Call(ops[^1], create)) return false;
        int inputs = 0;
        foreach (var op in ops[1..^1])
        {
            if (Result(op)) inputs |= 1;
            else if (Literal(op, Register.RDX, "System\0"u8)) inputs |= 2;
            else if (Literal(op, Register.R8, bounds ? "IndexOutOfRangeException\0"u8 : "NullReferenceException\0"u8)) inputs |= 4;
            else if (Zero(op, Register.R9D)) inputs |= 8;
            else return false;
        }
        return inputs == 15;
    }

    bool Factory(ulong entry, bool bounds, bool allowStringView = false)
    {
        var ops = RuntimeExports.Instructions(pe, entry, entries, limit: 24);
        if (ops is [var frame, .., { Code: Code.Add_rm64_imm8, Op0Register: Register.RSP, Immediate8: 40 }, { Code: Code.Retnq }] &&
            Frame(frame) && Creates(ops.AsSpan(1, ops.Length - 3), bounds))
            return true;
        return allowStringView && (StringViewFactory(ops, bounds) || SharedViewFactory(ops, bounds));
    }

    bool SharedViewFactory(Instruction[] ops, bool bounds)
    {
        if (Abi.For(pe.Format) is not Win64 || core is not ulong corlib ||
            ops is not [{ Mnemonic: Mnemonic.Mov, Op0Register: Register.R9, Op1Register: Register.RCX }, var name, var image, var space,
                { Code: Code.Jmp_rel32_64 } tail] || Array.BinarySearch(entries, tail.NearBranchTarget) >= 0 ||
            !Literal(name, Register.R8, bounds ? "IndexOutOfRangeException\0"u8 : "NullReferenceException\0"u8) ||
            !Literal(space, Register.RDX, "System\0"u8) || !CoreLoad(image, Register.RCX) ||
            Read(RuntimeExports.ResolveThunk(pe, corlib, entries)) is not [var load, { Code: Code.Retnq }] ||
            !CoreLoad(load, Register.RAX) || image.IPRelativeMemoryAddress != load.IPRelativeMemoryAddress ||
            RuntimeExports.Entry(pe, "il2cpp_get_exception_argument_null") is not ulong export) return false;

        // The export has a cleanup handler. Use only its first call as the factory identity.
        ulong entry = RuntimeExports.ResolveThunk(pe, export, entries);
        int index = Array.BinarySearch(entries, entry);
        if (index >= 0) return false;
        try
        {
            ulong end = pe.Region(entry).End;
            if (~index < entries.Length) end = Math.Min(end, entries[~index]);
            if (end <= entry) return false;
            pe.Read(tail.NearBranchTarget, 1, SectionCharacteristics.MemExecute);
            var code = pe.Read(entry, (int)Math.Min(end - entry, 96), SectionCharacteristics.MemExecute);
            var prefix = Decoder.Create(64, code.ToArray(), entry).Take(21).ToArray();
            return prefix is [
                { Mnemonic: Mnemonic.Mov, Op0Register: Register.R11, Op1Register: Register.RSP }, var saveBase, var saveSource,
                { Code: Code.Push_r64, Op0Register: Register.RDI }, { Code: Code.Sub_rm64_imm8, Op0Register: Register.RSP, Immediate8: 80 },
                { Mnemonic: Mnemonic.Mov, Op0Register: Register.RBX, Op1Register: Register.RCX },
                { Mnemonic: Mnemonic.Xorps, Op0Register: Register.XMM0, Op1Register: Register.XMM0 }, var clear, var zero,
                var size, var capacity, var terminator, var buffer, var pointer, var length, var view, var type, var ns, var owner,
                { Code: Code.Call_rel32_64 } call, { Mnemonic: Mnemonic.Mov, Op0Register: Register.RDI, Op1Register: Register.RAX }] &&
                prefix.All(i => i.SegmentPrefix == Register.None && !i.HasLockPrefix) &&
                Save(saveBase, 8, Register.RBX) && Save(saveSource, 16, Register.RSI) &&
                clear is { Mnemonic: Mnemonic.Movups, MemoryBase: Register.RSP, MemoryIndex: Register.None, MemoryDisplacement64: 48, Op1Register: Register.XMM0 } &&
                Zero(zero, Register.ESI) && Save(size, -24, Register.RSI) &&
                capacity.Code == Code.Mov_rm64_imm32 && Local(capacity, -16) && capacity.Immediate32 == 7 &&
                terminator is { Code: Code.Mov_rm16_r16, MemoryBase: Register.RSP, MemoryIndex: Register.None, MemoryDisplacement64: 48, Op1Register: Register.SI } &&
                buffer is { Code: Code.Lea_r64_m, Op0Register: Register.RAX } && Local(buffer, -40) &&
                Save(pointer, -56, Register.RAX) && Save(length, -48, Register.RSI) &&
                view is { Code: Code.Lea_r64_m, Op0Register: Register.R9 } && Local(view, -56) &&
                Literal(type, Register.R8, "ArgumentNullException\0"u8) && Literal(ns, Register.RDX, "System\0"u8) &&
                CoreLoad(owner, Register.RCX) && owner.IPRelativeMemoryAddress == load.IPRelativeMemoryAddress && call.NearBranchTarget == tail.NearBranchTarget;
        }
        catch (InvalidDataException) { return false; }

        static bool CoreLoad(Instruction op, Register dest) => op.Code == Code.Mov_r64_rm64 && op.Op0Register == dest &&
            op.MemoryBase == Register.RIP && op.SegmentPrefix == Register.None;
        static bool Local(Instruction op, long offset) => op.MemoryBase == Register.R11 && op.MemoryIndex == Register.None && (long)op.MemoryDisplacement64 == offset;
        static bool Save(Instruction op, long offset, Register source) => op.Code == Code.Mov_rm64_r64 && Local(op, offset) && op.Op1Register == source;
    }

    bool StringViewFactory(Instruction[] ops, bool bounds)
    {
        if (classFromName == null || objectNew == null || objectInit == null || ops.Length < 12) return false;
        // Prove: save rdi = rcx; corlib -> class_from_name("System", type) -> object_new -> rbx = rax -> object_init(rax) -> cmp [rdi+8], 0; jbe/je ret_target; ret_target: mov rax, rbx; ...; ret.
        int i = 0;
        bool savedRdi = false;
        ulong frameSize = 0;
        while (i < ops.Length && ops[i].FlowControl == FlowControl.Next)
        {
            var op = ops[i];
            if (op is { Mnemonic: Mnemonic.Mov, Op0Register: Register.RDI, Op1Register: Register.RCX }) savedRdi = true;
            else if (op is { Mnemonic: Mnemonic.Push, Op0Kind: OpKind.Register } && op.Op0Register.IsGPR64()) frameSize += 8;
            else if (op is { Mnemonic: Mnemonic.Sub, Op0Register: Register.RSP, Op1Kind: OpKind.Immediate8 or OpKind.Immediate8to64 or OpKind.Immediate32to64 })
            {
                ulong imm = op.GetImmediate(1);
                if (imm > 0x1000 || (imm & 7) != 0) return false;
                frameSize += imm;
            }
            else if (op is { Mnemonic: Mnemonic.Mov, Op0Kind: OpKind.Memory, MemoryBase: Register.RSP, MemoryIndex: Register.None, Op1Kind: OpKind.Register })
            {
                ulong disp = op.MemoryDisplacement64;
                bool inLocalFrame = frameSize >= 8 && disp <= frameSize - 8;
                bool inHomeSpace = disp >= frameSize + 8 && disp <= frameSize + 0x20;
                if (!inLocalFrame && !inHomeSpace) return false;
            }
            else if (op is not { Mnemonic: Mnemonic.Lea, Op0Register: Register.RBP, MemoryBase: Register.RSP, MemoryIndex: Register.None })
                return false;
            i++;
        }
        if (!savedRdi || i >= ops.Length || !Call(ops[i++], core)) return false;
        int args = 0;
        while (i < ops.Length && ops[i].FlowControl == FlowControl.Next)
        {
            var op = ops[i++];
            if (Result(op)) args |= 1;
            else if (Literal(op, Register.RDX, "System\0"u8)) args |= 2;
            else if (Literal(op, Register.R8, bounds ? "IndexOutOfRangeException\0"u8 : "NullReferenceException\0"u8)) args |= 4;
            else return false;
        }
        if (args != 7 || i >= ops.Length || !Call(ops[i++], classFromName)) return false;
        if (i >= ops.Length || !Result(ops[i++])) return false;
        if (i >= ops.Length || !(Call(ops[i], objectNew) || Call(ops[i], InnerObjectNew()))) return false;
        i++;
        int saved = 0;
        while (i < ops.Length && ops[i].FlowControl == FlowControl.Next)
        {
            var op = ops[i++];
            if (Result(op)) saved |= 1;
            else if (op is { Mnemonic: Mnemonic.Mov, Op0Register: Register.RBX, Op1Register: Register.RAX }) saved |= 2;
            else return false;
        }
        if (saved != 3 || i >= ops.Length || !Call(ops[i++], objectInit)) return false;
        if (i + 1 >= ops.Length || ops[i] is not { Mnemonic: Mnemonic.Cmp, Op0Kind: OpKind.Memory, MemoryBase: Register.RDI, MemoryIndex: Register.None, MemoryDisplacement64: 8 } cmp ||
            cmp.Op1Kind is not (OpKind.Immediate8 or OpKind.Immediate8to64 or OpKind.Immediate32to64) || cmp.GetImmediate(1) != 0) return false;
        var branch = ops[i + 1];
        if (branch.Mnemonic is not (Mnemonic.Jbe or Mnemonic.Je)) return false;
        var tail = RuntimeExports.Instructions(pe, branch.NearBranchTarget, entries, limit: 8);
        return tail.Length >= 2 &&
            tail[0] is { Mnemonic: Mnemonic.Mov, Op0Register: Register.RAX, Op1Register: Register.RBX } &&
            tail[^1].Code == Code.Retnq &&
            tail[1..^1].All(op => op.FlowControl == FlowControl.Next &&
                (op is { Mnemonic: Mnemonic.Add, Op0Register: Register.RSP } ||
                 op is { Mnemonic: Mnemonic.Pop } && op.Op0Register.GetFullRegister() != Register.RAX ||
                 op is { Mnemonic: Mnemonic.Mov, Op0Kind: OpKind.Register, Op1Kind: OpKind.Memory, MemoryBase: Register.RSP } && op.Op0Register.GetFullRegister() != Register.RAX));
    }

    public bool NullThrow(ulong entry) => Throw(entry, false);
    public bool BoundsThrow(ulong entry) => Throw(entry, true);

    bool Throw(ulong entry, bool bounds)
    {
        if (checkedTargets.TryGetValue((entry, bounds), out bool known)) return known;
        bool Check(ulong address, int remaining, bool emptyView)
        {
            if (!bounds && RuntimeExports.ForwardsTo(pe, address, dedicated, entries)) return true;
            if (raise == null || core == null || create == null) return false;
            var ops = Read(address);
            if (remaining > 0 && ops is [var start, { Code: Code.Call_rel32_64 } next, var stop] && Frame(start) && Trap(stop)) return Check(next.NearBranchTarget, remaining - 1, emptyView);
            if (remaining > 0 && ops is [{ Code: Code.Sub_rm64_imm8, Op0Register: Register.RSP, Immediate8: 56 }, { Code: Code.Lea_r64_m, Op0Register: Register.RCX, MemoryBase: Register.RSP, MemoryIndex: Register.None, MemoryDisplacement64: 32, SegmentPrefix: Register.None }, { Code: Code.Call_rel32_64 } initView, var pass, { Code: Code.Call_rel32_64 } forward, var end] && IsEmptyStringViewInit(initView.NearBranchTarget) && Result(pass) && Trap(end))
                return Check(forward.NearBranchTarget, remaining - 1, true);
            if (ops is not [var frame, .., var exception, var zero, var call, var trap] || !Frame(frame) ||
                !Result(exception) || !Zero(zero, Register.EDX) || !(Call(call, raise) || Call(call, InnerRaise())) || !Trap(trap)) return false;
            var setup = ops.AsSpan(1, ops.Length - 5);
            return Creates(setup, bounds)
                || setup is [var arg, { Code: Code.Call_rel32_64 } factory] && Zero(arg, Register.ECX) && Factory(factory.NearBranchTarget, bounds)
                || setup is [{ Code: Code.Call_rel32_64 } zeroArgFactory] && Factory(zeroArgFactory.NearBranchTarget, bounds)
                || emptyView && setup is [{ Code: Code.Call_rel32_64 } viewFactory] && Factory(viewFactory.NearBranchTarget, bounds, allowStringView: true);
        }
        return checkedTargets[(entry, bounds)] = Check(entry, 3, false);
    }
}

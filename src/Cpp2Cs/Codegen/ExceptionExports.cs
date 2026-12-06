using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

sealed class ExceptionExports(IBinaryImage pe, ulong[] entries)
{
    readonly ulong? dedicated = RuntimeExports.Entry(pe, "il2cpp_codegen_raise_null_reference_exception");
    readonly ulong? raise = RuntimeExports.Entry(pe, "il2cpp_raise_exception");
    readonly ulong? create = RuntimeExports.Entry(pe, "il2cpp_exception_from_name_msg");
    readonly ulong? core = RuntimeExports.Entry(pe, "il2cpp_get_corlib");
    readonly Dictionary<(ulong Address, bool Bounds), bool> checkedTargets = [];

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

    bool Factory(ulong entry, bool bounds)
    {
        var ops = Read(entry);
        return ops is [var frame, .., { Code: Code.Add_rm64_imm8, Op0Register: Register.RSP, Immediate8: 40 }, { Code: Code.Retnq }] &&
            Frame(frame) && Creates(ops.AsSpan(1, ops.Length - 3), bounds);
    }

    public bool NullThrow(ulong entry) => Throw(entry, false);
    public bool BoundsThrow(ulong entry) => Throw(entry, true);

    bool Throw(ulong entry, bool bounds)
    {
        if (checkedTargets.TryGetValue((entry, bounds), out bool known)) return known;
        bool Check(ulong address, int remaining)
        {
            if (!bounds && RuntimeExports.ForwardsTo(pe, address, dedicated, entries)) return true;
            if (raise == null || core == null || create == null) return false;
            var ops = Read(address);
            if (remaining > 0 && ops is [var start, { Code: Code.Call_rel32_64 } next, var stop] && Frame(start) && Trap(stop)) return Check(next.NearBranchTarget, remaining - 1);
            if (ops is not [var frame, .., var exception, var zero, var call, var trap] || !Frame(frame) ||
                !Result(exception) || !Zero(zero, Register.EDX) || !Call(call, raise) || !Trap(trap)) return false;
            var setup = ops.AsSpan(1, ops.Length - 5);
            return Creates(setup, bounds) || setup is [var arg, { Code: Code.Call_rel32_64 } factory] && Zero(arg, Register.ECX) && Factory(factory.NearBranchTarget, bounds);
        }
        return checkedTargets[(entry, bounds)] = Check(entry, 2);
    }
}

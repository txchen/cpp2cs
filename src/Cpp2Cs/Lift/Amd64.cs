using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

interface INativeDisassembler
{
    Instruction Decode(ReadOnlySpan<byte> code, ulong address);
}

sealed class Amd64 : INativeDisassembler
{
    public static ulong? FieldOffset(Instruction op)
    {
        if (!op.Op0Register.IsGPR64()) return null;
        if (op.Code is Code.Add_rm64_imm8 or Code.Add_rm64_imm32) return op.GetImmediate(1);
        if (op.Code is Code.Sub_rm64_imm8 or Code.Sub_rm64_imm32 && unchecked(0UL - op.GetImmediate(1)) is > 0 and < 4096 and var distance)
            return distance;
        return null;
    }

    public static bool TryGetImmediate(Instruction ins, int operand, out ulong value)
    {
        value = 0;
        var kind = ins.GetOpKind(operand);
        if (kind is not (OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate64
            or OpKind.Immediate8to16 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64))
            return false;
        value = ins.GetImmediate(operand);
        return true;
    }

    public Instruction Decode(ReadOnlySpan<byte> code, ulong address) =>
        Iced.Intel.Decoder.Create(64, code.ToArray(), address).Decode();
}

interface IAbiLowering
{
    ArgumentLocation Argument(int position, bool floatingPoint);
    ArgumentLocation Parameter(int position, int intIndex, int floatIndex, bool floatingPoint, int stackSlot);
    Register HiddenBufferRegister { get; }
    Register[] VolatileRegisters { get; }
    bool UsesHiddenBuffer(int valueSize);
    bool PacksVector3InXmm { get; }
    double ReturnValue(IBinaryImage image, Instruction[] instructions);
}

readonly record struct ArgumentLocation(Register Register, int StackOffset);

enum ParamClass
{
    Integer,
    Float,
    PackedVector3,
    TwoIntegers,
    IntThenFloat,
    FloatThenInt,
    Memory
}

readonly record struct ClassifiedSlot(ArgumentLocation Location, Register SecondRegister = Register.None, int StackBytes = 8);

sealed class AbiCursor(IAbiLowering abi)
{
    int pos;
    int intIndex;
    int floatIndex;
    int stackOffset;

    public ClassifiedSlot Next(ParamClass kind, int stackBytes = 8)
    {
        if (abi is Win64)
            return new(abi.Argument(pos++, kind == ParamClass.Float));

        if (kind == ParamClass.Memory)
        {
            pos++;
            int aligned = checked((Math.Max(8, stackBytes) + 7) & ~7);
            int off = stackOffset;
            stackOffset = checked(stackOffset + aligned);
            return new(new(Register.None, off), Register.None, aligned);
        }

        if (kind == ParamClass.PackedVector3)
        {
            pos++;
            if (floatIndex + 1 < 8)
            {
                var r0 = abi.Argument(floatIndex, true).Register;
                var r1 = abi.Argument(floatIndex + 1, true).Register;
                floatIndex += 2;
                return new(new(r0, 0), r1);
            }
            int off = stackOffset;
            stackOffset = checked(stackOffset + 16);
            return new(new(Register.None, off), Register.None, 16);
        }

        if (kind == ParamClass.TwoIntegers)
        {
            pos++;
            if (intIndex + 1 < 6)
            {
                var r0 = abi.Argument(intIndex, false).Register;
                var r1 = abi.Argument(intIndex + 1, false).Register;
                intIndex += 2;
                return new(new(r0, 0), r1);
            }
            int off = stackOffset;
            stackOffset = checked(stackOffset + 16);
            return new(new(Register.None, off), Register.None, 16);
        }

        if (kind is ParamClass.IntThenFloat or ParamClass.FloatThenInt)
        {
            pos++;
            if (intIndex < 6 && floatIndex < 8)
            {
                var ri = abi.Argument(intIndex++, false).Register;
                var rf = abi.Argument(floatIndex++, true).Register;
                return kind == ParamClass.IntThenFloat ? new(new(ri, 0), rf) : new(new(rf, 0), ri);
            }
            int off = stackOffset;
            stackOffset = checked(stackOffset + 16);
            return new(new(Register.None, off), Register.None, 16);
        }

        if (kind == ParamClass.Float)
        {
            pos++;
            if (floatIndex < 8) return new(abi.Argument(floatIndex++, true));
            int off = stackOffset;
            stackOffset = checked(stackOffset + 8);
            return new(new(Register.None, off));
        }

        pos++;
        if (intIndex < 6) return new(abi.Argument(intIndex++, false));
        int intOff = stackOffset;
        stackOffset = checked(stackOffset + 8);
        return new(new(Register.None, intOff));
    }
}

static class Abi
{
    public static IAbiLowering For(BinaryFormat format) => format == BinaryFormat.Elf64SysV ? new SysV() : new Win64();
}

sealed class Win64 : IAbiLowering
{
    static readonly Register[] Integer = [Register.RCX, Register.RDX, Register.R8, Register.R9];
    static readonly Register[] Scalar = [Register.XMM0, Register.XMM1, Register.XMM2, Register.XMM3];
    static readonly Register[] Volatile =
    [
        Register.RAX, Register.RCX, Register.RDX, Register.R8, Register.R9, Register.R10, Register.R11,
        Register.XMM0, Register.XMM1, Register.XMM2, Register.XMM3, Register.XMM4, Register.XMM5
    ];

    public Register HiddenBufferRegister => Register.RCX;
    public Register[] VolatileRegisters => Volatile;
    public bool PacksVector3InXmm => false;
    public bool UsesHiddenBuffer(int valueSize) => HiddenBuffer(valueSize);

    public ArgumentLocation Argument(int position, bool floatingPoint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        return position < 4 ? new((floatingPoint ? Scalar : Integer)[position], 0)
            : new(Register.None, checked(32 + 8 * (position - 4)));
    }

    public ArgumentLocation Parameter(int position, int intIndex, int floatIndex, bool floatingPoint, int stackSlot) =>
        Argument(position, floatingPoint);

    public static bool HiddenBuffer(int valueSize) => valueSize is not (1 or 2 or 4 or 8);

    public double ReturnValue(IBinaryImage image, Instruction[] instructions)
    {
        var load = instructions[0];
        if (
            load.Code != Code.Movsd_xmm_xmmm64
            || load.Op0Register != Register.XMM0
            || load.Op1Kind != OpKind.Memory
            || load.MemoryBase != Register.RIP
            || load.SegmentPrefix != Register.None
            || instructions[1].Code != Code.Retnq
        )
            throw new InvalidDataException("Unsupported native double return.");
        return BinaryPrimitives.ReadDoubleLittleEndian(
            image.Read(load.IPRelativeMemoryAddress, 8, SectionCharacteristics.MemRead, true)
        );
    }
}

sealed class SysV : IAbiLowering
{
    static readonly Register[] Integer = [Register.RDI, Register.RSI, Register.RDX, Register.RCX, Register.R8, Register.R9];
    static readonly Register[] Scalar = [Register.XMM0, Register.XMM1, Register.XMM2, Register.XMM3, Register.XMM4, Register.XMM5, Register.XMM6, Register.XMM7];
    static readonly Register[] Volatile =
    [
        Register.RAX, Register.RCX, Register.RDX, Register.RSI, Register.RDI, Register.R8, Register.R9, Register.R10, Register.R11,
        Register.XMM0, Register.XMM1, Register.XMM2, Register.XMM3, Register.XMM4, Register.XMM5, Register.XMM6, Register.XMM7,
        Register.XMM8, Register.XMM9, Register.XMM10, Register.XMM11, Register.XMM12, Register.XMM13, Register.XMM14, Register.XMM15
    ];

    public Register HiddenBufferRegister => Register.RDI;
    public Register[] VolatileRegisters => Volatile;
    public bool PacksVector3InXmm => true;
    public bool UsesHiddenBuffer(int valueSize) => valueSize > 16;

    public ArgumentLocation Argument(int position, bool floatingPoint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        var bank = floatingPoint ? Scalar : Integer;
        return position < bank.Length ? new(bank[position], 0)
            : new(Register.None, checked(8 * (position - bank.Length)));
    }

    public ArgumentLocation Parameter(int position, int intIndex, int floatIndex, bool floatingPoint, int stackSlot)
    {
        if (floatingPoint)
            return floatIndex < Scalar.Length ? new(Scalar[floatIndex], 0) : new(Register.None, checked(8 * stackSlot));
        return intIndex < Integer.Length ? new(Integer[intIndex], 0) : new(Register.None, checked(8 * stackSlot));
    }

    public (Register LowXY, Register HighZ)? Vector3Location(int floatIndex) =>
        floatIndex + 1 < Scalar.Length ? (Scalar[floatIndex], Scalar[floatIndex + 1]) : null;

    public double ReturnValue(IBinaryImage image, Instruction[] instructions) =>
        new Win64().ReturnValue(image, instructions);
}

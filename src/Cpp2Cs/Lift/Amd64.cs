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
    public Instruction Decode(ReadOnlySpan<byte> code, ulong address) =>
        Iced.Intel.Decoder.Create(64, code.ToArray(), address).Decode();
}

interface IAbiLowering
{
    ArgumentLocation Argument(int position, bool floatingPoint);
    double ReturnValue(IBinaryImage image, Instruction[] instructions);
}

readonly record struct ArgumentLocation(Register Register, int StackOffset);

sealed class Win64 : IAbiLowering
{
    static readonly Register[] Integer = [Register.RCX, Register.RDX, Register.R8, Register.R9];
    static readonly Register[] Scalar = [Register.XMM0, Register.XMM1, Register.XMM2, Register.XMM3];

    public ArgumentLocation Argument(int position, bool floatingPoint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        return position < 4 ? new((floatingPoint ? Scalar : Integer)[position], 0)
            : new(Register.None, checked(32 + 8 * (position - 4)));
    }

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

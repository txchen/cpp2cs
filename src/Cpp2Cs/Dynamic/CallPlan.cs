namespace Cpp2Cs;

readonly record struct GuestLocation(int Register, ulong Address = 0, bool Widen = false)
{
    public void Write(Sandbox guest, ReadOnlySpan<byte> bytes)
    {
        if (Register == 0) guest.WriteMemory(Address, bytes);
        else if (Widen)
        {
            int value = bytes.Length == 1 ? (sbyte)bytes[0] : BitConverter.ToInt16(bytes);
            guest.WriteRegister(Register, BitConverter.GetBytes(value));
        }
        else guest.WriteRegister(Register, bytes);
    }
}

sealed class CallPlan(int size)
{
    internal readonly List<(GuestLocation Target, ulong Value)> Constants = [];
    internal readonly List<(GuestLocation Target, int Index, int Offset, int Length)> Inputs = [];
    internal readonly List<(GuestLocation Source, int Offset, int Length)> Outputs = [];
    ulong top = Sandbox.StackTop;

    internal GuestLocation Reserve(int length)
    {
        top = (top - (uint)length) & ~15UL;
        if (top < Sandbox.StackTop - 65536) throw new InvalidDataException("unknown_layout");
        return new(0, top);
    }

    internal void Prepare(Sandbox guest, byte[][] inputs)
    {
        foreach (var (target, value) in Constants) target.Write(guest, BitConverter.GetBytes(value));
        foreach (var (target, index, offset, length) in Inputs)
            target.Write(guest, inputs[index].AsSpan(offset, length));
    }

    internal byte[] Result(Sandbox guest)
    {
        byte[] result = new byte[size];
        foreach (var (source, offset, length) in Outputs)
        {
            var bytes = result.AsSpan(offset, length);
            if (source.Register == 0) guest.ReadMemory(source.Address, bytes);
            else guest.ReadRegister(source.Register, bytes);
        }
        return result;
    }
}

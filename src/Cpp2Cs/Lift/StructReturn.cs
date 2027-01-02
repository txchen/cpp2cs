using Iced.Intel;

namespace Cpp2Cs;

static class StructReturn
{
    internal static bool ReachesReceiver(CallFrame before, ReadOnlySpan<Instruction> path, int size, FrameValue receiver)
    {
        if (size is <= 0 or > 256 || path.Length is 0 or > 32 || path[0].FlowControl != FlowControl.Call ||
            before.Value(Register.RCX) is not { Kind: "buffer" } result ||
            !CallFrame.TryParseStackAddress(result.Text, out long source) ||
            !CallFrame.TryParseStackAddress(receiver.Text, out long destination)) return false;

        var frame = before.Copy();
        frame.Step(path[0], _ => null, null);
        frame.Assign(Register.RAX, result);
        Dictionary<Register, (long Offset, int Width)> loads = [];
        Span<bool> copied = stackalloc bool[size];
        copied.Fill(source == destination);
        var info = new InstructionInfoFactory();
        foreach (var op in path[1..])
        {
            if (op.FlowControl != FlowControl.Next || op.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movups or Mnemonic.Movaps or
                Mnemonic.Movdqu or Mnemonic.Movdqa or Mnemonic.Movsd or Mnemonic.Movss or Mnemonic.Lea or Mnemonic.Xor or Mnemonic.Nop)) return false;
            if (op.Mnemonic == Mnemonic.Lea && !op.Op0Register.IsGPR64() ||
                op.Mnemonic == Mnemonic.Mov && op.Op1Kind == OpKind.Register && !op.Op1Register.IsGPR64() &&
                frame.Value(op.Op1Register)?.Kind == "buffer") return false;
            foreach (var r in info.GetInfo(op).GetUsedRegisters())
            {
                if (r.Access is OpAccess.Read or OpAccess.CondRead) continue;
                if (r.Register.GetFullRegister() == Register.RSP) return false;
                loads.Remove(r.Register.GetFullRegister());
            }
            int width = op.MemorySize.GetSize();
            if (op.Op0Kind == OpKind.Memory)
            {
                if (op.Mnemonic is Mnemonic.Xor or Mnemonic.Nop || !frame.TryGetStackAddress(op, out long at) || width <= 0 ||
                    at < source + size && source < at + width) return false;
                if (at < destination + size && destination < at + width)
                {
                    long offset = at - destination;
                    if (offset < 0 || offset + width > size || op.Op1Kind != OpKind.Register ||
                        !loads.TryGetValue(op.Op1Register.GetFullRegister(), out var load) || load != (offset, width)) return false;
                    copied.Slice((int)offset, width).Fill(true);
                }
            }
            else if (op.Op1Kind == OpKind.Memory && width is 4 or 8 or 16 && op.Mnemonic is not (Mnemonic.Lea or Mnemonic.Xor) &&
                frame.TryGetStackAddress(op, out long from) && from >= source && from + width <= source + size)
                loads[op.Op0Register.GetFullRegister()] = (from - source, width);
            frame.Step(op, _ => null, null);
        }
        return !copied.Contains(false) && frame.Value(Register.RCX) == receiver;
    }
}

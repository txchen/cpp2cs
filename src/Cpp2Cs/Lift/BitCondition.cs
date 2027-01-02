using Iced.Intel;

namespace Cpp2Cs;

record BitCondition(string? Parameter, ulong? FieldRead, uint Mask, bool Inverted = false)
{
    internal static BitCondition? Native(Instruction op, FrameValue? source)
    {
        if (op.Mnemonic is not (Mnemonic.Test or Mnemonic.And) ||
            op.Op1Kind is not (OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate8to32) ||
            op.Op0Register is Register.AH or Register.BH or Register.CH or Register.DH) return null;
        int width = op.Op0Kind == OpKind.Memory ? op.MemorySize.GetSize() : op.Op0Register.GetSize();
        if (width is not (1 or 2 or 4)) return null;
        uint mask = (uint)op.GetImmediate(1) & (uint.MaxValue >> (32 - 8 * width));
        if (mask == 0) return null;
        if (op.Op0Kind == OpKind.Memory) return op.Mnemonic == Mnemonic.Test ? new(null, op.IP, mask) : null;
        return Source(source, mask);
    }

    static BitCondition? Source(FrameValue? value, uint mask) => value switch
    {
        { Kind: "parameter", Text: var arg } when arg.StartsWith("arg", StringComparison.Ordinal) => new(arg, null, mask),
        { Kind: "receiver", FieldRead: null, Origin: var origin } when origin.StartsWith("arg", StringComparison.Ordinal) => new(origin, null, mask),
        { Kind: "scalar field" } => new(null, value.Bits, mask),
        { Kind: "receiver", FieldRead: ulong read } => new(null, read, mask),
        _ => null
    };

    internal static BitCondition? Managed(string op, FrameValue? left, FrameValue? right)
    {
        if (op is not ("and" or "ceq" or "cgt.un")) return null;
        if (op != "cgt.un" && left?.Kind == "integer") (left, right) = (right, left);
        if (right is not { Kind: "integer" }) return null;
        if (op == "and") return (uint)right.Bits != 0 ? Source(left, (uint)right.Bits) : null;
        if (right.Bits != 0 || left?.Condition is not { } test) return null;
        return op == "ceq" ? test with { Inverted = !test.Inverted } : test;
    }

    internal static BitCondition? Branch(string op, List<FrameValue?> stack) => op switch
    {
        "brtrue" or "brfalse" => stack.LastOrDefault()?.Condition,
        "beq" or "bne.un" when stack.Count >= 2 && stack[^1] is { Kind: "integer", Bits: 0 } => stack[^2]?.Condition,
        "beq" or "bne.un" when stack.Count >= 2 && stack[^2] is { Kind: "integer", Bits: 0 } => stack[^1]?.Condition,
        _ => null
    };
}

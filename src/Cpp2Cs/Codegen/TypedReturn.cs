using System.Globalization;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class TypedReturn
{
    public static Instruction[]? Sequence(MethodContract contract)
    {
        if (!contract.CompleteExtent || contract.OpaqueHandler) return null;
        Dictionary<ulong, BasicBlock> blocks = contract.Blocks.ToDictionary(b => b.Start);
        List<Instruction> ops = [];
        ulong ip = contract.Entry;
        while (blocks.Remove(ip, out var block))
        {
            ops.AddRange(block.Instructions);
            if (block.Instructions is [.., { Code: Code.Retnq }]) return blocks.Count == 0 ? ops.ToArray() : null;
            if (block.Edges is not [var edge] || edge.Kind == "tail call") return null;
            if (block.Instructions is [.., { FlowControl: FlowControl.UnconditionalBranch }]) ops.RemoveAt(ops.Count - 1);
            ip = edge.Target;
        }
        return null;
    }

    public static string? Expression(Instruction[] ops, ITypeSymbol result, RuntimeTypes types)
    {
        if (ops is not [var load, { Code: Code.Retnq }]) return null;
        if (result.SpecialType == SpecialType.System_String && load.Code == Code.Mov_r64_rm64 && load.Op0Register == Register.RAX && load.MemoryBase == Register.RIP && load.SegmentPrefix == Register.None && types.Slot(load.IPRelativeMemoryAddress) is { Kind: 5 } literal) return SymbolDisplay.FormatLiteral(literal.Value, true);
        if (result.IsReferenceType && load.Mnemonic == Mnemonic.Xor && load.Op0Register is Register.EAX or Register.RAX && load.Op0Register == load.Op1Register) return "null";
        var underlying = (result as INamedTypeSymbol)?.EnumUnderlyingType;
        SpecialType type = (underlying ?? result).SpecialType;
        bool wide = type is SpecialType.System_Int64 or SpecialType.System_UInt64;
        if (load.Op0Register != Register.EAX && (load.Op0Register != Register.RAX || !wide)) return null;
        ulong bits;
        if (load.Code == Code.Mov_r32_imm32) bits = load.Immediate32;
        else if (load.Code == Code.Mov_r64_imm64) bits = load.Immediate64;
        else if (load.Code == Code.Mov_rm64_imm32 && load.Op0Kind == OpKind.Register) bits = unchecked((ulong)load.Immediate32to64);
        else if (load.Mnemonic == Mnemonic.Xor && load.Op0Register == load.Op1Register) bits = 0;
        else return null;
        object? value = type switch
        {
            SpecialType.System_Byte => (byte)bits,
            SpecialType.System_SByte => (sbyte)bits,
            SpecialType.System_Char => (char)bits,
            SpecialType.System_Int16 => (short)bits,
            SpecialType.System_UInt16 => (ushort)bits,
            SpecialType.System_Int32 => (int)bits,
            SpecialType.System_UInt32 => (uint)bits,
            SpecialType.System_Int64 => (long)bits,
            SpecialType.System_UInt64 => bits,
            SpecialType.System_Boolean when bits < 2 => bits == 1,
            _ => null
        };
        if (value == null) return null;
        string text = value is char ch ? SymbolDisplay.FormatLiteral(ch, true) : value is bool flag ? flag ? "true" : "false" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
        if (type == SpecialType.System_UInt64) text += "UL";
        if (underlying != null) text = "(" + result.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ")" + text;
        return text;
    }
}

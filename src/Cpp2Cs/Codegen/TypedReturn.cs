using System.Globalization;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class TypedReturn
{
    public static bool IsReturn(Instruction op) => op.Code == Code.Retnq || op.Code == Code.Retnq_imm16 && op.Immediate16 == 0;

    static string? HelperName(string? helper) =>
        helper == null ? null : helper.StartsWith("helper ", StringComparison.Ordinal) ? helper[7..] : helper;

    public static bool IsWriteBarrierHelper(string? helper) =>
        HelperName(helper) is { } name &&
        (name == "il2cpp_gc_wbarrier_mark" || name.StartsWith("il2cpp_gc_wbarrier_mark(", StringComparison.Ordinal) ||
         name == "il2cpp_gc_wbarrier_set_field" || name.StartsWith("il2cpp_gc_wbarrier_set_field(", StringComparison.Ordinal));

    public static bool MarksField(string? helper, string field) =>
        HelperName(helper) == $"il2cpp_gc_wbarrier_mark(this.{field})";

    public static bool IsMetadataInitHelper(string? helper) =>
        HelperName(helper) is { } name &&
        (name == "il2cpp_metadata_init" || name.StartsWith("il2cpp_metadata_init(", StringComparison.Ordinal));

    public static bool IsClassInitHelper(string? helper) =>
        HelperName(helper) is { } name &&
        (name == "il2cpp_runtime_class_init" || name.StartsWith("il2cpp_runtime_class_init(", StringComparison.Ordinal));

    public static bool IsNullTrapBlock(MethodContract contract, BasicBlock block)
    {
        if (block.Instructions.Length == 0) return false;
        var callsBySite = contract.Calls.ToDictionary(c => c.Site);
        bool sawRaise = false;
        for (int i = 0; i < block.Instructions.Length; i++)
        {
            var op = block.Instructions[i];
            if (op.Mnemonic == Mnemonic.Nop) continue;
            if (op.FlowControl == FlowControl.Call && callsBySite.TryGetValue(op.IP, out var call) &&
                call.IsRuntimeHelper && HelperName(call.RuntimeHelper) == "il2cpp_raise_null_reference_exception")
            {
                sawRaise = true;
                continue;
            }
            if (i == block.Instructions.Length - 1 && op.Mnemonic is Mnemonic.Int3 or Mnemonic.Ud2 && sawRaise)
                return block.Edges.Length == 0;
            return false;
        }
        return false;
    }

    public static Instruction[]? Sequence(MethodContract contract)
    {
        if (!contract.CompleteExtent || contract.OpaqueHandler) return null;
        Dictionary<ulong, BasicBlock> blocks = contract.Blocks.ToDictionary(b => b.Start);
        List<Instruction> ops = [];
        ulong ip = contract.Entry;
        while (blocks.Remove(ip, out var block))
        {
            ops.AddRange(block.Instructions);
            if (block.Instructions is [.., var last] && IsReturn(last)) return blocks.Count == 0 ? ops.ToArray() : null;
            if (block.Edges is not [var edge] || edge.Kind == "tail call") return null;
            if (block.Instructions is [.., { FlowControl: FlowControl.UnconditionalBranch }]) ops.RemoveAt(ops.Count - 1);
            ip = edge.Target;
        }
        return null;
    }

    public static string? Expression(Instruction[] ops, ITypeSymbol result, RuntimeTypes types)
    {
        if (ops is not [var load, var ret] || !IsReturn(ret)) return null;
        if (result.SpecialType == SpecialType.System_String && load.Code == Code.Mov_r64_rm64 && load.Op0Register == Register.RAX && load.MemoryBase == Register.RIP && load.SegmentPrefix == Register.None && types.Slot(load.IPRelativeMemoryAddress) is { Kind: 5 } literal) return SymbolDisplay.FormatLiteral(literal.Value, true);
        if (result.IsReferenceType && load.Mnemonic == Mnemonic.Xor && load.Op0Register is Register.EAX or Register.RAX && load.Op1Kind == OpKind.Register && load.Op0Register == load.Op1Register) return "null";
        if (result.SpecialType == SpecialType.System_Single && load.Code == Code.Xorps_xmm_xmmm128 && load.Op0Register == Register.XMM0 && load.Op1Kind == OpKind.Register && load.Op1Register == Register.XMM0) return "0f";
        if (result.SpecialType == SpecialType.System_Double && load.Code == Code.Xorpd_xmm_xmmm128 && load.Op0Register == Register.XMM0 && load.Op1Kind == OpKind.Register && load.Op1Register == Register.XMM0) return "0d";
        if (result.SpecialType == SpecialType.System_Boolean && load.Op0Register == Register.AL)
        {
            if (load.Mnemonic == Mnemonic.Xor && load.Op1Kind == OpKind.Register && load.Op1Register == Register.AL) return "false";
            if (load.Code == Code.Mov_r8_imm8 && load.Immediate8 <= 1) return load.Immediate8 == 1 ? "true" : "false";
        }
        var underlying = (result as INamedTypeSymbol)?.EnumUnderlyingType;
        SpecialType type = (underlying ?? result).SpecialType;
        bool wide = type is SpecialType.System_Int64 or SpecialType.System_UInt64;
        if (load.Op0Register != Register.EAX && (load.Op0Register != Register.RAX || !wide)) return null;
        ulong bits;
        if (load.Code == Code.Mov_r32_imm32) bits = load.Immediate32;
        else if (load.Code == Code.Mov_r64_imm64) bits = load.Immediate64;
        else if (load.Code == Code.Mov_rm64_imm32 && load.Op0Kind == OpKind.Register) bits = unchecked((ulong)load.Immediate32to64);
        else if (load.Mnemonic == Mnemonic.Xor && load.Op1Kind == OpKind.Register && load.Op0Register == load.Op1Register) bits = 0;
        else return null;
        return FormatConstant(result, bits);
    }

    public static string? FormatConstant(ITypeSymbol result, ulong bits)
    {
        var underlying = (result as INamedTypeSymbol)?.EnumUnderlyingType;
        SpecialType type = (underlying ?? result).SpecialType;
        object? value = type switch
        {
            SpecialType.System_Byte => (byte)bits,
            SpecialType.System_SByte => (sbyte)bits,
            SpecialType.System_Char => (char)bits,
            SpecialType.System_Int16 => (short)bits,
            SpecialType.System_UInt16 => (ushort)bits,
            SpecialType.System_Int32 => unchecked((int)bits),
            SpecialType.System_UInt32 => unchecked((uint)bits),
            SpecialType.System_Int64 => unchecked((long)bits),
            SpecialType.System_UInt64 => bits,
            SpecialType.System_Boolean when bits < 2 => bits == 1,
            _ => null
        };
        if (value == null) return null;
        string text = value is char ch ? SymbolDisplay.FormatLiteral(ch, true) : value is bool flag ? flag ? "true" : "false" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
        if (type == SpecialType.System_UInt32) text += "u";
        else if (type == SpecialType.System_Int64) text += "L";
        else if (type == SpecialType.System_UInt64) text += "UL";
        else if (underlying == null && type is SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16)
            text = "(" + Declarations.Type(result) + ")" + (text.StartsWith('-') ? "(" + text + ")" : text);
        if (underlying != null)
            text = "(" + Declarations.Type(result) + ")" + (text.StartsWith('-') ? "(" + text + ")" : text);
        return text;
    }

    public static bool IsAssignableReference(ITypeSymbol source, ITypeSymbol target)
    {
        if (SymbolEqualityComparer.Default.Equals(source, target)) return true;
        if (!source.IsReferenceType || !target.IsReferenceType) return false;
        for (var cur = source.BaseType; cur != null; cur = cur.BaseType)
            if (SymbolEqualityComparer.Default.Equals(cur, target)) return true;
        if (target.TypeKind == TypeKind.Interface)
            foreach (var iface in source.AllInterfaces)
                if (SymbolEqualityComparer.Default.Equals(iface, target)) return true;
        return false;
    }

    public static bool IsDerivedFrom(INamedTypeSymbol derived, INamedTypeSymbol ancestor)
    {
        for (var cur = derived; cur != null; cur = cur.BaseType)
            if (SymbolEqualityComparer.Default.Equals(cur, ancestor)) return true;
        return false;
    }

    public static bool IsNestedInOrSame(INamedTypeSymbol inner, INamedTypeSymbol outer)
    {
        for (var cur = inner; cur != null; cur = cur.ContainingType)
            if (SymbolEqualityComparer.Default.Equals(cur, outer)) return true;
        return false;
    }

    public static bool IsTypeAccessible(INamedTypeSymbol target, INamedTypeSymbol from)
    {
        for (var cur = target; cur != null; cur = cur.ContainingType)
        {
            if (cur.ContainingType == null)
            {
                if (cur.DeclaredAccessibility == Accessibility.Public) continue;
                if (cur.DeclaredAccessibility == Accessibility.Internal && SymbolEqualityComparer.Default.Equals(cur.ContainingAssembly, from.ContainingAssembly)) continue;
                return false;
            }
            if (!IsMemberAccessible(cur, from, isThisReceiver: false)) return false;
        }
        return true;
    }

    public static bool IsMemberAccessible(ISymbol member, INamedTypeSymbol from, bool isThisReceiver)
    {
        var owner = member.ContainingType;
        if (owner == null) return false;
        if (member is not INamedTypeSymbol && !IsTypeAccessible(owner, from)) return false;
        bool sameAssembly = SymbolEqualityComparer.Default.Equals(owner.ContainingAssembly, from.ContainingAssembly);
        return member.DeclaredAccessibility switch
        {
            Accessibility.Public => true,
            Accessibility.Internal => sameAssembly,
            Accessibility.Private => IsNestedInOrSame(from, owner),
            Accessibility.Protected => IsNestedInOrSame(from, owner) || (IsDerivedFrom(from, owner) && (member.IsStatic || isThisReceiver)),
            Accessibility.ProtectedOrInternal => sameAssembly || IsNestedInOrSame(from, owner) || (IsDerivedFrom(from, owner) && (member.IsStatic || isThisReceiver)),
            Accessibility.ProtectedAndInternal => sameAssembly && (IsNestedInOrSame(from, owner) || (IsDerivedFrom(from, owner) && (member.IsStatic || isThisReceiver))),
            _ => false
        };
    }

    public static bool HasOverloadedEquality(ITypeSymbol type)
    {
        for (var cur = type as INamedTypeSymbol; cur != null; cur = cur.BaseType)
            if (cur.GetMembers("op_Equality").OfType<IMethodSymbol>().Any() ||
                cur.GetMembers("op_Inequality").OfType<IMethodSymbol>().Any())
                return true;
        return false;
    }

    public static bool IsHigh8(Register r) =>
        r is Register.AH or Register.BH or Register.CH or Register.DH;

    public static bool IsNonvolatile(Register r) =>
        r is Register.RBX or Register.RBP or Register.RSI or Register.RDI or Register.R12 or Register.R13 or Register.R14 or Register.R15;

    public static bool IsNonvolatile(IAbiLowering abi, Register r) =>
        IsNonvolatile(r) && !abi.VolatileRegisters.Contains(r);
}

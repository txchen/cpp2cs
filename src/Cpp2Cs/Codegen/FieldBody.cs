using Iced.Intel;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class FieldBody
{
    public static string? Prove(MethodContract contract, IMethodSymbol method)
    {
        if (method.IsStatic || !contract.CompleteExtent || contract.OpaqueHandler || contract.Blocks is not [var block] || block.Instructions is not [.., var ret] || ret.Code != Code.Retnq || contract.Fields.Length != block.Instructions.Length - 1 || contract.Fields.Length == 0) return null;
        if (method.MethodKind != MethodKind.Constructor && block.Instructions.Length > 24) return null;
        var statements = new List<string>();
        for (int n = 0; n < block.Instructions.Length - 1; n++)
        {
            var op = block.Instructions[n];
            var access = contract.Fields[n];
            if (access.Site != op.IP || access.Receiver != "this" || op.MemoryBase != Register.RCX || op.MemoryIndex != Register.None || op.SegmentPrefix != Register.None) return null;
            var field = method.ContainingType.GetMembers(access.Field).OfType<IFieldSymbol>().SingleOrDefault();
            if (field == null || field.IsStatic || field.IsVolatile || field.IsConst) return null;
            bool backing = method.AssociatedSymbol is IPropertySymbol property && field.Name == "<" + property.Name + ">k__BackingField" && field.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CompilerGeneratedAttribute");
            if (!backing && !Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(field.Name)) return null;
            string name = backing ? "field" : "this.@" + field.Name;
            var (width, result, parameter) = field.Type.SpecialType switch
            {
                SpecialType.System_Int32 => (4, Register.EAX, Register.EDX),
                SpecialType.System_Boolean => (1, Register.AL, Register.DL),
                SpecialType.System_Single => (4, Register.XMM0, Register.XMM1),
                SpecialType.System_Double => (8, Register.XMM0, Register.XMM1),
                _ when field.Type.IsReferenceType && op.Code == Code.Mov_r64_rm64 => (8, Register.RAX, Register.None),
                _ => (0, Register.None, Register.None)
            };
            if (width == 0 || op.MemorySize.GetSize() != width) return null;
            if (op.Op1Kind == OpKind.Memory && contract.Fields.Length == 1 && SymbolEqualityComparer.Default.Equals(method.ReturnType, field.Type) && op.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Movzx && (op.Op0Register == result || result == Register.AL && op.Op0Register == Register.EAX && op.Mnemonic == Mnemonic.Movzx)) return " { return " + name + "; }";
            if (op.Op0Kind != OpKind.Memory || !method.ReturnsVoid || op.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd)) return null;
            string? value = access.Value;
            if (op.Op1Kind == OpKind.Register && op.Op1Register == parameter && method.Parameters is [var p] && p.RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(p.Type, field.Type)) value = "@" + p.Name;
            if (value == null || field.IsReadOnly && method.MethodKind != MethodKind.Constructor) return null;
            statements.Add(name + " = " + value + ";");
        }
        if (method.MethodKind == MethodKind.Constructor && (method.ContainingType.TypeKind != TypeKind.Struct || method.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(f => !f.IsStatic && !contract.Fields.Any(write => write.Field == f.Name)))) return null;
        return " { " + string.Join(' ', statements) + " }";
    }
}

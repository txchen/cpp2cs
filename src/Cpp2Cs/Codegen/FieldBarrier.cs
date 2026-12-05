using Iced.Intel;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class FieldBarrier
{
    public static string? Setter(Instruction[] ops, ulong helper, IMethodSymbol method, Func<INamedTypeSymbol, ulong, IFieldSymbol?> fieldAt)
    {
        if (helper == 0 || method.IsStatic || !method.ReturnsVoid || method.ContainingType.TypeKind != TypeKind.Class || method.Parameters is not [{ RefKind: RefKind.None } p] || !p.Type.IsReferenceType) return null;
        if (ops is not [{ Code: Code.Sub_rm64_imm8, Op0Register: Register.RSP, Immediate8: 40 }, .., { FlowControl: FlowControl.Call } call, { Code: Code.Add_rm64_imm8, Op0Register: Register.RSP, Immediate8: 40 }, { Code: Code.Retnq }] || call.NearBranchTarget != helper) return null;
        var setup = ops.AsSpan(1, ops.Length - 4);
        if (setup.Length is not (2 or 3)) return null;
        var copy = setup[^2]; var address = setup[^1];
        if (copy.Mnemonic != Mnemonic.Mov || copy.Op0Register != Register.R8 || copy.Op1Register != Register.RDX || address.Code != Code.Lea_r64_m || address.Op0Register != Register.RDX || address.MemoryBase != Register.RCX || address.MemoryIndex != Register.None || address.SegmentPrefix != Register.None) return null;
        if (setup.Length == 3 && !(setup[0] is { Code: Code.Mov_rm64_r64, Op0Kind: OpKind.Memory, Op1Register: Register.RDX, MemoryBase: Register.RCX, MemoryIndex: Register.None, SegmentPrefix: Register.None } store && store.MemoryDisplacement64 == address.MemoryDisplacement64)) return null;
        var field = fieldAt(method.ContainingType, address.MemoryDisplacement64);
        if (field == null || field.IsStatic || field.IsReadOnly || field.IsVolatile || !SymbolEqualityComparer.Default.Equals(field.Type, p.Type)) return null;
        string storage = method.AssociatedSymbol is IPropertySymbol property && field.Name == "<" + property.Name + ">k__BackingField" ? "field" : "this." + Declarations.Id(field.Name);
        return " { " + storage + " = " + Declarations.Id(p.Name) + "; }";
    }
}

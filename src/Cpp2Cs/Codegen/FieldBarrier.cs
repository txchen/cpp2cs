using Iced.Intel;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class FieldBarrier
{
    public static string? InlineSetter(PhysicalMethod trace, ulong? table, IMethodSymbol method, Func<INamedTypeSymbol, ulong, IFieldSymbol?> fieldAt)
    {
        if (table == null || !trace.Complete || trace.Handler || method.IsStatic || !method.ReturnsVoid || method.MethodKind == MethodKind.Constructor || method.ContainingType.TypeKind != TypeKind.Class || method.Parameters is not [{ RefKind: RefKind.None } p] || !p.Type.IsReferenceType ||
            trace.Instructions is not [var address, var store, var shift, var load, var test, var branch, var set, var ret]) return null;
        bool Card(Instruction op) => op.MemoryBase == Register.RAX && op.MemoryIndex == Register.R8 && op.MemoryIndexScale == 1 && op.MemoryDisplacement64 == 0 && op.SegmentPrefix == Register.None;
        if (address.Code != Code.Lea_r64_m || address.Op0Register != Register.R8 || address.MemoryBase != Register.RCX || address.MemoryIndex != Register.None || address.SegmentPrefix != Register.None ||
            store.Code != Code.Mov_rm64_r64 || store.Op0Kind != OpKind.Memory || store.MemoryBase != Register.RCX || store.MemoryIndex != Register.None || store.SegmentPrefix != Register.None || store.MemoryDisplacement64 != address.MemoryDisplacement64 || store.Op1Register != Register.RDX ||
            shift.Code != Code.Shr_rm64_imm8 || shift.Op0Register != Register.R8 || shift.Immediate8 != 11 ||
            load.Code != Code.Mov_r64_rm64 || load.Op0Register != Register.RAX || !load.IsIPRelativeMemoryOperand || load.SegmentPrefix != Register.None || load.IPRelativeMemoryAddress != table ||
            test.Code != Code.Cmp_rm8_imm8 || !Card(test) || test.Immediate8 != 0 || branch.Mnemonic != Mnemonic.Jne || branch.NearBranchTarget != ret.IP || branch.NextIP != set.IP ||
            set.Code != Code.Mov_rm8_imm8 || !Card(set) || set.Immediate8 != 1 || set.NextIP != ret.IP || ret.Code != Code.Retnq) return null;
        return Assignment(fieldAt(method.ContainingType, store.MemoryDisplacement64), method, p);
    }

    public static string? TailSetter(PhysicalMethod trace, ulong entry, Func<ulong, bool> mark, IMethodSymbol method, Func<INamedTypeSymbol, ulong, IFieldSymbol?> fieldAt)
    {
        if (trace.Handler || method.IsStatic || !method.ReturnsVoid || method.MethodKind == MethodKind.Constructor || method.ContainingType.TypeKind != TypeKind.Class || method.Parameters is not [{ RefKind: RefKind.None } p] || !p.Type.IsReferenceType) return null;
        var ops = trace.Instructions;
        int index = Array.FindIndex(ops, op => op.IP == entry);
        if (index < 0 || ops.Length - index < 3) return null;
        var store = ops[index]; var add = ops[index + 1]; var jump = ops[index + 2];
        if (store.Code != Code.Mov_rm64_r64 || store.Op0Kind != OpKind.Memory || store.Op1Register != Register.RDX || store.MemoryBase != Register.RCX || store.MemoryIndex != Register.None || store.SegmentPrefix != Register.None ||
            add.IP != store.NextIP || add.Code is not (Code.Add_rm64_imm8 or Code.Add_rm64_imm32) || add.Op0Register != Register.RCX || add.GetImmediate(1) != store.MemoryDisplacement64 ||
            jump.IP != add.NextIP || jump.Code != Code.Jmp_rel32_64 || !mark(jump.NearBranchTarget)) return null;
        return Assignment(fieldAt(method.ContainingType, store.MemoryDisplacement64), method, p);
    }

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
        return Assignment(field, method, p);
    }

    static string? Assignment(IFieldSymbol? field, IMethodSymbol method, IParameterSymbol p)
    {
        if (field == null || field.IsStatic || field.IsReadOnly || field.IsVolatile || !SymbolEqualityComparer.Default.Equals(field.Type, p.Type)) return null;
        string storage = method.AssociatedSymbol is IPropertySymbol property && field.Name == "<" + property.Name + ">k__BackingField" ? "field" : "this." + Declarations.Id(field.Name);
        return " { " + storage + " = " + Declarations.Id(p.Name) + "; }";
    }
}

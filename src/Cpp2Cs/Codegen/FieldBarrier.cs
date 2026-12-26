using Iced.Intel;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class FieldBarrier
{
    public static string? PlainSetter(PhysicalMethod trace, IMethodSymbol method, Func<INamedTypeSymbol, ulong, IFieldSymbol?> fieldAt)
    {
        if (!trace.Complete || trace.Handler || method.IsStatic || !method.ReturnsVoid ||
            method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertySet) || method.ContainingType.TypeKind != TypeKind.Class ||
            method.Parameters is not [{ RefKind: RefKind.None, Type.IsReferenceType: true } value] ||
            trace.Instructions is not [{ Code: Code.Mov_rm64_r64, MemoryBase: Register.RCX, MemoryIndex: Register.None,
                Op1Register: Register.RDX, SegmentPrefix: Register.None, HasRepPrefix: false, HasRepnePrefix: false, HasLockPrefix: false } store, var ret] ||
            store.NextIP != ret.IP || !TypedReturn.IsReturn(ret)) return null;
        var field = fieldAt(method.ContainingType, store.MemoryDisplacement64);
        if (field == null || !SymbolEqualityComparer.Default.Equals(field.ContainingType, method.ContainingType)) return null;
        return Assignment(field, method, value);
    }

    public static string? PlainStaticSetter(MethodContract contract, Instruction[] ops, IMethodSymbol method,
        ulong? staticOffset, Func<INamedTypeSymbol, ulong, IFieldSymbol?> fieldAt)
    {
        if (!method.IsStatic || !method.ReturnsVoid || method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertySet) ||
            method.Parameters is not [{ RefKind: RefKind.None, Type.IsReferenceType: true } value] ||
            !contract.CompleteExtent || contract.OpaqueHandler || contract.Calls.Length != 0 || contract.Unknowns.Length != 0 ||
            contract.Fields is not [{ Receiver: "static", Access: OpAccess.Write, Coalesced: false } write] ||
            ops is not [{ Code: Code.Push_r64, Op0Register: Register.RBX }, { Code: Code.Sub_rm64_imm8, Op0Register: Register.RSP, Immediate8: 32 },
                { Mnemonic: Mnemonic.Mov, Op0Register: Register.RBX, Op1Register: Register.RCX },
                { Code: Code.Mov_r64_rm64, MemoryBase: Register.RIP, Op0Register: Register.RAX } load,
                { Code: Code.Mov_r64_rm64, MemoryBase: Register.RAX, MemoryIndex: Register.None, Op0Register: Register.RCX or Register.RDX } storage,
                { Code: Code.Mov_rm64_r64, MemoryIndex: Register.None, Op1Register: Register.RBX } store,
                { Code: Code.Add_rm64_imm8, Op0Register: Register.RSP, Immediate8: 32 }, { Code: Code.Pop_r64, Op0Register: Register.RBX }, var ret] ||
            ops.Any(op => op.SegmentPrefix != Register.None || op.HasLockPrefix || op.HasRepPrefix || op.HasRepnePrefix) ||
            !TypedReturn.IsReturn(ret) || storage.MemoryDisplacement64 != staticOffset || store.MemoryBase != storage.Op0Register ||
            store.IP != write.Site || contract.Usages.FirstOrDefault(u => u.Site == load.IP)?.Usage is not { Kind: 1 } slot ||
            slot.Value != DeclarationJoin.NativeName(method.ContainingType) || write.DeclaringType != slot.Value) return null;
        var field = fieldAt(method.ContainingType, store.MemoryDisplacement64);
        if (field == null || field.Name != write.Field || DeclarationJoin.NativeFieldType(field) != write.Type ||
            !SymbolEqualityComparer.Default.Equals(field.ContainingType, method.ContainingType)) return null;
        return Assignment(field, method, value);
    }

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
        if (trace.Handler || method.IsStatic || !method.ReturnsVoid || method.MethodKind == MethodKind.Constructor || method.ContainingType.TypeKind != TypeKind.Class || method.Parameters.Length == 0 || method.Parameters.Any(p => p.RefKind == RefKind.Out)) return null;
        var ops = trace.Instructions;
        int index = Array.FindIndex(ops, op => op.IP == entry);
        if (index < 0) return null;
        if (ops.Length - index >= 3 && method.Parameters is [{ RefKind: RefKind.None } p0] && p0.Type.IsReferenceType)
        {
            var first = ops[index]; var second = ops[index + 1]; var jump = ops[index + 2];
            if (second.IP == first.NextIP && jump.IP == second.NextIP && jump.Code == Code.Jmp_rel32_64 && mark(jump.NearBranchTarget))
            {
                ulong? offset = null;
                if (first is { Code: Code.Mov_rm64_r64, Op0Kind: OpKind.Memory, Op1Register: Register.RDX, MemoryBase: Register.RCX, MemoryIndex: Register.None, SegmentPrefix: Register.None } &&
                    second.Op0Register == Register.RCX && Amd64.FieldOffset(second) == first.MemoryDisplacement64)
                    offset = first.MemoryDisplacement64;
                else if (second is { Code: Code.Mov_rm64_r64, Op0Kind: OpKind.Memory, Op1Register: Register.RDX, MemoryBase: Register.RCX, MemoryIndex: Register.None, MemoryDisplacement64: 0, SegmentPrefix: Register.None })
                {
                    if (first.Op0Register == Register.RCX && Amd64.FieldOffset(first) is ulong distance)
                        offset = distance;
                    else if (first is { Code: Code.Lea_r64_m, Op0Register: Register.RCX, MemoryBase: Register.RCX, MemoryIndex: Register.None, SegmentPrefix: Register.None })
                        offset = first.MemoryDisplacement64;
                }
                if (offset is ulong disp) return Assignment(fieldAt(method.ContainingType, disp), method, p0);
            }
        }
        if (ops.Length - index >= 4 && method.Parameters.Length <= 3)
        {
            var addr = ops[index]; var copy = ops[index + 1]; var store = ops[index + 2]; var jump = ops[index + 3];
            if (copy.IP == addr.NextIP && store.IP == copy.NextIP && jump.IP == store.NextIP &&
                jump.Code == Code.Jmp_rel32_64 && mark(jump.NearBranchTarget) &&
                copy is { Mnemonic: Mnemonic.Mov, Op0Register: Register.RDX, Op1Kind: OpKind.Register } &&
                copy.Op1Register is Register.R8 or Register.R9 &&
                store is { Code: Code.Mov_rm64_r64, Op0Kind: OpKind.Memory, MemoryBase: Register.RCX, MemoryIndex: Register.None, MemoryDisplacement64: 0, SegmentPrefix: Register.None } &&
                (store.Op1Register == copy.Op1Register || store.Op1Register == Register.RDX))
            {
                int paramIndex = copy.Op1Register == Register.R8 ? 1 : 2;
                if (paramIndex < method.Parameters.Length && method.Parameters[paramIndex] is { RefKind: RefKind.None } p && p.Type.IsReferenceType)
                {
                    ulong? offset = addr switch
                    {
                        { Op0Register: Register.RCX } when Amd64.FieldOffset(addr) is ulong distance => distance,
                        { Code: Code.Lea_r64_m, Op0Register: Register.RCX, MemoryBase: Register.RCX, MemoryIndex: Register.None, SegmentPrefix: Register.None } => addr.MemoryDisplacement64,
                        _ => null
                    };
                    if (offset is ulong disp) return Assignment(fieldAt(method.ContainingType, disp), method, p);
                }
            }
        }
        return null;
    }

    public static string? Setter(Instruction[] ops, ulong helper, IMethodSymbol method, Func<INamedTypeSymbol, ulong, IFieldSymbol?> fieldAt)
    {
        if (helper == 0 || method.MethodKind == MethodKind.Constructor || method.IsStatic || !method.ReturnsVoid || method.ContainingType.TypeKind != TypeKind.Class || method.Parameters is not [{ RefKind: RefKind.None } p] || !p.Type.IsReferenceType) return null;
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
        if (field == null || field.IsStatic != method.IsStatic || field.IsReadOnly || field.IsVolatile || field.IsConst || !SymbolEqualityComparer.Default.Equals(field.Type, p.Type)) return null;
        if (!Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(p.Name)) return null;
        bool backing = method.AssociatedSymbol is IPropertySymbol property &&
            field.Name == "<" + property.Name + ">k__BackingField";
        if (!backing && !Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(field.Name)) return null;
        string storage = backing ? "field" : (field.IsStatic ? Declarations.Type(field.ContainingType) : "this") + "." + Declarations.Id(field.Name);
        return " { " + storage + " = " + Declarations.Id(p.Name) + "; }";
    }
}

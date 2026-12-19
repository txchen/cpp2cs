using System.Globalization;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class FieldBody
{
    public static string? Prove(MethodContract contract, IMethodSymbol method, ulong? staticFieldsOffset = null, Func<INamedTypeSymbol, ulong, IFieldSymbol?>? staticFieldAt = null, RuntimeTypes? runtime = null, IAbiLowering? abi = null)
    {
        abi ??= new Win64();
        if (abi is not Win64 && (IsFloatPair(method.ReturnType) || method.Parameters.Any(p => IsFloatPair(p.Type)))) return null;
        contract = ControlFlow.Linear(contract);
        if (!contract.CompleteExtent || contract.OpaqueHandler) return null;
        if (!method.IsStatic && contract.Blocks is [var singleBlock])
        {
            if (ProveInstanceComparison(contract, singleBlock, method, abi) is string comparison)
                return comparison;
            if (ProveFieldPair(contract, singleBlock, method, abi) is string expression)
                return expression;
            if (ProveInstanceAccess(contract, singleBlock, method, abi) is string access)
                return access;
        }
        if (staticFieldsOffset is ulong offset && staticFieldAt != null && runtime != null)
            return ProveStaticAccess(contract, method, offset, staticFieldAt, runtime, abi);
        return null;
    }

    static string? StorageName(IFieldSymbol? field, IMethodSymbol method, bool allowReadOnly = false)
    {
        if (field == null || field.IsVolatile || field.IsConst || (field.IsReadOnly && !allowReadOnly)) return null;
        bool backing = method.AssociatedSymbol is IPropertySymbol property &&
            field.Name == "<" + property.Name + ">k__BackingField" &&
            field.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CompilerGeneratedAttribute");
        if (!backing && !SyntaxFacts.IsValidIdentifier(field.Name)) return null;
        if (backing) return "field";
        return (field.IsStatic ? Declarations.Type(method.ContainingType) : "this") + "." + Declarations.Id(field.Name);
    }

    static bool IsFloatPair(ITypeSymbol type) => type is { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None } && FieldLayout(type).Width == 8;

    internal static (int Width, bool Signed, bool IsFloat) FieldLayout(ITypeSymbol type)
    {
        if (type.IsReferenceType) return (8, false, false);
        var underlying = (type as INamedTypeSymbol)?.EnumUnderlyingType ?? type;
        return underlying.SpecialType switch
        {
            SpecialType.System_Boolean => (1, false, false),
            SpecialType.System_Byte => (1, false, false),
            SpecialType.System_SByte => (1, true, false),
            SpecialType.System_Char => (2, false, false),
            SpecialType.System_UInt16 => (2, false, false),
            SpecialType.System_Int16 => (2, true, false),
            SpecialType.System_UInt32 => (4, false, false),
            SpecialType.System_Int32 => (4, true, false),
            SpecialType.System_UInt64 => (8, false, false),
            SpecialType.System_Int64 => (8, true, false),
            SpecialType.System_Single => (4, true, true),
            SpecialType.System_Double => (8, true, true),
            SpecialType.None when type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsGenericType: false, IsRefLikeType: false } pair &&
                LayoutAttributes.Type(pair).Length == 0 && !pair.GetAttributes().Any(a => a.AttributeClass?.Name is "StructLayoutAttribute" or "InlineArrayAttribute") &&
                pair.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic).ToArray() is
                    [{ Type.SpecialType: SpecialType.System_Single }, { Type.SpecialType: SpecialType.System_Single }] => (8, false, false),
            _ => (0, false, false)
        };
    }

    static bool MatchesReturnLoad(Instruction op, ITypeSymbol type)
    {
        var (width, signed, isFloat) = FieldLayout(type);
        if (width == 0 || op.Op1Kind != OpKind.Memory || op.MemorySize.GetSize() != width) return false;
        if (isFloat)
            return op.Op0Register == Register.XMM0 && op.Mnemonic == (width == 4 ? Mnemonic.Movss : Mnemonic.Movsd);
        if (type.IsReferenceType || width == 8)
            return op.Mnemonic == Mnemonic.Mov && op.Op0Register == Register.RAX;
        if (width == 4)
            return op.Mnemonic == Mnemonic.Mov && op.Op0Register == Register.EAX;
        if (width == 2)
        {
            if (op.Mnemonic == Mnemonic.Mov && op.Op0Register == Register.AX) return true;
            if (!signed && op.Mnemonic == Mnemonic.Movzx && op.Op0Register == Register.EAX) return true;
            if (signed && op.Mnemonic == Mnemonic.Movsx && op.Op0Register == Register.EAX) return true;
            return false;
        }
        if (op.Mnemonic == Mnemonic.Mov && op.Op0Register == Register.AL) return true;
        if (!signed && op.Mnemonic == Mnemonic.Movzx && op.Op0Register == Register.EAX) return true;
        if (signed && op.Mnemonic == Mnemonic.Movsx && op.Op0Register == Register.EAX) return true;
        return false;
    }

    static string? ProveFieldPair(MethodContract contract, BasicBlock block, IMethodSymbol method, IAbiLowering abi)
    {
        if (method.ReturnType.SpecialType != SpecialType.System_Int32 || method.RefKind != RefKind.None ||
            method.ContainingType.IsGenericType || method.IsGenericMethod || method.Parameters.Length != 0 ||
            contract.Calls.Length != 0 || contract.Unknowns.Any(u => u.Reason != "return value") ||
            contract.Fields is not [var first, var second] || block.Instructions is not [var load, var combine, var ret] ||
            load.IP != contract.Entry || load.NextIP != combine.IP || combine.NextIP != ret.IP || !TypedReturn.IsReturn(ret) ||
            load.Code != Code.Mov_r32_rm32) return null;

        string? Read(Instruction op, FieldAccess access)
        {
            if (op.Op0Register != Register.EAX || op.Op1Kind != OpKind.Memory || op.MemorySize.GetSize() != 4 ||
                op.MemoryBase != abi.Argument(0, false).Register || op.MemoryIndex != Register.None || op.SegmentPrefix != Register.None ||
                access.Site != op.IP || access.DeclaringType != contract.Identity.DeclaringType ||
                access is not { Receiver: "this", Type: "System.Int32", Access: OpAccess.Read, Coalesced: false }) return null;
            var field = method.ContainingType.GetMembers(access.Field).OfType<IFieldSymbol>().SingleOrDefault();
            return field is { IsStatic: false, Type.SpecialType: SpecialType.System_Int32 }
                ? StorageName(field, method, allowReadOnly: true) : null;
        }

        string? operation = combine.Code switch
        {
            Code.Add_r32_rm32 => "+", Code.Sub_r32_rm32 => "-", Code.Imul_r32_rm32 => "*",
            Code.And_r32_rm32 => "&", Code.Or_r32_rm32 => "|", Code.Xor_r32_rm32 => "^",
            _ => null
        };
        if (operation == null || Read(load, first) is not string left || Read(combine, second) is not string right) return null;
        return $" {{ return unchecked({left} {operation} {right}); }}";
    }

    static string? ProveInstanceAccess(MethodContract contract, BasicBlock block, IMethodSymbol method, IAbiLowering abi)
    {
        var receiver = abi.Argument(0, false).Register;
        if (block.Instructions.Length < 2 || contract.Fields.Length == 0) return null;
        bool classConstructor = method.MethodKind == MethodKind.Constructor && method.ContainingType.TypeKind == TypeKind.Class;
        if (classConstructor && (method.Parameters.Length != 0 || method.ContainingType.BaseType?.SpecialType != SpecialType.System_Object ||
            contract.Unknowns.Length != 0 || contract.Predicates.Length != 0)) return null;
        if (method.MethodKind != MethodKind.Constructor && block.Instructions.Length > 32) return null;
        if (contract.Unknowns.Any(u => u.Reason != "return value")) return null;

        var barrierSites = contract.Calls.Where(c => c.IsRuntimeHelper && TypedReturn.IsWriteBarrierHelper(c.RuntimeHelper)).ToDictionary(c => c.Site);
        if (barrierSites.Count != contract.Calls.Length) return null;

        var lastOp = block.Instructions[^1];
        bool tailBarrier = barrierSites.ContainsKey(lastOp.IP) && lastOp.FlowControl == FlowControl.UnconditionalBranch && block.Edges is [{ Kind: "tail call" }];
        if (!TypedReturn.IsReturn(lastOp) && !tailBarrier) return null;

        // Single-instruction getter: mov/movzx/movsx/movss/movsd reg, [rcx+disp]; ret
        if (block.Instructions is [var load, var ret] && TypedReturn.IsReturn(ret) &&
            contract.Fields is [{ Receiver: "this", Access: OpAccess.Read, Coalesced: false } readAccess] &&
            readAccess.Site == load.IP && load.MemoryBase == receiver && load.MemoryIndex == Register.None && load.SegmentPrefix == Register.None)
        {
            var field = method.ContainingType.GetMembers(readAccess.Field).OfType<IFieldSymbol>().SingleOrDefault();
            if (field == null || field.IsStatic || !SymbolEqualityComparer.Default.Equals(method.ReturnType, field.Type)) return null;
            if (StorageName(field, method, allowReadOnly: true) is not string name) return null;
            if (MatchesReturnLoad(load, field.Type)) return " { return " + name + "; }";
            return null;
        }

        if (!method.ReturnsVoid || method.Parameters.Any(p => p.RefKind == RefKind.Out)) return null;

        var fieldsBySite = contract.Fields.ToLookup(f => f.Site);
        var literalsBySite = contract.Literals.ToDictionary(l => l.Site);
        var usagesBySite = contract.Usages.ToDictionary(u => u.Site);

        long stack = 0;
        Stack<(Register Register, long Depth)> saved = [];
        Dictionary<long, Register> shadowSpills = [];
        Dictionary<Register, string> regOrigin = [];
        if (!SeedParameterRegisters(method, regOrigin, abi)) return null;
        Queue<string> pendingBarriers = new();
        string? optionalBarrier = null;
        List<string> statements = [];

        foreach (var op in block.Instructions)
        {
            if (op.Mnemonic == Mnemonic.Nop) continue;
            if (TypedReturn.IsReturn(op))
            {
                if (op.IP != lastOp.IP) return null;
                continue;
            }
            if (barrierSites.TryGetValue(op.IP, out var barrier))
            {
                if (optionalBarrier != null && TypedReturn.MarksField(barrier.RuntimeHelper, optionalBarrier)) optionalBarrier = null;
                else if (!pendingBarriers.TryDequeue(out var fieldName) ||
                    classConstructor && !TypedReturn.MarksField(barrier.RuntimeHelper, fieldName)) return null;
                if (op.FlowControl == FlowControl.UnconditionalBranch)
                {
                    if (!tailBarrier || stack != 0 || saved.Count != 0 || shadowSpills.Count != 0) return null;
                    continue;
                }
                if (op.FlowControl != FlowControl.Call) return null;
                ClobberVolatiles(regOrigin, abi);
                continue;
            }
            if (op.Mnemonic == Mnemonic.Push && op.Op0Kind == OpKind.Register && TypedReturn.IsNonvolatile(abi, op.Op0Register))
            {
                stack += 8;
                saved.Push((op.Op0Register, stack));
                continue;
            }
            if (op.Mnemonic == Mnemonic.Pop && op.Op0Kind == OpKind.Register && saved.TryPeek(out var entry) && entry == (op.Op0Register, stack))
            {
                stack -= 8;
                saved.Pop();
                regOrigin.Remove(op.Op0Register);
                continue;
            }
            if (op.Op0Register == Register.RSP && op.Op1Kind is OpKind.Immediate8to64 or OpKind.Immediate32to64 && op.Mnemonic is Mnemonic.Sub or Mnemonic.Add)
            {
                long delta = unchecked((long)op.GetImmediate(1));
                if (delta <= 0 || delta > 256) return null;
                stack += op.Mnemonic == Mnemonic.Sub ? delta : -delta;
                if (stack < 0) return null;
                continue;
            }
            if (op.Code == Code.Mov_rm64_r64 && op.Op0Kind == OpKind.Memory && op.MemoryBase == Register.RSP &&
                op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None && TypedReturn.IsNonvolatile(abi, op.Op1Register))
            {
                long slot = unchecked((long)op.MemoryDisplacement64) - stack;
                if (slot < 8 || slot > 0x28 || !shadowSpills.TryAdd(slot, op.Op1Register)) return null;
                continue;
            }
            if (op.Code == Code.Mov_r64_rm64 && op.Op1Kind == OpKind.Memory && op.MemoryBase == Register.RSP &&
                op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None && TypedReturn.IsNonvolatile(abi, op.Op0Register))
            {
                long slot = unchecked((long)op.MemoryDisplacement64) - stack;
                if (!shadowSpills.Remove(slot, out var spilled) || spilled != op.Op0Register) return null;
                regOrigin.Remove(op.Op0Register);
                continue;
            }

            var siteFields = fieldsBySite[op.IP].ToArray();
            if (siteFields.Length != 0)
            {
                if (op.Op0Kind != OpKind.Memory || op.MemoryIndex != Register.None || op.SegmentPrefix != Register.None ||
                    op.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd))
                    return null;

                if (siteFields.Length > 1)
                {
                    if (method.MethodKind == MethodKind.Constructor) return null;
                    if (!siteFields.All(f => f.Coalesced && f.Receiver == "this" && f.Access == OpAccess.Write && f.Value != null)) return null;
                    foreach (var coalesced in siteFields)
                    {
                        var field = method.ContainingType.GetMembers(coalesced.Field).OfType<IFieldSymbol>().SingleOrDefault();
                        if (field == null || field.IsStatic || field.Type.IsReferenceType && coalesced.Value != "null") return null;
                        if (StorageName(field, method, allowReadOnly: false) is not string name) return null;
                        if (FormatKnownValue(coalesced.Value!, field.Type, method) is not string value) return null;
                        statements.Add(name + " = " + value + ";");
                    }
                    continue;
                }

                var write = siteFields[0];
                if (write.Coalesced || write.Receiver != "this" || write.Access != OpAccess.Write) return null;
                var targetField = method.ContainingType.GetMembers(write.Field).OfType<IFieldSymbol>().SingleOrDefault();
                if (targetField == null || targetField.IsStatic) return null;
                if (classConstructor && (write.DeclaringType != contract.Identity.DeclaringType ||
                    DeclarationJoin.NativeFieldType(targetField) != write.Type)) return null;
                if (!MatchesStore(op, targetField.Type)) return null;
                if (StorageName(targetField, method, allowReadOnly: method.MethodKind == MethodKind.Constructor) is not string targetName) return null;

                string? rhs = ResolveWriteValue(op, targetField.Type, method, regOrigin);
                if (rhs == null) return null;
                optionalBarrier = targetField.Type.IsReferenceType && rhs == "null" ? targetField.Name : null;
                if (targetField.Type.IsReferenceType && rhs != "null") pendingBarriers.Enqueue(targetField.Name);
                statements.Add(targetName + " = " + rhs + ";");
                continue;
            }

            if (op.SegmentPrefix != Register.None || op.Op0Kind != OpKind.Register) return null;
            if (op.Op0Register.GetSize() < 4) return null;
            var dest = op.Op0Register.GetFullRegister();
            if (op.Mnemonic is Mnemonic.Xor or Mnemonic.Xorps or Mnemonic.Xorpd && op.Op1Kind == OpKind.Register && op.Op0Register == op.Op1Register)
            {
                regOrigin[dest] = "zero";
                continue;
            }
            if (op.Mnemonic is Mnemonic.Mov or Mnemonic.Movaps or Mnemonic.Movss or Mnemonic.Movsd)
            {
                if (op.Op1Kind == OpKind.Register)
                {
                    if (!IsFullCopy(op)) return null;
                    var src = op.Op1Register.GetFullRegister();
                    if (regOrigin.TryGetValue(src, out var origin)) regOrigin[dest] = origin;
                    else regOrigin.Remove(dest);
                    continue;
                }
                if (op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate64 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)
                {
                    regOrigin[dest] = "imm:" + op.GetImmediate(1).ToString(CultureInfo.InvariantCulture);
                    continue;
                }
                if (op.IsIPRelativeMemoryOperand && literalsBySite.TryGetValue(op.IP, out var literal))
                {
                    regOrigin[dest] = "scalar:" + literal.Text;
                    continue;
                }
                if (op.Code == Code.Mov_r64_rm64 && op.IsIPRelativeMemoryOperand && usagesBySite.TryGetValue(op.IP, out var usage) && usage.Usage.Kind == 5)
                {
                    regOrigin[dest] = "string:" + usage.Usage.Value;
                    continue;
                }
                return null;
            }
            if (op.Code == Code.Lea_r64_m && op.Op1Kind == OpKind.Memory && op.MemoryIndex == Register.None &&
                regOrigin.GetValueOrDefault(op.MemoryBase.GetFullRegister()) == "this")
            {
                regOrigin[dest] = "fieldaddr";
                continue;
            }
            if (Amd64.FieldOffset(op) != null &&
                regOrigin.GetValueOrDefault(dest) == "this")
            {
                regOrigin[dest] = "fieldaddr";
                continue;
            }
            return null;
        }

        if (statements.Count == 0 || stack != 0 || saved.Count != 0 || shadowSpills.Count != 0 || pendingBarriers.Count != 0) return null;
        if (method.MethodKind == MethodKind.Constructor && !classConstructor && (method.ContainingType.TypeKind != TypeKind.Struct ||
            method.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(f => !f.IsStatic && !contract.Fields.Any(w => w.Field == f.Name))))
            return null;
        return " { " + string.Join(' ', statements) + " }";
    }

    static string? ProveInstanceComparison(MethodContract contract, BasicBlock block, IMethodSymbol method, IAbiLowering abi)
    {
        var receiver = abi.Argument(0, false).Register;
        if (method.ReturnType.SpecialType != SpecialType.System_Boolean || contract.Calls.Length != 0 || contract.Fields.Length is 0 or > 2)
            return null;
        var ops = block.Instructions;
        if (ops.Length is < 3 or > 6 || !TypedReturn.IsReturn(ops[^1])) return null;

        // Pattern 1: movzx eax, byte ptr [rcx+disp]; xor al, 1 (or xor eax, 1); ret
        if (ops is [var loadBool, var invert, _] && contract.Fields is [{ Receiver: "this", Access: OpAccess.Read, Coalesced: false } boolAccess] &&
            boolAccess.Site == loadBool.IP && loadBool.MemoryBase == receiver && loadBool.MemoryIndex == Register.None && loadBool.SegmentPrefix == Register.None &&
            invert.Mnemonic == Mnemonic.Xor && invert.Op0Register is Register.AL or Register.EAX &&
            invert.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 && invert.GetImmediate(1) == 1)
        {
            var field = method.ContainingType.GetMembers(boolAccess.Field).OfType<IFieldSymbol>().SingleOrDefault();
            if (field?.Type.SpecialType == SpecialType.System_Boolean && !field.IsStatic &&
                MatchesReturnLoad(loadBool, field.Type) && StorageName(field, method, allowReadOnly: true) is string name)
                return " { return !" + name + "; }";
        }

        var setOp = ops[^2];
        if (setOp.OpCount != 1 || setOp.Op0Kind != OpKind.Register || setOp.Op0Register != Register.AL) return null;

        // Pattern 2: cmp [rcx+disp], imm/param; setcc al; ret
        if (ops is [var cmpOp, _, _] && cmpOp.Mnemonic == Mnemonic.Cmp && cmpOp.Op0Kind == OpKind.Memory &&
            cmpOp.MemoryBase == receiver && cmpOp.MemoryIndex == Register.None && cmpOp.SegmentPrefix == Register.None &&
            contract.Fields is [{ Receiver: "this", Access: OpAccess.Read, Coalesced: false } fAccess] && fAccess.Site == cmpOp.IP)
        {
            var field = method.ContainingType.GetMembers(fAccess.Field).OfType<IFieldSymbol>().SingleOrDefault();
            if (field == null || field.IsStatic || StorageName(field, method, allowReadOnly: true) is not string name) return null;
            return FormatComparison(name, field.Type, cmpOp, setOp.Mnemonic, method, abi);
        }

        // Pattern 3: mov reg, [rcx+disp]; cmp reg, imm (or test reg, reg); setcc al; ret
        if (ops is [var loadField, var cmpReg, _, _] && loadField.Op1Kind == OpKind.Memory &&
            loadField.MemoryBase == receiver && loadField.MemoryIndex == Register.None && loadField.SegmentPrefix == Register.None &&
            contract.Fields is [{ Receiver: "this", Access: OpAccess.Read, Coalesced: false } loadedAccess] && loadedAccess.Site == loadField.IP)
        {
            var field = method.ContainingType.GetMembers(loadedAccess.Field).OfType<IFieldSymbol>().SingleOrDefault();
            if (field == null || field.IsStatic || StorageName(field, method, allowReadOnly: true) is not string name) return null;
            var (width, _, isFloat) = FieldLayout(field.Type);
            if (width == 0 || isFloat || loadField.MemorySize.GetSize() != width || loadField.Mnemonic != Mnemonic.Mov ||
                loadField.Op0Kind != OpKind.Register || cmpReg.Op0Register != loadField.Op0Register ||
                cmpReg.Op0Register.GetSize() != width) return null;
            if (cmpReg.Mnemonic == Mnemonic.Test && cmpReg.Op0Kind == OpKind.Register && cmpReg.Op1Kind == OpKind.Register &&
                cmpReg.Op0Register == cmpReg.Op1Register)
                return FormatZeroComparison(name, field.Type, setOp.Mnemonic);
            if (cmpReg.Mnemonic == Mnemonic.Cmp && cmpReg.Op0Kind == OpKind.Register &&
                (cmpReg.Op1Kind != OpKind.Register || cmpReg.Op1Register.GetFullRegister() != loadField.Op0Register.GetFullRegister()))
                return FormatComparison(name, field.Type, cmpReg, setOp.Mnemonic, method, abi);
        }

        // Pattern 4: mov reg, [rcx+disp1]; cmp [rcx+disp2], reg (or cmp reg, [rcx+disp2]); setcc al; ret
        if (ops is [var load1, var cmp2, _, _] && load1.Mnemonic == Mnemonic.Mov && load1.Op0Register.GetFullRegister() != receiver &&
            load1.Op0Kind == OpKind.Register && load1.Op1Kind == OpKind.Memory &&
            load1.MemoryBase == receiver && load1.MemoryIndex == Register.None && load1.SegmentPrefix == Register.None &&
            cmp2.Mnemonic == Mnemonic.Cmp && contract.Fields.Length == 2 &&
            contract.Fields[0] is { Receiver: "this", Access: OpAccess.Read, Coalesced: false } fa && fa.Site == load1.IP &&
            contract.Fields[1] is { Receiver: "this", Access: OpAccess.Read, Coalesced: false } fb && fb.Site == cmp2.IP)
        {
            var f1 = method.ContainingType.GetMembers(fa.Field).OfType<IFieldSymbol>().SingleOrDefault();
            var f2 = method.ContainingType.GetMembers(fb.Field).OfType<IFieldSymbol>().SingleOrDefault();
            if (f1 == null || f2 == null || f1.IsStatic || f2.IsStatic || !SymbolEqualityComparer.Default.Equals(f1.Type, f2.Type)) return null;
            if (f1.Type.IsReferenceType && TypedReturn.HasOverloadedEquality(f1.Type)) return null;
            var (width, signed, isFloat) = FieldLayout(f1.Type);
            if (width == 0 || isFloat || load1.MemorySize.GetSize() != width || cmp2.MemorySize.GetSize() != width) return null;
            if (StorageName(f1, method, allowReadOnly: true) is not string name1 || StorageName(f2, method, allowReadOnly: true) is not string name2) return null;
            string? opText = ComparisonOperator(setOp.Mnemonic, signed, f1.Type.IsReferenceType || f1.Type.SpecialType == SpecialType.System_Boolean);
            if (opText == null) return null;
            if (cmp2.Op0Kind == OpKind.Memory && cmp2.Op1Kind == OpKind.Register && cmp2.Op1Register == load1.Op0Register &&
                cmp2.MemoryBase == receiver && cmp2.MemoryIndex == Register.None && cmp2.SegmentPrefix == Register.None)
                return " { return " + name2 + " " + opText + " " + name1 + "; }";
            if (cmp2.Op1Kind == OpKind.Memory && cmp2.Op0Kind == OpKind.Register && cmp2.Op0Register == load1.Op0Register &&
                cmp2.MemoryBase == receiver && cmp2.MemoryIndex == Register.None && cmp2.SegmentPrefix == Register.None)
                return " { return " + name1 + " " + opText + " " + name2 + "; }";
        }

        // Pattern 5: IEEE-754 NaN-safe float/double field comparison (comiss/comisd + seta/setae)
        if (ops is [var fload, var fconst, var comi, _, _] && setOp.Mnemonic is Mnemonic.Seta or Mnemonic.Setae &&
            contract.Fields is [{ Receiver: "this", Access: OpAccess.Read, Coalesced: false } fFloat] &&
            (fFloat.Site == fload.IP || fFloat.Site == fconst.IP))
        {
            var fieldOp = fFloat.Site == fload.IP ? fload : fconst;
            var constOp = fFloat.Site == fload.IP ? fconst : fload;
            var field = method.ContainingType.GetMembers(fFloat.Field).OfType<IFieldSymbol>().SingleOrDefault();
            if (field == null || field.IsStatic || field.Type.SpecialType is not (SpecialType.System_Single or SpecialType.System_Double)) return null;
            bool isSingle = field.Type.SpecialType == SpecialType.System_Single;
            if (fieldOp.Mnemonic != (isSingle ? Mnemonic.Movss : Mnemonic.Movsd) || fieldOp.Op0Kind != OpKind.Register ||
                fieldOp.Op1Kind != OpKind.Memory || fieldOp.MemoryBase != receiver || fieldOp.MemoryIndex != Register.None || fieldOp.SegmentPrefix != Register.None)
                return null;
            if (comi.Mnemonic != (isSingle ? Mnemonic.Comiss : Mnemonic.Comisd) || comi.Op0Kind != OpKind.Register || comi.Op1Kind != OpKind.Register)
                return null;
            string? constText = null;
            if (constOp.Mnemonic is Mnemonic.Xorps or Mnemonic.Xorpd && constOp.Op0Kind == OpKind.Register && constOp.Op1Kind == OpKind.Register && constOp.Op0Register == constOp.Op1Register)
                constText = isSingle ? "0f" : "0d";
            else if (constOp.Mnemonic == (isSingle ? Mnemonic.Movss : Mnemonic.Movsd) && constOp.Op0Kind == OpKind.Register && constOp.IsIPRelativeMemoryOperand &&
                contract.Literals.SingleOrDefault(l => l.Site == constOp.IP) is { } lit)
                constText = FiniteScalar(field.Type, lit.Text);
            if (constText == null || StorageName(field, method, allowReadOnly: true) is not string name) return null;
            var fieldReg = fieldOp.Op0Register;
            var constReg = constOp.Op0Register;
            if (fieldReg == constReg) return null;
            if (comi.Op0Register == fieldReg && comi.Op1Register == constReg)
                return " { return " + name + (setOp.Mnemonic == Mnemonic.Seta ? " > " : " >= ") + constText + "; }";
            if (comi.Op0Register == constReg && comi.Op1Register == fieldReg)
                return " { return " + name + (setOp.Mnemonic == Mnemonic.Seta ? " < " : " <= ") + constText + "; }";
        }

        return null;
    }

    static string? FormatZeroComparison(string name, ITypeSymbol type, Mnemonic setcc)
    {
        if (setcc is not (Mnemonic.Sete or Mnemonic.Setne)) return null;
        if (type.SpecialType == SpecialType.System_Boolean)
            return setcc == Mnemonic.Sete ? " { return !" + name + "; }" : " { return " + name + "; }";
        if (type.IsReferenceType)
        {
            if (TypedReturn.HasOverloadedEquality(type))
                return setcc == Mnemonic.Sete ? " { return " + name + " is null; }" : " { return " + name + " is not null; }";
            return setcc == Mnemonic.Sete ? " { return " + name + " == null; }" : " { return " + name + " != null; }";
        }
        if (TypedReturn.FormatConstant(type, 0) is string zero)
            return " { return " + name + (setcc == Mnemonic.Sete ? " == " : " != ") + zero + "; }";
        return null;
    }

    static string? FormatComparison(string name, ITypeSymbol type, Instruction cmpOp, Mnemonic setcc, IMethodSymbol method, IAbiLowering abi)
    {
        var (width, signed, isFloat) = FieldLayout(type);
        if (width == 0 || isFloat) return null;
        if (cmpOp.Op0Kind == OpKind.Memory && cmpOp.MemorySize.GetSize() != width) return null;

        if (cmpOp.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate8to16 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)
        {
            ulong imm = cmpOp.GetImmediate(1);
            if (imm == 0 && (type.SpecialType == SpecialType.System_Boolean || type.IsReferenceType))
                return FormatZeroComparison(name, type, setcc);
            if (type.IsReferenceType || type.SpecialType == SpecialType.System_Boolean) return null;
            string? opText = ComparisonOperator(setcc, signed, equalityOnly: false);
            if (opText == null || TypedReturn.FormatConstant(type, imm) is not string literal) return null;
            return " { return " + name + " " + opText + " " + literal + "; }";
        }

        if (cmpOp.Op1Kind == OpKind.Register)
        {
            Dictionary<Register, string> origins = [];
            if (cmpOp.Op1Register.GetSize() != width || cmpOp.Op1Register is Register.AH or Register.BH or Register.CH or Register.DH ||
                !SeedParameterRegisters(method, origins, abi) ||
                !origins.TryGetValue(cmpOp.Op1Register.GetFullRegister(), out var origin) ||
                !origin.StartsWith("arg", StringComparison.Ordinal) || !int.TryParse(origin.AsSpan(3), out int paramIdx)) return null;
            var p = method.Parameters[paramIdx];
            if (p.RefKind != RefKind.None || !SymbolEqualityComparer.Default.Equals(p.Type, type)) return null;
            if (type.IsReferenceType && TypedReturn.HasOverloadedEquality(type)) return null;
            string? opText = ComparisonOperator(setcc, signed, equalityOnly: type.IsReferenceType || type.SpecialType == SpecialType.System_Boolean);
            if (opText == null) return null;
            return " { return " + name + " " + opText + " @" + p.Name + "; }";
        }

        return null;
    }

    static string? ComparisonOperator(Mnemonic setcc, bool signed, bool equalityOnly) => setcc switch
    {
        Mnemonic.Sete => "==",
        Mnemonic.Setne => "!=",
        Mnemonic.Setl when !equalityOnly && signed => "<",
        Mnemonic.Setle when !equalityOnly && signed => "<=",
        Mnemonic.Setg when !equalityOnly && signed => ">",
        Mnemonic.Setge when !equalityOnly && signed => ">=",
        Mnemonic.Setb when !equalityOnly && !signed => "<",
        Mnemonic.Setbe when !equalityOnly && !signed => "<=",
        Mnemonic.Seta when !equalityOnly && !signed => ">",
        Mnemonic.Setae when !equalityOnly && !signed => ">=",
        _ => null
    };

    static string? ProveStaticAccess(MethodContract contract, IMethodSymbol method, ulong staticFieldsOffset, Func<INamedTypeSymbol, ulong, IFieldSymbol?> staticFieldAt, RuntimeTypes runtime, IAbiLowering abi)
    {
        bool initializer = method.MethodKind == MethodKind.StaticConstructor;
        if (!initializer && method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet)) return null;
        if (contract.Blocks.Length is 0 or > 5) return null;

        var format = SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None);
        string ownerName = method.ContainingType.ToDisplayString(format).Replace("global::", "", StringComparison.Ordinal);
        var blocksByStart = contract.Blocks.ToDictionary(b => b.Start);
        var callsBySite = contract.Calls.ToDictionary(c => c.Site);
        HashSet<ulong> visited = [];

        if (!blocksByStart.TryGetValue(contract.Entry, out var cur)) return null;
        visited.Add(cur.Start);

        long stack = 0;
        Stack<(Register Register, long Depth)> saved = [];
        Dictionary<long, Register> shadowSpills = [];
        Dictionary<Register, string> regOrigin = [];
        if (!SeedParameterRegisters(method, regOrigin, abi)) return null;

        bool ConsumePrologue(Instruction op)
        {
            if (op.Mnemonic == Mnemonic.Nop) return true;
            if (op.Mnemonic == Mnemonic.Push && op.Op0Kind == OpKind.Register && TypedReturn.IsNonvolatile(abi, op.Op0Register))
            { stack += 8; saved.Push((op.Op0Register, stack)); return true; }
            if (op.Op0Register == Register.RSP && op.Mnemonic == Mnemonic.Sub && op.Op1Kind is OpKind.Immediate8to64 or OpKind.Immediate32to64)
            {
                long delta = unchecked((long)op.GetImmediate(1));
                if (delta <= 0 || delta > 128) return false;
                stack += delta;
                return true;
            }
            if (op.Code == Code.Mov_rm64_r64 && op.Op0Kind == OpKind.Memory && op.MemoryBase == Register.RSP &&
                op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None && TypedReturn.IsNonvolatile(abi, op.Op1Register))
            {
                long slot = unchecked((long)op.MemoryDisplacement64) - stack;
                return slot >= 8 && slot <= 0x28 && shadowSpills.TryAdd(slot, op.Op1Register);
            }
            if (op.Mnemonic is Mnemonic.Mov or Mnemonic.Movaps or Mnemonic.Movss or Mnemonic.Movsd &&
                op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Register)
            {
                if (!IsFullCopy(op)) return false;
                var src = op.Op1Register.GetFullRegister();
                if (regOrigin.TryGetValue(src, out var origin)) regOrigin[op.Op0Register.GetFullRegister()] = origin;
                else regOrigin.Remove(op.Op0Register.GetFullRegister());
                return true;
            }
            return false;
        }

        // Skip optional 1-time il2cpp_metadata_init guard + optional il2cpp_runtime_class_init guard.
        for (int guardPass = 0; guardPass < 2; guardPass++)
        {
            if (cur.Edges.Length != 2 || cur.Instructions.Length < 2) break;
            var branch = cur.Instructions[^1];
            var cmp = cur.Instructions[^2];
            if (branch.Mnemonic != Mnemonic.Jne) break;
            ulong skipTarget = branch.NearBranchTarget;
            ulong initTarget = branch.NextIP;
            if (!blocksByStart.TryGetValue(initTarget, out var initBlock) || !blocksByStart.TryGetValue(skipTarget, out var nextBlock)) return null;
            if (initBlock.Edges is not [{ Target: ulong afterInit }] || afterInit != skipTarget) return null;

            bool isMetaInit = cmp.Code == Code.Cmp_rm8_imm8 && cmp.IsIPRelativeMemoryOperand && cmp.Immediate8 == 0 &&
                initBlock.Instructions.Any(i => i.FlowControl == FlowControl.Call && callsBySite.TryGetValue(i.IP, out var c) && c.IsRuntimeHelper && TypedReturn.IsMetadataInitHelper(c.RuntimeHelper)) &&
                initBlock.Instructions.All(i =>
                    (i.Code == Code.Lea_r64_m && i.IsIPRelativeMemoryOperand && runtime.Slot(i.IPRelativeMemoryAddress) is { Kind: 1 } s && s.Value == ownerName) ||
                    (i.FlowControl == FlowControl.Call && callsBySite.TryGetValue(i.IP, out var c) && c.IsRuntimeHelper && TypedReturn.IsMetadataInitHelper(c.RuntimeHelper)) ||
                    (i.Code == Code.Mov_rm8_imm8 && i.IsIPRelativeMemoryOperand && i.IPRelativeMemoryAddress == cmp.IPRelativeMemoryAddress && i.Immediate8 == 1) ||
                    i.Mnemonic == Mnemonic.Nop);

            bool isClassInit = !isMetaInit && cmp.Mnemonic == Mnemonic.Cmp && cmp.Op0Kind == OpKind.Memory && cmp.Op1Kind is OpKind.Immediate8to32 or OpKind.Immediate32 && cmp.GetImmediate(1) == 0 &&
                initBlock.Instructions is [{ FlowControl: FlowControl.Call } initCall] &&
                callsBySite.TryGetValue(initCall.IP, out var ci) && ci.IsRuntimeHelper && TypedReturn.IsClassInitHelper(ci.RuntimeHelper);

            if (!isMetaInit && !isClassInit) return null;

            for (int i = 0; i < cur.Instructions.Length - 2; i++)
            {
                var op = cur.Instructions[i];
                if (ConsumePrologue(op)) continue;
                if (isClassInit && op.Code == Code.Mov_r64_rm64 && op.IsIPRelativeMemoryOperand && runtime.Slot(op.IPRelativeMemoryAddress) is { Kind: 1 } s && s.Value == ownerName)
                {
                    regOrigin[op.Op0Register.GetFullRegister()] = "type:" + ownerName;
                    continue;
                }
                return null;
            }
            ClobberVolatiles(regOrigin, abi);
            visited.Add(initBlock.Start);
            visited.Add(nextBlock.Start);
            cur = nextBlock;
        }

        if (visited.Count != contract.Blocks.Length) return null;

        var bodyOps = cur.Instructions;
        if (bodyOps.Length == 0) return null;
        var lastOp = bodyOps[^1];
        bool tailBarrier = callsBySite.TryGetValue(lastOp.IP, out var tailCall) && tailCall.IsRuntimeHelper &&
            TypedReturn.IsWriteBarrierHelper(tailCall.RuntimeHelper) && lastOp.FlowControl == FlowControl.UnconditionalBranch &&
            cur.Edges is [{ Kind: "tail call" }];
        if (!TypedReturn.IsReturn(lastOp) && !tailBarrier) return null;

        string? returnExpr = null;
        List<string> writes = [];
        int pendingBarriers = 0;
        string? optionalBarrier = null;

        foreach (var op in bodyOps)
        {
            if (op.Mnemonic == Mnemonic.Nop) continue;
            if (TypedReturn.IsReturn(op))
            {
                if (op.IP != lastOp.IP) return null;
                continue;
            }
            if (callsBySite.TryGetValue(op.IP, out var call))
            {
                if (!call.IsRuntimeHelper || !TypedReturn.IsWriteBarrierHelper(call.RuntimeHelper)) return null;
                if (optionalBarrier != null && call.RuntimeHelper == $"helper il2cpp_gc_wbarrier_mark(static.{optionalBarrier})")
                    optionalBarrier = null;
                else if (pendingBarriers > 0) pendingBarriers--;
                else return null;
                if (op.FlowControl == FlowControl.UnconditionalBranch)
                {
                    if (!tailBarrier || stack != 0 || saved.Count != 0 || shadowSpills.Count != 0) return null;
                    continue;
                }
                if (op.FlowControl != FlowControl.Call) return null;
                ClobberVolatiles(regOrigin, abi);
                continue;
            }
            if (op.Op0Register == Register.RSP && op.Mnemonic == Mnemonic.Add && op.Op1Kind is OpKind.Immediate8to64 or OpKind.Immediate32to64)
            {
                long delta = unchecked((long)op.GetImmediate(1));
                if (delta <= 0 || delta > stack) return null;
                stack -= delta;
                continue;
            }
            if (op.Mnemonic == Mnemonic.Pop && op.Op0Kind == OpKind.Register && saved.TryPeek(out var popEntry) && popEntry == (op.Op0Register, stack))
            {
                stack -= 8;
                saved.Pop();
                continue;
            }
            if (op.Code == Code.Mov_r64_rm64 && op.Op1Kind == OpKind.Memory && op.MemoryBase == Register.RSP &&
                op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None && TypedReturn.IsNonvolatile(abi, op.Op0Register))
            {
                long slot = unchecked((long)op.MemoryDisplacement64) - stack;
                if (!shadowSpills.Remove(slot, out var spilled) || spilled != op.Op0Register) return null;
                continue;
            }
            if (op.Op0Kind == OpKind.Register && (op.Op0Register.GetSize() < 4 || returnExpr != null)) return null;
            if (ConsumePrologue(op)) continue;
            if (initializer && op.Code == Code.Mov_r64_rm64 && op.IsIPRelativeMemoryOperand && op.SegmentPrefix == Register.None &&
                runtime.Slot(op.IPRelativeMemoryAddress) is { Kind: 5 } literal)
            {
                regOrigin[op.Op0Register.GetFullRegister()] = "string:" + literal.Value;
                continue;
            }

            if (op.Code == Code.Mov_r64_rm64 && op.IsIPRelativeMemoryOperand && op.SegmentPrefix == Register.None &&
                runtime.Slot(op.IPRelativeMemoryAddress) is { Kind: 1 } typeSlot && typeSlot.Value == ownerName)
            {
                regOrigin[op.Op0Register.GetFullRegister()] = "type:" + ownerName;
                continue;
            }
            if (op.Code == Code.Mov_r64_rm64 && op.Op1Kind == OpKind.Memory && op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None &&
                op.MemoryDisplacement64 == staticFieldsOffset && regOrigin.GetValueOrDefault(op.MemoryBase.GetFullRegister()) == "type:" + ownerName)
            {
                regOrigin[op.Op0Register.GetFullRegister()] = "static:" + ownerName;
                continue;
            }
            if (op.Code == Code.Lea_r64_m && op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Memory &&
                op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None &&
                regOrigin.GetValueOrDefault(op.MemoryBase.GetFullRegister()) == "static:" + ownerName)
            {
                regOrigin[op.Op0Register.GetFullRegister()] = "staticaddr:" + op.MemoryDisplacement64.ToString(CultureInfo.InvariantCulture);
                continue;
            }
            if (Amd64.FieldOffset(op) is ulong offset &&
                regOrigin.GetValueOrDefault(op.Op0Register.GetFullRegister()) == "static:" + ownerName)
            {
                regOrigin[op.Op0Register.GetFullRegister()] = "staticaddr:" + offset.ToString(CultureInfo.InvariantCulture);
                continue;
            }
            if (op.Op1Kind == OpKind.Memory && op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None &&
                regOrigin.GetValueOrDefault(op.MemoryBase.GetFullRegister()) == "static:" + ownerName &&
                returnExpr == null && writes.Count == 0 && !method.ReturnsVoid)
            {
                var field = staticFieldAt(method.ContainingType, op.MemoryDisplacement64);
                if (field == null || !field.IsStatic || !SymbolEqualityComparer.Default.Equals(method.ReturnType, field.Type)) return null;
                if (!MatchesReturnLoad(op, field.Type) || StorageName(field, method, allowReadOnly: true) is not string name) return null;
                returnExpr = name;
                continue;
            }
            if (op.Op0Kind == OpKind.Memory && op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None &&
                op.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd &&
                method.ReturnsVoid && !method.Parameters.Any(p => p.RefKind == RefKind.Out) && (initializer || writes.Count == 0) && returnExpr == null)
            {
                string? baseOrigin = regOrigin.GetValueOrDefault(op.MemoryBase.GetFullRegister());
                ulong? fieldOffset = null;
                if (baseOrigin == "static:" + ownerName) fieldOffset = op.MemoryDisplacement64;
                else if (baseOrigin != null && baseOrigin.StartsWith("staticaddr:", StringComparison.Ordinal) && op.MemoryDisplacement64 == 0 &&
                    ulong.TryParse(baseOrigin.AsSpan(11), CultureInfo.InvariantCulture, out ulong addrOff))
                    fieldOffset = addrOff;
                if (fieldOffset is not ulong disp) return null;
                var field = staticFieldAt(method.ContainingType, disp);
                if (field == null || !field.IsStatic) return null;
                if (!MatchesStore(op, field.Type)) return null;
                if (StorageName(field, method, allowReadOnly: initializer) is not string name) return null;
                string? rhs = ResolveWriteValue(op, field.Type, method, regOrigin);
                if (rhs == null) return null;
                optionalBarrier = field.Type.IsReferenceType && rhs == "null" ? field.Name : null;
                if (field.Type.IsReferenceType && rhs != "null") pendingBarriers++;
                writes.Add(name + " = " + rhs + ";");
                continue;
            }
            if (op.Mnemonic is Mnemonic.Xor or Mnemonic.Xorps or Mnemonic.Xorpd && op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Register && op.Op0Register == op.Op1Register)
            {
                regOrigin[op.Op0Register.GetFullRegister()] = "zero";
                continue;
            }
            if (op.Mnemonic == Mnemonic.Mov && op.Op0Kind == OpKind.Register &&
                op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate64 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)
            {
                regOrigin[op.Op0Register.GetFullRegister()] = "imm:" + op.GetImmediate(1).ToString(CultureInfo.InvariantCulture);
                continue;
            }
            return null;
        }

        if (stack != 0 || saved.Count != 0 || shadowSpills.Count != 0 || pendingBarriers != 0) return null;
        if (returnExpr != null) return " { return " + returnExpr + "; }";
        if (writes.Count != 0) return " { " + string.Join(' ', writes) + " }";
        return null;
    }

    internal static bool SeedParameterRegisters(IMethodSymbol method, Dictionary<Register, string> origins, IAbiLowering abi)
    {
        var cursor = new AbiCursor(abi);
        if (!method.IsStatic) origins[cursor.Next(ParamClass.Integer).Location.Register] = "this";
        foreach (var p in method.Parameters)
        {
            var layout = FieldLayout(p.Type);
            if (p.RefKind == RefKind.None && layout.Width == 0) return false;
            var slot = cursor.Next(p.RefKind == RefKind.None && layout.IsFloat ? ParamClass.Float : ParamClass.Integer);
            if (p.RefKind == RefKind.None && slot.Location.Register != Register.None)
                origins[slot.Location.Register.GetFullRegister()] = "arg" + p.Ordinal;
        }
        return true;
    }

    static void ClobberVolatiles(Dictionary<Register, string> origins, IAbiLowering abi)
    {
        foreach (var reg in origins.Keys.Where(r => !TypedReturn.IsNonvolatile(abi, r)).ToArray())
            origins.Remove(reg);
    }

    internal static bool IsFullCopy(Instruction op) =>
        op.Mnemonic == Mnemonic.Mov && op.Op0Register.GetSize() == 8 || op.Mnemonic == Mnemonic.Movaps;

    internal static bool MatchesStore(Instruction op, ITypeSymbol type) =>
        op.Op0Kind == OpKind.Memory && op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None &&
        op.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd &&
        op.Op1Register is not (Register.AH or Register.BH or Register.CH or Register.DH) &&
        FieldLayout(type).Width is > 0 and var width && op.MemorySize.GetSize() == width;

    internal static string? FiniteScalar(ITypeSymbol type, string text) => type.SpecialType switch
    {
        SpecialType.System_Single when text.EndsWith('f') &&
            float.TryParse(text.AsSpan()[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out float f) && float.IsFinite(f) => text,
        SpecialType.System_Double when text.EndsWith('d') &&
            double.TryParse(text.AsSpan()[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) => text,
        _ => null
    };

    static string? FormatKnownValue(string value, ITypeSymbol fieldType, IMethodSymbol method)
    {
        if (value.StartsWith("arg", StringComparison.Ordinal) && int.TryParse(value.AsSpan(3), out int idx) &&
            (uint)idx < method.Parameters.Length && method.Parameters[idx].RefKind == RefKind.None &&
            TypedReturn.IsAssignableReference(method.Parameters[idx].Type, fieldType))
            return "@" + method.Parameters[idx].Name;
        if (fieldType.SpecialType is SpecialType.System_Single or SpecialType.System_Double) return FiniteScalar(fieldType, value);
        if (fieldType.SpecialType == SpecialType.System_Boolean && value is "true" or "false") return value;
        if (fieldType.IsReferenceType && value == "null") return "null";
        if (long.TryParse(value, CultureInfo.InvariantCulture, out long signedVal))
            return TypedReturn.FormatConstant(fieldType, unchecked((ulong)signedVal));
        return null;
    }

    internal static string? ResolveWriteValue(Instruction op, ITypeSymbol fieldType, IMethodSymbol method, Dictionary<Register, string> regOrigin)
    {
        if (op.Op1Kind == OpKind.Register && regOrigin.TryGetValue(op.Op1Register.GetFullRegister(), out var origin))
        {
            if (origin.StartsWith("arg", StringComparison.Ordinal) && int.TryParse(origin.AsSpan(3), out int idx) &&
                (uint)idx < method.Parameters.Length && method.Parameters[idx].RefKind == RefKind.None &&
                TypedReturn.IsAssignableReference(method.Parameters[idx].Type, fieldType))
                return "@" + method.Parameters[idx].Name;
            if (origin == "zero")
            {
                if (fieldType.IsReferenceType) return "null";
                if (fieldType.SpecialType == SpecialType.System_Single) return "0f";
                if (fieldType.SpecialType == SpecialType.System_Double) return "0d";
                return TypedReturn.FormatConstant(fieldType, 0);
            }
            if (origin.StartsWith("string:", StringComparison.Ordinal) && fieldType.SpecialType == SpecialType.System_String)
                return SymbolDisplay.FormatLiteral(origin[7..], true);
            if (origin.StartsWith("scalar:", StringComparison.Ordinal))
                return FiniteScalar(fieldType, origin[7..]);
            if (origin.StartsWith("imm:", StringComparison.Ordinal) && ulong.TryParse(origin.AsSpan(4), CultureInfo.InvariantCulture, out ulong immBits))
            {
                if (fieldType.IsReferenceType) return immBits == 0 ? "null" : null;
                if (fieldType.SpecialType == SpecialType.System_Single)
                {
                    float f = BitConverter.Int32BitsToSingle(unchecked((int)immBits));
                    return float.IsFinite(f) ? ScalarReturn.Expression("System.Single", f) : null;
                }
                if (fieldType.SpecialType == SpecialType.System_Double)
                {
                    double d = BitConverter.Int64BitsToDouble(unchecked((long)immBits));
                    return double.IsFinite(d) ? ScalarReturn.Expression("System.Double", d) : null;
                }
                return TypedReturn.FormatConstant(fieldType, immBits);
            }
        }

        if (op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)
        {
            ulong bits = op.GetImmediate(1);
            if (fieldType.IsReferenceType) return bits == 0 ? "null" : null;
            if (fieldType.SpecialType == SpecialType.System_Single && op.MemorySize.GetSize() == 4)
            {
                float f = BitConverter.Int32BitsToSingle(unchecked((int)bits));
                return float.IsFinite(f) ? ScalarReturn.Expression("System.Single", f) : null;
            }
            return TypedReturn.FormatConstant(fieldType, bits);
        }


        return null;
    }
}

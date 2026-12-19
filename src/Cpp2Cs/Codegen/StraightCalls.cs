using System.Globalization;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class StraightCalls
{
    sealed record TrackedValue(string Expr, ITypeSymbol? Type, string Kind);

    public static string? Prove(MethodContract contract, IMethodSymbol owner, Func<string, IMethodSymbol?> resolve)
    {
        if (owner.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.ExplicitInterfaceImplementation) ||
            owner.Parameters.Any(p => p.RefKind == RefKind.Out))
            return null;

        var nonBarrierCalls = contract.Calls.Where(c => !(c.IsRuntimeHelper && TypedReturn.IsWriteBarrierHelper(c.RuntimeHelper))).ToArray();
        if (nonBarrierCalls.Length is 0 or > 3) return null;

        if (!Linearize(contract, out var ops, out var nullTrapBranches, out var nullTrapSites, out bool endsWithTailCall) || ops.Length > 40)
            return null;

        foreach (var unknown in contract.Unknowns)
        {
            if (unknown.Reason == "return value") continue;
            if (unknown.Reason == "identify the cold fault" && nullTrapSites.Contains(unknown.Site)) continue;
            if (unknown.Reason == "unresolved native effect" && ops.Any(o => o.IP == unknown.Site && o.Mnemonic is Mnemonic.Xorps or Mnemonic.Xorpd or Mnemonic.Movaps))
                continue;
            return null;
        }

        var sites = contract.Calls.ToDictionary(c => c.Site);
        var fieldsBySite = contract.Fields.ToLookup(f => f.Site);
        var literalsBySite = contract.Literals.ToDictionary(l => l.Site);
        var usagesBySite = contract.Usages.ToDictionary(u => u.Site);

        Dictionary<string, (string Source, ITypeSymbol Type)> results = [];
        Dictionary<Register, TrackedValue> regValues = [];
        SeedInitialRegisters(owner, regValues);

        List<string> statements = [];
        long stack = 0;
        Stack<(Register Register, long Depth)> saved = [];
        Dictionary<long, Register> shadowSpills = [];
        HashSet<string> pendingNullChecks = new(StringComparer.Ordinal);
        int pendingBarriers = 0;
        string? result = null;
        bool returned = false;

        string? Expression(FrameValue value, ITypeSymbol type)
        {
            if (results.TryGetValue(value.Origin, out var local) && TypedReturn.IsAssignableReference(local.Type, type))
                return local.Source;
            if (value.Origin == "this" && !owner.IsStatic && TypedReturn.IsAssignableReference(owner.ContainingType, type))
                return "this";
            string origin = value.Kind == "parameter" ? value.Text : value.Origin;
            if (origin.StartsWith("arg", StringComparison.Ordinal) && int.TryParse(origin.AsSpan(3), out int pos) &&
                (uint)pos < owner.Parameters.Length && owner.Parameters[pos].RefKind == RefKind.None &&
                TypedReturn.IsAssignableReference(owner.Parameters[pos].Type, type))
                return Declarations.Id(owner.Parameters[pos].Name);
            if (value.Origin.StartsWith("field:", StringComparison.Ordinal) &&
                results.TryGetValue(value.Origin, out var fieldVal) &&
                TypedReturn.IsAssignableReference(fieldVal.Type, type))
                return fieldVal.Source;
            return value.Kind switch
            {
                "integer" when type.IsReferenceType && value.Bits == 0 => "(" + Declarations.Type(type) + ")null",
                "integer" => TypedReturn.FormatConstant(type, value.Bits),
                "usage" when type.SpecialType == SpecialType.System_String &&
                    contract.Usages.Any(u => u.Usage.Kind == 5 && (ulong)u.Usage.Index == value.Bits && u.Usage.Value == value.Text) =>
                    SymbolDisplay.FormatLiteral(value.Text, true),
                "scalar" when (type.SpecialType == SpecialType.System_Single && value.Text.EndsWith('f')) ||
                    (type.SpecialType == SpecialType.System_Double && value.Text.EndsWith('d')) => value.Text,
                _ => null
            };
        }

        string? RegExpression(Register reg, ITypeSymbol type)
        {
            if (!regValues.TryGetValue(reg.GetFullRegister(), out var tv)) return null;
            if (tv.Kind == "expr" && tv.Type != null && TypedReturn.IsAssignableReference(tv.Type, type))
                return tv.Expr;
            if (tv.Kind == "zero")
            {
                if (type.IsReferenceType) return "(" + Declarations.Type(type) + ")null";
                if (type.SpecialType == SpecialType.System_Single) return "0f";
                if (type.SpecialType == SpecialType.System_Double) return "0d";
                return TypedReturn.FormatConstant(type, 0);
            }
            if (tv.Kind == "imm" && ulong.TryParse(tv.Expr, CultureInfo.InvariantCulture, out ulong bits))
            {
                if (type.IsReferenceType && bits == 0) return "(" + Declarations.Type(type) + ")null";
                if (type.SpecialType == SpecialType.System_Single)
                {
                    float f = BitConverter.Int32BitsToSingle(unchecked((int)bits));
                    return float.IsFinite(f) ? ScalarReturn.Expression("System.Single", f) : null;
                }
                return TypedReturn.FormatConstant(type, bits);
            }
            if (tv.Kind == "scalar")
            {
                if (type.SpecialType == SpecialType.System_Single && tv.Expr.EndsWith('f')) return tv.Expr;
                if (type.SpecialType == SpecialType.System_Double && tv.Expr.EndsWith('d')) return tv.Expr;
            }
            if (tv.Kind == "string" && type.SpecialType == SpecialType.System_String)
                return SymbolDisplay.FormatLiteral(tv.Expr, true);
            return null;
        }

        for (int idx = 0; idx < ops.Length; idx++)
        {
            var op = ops[idx];
            if (op.SegmentPrefix != Register.None) return null;
            if (op.Mnemonic == Mnemonic.Nop) continue;
            if (TypedReturn.IsReturn(op))
            {
                if (idx != ops.Length - 1 || endsWithTailCall) return null;
                break;
            }

            // Null-trap guard pair: (test reg, reg | cmp reg, 0) followed by je nullTrap
            if (idx + 1 < ops.Length && nullTrapBranches.Contains(ops[idx + 1].IP))
            {
                Register tested = Register.None;
                if (op.Mnemonic == Mnemonic.Test && op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Register && op.Op0Register == op.Op1Register)
                    tested = op.Op0Register.GetFullRegister();
                else if (op.Mnemonic == Mnemonic.Cmp && op.Op0Kind == OpKind.Register && op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to64 or OpKind.Immediate32 && op.GetImmediate(1) == 0)
                    tested = op.Op0Register.GetFullRegister();
                else return null;

                if (op.Op0Register.GetSize() != 8 || !regValues.TryGetValue(tested, out var testedVal) || testedVal.Kind != "expr" || testedVal.Type == null || !testedVal.Type.IsReferenceType || testedVal.Expr == "this")
                    return null;
                pendingNullChecks.Add(testedVal.Expr);
                idx++; // consume the je nullTrap branch too
                continue;
            }
            if (nullTrapBranches.Contains(op.IP)) return null;

            // Prologue / Epilogue
            if (op.Mnemonic == Mnemonic.Push && op.Op0Kind == OpKind.Register && TypedReturn.IsNonvolatile(op.Op0Register))
            { stack += 8; saved.Push((op.Op0Register, stack)); continue; }
            if (op.Mnemonic == Mnemonic.Pop && op.Op0Kind == OpKind.Register && saved.TryPeek(out var popEntry) && popEntry == (op.Op0Register, stack))
            { stack -= 8; saved.Pop(); continue; }
            if (op.Op0Register == Register.RSP && op.Mnemonic is Mnemonic.Add or Mnemonic.Sub && op.Op1Kind is OpKind.Immediate8to64 or OpKind.Immediate32to64)
            {
                long size = unchecked((long)op.GetImmediate(1));
                if (size <= 0 || size > 4096) return null;
                stack += op.Mnemonic == Mnemonic.Sub ? size : -size;
                if (stack < 0) return null;
                continue;
            }
            if (op.Code == Code.Mov_rm64_r64 && op.Op0Kind == OpKind.Memory && op.MemoryBase == Register.RSP &&
                op.MemoryIndex == Register.None && TypedReturn.IsNonvolatile(op.Op1Register))
            {
                long slot = unchecked((long)op.MemoryDisplacement64) - stack;
                if (slot < 8 || slot > 0x28 || !shadowSpills.TryAdd(slot, op.Op1Register)) return null;
                continue;
            }
            if (op.Code == Code.Mov_r64_rm64 && op.Op1Kind == OpKind.Memory && op.MemoryBase == Register.RSP &&
                op.MemoryIndex == Register.None && TypedReturn.IsNonvolatile(op.Op0Register))
            {
                long slot = unchecked((long)op.MemoryDisplacement64) - stack;
                if (!shadowSpills.Remove(slot, out var spilled) || spilled != op.Op0Register) return null;
                continue;
            }

            // Call or tail call
            if (sites.TryGetValue(op.IP, out var call))
            {
                if (result != null && IsField(result)) return null;
                bool isTail = idx == ops.Length - 1 && endsWithTailCall && op.FlowControl == FlowControl.UnconditionalBranch;
                if (!isTail && op.FlowControl != FlowControl.Call) return null;

                if (call.IsRuntimeHelper && TypedReturn.IsWriteBarrierHelper(call.RuntimeHelper))
                {
                    if (pendingBarriers <= 0) return null;
                    pendingBarriers--;
                    if (isTail)
                    {
                        if (stack != 0 || saved.Count != 0 || shadowSpills.Count != 0) return null;
                        returned = true;
                        break;
                    }
                    ClobberVolatiles(regValues);
                    continue;
                }

                if (pendingBarriers != 0) return null;
                if (!isTail && stack == 0) return null;
                if (isTail && (stack != 0 || saved.Count != 0 || shadowSpills.Count != 0)) return null;

                if (call.Candidates is not [string signature] || call.Result is not { Indirect: false } ||
                    resolve(signature) is not { } callee || callee.IsGenericMethod ||
                    callee.RefKind != RefKind.None || callee.Parameters.Any(p => p.RefKind != RefKind.None))
                    return null;
                if ((callee.IsVirtual || callee.IsOverride) && !callee.IsSealed && !callee.ContainingType.IsSealed)
                    return null;
                if (callee.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove))
                    return null;

                int shift = callee.IsStatic ? 0 : 1;
                if (call.Arguments.Length != shift + callee.Parameters.Length) return null;

                string? receiver;
                bool isThisReceiver = false;
                if (callee.IsStatic)
                {
                    if (!TypedReturn.IsTypeAccessible(callee.ContainingType, owner.ContainingType)) return null;
                    receiver = Declarations.Type(callee.ContainingType);
                }
                else
                {
                    receiver = (call.Arguments[0].Value is { } target ? Expression(target, callee.ContainingType) : null) ??
                        RegExpression(Register.RCX, callee.ContainingType);
                    if (receiver == null) return null;
                    isThisReceiver = receiver == "this";
                    if (!isThisReceiver) pendingNullChecks.Remove(receiver);
                }

                if (!TypedReturn.IsMemberAccessible(callee, owner.ContainingType, isThisReceiver)) return null;
                if (isThisReceiver && !SymbolEqualityComparer.Default.Equals(owner.ContainingType, callee.ContainingType))
                {
                    string checkName = callee.AssociatedSymbol?.Name ?? callee.Name;
                    if (owner.ContainingType.GetMembers(checkName).Length != 0) return null;
                }

                // Resolve arguments
                Register[] argIntRegs = callee.IsStatic ? [Register.RCX, Register.RDX, Register.R8, Register.R9] : [Register.RDX, Register.R8, Register.R9];
                Register[] argFloatRegs = callee.IsStatic ? [Register.ZMM0, Register.ZMM1, Register.ZMM2, Register.ZMM3] : [Register.ZMM1, Register.ZMM2, Register.ZMM3];
                List<string> args = [];
                bool overloaded = callee.MethodKind == MethodKind.Ordinary &&
                    callee.ContainingType.GetMembers(callee.Name).OfType<IMethodSymbol>().Skip(1).Any();
                for (int i = 0; i < callee.Parameters.Length; i++)
                {
                    var pType = callee.Parameters[i].Type;
                    string? expr = call.Arguments[i + shift].Value is { } val ? Expression(val, pType) : null;
                    if (expr == null && i < argIntRegs.Length)
                    {
                        bool isFloat = pType.SpecialType is SpecialType.System_Single or SpecialType.System_Double;
                        expr = RegExpression(isFloat ? argFloatRegs[i] : argIntRegs[i], pType);
                    }
                    if (expr == null) return null;
                    args.Add(overloaded ? "(" + Declarations.Type(pType) + ")(" + expr + ")" : expr);
                }

                string? invocation = FormatInvocation(receiver, callee, args, owner.ContainingType, isThisReceiver);
                if (invocation == null) return null;

                if (isTail)
                {
                    if (owner.ReturnsVoid)
                        statements.Add(invocation + ";");
                    else
                    {
                        if (callee.ReturnsVoid || !TypedReturn.IsAssignableReference(callee.ReturnType, owner.ReturnType)) return null;
                        statements.Add("return " + invocation + ";");
                    }
                    returned = true;
                    break;
                }

                ClobberVolatiles(regValues);
                InvalidateFieldExprs(regValues);
                if (callee.ReturnsVoid)
                {
                    statements.Add(invocation + ";");
                    result = null;
                }
                else
                {
                    string name = "_call" + results.Count;
                    if (owner.Parameters.Any(p => p.Name == name)) return null;
                    results.Add($"result:{op.IP:X}", (name, callee.ReturnType));
                    statements.Add("var " + name + " = " + invocation + ";");
                    var retReg = callee.ReturnType.SpecialType is SpecialType.System_Single or SpecialType.System_Double ? Register.ZMM0 : Register.RAX;
                    regValues[retReg] = new(name, callee.ReturnType, "expr");
                    result = TypedReturn.IsAssignableReference(callee.ReturnType, owner.ReturnType) ? name : null;
                }
                continue;
            }

            // Own-field read or write
            var siteFields = fieldsBySite[op.IP].ToArray();
            if (siteFields.Length != 0)
            {
                if (siteFields is not [{ Coalesced: false, Receiver: "this" } fieldAccess]) return null;
                if (owner.IsStatic) return null;
                var field = owner.ContainingType.GetMembers(fieldAccess.Field).OfType<IFieldSymbol>().SingleOrDefault();
                if (field == null || field.IsStatic || field.IsVolatile || field.IsConst) return null;
                bool backing = owner.AssociatedSymbol is IPropertySymbol ownerProp &&
                    field.Name == "<" + ownerProp.Name + ">k__BackingField" &&
                    field.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CompilerGeneratedAttribute");
                if (!backing && !SyntaxFacts.IsValidIdentifier(field.Name)) return null;
                string fieldName = backing ? "field" : "this." + Declarations.Id(field.Name);

                if (fieldAccess.Access == OpAccess.Read && op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Memory &&
                    op.MemoryIndex == Register.None && regValues.GetValueOrDefault(op.MemoryBase.GetFullRegister()) is { Kind: "expr", Expr: "this" })
                {
                    var layout = FieldBody.FieldLayout(field.Type);
                    if (layout.Width == 0 || op.MemorySize.GetSize() != layout.Width ||
                        op.Mnemonic != (layout.IsFloat ? layout.Width == 4 ? Mnemonic.Movss : Mnemonic.Movsd : Mnemonic.Mov) ||
                        op.Op0Register is Register.AH or Register.BH or Register.CH or Register.DH) return null;
                    var destReg = op.Op0Register.GetFullRegister();
                    regValues[destReg] = new(fieldName, field.Type, "expr");
                    if (destReg is Register.RAX or Register.ZMM0)
                        result = TypedReturn.IsAssignableReference(field.Type, owner.ReturnType) ? fieldName : null;
                    continue;
                }
                if (fieldAccess.Access == OpAccess.Write && !field.IsReadOnly && op.Op0Kind == OpKind.Memory &&
                    op.MemoryIndex == Register.None && op.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd)
                {
                    if (!FieldBody.MatchesStore(op, field.Type) || result != null && IsField(result)) return null;
                    string? rhs = null;
                    if (op.Op1Kind == OpKind.Register)
                        rhs = RegExpression(op.Op1Register, field.Type);
                    else if (op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)
                    {
                        ulong bits = op.GetImmediate(1);
                        if (field.Type.IsReferenceType) rhs = bits == 0 ? "null" : null;
                        else if (field.Type.SpecialType == SpecialType.System_Single && op.MemorySize.GetSize() == 4)
                        {
                            float f = BitConverter.Int32BitsToSingle(unchecked((int)bits));
                            rhs = float.IsFinite(f) ? ScalarReturn.Expression("System.Single", f) : null;
                        }
                        else rhs = TypedReturn.FormatConstant(field.Type, bits);
                    }
                    if (rhs == null) return null;
                    if (field.Type.IsReferenceType && rhs != "null" && !rhs.EndsWith(")null", StringComparison.Ordinal))
                        pendingBarriers++;
                    statements.Add(fieldName + " = " + rhs + ";");
                    InvalidateFieldExprs(regValues);
                    continue;
                }
                return null;
            }

            // Pure register / constant / address setup
            if (op.Op0Kind != OpKind.Register) return null;
            if (op.Op0Register.GetSize() < 4) return null;
            var dest = op.Op0Register.GetFullRegister();
            if (dest is Register.RAX or Register.ZMM0) result = null;
            if (op.Mnemonic is Mnemonic.Xor or Mnemonic.Xorps or Mnemonic.Xorpd && op.Op1Kind == OpKind.Register && op.Op0Register == op.Op1Register)
            {
                regValues[dest] = new("0", null, "zero");
                continue;
            }
            if (op.Mnemonic is Mnemonic.Mov or Mnemonic.Movaps or Mnemonic.Movss or Mnemonic.Movsd)
            {
                if (op.Op1Kind == OpKind.Register)
                {
                    if (!FieldBody.IsFullCopy(op)) return null;
                    var src = op.Op1Register.GetFullRegister();
                    if (regValues.TryGetValue(src, out var tv)) regValues[dest] = tv;
                    else regValues.Remove(dest);
                    continue;
                }
                if (op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate64 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)
                {
                    regValues[dest] = new(op.GetImmediate(1).ToString(CultureInfo.InvariantCulture), null, "imm");
                    continue;
                }
                if (op.IsIPRelativeMemoryOperand && literalsBySite.TryGetValue(op.IP, out var literal))
                {
                    regValues[dest] = new(literal.Text, null, "scalar");
                    continue;
                }
                if (op.Code == Code.Mov_r64_rm64 && op.IsIPRelativeMemoryOperand && usagesBySite.TryGetValue(op.IP, out var usage) && usage.Usage.Kind == 5)
                {
                    regValues[dest] = new(usage.Usage.Value, null, "string");
                    continue;
                }
                return null;
            }
            if (op.Code == Code.Lea_r64_m && op.Op1Kind == OpKind.Memory && op.MemoryIndex == Register.None &&
                regValues.GetValueOrDefault(op.MemoryBase.GetFullRegister()) is { Kind: "expr", Expr: "this" })
            {
                regValues[dest] = new("", null, "fieldaddr");
                continue;
            }
            if (op.Mnemonic == Mnemonic.Add && op.Op0Register.GetSize() == 8 &&
                op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to64 or OpKind.Immediate32 or OpKind.Immediate32to64 &&
                regValues.GetValueOrDefault(dest) is { Kind: "expr", Expr: "this" })
            {
                regValues[dest] = new("", null, "fieldaddr");
                continue;
            }
            return null;
        }

        if (stack != 0 || saved.Count != 0 || shadowSpills.Count != 0 || pendingBarriers != 0 || pendingNullChecks.Count != 0)
            return null;
        if (!returned)
        {
            if (!owner.ReturnsVoid)
            {
                if (result == null) return null;
                statements.Add("return " + result + ";");
            }
        }
        return statements.Count == 0 ? null : " { " + string.Join(' ', statements) + " }";
    }

    static string? FormatInvocation(string receiver, IMethodSymbol callee, List<string> args, INamedTypeSymbol from, bool isThisReceiver)
    {
        switch (callee.MethodKind)
        {
            case MethodKind.Ordinary:
                if (!SyntaxFacts.IsValidIdentifier(callee.Name) && !SymbolEqualityComparer.Default.Equals(callee.ContainingAssembly, from.ContainingAssembly)) return null;
                return receiver + "." + Declarations.Id(callee.Name) + "(" + string.Join(", ", args) + ")";
            case MethodKind.PropertyGet:
                if (callee.AssociatedSymbol is not IPropertySymbol getProp || getProp.IsIndexer || getProp.Parameters.Length != 0 ||
                    !SyntaxFacts.IsValidIdentifier(getProp.Name) || !TypedReturn.IsMemberAccessible(getProp, from, isThisReceiver))
                    return null;
                return receiver + "." + Declarations.Id(getProp.Name);
            case MethodKind.PropertySet:
                if (callee.AssociatedSymbol is not IPropertySymbol setProp || setProp.IsIndexer || setProp.Parameters.Length != 0 ||
                    callee.IsInitOnly || args.Count != 1 || !SyntaxFacts.IsValidIdentifier(setProp.Name) ||
                    !TypedReturn.IsMemberAccessible(setProp, from, isThisReceiver))
                    return null;
                return receiver + "." + Declarations.Id(setProp.Name) + " = " + args[0];
            case MethodKind.EventAdd:
                if (callee.AssociatedSymbol is not IEventSymbol addEv || args.Count != 1 ||
                    !SyntaxFacts.IsValidIdentifier(addEv.Name) || !TypedReturn.IsMemberAccessible(addEv, from, isThisReceiver))
                    return null;
                return receiver + "." + Declarations.Id(addEv.Name) + " += " + args[0];
            case MethodKind.EventRemove:
                if (callee.AssociatedSymbol is not IEventSymbol remEv || args.Count != 1 ||
                    !SyntaxFacts.IsValidIdentifier(remEv.Name) || !TypedReturn.IsMemberAccessible(remEv, from, isThisReceiver))
                    return null;
                return receiver + "." + Declarations.Id(remEv.Name) + " -= " + args[0];
            default:
                return null;
        }
    }

    static bool Linearize(MethodContract contract, out Instruction[] ops, out HashSet<ulong> nullTrapBranches, out HashSet<ulong> nullTrapSites, out bool endsWithTailCall)
    {
        ops = [];
        nullTrapBranches = [];
        nullTrapSites = [];
        endsWithTailCall = false;
        if (!contract.CompleteExtent || contract.OpaqueHandler || contract.Blocks.Length == 0) return false;

        var blocks = contract.Blocks.ToDictionary(b => b.Start);
        var callSites = contract.Calls.Select(c => c.Site).ToHashSet();
        HashSet<ulong> usedBlocks = [];
        List<Instruction> linear = [];
        ulong ip = contract.Entry;

        while (usedBlocks.Add(ip) && blocks.TryGetValue(ip, out var block))
        {
            if (block.Instructions.Length == 0) return false;
            var last = block.Instructions[^1];
            if (TypedReturn.IsReturn(last))
            {
                linear.AddRange(block.Instructions);
                ops = linear.ToArray();
                return usedBlocks.Count == contract.Blocks.Length;
            }
            if (block.Edges is [{ Kind: "tail call" }] && last.FlowControl == FlowControl.UnconditionalBranch && callSites.Contains(last.IP))
            {
                linear.AddRange(block.Instructions);
                endsWithTailCall = true;
                ops = linear.ToArray();
                return usedBlocks.Count == contract.Blocks.Length;
            }
            if (block.Edges is [var single] && single.Kind is "next" or "goto")
            {
                linear.AddRange(block.Instructions);
                if (last.FlowControl == FlowControl.UnconditionalBranch) linear.RemoveAt(linear.Count - 1);
                ip = single.Target;
                continue;
            }
            if (block.Edges.Length == 2 && last.FlowControl == FlowControl.ConditionalBranch && last.Mnemonic == Mnemonic.Je &&
                blocks.TryGetValue(last.NearBranchTarget, out var trapBlock) && TypedReturn.IsNullTrapBlock(contract, trapBlock))
            {
                usedBlocks.Add(trapBlock.Start);
                foreach (var trapOp in trapBlock.Instructions) nullTrapSites.Add(trapOp.IP);
                nullTrapBranches.Add(last.IP);
                linear.AddRange(block.Instructions);
                ip = last.NextIP;
                continue;
            }
            return false;
        }
        return false;
    }

    static void SeedInitialRegisters(IMethodSymbol owner, Dictionary<Register, TrackedValue> regValues)
    {
        if (!owner.IsStatic)
            regValues[Register.RCX] = new("this", owner.ContainingType, "expr");
        Register[] intRegs = owner.IsStatic ? [Register.RCX, Register.RDX, Register.R8, Register.R9] : [Register.RDX, Register.R8, Register.R9];
        Register[] floatRegs = owner.IsStatic ? [Register.ZMM0, Register.ZMM1, Register.ZMM2, Register.ZMM3] : [Register.ZMM1, Register.ZMM2, Register.ZMM3];
        for (int i = 0; i < Math.Min(owner.Parameters.Length, intRegs.Length); i++)
        {
            var p = owner.Parameters[i];
            if (p.RefKind != RefKind.None) continue;
            bool isFloat = p.Type.SpecialType is SpecialType.System_Single or SpecialType.System_Double;
            regValues[isFloat ? floatRegs[i] : intRegs[i]] = new(Declarations.Id(p.Name), p.Type, "expr");
        }
    }

    static void ClobberVolatiles(Dictionary<Register, TrackedValue> regValues)
    {
        foreach (var reg in regValues.Keys.Where(r => !TypedReturn.IsNonvolatile(r)).ToArray())
            regValues.Remove(reg);
    }

    static bool IsField(string expression) => expression == "field" || expression.StartsWith("this.@", StringComparison.Ordinal);

    static void InvalidateFieldExprs(Dictionary<Register, TrackedValue> regValues)
    {
        foreach (var (reg, tv) in regValues.ToArray())
            if (tv.Kind == "expr" && IsField(tv.Expr))
                regValues.Remove(reg);
    }
}

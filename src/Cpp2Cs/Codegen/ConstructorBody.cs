using System.Globalization;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

record ConstructorBody(string Initializer, string Body)
{
    public static ConstructorBody? Prove(MethodContract contract, IMethodSymbol method, Metadata catalog, RuntimeTypes runtime,
        Dictionary<int, string>? fieldInitializers = null, ILookup<string, int>? signatures = null, bool plainStores = false)
    {
        contract = ControlFlow.Linear(contract);
        if (method.MethodKind != MethodKind.Constructor || method.IsStatic || method.ContainingType.TypeKind != TypeKind.Class ||
            contract.OpaqueHandler || !contract.CompleteExtent || contract.Unknowns.Length != 0 ||
            contract.Blocks is not [var block] || block.Instructions.Length == 0)
            return null;

        var nonBarrierCalls = contract.Calls.Where(c => !(c.IsRuntimeHelper && TypedReturn.IsWriteBarrierHelper(c.RuntimeHelper))).ToArray();
        var barrierSites = contract.Calls.Where(c => c.IsRuntimeHelper && TypedReturn.IsWriteBarrierHelper(c.RuntimeHelper)).ToDictionary(c => c.Site);

        if (nonBarrierCalls.Length == 0 && barrierSites.Count == 0 && contract.Fields.Length == 0 &&
            block.Instructions is [var onlyRet] && TypedReturn.IsReturn(onlyRet) &&
            method.ContainingType.BaseType?.SpecialType == SpecialType.System_Object)
            return new("", " { }");

        if (plainStores && fieldInitializers != null && barrierSites.Count == 0 && nonBarrierCalls.Length >= 3)
            return ObjectConstruction.Initializers(contract, method, fieldInitializers);

        if (nonBarrierCalls is not [var call] || call.Candidates is not [var signature] ||
            call.Arguments is not [{ Role: "receiver", Value.Origin: "this" }, ..])
            return null;

        var lastOp = block.Instructions[^1];
        bool tailChained = lastOp.IP == call.Site && lastOp.FlowControl == FlowControl.UnconditionalBranch && block.Edges is [{ Kind: "tail call" }];
        bool tailBarrier = barrierSites.ContainsKey(lastOp.IP) && lastOp.FlowControl == FlowControl.UnconditionalBranch && block.Edges is [{ Kind: "tail call" }];
        if (!TypedReturn.IsReturn(lastOp) && !tailChained && !tailBarrier) return null;

        var targets = (signatures?[signature] ?? Enumerable.Range(0, catalog.Methods.Length))
            .Where(i => catalog.Methods[i].Name == ".ctor" && (catalog.Methods[i].Flags & 16) == 0 && runtime.Method(i) == signature)
            .Take(2)
            .ToArray();
        string chain;
        IMethodSymbol? targetCtor;
        if (targets is [int target])
        {
            string owner = runtime.Name(catalog.Methods[target].Owner);
            var format = SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None);
            string? Name(ITypeSymbol? type) => type?.ToDisplayString(format).Replace("global::", "", StringComparison.Ordinal);
            if (owner == Name(method.ContainingType))
            {
                if (DeclarationJoin.Matches(method, runtime.OpenSignature(target))) return null;
                chain = "this";
            }
            else if (owner == Name(method.ContainingType.BaseType)) chain = "base";
            else return null;
            var targetOwner = chain == "this" ? method.ContainingType : method.ContainingType.BaseType;
            targetCtor = targetOwner?.InstanceConstructors.SingleOrDefault(c => DeclarationJoin.Matches(c, runtime.OpenSignature(target)));
        }
        else if (targets.Length == 0 && method.ContainingType.BaseType is { IsGenericType: true } genericBase)
        {
            string prefix = genericBase.ContainingAssembly.Name + ".dll!" + DeclarationJoin.NativeName(genericBase) + "::.ctor(";
            if (!signature.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var matches = genericBase.InstanceConstructors.Where(c => c.Parameters.All(p => p.RefKind == RefKind.None) &&
                signature == prefix + string.Join(",", c.Parameters.Select(p => DeclarationJoin.NativeName(p.Type))) + ")->System.Void");
            if (matches.Take(2).ToArray() is not [var ctor]) return null;
            targetCtor = ctor;
            chain = "base";
        }
        else return null;
        if (targetCtor == null || !TypedReturn.IsMemberAccessible(targetCtor, method.ContainingType, isThisReceiver: true)) return null;
        if (targetCtor.Parameters.Any(p => p.RefKind != RefKind.None) || call.Arguments.Length != 1 + targetCtor.Parameters.Length) return null;

        List<string> arguments = [];
        for (int a = 0; a < targetCtor.Parameters.Length; a++)
        {
            var argument = call.Arguments[a + 1];
            var targetParam = targetCtor.Parameters[a];
            string? formatted = FormatCallArgument(argument, targetParam.Type, method, contract);
            if (formatted == null) return null;
            arguments.Add(formatted);
        }

        bool allowPreBaseWrites = chain == "base" && arguments.Count == 0;
        bool useInitializers = targetCtor.ContainingType.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType);
        Dictionary<int, string> defaults = [];
        bool hasPlainLiteral = false;
        bool beforeBase = true;
        string? optionalBarrier = null;
        var fieldsBySite = contract.Fields.ToLookup(f => f.Site);
        var literalsBySite = contract.Literals.ToDictionary(l => l.Site);
        var usagesBySite = contract.Usages.ToDictionary(u => u.Site);

        long stack = 0;
        Stack<(Register Register, long Depth)> saved = [];
        Dictionary<long, Register> shadowSpills = [];
        Dictionary<Register, string> regOrigin = [];
        var abi = new Win64();
        if (!FieldBody.SeedParameterRegisters(method, regOrigin, abi)) return null;
        Queue<string> pendingBarriers = new();
        List<string> statements = [];

        foreach (var (index, op) in block.Instructions.Index())
        {
            if (op.Mnemonic == Mnemonic.Nop) continue;
            if (TypedReturn.IsReturn(op))
            {
                if (op.IP != lastOp.IP) return null;
                continue;
            }
            if (op.IP == call.Site)
            {
                beforeBase = false;
                optionalBarrier = null;
                if (op.FlowControl == FlowControl.UnconditionalBranch)
                {
                    if (!tailChained || stack != 0 || saved.Count != 0 || shadowSpills.Count != 0 || pendingBarriers.Count != 0) return null;
                    continue;
                }
                if (op.FlowControl != FlowControl.Call || pendingBarriers.Count != 0) return null;
                ClobberVolatiles(regOrigin);
                continue;
            }
            if (barrierSites.TryGetValue(op.IP, out var barrier))
            {
                if (optionalBarrier != null && TypedReturn.MarksField(barrier.RuntimeHelper, optionalBarrier)) optionalBarrier = null;
                else if (!pendingBarriers.TryDequeue(out var name) || !TypedReturn.MarksField(barrier.RuntimeHelper, name)) return null;
                if (op.FlowControl == FlowControl.UnconditionalBranch)
                {
                    if (!tailBarrier || stack != 0 || saved.Count != 0 || shadowSpills.Count != 0) return null;
                    continue;
                }
                if (op.FlowControl != FlowControl.Call) return null;
                ClobberVolatiles(regOrigin);
                continue;
            }
            if (op.Mnemonic == Mnemonic.Push && op.Op0Kind == OpKind.Register && TypedReturn.IsNonvolatile(op.Op0Register))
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
                op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None && TypedReturn.IsNonvolatile(op.Op1Register))
            {
                long slot = unchecked((long)op.MemoryDisplacement64) - stack;
                if (slot < 8 || slot > 0x28 || !shadowSpills.TryAdd(slot, op.Op1Register)) return null;
                continue;
            }
            if (op.Code == Code.Mov_r64_rm64 && op.Op1Kind == OpKind.Memory && op.MemoryBase == Register.RSP &&
                op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None && TypedReturn.IsNonvolatile(op.Op0Register))
            {
                long slot = unchecked((long)op.MemoryDisplacement64) - stack;
                if (!shadowSpills.Remove(slot, out var spilled) || spilled != op.Op0Register) return null;
                regOrigin.Remove(op.Op0Register);
                continue;
            }

            var siteFields = fieldsBySite[op.IP].ToArray();
            if (siteFields.Length != 0)
            {
                if (siteFields is not [{ Coalesced: false, Receiver: "this", Access: OpAccess.Write } field]) return null;
                if (beforeBase && !allowPreBaseWrites) return null;
                var storage = method.ContainingType.GetMembers(field.Field).OfType<IFieldSymbol>().SingleOrDefault();
                if (storage == null || storage.IsStatic || storage.IsConst || storage.IsVolatile ||
                    !SyntaxFacts.IsValidIdentifier(storage.Name) || DeclarationJoin.NativeFieldType(storage) != field.Type ||
                    field.DeclaringType != contract.Identity.DeclaringType)
                    return null;

                if (!FieldBody.MatchesStore(op, storage.Type)) return null;
                string? rhs = FieldBody.ResolveWriteValue(op, storage.Type, method, regOrigin);
                if (rhs == null) return null;
                bool plainLiteral = plainStores && barrierSites.Count == 0 && tailChained && useInitializers && beforeBase && method.Parameters.Length == 0 &&
                    storage.Type.SpecialType == SpecialType.System_String && op.Code == Code.Mov_rm64_r64 &&
                    regOrigin.GetValueOrDefault(op.MemoryBase) == "this" &&
                    regOrigin.GetValueOrDefault(op.Op1Register)?.StartsWith("string:", StringComparison.Ordinal) == true;
                if (plainLiteral) hasPlainLiteral = true;
                else if (storage.Type.IsReferenceType && rhs != "null") pendingBarriers.Enqueue(storage.Name);
                optionalBarrier = storage.Type.IsReferenceType && rhs == "null" ? storage.Name : null;
                if (beforeBase && useInitializers)
                {
                    if (fieldInitializers == null || method.ContainingType.InstanceConstructors.Length != 1 ||
                        rhs.StartsWith('@') || !defaults.TryAdd(storage.MetadataToken, rhs)) return null;
                }
                else statements.Add("this.@" + storage.Name + " = " + rhs + ";");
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
                    if (!FieldBody.IsFullCopy(op)) return null;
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
                if (op.Code == Code.Mov_r64_rm64 && op.IsIPRelativeMemoryOperand && usagesBySite.TryGetValue(op.IP, out var usage))
                {
                    if (usage.Usage.Kind == 5) regOrigin[dest] = "string:" + usage.Usage.Value;
                    else if (usage.Usage.Kind is 3 or 6 && abi.VolatileRegisters.Contains(dest)) regOrigin.Remove(dest);
                    else if (usage.Usage.Kind == 1 && op.Op0Register == Register.RCX && op.MemoryBase == Register.RIP &&
                        tailChained && call.Arguments.Length == 1 && RestoresReceiver(block.Instructions.AsSpan(index + 1), regOrigin)) regOrigin.Remove(dest);
                    else return null;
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

        if (stack != 0 || saved.Count != 0 || shadowSpills.Count != 0 || pendingBarriers.Count != 0) return null;

        if (hasPlainLiteral && (regOrigin.GetValueOrDefault(Register.RCX) != "this" ||
            !defaults.Keys.SequenceEqual(defaults.Keys.Order()) ||
            block.Instructions.Any(op => op.HasLockPrefix || op.HasRepPrefix || op.HasRepnePrefix || op.SegmentPrefix != Register.None ||
                op.IsIPRelativeMemoryOperand && op.MemoryBase != Register.RIP))) return null;
        foreach (var (token, value) in defaults) fieldInitializers!.Add(token, value);
        string initializer = " : " + chain + "(" + string.Join(", ", arguments) + ")";
        string body = statements.Count == 0 ? " { }" : " { " + string.Join(' ', statements) + " }";
        return new(initializer, body);
    }

    static bool RestoresReceiver(ReadOnlySpan<Instruction> ops, Dictionary<Register, string> origins)
    {
        foreach (var op in ops)
        {
            if (op.Mnemonic == Mnemonic.Mov && op.Op0Register == Register.RCX && TypedReturn.IsNonvolatile(op.Op1Register))
                return origins.GetValueOrDefault(op.Op1Register) == "this";
            if (op.Mnemonic == Mnemonic.Xor && op.Op0Register == Register.EDX && op.Op1Register == Register.EDX) continue;
            if (op is not { Code: Code.Mov_r64_rm64, Op0Register: Register.RDX, MemoryBase: Register.RIP }) return false;
        }
        return false;
    }

    static void ClobberVolatiles(Dictionary<Register, string> regOrigin)
    {
        foreach (var reg in regOrigin.Keys.Where(r => !TypedReturn.IsNonvolatile(r)).ToArray())
            regOrigin.Remove(reg);
    }

    static string? FormatCallArgument(BoundArgument argument, ITypeSymbol targetType, IMethodSymbol method, MethodContract contract)
    {
        if (argument.Value == null) return null;
        string origin = argument.Value.Origin;
        string text = argument.Value.Text;
        string parameter = origin.StartsWith("arg", StringComparison.Ordinal) ? origin : text;
        if (parameter.StartsWith("arg", StringComparison.Ordinal) && int.TryParse(parameter.AsSpan(3), out int index) &&
            (uint)index < method.Parameters.Length && method.Parameters[index].RefKind == RefKind.None &&
            TypedReturn.IsAssignableReference(method.Parameters[index].Type, targetType))
            return "@" + method.Parameters[index].Name;

        return argument.Value.Kind switch
        {
            "integer" when targetType.IsReferenceType && argument.Value.Bits == 0 => "(" + Declarations.Type(targetType) + ")null",
            "integer" => TypedReturn.FormatConstant(targetType, argument.Value.Bits),
            "scalar" => FieldBody.FiniteScalar(targetType, text),
            "usage" when targetType.SpecialType == SpecialType.System_String &&
                contract.Usages.Any(u => u.Usage.Kind == 5 && (ulong)u.Usage.Index == argument.Value.Bits && u.Usage.Value == text) =>
                SymbolDisplay.FormatLiteral(text, true),
            _ => null
        };
    }

}

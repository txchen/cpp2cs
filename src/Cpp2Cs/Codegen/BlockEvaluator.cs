using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

record EvalContext(MethodContract Contract, IMethodSymbol Owner, Func<string, IMethodSymbol?> Resolve,
    Func<string, INamedTypeSymbol?>? Type, ulong? StaticOffset, Func<INamedTypeSymbol, ulong, IFieldSymbol?>? StaticField, bool Structured,
    bool PlainStores = false, Dictionary<int, string>? Defaults = null)
{
    int reads;
    public int NextRead() => reads++;
}

enum EvalKind { Expression, Immediate, Scalar, Class, StaticFields, Address, Allocation }
record EvalValue(string Expr, ITypeSymbol? Type, int Width, EvalKind Kind = EvalKind.Expression, ulong Bits = 0, string? Field = null, bool Snapshot = false,
    ulong? Allocation = null);
record FlagsState(EvalValue Left, EvalValue Right, bool Float);

sealed record EvalState
{
    public Dictionary<Register, EvalValue> Values = [];
    public Dictionary<long, Register> Saves = [];
    public HashSet<string> NullChecks = [];
    public long Depth;
    public string? Barrier;
    public string? OptionalBarrier;
    public FlagsState? Flags;
    public EvalState Copy() => new()
    {
        Values = new(Values), Saves = new(Saves), NullChecks = new(NullChecks), Depth = Depth,
        Barrier = Barrier, OptionalBarrier = OptionalBarrier, Flags = Flags
    };
}

static class BlockEvaluator
{
    static readonly Win64 Abi = new();
    static int Width(ITypeSymbol type) => FieldBody.FieldLayout(type).Width;
    static Register Result(ITypeSymbol type) => FieldBody.FieldLayout(type).IsFloat ? Register.ZMM0 : Register.RAX;
    static EvalValue Immediate(ulong bits, int width) => new("", null, width, EvalKind.Immediate, bits);
    static bool ImmediateKind(OpKind kind) => kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate64 or
        OpKind.Immediate8to16 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64;

    public static bool Supports(IMethodSymbol owner) => owner.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or
        MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.ExplicitInterfaceImplementation && owner.RefKind == RefKind.None &&
        (owner.ReturnsVoid || Width(owner.ReturnType) != 0) && !owner.Parameters.Any(p => p.RefKind != RefKind.None);

    public static EvalState Start(IMethodSymbol owner)
    {
        EvalState state = new();
        if (!owner.IsStatic) state.Values[Register.RCX] = new("this", owner.ContainingType, 8);
        foreach (var p in owner.Parameters)
        {
            int slot = p.Ordinal + (owner.IsStatic ? 0 : 1);
            if (slot >= 4) break;
            var layout = FieldBody.FieldLayout(p.Type);
            if (layout.Width != 0) state.Values[Abi.Argument(slot, layout.IsFloat).Register.GetFullRegister()] = new(Declarations.Id(p.Name), p.Type, layout.Width);
        }
        return state;
    }

    public static string? Format(EvalValue? value, ITypeSymbol type)
    {
        if (value == null || Width(type) == 0 || value.Width < Width(type)) return null;
        if (value.Kind == EvalKind.Expression && value.Type != null && TypedReturn.IsAssignableReference(value.Type, type)) return value.Expr;
        if (value.Kind == EvalKind.Scalar) return FieldBody.FiniteScalar(type, value.Expr);
        if (value.Kind != EvalKind.Immediate) return null;
        if (type.IsReferenceType) return value.Bits == 0 ? "null" : null;
        if (type.SpecialType == SpecialType.System_Single)
        {
            float f = BitConverter.UInt32BitsToSingle((uint)value.Bits);
            return float.IsFinite(f) ? ScalarReturn.Expression("System.Single", f) : null;
        }
        if (type.SpecialType == SpecialType.System_Double)
        {
            double d = BitConverter.UInt64BitsToDouble(value.Bits);
            return double.IsFinite(d) ? ScalarReturn.Expression("System.Double", d) : null;
        }
        return TypedReturn.FormatConstant(type, value.Bits);
    }

    public static bool Finish(EvalContext context, EvalState state, List<string> lines, bool tail)
    {
        if (state.Depth != 0 || state.Saves.Count != 0 || state.Barrier != null || state.NullChecks.Count != 0) return false;
        if (tail) return true;
        if (context.Owner.ReturnsVoid)
        {
            if (context.Structured) lines.Add("return;");
            return true;
        }
        var type = context.Owner.ReturnType;
        if (Format(state.Values.GetValueOrDefault(Result(type)), type) is not string expr) return false;
        lines.Add("return " + expr + ";");
        return true;
    }

    static bool StackOp(Instruction op, EvalState state)
    {
        if (op.Op0Register == Register.RSP && op.Mnemonic is Mnemonic.Add or Mnemonic.Sub && ImmediateKind(op.Op1Kind))
        {
            long amount = (long)op.GetImmediate(1);
            if (amount is <= 0 or > 4096) return false;
            state.Depth += op.Mnemonic == Mnemonic.Add ? -amount : amount;
            return state.Depth >= 0 && state.Saves.Keys.All(slot => slot >= -state.Depth);
        }
        bool push = op.Mnemonic == Mnemonic.Push, pop = op.Mnemonic == Mnemonic.Pop;
        bool save = push || op.Op0Kind == OpKind.Memory;
        var reg = push || pop || !save ? op.Op0Register : op.Op1Register;
        if (push) state.Depth += 8;
        long slot = -state.Depth;
        if (!push && !pop)
        {
            if (op.MemoryBase != Register.RSP || op.MemoryIndex != Register.None || op.MemoryDisplacement64 > 8192) return false;
            slot += (long)op.MemoryDisplacement64;
            if (op.Code == Code.Mov_rm64_imm32 && op.MemoryDisplacement64 == 32 && op.Immediate32 == 0)
                return state.Depth >= 40 && !state.Saves.Any(s => s.Key < slot + 8 && slot < s.Key + s.Value.GetSize());
            if (op.Mnemonic == Mnemonic.Movaps)
            {
                if (reg is < Register.XMM6 or > Register.XMM15 || slot > -16 || (slot & 15) != 8) return false;
            }
            else if (op.Mnemonic != Mnemonic.Mov || slot is < 8 or > 32 || (slot & 7) != 0) return false;
        }
        if (op.Mnemonic != Mnemonic.Movaps && !TypedReturn.IsNonvolatile(reg)) return false;
        if (save && state.Values.ContainsKey(reg.GetFullRegister())) return false;
        if (save)
        {
            if (state.Saves.Any(s => s.Key < slot + reg.GetSize() && slot < s.Key + s.Value.GetSize())) return false;
            return state.Saves.TryAdd(slot, reg);
        }
        if (pop) state.Depth -= 8;
        state.Values.Remove(reg.GetFullRegister());
        return state.Depth >= 0 && state.Saves.Remove(slot, out var saved) && saved == reg;
    }

    static void Invalidate(EvalState state)
    {
        foreach (var (key, value) in state.Values.ToArray())
            if (value.Field != null && !value.Snapshot) state.Values.Remove(key);
        state.Flags = null;
    }

    static bool Call(EvalContext context, EvalState state, Instruction op, List<string> lines)
    {
        bool tail = op.FlowControl == FlowControl.UnconditionalBranch;
        var site = context.Contract.Calls.FirstOrDefault(c => c.Site == op.IP);
        if (site == null || !tail && (state.Depth < 32 || state.Saves.Keys.Any(slot => slot < 32 - state.Depth))) return false;
        var owner = context.Owner;
        if (site.IsRuntimeHelper)
        {
            if (state.Barrier == null && state.OptionalBarrier == null ||
                !TypedReturn.MarksField(site.RuntimeHelper, state.Barrier ?? state.OptionalBarrier!) || tail && !owner.ReturnsVoid) return false;
            state.Barrier = null;
        }
        else
        {
            if (state.Barrier != null || site.Candidates is not [var signature] || site.Result is not { Indirect: false } ||
                context.Resolve(site.GenericDefinition ?? signature) is not { } target || target.Arity != site.GenericArguments.Length || target.RefKind != RefKind.None ||
                target.Parameters.Any(p => p.RefKind != RefKind.None) || (target.IsVirtual || target.IsOverride || target.IsAbstract) &&
                !target.IsSealed && !target.ContainingType.IsSealed) return false;
            if (target.IsGenericMethod)
            {
                List<ITypeSymbol> types = [];
                foreach (var name in site.GenericArguments)
                {
                    if (context.Type?.Invoke(name) is not { } type || !TypedReturn.IsTypeAccessible(type, owner.ContainingType)) return false;
                    types.Add(type);
                }
                target = target.Construct([.. types]);
            }
            int shift = target.IsStatic ? 0 : 1;
            if (site.Arguments.Length != shift + target.Parameters.Length || site.Arguments.Length > 4) return false;
            string receiver = Declarations.Type(target.ContainingType);
            if (!target.IsStatic)
            {
                var value = state.Values.GetValueOrDefault(Register.RCX);
                if (value?.Kind != EvalKind.Expression || Format(value, target.ContainingType) is not string expr) return false;
                receiver = expr;
                state.NullChecks.Remove(receiver);
                if (!SymbolEqualityComparer.Default.Equals(value.Type, target.ContainingType) &&
                    value.Type!.GetMembers(target.AssociatedSymbol?.Name ?? target.Name).Length != 0) return false;
            }
            if (!TypedReturn.IsMemberAccessible(target, owner.ContainingType, receiver == "this")) return false;
            List<string> args = [];
            bool cast = target.ContainingType.GetMembers(target.Name).OfType<IMethodSymbol>().Skip(1).Any();
            foreach (var p in target.Parameters)
            {
                var reg = Abi.Argument(shift + p.Ordinal, FieldBody.FieldLayout(p.Type).IsFloat).Register.GetFullRegister();
                var value = state.Values.GetValueOrDefault(reg);
                if (Format(value, p.Type) is not string arg) return false;
                bool typedOperand = target.MethodKind == MethodKind.Conversion || target.MethodKind == MethodKind.UserDefinedOperator && arg != "null";
                if (cast || typedOperand && !SymbolEqualityComparer.Default.Equals(value?.Type, p.Type))
                    arg = "(" + Declarations.Type(p.Type) + ")(" + arg + ")";
                args.Add(arg);
            }
            string? testedField = target.Name is "op_Equality" or "op_Inequality" or "op_Implicit" &&
                (args.Count == 1 || args is [_, "null"]) ? state.Values.GetValueOrDefault(Register.RCX)?.Field : null;
            if (StraightCalls.FormatInvocation(receiver, target, args, owner.ContainingType, receiver == "this") is not string invocation) return false;
            if (tail)
            {
                if (!owner.ReturnsVoid && (target.ReturnsVoid || !TypedReturn.IsAssignableReference(target.ReturnType, owner.ReturnType))) return false;
                if (!owner.ReturnsVoid) lines.Add("return " + invocation + ";");
                else if (target.ReturnsVoid || target.MethodKind == MethodKind.Ordinary) lines.Add(invocation + ";");
                else lines.Add("var _call" + op.IP.ToString("X") + " = " + invocation + ";");
                if (owner.ReturnsVoid && context.Structured) lines.Add("return;");
                return true;
            }
            if (target.ReturnsVoid) lines.Add(invocation + ";");
            else
            {
                if (Width(target.ReturnType) == 0) return false;
                string name = "_call" + op.IP.ToString("X");
                lines.Add("var " + name + " = " + invocation + ";");
                Clobber(state);
                state.Values[Result(target.ReturnType)] = new(name, target.ReturnType, Width(target.ReturnType), Field: testedField, Snapshot: true);
                return true;
            }
        }
        Clobber(state);
        if (tail && context.Structured) lines.Add("return;");
        return true;
    }

    internal static void Clobber(EvalState state)
    {
        foreach (var r in Abi.VolatileRegisters) state.Values.Remove(r.GetFullRegister());
        state.OptionalBarrier = null;
        Invalidate(state);
    }

    static EvalValue? Field(EvalContext context, EvalState state, Instruction op)
    {
        if (op.MemoryIndex != Register.None || !state.Values.TryGetValue(op.MemoryBase, out var basis) ||
            basis.Type is not INamedTypeSymbol type || basis.Kind is not (EvalKind.Expression or EvalKind.StaticFields)) return null;
        var access = context.Contract.Fields.FirstOrDefault(f => f.Site == op.IP);
        if (access == null || access.Coalesced) return null;
        bool shared = basis.Kind == EvalKind.StaticFields;
        var field = shared ? context.StaticField?.Invoke(type, op.MemoryDisplacement64) : type.GetMembers(access.Field).OfType<IFieldSymbol>().SingleOrDefault();
        if (field == null || field.IsConst || field.IsVolatile || field.IsStatic != shared || field.Name != access.Field ||
            DeclarationJoin.NativeFieldType(field) != access.Type || access.DeclaringType != null && DeclarationJoin.NativeName(type) != access.DeclaringType ||
            Width(field.Type) != op.MemorySize.GetSize() || Width(field.Type) == 0 || field.IsReadOnly && access.IsWrite && context.Defaults == null ||
            !TypedReturn.IsMemberAccessible(field, context.Owner.ContainingType, basis.Expr == "this")) return null;
        bool backing = basis.Expr == "this" && context.Owner.AssociatedSymbol is IPropertySymbol p && field.Name == "<" + p.Name + ">k__BackingField";
        if (!backing && !SyntaxFacts.IsValidIdentifier(field.Name)) return null;
        state.NullChecks.Remove(basis.Expr);
        string name = backing ? "field" : basis.Expr + "." + Declarations.Id(field.Name);
        return new(name, field.Type, Width(field.Type), Field: field.Name);
    }

    static bool Store(EvalContext context, EvalState state, Instruction op, EvalValue field, EvalValue? source, List<string> lines)
    {
        if (state.Barrier != null || !context.Contract.Fields.Any(f => f.Site == op.IP && f.IsWrite)) return false;
        if (op.Mnemonic is Mnemonic.Add or Mnemonic.Sub or Mnemonic.Inc or Mnemonic.Dec &&
            field.Type!.SpecialType is SpecialType.System_Int32 or SpecialType.System_UInt32 &&
            context.Contract.Fields.Any(f => f.Site == op.IP && f.RmwOp != null))
        {
            if (op.OpCount == 1) source = Immediate(1, 4);
            if (Format(source, field.Type) is not string amount) return false;
            lines.Add(field.Expr + (op.Mnemonic is Mnemonic.Add or Mnemonic.Inc ? " += " : " -= ") + amount + ";");
        }
        else
        {
            if (!FieldBody.MatchesStore(op, field.Type!) || Format(source, field.Type!) is not string rhs) return false;
            if (context.Defaults != null)
                return state.Values[op.MemoryBase].Expr == "this" && ObjectConstruction.StoreDefault(context, op, field, source!, rhs);
            if (field.Type!.IsReferenceType)
            {
                if (source?.Allocation is ulong site && context.PlainStores)
                {
                    if (!context.Contract.Fields.Any(f => f.Site == op.IP && f.Value == $"new:{site:X}" && f.Receiver == "this") ||
                        state.Values[op.MemoryBase].Expr != "this") return false;
                }
                else if (rhs == "null") state.OptionalBarrier = field.Field;
                else state.Barrier = field.Field;
            }
            lines.Add(field.Expr + " = " + rhs + ";");
        }
        Invalidate(state);
        return true;
    }

    public static bool Run(EvalContext context, EvalState state, Instruction[] ops, List<string> lines, HashSet<ulong>? traps = null)
    {
        var values = state.Values;
        for (int n = 0; n < ops.Length; n++)
        {
            var op = ops[n];
            if (op.HasLockPrefix || op.SegmentPrefix != Register.None || TypedReturn.IsHigh8(op.Op0Register) || TypedReturn.IsHigh8(op.Op1Register)) return false;
            if (op.Mnemonic == Mnemonic.Nop) continue;
            var dest = op.Op0Register.GetFullRegister();
            var left = values.GetValueOrDefault(dest);
            if (n + 1 < ops.Length && traps?.Contains(ops[n + 1].IP) == true)
            {
                if (!RuntimeGuards.IsNullTest(op, out _) || left?.Type?.IsReferenceType != true) return false;
                state.Flags = null;
                state.NullChecks.Add(left.Expr);
                n++;
                continue;
            }
            if (context.Structured && state.NullChecks.Count != 0 &&
                (op.FlowControl is FlowControl.Call or FlowControl.UnconditionalBranch ||
                 op.MemoryBase != Register.RSP && op.Mnemonic != Mnemonic.Lea && (op.Op0Kind == OpKind.Memory || op.Op1Kind == OpKind.Memory)))
            {
                var basis = op.FlowControl == FlowControl.Next ? op.MemoryBase : Register.RCX;
                if (state.NullChecks.Count != 1 || !state.NullChecks.Contains(values.GetValueOrDefault(basis)?.Expr ?? "")) return false;
                if (op.FlowControl != FlowControl.Next && !context.Contract.Calls.Any(c => c.Site == op.IP && c.Arguments is [{ Role: "receiver" }, ..])) return false;
            }
            if (op.FlowControl is FlowControl.Call or FlowControl.UnconditionalBranch)
            {
                if (op.Code == Code.Call_rel32_64 && !op.HasRepPrefix && !op.HasRepnePrefix && values.GetValueOrDefault(Register.RCX) is { Kind: EvalKind.Class } klass &&
                    context.Contract.Calls.Any(c => c.Site == op.IP && c.IsRuntimeHelper && c.RuntimeHelper == $"helper il2cpp_object_new({klass.Expr})"))
                {
                    if (!ObjectConstruction.Create(context, state, ops, ref n, lines, klass)) return false;
                }
                else if (context.Defaults != null || !Call(context, state, op, lines)) return false;
                continue;
            }
            if (op.FlowControl != FlowControl.Next || op.Mnemonic == Mnemonic.Movsd && op.OpCount != 2) return false;
            if (op.RflagsModified != 0) state.Flags = null;
            if (op.Mnemonic is Mnemonic.Push or Mnemonic.Pop || dest == Register.RSP || op.MemoryBase == Register.RSP)
            {
                if (!StackOp(op, state)) return false;
                continue;
            }
            if (op.Op0Kind == OpKind.Register && op.Mnemonic is not (Mnemonic.Test or Mnemonic.Cmp or Mnemonic.Comiss or Mnemonic.Ucomiss) &&
                (TypedReturn.IsNonvolatile(dest) || dest is >= Register.ZMM6 and <= Register.ZMM15) &&
                !state.Saves.Values.Any(r => r.GetFullRegister() == dest)) return false;
            int width = op.Op0Kind == OpKind.Memory ? op.MemorySize.GetSize() : op.Op0Register.GetSize();
            EvalValue? right = op.Op1Kind == OpKind.Register ? values.GetValueOrDefault(op.Op1Register.GetFullRegister()) :
                ImmediateKind(op.Op1Kind) ? Immediate(op.GetImmediate(1), width) : null;
            if (op.IsIPRelativeMemoryOperand)
            {
                if (op.Op1Kind != OpKind.Memory) return false;
                if (context.Contract.Literals.FirstOrDefault(l => l.Site == op.IP) is { } literal)
                    right = new(literal.Text, null, literal.Width, EvalKind.Scalar);
                else if (op.Code == Code.Mov_r64_rm64 && context.Contract.Usages.FirstOrDefault(u => u.Site == op.IP)?.Usage is { } usage)
                {
                    if (usage.Kind == 1) right = new(usage.Value, context.Type?.Invoke(usage.Value), 8, EvalKind.Class);
                    else if (usage.Kind == 5) right = new(SymbolDisplay.FormatLiteral(usage.Value, true), context.Type?.Invoke("System.String"), 8);
                    else if (usage.Kind is 3 or 6) { values.Remove(dest); continue; }
                    else return false;
                }
                else return false;
            }
            else if (op.Mnemonic == Mnemonic.Lea && op.MemoryIndex == Register.None && values.TryGetValue(op.MemoryBase, out var basis))
            {
                if (width == 4 && basis.Type?.SpecialType == SpecialType.System_Int32 && basis.Kind == EvalKind.Expression)
                    values[dest] = basis with { Expr = $"unchecked({basis.Expr} + {(int)op.MemoryDisplacement64})" };
                else if (width == 8 && basis.Type?.IsReferenceType == true) values[dest] = new("", null, 8, EvalKind.Address);
                else return false;
                continue;
            }
            else if (op.Op1Kind == OpKind.Memory && op.Code == Code.Mov_r64_rm64 && op.MemoryIndex == Register.None &&
                op.MemoryDisplacement64 == context.StaticOffset && values.GetValueOrDefault(op.MemoryBase) is { Kind: EvalKind.Class, Type: { } klass })
            {
                values[dest] = new(Declarations.Type(klass), klass, 8, EvalKind.StaticFields);
                continue;
            }
            else if (op.Op0Kind == OpKind.Memory || op.Op1Kind == OpKind.Memory)
            {
                if (Field(context, state, op) is not { } field) return false;
                if (op.Op0Kind == OpKind.Memory && op.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test))
                {
                    if (!Store(context, state, op, field, right, lines)) return false;
                    continue;
                }
                if (context.Structured || values[op.MemoryBase].Expr != "this" ||
                    context.Contract.Guards.Any(g => g.Reason == "runtime class init"))
                {
                    string local = "_read" + op.IP.ToString("X") + "_" + context.NextRead();
                    lines.Add("var " + local + " = " + field.Expr + ";");
                    field = field with { Expr = local, Snapshot = true };
                }
                if (op.Op0Kind == OpKind.Memory) left = field;
                else right = field;
            }
            if (op.Mnemonic is Mnemonic.Test or Mnemonic.Cmp or Mnemonic.Comiss or Mnemonic.Ucomiss)
            {
                if (left == null || right == null) return false;
                bool scalar = op.Mnemonic is Mnemonic.Comiss or Mnemonic.Ucomiss;
                if (scalar && left.Type == null && context.Type?.Invoke("System.Single") is { } single && Format(left, single) is string scalarLeft)
                    left = new(scalarLeft, single, 4);
                if (!scalar && (left.Width < width || left.Width != width && (left.Type == null || Width(left.Type) != width) ||
                    right.Width < width || right.Type != null && Width(right.Type) != width)) return false;
                if (!scalar) left = left with { Width = width };
                if (op.Mnemonic == Mnemonic.Test)
                {
                    if (op.Op0Kind != OpKind.Register || op.Op0Register != op.Op1Register) return false;
                    right = Immediate(0, width);
                }
                state.Flags = new(left, right, scalar);
                continue;
            }
            if (op.Op0Kind != OpKind.Register) return false;
            if (op.Mnemonic is Mnemonic.Xor or Mnemonic.Xorps or Mnemonic.Xorpd && op.Op1Kind == OpKind.Register && op.Op0Register == op.Op1Register)
                values[dest] = Immediate(0, width == 4 ? 8 : width);
            else if (op.Mnemonic is Mnemonic.Mov or Mnemonic.Movaps or Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Movzx or Mnemonic.Movsx)
            {
                if (right == null) return false;
                if (op.Mnemonic is Mnemonic.Movzx or Mnemonic.Movsx)
                {
                    int sourceWidth = op.Op1Kind == OpKind.Memory ? op.MemorySize.GetSize() : op.Op1Register.GetSize();
                    if (right.Type == null || Width(right.Type) != sourceWidth || FieldBody.FieldLayout(right.Type).Signed != (op.Mnemonic == Mnemonic.Movsx)) return false;
                }
                if (right.Type != null && Width(right.Type) > width) return false;
                if (op.Mnemonic == Mnemonic.Movss && right.Width < 4 || op.Mnemonic == Mnemonic.Movsd && right.Width < 8) return false;
                if (right.Kind == EvalKind.Immediate && width == 4 && right.Width >= 4)
                {
                    values[dest] = Immediate((uint)right.Bits, 8);
                    continue;
                }
                int copied = op.Mnemonic switch { Mnemonic.Movss => 4, Mnemonic.Movsd => 8, _ => width };
                if (op.Mnemonic is Mnemonic.Movzx or Mnemonic.Movsx) values[dest] = right with { Width = width };
                else values[dest] = right with { Width = Math.Min(right.Width, copied) };
            }
            else if (Amd64.FieldOffset(op) != null && left?.Type?.IsReferenceType == true) values[dest] = new("", null, 8, EvalKind.Address);
            else if (op.Mnemonic == Mnemonic.Xor && width == 1 && op.Op1Kind == OpKind.Immediate8 && right is { Bits: 1 } && left?.Type?.SpecialType == SpecialType.System_Boolean)
                values[dest] = left with { Expr = "!(" + left.Expr + ")", Width = 1 };
            else if (op.Mnemonic is Mnemonic.Sete or Mnemonic.Setne or Mnemonic.Setl or Mnemonic.Setle or Mnemonic.Setg or Mnemonic.Setge &&
                DecodeCondition(state.Flags, op.Mnemonic) is string predicate && context.Type?.Invoke("System.Boolean") is { } boolean)
            {
                string local = "_condition" + op.IP.ToString("X");
                lines.Add("bool " + local + " = " + predicate + ";");
                values[dest] = new(local, boolean, 1);
            }
            else if (Arithmetic(op, left, right) is { } computed)
            {
                string local = "_value" + op.IP.ToString("X");
                lines.Add("var " + local + " = " + computed.Expr + ";");
                values[dest] = computed with { Expr = local };
            }
            else return false;
        }
        return true;
    }

    static EvalValue? Arithmetic(Instruction op, EvalValue? left, EvalValue? right)
    {
        if (left?.Type is not { } type) return null;
        bool scalar = type.SpecialType == SpecialType.System_Single;
        if (!scalar && (type.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_UInt32) || op.Op0Register.GetSize() != 4)) return null;
        string? sign = scalar ? op.Mnemonic switch
        {
            Mnemonic.Addss => "+", Mnemonic.Subss => "-", Mnemonic.Mulss => "*", Mnemonic.Divss => "/",
            Mnemonic.Minss => "<", Mnemonic.Maxss => ">", _ => null
        } : op.Mnemonic switch
        {
            Mnemonic.Add or Mnemonic.Inc => "+", Mnemonic.Sub or Mnemonic.Dec => "-", Mnemonic.And => "&", Mnemonic.Or => "|", Mnemonic.Xor => "^", _ => null
        };
        if (op.OpCount == 1) right = Immediate(1, 4);
        if (sign == null || Format(right, type) is not string rhs) return null;
        string expr = left.Expr + " " + sign + " " + rhs;
        if (sign is "<" or ">") expr += " ? " + left.Expr + " : " + rhs;
        return new((scalar ? "(" : "unchecked(") + expr + ")", type, 4);
    }

    public static string? DecodeCondition(FlagsState? flags, Mnemonic branch, bool negate = false)
    {
        if (flags == null) return null;
        var (left, right, scalar) = flags;
        if (left.Type is not { } type || left.Kind != EvalKind.Expression || type.SpecialType == SpecialType.System_Boolean &&
            (branch is not (Mnemonic.Je or Mnemonic.Jne or Mnemonic.Sete or Mnemonic.Setne) || right.Kind == EvalKind.Immediate && right.Bits > 1)) return null;
        string lhs = left.Expr;
        string? sign = branch switch
        {
            Mnemonic.Je or Mnemonic.Sete => "==", Mnemonic.Jne or Mnemonic.Setne => "!=",
            Mnemonic.Jl or Mnemonic.Setl or Mnemonic.Jb => "<", Mnemonic.Jle or Mnemonic.Setle or Mnemonic.Jbe => "<=",
            Mnemonic.Jg or Mnemonic.Setg or Mnemonic.Ja => ">", Mnemonic.Jge or Mnemonic.Setge or Mnemonic.Jae => ">=", _ => null
        };
        if (sign == null || Format(right, type) is not string rhs) return null;
        if (scalar)
        {
            if (type.SpecialType != SpecialType.System_Single || left.Width < 4) return null;
            string? test = branch switch
            {
                Mnemonic.Ja or Mnemonic.Jae => $"{lhs} {sign} {rhs}", Mnemonic.Jb => $"!({lhs} >= {rhs})", Mnemonic.Jbe => $"!({lhs} > {rhs})",
                Mnemonic.Je => $"!({lhs} < {rhs} || {lhs} > {rhs})", Mnemonic.Jne => $"({lhs} < {rhs} || {lhs} > {rhs})", _ => null
            };
            return test == null || !negate ? test : "!(" + test + ")";
        }
        if (negate) sign = sign switch { "==" => "!=", "!=" => "==", "<" => ">=", "<=" => ">", ">" => "<=", _ => "<" };
        if (left.Width != Width(type) && (sign is not ("==" or "!=") || right is not { Kind: EvalKind.Immediate, Bits: 0 })) return null;
        if (type.SpecialType == SpecialType.System_Boolean && sign is "==" or "!=" && rhs is "true" or "false")
            return (sign == "==") == (rhs == "true") ? lhs : "!(" + lhs + ")";
        if (type.IsReferenceType)
        {
            if (sign is not ("==" or "!=")) return null;
            if (TypedReturn.HasOverloadedEquality(type) || rhs != "null") lhs = "(object)" + lhs;
        }
        else if (type.TypeKind != TypeKind.Enum && type.SpecialType is SpecialType.None or SpecialType.System_Single or SpecialType.System_Double) return null;
        else if (sign is not ("==" or "!="))
        {
            bool unsigned = branch is Mnemonic.Jb or Mnemonic.Jbe or Mnemonic.Ja or Mnemonic.Jae;
            string cast = (Width(type), unsigned) switch { (1, true) => "byte", (1, false) => "sbyte", (2, true) => "ushort", (2, false) => "short", (4, true) => "uint", (4, false) => "int", (8, true) => "ulong", _ => "long" };
            lhs = $"unchecked(({cast})({lhs}))";
            rhs = $"unchecked(({cast})({rhs}))";
        }
        return lhs + " " + sign + " " + rhs;
    }
}

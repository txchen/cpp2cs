using Iced.Intel;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class ObjectConstruction
{
    static readonly Win64 Abi = new();

    static INamedTypeSymbol? AllocatedType(EvalContext context, EvalValue klass)
    {
        if (klass.Type is INamedTypeSymbol known) return known;
        var owner = context.Owner;
        if (owner.ReturnType is INamedTypeSymbol result && DeclarationJoin.NativeName(result) == klass.Expr) return result;
        return owner.ContainingType.GetMembers().OfType<IFieldSymbol>().Select(f => f.Type).OfType<INamedTypeSymbol>()
            .FirstOrDefault(t => DeclarationJoin.NativeName(t) == klass.Expr);
    }

    static string Signature(INamedTypeSymbol type, IMethodSymbol ctor) =>
        type.ContainingAssembly.Name + ".dll!" + DeclarationJoin.NativeName(type) + "::.ctor(" +
        string.Join(",", ctor.Parameters.Select(p => DeclarationJoin.NativeName(p.Type))) + ")->System.Void";

    static bool ArgumentSetup(Instruction op, MethodContract contract) =>
        !op.HasRepPrefix && !op.HasRepnePrefix && op.Op0Kind == OpKind.Register && op.Op0Register.GetFullRegister() != Register.RSP &&
        (op.Mnemonic == Mnemonic.Mov && op.Op1Kind != OpKind.Memory ||
         op.Mnemonic == Mnemonic.Xor && op.Op0Register == op.Op1Register ||
         op.Code == Code.Mov_r64_rm64 && op.MemoryBase == Register.RIP &&
         contract.Usages.Any(u => u.Site == op.IP && u.Usage.Kind is 3 or 6));

    public static bool Create(EvalContext context, EvalState state, Instruction[] ops, ref int index, List<string> lines, EvalValue klass)
    {
        if (context.Contract.Guards.Any(g => g.Reason == "runtime class init") ||
            state.Barrier != null || state.NullChecks.Count != 0 || state.Depth < 40 || state.Depth % 16 != 8 ||
            state.Saves.Keys.Any(slot => slot < 32 - state.Depth) ||
            klass.Width != 8 || AllocatedType(context, klass) is not { TypeKind: TypeKind.Class, IsAbstract: false } type ||
            type.SpecialType == SpecialType.System_String || DeclarationJoin.NativeName(type) != klass.Expr) return false;
        ulong site = ops[index].IP;
        int start = index + 1, end = start;
        while (end < ops.Length && ArgumentSetup(ops[end], context.Contract)) end++;
        if (end == ops.Length || ops[end].Code != Code.Call_rel32_64 || ops[end].HasRepPrefix || ops[end].HasRepnePrefix || ops[end].SegmentPrefix != Register.None ||
            context.Contract.Calls.FirstOrDefault(c => c.Site == ops[end].IP) is not
            { Candidates: [var signature], IsRuntimeHelper: false, Slot: null, Result: { Type: "System.Void", Indirect: false },
              Arguments: [{ Position: 0, IsImplicit: true, Role: "receiver", Type: var owner, Value: { Kind: "receiver" } receiver }, ..] } call ||
            owner != klass.Expr.Split('<')[0] ||
            receiver.Origin != $"new:{site:X}" || receiver.Text != klass.Expr || call.Arguments.Length > 4 ||
            type.InstanceConstructors.Where(c => c.Parameters.All(p => p.RefKind == RefKind.None) && Signature(type, c) == signature)
                .Take(2).ToArray() is not [var ctor] || !TypedReturn.IsMemberAccessible(ctor, context.Owner.ContainingType, false) ||
            ctor.Parameters.Length + 1 != call.Arguments.Length || context.Defaults != null && ctor.Parameters.Length != 0) return false;

        if (context.Defaults != null)
        {
            int store = end + 1;
            if (store < ops.Length && ops[store].Mnemonic == Mnemonic.Xor && ops[store].Op0Register == ops[store].Op1Register) store++;
            if (store >= ops.Length || context.Contract.Fields.Where(f => f.Value == $"new:{site:X}").ToArray() is not [var field] ||
                field.Site != ops[store].IP) return false;
        }

        BlockEvaluator.Clobber(state);
        state.Values[Register.RAX] = new("", type, 8, EvalKind.Allocation);
        var setup = ops[start..end];
        if (!BlockEvaluator.Run(context, state, setup, lines) ||
            state.Values.GetValueOrDefault(Register.RCX) is not { Kind: EvalKind.Allocation, Width: 8 }) return false;
        if (type.IsGenericType)
        {
            if (call.Arguments.Length == 4) return false;
            var info = Abi.Argument(call.Arguments.Length, false).Register;
            var load = setup.LastOrDefault(op => op.Op0Register.GetFullRegister() == info);
            if (load.Op0Register != info || !context.Contract.Usages.Any(u => u.Site == load.IP && u.Usage.Kind == 6 &&
                u.Usage.Value.StartsWith(signature + " [0x", StringComparison.Ordinal))) return false;
        }
        List<string> args = [];
        foreach (var parameter in ctor.Parameters)
        {
            int position = parameter.Ordinal + 1;
            var argument = call.Arguments[position];
            var reg = Abi.Argument(position, FieldBody.FieldLayout(parameter.Type).IsFloat).Register.GetFullRegister();
            if (argument.Position != position || argument.Value == null || argument.Type != DeclarationJoin.NativeName(parameter.Type) ||
                BlockEvaluator.Format(state.Values.GetValueOrDefault(reg), parameter.Type) is not string value) return false;
            if (type.InstanceConstructors.Length > 1) value = "(" + Declarations.Type(parameter.Type) + ")(" + value + ")";
            args.Add(value);
        }
        string expr = "new " + Declarations.Type(type) + "(" + string.Join(", ", args) + ")";
        if (context.Defaults == null)
        {
            string local = "_created" + site.ToString("X");
            lines.Add("var " + local + " = " + expr + ";");
            expr = local;
        }
        BlockEvaluator.Clobber(state);
        foreach (var (reg, value) in state.Values.ToArray())
            if (value.Kind == EvalKind.Allocation) state.Values[reg] = new(expr, type, 8, Allocation: site);
        index = end;
        return true;
    }

    public static ConstructorBody? Initializers(MethodContract contract, IMethodSymbol method, Dictionary<int, string> initializers)
    {
        var owner = method.ContainingType;
        if (method.Parameters.Length != 0 || owner.InstanceConstructors.Length != 1 || contract.Fields.Length == 0 ||
            owner.BaseType is not { InstanceConstructors: var constructors } parent ||
            constructors.Where(c => c.Parameters.Length == 0).Take(2).ToArray() is not [var baseCtor] ||
            !TypedReturn.IsMemberAccessible(baseCtor, owner, true) || contract.Blocks is not [{ Edges: [{ Kind: "tail call" }] } block] ||
            block.Instructions[^1] is not { Code: Code.Jmp_rel32_64 } tail ||
            contract.Calls.LastOrDefault() is not { Candidates: [var signature], Result.Type: "System.Void",
                Arguments: [{ IsImplicit: true, Role: "receiver", Value.Origin: "this" }] } call ||
            call.Site != tail.IP || signature != Signature(parent, baseCtor) ||
            contract.Fields.Any(f => f is not { Receiver: "this", Access: OpAccess.Write, Coalesced: false } || f.DeclaringType != contract.Identity.DeclaringType)) return null;
        Dictionary<int, string> defaults = [];
        var context = new EvalContext(contract, method, _ => null, null, null, null, false, true, defaults);
        var state = BlockEvaluator.Start(method);
        List<string> lines = [];
        if (!BlockEvaluator.Run(context, state, block.Instructions[..^1], lines) || lines.Count != 0 ||
            state.Values.GetValueOrDefault(Register.RCX) is not { Expr: "this", Width: 8 } ||
            !BlockEvaluator.Finish(context, state, lines, true) || defaults.Count != contract.Fields.Length ||
            !defaults.Keys.SequenceEqual(defaults.Keys.Order())) return null;
        foreach (var (token, value) in defaults) initializers.Add(token, value);
        return new(" : base()", " { }");
    }

    public static bool StoreDefault(EvalContext context, Instruction op, EvalValue field, EvalValue source, string rhs)
    {
        var owner = context.Owner.ContainingType;
        if (field.Field == null || owner.GetMembers(field.Field).OfType<IFieldSymbol>().SingleOrDefault() is not { IsStatic: false } storage) return false;
        if (source.Allocation is ulong site)
        {
            if (context.Contract.Fields.First(f => f.Site == op.IP).Value != $"new:{site:X}" ||
                !SymbolEqualityComparer.Default.Equals(source.Type, storage.Type)) return false;
        }
        else if (source.Kind is not (EvalKind.Immediate or EvalKind.Scalar)) return false;
        return context.Defaults!.TryAdd(storage.MetadataToken, rhs);
    }
}

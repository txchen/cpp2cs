using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class StraightCalls
{
    public static string? Prove(MethodContract contract, IMethodSymbol owner, Func<string, IMethodSymbol?> resolve,
        Func<string, INamedTypeSymbol?>? resolveType = null, bool expanded = false, ulong? staticOffset = null,
        Func<INamedTypeSymbol, ulong, IFieldSymbol?>? staticField = null, bool plainStores = false)
    {
        int calls = contract.Calls.Count(c => !TypedReturn.IsWriteBarrierHelper(c.RuntimeHelper));
        if (!BlockEvaluator.Supports(owner) || calls > (expanded ? 6 : 3) || !expanded && calls == 0 ||
            !Linearize(contract, out var ops, out var traps, out var trapSites, out bool tail) ||
            ops.Length > (expanded ? 80 : 40) ||
            contract.Unknowns.Any(u => u.Reason != "return value" && !(u.Reason == "identify the cold fault" && trapSites.Contains(u.Site))))
            return null;
        var context = new EvalContext(contract, owner, resolve, resolveType, staticOffset, staticField, false, plainStores);
        var state = BlockEvaluator.Start(owner);
        List<string> lines = [];
        if (!BlockEvaluator.Run(context, state, tail ? ops : ops[..^1], lines, traps) ||
            !BlockEvaluator.Finish(context, state, lines, tail) || lines.Count == 0) return null;
        return " { " + string.Join(' ', lines) + " }";
    }

    internal static string? FormatInvocation(string receiver, IMethodSymbol callee, List<string> args, INamedTypeSymbol from, bool isThisReceiver)
    {
        switch (callee.MethodKind)
        {
            case MethodKind.UserDefinedOperator when callee.ContainingType.ToDisplayString() == "UnityEngine.Object" &&
                callee.Name is "op_Equality" or "op_Inequality" && args.Count == 2:
                return args[0] + (callee.Name == "op_Equality" ? " == " : " != ") + args[1];
            case MethodKind.Conversion when callee.ContainingType.ToDisplayString() == "UnityEngine.Object" &&
                callee.Name == "op_Implicit" && callee.ReturnType.SpecialType == SpecialType.System_Boolean && args.Count == 1:
                return "(bool)" + args[0];
            case MethodKind.Conversion when callee.Name is "op_Implicit" or "op_Explicit" && args.Count == 1 && callee.Parameters.Length == 1 &&
                callee.ReturnType is INamedTypeSymbol target && TypedReturn.IsTypeAccessible(target, from):
                var source = callee.Parameters[0].Type;
                var other = SymbolEqualityComparer.Default.Equals(target, callee.ContainingType) ? source : target;
                if (other.GetMembers().OfType<IMethodSymbol>().Any(m => m.MethodKind == MethodKind.Conversion &&
                    m.Name is "op_Implicit" or "op_Explicit" && m.Parameters.Length == 1 &&
                    SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, source) &&
                    SymbolEqualityComparer.Default.Equals(m.ReturnType, target))) return null;
                return "(" + Declarations.Type(target) + ")(" + args[0] + ")";
            case MethodKind.Ordinary:
                if (!SyntaxFacts.IsValidIdentifier(callee.Name) && !SymbolEqualityComparer.Default.Equals(callee.ContainingAssembly, from.ContainingAssembly)) return null;
                string generic = !callee.IsGenericMethod ? "" : "<" + string.Join(", ", callee.TypeArguments.Select(t => Declarations.Type(t))) + ">";
                return receiver + "." + Declarations.Id(callee.Name) + generic + "(" + string.Join(", ", args) + ")";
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
            if (block.Instructions.Length == 0)
            {
                if (block.Edges is not [{ Kind: "next" } next]) return false;
                ip = next.Target;
                continue;
            }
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
}

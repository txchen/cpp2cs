using Iced.Intel;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class StructuredBody
{
    public static (string Body, string TierTag)? Prove(MethodContract contract, IMethodSymbol owner,
        Func<string, IMethodSymbol?> resolveMethod, Func<string, INamedTypeSymbol?> resolveType,
        ulong? staticOffset = null, Func<INamedTypeSymbol, ulong, IFieldSymbol?>? staticField = null, bool plainStores = false)
    {
        if (!BlockEvaluator.Supports(owner) || StructuredCfg.Build(contract, out var traps, out var trapSites) is not { } regions ||
            contract.Unknowns.Any(u => u.Reason != "return value" && !(u.Reason == "identify the cold fault" && trapSites.Contains(u.Site)))) return null;
        var context = new EvalContext(contract, owner, resolveMethod, resolveType, staticOffset, staticField, true, plainStores);
        bool early = false, diamond = false, cache = false, dispatch = false;
        int locals = 0;
        Dictionary<string, HashSet<ulong>> cases = [];
        var result = owner.ReturnsVoid ? Register.None : FieldBody.FieldLayout(owner.ReturnType).IsFloat ? Register.ZMM0 : Register.RAX;
        List<string> lines = [];
        if (!Emit(regions, BlockEvaluator.Start(owner), lines, out bool finished) || !finished) return null;
        string tier = dispatch ? "T1e" : cache ? "T1d" : diamond ? "T1c" : early ? "T1a" : "T1b";
        return (" { " + string.Join(' ', lines) + " }", tier);

        bool Merge(EvalState state, List<(EvalState State, List<string> Lines)> arms, List<string> output, ulong join)
        {
            var first = arms[0].State;
            if (arms.Any(a => a.State.Depth != first.Depth || a.State.Barrier != null || a.State.NullChecks.Count != 0 ||
                a.State.Saves.Count != first.Saves.Count || a.State.Saves.Any(s => first.Saves.GetValueOrDefault(s.Key) != s.Value))) return false;
            state.Depth = first.Depth;
            state.Saves = new(first.Saves);
            state.Flags = null;
            state.OptionalBarrier = null;
            state.Values.Clear();
            var live = StructuredCfg.LiveInputs(contract, join, result);
            foreach (var (reg, value) in first.Values)
            {
                if (!live.Contains(reg) || arms.Any(a => !a.State.Values.ContainsKey(reg))) continue;
                var values = arms.Select(a => a.State.Values[reg]).ToArray();
                if (values.All(v => v == value))
                {
                    state.Values[reg] = value;
                    continue;
                }
                var type = values.FirstOrDefault(v => v.Type != null)?.Type;
                if (type == null && reg == result) type = owner.ReturnType;
                if (type == null && values.FirstOrDefault(v => v.Kind == EvalKind.Scalar) is { } scalar)
                    type = resolveType(scalar.Width == 4 ? "System.Single" : "System.Double");
                if (type == null && values.All(v => v.Kind == EvalKind.Immediate && v.Width >= 4)) type = resolveType("System.Int32");
                if (type == null || values.Any(v => BlockEvaluator.Format(v, type) == null)) continue;
                string name = "_phi" + locals++;
                output.Add(Declarations.Type(type) + " " + name + ";");
                for (int i = 0; i < arms.Count; i++) arms[i].Lines.Add(name + " = " + BlockEvaluator.Format(values[i], type) + ";");
                state.Values[reg] = new(name, type, FieldBody.FieldLayout(type).Width);
            }
            return true;
        }

        bool Emit(Region[] sequence, EvalState state, List<string> output, out bool ends)
        {
            ends = false;
            foreach (var region in sequence)
            {
                if (ends) return false;
                if (region is BlockRegion block)
                {
                    if (!BlockEvaluator.Run(context, state, block.Instructions, output, traps)) return false;
                    continue;
                }
                if (region is ReturnRegion ret)
                {
                    if (!BlockEvaluator.Run(context, state, ret.Instructions, output, traps) || !BlockEvaluator.Finish(context, state, output, ret.TailCall)) return false;
                    ends = true;
                    continue;
                }
                if (state.Barrier != null || state.NullChecks.Count != 0) return false;
                if (region is SwitchRegion table)
                {
                    dispatch = true;
                    if (state.Values.GetValueOrDefault(table.Index) is not { Type: { } type, Kind: EvalKind.Expression } index ||
                        (type.TypeKind != TypeKind.Enum && type.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_UInt32)) ||
                        FieldBody.FieldLayout(type).Width != 4) return false;
                    foreach (var killed in table.Clobbered) state.Values.Remove(killed.GetFullRegister());
                    state.Flags = null;
                    List<(EvalState State, List<string> Lines)> arms = [];
                    foreach (var arm in table.Arms)
                    {
                        var copy = state.Copy();
                        List<string> body = [];
                        if (!Emit(arm.Body, copy, body, out bool exits) || arms.Count != 0 && ends != exits) return false;
                        arms.Add((copy, body));
                        ends = exits;
                    }
                    if (!ends && !Merge(state, arms, output, table.Join)) return false;
                    output.Add("switch (" + index.Expr + ") {");
                    for (int i = 0; i < arms.Count; i++)
                    {
                        foreach (long label in table.Arms[i].Cases)
                        {
                            if (TypedReturn.FormatConstant(type, unchecked((ulong)label)) is not string text) return false;
                            output.Add("case " + text + ":");
                        }
                        if (table.Arms[i].Default) output.Add("default:");
                        output.Add("{ " + string.Join(' ', arms[i].Lines) + (ends ? " }" : " break; }"));
                    }
                    output.Add("}");
                    continue;
                }
                var (branch, invert, yes, no) = region switch
                {
                    EarlyReturnRegion guard => (guard.Branch, !guard.ExitWhenTaken, guard.Exit, guard.Continuation),
                    IfThenRegion one => (one.Branch, !one.BodyWhenTaken, one.Body, Array.Empty<Region>()),
                    IfElseRegion both => (both.Branch, false, both.Taken, both.Otherwise),
                    _ => throw new InvalidOperationException()
                };
                if (BlockEvaluator.DecodeCondition(state.Flags, branch.Mnemonic, invert) is not string condition) return false;
                if (branch.Mnemonic is Mnemonic.Je or Mnemonic.Jne &&
                    state.Flags is { Left.Type: { } tested, Right.Kind: EvalKind.Immediate } comparison &&
                    (tested.TypeKind == TypeKind.Enum || tested.SpecialType is SpecialType.System_Int32 or SpecialType.System_UInt32))
                {
                    if (!cases.TryGetValue(comparison.Left.Expr, out var labels)) cases.Add(comparison.Left.Expr, labels = []);
                    labels.Add(comparison.Right.Bits);
                    dispatch |= labels.Count >= 3;
                }
                if (owner.ReturnType.IsReferenceType && state.Flags?.Left.Field is string field &&
                    state.Flags.Right is { Kind: EvalKind.Immediate, Bits: 0 } &&
                    contract.Fields.Any(f => f.Field == field && f.IsWrite && f.Type == DeclarationJoin.NativeName(owner.ReturnType))) cache = true;
                var taken = state.Copy();
                List<string> thenLines = [];
                if (!Emit(yes, taken, thenLines, out bool thenEnds)) return false;
                if (region is EarlyReturnRegion)
                {
                    if (!thenEnds) return false;
                    early |= owner.ReturnsVoid || contract.Calls.Length != 0 || contract.Fields.Any(f => f.IsWrite);
                    output.Add("if (" + condition + ") { " + string.Join(' ', thenLines) + " }");
                    if (!Emit(no, state, output, out ends)) return false;
                    continue;
                }
                var other = state.Copy();
                List<string> elseLines = [];
                if (!Emit(no, other, elseLines, out bool elseEnds) || thenEnds != elseEnds) return false;
                ends = thenEnds;
                if (!ends && !Merge(state, [(taken, thenLines), (other, elseLines)], output, region is IfThenRegion single ? single.Join : ((IfElseRegion)region).Join)) return false;
                diamond |= owner.ReturnsVoid || contract.Fields.Any(f => f.IsWrite) || !ends && contract.Calls.Length != 0;
                string statement = "if (" + condition + ") { " + string.Join(' ', thenLines) + " }";
                if (elseLines.Count != 0) statement += " else { " + string.Join(' ', elseLines) + " }";
                output.Add(statement);
            }
            return true;
        }
    }
}

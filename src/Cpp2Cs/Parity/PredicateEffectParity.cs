using Iced.Intel;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class PredicateEffectParity
{
    const string Code = "PREDICATE_EFFECT_MISMATCH";
    record Test(ulong Site, ulong Block, string Source, string Relation, ulong Yes, ulong No);
    record Effect(ulong Site, string Name);
    record Pair(Test First, string[] Sources, bool Disjunction, string Formula, ulong Pass, ulong Fail);

    internal static string? GuardKey(MethodContract body, BoolGuardBranch guard)
    {
        if (guard.Kind == "field")
        {
            if (body.Fields.Where(f => f.DeclaringType + "::" + f.Field == guard.Key).ToArray() is not
                [{ Access: OpAccess.Read, Receiver: "this" or "static", Type: "System.Boolean" } read]) return null;
            return read.Receiver + ":" + guard.Key;
        }
        if (guard.Kind != "call" || body.Calls.Where(c => Target(c) == guard.Key).ToArray() is not [var call] ||
            body.Calls.Any(c => c.Candidates.Length > 1 && c.Candidates.Any(n => CallSite.Signature(n) == guard.Key))) return null;
        return Path(body, new("result", guard.Key, Origin: $"call:{call.Site}"));
    }

    static IEnumerable<Test> Tests(MethodContract body, CilBody? il)
    {
        foreach (var g in body.BoolGuardBranches)
            if (body.Flow.FirstOrDefault(b => b.Sites.Contains(g.Site)) is { } block && GuardKey(body, g) is string key)
                yield return new(g.Site, block.Start, key, "true", g.TrueTarget, g.FalseTarget);

        foreach (var p in body.Predicates)
            if (p.BoolParameter is string arg && p.Condition is Mnemonic.Je or Mnemonic.Jne &&
                body.Flow.FirstOrDefault(b => b.Sites.Contains(p.Site)) is { } block)
            {
                bool taken = (p.Condition == Mnemonic.Jne) != p.InvertedParameter;
                yield return new(p.Site, block.Start, arg, "true", taken ? p.Taken : p.Fallthrough, taken ? p.Fallthrough : p.Taken);
            }

        foreach (var n in body.NumericCompares)
        {
            if (n.IsFloat || n.Kind is not ("param-const" or "field-const") || n.DirectBoolOnSecond != null ||
                body.Flow.FirstOrDefault(b => b.Sites.Contains(n.Site)) is not { } block ||
                body.Predicates.FirstOrDefault(p => p.Site == n.Site)?.Condition is not
                    (Mnemonic.Je or Mnemonic.Jne or Mnemonic.Jg or Mnemonic.Jge or Mnemonic.Jl or Mnemonic.Jle)) continue;
            if (n.Kind == "field-const" && body.Fields.Where(f => f.Receiver + "." + f.Field == n.OperandKey).ToArray() is not
                [{ Type: "System.Int32", Receiver: "this", Access: OpAccess.Read }]) continue;
            yield return new(n.Site, block.Start, n.OperandKey, n.IsEquality ? $"== {n.IntConstant}" : $"<= {n.IntCutPoint}", n.FirstTarget, n.SecondTarget);
        }

        foreach (var p in body.Predicates)
        {
            if (body.Flow.FirstOrDefault(b => b.Sites.Contains(p.Site)) is not { } block ||
                body.Fields.Where(f => block.Sites.Contains(f.Site)).ToArray() is not [{ Access: OpAccess.Read, DeclaringType: not null } field] ||
                body.Fields.Count(f => f.DeclaringType == field.DeclaringType && f.Field == field.Field) != 1 ||
                Producer(body, field.Receiver) is not { } producer || Target(producer) is not string name ||
                body.Calls.Count(c => Target(c) == name) != 1) continue;
            int value;
            if (il == null)
            {
                if (p.Flags is not { Mnemonic: Mnemonic.Cmp } cmp) continue;
                var code = body.Blocks.FirstOrDefault(b => b.Start == block.Start);
                if (cmp.Op0Kind == OpKind.Memory)
                {
                    if (cmp.IP != field.Site || cmp.MemorySize.GetSize() != 4) continue;
                }
                else if (cmp.Op0Kind != OpKind.Register || Definition(code, cmp, cmp.Op0Register) is not
                    { Mnemonic: Mnemonic.Mov, Op1Kind: OpKind.Memory } load || load.IP != field.Site ||
                    load.MemorySize.GetSize() != 4) continue;
                if (cmp.Op1Kind is OpKind.Immediate8to32 or OpKind.Immediate32) value = unchecked((int)cmp.GetImmediate(1));
                else if (cmp.Op1Kind == OpKind.Register && Definition(code, cmp, cmp.Op1Register) is
                    { Mnemonic: Mnemonic.Mov, Op1Kind: OpKind.Immediate32 } constant)
                    value = unchecked((int)constant.Immediate32);
                else continue;
            }
            else if (body.FieldTests.FirstOrDefault(t => t.Site == p.Site && t.Read == field.Site) is { } test)
            {
                if (!int.TryParse(test.Constant, out value) || (test.Outcomes & 7) != (p.Condition switch
                    {
                        Mnemonic.Je => 2, Mnemonic.Jne => 5, Mnemonic.Jg => 4, Mnemonic.Jle => 3,
                        Mnemonic.Jl => 1, Mnemonic.Jge => 6, _ => -1
                    })) continue;
            }
            else
            {
                if (p.Condition is not (Mnemonic.Je or Mnemonic.Jne) ||
                    il.Instructions.LastOrDefault(i => (ulong)i.Offset < p.Site && i.Op.Name != "nop") is not { } read ||
                    (ulong)read.Offset != field.Site || !il.Instructions.Any(i => (ulong)i.Offset == p.Site &&
                        i.Op.Name is "brtrue" or "brtrue.s" or "brfalse" or "brfalse.s")) continue;
                value = 0;
            }
            bool eq = p.Condition is Mnemonic.Je or Mnemonic.Jne;
            if (!eq && (field.Type != "System.Int32" || p.Condition is not (Mnemonic.Jg or Mnemonic.Jle or Mnemonic.Jl or Mnemonic.Jge))) continue;
            long cut = p.Condition is Mnemonic.Jl or Mnemonic.Jge ? (long)value - 1 : value;
            bool taken = p.Condition is Mnemonic.Je or Mnemonic.Jle or Mnemonic.Jl;
            yield return new(p.Site, block.Start, $"{name}.{field.DeclaringType}::{field.Field}", eq ? $"== {value}" : $"<= {cut}",
                taken ? p.Taken : p.Fallthrough, taken ? p.Fallthrough : p.Taken);
        }
    }

    static Instruction? Definition(BasicBlock? block, Instruction cmp, Register register)
    {
        if (block == null || !register.IsGPR32()) return null;
        var info = new InstructionInfoFactory();
        Instruction? definition = null;
        foreach (var op in block.Instructions)
        {
            if (op.IP == cmp.IP) return definition;
            if (op.Mnemonic == Mnemonic.Call) definition = null;
            else if (info.GetInfo(op).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == register.GetFullRegister() &&
                r.Access is not (OpAccess.Read or OpAccess.CondRead)))
                definition = op.Op0Kind == OpKind.Register && op.Op0Register == register ? op : null;
        }
        return null;
    }

    static IEnumerable<Effect> Effects(MethodContract body)
    {
        foreach (var call in body.Calls)
        {
            if (Target(call) is not string target || target.Contains("::op_", StringComparison.Ordinal) ||
                target.Contains("::get_", StringComparison.Ordinal) || target.Contains("::.ctor(", StringComparison.Ordinal)) continue;
            var literals = call.Arguments.Where(a => a.Value?.Kind == "usage").Select(a => a.Value!.Text).ToArray();
            yield return new(call.Site, target + (literals.Length == 0 ? "" : System.Text.Json.JsonSerializer.Serialize(literals)));
        }
        foreach (var f in body.Fields)
            if (f.IsWrite && f.Receiver is "this" or "static" && f.DeclaringType != null && !f.Field.Contains('<'))
                yield return new(f.Site, $"write {f.Receiver}:{f.DeclaringType}::{f.Field}");
        foreach (var r in body.Returns)
            if (r.Value is "0" or "1") yield return new(r.Site, $"return {r.Value}");
    }

    static bool Forced(MethodContract body, Dictionary<ulong, ContractBlock> blocks, ulong start, ulong site)
    {
        for (int i = 0; i < 6 && blocks.TryGetValue(start, out var block); i++)
        {
            if (block.Sites.Contains(site)) return true;
            if (block.Edges is [var edge]) start = edge.Target;
            else if (block.Edges.Length == 2 && body.Predicates.FirstOrDefault(p => block.Sites.Contains(p.Site)) is
                { IsNullTrap: true, Condition: Mnemonic.Je } trap) start = trap.Fallthrough;
            else break;
        }
        return false;
    }

    static bool Never(MethodContract body, Dictionary<ulong, ContractBlock> blocks, Test test, ulong start, ulong site) =>
        !blocks[test.Block].Sites.Contains(site) &&
        BranchPolarityParity.MayReach(blocks, start == test.Yes ? test.No : test.Yes, site, test.Block) &&
        !BranchPolarityParity.MayReach(blocks, start, site, test.Block) &&
        !BranchPolarityParity.MayReach(blocks, body.Entry, site, test.Block);

    static IEnumerable<Pair> Pairs(Test[] tests)
    {
        foreach (var first in tests)
        foreach (var second in tests)
        {
            if (first.Source == second.Source || first.Block == second.Block ||
                tests.Count(t => t.Source == first.Source) != 1 || tests.Count(t => t.Source == second.Source) != 1) continue;
            bool onTrue = first.Yes == second.Block;
            if (!onTrue && first.No != second.Block) continue;
            ulong shared = onTrue ? first.No : first.Yes;
            if (second.Yes != shared && second.No != shared) continue;
            string Term(Test t, bool positive) => $"{(positive ? "" : "!")}({t.Source} {t.Relation})";
            foreach (bool common in new[] { false, true })
            {
                var terms = new[] { Term(first, onTrue != common), Term(second, (second.Yes == shared) == common) };
                ulong other = second.Yes == shared ? second.No : second.Yes;
                yield return new(first, [.. new[] { first.Source, second.Source }.Order(StringComparer.Ordinal)], common,
                    string.Join(common ? " || " : " && ", terms.Order(StringComparer.Ordinal)), common ? shared : other, common ? other : shared);
            }
        }
    }

    internal static Finding? Compare(MethodContract native, MethodContract cil, CilBody il, ulong imageBase, Action<string>? compared = null)
    {
        if (!native.CompleteExtent || native.Predicates.Length == 0 || cil.Predicates.Length == 0 ||
            native.Flow.Length > 200 || cil.Flow.Length > 200 || native.Flow.Length == 0 || cil.Flow.Length == 0) return null;
        if ((!cil.CompleteExtent || native.OpaqueHandler || cil.OpaqueHandler) &&
            (!cil.OpaqueHandler || il.Regions.Length == 0 || cil.Unknowns.Length != il.Regions.Length ||
             il.Regions.Any(r => r.Kind != System.Reflection.Metadata.ExceptionRegionKind.Finally ||
                !cil.Unknowns.Any(u => u.Site == (ulong)r.HandlerOffset)))) return null;
        var a = Tests(native, null).ToArray();
        var b = Tests(cil, il).ToArray();
        if (a.Length == 0 || b.Length == 0) return null;
        var left = native.Flow.ToDictionary(x => x.Start);
        var right = cil.Flow.ToDictionary(x => x.Start);
        if (left.Values.SelectMany(x => x.Edges).Any(e => e.Kind != "tail call" && !left.ContainsKey(e.Target)) ||
            right.Values.SelectMany(x => x.Edges).Any(e => !right.ContainsKey(e.Target))) return null;
        static IEnumerable<Effect> Unique(IEnumerable<Effect> effects) => effects.GroupBy(e => e.Name).Where(g => g.Count() == 1).Select(g => g.First());
        var effects = Unique(Effects(native)).Join(Unique(Effects(cil)), e => e.Name, e => e.Name, (x, y) => (x, y)).ToArray();

        var beforePairs = Pairs(a).ToArray();
        var afterPairs = Pairs(b).ToArray();
        if (a.Length == 2 && b is [var single] && cil.CompleteExtent && !native.OpaqueHandler &&
            native.Predicates.Count(p => !p.IsNullTrap) == 2 && cil.Predicates.Length == 1)
        {
            foreach (var pair in beforePairs)
            {
                if (!pair.Sources.Contains(single.Source) || !a.Any(t => t.Source == single.Source && t.Relation == single.Relation)) continue;
                foreach (var (l, r) in effects)
                foreach (bool positive in new[] { true, false })
                {
                    if (!Forced(native, left, pair.Pass, l.Site) || !Never(native, left, pair.First, pair.Fail, l.Site) ||
                        !Forced(cil, right, positive ? single.Yes : single.No, r.Site) ||
                        !Never(cil, right, single, positive ? single.No : single.Yes, r.Site)) continue;
                    compared?.Invoke(Code);
                    return Difference(native, imageBase, pair.First.Site, Code, $"{pair.Formula} enables {l.Name}",
                        $"{(positive ? "" : "!")}({single.Source} {single.Relation}) enables {r.Name}");
                }
            }
        }
        foreach (var x in beforePairs)
        foreach (var y in afterPairs)
        {
            if (!x.Sources.SequenceEqual(y.Sources) || x.Disjunction == y.Disjunction) continue;
            foreach (var (l, r) in effects)
            {
                if (BranchPolarityParity.MayReach(left, native.Entry, l.Site, x.First.Block) ||
                    BranchPolarityParity.MayReach(right, cil.Entry, r.Site, y.First.Block) ||
                    BranchPolarityParity.MayReach(left, x.Fail, l.Site, x.First.Block) ||
                    BranchPolarityParity.MayReach(right, y.Fail, r.Site, y.First.Block) ||
                    !BranchPolarityParity.MayReach(left, x.Pass, l.Site, x.First.Block) ||
                    !BranchPolarityParity.MayReach(right, y.Pass, r.Site, y.First.Block)) continue;
                compared?.Invoke(Code);
                return Difference(native, imageBase, x.First.Site, Code, $"{x.Formula} enables {l.Name}", $"{y.Formula} enables {l.Name}");
            }
        }
        if (!cil.CompleteExtent || native.OpaqueHandler || cil.OpaqueHandler) return null;
        foreach (var x in a)
        foreach (var y in b)
        {
            bool changedField = x.Source != y.Source && x.Source.StartsWith("this:", StringComparison.Ordinal) &&
                y.Source.StartsWith("this:", StringComparison.Ordinal) && a.Length == 1 && b.Length == 1;
            if (!changedField && (x.Source != y.Source || a.Count(t => t.Source == x.Source) != 1 || b.Count(t => t.Source == y.Source) != 1)) continue;
            bool boundary = x.Relation != y.Relation && x.Relation.StartsWith("<= ", StringComparison.Ordinal) &&
                y.Relation.StartsWith("<= ", StringComparison.Ordinal) && long.TryParse(x.Relation.AsSpan(3), out long m) &&
                long.TryParse(y.Relation.AsSpan(3), out long n) && (m + 1 == n || n + 1 == m);
            if (x.Relation != y.Relation && !boundary) continue;
            string code = changedField ? "VALUE_ORIGIN_PATH_MISMATCH" : Code;
            foreach (var (l, r) in effects)
            foreach (bool yes in new[] { true, false })
            {
                bool forceA = Forced(native, left, yes ? x.Yes : x.No, l.Site);
                bool forceB = Forced(cil, right, yes ? y.Yes : y.No, r.Site);
                if (!forceA && !forceB) continue;
                compared?.Invoke(code);
                string Before(Test test) => test.Relation == "true" ? $"{test.Source} = {yes}" : $"({test.Source} {test.Relation}) = {yes}";
                if (changedField || boundary)
                {
                    if (forceA && forceB && Never(native, left, x, yes ? x.No : x.Yes, l.Site) && Never(cil, right, y, yes ? y.No : y.Yes, r.Site))
                        return Difference(native, imageBase, x.Site, code, $"{Before(x)} reaches {l.Name}", $"{Before(y)} reaches {l.Name}");
                }
                else if (forceA != forceB && (forceA ? Never(cil, right, y, yes ? y.Yes : y.No, r.Site) : Never(native, left, x, yes ? x.Yes : x.No, l.Site)))
                    return Difference(native, imageBase, x.Site, code, $"{Before(x)} {(forceA ? "reaches" : "skips")} {l.Name}", $"{Before(y)} {(forceB ? "reaches" : "skips")} {l.Name}");
            }
        }
        return null;
    }
}

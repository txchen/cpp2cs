using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class ExpressionParity
{
    const string Predicate = "PREDICATE_EFFECT_MISMATCH";
    sealed record Anchor(string Name, CallSite Left, CallSite Right, Value?[] Before, Value?[] After);

    static bool ListAppend(string name) =>
        CalleeEquivalence.NormalizeBcl(name).StartsWith("mscorlib.dll!System.Collections.Generic.List`1<", StringComparison.Ordinal) &&
        name.Contains(">::Add(", StringComparison.Ordinal);

    static IEnumerable<Anchor> Anchors(MethodContract native, MethodContract cil, Flow a, Flow b,
        MetadataReader reader, CilBody il)
    {
        var direct = native.Blocks.SelectMany(block => block.Instructions)
            .Where(i => i.Code is Iced.Intel.Code.Call_rel32_64 or Iced.Intel.Code.Jmp_rel32_64).Select(i => i.IP).ToHashSet();
        var peers = cil.Calls.ToLookup(Target);
        var instructions = il.Instructions.ToDictionary(i => (ulong)i.Offset);
        foreach (var group in native.Calls.GroupBy(Target))
        {
            if (group.Key is not string name || group.ToArray() is not [var left] || peers[name].ToArray() is not [var right] ||
                !direct.Contains(left.Site) || left.Slot != null || left.Dispatch != null || left.Result == null ||
                !CallEvidence.Direct(left) && !ListAppend(name) || !CallEvidence.Direct(right) ||
                !CallEvidence.Unambiguous(native, [left], name) || !CallEvidence.Unambiguous(cil, [right], name) ||
                !instructions.TryGetValue(right.Site, out var op) || op.Op.Name is not ("call" or "callvirt") ||
                op.Op.Name == "callvirt" && !ListAppend(name) && (op.Member.Kind != HandleKind.MethodDefinition ||
                    reader.GetMethodDefinition((MethodDefinitionHandle)op.Member).Attributes.HasFlag(System.Reflection.MethodAttributes.Virtual)) ||
                !a.Facts.Inputs.TryGetValue(left.Site, out var before) || !b.Facts.Inputs.TryGetValue(right.Site, out var after) ||
                before.Length != after.Length || left.Result!.Type != right.Result!.Type ||
                !left.Arguments.Where(p => p.Role != "result").Zip(right.Arguments).All(p => CallEvidence.SameSlot(p.First, p.Second))) continue;
            yield return new(name, left, right, before, after);
        }
    }

    static bool SameInputs(Anchor anchor, int except = -1, Anchor? producer = null)
    {
        for (int i = 0; i < anchor.Before.Length; i++)
        {
            if (i == except) continue;
            if (producer != null && anchor.Before[i] is { Op: "call" } left && anchor.After[i] is { Op: "call" } right &&
                left.Site == producer.Left.Site && right.Site == producer.Right.Site) continue;
            if (anchor.Before[i] is not { Pure: true } x || anchor.After[i] is not { Pure: true } y ||
                x.Text != y.Text || x.Type != y.Type || x.Nodes().Any(n => n.Op is "call" or "index")) return false;
        }
        return true;
    }

    static bool Straight(Flow flow, ulong start, ulong end)
    {
        for (int i = 0; i < flow.Blocks.Count; i++)
        {
            if (start == end) return true;
            if (!flow.Blocks.TryGetValue(start, out var block) || block.Edges is not [{ Kind: not "tail call" } edge]) break;
            start = edge.Target;
        }
        return false;
    }

    static (Guard Guard, Value Test)? Gate(Flow flow, ulong end)
    {
        (Guard, Value)? result = null;
        foreach (var guard in flow.Facts.Guards)
        {
            if (flow.AtEffect(guard, end) is not { } test) continue;
            if (result != null) return null;
            if (!Straight(flow, test == guard.Test ? guard.Yes : guard.No, end)) return null;
            result = (guard, test);
        }
        return result;
    }

    static Value? NegatedOperand(Value value) => value switch
    {
        { Op: "neg", A: { } x } when x.Type == value.Type => x,
        { Op: "-", A: { Op: "number", Name: "0" }, B: { } x } when x.Type == value.Type => x,
        _ => null
    };

    static bool Variable(Value x, Value y, Flow a, Flow b)
    {
        if (x.Type != y.Type || x.Type is not (Int or Float or Double) || x.Text != y.Text || x.Op != y.Op) return false;
        if (x.Op == "arg") return true;
        if (x is not { Op: "field", A.Op: "arg" } || y.A?.Type != x.A.Type || x.Name.Contains('<')) return false;
        return !a.Facts.Stores.Concat(b.Facts.Stores).Any(s => s.Field.Name == x.Name);
    }

    static bool Negation(Value x, Value y, Flow a, Flow b) =>
        NegatedOperand(x) is { } left && Variable(left, y, a, b) ||
        NegatedOperand(y) is { } right && Variable(x, right, a, b);

    static bool BoundaryFlip(Value x, Value y, Flow a, Flow b, ulong? effect = null, ulong? peer = null)
    {
        if (x.Op is not ("<" or "<=" or ">" or ">=") || y.Op is not ("<" or "<=" or ">" or ">=") ||
            x.Op.Length == y.Op.Length || x.Name != y.Name ||
            x.A is not { } left || x.B is not { } right || y.A is not { } first || y.B is not { } second ||
            left.Type is not (Int or UInt or Float or Double) || left.Type != right.Type ||
            left.Text == right.Text || left.Op == "number" || !x.Pure || !y.Pure) return false;
        if (x.Op[0] != y.Op[0]) (first, second) = (second, first);

        static bool Stable(Flow flow, ulong? sink) => flow.Facts.Barriers.Count == 0 ||
            sink is ulong block && flow.Facts.Barriers.All(flow.Blocks[block].Sites.Contains);
        static IEnumerable<string> Inputs(Value v) => v.Op switch
        {
            "arg" or "field" => [v.Text],
            "+" or "-" => Inputs(v.A!).Concat(Inputs(v.B!)),
            _ => []
        };
        if (Inputs(left).Intersect(Inputs(right)).Any()) return false;
        if (left.Op is not ("arg" or "field") && right.Op is not ("arg" or "field") &&
            !(left.Type == Int && Inputs(left).Count() == 1 && right.Op == "number")) return false;

        bool Same(Value p, Value q)
        {
            if (p.Type != q.Type || p.Op != q.Op || p.Name != q.Name) return false;
            return p.Op switch
            {
                "arg" or "number" => true,
                "field" => Variable(p, q, a, b) && Stable(a, effect) && Stable(b, peer),
                "+" or "-" => Same(p.A!, q.A!) && Same(p.B!, q.B!),
                _ => false
            };
        }
        return Same(left, first) && Same(right, second);
    }

    static bool ChangedGuard(Value x, Value y, Flow a, Flow b)
    {
        if (x.A == null || y.A == null || x.B is not { Op: "number" } m || y.B is not { Op: "number" } n ||
            m.Type != x.A.Type || n.Type != y.A.Type || m.Type != n.Type) return false;
        if (x.Op is "==" or "!=") return x.Op == y.Op && m.Name != "0" && n.Name != "0" && m.Name != n.Name &&
            m.Type == Int && Variable(x.A, y.A, a, b);
        if (x.Op is not ("<" or "<=" or ">" or ">=") || y.Op is not ("<" or "<=" or ">" or ">=") || x.Op[0] != y.Op[0]) return false;
        if (m.Name == n.Name && x.Op == y.Op) return Negation(x.A, y.A, a, b);
        if (!Variable(x.A, y.A, a, b) || m.Name == n.Name || m.Name is "0" or "-0" || n.Name is "0" or "-0") return false;
        static double Cut(Value number, string op)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            double value = number.Type == Float ? float.Parse(number.Name, culture) : double.Parse(number.Name, culture);
            if (op is "<" or ">=") return value;
            return number.Type switch { Float => MathF.BitIncrement((float)value), Double => Math.BitIncrement(value), _ => value + 1 };
        }
        return Cut(m, x.Op) != Cut(n, y.Op);
    }

    static string? ResultGate(Flow flow, ulong entry, ulong producer, ulong consumer)
    {
        var start = flow.Blocks.Values.First(f => f.Sites.Contains(producer));
        var end = flow.Blocks.Values.First(f => f.Sites.Contains(consumer));
        if (start == end) return Array.IndexOf(start.Sites, producer) < Array.IndexOf(start.Sites, consumer) ? "always" : null;
        if (flow.Reaches(entry, end.Start, start.Start)) return null;
        if (Straight(flow, start.Start, end.Start)) return "always";
        var block = start;
        for (int i = 0; block.Edges is [{ Kind: not "tail call" } next]; i++)
            if (i >= flow.Blocks.Count || !flow.Blocks.TryGetValue(next.Target, out block)) return null;
        if (flow.Facts.Guards.FirstOrDefault(g => block.Sites.Contains(g.Site)) is not { } gate ||
            flow.AtEffect(gate, end.Start) is not { } test || !Straight(flow, test == gate.Test ? gate.Yes : gate.No, end.Start)) return null;
        return test switch
        {
            { Op: "call", Type: Bool, Site: var site } when site == producer => "nonzero",
            { Op: "!", A: { Op: "call", Type: Bool, Site: var site } } when site == producer => "zero",
            { Op: "==" or "!=", A: { Op: "call", Site: var site }, B: { Op: "number", Name: "0" } }
                when site == producer => test.Op == "==" ? "zero" : "nonzero",
            _ => null
        };
    }

    static IEnumerable<Finding> EffectChanges(MethodContract native, MethodContract cil, Flow a, Flow b,
        Dictionary<string, ulong> effects, Dictionary<string, ulong> peers,
        PEReader pe, CilBody il, ulong imageBase, Action<string>? compared)
    {
        if (a.Facts.Stores.Count == 0 && a.Facts.Calls.Count == 0 || b.Facts.Stores.Count == 0 && b.Facts.Calls.Count == 0)
            yield break;
        bool cycle = ControlFlow.HasCycle(native.Flow);
        if (cycle != ControlFlow.HasCycle([.. b.Blocks.Values])) yield break;
        var reader = pe.GetMetadataReader();
        var anchors = Anchors(native, cil, a, b, reader, il).ToArray();
        if (cycle)
        {
            if (LoopDirection(native, a, b, anchors, imageBase, compared) is { } change) yield return change;
            yield break;
        }
        var aligned = anchors.Where(p => SameInputs(p)).ToArray();
        if (EffectOrder(native, cil, a, b, aligned, pe, il, imageBase, compared) is { } order)
            yield return order;
        foreach (var (name, block) in effects)
        {
            if (!peers.TryGetValue(name, out ulong peer) || !name.StartsWith("write ", StringComparison.Ordinal) &&
                !aligned.Any(p => CalleeEquivalence.NormalizeBcl(p.Name) == name)) continue;
            if (Gate(a, block) is not { } x || Gate(b, peer) is not { } y) continue;
            compared?.Invoke(Predicate);
            if (Straight(a, native.Entry, a.Blocks.Values.First(p => p.Sites.Contains(x.Guard.Site)).Start) &&
                Straight(b, cil.Entry, b.Blocks.Values.First(p => p.Sites.Contains(y.Guard.Site)).Start) &&
                BoundaryFlip(x.Test, y.Test, a, b, block, peer))
            {
                compared?.Invoke(Direction);
                yield return Difference(native, imageBase, x.Guard.Site, Direction, $"{x.Test.Text} enables {name}", $"{y.Test.Text} enables {name}");
            }
            else if (ChangedGuard(x.Test, y.Test, a, b))
                yield return Difference(native, imageBase, x.Guard.Site, Predicate, $"{x.Test.Text} enables {name}", $"{y.Test.Text} enables {name}");
        }
        foreach (var effect in anchors)
        {
            for (int i = 0; i < effect.Before.Length; i++)
            {
                if (effect.Before[i] is not { } x || effect.After[i] is not { } y || !Negation(x, y, a, b) || !SameInputs(effect, i) ||
                    effect.Right.Arguments[i].Type != x.Type || !CallEvidence.SameArm(native, effect.Left, cil, effect.Right)) continue;
                compared?.Invoke(Arithmetic);
                int slot = i - (effect.Right.Arguments[0].Role == "receiver" ? 1 : 0);
                yield return Difference(native, imageBase, effect.Left.Site, Arithmetic, $"{effect.Name} argument {slot}: {x.Text}", y.Text);
            }
        }
        var tested = a.Facts.Guards.SelectMany(g => g.Test.Nodes()).Where(v => v.Op == "call").Select(v => v.Site).ToHashSet();
        var checkedResults = b.Facts.Guards.SelectMany(g => g.Test.Nodes()).Where(v => v.Op == "call").Select(v => v.Site).ToHashSet();
        foreach (var producer in aligned)
        {
            if (!tested.Contains(producer.Left.Site) && !checkedResults.Contains(producer.Right.Site)) continue;
            if (producer.Right.Result!.Type is not (Bool or Int or UInt))
            {
                var member = il.Instructions.First(i => (ulong)i.Offset == producer.Right.Site).Member;
                var provider = CilContract.ReferenceKind.Instance;
                bool reference = member.Kind switch
                {
                    HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)member).DecodeSignature(provider, null).ReturnType,
                    HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)member).DecodeMethodSignature(provider, null).ReturnType,
                    _ => false
                };
                if (!reference) continue;
            }
            foreach (var consumer in anchors)
            {
                if (producer == consumer || !SameInputs(consumer, producer: producer) ||
                    ResultGate(a, native.Entry, producer.Left.Site, consumer.Left.Site) is not string before ||
                    ResultGate(b, cil.Entry, producer.Right.Site, consumer.Right.Site) is not string after) continue;
                compared?.Invoke(Predicate);
                if (before != after) yield return Difference(native, imageBase, consumer.Left.Site, Predicate,
                    $"{producer.Name} result: {before} enables {consumer.Name}", $"{after} enables {consumer.Name}");
            }
        }
    }
}

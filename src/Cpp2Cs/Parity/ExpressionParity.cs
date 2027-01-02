using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class ExpressionParity
{
    const string FieldCode = "FIELD_IDENTITY_MISMATCH", Arithmetic = "ARITHMETIC_OP_MISMATCH",
        Direction = "COMPARE_DIRECTION_MISMATCH", Writes = "GUARDED_FIELD_WRITE_MISMATCH";

    internal static Finding? ComparisonHelper(MethodContract parent, MethodContract child, CilFamily family, PEReader pe,
        ulong imageBase, Slice? metadata)
    {
        const string prefix = "mscorlib.dll!System.Comparison`1<";
        if (!child.Signature.EndsWith(")->System.Int32", StringComparison.Ordinal) ||
            parent.Calls.Where(c => c.Candidates.Any(n => CalleeEquivalence.NormalizeBcl(n).StartsWith(prefix, StringComparison.Ordinal)))
                .ToArray() is not [{ Candidates: [var ctor], Arguments: [_, _, { Value: { Kind: "method" or "method pointer" } pointer }] }] ||
            !ctor.Contains("::.ctor(", StringComparison.Ordinal) || pointer.Text != child.Signature && !pointer.Text.StartsWith(child.Signature + " [", StringComparison.Ordinal) ||
            family.Bodies.Where(b => b.Identity.OwnerKey == null).ToArray() is not [var owner] ||
            owner.Delegates.Where(d => CalleeEquivalence.NormalizeBcl(d.Constructor) == CalleeEquivalence.NormalizeBcl(ctor))
                .ToArray() is not [{ Target.Kind: "null" } binding] ||
            !binding.Method.EndsWith(child.Signature[child.Signature.IndexOf('(')..], StringComparison.Ordinal)) return null;
        var reader = pe.GetMetadataReader();
        var names = new CallNames(reader);
        var root = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle((int)owner.Identity.Token & 0xffffff));
        if (root.RelativeVirtualAddress == 0) return null;
        var code = CilBody.Read(pe.GetMethodBody(root.RelativeVirtualAddress), reader);
        if (code.Instructions.Where(i => i.Op.Name == "ldftn" && i.Member.Kind == HandleKind.MethodDefinition &&
            names.Method(i.Member) == binding.Method).ToArray() is not [var load]) return null;
        var handle = (MethodDefinitionHandle)load.Member;
        var def = reader.GetMethodDefinition(handle);
        if (def.RelativeVirtualAddress == 0 || def.GetDeclaringType() != root.GetDeclaringType() ||
            def.DecodeSignature(names, default).Header.IsInstance) return null;
        var il = CilBody.Read(pe.GetMethodBody(def.RelativeVirtualAddress), reader);
        return Compare(child, CilContract.Read(pe, handle, decoded: il), il, pe, handle, imageBase, metadata, nativeInstance: true)
            .FirstOrDefault(f => f.Code == Direction);
    }

    internal static Finding[] Compare(MethodContract native, MethodContract candidate, CilBody il, PEReader pe,
        MethodDefinitionHandle handle, ulong imageBase, Slice? metadata = null, Action<string>? compared = null,
        bool? nativeInstance = null)
    {
        if (!native.CompleteExtent || native.Flow.Length == 0 || native.Layout == null ||
            native.Flow.Any(b => b.Sites.Length == 0 && b.Edges.Length > 1) ||
            il.Regions.Any(r => r.Kind == ExceptionRegionKind.Filter)) return [];
        var reader = pe.GetMetadataReader();
        var sig = reader.GetMethodDefinition(handle).DecodeSignature(new CallNames(reader), default);
        if (NativeFlow(native, sig.ReturnType, nativeInstance ?? sig.Header.IsInstance, metadata) is not { } a ||
            ManagedFlow(pe, handle, il, candidate) is not { } b) return [];
        a.Choices();
        b.Choices();
        Dictionary<string, Finding> findings = [];
        void Report(string code, ulong site, string sink, string expected, string actual)
        {
            compared?.Invoke(code);
            findings.TryAdd(code, Difference(native, imageBase, site, code, sink + ": " + expected, sink + ": " + actual));
        }
        void Check(ulong site, string sink, Value left, Value right)
        {
            if (left.Nodes().Any(n => n.Op == "field") && right.Nodes().Any(n => n.Op == "field"))
            {
                compared?.Invoke(FieldCode);
                if (Siblings(left, right))
                {
                    Report(FieldCode, site, sink, left.Text, right.Text);
                    return;
                }
            }
            if (left.Type == Bool || left.Nodes().Any(n => n.Op is "compare" or "signResult"))
            {
                compared?.Invoke(Direction);
                if (Reversed(left, right) || Boundary(left, right, a, b)) Report(Direction, site, sink, left.Text, right.Text);
            }
            if (left.Type == right.Type && left.Pure && right.Pure && Numeric(left.Type) &&
                (MathOp(left.Op) || MathOp(right.Op)))
            {
                compared?.Invoke(Arithmetic);
                if (Drift(left, right)) Report(Arithmetic, site, sink, left.Text, right.Text);
            }
        }

        var before = Uses(a.Facts);
        var after = Uses(b.Facts);
        foreach (var (sink, use) in before)
        {
            if (!after.TryGetValue(sink, out var peer) || use.Expression is not { } x || peer.Expression is not { } y) continue;
            Check(use.Site, sink, x, y);
        }
        var anchors = Anchors(native, candidate, a, b, reader, il).ToArray();
        var local = LocalChanges(native, candidate, il, anchors, sig, a, b, imageBase, compared)
            .Where(f => !findings.TryGetValue(f.Code, out var previous) || previous.Site != f.Site);
        var effects = Effects(a);
        var peers = Effects(b);
        foreach (var guard in a.Facts.Guards)
        {
            if (guard.Test.Pure && (a.Facts.Stores.Count > 0 || b.Facts.Stores.Count > 0) &&
                MatchingGuard(a, guard.Test) == guard && MatchingGuard(b, guard.Test) is { } aligned)
            {
                foreach (bool yes in new[] { true, false })
                {
                    bool positive = aligned.Test.Text == guard.Test.Text ? yes : !yes;
                    var x = ExitStores(a, yes ? guard.Yes : guard.No);
                    var y = ExitStores(b, positive ? aligned.Yes : aligned.No);
                    if (x == null || y == null || x.Count + y.Count == 0) continue;
                    compared?.Invoke(Writes);
                    foreach (string field in x.Keys.Union(y.Keys))
                    {
                        var old = x.GetValueOrDefault(field);
                        var current = y.GetValueOrDefault(field);
                        if (old == null && a.PriorStore(guard, field) || current == null && b.PriorStore(aligned, field)) continue;
                        var truth = yes ? guard.Test : Not(guard.Test);
                        if (truth?.Text == field && (old ?? current)?.Data?.Name == "1" ||
                            truth is { Op: "!", A.Text: var cleared } && cleared == field && (old ?? current)?.Data?.Name == "0") continue;
                        if (old != null && current != null && (old.Data?.Op != "number" || current.Data?.Op != "number" ||
                            old.Data.Text == current.Data.Text)) continue;
                        string Describe(Store? s) => s == null ? "no store" : "store " + (s.Data?.Text ?? "unknown value");
                        Report(Writes, guard.Site, $"{guard.Test.Text} = {yes}, {field}", Describe(old), Describe(current));
                    }
                }
            }
            if (guard.Test.A == null || !guard.Test.Pure) continue;
            foreach (var (label, block) in effects)
            {
                if (!peers.TryGetValue(label, out var other) || OnArm(a, guard, block) is not { } test) continue;
                var matches = b.Facts.Guards.Select(g => OnArm(b, g, other)).OfType<Value>()
                    .Where(v => SameShape(test, v)).Take(2).ToArray();
                if (matches is not [var candidateTest] || a.Facts.Guards.Count(g =>
                    OnArm(a, g, block) is { } v && SameShape(v, candidateTest)) != 1) continue;
                if (Siblings(test, candidateTest) &&
                    (HasGuard(a, candidateTest) || HasGuard(b, test) ||
                        OtherFieldGuard(a, block, candidateTest) || OtherFieldGuard(b, other, test))) continue;
                Check(guard.Site, label, test, candidateTest);
            }
        }
        if (nativeInstance != null || !candidate.CompleteExtent || native.OpaqueHandler || candidate.OpaqueHandler ||
            il.Instructions.Any(i => i.Op.Name is "ldarga" or "ldarga.s" || i.AddressedLocal != null))
            return [.. findings.Values, .. local];
        static bool SingleDecision(Flow flow, Use use) =>
            flow.Blocks.Values.All(block => block.Edges.Length <= 1 ||
                use.Sink == "choice:return" && block.Sites.Contains(use.Site));
        if (!findings.ContainsKey(Direction) && sig.ReturnType == Bool &&
            before.TryGetValue("return", out var result) && after.TryGetValue("return", out var peerResult) &&
            result.Expression is { } left && peerResult.Expression is { } right &&
            SingleDecision(a, result) && SingleDecision(b, peerResult) &&
            !ControlFlow.HasCycle(native.Flow) && !ControlFlow.HasCycle([.. b.Blocks.Values]) &&
            BoundaryFlip(left, right, a, b))
            Report(Direction, result.Site, "return", left.Text, right.Text);
        return [.. findings.Values, .. local, .. EffectChanges(native, candidate, a, b, effects, peers, pe, il, anchors, imageBase, compared)];
    }

    static Dictionary<string, Use> Uses(Facts facts)
    {
        var uses = facts.Uses.GroupBy(u => u.Sink.StartsWith("choice:", StringComparison.Ordinal) ? u.Sink[7..] : u.Sink);
        Dictionary<string, Use> result = [];
        foreach (var group in uses)
        {
            if (group.ToArray() is [var only]) result[group.Key] = only;
            else if (group.Where(u => u.Sink != group.Key).ToArray() is [var choice] &&
                group.Where(u => u.Sink == group.Key).All(u => u.Expression == null || u.Expression.Op == "number"))
                result[group.Key] = choice;
        }
        return result;
    }

    static bool Siblings(Value a, Value b)
    {
        if (!a.Pure || !b.Pure || a.Type != b.Type || a.Op != b.Op) return false;
        if (a.Op == "field" && a.Name != b.Name)
            return a.A != null && b.A != null && a.A.Type == b.A.Type && a.A.Text == b.A.Text &&
                !a.Name.Contains('<') && !b.Name.Contains('<');
        if (a.Name != b.Name) return false;
        bool Pair(Value? x, Value? y) => x != null && y != null && Siblings(x, y);
        return a.B?.Text == b.B?.Text && Pair(a.A, b.A) || a.A?.Text == b.A?.Text && Pair(a.B, b.B) ||
            a.Op is "+" or "*" && (a.A?.Text == b.B?.Text && Pair(a.B, b.A) || a.B?.Text == b.A?.Text && Pair(a.A, b.B));
    }

    static bool Reversed(Value a, Value b)
    {
        if (!a.Pure || !b.Pure) return false;
        if (a.Op == "signResult" && b.Op == "signResult" && a.A != null && b.A != null)
            return Not(a.A)?.Text == b.A.Text || Reversed(a.A, b.A);
        bool negative = (a.Op == "neg") != (b.Op == "neg");
        if (a.Op == "neg") a = a.A!;
        if (b.Op == "neg") b = b.A!;
        if (a.A == null || a.B == null || b.A == null || b.B == null || a.A.Text == a.B.Text) return false;
        bool same = a.A.Text == b.A.Text && a.B.Text == b.B.Text;
        bool swapped = a.A.Text == b.B.Text && a.B.Text == b.A.Text;
        if (a.Op == "compare" && b.Op == "compare" && a.Name == b.Name)
            return negative ? same : swapped;
        if (a.Op is "==" or "!=" && b.Op == Complement(a.Op) && (same || swapped))
            return a.Nodes().Any(v => v.Op == "index");
        return a.Op is "<" or ">" or "<=" or ">=" && (same && b.Op == Reverse(a.Op) || swapped && b.Op == a.Op);
    }

    static bool Boundary(Value a, Value b, Flow native, Flow cil)
    {
        if (a.A == null || b.A == null || a.A.Text != b.A.Text || a.A.Type != b.A.Type ||
            a.B?.Op != "number" || b.B?.Op != "number" || !long.TryParse(a.B.Name, out long x) || !long.TryParse(b.B.Name, out long y) ||
            a.Op is not ("<" or ">" or "<=" or ">=") || b.Op is not ("<" or ">" or "<=" or ">=") || a.Op[0] != b.Op[0]) return false;
        if (a.A is { Op: Float, A: { Type: Int, Op: "call" } first } && b.A.A is { Op: "call" } second)
            return native.Facts.Calls.Values.Count(n => n == first.Name) == 1 && cil.Facts.Calls.Values.Count(n => n == second.Name) == 1 &&
                x == y && x is > -16777216 and < 16777216 && a.Op != b.Op;
        if (!a.Pure || !b.Pure || a.A.Type is not (Int or UInt)) return false;
        long Cut(string op, long value) => (a.A.Type == UInt ? unchecked((uint)value) : value) + (op is "<=" or ">" ? 1 : 0);
        return Math.Abs(Cut(a.Op, x) - Cut(b.Op, y)) == 1;
    }

    static bool Drift(Value a, Value b)
    {
        if (a.Text == b.Text || a.Nodes().Concat(b.Nodes()).Any(v => v.Op is "compare" or "neg" || v.Type == Bool)) return false;
        static IEnumerable<string> Leaves(Value v) => v.Nodes().Where(x => x.Op is "arg" or "field" or "call" or "phi").Select(x => x.Text);
        if (!Leaves(a).Intersect(Leaves(b)).Any()) return false;
        var ops = a.Nodes().Concat(b.Nodes()).Where(v => MathOp(v.Op)).ToArray();
        if (ops.Any(v => v.B?.Op == "number" && v.B.Name == "0" || v.Op == "*" && (v.A?.Name == "1" || v.B?.Name == "1"))) return false;
        if (a.Op == b.Op && a.A?.Text == b.A?.Text && a.B?.Op == "number" && b.B?.Op == "number") return false;
        if (a.Op != b.Op && a.A?.Text == b.A?.Text && a.B?.Text == b.B?.Text)
            return !(a.Type is Float or Double && a.Op is "*" or "/" && b.Op is "*" or "/" && a.B?.Name == "-1");
        static bool LostDivisor(Value quotient, Value other) =>
            quotient.Op == "/" && quotient.A?.Text == other.Text && quotient.B is not { Op: "number", Name: "1" };
        if (LostDivisor(a, b) || LostDivisor(b, a)) return true;
        if (LostFactor(a, b)) return true;
        if (a.Op == "*" && (a.A?.Text == b.Text || a.B?.Text == b.Text) ||
            b.Op == "*" && (b.A?.Text == a.Text || b.B?.Text == a.Text)) return true;
        // A constant scale and its reciprocal division leave the variable degree unchanged at any depth.
        static int Degree(Value v) => v.Op switch
        {
            "number" => 0,
            "+" or "-" => Math.Max(Degree(v.A!), Degree(v.B!)),
            "*" => Degree(v.A!) + Degree(v.B!),
            "/" when v.B?.Op == "number" => Degree(v.A!),
            _ => 1
        };
        return ops.Any(v => v.Op == "*") && ops.Any(v => v.Op is "+" or "-") &&
            Leaves(a).Order().SequenceEqual(Leaves(b).Order()) && Degree(a) != Degree(b);
    }

    static bool LostFactor(Value product, Value other)
    {
        if (product.Type != other.Type || product.A == null || product.B == null || !MathOp(product.Op)) return false;
        static bool Factor(Value value) => value.Op is "arg" or "field" && Numeric(value.Type);
        static bool Same(Value x, Value y) => x.Type == y.Type && x.Text == y.Text;
        if (product.Op == "*" && (Same(product.A, other) && Factor(product.B) || Same(product.B, other) && Factor(product.A))) return true;
        if (product.Op != other.Op || other.A == null || other.B == null) return false;
        return Same(product.A, other.A) && LostFactor(product.B, other.B) ||
            Same(product.B, other.B) && LostFactor(product.A, other.A) ||
            product.Op is "+" or "*" && (Same(product.A, other.B) && LostFactor(product.B, other.A) ||
                Same(product.B, other.A) && LostFactor(product.A, other.B));
    }

    static bool OtherFieldGuard(Flow flow, ulong block, Value test) =>
        test.A is { Op: "field", Type: Float or Double } field && test.B is { Op: "number", Name: "0" } &&
        flow.Facts.Guards.Any(g => flow.AtEffect(g, block) is { } other && other.Nodes().Any(n => n.Text == field.Text));

    static bool HasGuard(Flow flow, Value test) =>
        flow.Facts.Guards.Any(g => g.Test.Text == test.Text || Not(g.Test)?.Text == test.Text);

    static Guard? MatchingGuard(Flow flow, Value test) =>
        flow.Facts.Guards.Where(g => g.Test.Text == test.Text || Not(g.Test)?.Text == test.Text).Take(2).ToArray() is [var guard] ? guard : null;

    static Dictionary<string, Store>? ExitStores(Flow flow, ulong at)
    {
        Dictionary<string, Store> result = [];
        HashSet<ulong> seen = [];
        while (seen.Add(at) && flow.Blocks.TryGetValue(at, out var block))
        {
            foreach (var site in block.Sites)
            {
                if (flow.Facts.Barriers.Contains(site)) return null;
                foreach (var store in flow.Facts.Stores.Where(s => s.Site == site))
                {
                    if (store.Field.A is not { Op: "arg" } || store.Field.Name.Contains('<') ||
                        !result.TryAdd(store.Field.Text, store)) return null;
                }
                if (flow.Facts.Returns.Contains(site)) return result;
            }
            if (block.Edges is not [{ Kind: not "tail call" } edge]) break;
            at = edge.Target;
        }
        return null;
    }

    static Dictionary<string, ulong> Effects(Flow flow)
    {
        List<(string Name, ulong Block)> all = [];
        foreach (var b in flow.Blocks.Values)
        foreach (ulong site in b.Sites)
        {
            if (flow.Facts.Calls.TryGetValue(site, out var target)) all.Add((target, b.Start));
            foreach (var s in flow.Facts.Stores.Where(s => s.Site == site && s.Field.Pure)) all.Add(("write " + s.Field.Text, b.Start));
        }
        return all.GroupBy(e => e.Name).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Block);
    }

    static Value? OnArm(Flow flow, Guard guard, ulong end)
    {
        return flow.AtEffect(guard, end);
    }

    static bool SameShape(Value a, Value b) =>
        a.A != null && b.A != null && a.A.Type == b.A.Type &&
        (a.A.Text == b.A.Text && (a.B?.Op == b.B?.Op || a.B?.Text == b.B?.Text) || Siblings(a, b));
}

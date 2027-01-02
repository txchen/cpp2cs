namespace Cpp2Cs;

static partial class ExpressionParity
{
    const string Int = "System.Int32", UInt = "System.UInt32", Long = "System.Int64", Bool = "System.Boolean",
        Float = "System.Single", Double = "System.Double", Decimal = "System.Decimal";

    sealed record Value(string Op, string Type, string Name, Value? A = null, Value? B = null, ulong Site = 0)
    {
        public int Size { get; } = 1 + (A?.Size ?? 0) + (B?.Size ?? 0);
        public bool Pure { get; } = Op is not ("opaque" or "allocation" or "address" or "stack" or "flags" or "high" or "shift" or "sign" or "slot")
            && A?.Pure != false && B?.Pure != false;
        public string Text { get; } = Op switch
        {
            "field" => $"{A?.Text}.{Name}",
            "call" or "opaque" => $"{Name}[{A?.Text}]",
            "args" => A?.Text + (B == null ? "" : ", " + B.Text),
            _ when B != null => $"({A?.Text} {Op} {B.Text})",
            _ when A != null => $"{Op}({A.Text})",
            _ => Name
        };
        public IEnumerable<Value> Nodes()
        {
            yield return this;
            if (A != null) foreach (var v in A.Nodes()) yield return v;
            if (B != null) foreach (var v in B.Nodes()) yield return v;
        }
    }

    static Value? Node(string op, string type, Value? a, Value? b = null, string name = "", ulong site = 0) =>
        a == null || a.Size + (b?.Size ?? 0) > 30 || a.Text.Length + (b?.Text.Length ?? 0) > 2048 ? null :
        new(op, type, name, a, b, site);

    static Value Number(long n, string type = Int) => new("number", type, n.ToString(System.Globalization.CultureInfo.InvariantCulture));
    static Value? Real(double n, string type) => !double.IsFinite(n) ? null :
        new("number", type, n.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
    static bool Numeric(string type) => type is Int or UInt or Long or "System.UInt64" or Float or Double or Decimal;
    static bool MathOp(string op) => op is "+" or "-" or "*" or "/";
    static Value? Binary(string op, Value? a, Value? b)
    {
        if (a == null || b == null) return null;
        if (op == "+" && (Quotient(a, b) ?? Quotient(b, a)) is Value div) return div;
        if (op == "+" && a.Op == "high" && a.A == b && a.Name.StartsWith('-'))
            return Node("high", Int, b, name: unchecked((uint)int.Parse(a.Name)).ToString());
        if (op == "+" && b.Op == "high" && b.A == a) return Binary(op, b, a);
        if (op == "<<" && a.Type is Int or UInt && b.Op == "number" && int.TryParse(b.Name, out int shift) && shift is >= 0 and < 31)
            return Binary("*", a, Number(1 << shift));
        if (!MathOp(op) || !Numeric(a.Type) || !Numeric(b.Type)) return null;
        if (op == "+" && a == b && a.Type is Int or UInt) return Binary("*", a, Number(2));
        if (op is "+" or "-" && b is { Op: "number", Type: Int } && int.TryParse(b.Name, out int c) && c < 0 && c != int.MinValue)
            return Binary(op == "+" ? "-" : "+", a, Number(-c));
        if (op is "+" or "*" && string.CompareOrdinal(a.Text, b.Text) > 0) (a, b) = (b, a);
        return Node(op, a.Type == Int && b.Type == UInt ? UInt : a.Type, a, b);
    }

    // For a rounded-up reciprocal the error must stay below 1/d over the whole input range.
    static Value? Reciprocal(Value high, int shift, bool signed)
    {
        if (high.Op != "high" || high.A == null || shift is < 0 or > 30 ||
            !uint.TryParse(high.Name, out uint m) || m < 2) return null;
        ulong scale = 1UL << (32 + shift);
        ulong d = (scale + m - 1) / m;
        if (d is < 2 or > int.MaxValue || m * d - scale >= 1UL << (shift + (signed ? 1 : 0))) return null;
        if (signed && m * d == scale) return null;
        return Binary("/", high.A, Number((int)d));
    }

    static Value? Quotient(Value a, Value b) =>
        a is { Op: "shift", A: { Op: "high" } high } && b.Op == "sign" && b.A == a
            ? Reciprocal(high, int.Parse(a.Name), true) : null;

    static string Reverse(string op) => op switch
    {
        "<" => ">", "<=" => ">=", ">" => "<", ">=" => "<=", _ => op
    };
    static string Complement(string op) => op switch
    {
        "<" => ">=", "<=" => ">", ">" => "<=", ">=" => "<", "==" => "!=", "!=" => "==", _ => ""
    };
    static Value? Not(Value? x) => x == null ? null : x.Op == "!" ? x.A :
        Complement(x.Op) is { Length: > 0 } op ? new(op, x.Type, x.Name switch
        {
            "ordered" => "unordered", "unordered" => "ordered", _ => x.Name
        }, x.A, x.B, x.Site) : Node("!", Bool, x);

    static Value? Test(string op, Value? a, Value? b, bool unsigned = false, bool? unordered = null)
    {
        if (a == null || b == null || op == "") return null;
        if (a.Op == "number" && b.Op != "number") (a, b, op) = (b, a, Reverse(op));
        if (b is { Op: "number", Name: "0" } && a.Type == Bool && op is "==" or "!=")
            return op == "==" ? Not(a) : a;
        if (op is not ("==" or "!=") && a.Type is Int or UInt && unsigned != (a.Type == UInt)) return null;
        if (op is "==" or "!=" && b.Op != "number" && string.CompareOrdinal(a.Text, b.Text) > 0) (a, b) = (b, a);
        string order = a.Type is Float or Double ? ((unordered ?? unsigned) ? "unordered" : "ordered") : "";
        return Node(op, Bool, a, b, order);
    }

    static Value? Call(string target, string type, Value?[] args, ulong site)
    {
        if (target.StartsWith("mscorlib.dll!System.Decimal::", StringComparison.Ordinal))
        {
            if (args is [var a, var b] && a?.Type == Decimal && b?.Type == Decimal)
                return Binary(target.Split("::")[1].Split('(')[0] switch
                {
                    "op_Addition" => "+", "op_Subtraction" => "-", "op_Multiply" => "*", "op_Division" => "/", _ => ""
                }, a, b);
            if (args is [var value] && target.Contains("::op_", StringComparison.Ordinal)) return Node(type, type, value);
        }
        if (type == Int && args.Length >= 2 && args.All(v => v?.Pure == true) &&
            (target.Contains("::CompareTo(", StringComparison.Ordinal) || target.Contains("::Compare(", StringComparison.Ordinal) ||
             target.StartsWith("mscorlib.dll!System.Comparison`1<", StringComparison.Ordinal) && target.Contains("::Invoke(", StringComparison.Ordinal)))
        {
            if (args.Length == 3 && target.EndsWith("::Compare(System.String,System.String,System.StringComparison)->System.Int32", StringComparison.Ordinal))
                return Node("compare", Int, args[0], args[1], target + " mode " + args[2]!.Text, site);
            return Node("compare", Int, args[^2], args[^1], target, site);
        }
        Value? inputs = null;
        for (int i = args.Length - 1; i >= 0; i--)
        {
            inputs = Node("args", "", args[i] ?? new("opaque", "", "?"), inputs);
            if (inputs == null) return null;
        }
        return new("call", type, target, inputs, Site: site);
    }

    sealed class State
    {
        public Dictionary<int, Value> Slots = [];
        public List<Value?> Stack = [];
        public State Copy() => new() { Slots = new(Slots), Stack = [.. Stack] };
        public Value? this[int index]
        {
            get => Slots.GetValueOrDefault(index);
            set { if (value == null) Slots.Remove(index); else Slots[index] = value; }
        }
        public Value? Pop()
        {
            if (Stack.Count == 0) return null;
            var v = Stack[^1];
            Stack.RemoveAt(Stack.Count - 1);
            return v;
        }
        public bool Merge(State other)
        {
            bool changed = false;
            foreach (int k in Slots.Keys)
                if (this[k] != other[k]) { Slots.Remove(k); changed = true; }
            for (int i = 0; i < Stack.Count; i++)
                if (Stack[i] != null && Stack[i] != other.Stack[i]) { Stack[i] = null; changed = true; }
            return changed;
        }
    }

    sealed record Use(ulong Site, string Sink, Value? Expression);
    sealed record Guard(ulong Site, Value Test, ulong Yes, ulong No);
    sealed record Store(ulong Site, Value Field, Value? Data);
    sealed class Facts
    {
        public List<Use> Uses = [];
        public List<Guard> Guards = [];
        public List<Store> Stores = [];
        public Dictionary<ulong, string> Calls = [];
        public Dictionary<ulong, Value?[]> Inputs = [];
        public HashSet<ulong> Barriers = [];
        public HashSet<ulong> Returns = [];
        public void Branch(ContractBlock block, Value? condition)
        {
            if (condition != null && block.Edges is [{ Kind: "taken" } yes, { Kind: "otherwise" } no])
                Guards.Add(new(block.Sites[^1], condition, yes.Target, no.Target));
        }
    }

    sealed class Flow(ContractBlock[] blocks, ulong entry, Action<ContractBlock, State, Facts?> step)
    {
        public Dictionary<ulong, ContractBlock> Blocks = blocks.ToDictionary(b => b.Start);
        public Facts Facts = new();
        readonly Dictionary<ulong, State> inputs = [];
        readonly Dictionary<ulong, State> outputs = [];

        readonly Dictionary<ulong, (int Slot, Value Symbol)> bindings = [];
        public List<(Value Index, Value Start, ulong Back)> Inductions = [];

        readonly Dictionary<Guard, (HashSet<ulong> Yes, HashSet<ulong> No, Value? Inverse)> arms = [];

        public Facts Replay(IEnumerable<ContractBlock> path)
        {
            State state = new();
            Facts facts = new();
            foreach (var block in path) step(block, state, facts);
            return facts;
        }

        public Facts? Trace(ulong start, ulong? end = null, bool fresh = false)
        {
            if (!inputs.TryGetValue(start, out var input)) return null;
            State state = fresh ? new() : input.Copy();
            Facts trace = new();
            HashSet<ulong> seen = [];
            while (seen.Count < 6 && seen.Add(start) && Blocks.TryGetValue(start, out var block))
            {
                step(block, state, trace);
                if (end == start || block.Edges is not [{ Kind: not "tail call" } edge]) return trace;
                start = edge.Target;
            }
            return null;
        }

        public bool Replayed(ulong site, int slot, Value value)
        {
            var sink = blocks.First(b => b.Sites.Contains(site));
            bool Matches(Facts? trace) => trace != null && trace.Inputs.TryGetValue(site, out var args) && args[slot] == value;
            if (Matches(Trace(sink.Start, sink.Start, fresh: true))) return true;
            var parents = blocks.Where(b => b.Edges.Any(e => e.Kind != "tail call" && e.Target == sink.Start)).ToArray();
            if (parents.Length > 6 || !inputs.ContainsKey(sink.Start)) return false;
            if (sink.Start == entry && !Matches(Trace(entry, entry))) return false;
            foreach (var parent in parents)
            {
                if (!outputs.TryGetValue(parent.Start, out var output)) return false;
                Facts path = new();
                step(sink, output.Copy(), path);
                if (!Matches(path)) return false;
            }
            return true;
        }

        public bool PriorStore(Guard guard, string field)
        {
            var parent = blocks.First(b => b.Sites.Contains(guard.Site));
            foreach (var store in Facts.Stores.Where(s => s.Field.Text == field))
            {
                var block = blocks.First(b => b.Sites.Contains(store.Site));
                if (block.Start == parent.Start || Reaches(entry, block.Start, parent.Start) && Reaches(block.Start, parent.Start)) return true;
            }
            return false;
        }

        public Value? AtEffect(Guard guard, ulong end)
        {
            if (!arms.TryGetValue(guard, out var pair))
            {
                var parent = blocks.First(b => b.Sites.Contains(guard.Site));
                var yes = Reachable(guard.Yes, parent.Start);
                var no = Reachable(guard.No, parent.Start);
                var bypass = Reachable(entry, parent.Start);
                yes.ExceptWith(bypass);
                no.ExceptWith(bypass);
                arms[guard] = pair = (yes, no, Not(guard.Test));
            }
            bool taken = pair.Yes.Contains(end);
            return taken == pair.No.Contains(end) ? null : taken ? guard.Test : pair.Inverse;
        }

        public bool Reaches(ulong start, ulong end, ulong? stop = null) => Reachable(start, stop).Contains(end);

        HashSet<ulong> Reachable(ulong start, ulong? stop)
        {
            HashSet<ulong> seen = [];
            Stack<ulong> work = new([start]);
            while (work.TryPop(out ulong at))
            {
                if (at == stop || !seen.Add(at)) continue;
                if (Blocks.TryGetValue(at, out var b))
                    foreach (var edge in b.Edges) if (edge.Kind != "tail call") work.Push(edge.Target);
            }
            return seen;
        }

        static Value? DecimalJoin(State[] states, int key)
        {
            var values = states.Select(s => s[key]).Distinct().ToArray();
            if (values.Length is < 2 or > 6 || values.Any(v => v is not { Type: Decimal, Pure: true, Op: "field" or "number" })) return null;
            return new("phi", Decimal, "one of {" + string.Join("; ", values.Select(v => v!.Text).Order(StringComparer.Ordinal)) + "}");
        }

        public bool Solve(State initial)
        {
            if (!Propagate(initial)) return false;
            var incoming = blocks.SelectMany(b => b.Edges.Select(e => (b.Start, e.Target))).ToLookup(p => p.Target, p => p.Start);
            List<Func<bool>> checks = [];
            int trials = 0;
            foreach (var (at, state) in inputs.ToArray())
            {
                if (at == entry || trials >= 6) continue;
                var parents = incoming[at].Distinct().ToArray();
                if (parents.Length < 2 || parents.Any(k => !outputs.ContainsKey(k))) continue;
                var states = parents.Select(k => outputs[k]).ToArray();
                foreach (int k in states.SelectMany(s => s.Slots.Keys).Distinct())
                {
                    if (state[k] != null || k < 0 || k >= StackBase - 65536) continue;
                    if (DecimalJoin(states, k) is { } merged)
                    {
                        bindings[at] = (k, merged);
                        checks.Add(() => DecimalJoin(parents.Select(p => outputs[p]).ToArray(), k) == merged);
                        break;
                    }
                    if (parents.Length != 2 || trials >= 6) continue;
                    int edge = Array.FindIndex(parents, p => Reaches(at, p));
                    if (edge < 0 || Reaches(at, parents[1 - edge]) || Reaches(entry, parents[edge], at) ||
                        states[1 - edge][k] is not { Type: Int, Pure: true } start ||
                        start is not ({ Op: "number", Name: "0" } or { Op: "-", A: { Op: "arg" or "field" or "length" or "call", Type: Int }, B: { Op: "number", Name: "1" } })) continue;
                    int stride = start.Op == "number" ? 1 : -1;
                    var index = new Value("index", Int, $"index({start.Text},{stride})", Site: at);
                    var next = Binary(stride == 1 ? "+" : "-", index, Number(1));
                    if (next == null) continue;
                    bindings[at] = (k, index);
                    trials++;
                    if (!Propagate(initial)) return false;
                    bool Valid() => outputs[parents[edge]][k] == next && outputs[parents[1 - edge]][k] == start;
                    if (Valid())
                    {
                        checks.Add(Valid);
                        Inductions.Add((index, start, parents[edge]));
                        break;
                    }
                    bindings.Remove(at);
                }
            }
            if ((trials != 0 || bindings.Count != 0) && (!Propagate(initial) || checks.Any(test => !test()))) return false;
            foreach (var (at, state) in inputs) step(Blocks[at], state.Copy(), Facts);
            return true;
        }

        bool Propagate(State initial)
        {
            inputs.Clear();
            outputs.Clear();
            Queue<ulong> pending = new();
            pending.Enqueue(entry);
            inputs[entry] = initial.Copy();
            int budget = blocks.Length * 24;
            while (pending.TryDequeue(out ulong at))
            {
                if (--budget < 0 || !Blocks.TryGetValue(at, out var block)) return false;
                var state = inputs[at].Copy();
                step(block, state, null);
                outputs[at] = state;
                foreach (var edge in block.Edges)
                {
                    if (edge.Kind == "tail call") continue;
                    var incoming = state;
                    if (bindings.TryGetValue(edge.Target, out var binding))
                    {
                        incoming = state.Copy();
                        incoming[binding.Slot] = binding.Symbol;
                    }
                    if (!inputs.TryGetValue(edge.Target, out var prior)) inputs.Add(edge.Target, incoming.Copy());
                    else if (prior.Stack.Count != incoming.Stack.Count) return false;
                    else if (!prior.Merge(incoming)) continue;
                    pending.Enqueue(edge.Target);
                }
            }
            return true;
        }

        // Replay both edges through a join. Only accept opposite constants at the same use.
        public void Choices()
        {
            foreach (var guard in Facts.Guards)
            {
                var block = blocks.First(b => b.Sites.Contains(guard.Site));
                Facts Arm(ulong at)
                {
                    var state = outputs[block.Start].Copy();
                    Facts arm = new();
                    for (int n = 0; n < 6 && at != block.Start && Blocks.TryGetValue(at, out var b); n++)
                    {
                        step(b, state, arm);
                        if (arm.Barriers.Count > 0 || b.Edges is not [var next]) break;
                        at = next.Target;
                    }
                    return arm;
                }
                var left = Arm(guard.Yes);
                var right = Arm(guard.No);
                foreach (var x in left.Uses)
                foreach (var y in right.Uses)
                {
                    if (x.Sink != y.Sink || x.Site != y.Site && x.Sink != "return" ||
                        x.Expression is not { Op: "number" } a || y.Expression is not { Op: "number" } b) continue;
                    Value? value = (a.Name, b.Name) switch
                    {
                        ("1", "0") => guard.Test, ("0", "1") => Not(guard.Test),
                        ("1", "-1") => Node("signResult", Int, guard.Test),
                        ("-1", "1") => Node("signResult", Int, Not(guard.Test)), _ => null
                    };
                    if (value != null) Facts.Uses.Add(new(guard.Site, "choice:" + x.Sink, value));
                }
            }
        }
    }
}

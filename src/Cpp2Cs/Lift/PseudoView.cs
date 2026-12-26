using System.Globalization;
using System.Text;
using Iced.Intel;

namespace Cpp2Cs;

static class PseudoView
{
    public static string Render(ulong imageBase, string key, MethodContract[] family, bool compact)
    {
        var output = new StringBuilder();
        string Site(ulong ip) => ip < imageBase ? $"VA:0x{ip:X}" : compact ? $"{ip - imageBase:X}" : $"0x{ip - imageBase:X8}";
        foreach (var body in family)
        {
            if (body.Key != key) output.AppendLine("generated child");
            output.AppendLine(body.Key).AppendLine(body.Signature);
            output.Append($"pseudo-C entry {(body.Entry == 0 ? "none" : Site(body.Entry))} extent={(body.CompleteExtent ? "complete" : "incomplete")}");
            if (body.OpaqueHandler) output.Append(" [opaque handler]");
            if (body.Identity.OwnerKey != null) output.Append(" owner=" + body.Identity.OwnerKey);
            if (body.Identity.GenericArity != 0) output.Append(" arity=" + body.Identity.GenericArity);
            output.AppendLine();
            if (body.Specialization is { } spec) output.AppendLine($"specialization {spec.Signature} at {Site(spec.Entry)}");
            if (body.PInvoke is { } import) output.AppendLine(import.Describe());
            WriteBody(output, body, Site);
            Slice.RenderHandlers(output, body, Site);
        }
        return output.ToString();
    }

    static string RightOperand(Instruction op)
    {
        if (op.Op1Kind == OpKind.Register) return op.Op1Register.ToString();
        ulong bits = op.GetImmediate(1);
        long value = op.Op0Register.GetSize() switch
        {
            1 => unchecked((sbyte)bits),
            2 => unchecked((short)bits),
            4 => unchecked((int)bits),
            _ => unchecked((long)bits)
        };
        return value.ToString(CultureInfo.InvariantCulture);
    }

    static void WriteBody(StringBuilder output, MethodContract c, Func<ulong, string> site)
    {
        var notes = PseudoFacts.Collect(c, site);
        var unknown = c.Unknowns.Select(u => u.Site).ToHashSet();
        var calls = c.Calls.ToDictionary(call => call.Site);
        var returns = c.Returns.Where(r => r.Value != null).Select(r => r.Site).ToHashSet();
        var predicates = c.Predicates.ToDictionary(p => p.Site);
        var switches = c.Switches.ToDictionary(s => s.Site);
        var blocks = c.Blocks.ToDictionary(b => b.Start);
        var incoming = c.Blocks.SelectMany(b => b.Edges).ToLookup(e => e.Target);
        var absolute = c.AbsoluteValues.ToHashSet();
        var fields = c.Fields.ToLookup(f => f.Site);
        HashSet<ulong> emitted = [];
        HashSet<ulong> visited = [];
        bool moveNext = c.Signature.Contains("::MoveNext()->", StringComparison.Ordinal);
        bool async = c.Signature.EndsWith("->System.Void", StringComparison.Ordinal);
        var dispatch = moveNext && blocks.Count > 0 && (async || c.Signature.EndsWith("->System.Boolean", StringComparison.Ordinal))
            ? StateDispatch.TryExtractNative(c, async) : null;
        var regions = dispatch == null ? StructuredCfg.Build(c) : null;
        var operations = c.Operations.ToDictionary(o => o.Site, o => o.Operator);
        void Line(int depth, string text) => output.Append(' ', depth * 2).AppendLine(text);
        string Edges(BasicBlock block) => string.Join("; ", block.Edges.Select(e => $"{e.Kind} {string.Join(',', e.Cases)}-> {site(e.Target)}"));
        string Note(ulong ip) => notes.Remove(ip, out string? note) ? note : "";
        string Native(Instruction op) => $"native({op})";

        void Switch(SwitchMap map, int depth)
        {
            string index = c.Switches.Length == 1 && regions?.OfType<SwitchRegion>().FirstOrDefault() is { } region
                ? $" (index from {region.Index})" : "";
            Line(depth, $"switch{index} @{site(map.Site)} {{");
            foreach (var arm in map.Arms) Line(depth + 1, $"case {string.Join(", ", arm.Cases)}: goto {site(arm.Target)};");
            Line(depth + 1, $"default: goto {site(map.Default)};");
            Line(depth, "}");
        }

        string? Operand(Instruction op, int n)
        {
            if (op.GetOpKind(n) == OpKind.Memory && fields[op.IP].ToArray() is [var f]) return $"{f.Receiver}.{f.Field}";
            if (op.GetOpKind(n) != OpKind.Register || c.Comparisons?.TryGetValue(op.IP, out var inputs) != true) return null;
            if (op.GetOpRegister(n) is Register.AH or Register.BH or Register.CH or Register.DH) return null;
            return (n == 0 ? inputs.Left : inputs.Right) switch
            {
                { Kind: "parameter" } parameter => parameter.Text,
                { Kind: "receiver", Origin.Length: > 0 } receiver when op.GetOpRegister(n).IsGPR64() => receiver.Origin,
                _ => null
            };
        }

        void Statement(Instruction op, int depth, bool tail)
        {
            string note = Note(op.IP);
            bool raw = unknown.Contains(op.IP);
            string statement;
            var field = fields[op.IP].ToArray();
            bool move = op.Mnemonic == Mnemonic.Mov && field is [{ Coalesced: false } f] &&
                (op.Op1Kind == OpKind.Memory || op.Op0Kind == OpKind.Memory && (f.Value != null || op.Op1Kind == OpKind.Register));
            if (!move)
                foreach (var access in field)
                    note = PseudoFacts.Field(c, access, null) + (note.Length == 0 ? "" : " | " + note);
            if (calls.TryGetValue(op.IP, out var call))
            {
                raw |= call.RuntimeHelper == null && (call.Candidates.Length != 1 || call.Result == null || call.Arguments.Any(a => a.Value == null))
                    || call.RuntimeHelper != null && !call.RuntimeHelper.StartsWith("helper il2cpp_", StringComparison.Ordinal)
                    || op.FlowControl is FlowControl.IndirectCall or FlowControl.IndirectBranch;
                statement = (tail ? "tail " : "") + note;
                note = "";
            }
            else if (op.Code == Code.Retnq && returns.Contains(op.IP))
            {
                statement = note;
                note = "";
            }
            else if (op.FlowControl == FlowControl.UnconditionalBranch && !tail && blocks.ContainsKey(op.NearBranchTarget))
                statement = $"goto {site(op.NearBranchTarget)};";
            else if (absolute.Contains(op.IP))
                statement = $"{op.Op0Register} = abs({op.Op0Register}); [{op.Mnemonic}]";
            else if (move) statement = PseudoFacts.Field(c, field[0], op);
            else if (op.Op0Kind == OpKind.Register && op.Mnemonic == Mnemonic.Mov && op.Op0Register.IsGPR() &&
                op.Op1Kind is OpKind.Register or OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate64 or OpKind.Immediate32to64)
                statement = $"{op.Op0Register} = {RightOperand(op)};";
            else if (op.Op0Kind == OpKind.Register && op.Op0Register.IsGPR() && op.OpCount == 2 &&
                (op.Op1Kind == OpKind.Register || Amd64.TryGetImmediate(op, 1, out _)) &&
                op.Mnemonic is Mnemonic.Add or Mnemonic.Sub or Mnemonic.And or Mnemonic.Or or Mnemonic.Xor)
            {
                string symbol = op.Mnemonic switch { Mnemonic.Add => "+", Mnemonic.Sub => "-", Mnemonic.And => "&", Mnemonic.Or => "|", _ => "^" };
                statement = op.Mnemonic == Mnemonic.Xor && op.Op0Register == op.Op1Register ? $"{op.Op0Register} = 0; [xor]" : $"{op.Op0Register} {symbol}= {RightOperand(op)};";
                if (note == operations.GetValueOrDefault(op.IP)) note = "";
            }
            else
            {
                statement = Native(op);
                raw = false;
            }
            Line(depth, $"{site(op.IP)} {statement}" + (note.Length == 0 ? "" : " | " + note) + (raw ? " | " + Native(op) : ""));
        }

        void Arm(ulong target, int depth)
        {
            if (regions != null && !visited.Contains(target) && incoming[target].Count() == 1 && blocks.TryGetValue(target, out var child)) Block(child, depth);
            else Line(depth, $"goto {site(target)};");
        }

        void Block(BasicBlock block, int depth)
        {
            if (!visited.Add(block.Start)) return;
            bool loop = block.Edges.Any(e => e.Kind != "tail call" && e.Target == block.Start);
            BasicBlock? repeat = null;
            if (dispatch == null && !loop && block.Edges.Length == 2)
            {
                repeat = block.Edges.Select(e => blocks.GetValueOrDefault(e.Target)).FirstOrDefault(b =>
                    b != null && !visited.Contains(b.Start) && incoming[b.Start].Count() == 1 &&
                    b.Edges is [{ Kind: "next" or "goto" } back] && back.Target == block.Start);
                loop = repeat != null;
            }
            Line(depth, $"{site(block.Start)}:" + (loop ? " loop {" : ""));
            int indent = depth + 1;
            bool tail = block.Edges is [{ Kind: "tail call" }];
            bool edgesShown = false;
            foreach (var op in block.Instructions)
            {
                emitted.Add(op.IP);
                if (switches.Remove(op.IP, out var map))
                {
                    Statement(op, indent, false);
                    Switch(map, indent);
                    edgesShown = block.Edges.All(e => map.Arms.Any(a => a.Target == e.Target && a.Cases.SequenceEqual(e.Cases)) || e.Kind == "default" && e.Target == map.Default);
                }
                else if (predicates.TryGetValue(op.IP, out var p) && block.Edges is [{ Kind: "taken" } yes, { Kind: "otherwise" } no] &&
                    yes.Target == p.Taken && no.Target == p.Fallthrough && blocks.ContainsKey(p.Taken) && blocks.ContainsKey(p.Fallthrough))
                {
                    string condition = Slice.PredicateText(p, n => Operand(p.Flags!.Value, n));
                    string tag = p.IsNullTrap ? " [null-trap]" : "";
                    if (p.BoolCall != null) tag += " result of " + p.BoolCall;
                    if (p.Flags is { } flags) tag += " @" + site(flags.IP);
                    if (unknown.Contains(op.IP) || condition.Contains(" flags)", StringComparison.Ordinal)) tag += " " + Native(op);
                    if (Note(op.IP) is { Length: > 0 } note) tag += " " + note;
                    if (p.IsNullTrap)
                        Line(indent, $"{site(op.IP)} {condition} goto {site(p.Taken)}; else goto {site(p.Fallthrough)};{tag}");
                    else
                    {
                        Line(indent, $"{site(op.IP)} {condition}{tag} {{");
                        Arm(p.Taken, indent + 1);
                        Line(indent, "} else {");
                        Arm(p.Fallthrough, indent + 1);
                        Line(indent, "}");
                    }
                    edgesShown = true;
                }
                else
                {
                    Statement(op, indent, tail && op.IP == block.Instructions[^1].IP);
                    edgesShown = op.FlowControl == FlowControl.UnconditionalBranch && block.Edges is [{ Kind: "goto" } jump] && jump.Target == op.NearBranchTarget;
                }
            }
            if (!edgesShown && block.Edges.Length != 0) Line(indent, Edges(block));
            if (repeat != null) Block(repeat, indent);
            if (loop) Line(depth, "}");
        }

        if (dispatch == null)
        {
            if (moveNext) Line(0, "state dispatch: unknown");
            if (blocks.TryGetValue(c.Entry, out var first)) Block(first, 0);
            foreach (var block in c.Blocks) Block(block, 0);
        }
        else
        {
            Line(0, "state dispatch: " + string.Join(", ", dispatch.OrderedStates.Select(s => $"{s} -> {site(dispatch.Entries[s])}")));
            var phases = StatePhases.Classify(c, dispatch);
            var groups = c.Blocks.ToLookup(b => phases[b.Start]);
            string[] order = ["dispatch", .. dispatch.OrderedStates.Select(s => $"state {s}"), "shared", "handlers", "unassigned"];
            foreach (string name in order.Where(groups.Contains))
            {
                Line(0, $"phase {name}:");
                foreach (var block in groups[name]) Block(block, 1);
            }
        }
        foreach (var g in c.Guards)
            Line(0, $"[{(g.Reason == "cold null fault" ? "null-trap" : g.Reason)}] {site(g.Test)} -> {site(g.UserPath)}" +
                (g.CompareSite is ulong compare ? " test@" + site(compare) : "") + (g.PreservedRegister == Register.None ? "" : " preserve " + g.PreservedRegister));
        foreach (var raw in c.RawBlocks)
        {
            var extra = raw.Instructions.Where(i => emitted.Add(i.IP)).ToArray();
            if (extra.Length == 0) continue;
            Line(0, $"raw {site(raw.Start)}: {Edges(raw)}");
            foreach (var op in extra) Line(1, $"{site(op.IP)} {Native(op)} {Note(op.IP)}".TrimEnd());
        }
        if (c.HandlerTraces != null)
            foreach (var (start, trace) in c.HandlerTraces)
            {
                Line(0, $"handler trace {site(start)}:" + (trace.Complete ? "" : " [unknown extent]"));
                foreach (var op in trace.Instructions)
                    if (emitted.Add(op.IP)) Line(1, $"{site(op.IP)} {Native(op)}");
            }
        foreach (var f in c.Fields)
            if (!emitted.Contains(f.Site)) Line(0, $"{site(f.Site)} {PseudoFacts.Field(c, f, null)}");
        foreach (var map in switches.Values) Switch(map, 0);
        foreach (var (ip, note) in notes) Line(0, ip == 0 ? note : $"{site(ip)} {note}");
    }
}

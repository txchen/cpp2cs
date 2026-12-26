using System.Globalization;
using Iced.Intel;

namespace Cpp2Cs;

static class PseudoFacts
{
    static string Value(FrameValue? value, Func<ulong, string> site)
    {
        if (value == null) return "unknown";
        string text = value.Kind == "usage" ? Slice.FormatText(value.Text) : value.Text;
        if (value.Kind != "integer" || text != value.Bits.ToString(CultureInfo.InvariantCulture))
            text = $"{value.Kind}({text}{(value.Bits == 0 ? "" : $",0x{value.Bits:X}")})";
        if (value.Origin.Length != 0) text += "=" + value.Origin;
        if (value.LiteralSite is ulong literal) text += "@" + site(literal);
        if (value.IntegerValue != null) text += "->" + Value(value.IntegerValue, site);
        return text;
    }

    static string Call(CallSite call, Func<ulong, string> site)
    {
        if (call.RuntimeHelper is string helper)
        {
            int paren = helper.IndexOf('(');
            string name = paren < 0 ? helper : helper[..paren];
            string label = name switch
            {
                "helper il2cpp_runtime_class_init" => "class-init",
                "helper il2cpp_gc_wbarrier_set_field" => "write-barrier",
                "helper il2cpp_gc_wbarrier_mark" => "barrier-mark",
                "helper il2cpp_raise_null_reference_exception" => "null-trap",
                _ => name
            };
            return $"[{label}{helper[name.Length..]}]";
        }
        string Arg(BoundArgument a) => $"{(a.IsImplicit ? "implicit " : "")}{(a.IsEnum ? "enum " : "")}{a.Type} {a.Role}@{a.Position}={Value(a.Value, site)}" +
            (a.SecondValue == null ? "" : "+" + Value(a.SecondValue, site));
        string target = call.Candidates is [var candidate] ? candidate : "unknown call" + (call.Candidates.Length == 0 ? "" : " {" + string.Join(" | ", call.Candidates) + "}");
        if (call.Result == null && call.Candidates.Length == 1) target = "unresolved call " + target;
        string prefix = call.Result is { Register: not Register.None } r ? $"{r.Register}:{r.Type}" + (r.Indirect ? " via " + Value(r.Buffer, site) : "") + " = " : "";
        string args = string.Join(", ", call.Arguments.Select(Arg));
        string text;
        if (call.Candidates is [var signature] && call.Result != null && signature.LastIndexOf('(') is > 0 and var end)
            text = $"{prefix}{signature[..end]}({args});";
        else text = $"{prefix}{target}({args});";
        if (call.Dispatch is { } d)
            text += $" dispatch {d.Owner} slot {d.Slot} on {Value(d.Receiver, site)}" +
                (d.TableBase == null ? "" : $" table+0x{d.TableBase:X} fn={Value(d.Function, site)} info={Value(d.MethodInfo, site)}");
        else if (call.Slot != null) text += $" slot {call.Slot}";
        if (call.GenericDefinition != null) text += " definition " + call.GenericDefinition;
        if (call.GenericArguments.Length != 0) text += " args<" + string.Join(',', call.GenericArguments) + ">";
        if (call.RepeatedInterfaceTarget != null) text += " repeated interface " + call.RepeatedInterfaceTarget;
        if (call.EquivalentGetter != null) text += " getter " + call.EquivalentGetter;
        if (call.IsRuntimeHelper) text += " [unknown helper]";
        return text;
    }

    public static string Field(MethodContract c, FieldAccess f, Instruction? move)
    {
        string field = $"{f.Receiver}.{f.Field}";
        string type = (f.DeclaringType == null ? "" : f.DeclaringType + ":") + f.Type;
        if (f.StorageType != null && f.StorageType != f.Type) type += "/" + f.StorageType;
        string label = f.Receiver != "this" ? "" : f.Field == "<>1__state" ? "state " :
            c.Identity.DeclaringType.Contains(">d__", StringComparison.Ordinal) ? "hoisted " :
            c.Identity.DeclaringType.Contains("<>c__DisplayClass", StringComparison.Ordinal) ? "capture " : "";
        string expression = field + (f.Value == null ? "" : " = " + f.Value);
        if (move is { } op)
        {
            expression = op.Op1Kind == OpKind.Memory ? $"{op.Op0Register} = {field};" : $"{field} = {f.Value ?? op.Op1Register.ToString()};";
            type += $" {op.MemorySize.GetSize()}B";
        }
        return $"{expression} [{label}{f.Access} {type}]" + (f.Coalesced ? " coalesced" : "") + (f.RmwOp == null ? "" : " rmw:" + f.RmwOp);
    }

    public static Dictionary<ulong, string> Collect(MethodContract c, Func<ulong, string> site)
    {
        Dictionary<ulong, string> notes = [];
        void Add(ulong ip, string text) => notes[ip] = notes.TryGetValue(ip, out var prior) ? prior + " | " + text : text;
        foreach (var call in c.Calls) Add(call.Site, Call(call, site));
        foreach (var d in c.Delegates) Add(d.Site, $"bind {d.Constructor} {Value(d.Target, site)} -> {d.Method}");
        foreach (var l in c.Literals) Add(l.Site, $"{l.Text} [{l.Width}B 0x{l.Bits:X}]");
        foreach (var u in c.Usages) Add(u.Site, $"slot {u.Usage.Kind}:{u.Usage.Index} {Slice.FormatText(u.Usage.Value)}");
        foreach (var u in c.SlotAddresses) Add(u.Site, $"&slot {u.Usage.Kind}:{u.Usage.Index} {Slice.FormatText(u.Usage.Value)}");
        foreach (var v in c.ValueSwitches) Add(v.Site, $"{v.Destination} = switch {{ case {string.Join(',', v.Cases)} => {v.CaseValue}, default => {!v.CaseValue} }}");
        foreach (var v in c.Vectors) Add(v.Site, $"Vector3.{v.Axis}");
        foreach (var t in c.FieldTests) Add(t.Site, $"test {t.Type} {t.Field}@{site(t.Read)} vs {t.Constant ?? "?"} outcomes {t.Outcomes}");
        foreach (var op in c.ScalarOperations)
            Add(op.Site, $"{op.Operand} {op.Operator} {op.RightOperand ?? $"0x{op.Bits:X}"} [{op.Width}B]" + (op.LiteralSite is ulong source ? "@" + site(source) : ""));
        foreach (var op in c.Operations) Add(op.Site, op.Operator);
        foreach (var r in c.Returns)
        {
            string value = r.Value ?? "unknown";
            if (r.SourceCall is ulong call) value += " from call @" + site(call);
            if (r.StringValue != null) value += " " + Value(r.StringValue, site);
            Add(r.Site, value.Length == 0 ? "return;" : $"return {value}; {r.Type}" + (r.StorageType != null && r.StorageType != r.Type ? "/" + r.StorageType : ""));
        }
        foreach (var s in c.Transitions) Add(s.Site, $"state = {s.State}");
        foreach (var g in c.GuardReturnChoices) Add(g.Site, $"return choice {g.Callee} ? {g.TrueValue} : {g.FalseValue}");
        foreach (var merge in c.TailMergeCallArgs) Add(merge.Site, $"arg{merge.ArgSlot} alternatives {{{string.Join(',', merge.DistinctNativeImmediates)}}}");
        if (c.TailMergeReturnValues.Length != 0) Add(0, $"return alternatives {{{string.Join(',', c.TailMergeReturnValues)}}}");
        foreach (var a in c.ArrayIndexLoads) Add(a.Site, $"{a.Array}[{a.Index}] offset {a.Offset}");
        foreach (var u in c.Unknowns) Add(u.Site, "unknown: " + u.Reason);
        return notes;
    }
}

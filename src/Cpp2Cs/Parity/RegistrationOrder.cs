using System.Reflection.Emit;

namespace Cpp2Cs;

record RegistrationEntry(string Key, string Target, string Callee, string? Capture = null)
{
    public static string? CaptureOf(SortedDictionary<string,int>? fields) => fields == null ? null : System.Text.Json.JsonSerializer.Serialize(fields);
}

static class RegistrationOrder
{
    public static RegistrationEntry[]? Native(MethodContract contract)
    {
        if (contract.OpaqueHandler || !contract.CompleteExtent || contract.Blocks.Length != 1 || contract.Unknowns.Length != 0) return null;
        List<RegistrationEntry> entries = [];
        foreach (var call in contract.Calls.OrderBy(c => c.Site))
        {
            if (call.Candidates is not [var target]) return null;
            var formals = call.Arguments.Where(a => a.Role is not ("receiver" or "result")).ToArray();
            if (formals is not [{ Type: "System.String" }, _]) continue;
            if (formals[0].Value is not { Kind: "usage" } key || !contract.Usages.Any(s => s.Usage.Kind == 5 && (ulong)s.Usage.Index == key.Bits && s.Usage.Value == key.Text) || formals[1].Value is not { Kind: "delegate" } callback || !contract.Delegates.Any(d => d.Method == callback.Text && d.Site < call.Site && d.Target != null)) return null;
            entries.Add(new(key.Text, callback.Text, target));
        }
        return entries.Count == 0 ? null : entries.ToArray();
    }

    public static RegistrationEntry[]? Managed(List<IlTokens> body, CallNames names, RegistrationEntry[] expected)
    {
        List<RegistrationEntry> entries = [];
        var stack = new Stack<(string Kind, string Text,int Value)>();
        Dictionary<int, (string Kind, string Text,int Value)> locals = [];
        Dictionary<int,SortedDictionary<string,int>> captures = [];
        bool compareCaptures = expected.Any(e => e.Capture != null);
        int allocated = 0;
        foreach (var instruction in body)
        {
            var op = instruction.Op;
            if (op == OpCodes.Nop) continue;
            if (op == OpCodes.Ret) { if (stack.Count != 0) return null; continue; }
            if (op == OpCodes.Dup && stack.TryPeek(out var copy)) { stack.Push(copy); continue; }
            if (op == OpCodes.Ldnull || op == OpCodes.Ldsfld) { stack.Push(("value", "",0)); continue; }
            if (op.Value >= OpCodes.Ldc_I4_M1.Value && op.Value <= OpCodes.Ldc_I4.Value)
            {
                int value = op == OpCodes.Ldc_I4 ? instruction.Integer : op == OpCodes.Ldc_I4_S ? (sbyte)instruction.Integer : op.Value - OpCodes.Ldc_I4_0.Value;
                stack.Push(("integer","",value)); continue;
            }
            if (op == OpCodes.Ldstr) { stack.Push(("key", instruction.Text!,0)); continue; }
            if (op == OpCodes.Stfld && stack.TryPop(out var stored) && stack.TryPop(out var owner))
            {
                if (!compareCaptures) continue;
                if (stored.Kind != "integer" || owner.Kind != "object" || names.Field(instruction.Member) is not string field) return null;
                if (!captures.TryGetValue(owner.Value,out var values)) captures.Add(owner.Value,values = new(StringComparer.Ordinal));
                values[field] = stored.Value; continue;
            }
            if (op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn)
            {
                if (op == OpCodes.Ldvirtftn && !stack.TryPop(out _)) return null;
                if (names.Method(instruction.Member) is not string function) return null;
                stack.Push(("function", function,0)); continue;
            }
            if (op == OpCodes.Stloc || op == OpCodes.Stloc_S || op.Value >= OpCodes.Stloc_0.Value && op.Value <= OpCodes.Stloc_3.Value)
            {
                if (!stack.TryPop(out var value)) return null;
                locals[op == OpCodes.Stloc || op == OpCodes.Stloc_S ? instruction.Integer : op.Value - OpCodes.Stloc_0.Value] = value; continue;
            }
            if (op == OpCodes.Ldloc || op == OpCodes.Ldloc_S || op.Value >= OpCodes.Ldloc_0.Value && op.Value <= OpCodes.Ldloc_3.Value)
            {
                if (!locals.TryGetValue(op == OpCodes.Ldloc || op == OpCodes.Ldloc_S ? instruction.Integer : op.Value - OpCodes.Ldloc_0.Value, out var value)) return null;
                stack.Push(value); continue;
            }
            if (op != OpCodes.Call && op != OpCodes.Newobj && op != OpCodes.Callvirt) return null;
            if (names.Shape(instruction.Member) is not { } shape || shape.Parameters < 0 || shape.Parameters > stack.Count || names.Method(instruction.Member) is not string callee) return null;
            var args = new (string Kind, string Text,int Value)[shape.Parameters];
            for (int i = args.Length - 1; i >= 0; i--) args[i] = stack.Pop();
            if (shape.Instance && op != OpCodes.Newobj && !stack.TryPop(out _)) return null;
            if (op == OpCodes.Newobj) stack.Push(args is [var target, { Kind: "function" } function] ? ("delegate", function.Text,target.Value) : ("object", "",++allocated));
            else if (expected.Any(e => e.Callee == callee))
            {
                if (args is not [{ Kind: "key" } key, { Kind: "delegate" } callback]) return null;
                entries.Add(new(key.Text, callback.Text, callee,compareCaptures ? RegistrationEntry.CaptureOf(captures.GetValueOrDefault(callback.Value)) : null));
            }
            else if (!callee.EndsWith("->System.Void", StringComparison.Ordinal)) stack.Push(("value", "",0));
        }
        return entries.ToArray();
    }
}

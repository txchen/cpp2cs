using System.Reflection.Emit;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class UnityNullParity
{
    public static IEnumerable<Finding> Compare(MethodContract original, MethodContract candidate, MetadataReader reader, IMethodSymbol method, CilBody body)
    {
        var operators = original.Calls.Where(c => c.Candidates.Any(name =>
            name.Contains("!UnityEngine.Object::op_Equality(", StringComparison.Ordinal) ||
            name.Contains("!UnityEngine.Object::op_Inequality(", StringComparison.Ordinal) ||
            name.Contains("!UnityEngine.Object::op_Implicit(", StringComparison.Ordinal))).ToArray();
        var rawSites = original.NullBranches.ToLookup(b => b.Origin);
        HashSet<ulong> matched = [];
        bool rawPointer = original.Predicates.Any(p =>
            !p.IsNullTrap && p.Condition is Iced.Intel.Mnemonic.Je or Iced.Intel.Mnemonic.Jne &&
            RuntimeGuards.IsNullTest(p.Flags, out _));
        var ops = body.Instructions;
        var names = new CallNames(reader);
        var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle(method.MetadataToken & 0xffffff);
        var targets = ops.SelectMany(i => i.Targets).ToHashSet();
        for (int n = 1; n < ops.Length; n++)
        {
            int source = n - 1;
            bool comparison = ops[n].Op.Name is "ceq" or "cgt.un" && ops[source].Op.Name == "ldnull";
            if (comparison) source--;
            else if (ops[n].Op.Name is not ("brtrue" or "brtrue.s" or "brfalse" or "brfalse.s")) continue;
            if (source >= 0 && ops[source].Op.Name == "dup") source--;
            if (source < 0 || ops[source].Op.Name == "isinst" || Enumerable.Range(source + 1, n - source).Any(i => targets.Contains(ops[i].Offset))) continue;
            if (source >= 2 && ops[source - 2].Op.Name == "isinst" &&
                ops[source - 1].StoredLocal is int local && ops[source].LoadedLocal == local &&
                !targets.Contains(ops[source - 1].Offset) && !targets.Contains(ops[source].Offset)) continue;
            string? type = body.LoadedType(ops[source], reader, names, handle);
            if (type == null || !UnityObject(type)) continue;
            bool unsafeKey = NullArgument(ops, n, names);
            var branch = candidate.NullBranches.FirstOrDefault(b => b.Site == (ulong)ops[n].Offset);
            string? origin = comparison ? LoadedOrigin(ops[source]) : branch?.Origin;
            bool comparable = !unsafeKey && original.CompleteExtent && !original.OpaqueHandler &&
                original.NullTraps.All(t => origin != null && t.Origin != origin) && operators.All(c => Unrelated(c, origin));
            if (comparable && origin != null && rawSites[origin].Any(b => matched.Add(b.Site))) continue;
            bool uncertain = comparable && rawPointer && (origin == null || original.NullBranches.Length == 0);
            string offset = $"IL_{ops[n].Offset:X4}";
            yield return new("UNITY_OBJECT_NULL_COALESCING", uncertain ? "MEDIUM" : "HIGH", null, unsafeKey ? $"Non-null argument from {type}" : $"UnityEngine.Object equality for {type}",
                $"{offset}: raw {ops[n].Op.Name}", Reports.Fingerprint(new[] { original.Key, "UNITY_OBJECT_NULL_COALESCING", offset, type }), false);
        }

        string? LoadedOrigin(CilInstruction source)
        {
            if (source.Op.Name == "ldfld" && candidate.Fields.FirstOrDefault(f => f.Site == (ulong)source.Offset) is { } field)
                return field.Receiver == "this" || TrackedOrigin(field.Receiver) ? field.Receiver + "." + field.Field : null;
            if (source.Op.Name is not ("ldarg" or "ldarg.s" or "ldarg.0" or "ldarg.1" or "ldarg.2" or "ldarg.3") ||
                ops.Any(i => i.Op.Name is "starg" or "starg.s" or "ldarga" or "ldarga.s")) return null;
            int slot = char.IsAsciiDigit(source.Op.Name[^1]) ? source.Op.Name[^1] - '0' : (int)source.Bits;
            return !method.IsStatic && slot == 0 ? "this" : $"arg{slot - (method.IsStatic ? 0 : 1)}";
        }

        bool UnityObject(string name)
        {
            if (name.StartsWith("System.", StringComparison.Ordinal) || name.EndsWith(']') || name.EndsWith('&')) return false;
            if (name.Contains('`') && name.EndsWith('>')) name = name.Split('<', 2)[0];
            var type = method.ContainingAssembly.GetTypeByMetadataName(name);
            if (type == null)
            {
                foreach (var reference in method.ContainingModule.ReferencedAssemblySymbols)
                {
                    var match = reference.GetTypeByMetadataName(name);
                    if (match == null) continue;
                    if (type != null && !SymbolEqualityComparer.Default.Equals(type, match)) return false;
                    type = match;
                }
            }
            for (int depth = 0; type != null && depth < 128; depth++, type = type.BaseType)
                if (type.Name == "Object" && type.ContainingType == null && type.ContainingNamespace.ToDisplayString() == "UnityEngine") return true;
            return false;
        }
    }

    static bool TrackedOrigin(string origin) =>
        origin.StartsWith("arg", StringComparison.Ordinal) || origin.StartsWith("this.", StringComparison.Ordinal);

    static bool Unrelated(CallSite call, string? origin)
    {
        if (origin == null || call.Candidates is not [var name]) return false;
        int count = 0;
        foreach (var arg in call.Arguments)
        {
            if (arg.Role is "method" or "result") continue;
            count++;
            if (arg.Value is { Kind: "integer", Bits: 0 } or { Kind: "null" }) continue;
            if (arg.Value is not { Kind: "receiver", Origin: var other } ||
                !TrackedOrigin(other) || other == origin) return false;
        }
        return count == (name.Contains("::op_Implicit(", StringComparison.Ordinal) ? 1 : 2);
    }

    static bool NullArgument(CilInstruction[] ops, int branch, CallNames names)
    {
        if (ops[branch].Targets is not [int target]) return false;
        int index = ops[branch].Op.Name is "brfalse" or "brfalse.s" ? Array.FindIndex(ops, i => i.Offset == target) : branch + 1;
        // Follow only the null arm. Count stack slots above the null argument.
        int above = -1;
        int? local = null;
        for (int step = 0; step < 32 && (uint)index < ops.Length; step++)
        {
            var i = ops[index++];
            if (i.Op == OpCodes.Nop) continue;
            if (i.Op == OpCodes.Br || i.Op == OpCodes.Br_S)
            {
                index = Array.FindIndex(ops, other => other.Offset == i.Targets[0]);
                continue;
            }
            if (above < 0)
            {
                if (local is int saved)
                {
                    if (i.LoadedLocal == saved) above = 0;
                    else if (i.StoredLocal == saved || i.AddressedLocal == saved || i.Op.FlowControl != FlowControl.Next) break;
                }
                else if (i.Op == OpCodes.Ldnull) above = 0;
                else if (i.Op != OpCodes.Pop) break;
                continue;
            }
            if (above == 0 && i.StoredLocal is int slot)
            {
                local = slot;
                above = -1;
                continue;
            }
            if (i.Op == OpCodes.Call || i.Op == OpCodes.Callvirt)
            {
                if (names.Method(i.Member) is not string name || names.Signature(i.Member) is not { } signature) break;
                int position = signature.ParameterTypes.Length - above - 1;
                if (position < 0 && above >= signature.ParameterTypes.Length + (signature.Header.IsInstance ? 1 : 0))
                {
                    above += (signature.ReturnType == "System.Void" ? 0 : 1) - signature.ParameterTypes.Length - (signature.Header.IsInstance ? 1 : 0);
                    continue;
                }
                return position == 0 && (
                    name.Contains("!System.Collections.Generic.Dictionary`2", StringComparison.Ordinal) &&
                    (name.Contains("::ContainsKey(") || name.Contains("::get_Item(") || name.Contains("::set_Item(") ||
                     name.Contains("::Add(") || name.Contains("::TryGetValue(") || name.Contains("::Remove(")) ||
                    name.Contains("!System.Collections.Generic.HashSet`1", StringComparison.Ordinal) && name.Contains("::Contains(")) ||
                    name.Contains("!System.Enum::Parse", StringComparison.Ordinal) && position >= 0 &&
                    signature.ParameterTypes[position] == "System.String";
            }
            if (i.Op.FlowControl != FlowControl.Next) break;
            if (i.Op == OpCodes.Dup) { above++; continue; }
            int pops = i.Op.StackBehaviourPop == StackBehaviour.Pop0 ? 0 : i.Op.StackBehaviourPop.ToString().Split('_').Length;
            if (pops > above) break;
            above -= pops;
            if (i.Op.StackBehaviourPush != StackBehaviour.Push0) above++;
        }
        return false;
    }
}

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class ShimParity
{
    public static Finding[] Compare(MethodContract original, bool reached, PEReader replacement, MethodDefinitionHandle? method, IReadOnlyDictionary<string, MethodDefinitionHandle> methods, ParityOptions options, Func<string, MethodContract?>? resolveOriginal = null)
    {
        if (!reached) return [];
        Finding Missing(string code, string subject) => new(code, "HIGH", null, subject, "absent", Reports.Fingerprint(new[] { original.Key, code, subject }), false);
        if (method == null) return [Missing("SHIM_METHOD_MISSING", original.Signature)];
        bool Observable(string name) => (EngineEffects.Observable(name) || options.CriticalCalls.Contains(name)) && name.StartsWith("UnityEngine.", StringComparison.Ordinal);
        HashSet<string> effects = [], setters = [], visited = [];
        Queue<(MethodContract Body, int Depth)> originals = new([(original, 0)]);
        while (originals.TryDequeue(out var item))
        {
            if (!visited.Add(item.Body.Key)) continue;
            foreach (var call in item.Body.Calls.Where(c => c.Candidates.Length == 1 && c.Result != null))
            {
                string name = call.Candidates[0].Split(" slot ", 2)[0];
                string target = ParentingCall.Normalize(name);
                if (IsSetter(name) && item.Depth == 0) { setters.Add(target); continue; }
                if (Observable(target)) effects.Add(target);
                else if (item.Depth + 1 < 4 && resolveOriginal?.Invoke(target) is { } child) originals.Enqueue((child, item.Depth + 1));
            }
        }
        effects.ExceptWith(setters);
        var reader = replacement.GetMetadataReader();
        if (setters.Count != 0) MatchSetters(replacement, reader, method.Value, methods, setters);
        if (effects.Count == 0) return [.. setters.Order(StringComparer.Ordinal).Select(name => Missing("SHIM_UNITY_API_MISSING", name))];
        HashSet<MethodDefinitionHandle> seen = [];
        Queue<(MethodDefinitionHandle Method, int Depth)> queue = new([(method.Value, 0)]);
        while (queue.TryDequeue(out var next))
        {
            if (!seen.Add(next.Method)) continue;
            if (reader.GetMethodDefinition(next.Method).RelativeVirtualAddress == 0) { effects.Clear(); break; }
            var body = CilContract.Read(replacement, next.Method);
            if (!body.CompleteExtent || body.Calls.Any(c => c.Candidates.Length != 1)) { effects.Clear(); break; }
            foreach (var call in body.Calls)
            {
                string name = call.Candidates[0];
                effects.Remove(ParentingCall.Normalize(name));
                if (next.Depth + 1 == 4 || Observable(name)) continue;
                if (methods.TryGetValue(name, out var target))
                {
                    var definition = reader.GetMethodDefinition(target);
                    if (call.Callvirt && definition.Attributes.HasFlag(MethodAttributes.Virtual) && !definition.Attributes.HasFlag(MethodAttributes.Final) && !reader.GetTypeDefinition(definition.GetDeclaringType()).Attributes.HasFlag(TypeAttributes.Sealed)) { effects.Clear(); break; }
                    queue.Enqueue((target, next.Depth + 1));
                }
                else if (!name.StartsWith("UnityEngine.", StringComparison.Ordinal) && !name.EndsWith("!System.Object::.ctor()->System.Void", StringComparison.Ordinal)) { effects.Clear(); break; }
            }
            if (effects.Count == 0) break;
        }
        effects.UnionWith(setters);
        return [.. effects.Order(StringComparer.Ordinal).Select(name => Missing("SHIM_UNITY_API_MISSING", name))];
    }

    static bool IsSetter(string name)
    {
        int separator = name.IndexOf('!');
        if (separator < 0 || !name.AsSpan(separator + 1).StartsWith("UnityEngine.", StringComparison.Ordinal)) return false;
        var assembly = name.AsSpan(0, separator);
        if (assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) assembly = assembly[..^4];
        if (!assembly.SequenceEqual("UnityEngine") && !assembly.StartsWith("UnityEngine.", StringComparison.Ordinal)) return false;
        int member = name.IndexOf("::", separator, StringComparison.Ordinal);
        if (member < 0 || !name.AsSpan(member + 2).StartsWith("set_", StringComparison.Ordinal) ||
            !name.EndsWith(")->System.Void", StringComparison.Ordinal)) return false;
        int start = name.IndexOf('(', member + 6);
        int end = name.Length - ")->System.Void".Length;
        if (start <= member + 6 || start + 1 >= end) return false;
        int depth = 0, argumentStart = start + 1;
        for (int i = argumentStart; i < end; i++)
        {
            char character = name[i];
            if (character is '<' or '[') depth++;
            else if (character is '>' or ']') depth--;
            else if (character == ',' && depth == 0)
            {
                if (name.AsSpan(argumentStart, i - argumentStart).Trim().IsEmpty) return false;
                argumentStart = i + 1;
            }
            if (depth < 0 || character is '(' or ')') return false;
        }
        return depth == 0 && !name.AsSpan(argumentStart, end - argumentStart).Trim().IsEmpty;
    }

    static void MatchSetters(PEReader replacement, MetadataReader reader, MethodDefinitionHandle method,
        IReadOnlyDictionary<string, MethodDefinitionHandle> methods, HashSet<string> setters)
    {
        var owner = reader.GetMethodDefinition(method).GetDeclaringType();
        CallSite[]? Calls(MethodDefinitionHandle handle)
        {
            if (reader.GetMethodDefinition(handle).RelativeVirtualAddress == 0) return null;
            var body = CilContract.Read(replacement, handle);
            return body.CompleteExtent && body.Calls.All(call => call.Candidates.Length == 1) ? body.Calls : null;
        }
        if (Calls(method) is not { } direct) { setters.Clear(); return; }
        HashSet<MethodDefinitionHandle> visited = [method];
        foreach (var call in direct)
        {
            string name = call.Candidates[0];
            setters.Remove(ParentingCall.Normalize(name));
            if (!methods.TryGetValue(name, out var helper) || !visited.Add(helper)) continue;
            var definition = reader.GetMethodDefinition(helper);
            if (definition.GetDeclaringType() != owner || definition.Attributes.HasFlag(MethodAttributes.Virtual) ||
                definition.GetGenericParameters().Count != 0) continue;
            if (Calls(helper) is not { } nested) { setters.Clear(); return; }
            foreach (var effect in nested) setters.Remove(ParentingCall.Normalize(effect.Candidates[0]));
        }
    }
}

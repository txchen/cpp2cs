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
        bool Observable(string name) => EngineEffects.Observable(name) || options.CriticalCalls.Contains(name) && name.StartsWith("UnityEngine.", StringComparison.Ordinal);
        HashSet<string> effects = [], visited = [];
        Queue<(MethodContract Body, int Depth)> originals = new([(original, 0)]);
        while (originals.TryDequeue(out var item))
        {
            if (!visited.Add(item.Body.Key)) continue;
            foreach (var call in item.Body.Calls.Where(c => c.Candidates.Length == 1 && c.Result != null))
            {
                string target = ParentingCall.Normalize(call.Candidates[0].Split(" slot ", 2)[0]);
                if (Observable(target)) effects.Add(target);
                else if (item.Depth + 1 < 4 && resolveOriginal?.Invoke(target) is { } child) originals.Enqueue((child, item.Depth + 1));
            }
        }
        if (effects.Count == 0) return [];
        var reader = replacement.GetMetadataReader();
        HashSet<MethodDefinitionHandle> seen = [];
        Queue<(MethodDefinitionHandle Method, int Depth)> queue = new([(method.Value, 0)]);
        while (queue.TryDequeue(out var next))
        {
            if (!seen.Add(next.Method)) continue;
            if (reader.GetMethodDefinition(next.Method).RelativeVirtualAddress == 0) return [];
            var body = CilContract.Read(replacement, next.Method);
            if (!body.CompleteExtent || body.Calls.Any(c => c.Candidates.Length != 1)) return [];
            foreach (var call in body.Calls)
            {
                string name = call.Candidates[0];
                effects.Remove(ParentingCall.Normalize(name));
                if (next.Depth + 1 == 4 || Observable(name)) continue;
                if (methods.TryGetValue(name, out var target))
                {
                    var definition = reader.GetMethodDefinition(target);
                    if (call.Callvirt && definition.Attributes.HasFlag(System.Reflection.MethodAttributes.Virtual) && !definition.Attributes.HasFlag(System.Reflection.MethodAttributes.Final) && !reader.GetTypeDefinition(definition.GetDeclaringType()).Attributes.HasFlag(System.Reflection.TypeAttributes.Sealed)) return [];
                    queue.Enqueue((target, next.Depth + 1));
                }
                else if (!name.StartsWith("UnityEngine.", StringComparison.Ordinal) && !name.EndsWith("!System.Object::.ctor()->System.Void", StringComparison.Ordinal)) return [];
            }
        }
        return [.. effects.Order(StringComparer.Ordinal).Select(name => Missing("SHIM_UNITY_API_MISSING", name))];
    }
}

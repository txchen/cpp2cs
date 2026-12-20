using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class UnityNullParity
{
    public static IEnumerable<Finding> Compare(string key, MetadataReader reader, IMethodSymbol method, CilBody body)
    {
        var ops = body.Instructions;
        var names = new CallNames(reader);
        var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle(method.MetadataToken & 0xffffff);
        var targets = ops.SelectMany(i => i.Targets).ToHashSet();
        for (int n = 1; n < ops.Length; n++)
        {
            int source = n - 1;
            if (ops[n].Op.Name == "ceq" && ops[source].Op.Name == "ldnull") source--;
            else if (ops[n].Op.Name is not ("brtrue" or "brtrue.s" or "brfalse" or "brfalse.s")) continue;
            if (source >= 0 && ops[source].Op.Name == "dup") source--;
            if (source < 0 || ops[source].Op.Name == "isinst" || Enumerable.Range(source + 1, n - source).Any(i => targets.Contains(ops[i].Offset))) continue;
            if (source >= 2 && ops[source - 2].Op.Name == "isinst" &&
                ops[source - 1].StoredLocal is int local && ops[source].LoadedLocal == local &&
                !targets.Contains(ops[source - 1].Offset) && !targets.Contains(ops[source].Offset)) continue;
            string? type = body.LoadedType(ops[source], reader, names, handle);
            if (type == null || !UnityObject(type)) continue;
            string offset = $"IL_{ops[n].Offset:X4}";
            yield return new("UNITY_OBJECT_NULL_COALESCING", "HIGH", null, $"UnityEngine.Object equality for {type}",
                $"{offset}: raw {ops[n].Op.Name}", Reports.Fingerprint(new[] { key, "UNITY_OBJECT_NULL_COALESCING", offset, type }), false);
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
}

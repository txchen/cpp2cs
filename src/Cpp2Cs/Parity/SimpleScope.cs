using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class SimpleScope
{
    public static bool Matches(PEReader pe, Metadata catalog, ImageRow image, RuntimeTypes runtime, IReadOnlyDictionary<uint, uint>? localTokens = null, IReadOnlySet<uint>? unselectedLocals = null)
    {
        var reader = pe.GetMetadataReader();
        if (reader.TypeDefinitions.Count != image.Types.Count + 1 || reader.FieldDefinitions.Count != 0 || reader.EventDefinitions.Count != 0 || reader.PropertyDefinitions.Count != 0) return false;
        var declarations = reader.TypeDefinitions.ToLookup(h =>
        {
            var type = reader.GetTypeDefinition(h);
            return (reader.GetString(type.Namespace), reader.GetString(type.Name));
        });
        int total = 0;
        for (int n = 0; n < image.Types.Count; n++)
        {
            var t = catalog.Types[image.Types.Start + n];
            if (t.Declaring >= 0 || t.Container >= 0 || t.Interfaces.Count != 0 || t.Parent < 0 || runtime.Type(t.Parent) != "System.Object" || (t.Flags & ~0x100000u) != 0x181) return false;
            var matches = declarations[(t.Namespace,t.Name)].ToArray();
            if (matches is not [var handle]) return false;
            var type = reader.GetTypeDefinition(handle);
            if (((uint)type.Attributes & ~0x100000u) != 0x181 || type.GetCustomAttributes().Count != 0 || type.GetGenericParameters().Count != 0 || type.GetInterfaceImplementations().Count != 0 || type.BaseType.Kind != HandleKind.TypeReference) return false;
            var parent = reader.GetTypeReference((TypeReferenceHandle)type.BaseType);
            if (!reader.StringComparer.Equals(parent.Namespace, "System") || !reader.StringComparer.Equals(parent.Name, "Object")) return false;
            HashSet<MethodDefinitionHandle> seen = [];
            for (int j = t.Methods.Start; j < t.Methods.Start + t.Methods.Count; j++)
            {
                var method = catalog.Methods[j];
                bool local = method.Flags == 0x93 && method.Name.StartsWith('<') && method.Name.Contains(">g__", StringComparison.Ordinal);
                if (!local && method.Flags != 0x96 || method.Container >= 0 || method.Parameters.Count > 4 || method.Implementation != 0) return false;
                var methods = type.GetMethods().Where(h => local && localTokens?.TryGetValue(method.Token, out uint token) == true ? (uint)System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(h) == token && SameLocal(method.Name, reader.GetString(reader.GetMethodDefinition(h).Name)) : reader.StringComparer.Equals(reader.GetMethodDefinition(h).Name, method.Name)).ToArray();
                if (local && methods.Length == 0 && unselectedLocals?.Contains(method.Token) == true) continue;
                if (methods is not [var member] || !seen.Add(member)) return false;
                var actual = reader.GetMethodDefinition(member);
                if ((uint)actual.Attributes != method.Flags || actual.ImplAttributes != MethodImplAttributes.IL || !AttributesMatch(reader, actual, local) || actual.GetParameters().Count != method.Parameters.Count || actual.GetGenericParameters().Count != 0) return false;
                byte result = runtime.Type(method.Result) switch { "System.Void" => 1, "System.Boolean" => 2, "System.Int32" => 8, "System.Single" => 12, "System.Double" => 13, _ => 0 };
                if (result == 0) return false;
                var signature = reader.GetBlobReader(actual.Signature);
                if (signature.ReadByte() != 0 || signature.ReadCompressedInteger() != method.Parameters.Count || signature.ReadByte() != result) return false;
                int parameter = 0;
                foreach (var h in actual.GetParameters())
                {
                    var p = reader.GetParameter(h);
                    var source = catalog.Parameters[method.Parameters.Start + parameter++];
                    if (p.SequenceNumber != parameter || !reader.StringComparer.Equals(p.Name, source.Name) || p.Attributes != 0 || p.GetCustomAttributes().Count != 0 || runtime.Type(source.Type) != "System.Int32" || signature.ReadByte() != 8) return false;
                }
                if (signature.RemainingBytes != 0) return false;
            }
            if (seen.Count != type.GetMethods().Count) return false;
            total += seen.Count;
        }
        return reader.MethodDefinitions.Count == total;
    }

    internal static bool SameLocal(string left, string right)
    {
        int split = left.LastIndexOf('|');
        return split > 0 && right.LastIndexOf('|') == split && left[..split] == right[..split] && Ordinal(left[(split + 1)..]) && Ordinal(right[(split + 1)..]);
        static bool Ordinal(string suffix) => suffix.Split('_') is [string owner, string local] && uint.TryParse(owner, System.Globalization.NumberStyles.None, null, out _) && uint.TryParse(local, System.Globalization.NumberStyles.None, null, out _);
    }

    static bool AttributesMatch(MetadataReader reader, MethodDefinition method, bool local)
    {
        var attributes = method.GetCustomAttributes();
        if (!local) return attributes.Count == 0;
        if (attributes.Count != 1) return false;
        var attribute = reader.GetCustomAttribute(attributes.Single());
        if (attribute.Constructor.Kind != HandleKind.MemberReference || reader.GetBlobBytes(attribute.Value) is not [1, 0, 0, 0]) return false;
        var constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if (constructor.Parent.Kind != HandleKind.TypeReference || reader.GetBlobBytes(constructor.Signature) is not [0x20, 0, 1] || !reader.StringComparer.Equals(constructor.Name, ".ctor")) return false;
        var type = reader.GetTypeReference((TypeReferenceHandle)constructor.Parent);
        return reader.StringComparer.Equals(type.Namespace, "System.Runtime.CompilerServices") && reader.StringComparer.Equals(type.Name, "CompilerGeneratedAttribute") && type.ResolutionScope == reader.GetTypeReference((TypeReferenceHandle)reader.GetTypeDefinition(method.GetDeclaringType()).BaseType).ResolutionScope;
    }
}

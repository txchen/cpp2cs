using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class DeclarationOnlyScope
{
    public static bool Matches(PEReader source, PEReader candidate, Metadata catalog, ImageRow image)
    {
        var before = source.GetMetadataReader();
        var after = candidate.GetMetadataReader();
        bool NoMembers(MetadataReader r) => r.TypeDefinitions.Count == image.Types.Count + 1 && r.FieldDefinitions.Count == 0 && r.EventDefinitions.Count == 0 && r.PropertyDefinitions.Count == 0;
        if (!NoMembers(before) || !NoMembers(after) || before.MethodDefinitions.Count != after.MethodDefinitions.Count) return false;
        for (int i = image.Types.Start; i < image.Types.Start + image.Types.Count; i++)
        {
            var row = catalog.Types[i];
            var handle = MetadataTokens.TypeDefinitionHandle((int)(row.Token & 0xffffff));
            if (row.Declaring >= 0 || row.Container >= 0 || row.Interfaces.Count != 0 || (int)(row.Token & 0xffffff) > after.TypeDefinitions.Count) return false;
            var a = before.GetTypeDefinition(handle); var b = after.GetTypeDefinition(handle);
            if (a.Attributes != b.Attributes || ((uint)a.Attributes & ~0x100000u) != (row.Flags & ~0x100000u) || a.GetCustomAttributes().Count != 0 || b.GetCustomAttributes().Count != 0 || a.GetMethods().Count != row.Methods.Count || b.GetMethods().Count != row.Methods.Count || b.GetGenericParameters().Count != 0 || b.GetInterfaceImplementations().Count != 0 || !after.StringComparer.Equals(b.Name, row.Name) || !after.StringComparer.Equals(b.Namespace, row.Namespace)) return false;
            if (a.Attributes.HasFlag(TypeAttributes.Interface)) { if (!a.BaseType.IsNil || !b.BaseType.IsNil) return false; }
            else if (!a.Attributes.HasFlag(TypeAttributes.Abstract | TypeAttributes.Sealed) || a.BaseType.Kind != HandleKind.TypeReference || b.BaseType.Kind != HandleKind.TypeReference || !IsObject(before, a.BaseType) || !IsObject(after, b.BaseType)) return false;
            for (int m = row.Methods.Start; m < row.Methods.Start + row.Methods.Count; m++)
            {
                var method = catalog.Methods[m];
                var h = MetadataTokens.MethodDefinitionHandle((int)(method.Token & 0xffffff));
                var left = before.GetMethodDefinition(h); var right = after.GetMethodDefinition(h);
                if (right.GetDeclaringType() != handle || !after.StringComparer.Equals(right.Name, method.Name) || left.Attributes != right.Attributes || left.ImplAttributes != right.ImplAttributes || left.GetCustomAttributes().Count != 0 || right.GetCustomAttributes().Count != 0 || right.GetGenericParameters().Count != 0 || right.RelativeVirtualAddress != 0 || method.Parameters.Count != 0 || method.Container >= 0 || left.GetParameters().Count != 0 || right.GetParameters().Count != 0) return false;
                var sig = before.GetBlobBytes(left.Signature);
                if (sig is not [_, 0, >= 1 and <= 14] || !sig.AsSpan().SequenceEqual(after.GetBlobBytes(right.Signature))) return false;
                if (left.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
                {
                    var x = left.GetImport(); var y = right.GetImport();
                    if (x.Module.IsNil || y.Module.IsNil || x.Attributes != y.Attributes || before.GetString(x.Name) != after.GetString(y.Name) || before.GetString(before.GetModuleReference(x.Module).Name) != after.GetString(after.GetModuleReference(y.Module).Name)) return false;
                }
                else if (!left.Attributes.HasFlag(MethodAttributes.Abstract)) return false;
            }
        }
        return true;
    }

    static bool IsObject(MetadataReader r, EntityHandle h)
    {
        var t = r.GetTypeReference((TypeReferenceHandle)h);
        return r.StringComparer.Equals(t.Namespace, "System") && r.StringComparer.Equals(t.Name, "Object");
    }
}

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using static Cpp2Cs.StorageDeclarations;

namespace Cpp2Cs;

static class SimpleScope
{
    public static bool IndependentMethod(PEReader original, int originalToken, PEReader candidate, int candidateToken, Metadata catalog, RuntimeTypes runtime, ImageRow image, int index, bool checkFields = false, Func<int, StorageDefinition?>? resolve = null)
    {
        var row = catalog.Methods[index];
        var owner = catalog.Types[row.Owner];
        bool isInterface = (owner.Flags & (uint)TypeAttributes.Interface) != 0;
        bool isStatic = (row.Flags & (ushort)MethodAttributes.Static) != 0;
        bool accessor = (row.Flags & (ushort)MethodAttributes.SpecialName) != 0;
        var expected = isInterface ? MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot : isStatic ? MethodAttributes.Static : 0;
        PropertyRow? property = null;
        if (accessor)
        {
            int local = index - owner.Methods.Start;
            var matches = catalog.Properties.AsSpan(Math.Max(0, owner.Properties.Start), owner.Properties.Count).ToArray().Where(p => p.Get == local || p.Set == local).ToArray();
            if (matches is not [var p] || row.Parameters.Count != (p.Get == local ? 0 : 1) || catalog.HasCustomAttributes(image, p.Token)) return false;
            property = p;
            expected |= MethodAttributes.SpecialName;
        }
        if ((owner.Bits & 1) != 0 || owner.Container >= 0 || isInterface && (owner.Fields.Count != 0 || owner.Interfaces.Count != 0)
            || row.Container >= 0 || (row.Flags & ~(ushort)MethodAttributes.MemberAccessMask) != (ushort)(expected | MethodAttributes.HideBySig)
            || (row.Implementation & ~(ushort)(MethodImplAttributes.AggressiveInlining | MethodImplAttributes.NoInlining)) != 0
            || runtime.Attributes(row.Result) != 0 || Enumerable.Range(Math.Max(0, row.Parameters.Start), row.Parameters.Count).Any(n => runtime.Attributes(catalog.Parameters[n].Type) != 0)
            || Enumerable.Range(owner.Methods.Start, owner.Methods.Count).Any(n => catalog.Methods[n].Name == ".cctor")) return false;
        bool Check(PEReader pe, int token, bool dummy)
        {
            var reader = pe.GetMetadataReader();
            var method = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(token & 0xffffff));
            var type = reader.GetTypeDefinition(method.GetDeclaringType());
            if (!reader.StringComparer.Equals(type.Name, owner.Name) || !reader.StringComparer.Equals(type.Namespace, owner.Namespace)
                || (((uint)type.Attributes ^ owner.Flags) & ~(uint)TypeAttributes.BeforeFieldInit) != 0
                || !ContainingTypes(reader, type, catalog, runtime, row.Owner, image, dummy) || !Attributes(reader, type.GetCustomAttributes(), catalog, image, owner.Token, dummy) || type.GetGenericParameters().Count != 0 || isInterface && (type.GetFields().Count != 0 || type.GetInterfaceImplementations().Count != 0)
                || type.GetMethodImplementations().Count != 0 || type.GetMethods().Any(h => reader.StringComparer.Equals(reader.GetMethodDefinition(h).Name, ".cctor"))
                || checkFields && !StorageFields(reader, type, owner, catalog, runtime, image, row.Owner, dummy, resolve)
                || !OnlyVerificationRequest(reader) || reader.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(1)).GetMethods().Count != 0
                || !reader.StringComparer.Equals(method.Name, row.Name) || (ushort)method.Attributes != row.Flags || (ushort)method.ImplAttributes != row.Implementation
                || !Attributes(reader, method.GetCustomAttributes(), catalog, image, row.Token, dummy) || method.GetParameters().Count != row.Parameters.Count || method.GetGenericParameters().Count != 0) return false;
            if (isInterface)
            {
                if (!type.BaseType.IsNil || method.RelativeVirtualAddress != 0) return false;
                var virtuals = type.GetMethods().Where(h => (reader.GetMethodDefinition(h).Attributes & (MethodAttributes.Virtual | MethodAttributes.Static)) == MethodAttributes.Virtual);
                if (virtuals.ElementAtOrDefault(row.Slot) != MetadataTokens.MethodDefinitionHandle(token & 0xffffff)) return false;
            }
            else
            {
                if (type.BaseType.Kind != HandleKind.TypeReference) return false;
                var parent = reader.GetTypeReference((TypeReferenceHandle)type.BaseType);
                if (!reader.StringComparer.Equals(parent.Namespace, "System") || !reader.StringComparer.Equals(parent.Name, "Object")) return false;
            }
            var signature = reader.GetBlobReader(method.Signature);
            if (signature.ReadByte() != (isStatic ? 0 : 0x20) || signature.ReadCompressedInteger() != row.Parameters.Count) return false;
            if (!ReadType(ref signature, reader, catalog, runtime, row.Result, resolve, dummy)) return false;
            if (property != null)
            {
                var definitions = type.GetProperties().Select(reader.GetPropertyDefinition).Where(p => reader.StringComparer.Equals(p.Name, property.Name)).ToArray();
                if (definitions is not [var p] || (uint)p.Attributes != property.Flags || VisibleAttributes(reader, p.GetCustomAttributes(), dummy).Any() ||
                    reader.GetBlobBytes(p.Signature) is not [var header, 0, .. var propertyType] || header != (isStatic ? 8 : 0x28) || propertyType.Length == 0) return false;
                var accessors = p.GetAccessors();
                bool Accessor(MethodDefinitionHandle handle, int local, bool setter)
                {
                    if (local < 0 || handle.IsNil) return local < 0 && handle.IsNil;
                    var native = catalog.Methods[owner.Methods.Start + local];
                    var managed = reader.GetMethodDefinition(handle);
                    byte[] expected = setter ? [(byte)(header & 0x20), 1, 1, .. propertyType] : [(byte)(header & 0x20), 0, .. propertyType];
                    return (owner.Methods.Start + local == index) == (MetadataTokens.GetToken(handle) == token) && managed.GetDeclaringType() == method.GetDeclaringType() &&
                        reader.StringComparer.Equals(managed.Name, native.Name) && (ushort)managed.Attributes == native.Flags && (ushort)managed.ImplAttributes == native.Implementation &&
                        reader.GetBlobBytes(managed.Signature).AsSpan().SequenceEqual(expected);
                }
                if (accessors.Others.Length != 0 || !Accessor(accessors.Getter, property.Get, false) || !Accessor(accessors.Setter, property.Set, true)) return false;
            }
            int i = 0;
            foreach (var handle in method.GetParameters())
            {
                var parameter = reader.GetParameter(handle);
                var native = catalog.Parameters[row.Parameters.Start + i++];
                if (!ReadType(ref signature, reader, catalog, runtime, native.Type, resolve, dummy) || parameter.SequenceNumber != i || !reader.StringComparer.Equals(parameter.Name, native.Name)
                    || parameter.Attributes != 0 || VisibleAttributes(reader, parameter.GetCustomAttributes(), dummy).Any() || catalog.HasCustomAttributes(image, native.Token)) return false;
            }
            return signature.RemainingBytes == 0;
        }
        return Check(original, originalToken, true) && Check(candidate, candidateToken, false);
    }

    static bool ContainingTypes(MetadataReader reader, TypeDefinition type, Metadata catalog, RuntimeTypes runtime, int index, ImageRow image, bool dummy)
    {
        for (int depth = 0; depth < 128; depth++)
        {
            int parent = runtime.Declaring(index);
            if (parent < 0 || !type.IsNested) return parent < 0 && !type.IsNested;
            if (catalog.Types[index].Name.StartsWith('<')) return false;
            type = reader.GetTypeDefinition(type.GetDeclaringType());
            var expected = catalog.Types[parent];
            if (catalog.TypeImages[parent] != catalog.TypeImages[index] || expected.Container >= 0 || type.GetGenericParameters().Count != 0 ||
                !reader.StringComparer.Equals(type.Name, expected.Name) || !reader.StringComparer.Equals(type.Namespace, expected.Namespace) ||
                (uint)type.Attributes != expected.Flags || !Attributes(reader, type.GetCustomAttributes(), catalog, image, expected.Token, dummy)) return false;
            index = parent;
        }
        return false;
    }

    static bool OnlyVerificationRequest(MetadataReader reader)
    {
        foreach (var handle in reader.DeclarativeSecurityAttributes)
        {
            var permission = reader.GetDeclarativeSecurityAttribute(handle);
            if (permission.Parent.Kind != HandleKind.AssemblyDefinition || permission.Action != DeclarativeSecurityAction.RequestMinimum) return false;
            var blob = reader.GetBlobReader(permission.PermissionSet);
            if (blob.ReadByte() != '.' || blob.ReadCompressedInteger() != 1 || blob.ReadSerializedString() != "System.Security.Permissions.SecurityPermissionAttribute, mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089") return false;
            int size = blob.ReadCompressedInteger();
            if (size != blob.RemainingBytes || blob.ReadCompressedInteger() != 1 || blob.ReadByte() != 0x54 || blob.ReadByte() != 2 ||
                blob.ReadSerializedString() != "SkipVerification" || blob.ReadByte() != 1 || blob.RemainingBytes != 0) return false;
        }
        return true;
    }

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
                var methods = type.GetMethods().Where(h => local && localTokens?.TryGetValue(method.Token, out uint token) == true ? (uint)MetadataTokens.GetToken(h) == token && SameLocal(method.Name, reader.GetString(reader.GetMethodDefinition(h).Name)) : reader.StringComparer.Equals(reader.GetMethodDefinition(h).Name, method.Name)).ToArray();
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

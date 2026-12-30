using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class TypeParity
{
    const string OdinSerializeAttribute = "Sirenix.Serialization.OdinSerializeAttribute";

    public static Finding[] Compare(string key, INamedTypeSymbol expected, INamedTypeSymbol actual, Action<string>? compared = null, IReadOnlyDictionary<string, string>? aliases = null, Func<IMethodSymbol, string?>? pairedLambda = null, IReadOnlyDictionary<string, string>? assemblyAliases = null, PEReader? candidate = null)
    {
        List<Finding> findings = [];
        void Check(string code, string subject, string before, string after)
        {
            compared?.Invoke(code);
            if (before == after) return;
            string context = code switch
            {
                "META_SERIALIZABLE" or "META_SERIALIZED_FIELD_ORDER" => $"{expected}: ",
                "META_FIELD_TYPE" or "META_SERIALIZE_FIELD" => $"{expected}::{subject}: ",
                _ => ""
            };
            findings.Add(new(code, code == "META_FORMERLY_SERIALIZED" ? "LOW" : "HIGH", null, context + before, after, Reports.Fingerprint(new[] { key, code, subject, before, after }), false));
        }
        if (expected.TypeKind != TypeKind.Enum && expected.IsSerializable)
            Check("META_SERIALIZABLE", expected.MetadataName, "True", actual.IsSerializable.ToString());
        string ActualIdentity(AssemblyIdentity id) =>
            assemblyAliases is { Count: > 0 } && assemblyAliases.Values.Contains(id.Name, StringComparer.Ordinal) ? id.Name : id.ToString();
        string ExpectedIdentity(AssemblyIdentity id) =>
            assemblyAliases?.TryGetValue(id.Name, out var alias) == true ? alias : ActualIdentity(id);

        var backing = candidate != null && expected.GetMembers().OfType<IFieldSymbol>().Any(f => f.MetadataName.EndsWith(">k__BackingField", StringComparison.Ordinal))
            ? FieldParity.BackingFields(candidate, MetadataTokens.TypeDefinitionHandle(actual.MetadataToken & 0xffffff)) : [];
        if (expected.TypeKind is TypeKind.Class or TypeKind.Struct &&
            (expected.IsSerializable || DerivesFrom(expected, "UnityEngine.MonoBehaviour", "UnityEngine.ScriptableObject")))
        {
            var before = SerializedFields(expected).Select(n => backing.GetValueOrDefault(n, n)).ToArray();
            var after = SerializedFields(actual);
            var shared = before.Intersect(after).ToHashSet();
            if (shared.Count >= 2)
                Check("META_SERIALIZED_FIELD_ORDER", expected.MetadataName,
                    string.Join(", ", before.Where(shared.Contains)), string.Join(", ", after.Where(shared.Contains)));
        }

        var caches = CacheAliases(expected, actual, pairedLambda);
        var fields = actual.GetMembers().OfType<IFieldSymbol>().ToDictionary(f => f.MetadataName);
        foreach (var field in expected.GetMembers().OfType<IFieldSymbol>())
        {
            string name = field.IsStatic && field.Type.TypeKind == TypeKind.Delegate
                ? caches.GetValueOrDefault(field.MetadataName, field.MetadataName) : field.MetadataName;
            fields.TryGetValue(name, out var found);
            if (name != field.MetadataName && found is not { IsStatic: true, Type.TypeKind: TypeKind.Delegate }) found = null;
            if (found == null && backing.TryGetValue(name, out var alias) && fields.TryGetValue(alias, out var storage) &&
                storage.IsStatic == field.IsStatic && !expected.GetMembers(alias).OfType<IFieldSymbol>().Any())
                found = storage;
            Check("META_FIELD_TYPE", field.Name, Signature(field, aliases), found == null ? "absent" : Signature(found, null));
            if (expected.TypeKind == TypeKind.Enum && field.HasConstantValue)
                Check("META_ENUM_VALUE", field.Name, Constant(field), found == null ? "absent" : Constant(found));
            foreach (var (attribute, code) in new[] { ("UnityEngine.SerializeField", "META_SERIALIZE_FIELD"), ("UnityEngine.SerializeReference", "META_SERIALIZE_FIELD"), (OdinSerializeAttribute, "META_ODIN_SERIALIZE"), ("UnityEngine.Serialization.FormerlySerializedAsAttribute", "META_FORMERLY_SERIALIZED") })
            {
                bool includeAssembly = code == "META_ODIN_SERIALIZE";
                var before = AttributeValues(field, attribute, includeAssembly);
                var after = AttributeValues(found, attribute, includeAssembly);
                if (before.Length != 0) compared?.Invoke(code);
                if (before.Except(after, StringComparer.Ordinal).Any())
                    Check(code, field.Name, includeAssembly ? $"{field.Name}: {string.Join(";", before)}" : string.Join(";", before), string.Join(";", after));
            }
        }
        var properties = actual.GetMembers().OfType<IPropertySymbol>().ToLookup(p => PropertyKey(p, null, ActualIdentity));
        foreach (var property in expected.GetMembers().OfType<IPropertySymbol>())
        {
            var before = AttributeValues(property, OdinSerializeAttribute, includeAssembly: true);
            if (before.Length == 0) continue;
            string propertyKey = PropertyKey(property, aliases, ExpectedIdentity);
            var found = properties[propertyKey].FirstOrDefault();
            var after = AttributeValues(found, OdinSerializeAttribute, includeAssembly: true);
            compared?.Invoke("META_ODIN_SERIALIZE");
            if (before.Except(after, StringComparer.Ordinal).Any())
                Check("META_ODIN_SERIALIZE", propertyKey, $"{propertyKey}: {string.Join(";", before)}", string.Join(";", after));
        }
        return findings.ToArray();
    }

    static bool DerivesFrom(INamedTypeSymbol? type, params ReadOnlySpan<string> names)
    {
        for (; type != null; type = type.BaseType)
            if (names.Contains(type.ToDisplayString())) return true;
        return false;
    }

    static string[] SerializedFields(INamedTypeSymbol type)
    {
        var reader = type.ContainingModule.GetMetadata()?.GetMetadataReader();
        bool Included(IFieldSymbol field)
        {
            if (field.IsStatic || field.IsConst || field.IsReadOnly) return false;
            // Compilers encode NonSerialized in the Field table, not the custom attribute table.
            if (reader != null && ((int)reader.GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(field.MetadataToken & 0xffffff)).Attributes & 0x80) != 0) return false;
            var attributes = field.GetAttributes().Select(a => a.AttributeClass?.ToDisplayString()).ToArray();
            if (attributes.Contains("System.NonSerializedAttribute")) return false;
            bool reference = attributes.Contains("UnityEngine.SerializeReference");
            if (!reference && field.DeclaredAccessibility != Accessibility.Public && !attributes.Contains("UnityEngine.SerializeField")) return false;

            ITypeSymbol value = field.Type;
            if (value is IArrayTypeSymbol { IsSZArray: true } array) value = array.ElementType;
            else if (value is INamedTypeSymbol { MetadataName: "List`1" } list && list.ContainingNamespace.ToDisplayString() == "System.Collections.Generic")
                value = list.TypeArguments[0];
            if (value is not INamedTypeSymbol named || named.TypeKind == TypeKind.Delegate) return false;
            if (reference) return named.IsReferenceType && named.SpecialType != SpecialType.System_String && !named.IsGenericType && !DerivesFrom(named, "UnityEngine.Object");
            if (named.EnumUnderlyingType is { } storage) return storage.SpecialType is not (SpecialType.System_Int64 or SpecialType.System_UInt64);
            if (named.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_String) return true;
            if (named.ToDisplayString() is "UnityEngine.Vector2" or "UnityEngine.Vector3" or "UnityEngine.Vector4" or
                "UnityEngine.Vector2Int" or "UnityEngine.Vector3Int" or "UnityEngine.Quaternion" or "UnityEngine.Color" or
                "UnityEngine.Color32" or "UnityEngine.Rect" or "UnityEngine.RectInt" or "UnityEngine.Bounds" or
                "UnityEngine.BoundsInt" or "UnityEngine.Matrix4x4" or "UnityEngine.LayerMask" or "UnityEngine.AnimationCurve" or
                "UnityEngine.Gradient" or "UnityEngine.Hash128") return true;
            return DerivesFrom(named, "UnityEngine.Object", "UnityEngine.MonoBehaviour", "UnityEngine.ScriptableObject") ||
                named.IsSerializable && !named.IsAbstract && !named.ContainingNamespace.ToDisplayString().StartsWith("System.", StringComparison.Ordinal) &&
                named.ContainingNamespace.ToDisplayString() != "System";
        }
        return [.. type.GetMembers().OfType<IFieldSymbol>().Where(Included).OrderBy(f => f.MetadataToken).Select(f => f.MetadataName)];
    }

    static Dictionary<string, string> CacheAliases(INamedTypeSymbol expected, INamedTypeSymbol actual, Func<IMethodSymbol, string?>? pair)
    {
        if (pair == null || expected.Name != "<>c" || actual.Name != "<>c") return [];
        var remaining = actual.GetMembers().OfType<IMethodSymbol>().Where(m => GeneratedAliases.TryParseLambdaMethodName(m.MetadataName, out _)).Select(m => m.MetadataName).ToList();
        Dictionary<string, string> aliases = [];
        foreach (var method in expected.GetMembers().OfType<IMethodSymbol>())
        {
            if (!GeneratedAliases.TryParseLambdaMethodName(method.MetadataName, out string prefix)) continue;
            if (pair(method) is not string name || !GeneratedAliases.TryParseLambdaMethodName(name, out string after) ||
                prefix != after || remaining.RemoveAll(m => m == name) != 1) return [];
            if (!aliases.TryAdd("<>9__" + method.MetadataName[prefix.Length..], "<>9__" + name[after.Length..])) return [];
        }
        return remaining.Count == 0 ? aliases : [];
    }

    static string[] AttributeValues(ISymbol? symbol, string attribute, bool includeAssembly = false) =>
        symbol?.GetAttributes()
            .Where(a => a.AttributeClass?.ToDisplayString() == attribute)
            .Select(a =>
            {
                string value = a.ToString() ?? attribute;
                return includeAssembly && a.AttributeClass?.ContainingAssembly?.Identity is { } identity ? $"{identity}!{value}" : value;
            })
            .Order(StringComparer.Ordinal)
            .ToArray() ?? [];

    static string TypeSignature(ITypeSymbol type, IAssemblySymbol containingAssembly, IReadOnlyDictionary<string, string>? aliases, Func<AssemblyIdentity, string>? identity)
    {
        string Qualifier(INamedTypeSymbol type) => (identity == null ? "" : identity(type.ContainingAssembly.Identity) + "!") +
            (type.ContainingNamespace.IsGlobalNamespace ? "" :
                identity == null && type.ContainingNamespace.ToDisplayString() == "UnityEngine.Experimental.Rendering.Universal"
                    ? "UnityEngine.Rendering.Universal." : type.ContainingNamespace.ToDisplayString() + ".");
        string Name(INamedTypeSymbol n)
        {
            if (aliases == null || !SymbolEqualityComparer.Default.Equals(n.ContainingAssembly, containingAssembly)) return n.MetadataName;
            static string MetadataName(INamedTypeSymbol type) => type.ContainingType is { } parent ? MetadataName(parent) + "+" + type.MetadataName :
                type.ContainingNamespace.IsGlobalNamespace ? type.MetadataName : type.ContainingNamespace.ToDisplayString() + "." + type.MetadataName;
            string name = MetadataName(n);
            return aliases.TryGetValue(name, out string? alias) ? alias[(alias.LastIndexOf('+') + 1)..] : n.MetadataName;
        }
        string Type(ITypeSymbol t) => t switch
        {
            IArrayTypeSymbol a => Type(a.ElementType) + (a.IsSZArray ? "[]" : "[" + (a.Rank == 1 ? "*" : new string(',', a.Rank - 1)) + "]"),
            IPointerTypeSymbol p => Type(p.PointedAtType) + "*",
            INamedTypeSymbol n => (n.ContainingType == null ? Qualifier(n) : Type(n.ContainingType) + "+") + Name(n) + (n.TypeArguments.Length == 0 ? "" : "<" + string.Join(',', n.TypeArguments.Select(Type)) + ">"),
            ITypeParameterSymbol p => DeclarationJoin.TypeParameter(p),
            _ => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "", StringComparison.Ordinal)
        };
        return Type(type);
    }

    static string Signature(IFieldSymbol field, IReadOnlyDictionary<string, string>? aliases)
    {
        string Type(ITypeSymbol type) => TypeSignature(type, field.ContainingAssembly, aliases, null);
        string Modifiers(IEnumerable<CustomModifier> modifiers) => string.Concat(modifiers.Select(m => (m.IsOptional ? " modopt(" : " modreq(") + Type(m.Modifier) + ")"));
        return Type(field.Type) + Modifiers(field.CustomModifiers) + (field.RefKind == RefKind.None ? "" : " &" + Modifiers(field.RefCustomModifiers));
    }

    static string PropertyKey(IPropertySymbol property, IReadOnlyDictionary<string, string>? aliases, Func<AssemblyIdentity, string> identity) =>
        property.MetadataName + "(" + string.Join(',', property.Parameters.Select(p => TypeSignature(p.Type, property.ContainingAssembly, aliases, identity) + (p.RefKind == RefKind.None ? "" : "&"))) + ")";

    static string Constant(IFieldSymbol field) => Convert.ToString(field.ConstantValue, System.Globalization.CultureInfo.InvariantCulture) ?? "absent";
}

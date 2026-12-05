using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class TypeParity
{
    public static Finding[] Compare(string key, INamedTypeSymbol expected, INamedTypeSymbol actual, Action<string>? compared = null, IReadOnlyDictionary<string, string>? aliases = null)
    {
        List<Finding> findings = [];
        void Check(string code, string subject, string before, string after)
        {
            compared?.Invoke(code);
            if (before != after) findings.Add(new(code, code == "META_FORMERLY_SERIALIZED" ? "LOW" : "HIGH", null, before, after, Reports.Fingerprint(new[] { key, code, subject, before, after }), false));
        }
        if (expected.TypeKind != TypeKind.Enum && expected.IsSerializable)
            Check("META_SERIALIZABLE", expected.MetadataName, "True", actual.IsSerializable.ToString());
        var fields = actual.GetMembers().OfType<IFieldSymbol>().ToDictionary(f => f.MetadataName);
        foreach (var field in expected.GetMembers().OfType<IFieldSymbol>())
        {
            fields.TryGetValue(field.MetadataName, out var found);
            Check("META_FIELD_TYPE", field.Name, Signature(field, aliases), found == null ? "absent" : Signature(found));
            if (expected.TypeKind == TypeKind.Enum && field.HasConstantValue)
                Check("META_ENUM_VALUE", field.Name, Constant(field), found == null ? "absent" : Constant(found));
            foreach (var (attribute, code) in new[] { ("UnityEngine.SerializeField", "META_SERIALIZE_FIELD"), ("UnityEngine.SerializeReference", "META_SERIALIZE_FIELD"), ("UnityEngine.Serialization.FormerlySerializedAsAttribute", "META_FORMERLY_SERIALIZED") })
            {
                string[] Values(IFieldSymbol? f) => f?.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == attribute).Select(a => a.ToString() ?? attribute).Order(StringComparer.Ordinal).ToArray() ?? [];
                var before = Values(field);
                var after = Values(found);
                if (before.Length != 0) compared?.Invoke(code);
                if (before.Except(after, StringComparer.Ordinal).Any()) Check(code, field.Name, string.Join(";", before), string.Join(";", after));
            }
        }
        return findings.ToArray();
    }

    static string Signature(IFieldSymbol field, IReadOnlyDictionary<string, string>? aliases = null)
    {
        string Name(INamedTypeSymbol n)
        {
            if (aliases == null || !SymbolEqualityComparer.Default.Equals(n.ContainingAssembly, field.ContainingAssembly)) return n.MetadataName;
            static string MetadataName(INamedTypeSymbol type) => type.ContainingType is { } parent ? MetadataName(parent) + "+" + type.MetadataName :
                type.ContainingNamespace.IsGlobalNamespace ? type.MetadataName : type.ContainingNamespace.ToDisplayString() + "." + type.MetadataName;
            string name = MetadataName(n);
            return aliases.TryGetValue(name, out string? alias) ? alias[(alias.LastIndexOf('+') + 1)..] : n.MetadataName;
        }
        string Type(ITypeSymbol type) => type switch
        {
            IArrayTypeSymbol a => Type(a.ElementType) + (a.IsSZArray ? "[]" : "[" + (a.Rank == 1 ? "*" : new string(',',a.Rank - 1)) + "]"),
            IPointerTypeSymbol p => Type(p.PointedAtType) + "*",
            INamedTypeSymbol n => (n.ContainingType == null ? n.ContainingAssembly.Identity + "!" + n.ContainingNamespace.ToDisplayString() : Type(n.ContainingType)) + "." + Name(n) + (n.TypeArguments.Length == 0 ? "" : "<" + string.Join(',',n.TypeArguments.Select(Type)) + ">"),
            ITypeParameterSymbol p => "!" + p.Ordinal,
            _ => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
        };
        string Modifiers(IEnumerable<CustomModifier> modifiers) => string.Concat(modifiers.Select(m => (m.IsOptional ? " modopt(" : " modreq(") + Type(m.Modifier) + ")"));
        return Type(field.Type) + Modifiers(field.CustomModifiers) + (field.RefKind == RefKind.None ? "" : " &" + Modifiers(field.RefCustomModifiers));
    }

    static string Constant(IFieldSymbol field) => Convert.ToString(field.ConstantValue, System.Globalization.CultureInfo.InvariantCulture) ?? "absent";
}

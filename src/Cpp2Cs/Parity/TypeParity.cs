using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class TypeParity
{
    public static Finding[] Compare(string key, INamedTypeSymbol expected, INamedTypeSymbol actual)
    {
        List<Finding> findings = [];
        void Check(string code, string subject, string before, string after)
        {
            if (before != after) findings.Add(new(code, code == "META_FORMERLY_SERIALIZED" ? "LOW" : "HIGH", null, before, after, Reports.Digest(new[] { key, code, subject, before, after }), false));
        }
        if (expected.TypeKind != TypeKind.Enum && expected.IsSerializable)
            Check("META_SERIALIZABLE", expected.MetadataName, "True", actual.IsSerializable.ToString());
        var fields = actual.GetMembers().OfType<IFieldSymbol>().ToDictionary(f => f.MetadataName);
        foreach (var field in expected.GetMembers().OfType<IFieldSymbol>())
        {
            fields.TryGetValue(field.MetadataName, out var found);
            Check("META_FIELD_TYPE", field.Name, Signature(field), found == null ? "absent" : Signature(found));
            if (expected.TypeKind == TypeKind.Enum && field.HasConstantValue)
                Check("META_ENUM_VALUE", field.Name, Constant(field), found == null ? "absent" : Constant(found));
            foreach (var (attribute, code) in new[] { ("UnityEngine.SerializeField", "META_SERIALIZE_FIELD"), ("UnityEngine.SerializeReference", "META_SERIALIZE_FIELD"), ("UnityEngine.Serialization.FormerlySerializedAsAttribute", "META_FORMERLY_SERIALIZED") })
            {
                string[] Values(IFieldSymbol? f) => f?.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == attribute).Select(a => a.ToString() ?? attribute).Order(StringComparer.Ordinal).ToArray() ?? [];
                var before = Values(field);
                var after = Values(found);
                if (before.Except(after, StringComparer.Ordinal).Any()) Check(code, field.Name, string.Join(";", before), string.Join(";", after));
            }
        }
        return findings.ToArray();
    }

    static string Signature(IFieldSymbol field)
    {
        string Type(ITypeSymbol type) => type switch
        {
            IArrayTypeSymbol a => Type(a.ElementType) + (a.IsSZArray ? "[]" : "[" + (a.Rank == 1 ? "*" : new string(',',a.Rank - 1)) + "]"),
            IPointerTypeSymbol p => Type(p.PointedAtType) + "*",
            INamedTypeSymbol n => (n.ContainingType == null ? n.ContainingAssembly.Identity + "!" + n.ContainingNamespace.ToDisplayString() : Type(n.ContainingType)) + "." + n.MetadataName + (n.TypeArguments.Length == 0 ? "" : "<" + string.Join(',',n.TypeArguments.Select(Type)) + ">"),
            ITypeParameterSymbol p => "!" + p.Ordinal,
            _ => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
        };
        string Modifiers(IEnumerable<CustomModifier> modifiers) => string.Concat(modifiers.Select(m => (m.IsOptional ? " modopt(" : " modreq(") + Type(m.Modifier) + ")"));
        return Type(field.Type) + Modifiers(field.CustomModifiers) + (field.RefKind == RefKind.None ? "" : " &" + Modifiers(field.RefCustomModifiers));
    }

    static string Constant(IFieldSymbol field) => Convert.ToString(field.ConstantValue, System.Globalization.CultureInfo.InvariantCulture) ?? "absent";
}

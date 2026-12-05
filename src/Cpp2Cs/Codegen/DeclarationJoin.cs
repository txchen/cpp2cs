using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class DeclarationJoin
{
    public static (INamedTypeSymbol Type, List<(int Index, IMethodSymbol Member)> Methods) Pair(Metadata catalog, ImageRow image, int i, RuntimeTypes runtime, IAssemblySymbol original, MetadataReader originalMetadata, Dictionary<int, DefaultRow> defaults, bool singleScalarDeclaration = false)
    {
        List<(int, IMethodSymbol)> methods = [];
        var row = catalog.Types[i];
        var symbol = original.GetTypeByMetadataName(runtime.Name(i));
        // The compact scalar layout omits the managed <Module> TypeDef.
        uint token = singleScalarDeclaration && row.Token == 0x02000001 && originalMetadata.TypeDefinitions.Count == 2 ? 0x02000002 : row.Token;
        if (symbol == null || (uint)symbol.MetadataToken != token) throw new InvalidDataException($"Unpaired type: {runtime.Name(i)}.");
        if ((row.Parent < 0 ? null : runtime.Type(row.Parent)) != (symbol.BaseType == null ? null : NativeName(symbol.BaseType))) throw new InvalidDataException($"Base type differs for {runtime.Name(i)}.");
        var members = symbol.GetMembers().OfType<IMethodSymbol>().Where(m => (m.MetadataToken & 0xffffff) != 0).ToDictionary(m => m.MetadataToken);
        if (members.Count != row.Methods.Count) throw new InvalidDataException($"Method count differs for {runtime.Name(i)}.");
        var typeDefinition = originalMetadata.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle((int)(token & 0xffffff)));
        if (((uint)typeDefinition.Attributes & ~0x100000u) != (row.Flags & ~0x100000u)) throw new InvalidDataException($"Type flags differ for {runtime.Name(i)}.");
        var fields = symbol.GetMembers().OfType<IFieldSymbol>().ToDictionary(f => f.MetadataToken);
        if (typeDefinition.GetFields().Count != row.Fields.Count) throw new InvalidDataException($"Field count differs for {runtime.Name(i)}.");
        for (int n = 0; n < row.Fields.Count; n++)
        {
            var field = catalog.Fields[row.Fields.Start + n];
            if (symbol.TypeKind == TypeKind.Enum && field.Name == "value__" && symbol.EnumUnderlyingType is { } underlying && NativeName(underlying) == runtime.Type(field.Type) && !fields.ContainsKey((int)field.Token))
            {
                var handle = MetadataTokens.FieldDefinitionHandle((int)(field.Token & 0xffffff));
                if (!typeDefinition.GetFields().Contains(handle) || originalMetadata.GetString(originalMetadata.GetFieldDefinition(handle).Name) != "value__") throw new InvalidDataException($"Unpaired enum storage: {image.Name}!0x{field.Token:X8}.");
                continue;
            }
            if (!fields.TryGetValue((int)field.Token, out var value) || value.MetadataName != field.Name || NativeName(value.Type) != runtime.Type(field.Type) || value.IsStatic != runtime.IsStaticField(field.Type)) throw new InvalidDataException($"Unpaired field: {image.Name}!0x{field.Token:X8}.");
            if (value.HasConstantValue && defaults.TryGetValue(row.Fields.Start + n, out var d) && !Equals(value.ConstantValue, runtime.Default(d))) throw new InvalidDataException($"Field constant differs: {image.Name}!0x{field.Token:X8}.");
        }
        int Accessor(int index) => index < 0 ? 0 : (int)catalog.Methods[row.Methods.Start + index].Token;
        var properties = symbol.GetMembers().OfType<IPropertySymbol>().ToDictionary(p => p.MetadataToken);
        if (properties.Count != row.Properties.Count) throw new InvalidDataException($"Property count differs for {runtime.Name(i)}.");
        for (int n = 0; n < row.Properties.Count; n++)
        {
            var p = catalog.Properties[row.Properties.Start + n];
            if (!properties.TryGetValue((int)p.Token, out var property) || property.MetadataName != p.Name || (property.GetMethod?.MetadataToken ?? 0) != Accessor(p.Get) || (property.SetMethod?.MetadataToken ?? 0) != Accessor(p.Set)) throw new InvalidDataException($"Unpaired property: {image.Name}!0x{p.Token:X8}.");
        }
        var events = symbol.GetMembers().OfType<IEventSymbol>().ToDictionary(e => e.MetadataToken);
        if (events.Count != row.Events.Count) throw new InvalidDataException($"Event count differs for {runtime.Name(i)}.");
        for (int n = 0; n < row.Events.Count; n++)
        {
            var e = catalog.Events[row.Events.Start + n];
            if (!events.TryGetValue((int)e.Token, out var ev) || ev.MetadataName != e.Name || NativeName(ev.Type) != runtime.Type(e.Type) || (ev.AddMethod?.MetadataToken ?? 0) != Accessor(e.Add) || (ev.RemoveMethod?.MetadataToken ?? 0) != Accessor(e.Remove)) throw new InvalidDataException($"Unpaired event: {image.Name}!0x{e.Token:X8}.");
        }
        for (int j = row.Methods.Start; j < row.Methods.Start + row.Methods.Count; j++)
        {
            var method = catalog.Methods[j];
            if (!members.TryGetValue((int)method.Token, out var member) || member.MetadataName != method.Name || member.IsStatic != ((method.Flags & 16) != 0) || member.Arity != (method.Container < 0 ? 0 : catalog.Containers[method.Container].Parameters.Count) || member.Parameters.Length != method.Parameters.Count || !Matches(member, runtime.Signature(j))) throw new InvalidDataException($"Unpaired method: {image.Name}!0x{method.Token:X8}.");
            var definition = originalMetadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(member.MetadataToken & 0xffffff));
            if (method.Flags != (ushort)definition.Attributes || method.Implementation != (ushort)definition.ImplAttributes) throw new InvalidDataException($"Method flags differ: {image.Name}!0x{method.Token:X8}.");
            methods.Add((j, member));
        }
        return (symbol, methods);
    }

    public static IMethodSymbol? Method(Compilation context, MetadataReference image, string typeName, uint token, string name, MethodSignature signature)
    {
        var assembly = (IAssemblySymbol)context.GetAssemblyOrModuleSymbol(image)!;
        return assembly.GetTypeByMetadataName(typeName)?.GetMembers(name).OfType<IMethodSymbol>()
            .SingleOrDefault(m => m.MetadataToken == token && Matches(m, signature));
    }

    public static bool Matches(IMethodSymbol method, IMethodSymbol original, MethodSignature signature) =>
        method.Arity == original.Arity && method.RefKind == original.RefKind && method.IsStatic == original.IsStatic &&
        method.Parameters.Select(p => p.RefKind).SequenceEqual(original.Parameters.Select(p => p.RefKind)) && Matches(method, signature);

    public static bool Matches(IMethodSymbol method, MethodSignature signature)
    {
        return NativeName(method.ReturnType) + (method.RefKind == RefKind.None ? "" : "&") == signature.Result && method.Parameters.Select(p => NativeName(p.Type) + (p.RefKind == RefKind.None ? "" : "&")).SequenceEqual(signature.Parameters);
    }

    public static string NativeName(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array) return NativeName(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]";
        if (type is IPointerTypeSymbol pointer) return NativeName(pointer.PointedAtType) + "*";
        if (type is not INamedTypeSymbol named) return type.MetadataName;
        string prefix = named.ContainingType is { } parent ? NativeName(parent) + "+" : named.ContainingNamespace.IsGlobalNamespace ? "" : named.ContainingNamespace.ToDisplayString() + ".";
        return prefix + named.MetadataName + (named.Arity == 0 ? "" : "<" + string.Join(',', named.TypeArguments.Select(NativeName)) + ">");
    }
}

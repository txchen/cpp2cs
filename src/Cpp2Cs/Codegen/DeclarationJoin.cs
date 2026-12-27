using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class DeclarationJoin
{
    static readonly SymbolDisplayFormat ExplicitInterfaceFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.ExpandValueTuple);

    static uint? OriginalToken(ISymbol symbol)
    {
        var annotations = symbol.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == "Il2CppDummyDll.TokenAttribute").ToArray();
        if (annotations.Length == 0) return null;
        if (annotations is [var attribute] && attribute.NamedArguments.SingleOrDefault(p => p.Key == "Token").Value.Value is string text
            && text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && uint.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out uint token)) return token;
        throw new InvalidDataException($"Invalid token annotation on {symbol.MetadataName}.");
    }

    internal static int? AnnotatedOffset(MetadataReader reader, FieldDefinitionHandle field)
    {
        int? offset = null;
        var attributes = reader.GetFieldDefinition(field).GetCustomAttributes();
        if (attributes.Count == 0) return null;
        var names = new CallNames(reader);
        foreach (var handle in attributes)
        {
            var attribute = reader.GetCustomAttribute(handle);
            var constructor = attribute.Constructor;
            var owner = constructor.Kind == HandleKind.MethodDefinition ? reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType() :
                constructor.Kind == HandleKind.MemberReference ? reader.GetMemberReference((MemberReferenceHandle)constructor).Parent : default(EntityHandle);
            if (names.Owner(owner) != "Il2CppDummyDll.FieldOffsetAttribute") continue;
            var blob = reader.GetBlobReader(attribute.Value);
            if (offset != null || blob.ReadUInt16() != 1 || blob.ReadUInt16() != 1 || blob.ReadByte() is not (0x53 or 0x54) || blob.ReadByte() != 0x0e ||
                blob.ReadSerializedString() != "Offset" || blob.ReadSerializedString() is not string text || blob.RemainingBytes != 0 ||
                !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || !int.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out int value) || value < 0)
                throw new InvalidDataException($"Invalid field offset annotation: 0x{MetadataTokens.GetToken(field):X8}.");
            offset = value;
        }
        return offset;
    }

    static T Match<T>(IEnumerable<T> candidates, uint token, HashSet<int> used, string image) where T : ISymbol
    {
        var matches = candidates.Where(s => OriginalToken(s) is not uint annotated || annotated == token).Take(2).ToArray();
        if (matches is not [var member] || !used.Add(member.MetadataToken))
            throw new InvalidDataException($"Unpaired declaration: {image}!0x{token:X8}.");
        return member;
    }

    public static (INamedTypeSymbol Type, List<(int Index, IMethodSymbol Member)> Methods) Pair(Metadata catalog, ImageRow image, int i, RuntimeTypes runtime, IAssemblySymbol original, MetadataReader originalMetadata, Dictionary<int, DefaultRow> defaults, HashSet<int> used, bool nativeView = false, Action<string>? propertyIssue = null)
    {
        List<(int, IMethodSymbol)> methods = [];
        var row = catalog.Types[i];
        var symbol = original.GetTypeByMetadataName(runtime.Name(i));
        if (symbol == null) throw new InvalidDataException($"Missing declaration for {image.Name}!{runtime.Name(i)}.");
        Match([symbol], row.Token, used, image.Name);
        if ((row.Parent < 0 ? null : runtime.OpenType(i, row.Parent)) != (symbol.BaseType == null ? null : OpenName(symbol.BaseType))) throw new InvalidDataException($"Base type differs for {runtime.Name(i)}.");
        if (symbol.BaseType is { TypeKind: TypeKind.Error } unresolved && NativeName(unresolved) is "System.Enum" or "System.ValueType" or "System.MulticastDelegate")
            throw new InvalidDataException($"Cannot resolve {unresolved} for {runtime.Name(i)}. Use the matching core library or generate native declarations.");
        var typeDefinition = originalMetadata.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(symbol.MetadataToken & 0xffffff));
        int typeArity = row.Container < 0 ? 0 : catalog.Containers[row.Container].Parameters.Count;
        if (typeDefinition.GetGenericParameters().Count != typeArity) throw new InvalidDataException($"Type arity differs for {runtime.Name(i)}.");
        if (((uint)typeDefinition.Attributes & ~0x100000u) != (row.Flags & ~0x100000u)) throw new InvalidDataException($"Type flags differ for {runtime.Name(i)}.");
        if (typeDefinition.GetFields().Count != row.Fields.Count) throw new InvalidDataException($"Field count differs for {runtime.Name(i)}.");
        for (int n = 0; n < row.Fields.Count; n++)
        {
            var field = catalog.Fields[row.Fields.Start + n];
            var namedFields = symbol.GetMembers(field.Name).OfType<IFieldSymbol>().ToArray();
            string fieldType = runtime.OpenType(i, field.Type);
            void CheckOffset(FieldDefinitionHandle handle)
            {
                if (!runtime.IsStaticField(field.Type) && AnnotatedOffset(originalMetadata, handle) is int offset && offset != runtime.FieldOffset(i, n))
                    throw new InvalidDataException($"Field offset differs: {image.Name}!0x{field.Token:X8}.");
            }
            if (namedFields.Length == 0 && (field.Name == "value__" && symbol.TypeKind == TypeKind.Enum || symbol.GetMembers(field.Name).OfType<IEventSymbol>().Any()))
            {
                var names = new CallNames(originalMetadata);
                var handles = typeDefinition.GetFields().Where(h =>
                {
                    var raw = originalMetadata.GetFieldDefinition(h);
                    return originalMetadata.StringComparer.Equals(raw.Name, field.Name) && raw.DecodeSignature(names, default) == fieldType &&
                        raw.Attributes.HasFlag(System.Reflection.FieldAttributes.Static) == runtime.IsStaticField(field.Type);
                }).ToArray();
                if (handles is not [var handle] || !used.Add(MetadataTokens.GetToken(handle))) throw new InvalidDataException($"Unpaired storage: {image.Name}!0x{field.Token:X8}.");
                CheckOffset(handle);
                continue;
            }
            var value = Match(namedFields.Where(f => NativeFieldType(f, positional: true) == fieldType && f.IsStatic == runtime.IsStaticField(field.Type)), field.Token, used, image.Name);
            CheckOffset(MetadataTokens.FieldDefinitionHandle(value.MetadataToken & 0xffffff));
            if (value.HasConstantValue && defaults.TryGetValue(row.Fields.Start + n, out var d) && !Equals(value.ConstantValue, runtime.Default(d)))
                throw new InvalidDataException($"Field constant differs: {image.Name}!0x{field.Token:X8}. Check the supplied declaration or generate native declarations.");
        }
        var members = symbol.GetMembers().OfType<IMethodSymbol>().Where(m => (m.MetadataToken & 0xffffff) != 0).ToLookup(m => m.MetadataName);
        if (typeDefinition.GetMethods().Count != row.Methods.Count) throw new InvalidDataException($"Method count differs for {runtime.Name(i)}.");
        for (int j = row.Methods.Start; j < row.Methods.Start + row.Methods.Count; j++)
        {
            var method = catalog.Methods[j];
            var signature = runtime.OpenSignature(j);
            int arity = method.Container < 0 ? 0 : catalog.Containers[method.Container].Parameters.Count;
            var member = Match(members[method.Name].Where(m => m.IsStatic == ((method.Flags & 16) != 0) && m.Arity == arity && Matches(m, signature) && RefModes(m, method, catalog, runtime)), method.Token, used, image.Name);
            var definition = originalMetadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(member.MetadataToken & 0xffffff));
            var expected = nativeView && ((System.Reflection.MethodAttributes)method.Flags & System.Reflection.MethodAttributes.PinvokeImpl) != 0 &&
                runtime.PInvoke(j)?.SetLastError == null ? NativeAssembly.UnresolvedImport(method) :
                ((System.Reflection.MethodAttributes)method.Flags, (System.Reflection.MethodImplAttributes)method.Implementation);
            if (expected != (definition.Attributes, definition.ImplAttributes)) throw new InvalidDataException($"Method flags differ: {image.Name}!0x{method.Token:X8}.");
            methods.Add((j, member));
        }
        int Accessor(int index) => index < 0 ? 0 : methods[index].Item2.MetadataToken;
        foreach (var issue in PropertyIssues(catalog, i, symbol, "declaration",
            (member, index) => (member?.MetadataToken ?? 0) == Accessor(index)))
        {
            if (propertyIssue == null) throw new InvalidDataException(issue);
            propertyIssue(issue);
        }
        var events = symbol.GetMembers().OfType<IEventSymbol>().ToArray();
        if (events.Length != row.Events.Count) throw new InvalidDataException($"Event count differs for {runtime.Name(i)}.");
        for (int n = 0; n < row.Events.Count; n++)
        {
            var e = catalog.Events[row.Events.Start + n];
            Match(events.Where(s => s.MetadataName == e.Name && OpenName(s.Type) == runtime.OpenType(i, e.Type) && (s.AddMethod?.MetadataToken ?? 0) == Accessor(e.Add) && (s.RemoveMethod?.MetadataToken ?? 0) == Accessor(e.Remove)), e.Token, used, image.Name);
        }
        return (symbol, methods);
    }

    internal static IEnumerable<string> PropertyIssues(Metadata catalog, int index, INamedTypeSymbol type, string role, Func<IMethodSymbol?, int, bool> matchesAccessor)
    {
        var remaining = type.GetMembers().OfType<IPropertySymbol>().ToList();
        var range = catalog.Types[index].Properties;
        for (int n = range.Start; n < range.Start + range.Count; n++)
        {
            var property = catalog.Properties[n];
            var matches = remaining.Where(p => p.MetadataName == property.Name &&
                matchesAccessor(p.GetMethod, property.Get) && matchesAccessor(p.SetMethod, property.Set) &&
                (OriginalToken(p) is not uint token || token == property.Token)).Take(2).ToArray();
            if (matches is [var match]) remaining.Remove(match);
            else yield return $"Pair {role} property {type}.{property.Name} (0x{property.Token:X8}) by its accessor signatures.";
        }
        HashSet<int> bridges = [];
        foreach (var extra in remaining)
            if (!IsGetterBridge(extra))
                yield return $"Unexpected {role} property: {extra.ToDisplayString()}.";

        bool IsGetterBridge(IPropertySymbol property)
        {
            // A bridge for an inherited getter can have a MethodImpl but no native property row.
            if (property is not { IsStatic: false, Parameters.Length: 0, GetMethod: { } getter, SetMethod: null,
                ExplicitInterfaceImplementations: [{ GetMethod: { } target, SetMethod: null } contract] } ||
                OriginalToken(property) != null || getter.ExplicitInterfaceImplementations is not [var implementation] ||
                !SymbolEqualityComparer.Default.Equals(target, implementation) ||
                !SymbolEqualityComparer.Default.Equals(property.Type, contract.Type) || property.RefKind != contract.RefKind) return false;

            string prefix = contract.ContainingType.ToDisplayString(ExplicitInterfaceFormat).Replace(", ", ",") + ".";
            if (property.MetadataName != prefix + contract.MetadataName || getter.MetadataName != prefix + target.MetadataName) return false;
            var methods = catalog.Types[index].Methods;
            var matches = Enumerable.Range(0, methods.Count).Where(n =>
            {
                var method = catalog.Methods[methods.Start + n];
                const MethodAttributes flags = MethodAttributes.Private | MethodAttributes.Final | MethodAttributes.Virtual | MethodAttributes.SpecialName;
                const MethodAttributes mask = flags | MethodAttributes.MemberAccessMask | MethodAttributes.Static;
                return method.Name == getter.MetadataName && ((MethodAttributes)method.Flags & mask) == flags && matchesAccessor(getter, n);
            }).Take(2).ToArray();
            return matches is [int offset] && bridges.Add(offset) && !Enumerable.Range(Math.Max(0, range.Start), range.Count)
                .Any(n => catalog.Properties[n].Get == offset || catalog.Properties[n].Set == offset);
        }
    }

    internal static bool RefModes(IMethodSymbol member, MethodRow method, Metadata catalog, RuntimeTypes runtime)
    {
        if (!member.Parameters.Any(p => p.RefKind != RefKind.None)) return true;
        if (member.ContainingModule.GetMetadata() is not { } module) return false;
        var reader = module.GetMetadataReader();
        var definition = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(member.MetadataToken & 0xffffff));
        foreach (var handle in definition.GetParameters())
        {
            var parameter = reader.GetParameter(handle);
            if (parameter.SequenceNumber == 0) continue;
            int n = parameter.SequenceNumber - 1;
            if ((uint)n >= method.Parameters.Count) return false;
            if (member.Parameters[n].RefKind == RefKind.None) continue;
            ushort attributes = runtime.Attributes(catalog.Parameters[method.Parameters.Start + n].Type);
            if ((attributes & 3) != ((int)parameter.Attributes & 3)) return false;
        }
        return true;
    }

    public static IMethodSymbol? Method(Compilation context, MetadataReference image, string typeName, uint token, string name, MethodSignature signature, int arity = 0, Func<IMethodSymbol, bool>? accepts = null)
    {
        var assembly = context.GetAssemblyOrModuleSymbol(image) as IAssemblySymbol;
        var matches = assembly?.GetTypeByMetadataName(typeName)?.GetMembers(name).OfType<IMethodSymbol>()
            .Where(m => m.Arity == arity && Matches(m, signature) && (accepts?.Invoke(m) ?? true) && (OriginalToken(m) is not uint annotated || annotated == token)).Take(2).ToArray();
        return matches is [var member] ? member : null;
    }

    public static bool Matches(IMethodSymbol method, IMethodSymbol original, MethodSignature signature) =>
        method.Arity == original.Arity && method.RefKind == original.RefKind && method.IsStatic == original.IsStatic &&
        method.Parameters.Select(p => p.RefKind).SequenceEqual(original.Parameters.Select(p => p.RefKind)) && Matches(method, signature);

    public static bool Matches(IMethodSymbol method, MethodSignature signature)
    {
        return OpenName(method.ReturnType) + (method.RefKind == RefKind.None ? "" : "&") == signature.Result && method.Parameters.Select(p => OpenName(p.Type) + (p.RefKind == RefKind.None ? "" : "&")).SequenceEqual(signature.Parameters);
    }

    internal static string TypeParameter(ITypeParameterSymbol p)
    {
        if (p.TypeParameterKind == TypeParameterKind.Method) return "!!" + p.Ordinal;
        int offset = 0;
        for (var outer = p.DeclaringType?.ContainingType; outer != null; outer = outer.ContainingType)
            offset += outer.Arity;
        return "!" + (offset + p.Ordinal);
    }

    public static string NativeFieldType(IFieldSymbol field, bool positional = false) => field.IsFixedSizeBuffer
        ? NativeName(field.ContainingType, positional, "+<" + field.MetadataName + ">e__FixedBuffer")
        : NativeName(field.Type, positional);

    public static string NativeName(ITypeSymbol type) => NativeName(type, positional: false);
    internal static string OpenName(ITypeSymbol type) => NativeName(type, positional: true);

    static string NativeName(ITypeSymbol type, bool positional, string? suffix = null)
    {
        if (positional && type is ITypeParameterSymbol parameter) return TypeParameter(parameter);
        if (type is IArrayTypeSymbol array) return NativeName(array.ElementType, positional) + "[" + (array.Rank == 1 && !array.IsSZArray ? "*" : new string(',', array.Rank - 1)) + "]";
        if (type is IPointerTypeSymbol pointer) return NativeName(pointer.PointedAtType, positional) + "*";
        if (type is not INamedTypeSymbol named) return type.MetadataName;
        Stack<INamedTypeSymbol> chain = [];
        for (var part = named; part != null; part = part.ContainingType) chain.Push(part);
        Stack<string> spaces = [];
        for (var space = named.ContainingNamespace; !space.IsGlobalNamespace; space = space.ContainingNamespace) spaces.Push(space.MetadataName);
        string prefix = spaces.Count == 0 ? "" : string.Join('.', spaces) + ".";
        var args = chain.SelectMany(t => t.TypeArguments).Select(t => NativeName(t, positional)).ToArray();
        return prefix + string.Join("+", chain.Select(t => t.MetadataName)) + suffix + (args.Length == 0 ? "" : "<" + string.Join(',', args) + ">");
    }
}

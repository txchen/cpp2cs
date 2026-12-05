using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class Declarations
{
    const string Throw = " { throw new global::System.NotImplementedException(); }";
    public static string Id(string name) => SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : "@__metadata_" + Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(name));
    static string AttributeValue(TypedConstant value) => value.Kind == TypedConstantKind.Enum && value.Type is { } type ? "(" + Type(type) + ")(" + value.ToCSharpString() + ")" : value.ToCSharpString();
    static string Attributes(ISymbol member, string target = "") => string.Concat(member.GetAttributes().Where(a => target.Length == 0 || a.AttributeClass?.ToDisplayString() != "System.Runtime.CompilerServices.CompilerGeneratedAttribute").Where(a => a.AttributeClass?.ToDisplayString() is not ("System.Runtime.CompilerServices.NullableAttribute" or "System.Runtime.CompilerServices.NullableContextAttribute" or "System.Runtime.CompilerServices.IsReadOnlyAttribute" or "System.Runtime.CompilerServices.IsByRefLikeAttribute" or "System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute" or "System.Runtime.CompilerServices.TupleElementNamesAttribute" or "System.Reflection.DefaultMemberAttribute" or "System.Runtime.CompilerServices.ExtensionAttribute" or "System.Runtime.CompilerServices.DecimalConstantAttribute" or "System.Runtime.CompilerServices.DynamicAttribute" or "System.Runtime.CompilerServices.NativeIntegerAttribute" or "System.ParamArrayAttribute" or "System.Runtime.CompilerServices.AsyncStateMachineAttribute" or "System.Runtime.CompilerServices.IteratorStateMachineAttribute" or "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute")).Select(a => "[" + target + Type(a.AttributeClass ?? throw new InvalidDataException("Unresolved attribute type.")) + "(" + string.Join(", ", a.ConstructorArguments.Select(AttributeValue).Concat(a.NamedArguments.Select(p => Id(p.Key) + " = " + AttributeValue(p.Value)))) + ")] "));
    public static string Type(ITypeSymbol type) => string.Concat(type.ToDisplayParts(SymbolDisplayFormat.FullyQualifiedFormat).Select(p => p.Symbol is INamedTypeSymbol named && p.ToString() == named.Name && !SyntaxFacts.IsValidIdentifier(named.Name) ? Id(named.Name) : p.ToString()));
    static string Access(ISymbol symbol) => symbol.DeclaredAccessibility switch
    {
        Accessibility.Public => "public ",
        Accessibility.Private => "private ",
        Accessibility.Internal => "internal ",
        Accessibility.Protected => "protected ",
        Accessibility.ProtectedOrInternal => "protected internal ",
        Accessibility.ProtectedAndInternal => "private protected ",
        _ => ""
    };
    static string Flags(ISymbol symbol) => (symbol.IsStatic ? "static " : "") + (symbol.IsSealed && symbol.IsOverride ? "sealed " : "") + (symbol.IsAbstract && (symbol.IsStatic || symbol.ContainingType.TypeKind != TypeKind.Interface) ? "abstract " : "") + (symbol.IsOverride ? "override " : symbol.IsVirtual ? "virtual " : "");
    static string Parameters(IEnumerable<IParameterSymbol> parameters) => string.Join(", ", parameters.Select(p => (p.IsParams ? "params " : p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", _ => "" }) + Type(p.Type) + " " + Id(p.Name) + (p.HasExplicitDefaultValue ? " = " + Constant(p.Type, p.ExplicitDefaultValue) : "")));
    static string Constant(ITypeSymbol type, object? value)
    {
        if (value == null) return "default";
        string text = value switch
        {
            float f when float.IsFinite(f) => ScalarReturn.Expression("System.Single", f),
            double d when double.IsFinite(d) => ScalarReturn.Expression("System.Double", d),
            float f => "float." + (float.IsNaN(f) ? "NaN" : f > 0 ? "PositiveInfinity" : "NegativeInfinity"),
            double d => "double." + (double.IsNaN(d) ? "NaN" : d > 0 ? "PositiveInfinity" : "NegativeInfinity"),
            decimal d => d.ToString(System.Globalization.CultureInfo.InvariantCulture) + "m",
            _ => SymbolDisplay.FormatPrimitive(value, true, false)!
        };
        return (type.TypeKind == TypeKind.Enum ? "(" + Type(type) + ")" : "") + text;
    }
    static string ByRef(RefKind kind) => kind switch { RefKind.Ref => "ref ", RefKind.RefReadOnly => "ref readonly ", _ => "" };
    static string Generics(IEnumerable<ITypeParameterSymbol> parameters)
    {
        var names = parameters.Select(p => (p.Variance switch { VarianceKind.In => "in ", VarianceKind.Out => "out ", _ => "" }) + Id(p.Name)).ToArray();
        return names.Length == 0 ? "" : "<" + string.Join(", ", names) + ">";
    }
    static string Constraints(IEnumerable<ITypeParameterSymbol> parameters) => string.Concat(parameters.Select(p =>
    {
        List<string> parts = [];
        if (p.HasUnmanagedTypeConstraint) parts.Add("unmanaged");
        else if (p.HasValueTypeConstraint) parts.Add("struct");
        else if (p.HasReferenceTypeConstraint) parts.Add("class");
        parts.AddRange(p.ConstraintTypes.Select(Type));
        if (p.HasConstructorConstraint && !p.HasValueTypeConstraint && !p.HasUnmanagedTypeConstraint) parts.Add("new()");
        return parts.Count == 0 ? "" : " where " + Id(p.Name) + " : " + string.Join(", ", parts);
    }));

    public static SyntaxTree Source(INamedTypeSymbol type, IReadOnlyDictionary<int, string>? bodies = null, IReadOnlyDictionary<int, string>? initializers = null)
    {
        string space = type.ContainingNamespace.IsGlobalNamespace ? "" : "namespace " + type.ContainingNamespace.ToDisplayString() + ";\n";
        var tree = CSharpSyntaxTree.ParseText(space + Declaration(type, bodies, initializers));
        return tree.WithRootAndOptions(tree.GetRoot().NormalizeWhitespace(eol: "\n"), tree.Options);
    }

    static string Declaration(INamedTypeSymbol t, IReadOnlyDictionary<int, string>? bodies, IReadOnlyDictionary<int, string>? initializers)
    {
        string name = Id(t.Name) + Generics(t.TypeParameters);
        string prefix = LayoutAttributes.Type(t) + Attributes(t) + (t.IsSerializable && t.TypeKind is TypeKind.Class or TypeKind.Struct ? "[global::System.Serializable] " : "") + Access(t);
        if (t.TypeKind == TypeKind.Delegate && t.DelegateInvokeMethod is { } invoke)
            return prefix + "delegate " + ByRef(invoke.RefKind) + Type(invoke.ReturnType) + " " + name + "(" + Parameters(invoke.Parameters) + ")" + Constraints(t.TypeParameters) + ";";
        var members = t.GetMembers().OrderBy(m => m.MetadataToken).ToArray();
        if (t.TypeKind == TypeKind.Enum)
            return prefix + "enum " + name + " : " + Type(t.EnumUnderlyingType!) + " {" + string.Join(",", members.OfType<IFieldSymbol>().Where(f => f.HasConstantValue).Select(f => Id(f.Name) + " = " + Constant(t.EnumUnderlyingType!, f.ConstantValue))) + "}";
        string kind = t.TypeKind switch { TypeKind.Interface => "interface", TypeKind.Struct => "struct", TypeKind.Class => "class", _ => throw new InvalidDataException("Unsupported type kind.") };
        if (t.IsReadOnly) prefix += "readonly ";
        if (t.IsRefLikeType) prefix += "ref ";
        if (t.IsStatic) prefix += "static ";
        else if (t.TypeKind == TypeKind.Class) prefix += t.IsSealed ? "sealed " : t.IsAbstract ? "abstract " : "";
        List<string> bases = [];
        if (t.TypeKind == TypeKind.Class && t.BaseType is { SpecialType: not SpecialType.System_Object } parent) bases.Add(Type(parent));
        bases.AddRange(t.Interfaces.Select(Type));
        string body = string.Join("\n", members.Select(m => Member(m, bodies, initializers)));
        return prefix + kind + " " + name + (bases.Count == 0 ? "" : " : " + string.Join(", ", bases)) + Constraints(t.TypeParameters) + " {\n" + body + "\n}";
    }

    static IFieldSymbol? Backing(IPropertySymbol property) => property.ContainingType.GetMembers("<" + property.Name + ">k__BackingField").OfType<IFieldSymbol>().SingleOrDefault(f => f.IsStatic == property.IsStatic && SymbolEqualityComparer.Default.Equals(f.Type, property.Type) && f.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CompilerGeneratedAttribute"));

    static string Member(ISymbol member, IReadOnlyDictionary<int, string>? bodies, IReadOnlyDictionary<int, string>? initializers)
    {
        switch (member)
        {
            case INamedTypeSymbol nested: return Declaration(nested, bodies, initializers);
            case IFieldSymbol f:
                if (f.ContainingType.GetMembers().OfType<IPropertySymbol>().Any(p => SymbolEqualityComparer.Default.Equals(Backing(p), f))) return "";
                if (f.ContainingType.GetMembers(f.Name).OfType<IEventSymbol>().Any(e => !e.IsAbstract && SymbolEqualityComparer.Default.Equals(e.Type, f.Type))) return "";
                return LayoutAttributes.Field(f) + Attributes(f) + Access(f) + (f.IsConst ? "const " : (f.IsStatic ? "static " : "") + (f.IsReadOnly ? "readonly " : f.IsVolatile ? "volatile " : "")) + Type(f.Type) + " " + Id(f.Name) + (f.HasConstantValue ? " = " + Constant(f.Type, f.ConstantValue) : "") + ";";
            case IPropertySymbol p:
                var backing = Backing(p);
                string pending = backing == null ? Throw : " { _ = field; throw new global::System.NotImplementedException(); }";
                string Accessor(IMethodSymbol? accessor, string word) => accessor == null ? "" : (accessor.DeclaredAccessibility == p.DeclaredAccessibility ? "" : Access(accessor)) + word + (accessor.IsAbstract ? ";" : bodies?.GetValueOrDefault(accessor.MetadataToken) ?? pending);
                var explicitProperty = p.ExplicitInterfaceImplementations.SingleOrDefault();
                return (backing == null ? "" : LayoutAttributes.Field(backing, "field: ") + Attributes(backing, "field: ")) + Attributes(p) + (explicitProperty == null ? Access(p) + Flags(p) : p.IsStatic ? "static " : "") + ByRef(p.RefKind) + Type(p.Type) + " " + (explicitProperty == null ? "" : Type(explicitProperty.ContainingType) + ".") + (p.IsIndexer ? "this[" + Parameters(p.Parameters) + "]" : Id(explicitProperty?.Name ?? p.Name)) + " {" + Accessor(p.GetMethod, "get") + Accessor(p.SetMethod, p.SetMethod?.IsInitOnly == true ? "init" : "set") + "}";
            case IEventSymbol e:
                var explicitEvent = e.ExplicitInterfaceImplementations.SingleOrDefault();
                var storage = e.ContainingType.GetMembers(e.Name).OfType<IFieldSymbol>().SingleOrDefault(f => f.IsStatic == e.IsStatic && SymbolEqualityComparer.Default.Equals(f.Type, e.Type));
                return (storage == null ? "" : LayoutAttributes.Field(storage, "field: ") + Attributes(storage, "field: ")) + Attributes(e) + (explicitEvent == null ? Access(e) + Flags(e) : e.IsStatic ? "static " : "") + "event " + Type(e.Type) + " " + (explicitEvent == null ? Id(e.Name) : Type(explicitEvent.ContainingType) + "." + Id(explicitEvent.Name)) + (e.IsAbstract || storage != null ? ";" : " {add" + (bodies?.GetValueOrDefault(e.AddMethod!.MetadataToken) ?? Throw) + " remove" + (bodies?.GetValueOrDefault(e.RemoveMethod!.MetadataToken) ?? Throw) + "}");
            case IMethodSymbol m when m.AssociatedSymbol != null: return "";
            case IMethodSymbol m when m.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor:
                return Attributes(m) + (m.IsStatic ? "static " : Access(m)) + Id(m.ContainingType.Name) + "(" + Parameters(m.Parameters) + ")" + initializers?.GetValueOrDefault(m.MetadataToken) + (bodies?.GetValueOrDefault(m.MetadataToken) ?? Throw);
            case IMethodSymbol m when m.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion:
                var format = SymbolDisplayFormat.FullyQualifiedFormat.WithMemberOptions(SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters).WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeParamsRefOut);
                return Attributes(m) + Access(m) + Flags(m) + m.ToDisplayString(format) + (m.IsAbstract ? ";" : bodies?.GetValueOrDefault(m.MetadataToken) ?? Throw);
            case IMethodSymbol m when m.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or MethodKind.DelegateInvoke:
                string import = "";
                if (m.GetDllImportData() is { } dll)
                {
                    const string interop = "global::System.Runtime.InteropServices.";
                    string Bool(bool flag) => flag ? "true" : "false";
                    import = "[" + interop + "DllImport(" + SymbolDisplay.FormatLiteral(dll.ModuleName!, true) + ", EntryPoint = " + SymbolDisplay.FormatLiteral(dll.EntryPointName ?? m.Name, true) + ", CharSet = (" + interop + "CharSet)" + (int)dll.CharacterSet + ", CallingConvention = (" + interop + "CallingConvention)" + (int)dll.CallingConvention + ", ExactSpelling = " + Bool(dll.ExactSpelling) + ", SetLastError = " + Bool(dll.SetLastError) + ", PreserveSig = " + Bool(m.MethodImplementationFlags.HasFlag(System.Reflection.MethodImplAttributes.PreserveSig)) + (dll.BestFitMapping is bool fit ? ", BestFitMapping = " + Bool(fit) : "") + (dll.ThrowOnUnmappableCharacter is bool reject ? ", ThrowOnUnmappableChar = " + Bool(reject) : "") + ")] ";
                }
                var explicitMethod = m.ExplicitInterfaceImplementations.SingleOrDefault();
                return Attributes(m) + import + (explicitMethod == null ? Access(m) + Flags(m) : m.IsStatic ? "static " : "") + (m.IsExtern ? "extern " : "") + ByRef(m.RefKind) + Type(m.ReturnType) + " " + (explicitMethod == null ? Id(m.Name) : Type(explicitMethod.ContainingType) + "." + Id(explicitMethod.Name)) + Generics(m.TypeParameters) + "(" + Parameters(m.Parameters) + ")" + (m.IsOverride || explicitMethod != null ? "" : Constraints(m.TypeParameters)) + (m.IsAbstract || m.IsExtern ? ";" : bodies?.GetValueOrDefault(m.MetadataToken) ?? Throw);
            default: throw new InvalidDataException($"Unsupported declaration: {member.MetadataName}.");
        }
    }
}

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class Declarations
{
    internal const string GeneratedCode = "System.CodeDom.Compiler.GeneratedCodeAttribute";
    const string Throw = " { throw new global::System.NotImplementedException(); }";
    internal static string Identifier(string name) => SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None
        ? name : "__metadata_" + Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(name));

    public static string Id(string name) => "@" + Identifier(name);
    static string TypeId(string name) => SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None &&
        name is not ("file" or "required" or "scoped" or "extension") ? Identifier(name) : Id(name);

    static string AttributeValue(TypedConstant value) => value switch
    {
        { IsNull: true, Type: { } type } => "(" + Type(type) + ")null",
        { Kind: TypedConstantKind.Array, Type: IArrayTypeSymbol array } => "new " + Type(array.ElementType) + "[] { " + string.Join(", ", value.Values.Select(AttributeValue)) + " }",
        { Kind: TypedConstantKind.Type, Value: ITypeSymbol type } => "typeof(" + Type(type) + ")",
        { Kind: TypedConstantKind.Enum, Type: { } type } => Constant(type, value.Value),
        { Type.SpecialType: SpecialType.System_Single or SpecialType.System_Double } => Constant(value.Type, value.Value),
        { Type.SpecialType: SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16 } => value.ToCSharpString() is var literal && literal.StartsWith('-') ? "(" + Type(value.Type!) + ")(" + literal + ")" : "(" + Type(value.Type!) + ")" + literal,
        _ => value.ToCSharpString()
    };
    static string Attributes(ISymbol member, string target = "") => Implementation(member) + AttributeList(member.GetAttributes(), target, member);
    static string AttributeList(IEnumerable<AttributeData> attributes, string target, ISymbol member) => string.Concat(attributes.Where(a => a.AttributeClass?.ContainingNamespace.ToDisplayString() != "Il2CppDummyDll").Where(a => target.Length == 0 || a.AttributeClass?.ToDisplayString() != "System.Runtime.CompilerServices.CompilerGeneratedAttribute").Where(a => a.AttributeClass?.ToDisplayString() is not ("System.Runtime.CompilerServices.NullableAttribute" or "System.Runtime.CompilerServices.FixedBufferAttribute" or "System.Runtime.CompilerServices.NullableContextAttribute" or "System.Runtime.CompilerServices.IsReadOnlyAttribute" or "System.Runtime.CompilerServices.IsByRefLikeAttribute" or "System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute" or "System.Runtime.CompilerServices.TupleElementNamesAttribute" or "System.Runtime.CompilerServices.ExtensionAttribute" or "System.Runtime.CompilerServices.DecimalConstantAttribute" or "System.Runtime.CompilerServices.DynamicAttribute" or "System.Runtime.CompilerServices.NativeIntegerAttribute" or "System.ParamArrayAttribute" or "System.Runtime.CompilerServices.AsyncStateMachineAttribute" or "System.Runtime.CompilerServices.IteratorStateMachineAttribute" or "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute")).Where(a => a.AttributeClass?.ToDisplayString() != "System.Reflection.DefaultMemberAttribute" || member is not INamedTypeSymbol named || !named.GetMembers().OfType<IPropertySymbol>().Any(p => p.IsIndexer || p.Parameters.Length != 0)).Select(a => "[" + target + Type(a.AttributeClass ?? throw new InvalidDataException("Unresolved attribute type.")) + "(" + string.Join(", ", a.ConstructorArguments.Select(AttributeValue).Concat(a.NamedArguments.Select(p => Id(p.Key) + " = " + AttributeValue(p.Value)))) + ")] "));
    static string Implementation(ISymbol member)
    {
        if (member is not IMethodSymbol method) return "";
        const System.Reflection.MethodImplAttributes mask = System.Reflection.MethodImplAttributes.AggressiveInlining | System.Reflection.MethodImplAttributes.NoInlining | System.Reflection.MethodImplAttributes.NoOptimization | System.Reflection.MethodImplAttributes.Synchronized;
        var flagsToKeep = method.MethodKind == MethodKind.Destructor ? mask | System.Reflection.MethodImplAttributes.InternalCall : mask;
        int flags = (int)(method.MethodImplementationFlags & flagsToKeep);
        return flags == 0 ? "" : $"[global::System.Runtime.CompilerServices.MethodImpl((global::System.Runtime.CompilerServices.MethodImplOptions){flags})] ";
    }

    public static string Type(ITypeSymbol type) => string.Concat(type.ToDisplayParts(SymbolDisplayFormat.FullyQualifiedFormat).Select(p =>
        p.Symbol is INamedTypeSymbol named && p.ToString() == named.Name && !SyntaxFacts.IsValidIdentifier(named.Name) ? Id(named.Name) :
        p.Symbol is ITypeParameterSymbol param && p.ToString() == param.Name && !SyntaxFacts.IsValidIdentifier(param.Name) ? Id(param.Name) :
        p.ToString()));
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
    static string Parameters(IEnumerable<IParameterSymbol> parameters)
    {
        var list = parameters as IList<IParameterSymbol> ?? [.. parameters];
        return string.Join(", ", list.Select((p, i) =>
        {
            bool mustUseAttributes = p.HasExplicitDefaultValue && list.Skip(i + 1).Any(next => !next.HasExplicitDefaultValue && !next.IsParams);
            string optionalAttributes = "";
            if (mustUseAttributes)
            {
                bool hasOptional = p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.OptionalAttribute");
                bool hasDefault = p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() is "System.Runtime.InteropServices.DefaultParameterValueAttribute" or "System.Runtime.CompilerServices.DecimalConstantAttribute");
                if (!hasOptional) optionalAttributes += "[global::System.Runtime.InteropServices.Optional] ";
                if (!hasDefault && !(p.ExplicitDefaultValue == null && p.Type.IsValueType))
                {
                    if (p.Type.SpecialType == SpecialType.System_Decimal && p.ExplicitDefaultValue is decimal dec)
                    {
                        int[] bits = decimal.GetBits(dec);
                        byte scale = (byte)((bits[3] >> 16) & 0x7f);
                        byte sign = (byte)(bits[3] < 0 ? 0x80 : 0);
                        uint hi = unchecked((uint)bits[2]), mid = unchecked((uint)bits[1]), lo = unchecked((uint)bits[0]);
                        optionalAttributes += $"[global::System.Runtime.CompilerServices.DecimalConstant({scale}, {sign}, {hi}u, {mid}u, {lo}u)] ";
                    }
                    else
                    {
                        string val = p.ExplicitDefaultValue == null ? "null" : Constant(p.Type, p.ExplicitDefaultValue);
                        if (p.Type.SpecialType is SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16)
                            val = "(" + Type(p.Type) + ")" + (val.StartsWith('-') ? "(" + val + ")" : val);
                        optionalAttributes += "[global::System.Runtime.InteropServices.DefaultParameterValue(" + val + ")] ";
                    }
                }
            }
            return optionalAttributes + Attributes(p) + (p.Ordinal == 0 && p.ContainingSymbol is IMethodSymbol { IsExtensionMethod: true } ? "this " : "") + (p.IsParams ? "params " : p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", RefKind.RefReadOnlyParameter => "ref readonly ", _ => "" }) + Type(p.Type) + " " + Id(p.Name) + (p.HasExplicitDefaultValue && !mustUseAttributes ? " = " + Constant(p.Type, p.ExplicitDefaultValue) : "");
        }));
    }
    static string Constant(ITypeSymbol type, object? value)
    {
        if (value == null) return "default";
        string text = Literal(value);
        if (type.TypeKind != TypeKind.Enum) return text;
        return "(" + Type(type) + ")" + (text.StartsWith('-') ? "(" + text + ")" : text);
    }

    internal static string Literal(object value) => value switch
    {
        float f when float.IsFinite(f) => ScalarReturn.Expression("System.Single", f),
        double d when double.IsFinite(d) => ScalarReturn.Expression("System.Double", d),
        float f => float.IsNaN(f) ? "(0f / 0f)" : f > 0 ? "(1f / 0f)" : "(-1f / 0f)",
        double d => double.IsNaN(d) ? "(0d / 0d)" : d > 0 ? "(1d / 0d)" : "(-1d / 0d)",
        decimal d => d.ToString(System.Globalization.CultureInfo.InvariantCulture) + "m",
        _ => SymbolDisplay.FormatPrimitive(value, true, false)!
    };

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

    public static SyntaxTree Source(INamedTypeSymbol type, IReadOnlyDictionary<int, string>? bodies = null,
        IReadOnlyDictionary<int, string>? initializers = null, IReadOnlyDictionary<int, PInvokeInfo?>? imports = null,
        IReadOnlySet<int>? fieldLikeEvents = null)
    {
        string space = type.ContainingNamespace.IsGlobalNamespace ? "" : "namespace " + type.ContainingNamespace.ToDisplayString() + ";\n";
        var tree = CSharpSyntaxTree.ParseText(space + Declaration(type, bodies, initializers, imports, fieldLikeEvents));
        return tree.WithRootAndOptions(tree.GetRoot().NormalizeWhitespace(eol: "\n"), tree.Options);
    }

    internal static SyntaxTree BindGeneratedCode(CSharpCompilation declarations, SyntaxTree scaffold, SyntaxTree tree, INamedTypeSymbol type, Action<string> report)
    {
        if (!tree.GetText().ToString().Contains("global::" + GeneratedCode, StringComparison.Ordinal)) return tree;
        var compilation = tree == scaffold ? declarations : declarations.ReplaceSyntaxTree(scaffold, tree);
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot();
        var missing = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.AttributeSyntax>()
            .Where(a => a.Name.ToString() == "global::" + GeneratedCode && model.GetSymbolInfo(a).Symbol is not IMethodSymbol)
            .ToArray();
        if (missing.Length == 0) return tree;
        foreach (var attribute in missing)
            report($"Omitted {attribute} in {type} at line {attribute.GetLocation().GetLineSpan().StartLinePosition.Line + 1}. The target constructor does not resolve.");
        return tree.WithRootAndOptions(root.RemoveNodes(missing.Select(a => a.Parent!), SyntaxRemoveOptions.KeepNoTrivia)!, tree.Options);
    }

    static bool AccessibleInMethodScope(IMethodSymbol method, INamedTypeSymbol privateType)
    {
        var scope = privateType.ContainingType;
        if (scope == null) return false;
        bool hasPrivateEnclosing = method.DeclaredAccessibility == Accessibility.Private;
        for (var current = method.ContainingType; current != null; current = current.ContainingType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, scope)) return hasPrivateEnclosing;
            if (current.DeclaredAccessibility == Accessibility.Private) hasPrivateEnclosing = true;
        }
        return false;
    }

    static bool HasLessAccessibleType(IMethodSymbol method, ITypeSymbol type) => type switch
    {
        INamedTypeSymbol named =>
            (named.DeclaredAccessibility == Accessibility.Private && !AccessibleInMethodScope(method, named)) ||
            (named.ContainingType != null && HasLessAccessibleType(method, named.ContainingType)) ||
            named.TypeArguments.Any(arg => HasLessAccessibleType(method, arg)),
        IArrayTypeSymbol array => HasLessAccessibleType(method, array.ElementType),
        IPointerTypeSymbol pointer => HasLessAccessibleType(method, pointer.PointedAtType),
        _ => false
    };

    static string MemberAccess(IMethodSymbol m)
    {
        if (!SyntaxFacts.IsValidIdentifier(m.Name) && !m.IsVirtual && !m.IsOverride && !m.IsAbstract && m.ExplicitInterfaceImplementations.IsEmpty &&
            (HasLessAccessibleType(m, m.ReturnType) || m.Parameters.Any(p => HasLessAccessibleType(m, p.Type))))
            return "private ";
        return Access(m);
    }

    static bool Pointer(ITypeSymbol type) => type is IPointerTypeSymbol or IFunctionPointerTypeSymbol || type is IArrayTypeSymbol array && Pointer(array.ElementType);

    static bool Unsafe(ISymbol member) => member switch
    {
        IMethodSymbol m => Pointer(m.ReturnType) || m.Parameters.Any(p => Pointer(p.Type)),
        IFieldSymbol f => Pointer(f.Type),
        IPropertySymbol p => Pointer(p.Type) || p.Parameters.Any(a => Pointer(a.Type)),
        _ => false
    };

    static string StubInitializer(IMethodSymbol method)
    {
        if (method.IsStatic || method.ContainingType.TypeKind != TypeKind.Class || method.ContainingType.BaseType is not { } parent) return "";
        var accessible = parent.InstanceConstructors.Where(m => m.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal ||
            SymbolEqualityComparer.Default.Equals(m.ContainingAssembly, method.ContainingAssembly) && m.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedAndInternal).ToArray();
        if (accessible.Any(m => m.Parameters.All(p => p.IsOptional || p.IsParams))) return "";
        var target = accessible.Where(m => m.Parameters.All(p => p.RefKind == RefKind.None)).OrderBy(m => m.Parameters.Length).ThenBy(m => m.MetadataToken).FirstOrDefault();
        return target == null ? "" : " : base(" + string.Join(", ", target.Parameters.Select((p, n) => (n == 0 ? "false ? " : "") + "default(" + Type(p.Type) + ")" + (n == 0 ? " : throw new global::System.NotImplementedException()" : ""))) + ")";
    }

    static string Declaration(INamedTypeSymbol t, IReadOnlyDictionary<int, string>? bodies,
        IReadOnlyDictionary<int, string>? initializers, IReadOnlyDictionary<int, PInvokeInfo?>? imports,
        IReadOnlySet<int>? fieldLikeEvents)
    {
        string name = TypeId(t.Name) + Generics(t.TypeParameters);
        string prefix = LayoutAttributes.Type(t) + Attributes(t) + (t.IsSerializable && t.TypeKind is TypeKind.Class or TypeKind.Struct ? "[global::System.Serializable] " : "") + Access(t);
        if (t.GetMembers().Any(Unsafe)) prefix += "unsafe ";
        if (t.TypeKind == TypeKind.Delegate && t.DelegateInvokeMethod is { } invoke)
            return prefix + "delegate " + ByRef(invoke.RefKind) + Type(invoke.ReturnType) + " " + name + "(" + Parameters(invoke.Parameters) + ")" + Constraints(t.TypeParameters) + ";";
        static int Position(ISymbol member) => member switch
        {
            IPropertySymbol p => Math.Min(p.GetMethod?.MetadataToken ?? int.MaxValue, p.SetMethod?.MetadataToken ?? int.MaxValue),
            IEventSymbol e => Math.Min(e.AddMethod?.MetadataToken ?? int.MaxValue, e.RemoveMethod?.MetadataToken ?? int.MaxValue),
            _ => member.MetadataToken
        };
        var members = t.GetMembers().OrderBy(Position).ToArray();
        if (t.TypeKind == TypeKind.Enum)
            return prefix + "enum " + name + " : " + Type(t.EnumUnderlyingType!) + " {" + string.Join(",", members.OfType<IFieldSymbol>().Where(f => f.HasConstantValue).Select(f => Attributes(f) + Id(f.Name) + " = " + Constant(t.EnumUnderlyingType!, f.ConstantValue))) + "}";
        string kind = t.TypeKind switch { TypeKind.Interface => "interface", TypeKind.Struct => "struct", TypeKind.Class => "class", _ => throw new InvalidDataException("Unsupported type kind.") };
        if (t.IsReadOnly) prefix += "readonly ";
        if (t.IsRefLikeType || t.TypeKind == TypeKind.Struct && members.OfType<IFieldSymbol>().Any(f => !f.IsStatic && f.Type.IsRefLikeType)) prefix += "ref ";
        if (t.IsStatic) prefix += "static ";
        else if (t.TypeKind == TypeKind.Class) prefix += t.IsSealed ? "sealed " : t.IsAbstract ? "abstract " : "";
        List<string> bases = [];
        if (t.TypeKind == TypeKind.Class && t.BaseType is { SpecialType: not SpecialType.System_Object } parent) bases.Add(Type(parent));
        bases.AddRange(t.Interfaces.Select(Type));
        string body = string.Join("\n", members.Select(m => Member(m, bodies, initializers, imports, fieldLikeEvents)));
        return prefix + kind + " " + name + (bases.Count == 0 ? "" : " : " + string.Join(", ", bases)) + Constraints(t.TypeParameters) + " {\n" + body + "\n}";
    }

    static ITypeSymbol ReturnType(IMethodSymbol method)
    {
        if (method.ReturnType.IsTupleType && method.Arity == 0)
            foreach (var contract in method.ContainingType.AllInterfaces)
                foreach (var member in contract.GetMembers(method.Name).OfType<IMethodSymbol>())
                    if (member.ReturnType.IsTupleType && SymbolEqualityComparer.Default.Equals(
                        method.ContainingType.FindImplementationForInterfaceMember(member), method))
                        return member.ReturnType;
        return method.ReturnType;
    }

    static IFieldSymbol? Backing(IPropertySymbol property) => property.ContainingType.GetMembers("<" + property.Name + ">k__BackingField").OfType<IFieldSymbol>().SingleOrDefault(f => f.IsStatic == property.IsStatic && SymbolEqualityComparer.Default.Equals(f.Type, property.Type) && f.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CompilerGeneratedAttribute"));

    static string Member(ISymbol member, IReadOnlyDictionary<int, string>? bodies,
        IReadOnlyDictionary<int, string>? initializers, IReadOnlyDictionary<int, PInvokeInfo?>? imports,
        IReadOnlySet<int>? fieldLikeEvents)
    {
        switch (member)
        {
            case INamedTypeSymbol nested when nested.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(f => f.IsFixedSizeBuffer && nested.MetadataName == "<" + f.MetadataName + ">e__FixedBuffer"): return "";
            case INamedTypeSymbol nested: return Declaration(nested, bodies, initializers, imports, fieldLikeEvents);
            case IFieldSymbol f:
                if (f.ContainingType.GetMembers().OfType<IPropertySymbol>().Any(p => SymbolEqualityComparer.Default.Equals(Backing(p), f))) return "";
                if (f.IsFixedSizeBuffer && f.Type is IPointerTypeSymbol buffer) return LayoutAttributes.Field(f) + Attributes(f) + Access(f) + "fixed " + Type(buffer.PointedAtType) + " " + Id(f.Name) + "[" + f.FixedSize + "];";
                if (f.ContainingType.GetMembers(f.Name).OfType<IEventSymbol>().Any(e => !e.IsAbstract && SymbolEqualityComparer.Default.Equals(e.Type, f.Type))) return "";
                return LayoutAttributes.Field(f) + Attributes(f) + (f.IsStatic && f.ContainingType.MetadataName == "<PrivateImplementationDetails>" && f.Type.DeclaredAccessibility == Accessibility.Private ? "private " : Access(f)) + (f.IsConst ? "const " : (f.IsStatic ? "static " : "") + (f.IsReadOnly ? "readonly " : f.IsVolatile ? "volatile " : "")) + Type(f.Type) + " " + Id(f.Name) + (f.HasConstantValue ? " = " + Constant(f.Type, f.ConstantValue) :
                    initializers?.GetValueOrDefault(f.MetadataToken) is string value && f.ContainingType.InstanceConstructors is [var ctor] &&
                    bodies?.ContainsKey(ctor.MetadataToken) == true ? " = " + value : "") + ";";
            case IPropertySymbol p:
                var backing = Backing(p);
                string pending = backing == null ? Throw : " { _ = field; throw new global::System.NotImplementedException(); }";
                string Accessor(IMethodSymbol? accessor, string word) => accessor == null ? "" : (accessor.DeclaredAccessibility == p.DeclaredAccessibility ? "" : Access(accessor)) + word + (accessor.IsAbstract ? ";" : bodies?.GetValueOrDefault(accessor.MetadataToken) ?? pending);
                var explicitProperty = p.ExplicitInterfaceImplementations.SingleOrDefault();
                string get = Accessor(p.GetMethod, "get"), set = Accessor(p.SetMethod, p.SetMethod?.IsInitOnly == true ? "init" : "set");
                string accessors = p.SetMethod?.MetadataToken < p.GetMethod?.MetadataToken ? set + get : get + set;
                string indexerName = explicitProperty == null && p.IsIndexer && p.MetadataName != "Item" ? "[global::System.Runtime.CompilerServices.IndexerName(" + SymbolDisplay.FormatLiteral(p.MetadataName, true) + ")] " : "";
                return indexerName + (backing == null ? "" : LayoutAttributes.Field(backing, "field: ") + Attributes(backing, "field: ")) + Attributes(p) + (explicitProperty == null ? Access(p) + Flags(p) : p.IsStatic ? "static " : "") + ByRef(p.RefKind) + Type(p.Type) + " " + (explicitProperty == null ? "" : Type(explicitProperty.ContainingType) + ".") + (p.IsIndexer || p.Parameters.Length != 0 ? "this[" + Parameters(p.Parameters) + "]" : Id(explicitProperty?.Name ?? p.Name)) + " {" + accessors + "}";
            case IEventSymbol e:
                var explicitEvent = e.ExplicitInterfaceImplementations.SingleOrDefault();
                var storage = e.ContainingType.GetMembers(e.Name).OfType<IFieldSymbol>().SingleOrDefault(f => f.IsStatic == e.IsStatic && SymbolEqualityComparer.Default.Equals(f.Type, e.Type));
                bool isFieldLike = e.IsAbstract || storage != null || (explicitEvent == null && fieldLikeEvents?.Contains(e.MetadataToken) == true);
                return (storage == null ? "" : LayoutAttributes.Field(storage, "field: ") + Attributes(storage, "field: ")) + Attributes(e) + (explicitEvent == null ? Access(e) + Flags(e) : e.IsStatic ? "static " : "") + "event " + Type(e.Type) + " " + (explicitEvent == null ? Id(e.Name) : Type(explicitEvent.ContainingType) + "." + Id(explicitEvent.Name)) + (isFieldLike ? ";" : " {add" + (bodies?.GetValueOrDefault(e.AddMethod!.MetadataToken) ?? Throw) + " remove" + (bodies?.GetValueOrDefault(e.RemoveMethod!.MetadataToken) ?? Throw) + "}");
            case IMethodSymbol m when m.AssociatedSymbol != null || m.ContainingType.GetMembers().OfType<IPropertySymbol>().Any(p => p.GetMethod?.MetadataToken == m.MetadataToken || p.SetMethod?.MetadataToken == m.MetadataToken): return "";
            case IMethodSymbol { MethodKind: MethodKind.Destructor } m:
                bool externalFinalizer = m.IsExtern || m.MethodImplementationFlags.HasFlag(System.Reflection.MethodImplAttributes.InternalCall);
                return Attributes(m) + (externalFinalizer ? "extern ~" : "~") + TypeId(m.ContainingType.Name) + "()" + (externalFinalizer ? ";" : bodies?.GetValueOrDefault(m.MetadataToken) ?? Throw);
            case IMethodSymbol m when m.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor:
                return Attributes(m) + (m.IsStatic ? "static " : Access(m)) + TypeId(m.ContainingType.Name) + "(" + Parameters(m.Parameters) + ")" + (initializers?.GetValueOrDefault(m.MetadataToken) ?? StubInitializer(m)) + (bodies?.GetValueOrDefault(m.MetadataToken) ?? Throw);
            case IMethodSymbol m when m.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion:
                var format = SymbolDisplayFormat.FullyQualifiedFormat.WithMemberOptions(SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters).WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeParamsRefOut);
                return Attributes(m) + Access(m) + Flags(m) + m.ToDisplayString(format) + (m.IsAbstract ? ";" : bodies?.GetValueOrDefault(m.MetadataToken) ?? Throw);
            case IMethodSymbol m when m.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or MethodKind.DelegateInvoke:
                string import = "";
                PInvokeInfo? recovered = null;
                bool overrideImport = imports?.TryGetValue(m.MetadataToken, out recovered) == true;
                bool preserveSig = m.MethodImplementationFlags.HasFlag(System.Reflection.MethodImplAttributes.PreserveSig);
                if (recovered != null) import = ImportAttribute(recovered, preserveSig);
                else if (!overrideImport && m.GetDllImportData() is { ModuleName: not null } dll)
                {
                    var declared = new PInvokeInfo(dll.ModuleName, dll.EntryPointName ?? m.Name, dll.CallingConvention, dll.CharacterSet, dll.SetLastError)
                    { ExactSpelling = dll.ExactSpelling };
                    import = ImportAttribute(declared, preserveSig, dll.BestFitMapping, dll.ThrowOnUnmappableCharacter);
                }
                bool external = overrideImport ? recovered != null : m.IsExtern;
                var explicitMethod = m.ExplicitInterfaceImplementations.SingleOrDefault();
                if (explicitMethod is { MethodKind: MethodKind.PropertyGet, AssociatedSymbol: IPropertySymbol { SetMethod: null, Parameters.Length: 0 } property })
                    return ByRef(m.RefKind) + Type(m.ReturnType) + " " + Type(property.ContainingType) + "." + Id(property.Name) +
                        " { get" + (bodies?.GetValueOrDefault(m.MetadataToken) ?? Throw) + " }";
                return AttributeList(m.GetReturnTypeAttributes(), "return: ", m) + Attributes(m) + import + (explicitMethod == null ? MemberAccess(m) + Flags(m) : m.IsStatic ? "static " : "") + (external ? "extern " : "") + ByRef(m.RefKind) + Type(ReturnType(m)) + " " + (explicitMethod == null ? Id(m.Name) : Type(explicitMethod.ContainingType) + "." + Id(explicitMethod.Name)) + Generics(m.TypeParameters) + "(" + Parameters(m.Parameters) + ")" + (m.IsOverride || explicitMethod != null ? "" : Constraints(m.TypeParameters)) + (m.IsAbstract || external ? ";" : bodies?.GetValueOrDefault(m.MetadataToken) ?? Throw);
            default: throw new InvalidDataException($"Unsupported declaration: {member.MetadataName}.");
        }
    }

    static string ImportAttribute(PInvokeInfo import, bool preserveSig, bool? bestFit = null, bool? reject = null)
    {
        const string interop = "global::System.Runtime.InteropServices.";
        static string Bool(bool flag) => flag ? "true" : "false";
        return "[" + interop + "DllImport(" + SymbolDisplay.FormatLiteral(import.Module, true) +
            ", EntryPoint = " + SymbolDisplay.FormatLiteral(import.EntryPoint, true) +
            ", CharSet = (" + interop + "CharSet)" + (int)import.CharSet +
            ", CallingConvention = (" + interop + "CallingConvention)" + (int)import.CallingConvention +
            ", ExactSpelling = " + Bool(import.ExactSpelling) + ", SetLastError = " + Bool(import.SetLastError!.Value) +
            ", PreserveSig = " + Bool(preserveSig) + (bestFit is bool fit ? ", BestFitMapping = " + Bool(fit) : "") +
            (reject is bool unmappable ? ", ThrowOnUnmappableChar = " + Bool(unmappable) : "") + ")] ";
    }
}

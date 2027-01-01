using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace Cpp2Cs;

sealed partial class NativeAssembly(ImageRow image, Metadata catalog, RuntimeTypes runtime)
{
    readonly MetadataBuilder builder = new();
    readonly Dictionary<int, EntityHandle> types = [], methods = [];
    readonly Dictionary<int, AssemblyReferenceHandle> references = [];
    readonly Dictionary<uint, EntityHandle> parents = [];
    readonly List<(EntityHandle Owner, int Container)> generics = [];
    readonly List<(EntityHandle Parent, object? Value)> constants = [];
    readonly List<(EntityHandle Association, MethodSemanticsAttributes Kind, MethodDefinitionHandle Method)> semantics = [];
    readonly Dictionary<BlobHandle, TypeSpecificationHandle> specifications = [];
    readonly Dictionary<(EntityHandle, StringHandle, BlobHandle), MemberReferenceHandle> memberReferences = [];
    readonly BlobBuilder il = new(), fieldData = new();
    StringHandle Text(string value) => builder.GetOrAddString(value);
    static IEnumerable<int> Indices(Rows rows) => Enumerable.Range(Math.Max(0, rows.Start), rows.Count);
    static InvalidDataException Invalid(string part) => new($"Cannot emit declaration metadata: {part}.");
    public static byte[] Emit(ImageRow image, Metadata catalog, RuntimeTypes runtime) =>
        Emit(image, catalog, runtime, out _);
    public static byte[] Emit(ImageRow image, Metadata catalog, RuntimeTypes runtime, out string[] unresolvedImports)
    {
        List<string> unresolved = [];
        byte[] bytes = new NativeAssembly(image, catalog, runtime).Build(allowUnresolvedImports: true, unresolvedImports: unresolved);
        unresolvedImports = [.. unresolved];
        return bytes;
    }
    public static byte[] EmitDeclarationView(ImageRow image, Metadata catalog, RuntimeTypes runtime, bool allowOmittedAttributes = false) =>
        new NativeAssembly(image, catalog, runtime).Build(allowUnresolvedImports: true, allowOmittedAttributes: allowOmittedAttributes);

    internal static byte[]? MatchingDummy(ImageRow image, Metadata catalog, RuntimeTypes runtime, PEReader supplied)
    {
        byte[] emitted;
        try { emitted = EmitDeclarationView(image, catalog, runtime); }
        catch (InvalidDataException) { return null; } // A supplied declaration can fill a gap in the native data.
        return supplied.GetEntireImage().GetContent().AsSpan().SequenceEqual(emitted) ? emitted : null;
    }

    internal static (MethodAttributes Flags, MethodImplAttributes Implementation) UnresolvedImport(MethodRow method) =>
        ((MethodAttributes)method.Flags & ~MethodAttributes.PinvokeImpl,
        (MethodImplAttributes)method.Implementation & ~(MethodImplAttributes.CodeTypeMask | MethodImplAttributes.ManagedMask |
            MethodImplAttributes.InternalCall | MethodImplAttributes.ForwardRef));

    AssemblyReferenceHandle Reference(int index)
    {
        if (references.TryGetValue(index, out var handle)) return handle;
        var a = catalog.Assemblies[index];
        var token = new BlobBuilder();
        if (a.PublicKeyToken != 0) token.WriteUInt64(a.PublicKeyToken);
        return references[index] = builder.AddAssemblyReference(Text(a.Name), a.Version, Text(a.Culture), builder.GetOrAddBlob(token), (AssemblyFlags)(a.Flags & ~1u), default);
    }

    EntityHandle Definition(int index)
    {
        if (types.TryGetValue(index, out var handle)) return handle;
        var t = catalog.Types[index];
        runtime.Name(index); // Check the full nesting chain before following it.
        var owner = runtime.Declaring(index);
        EntityHandle scope = owner < 0 ? Reference(catalog.Images[catalog.TypeImages[index]].Assembly) : Definition(owner);
        return types[index] = builder.AddTypeReference(scope, Text(t.Namespace), Text(t.Name));
    }

    MemberReferenceHandle MemberReference(EntityHandle parent, StringHandle name, BlobHandle signature)
    {
        var key = (parent, name, signature);
        if (memberReferences.TryGetValue(key, out var handle)) return handle;
        return memberReferences[key] = builder.AddMemberReference(parent, name, signature);
    }

    EntityHandle Constructor(int index, StorageType? declaringType = null)
    {
        var m = catalog.Methods[index];
        if (declaringType != null)
            return MemberReference(TypeSpecification(declaringType), Text(m.Name), MethodSignature(m));
        if (methods.TryGetValue(index, out var handle)) return handle;
        return methods[index] = MemberReference(Definition(m.Owner), Text(m.Name), MethodSignature(m));
    }

    internal static byte[] EmitRuntimeReference(ImageRow image, Metadata catalog, RuntimeTypes runtime) =>
        new NativeAssembly(image, catalog, runtime).Build(allowUnresolvedImports: true, runtimeReference: true);

    byte[] Build(bool compilerContracts = false, bool attributeGetters = false, bool allowUnresolvedImports = false,
        bool allowOmittedAttributes = false, List<string>? unresolvedImports = null, bool runtimeReference = false)
    {
        var a = catalog.Assemblies[image.Assembly];
        var mvid = builder.ReserveGuid();
        parents[1] = builder.AddModule(0, Text(image.Name), mvid.Handle, default, default);
        parents[a.Token] = builder.AddAssembly(Text(a.Name), a.Version, Text(a.Culture), builder.GetOrAddBlob(a.PublicKey), (AssemblyFlags)a.Flags, (AssemblyHashAlgorithm)a.HashAlgorithm);
        foreach (int n in Indices(a.References)) Reference(catalog.ReferencedAssemblies[n]);
        var indices = Indices(image.Types).ToArray();
        bool hasModule = indices.Length > 0 && catalog.Types[indices[0]].Name == "<Module>";
        if (!hasModule) builder.AddTypeDefinition(0, default, Text("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        // CoreCLR requires enclosing TypeDefs before their nested types.
        if (runtimeReference)
        {
            int Depth(int i)
            {
                int depth = 0;
                while ((i = runtime.Declaring(i)) >= 0)
                    if (++depth > 128) throw Invalid("nested types");
                return depth;
            }
            indices = indices.OrderBy(Depth).ToArray();
        }
        for (int n = 0; n < indices.Length; n++)
            types[indices[n]] = MetadataTokens.TypeDefinitionHandle(n + (hasModule ? 1 : 2));
        if (compilerContracts) PrepareContracts(indices);
        var fieldDefaults = catalog.FieldDefaults.ToDictionary(d => d.Member);
        var parameterDefaults = catalog.ParameterDefaults.ToDictionary(d => d.Member);
        Dictionary<string, ModuleReferenceHandle> importModules = new(StringComparer.Ordinal);
        il.WriteByte(10); // Tiny method header for ldnull; throw.
        il.WriteByte(0x14);
        il.WriteByte(0x7a);
        foreach (int i in indices)
        {
            var t = catalog.Types[i];
            var type = builder.AddTypeDefinition((TypeAttributes)t.Flags, Text(t.Namespace), Text(t.Name), t.Parent < 0 ? default : TypeHandle(t.Parent), MetadataTokens.FieldDefinitionHandle(Next(TableIndex.Field)), MetadataTokens.MethodDefinitionHandle(Next(TableIndex.MethodDef)));
            parents.Add(t.Token, type);
            if (t.Container >= 0) generics.Add((type, t.Container));
            if (runtime.Declaring(i) is int owner && owner >= 0) builder.AddNestedType(type, (TypeDefinitionHandle)Definition(owner));
            foreach (int n in Indices(t.Interfaces)) builder.AddInterfaceImplementation(type, TypeHandle(catalog.Interfaces[n]));
            int packShift = catalog.Version >= 39 ? 12 : 13;
            int classSizeDefaultBit = catalog.Version >= 39 ? 11 : 12;
            int packCode = (int)(t.Bits >> packShift & 15);
            if (packCode > 8) throw Invalid("packing size");
            int size = (t.Flags & 24) != 0 && (t.Bits & 1 << classSizeDefaultBit) == 0 ? runtime.DeclarationSize(i) ?? 0 : 0;
            if (size != 0 || packCode != 0) builder.AddTypeLayout(type, (ushort)(packCode == 0 ? 0 : 1 << (packCode - 1)), (uint)size);
            foreach (int n in Indices(t.Fields))
            {
                var f = catalog.Fields[n];
                var sig = new BlobBuilder();
                sig.WriteByte(6);
                WriteType(sig, runtime.DeclarationSignature(f.Type));
                var field = builder.AddFieldDefinition((FieldAttributes)runtime.Attributes(f.Type), Text(f.Name), builder.GetOrAddBlob(sig));
                parents.Add(f.Token, field);
                if ((t.Flags & 24) == 16 && !runtime.IsStaticField(f.Type))
                {
                    int offset = runtime.FieldOffset(i, n - t.Fields.Start);
                    if ((t.Bits & 1) == 0)
                    {
                        int inherited = 0;
                        if (t.Parent >= 0 && runtime.DeclarationSignature(t.Parent) is { Code: 0x12, Definition: int parent }) inherited = runtime.DeclarationSize(parent) ?? 0;
                        offset -= 16 + inherited;
                    }
                    if (offset < 0) throw Invalid("explicit field offset");
                    builder.AddFieldLayout(field, offset);
                }
                if (fieldDefaults.TryGetValue(n, out var value))
                {
                    if ((runtime.Attributes(f.Type) & (int)FieldAttributes.HasFieldRVA) != 0)
                    {
                        var storage = runtime.DeclarationSignature(f.Type);
                        int width = storage.Code switch
                        {
                            2 or 4 or 5 => 1, 3 or 6 or 7 => 2, 8 or 9 or 12 => 4,
                            10 or 11 or 13 or 0x18 or 0x19 => 8,
                            0x11 => runtime.DeclarationSize(storage.Definition) ?? throw Invalid("field data size"),
                            _ => throw Invalid("field data signature")
                        };
                        fieldData.Align(8);
                        builder.AddFieldRelativeVirtualAddress(field, fieldData.Count);
                        fieldData.WriteBytes(catalog.DefaultData(value.Data, width).ToArray());
                    }
                    else constants.Add((field, runtime.Default(value)));
                }
            }
            foreach (int n in Indices(t.Methods))
            {
                var m = catalog.Methods[n];
                var flags = (MethodAttributes)m.Flags;
                var implementation = (MethodImplAttributes)m.Implementation;
                var import = runtime.PInvoke(n);
                if ((flags & MethodAttributes.PinvokeImpl) != 0 && import?.SetLastError == null)
                {
                    if (!allowUnresolvedImports) throw Invalid($"unresolved P/Invoke import for {image.Name}!0x{m.Token:X8}");
                    unresolvedImports?.Add($"{image.Name}!0x{m.Token:X8}");
                    (flags, implementation) = UnresolvedImport(m);
                }
                bool noBody = (flags & (MethodAttributes.PinvokeImpl | MethodAttributes.Abstract)) != 0 || ((int)implementation & 0x1003) != 0;
                var method = builder.AddMethodDefinition(flags, implementation, Text(m.Name), MethodSignature(m), noBody ? -1 : 0, MetadataTokens.ParameterHandle(Next(TableIndex.Param)));
                if (import is { SetLastError: not null })
                {
                    if (!importModules.TryGetValue(import.Module, out var module))
                        importModules.Add(import.Module, module = builder.AddModuleReference(Text(import.Module)));
                    builder.AddMethodImport(method, import.Attributes, Text(import.EntryPoint), module);
                }
                methods[n] = method;
                parents.Add(m.Token, method);
                if (m.Container >= 0) generics.Add((method, m.Container));
                if ((m.ReturnToken & 0xffffff) != 0 || runtime.Attributes(m.Result) != 0)
                {
                    var returnParameter = builder.AddParameter((ParameterAttributes)runtime.Attributes(m.Result), default, 0);
                    if ((m.ReturnToken & 0xffffff) != 0) parents.Add(m.ReturnToken, returnParameter);
                }
                foreach (int j in Indices(m.Parameters))
                {
                    var p = catalog.Parameters[j];
                    var parameter = builder.AddParameter((ParameterAttributes)runtime.Attributes(p.Type), Text(p.Name), j - m.Parameters.Start + 1);
                    if ((p.Token & 0xffffff) != 0) parents.Add(p.Token, parameter);
                    if (parameterDefaults.TryGetValue(j, out var value)) constants.Add((parameter, runtime.Default(value)));
                }
            }
            AddAccessors(type, t, attributeGetters && IsAttribute(i));
            if (compilerContracts) AddContractMembers(t.Namespace + "." + t.Name, i);
        }
        if (compilerContracts) AddMissingContracts();
        foreach (int i in indices) AddOverrides(i);
        foreach (var (owner, container) in generics.OrderBy(g => CodedIndex.TypeOrMethodDef(g.Owner)))
            foreach (int n in Indices(catalog.Containers[container].Parameters))
            {
                var p = catalog.GenericParameters[n];
                var handle = builder.AddGenericParameter(owner, (GenericParameterAttributes)p.Flags, Text(p.Name), p.Position);
                foreach (int c in Indices(p.Constraints)) builder.AddGenericParameterConstraint(handle, TypeHandle(catalog.Constraints[c]));
            }
        foreach (var row in constants.OrderBy(row => CodedIndex.HasConstant(row.Parent))) builder.AddConstant(row.Parent, row.Value);
        foreach (var row in semantics.OrderBy(row => CodedIndex.HasSemantics(row.Association))) builder.AddMethodSemantics(row.Association, row.Kind, row.Method);
        if (!allowOmittedAttributes || catalog.Version >= 29)
            NativeAttributes.Emit(builder, image, catalog, runtime, Constructor, token => parents.TryGetValue(token, out var p) ? p : throw Invalid($"custom attribute parent 0x{token:X8}"));
        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll), new MetadataRootBuilder(builder), il, mappedFieldData: fieldData, deterministicIdProvider: blobs =>
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var blob in blobs) hash.AppendData(blob.GetBytes().AsSpan());
            return BlobContentId.FromHash(hash.GetHashAndReset());
        });
        var result = new BlobBuilder();
        var id = pe.Serialize(result);
        new BlobWriter(mvid.Content).WriteGuid(id.Guid);
        return result.ToArray();
    }

    int Next(TableIndex table) => builder.GetRowCount(table) + 1;
}

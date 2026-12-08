using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Cpp2Cs;

sealed partial class NativeAssembly
{
    const string Interop = "System.Runtime.InteropServices.", Compiler = "System.Runtime.CompilerServices.";
    sealed record Contract(string Name, string Base, string? Parameter, (string Name, string Type, object? Value)[] Fields);
    static readonly Contract[] Contracts = [
        new("System.Attribute", "System.Object", "", []),
        new("System.AttributeTargets", "System.Enum", null, Enum.GetValues<AttributeTargets>().Select(v => (v.ToString(), "self", (object?)(int)v)).ToArray()),
        new("System.AttributeUsageAttribute", "System.Attribute", "System.AttributeTargets", []),
        new(Compiler + "RefSafetyRulesAttribute", "System.Attribute", "int", []),
        new(Compiler + "DecimalConstantAttribute", "System.Attribute", "byte,byte,uint,uint,uint", []),
        new(Compiler + "RuntimeFeature", "System.Object", null, [("DefaultImplementationsOfInterfaces", "string", "DefaultImplementationsOfInterfaces")]),
        new(Interop + "LayoutKind", "System.Enum", null, [("Auto", "self", (object?)3), ("Explicit", "self", (object?)2), ("Sequential", "self", (object?)0)]),
        new(Interop + "CharSet", "System.Enum", null, [("Auto", "self", (object?)4), ("Ansi", "self", (object?)2), ("Unicode", "self", (object?)3)]),
        new(Compiler + "MethodImplOptions", "System.Enum", null, []),
        new(Interop + "StructLayoutAttribute", "System.Attribute", Interop + "LayoutKind", [("Pack", "int", null), ("Size", "int", null), ("CharSet", Interop + "CharSet", null)]),
        new(Interop + "FieldOffsetAttribute", "System.Attribute", "int", []),
        new(Interop + "InAttribute", "System.Attribute", "", []),
        new(Interop + "OptionalAttribute", "System.Attribute", "", []),
        new(Interop + "DefaultParameterValueAttribute", "System.Attribute", "object", []),
        new(Compiler + "MethodImplAttribute", "System.Attribute", Compiler + "MethodImplOptions", []),
        new(Compiler + "ExtensionAttribute", "System.Attribute", "", []),
        new("System.Configuration.Assemblies.AssemblyHashAlgorithm", "System.Enum", null, []),
        new("System.Reflection.AssemblyAlgorithmIdAttribute", "System.Attribute", "System.Configuration.Assemblies.AssemblyHashAlgorithm", []),
        new("System.Reflection.AssemblyVersionAttribute", "System.Attribute", "string", []),
        new("System.Reflection.AssemblyCultureAttribute", "System.Attribute", "string", []),
        new("System.Reflection.DefaultMemberAttribute", "System.Attribute", "string", []),
        new("System.SerializableAttribute", "System.Attribute", "", []),
        new("System.NonSerializedAttribute", "System.Attribute", "", [])
    ];
    readonly Dictionary<string, TypeDefinitionHandle> contractTypes = [];
    readonly HashSet<string> missingContracts = [];

    public static bool IsCoreLibrary(ImageRow image, Metadata catalog) => catalog.Assemblies[image.Assembly].Name is ("mscorlib" or "System.Private.CoreLib") &&
        Indices(image.Types).Any(i => catalog.Types[i] is { Namespace: "System", Name: "Object", Parent: < 0 });

    public static byte[] EmitCompilerReference(ImageRow image, Metadata catalog, RuntimeTypes runtime, bool allowOmittedAttributes = false) =>
        new NativeAssembly(image, catalog, runtime).Build(IsCoreLibrary(image, catalog), attributeGetters: true, allowUnresolvedImports: true, allowOmittedAttributes: allowOmittedAttributes);

    void PrepareContracts(int[] indices)
    {
        var wanted = Contracts.SelectMany(c => new[] { c.Name, c.Base }).ToHashSet(StringComparer.Ordinal);
        foreach (int i in indices)
        {
            var t = catalog.Types[i];
            string name = t.Namespace + "." + t.Name;
            if (wanted.Contains(name) && runtime.Declaring(i) < 0) contractTypes.Add(name, (TypeDefinitionHandle)types[i]);
        }
        if (!contractTypes.ContainsKey("System.Object") || !contractTypes.ContainsKey("System.Enum"))
        {
            contractTypes.Clear();
            return;
        }
        int next = Next(TableIndex.TypeDef) + indices.Length;
        foreach (var c in Contracts)
            if (!contractTypes.ContainsKey(c.Name) && contractTypes.ContainsKey(c.Base))
            {
                missingContracts.Add(c.Name);
                contractTypes.Add(c.Name, MetadataTokens.TypeDefinitionHandle(next++));
            }
    }

    void AddMissingContracts()
    {
        foreach (var c in Contracts.Where(c => missingContracts.Contains(c.Name)))
        {
            int split = c.Name.LastIndexOf('.');
            var flags = TypeAttributes.Public | (c.Name == "System.Attribute" ? TypeAttributes.Abstract : c.Parameter == null && c.Base == "System.Object" ? TypeAttributes.Abstract | TypeAttributes.Sealed : TypeAttributes.Sealed);
            builder.AddTypeDefinition(flags, Text(c.Name[..split]), Text(c.Name[(split + 1)..]), contractTypes[c.Base], MetadataTokens.FieldDefinitionHandle(Next(TableIndex.Field)), MetadataTokens.MethodDefinitionHandle(Next(TableIndex.MethodDef)));
            AddContractMembers(c.Name, -1);
        }
    }

    void AddUsageProperties(TypeDefinitionHandle owner, int index)
    {
        var properties = index < 0 ? [] : Indices(catalog.Types[index].Properties).Select(i => catalog.Properties[i]).ToArray();
        bool hasMap = properties.Length != 0;
        foreach (string name in new[] { "AllowMultiple", "Inherited" })
        {
            var existing = Array.Find(properties, p => p.Name == name);
            PropertyDefinitionHandle property;
            if (existing == null)
            {
                property = builder.AddProperty(0, Text(name), builder.GetOrAddBlob(new byte[] { 0x28, 0, 2 }));
                if (!hasMap) builder.AddPropertyMap(owner, property);
                hasMap = true;
                Accessor("get_", MethodSemanticsAttributes.Getter, [0x20, 0, 2]);
            }
            else property = (PropertyDefinitionHandle)parents[existing.Token];
            // AddAccessors already restores a missing getter for a public attribute setter.
            if (existing == null || existing.Set < 0) Accessor("set_", MethodSemanticsAttributes.Setter, [0x20, 1, 1, 2]);

            void Accessor(string prefix, MethodSemanticsAttributes kind, byte[] signature)
            {
                var method = builder.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, 0, Text(prefix + name), builder.GetOrAddBlob(signature), 0, MetadataTokens.ParameterHandle(Next(TableIndex.Param)));
                semantics.Add((property, kind, method));
            }
        }
    }

    void AddContractMembers(string name, int index)
    {
        if (!contractTypes.TryGetValue(name, out var owner) || index >= 0 && types[index] != owner) return;
        if (Array.Find(Contracts, c => c.Name == name) is not { } c) return;
        var fields = index < 0 ? [] : Indices(catalog.Types[index].Fields).Select(i => catalog.Fields[i].Name).ToHashSet(StringComparer.Ordinal);
        if (c.Base == "System.Enum") Field("value__", "int", null, FieldAttributes.SpecialName | FieldAttributes.RTSpecialName);
        foreach (var f in c.Fields) Field(f.Name, f.Type, f.Value, 0);
        if (name == "System.AttributeUsageAttribute") AddUsageProperties(owner, index);
        if (c.Parameter is not { } parameter) return;
        string[] paramTypes = parameter == "" ? [] : parameter.Split(',');
        var sig = new BlobBuilder();
        sig.WriteByte(0x20);
        sig.WriteByte((byte)paramTypes.Length);
        sig.WriteByte(1);
        foreach (string pt in paramTypes) if (!Write(sig, pt)) return;
        var signature = builder.GetOrAddBlob(sig);
        if (index >= 0 && Indices(catalog.Types[index].Methods).Any(i => catalog.Methods[i].Name == ".ctor" && MethodSignature(catalog.Methods[i]) == signature)) return;
        var access = name == "System.Attribute" ? MethodAttributes.Family : MethodAttributes.Public;
        builder.AddMethodDefinition(access | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName | MethodAttributes.HideBySig, 0, Text(".ctor"), signature, 0, MetadataTokens.ParameterHandle(Next(TableIndex.Param)));

        void Field(string field, string type, object? value, FieldAttributes flags)
        {
            if (fields.Contains(field)) return;
            var blob = new BlobBuilder();
            blob.WriteByte(6);
            if (!Write(blob, type)) return;
            if (value != null) flags |= FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault;
            var handle = builder.AddFieldDefinition(FieldAttributes.Public | flags, Text(field), builder.GetOrAddBlob(blob));
            if (value != null) constants.Add((handle, value));
        }
        bool Write(BlobBuilder blob, string type)
        {
            if (type == "int") blob.WriteByte(8);
            else if (type == "uint") blob.WriteByte(9);
            else if (type == "byte") blob.WriteByte(5);
            else if (type == "string") blob.WriteByte(14);
            else if (type == "object") blob.WriteByte(0x1c);
            else
            {
                if (!contractTypes.TryGetValue(type == "self" ? name : type, out var handle)) return false;
                blob.WriteByte(0x11);
                blob.WriteCompressedInteger(CodedIndex.TypeDefOrRef(handle));
            }
            return true;
        }
    }
}

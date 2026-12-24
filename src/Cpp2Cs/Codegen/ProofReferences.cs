using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class ProofReferences
{
    // Roslyn binds strong references by the public .NET Standard contract key.
    internal static readonly ImmutableArray<byte> PublicKey = [.. Convert.FromHexString(
        "00240000048000009400000006020000002400005253413100040000010001004B86C4CB78549B34" +
        "BAB61A3B1800E23BFEB5B3EC390074041536A7E3CBD97F5F04CF0F857155A8928EAA29EBFD11CFBB" +
        "AD3BA70EFEA7BDA3226C6A8D370A4CD303F714486B6EBC225985A638471E6EF571CC92A4613C00B8" +
        "FA65D61CCEE0CBE5F36330C9A01F4183559F1BEF24CC2917C6D913E3A541333A1D05D9BED22B38CB")];

    public static void ResolveNetStandard(List<MetadataReference> references)
    {
        PortableExecutableReference? standard = null;
        Version? version = null, facadeVersion = null;
        var libraries = new List<PortableExecutableReference>();
        bool hasCore = false;
        foreach (var reference in references.OfType<PortableExecutableReference>())
        {
            using var metadata = (AssemblyMetadata)reference.GetMetadata();
            var reader = metadata.GetModules()[0].GetMetadataReader();
            var definition = reader.GetAssemblyDefinition();
            string name = reader.GetString(definition.Name);
            if (name == "netstandard")
            {
                bool IsObject(StringHandle space, StringHandle type) =>
                    reader.StringComparer.Equals(space, "System") && reader.StringComparer.Equals(type, "Object");
                if (reader.ExportedTypes.Select(reader.GetExportedType).Any(t => t.IsForwarder && IsObject(t.Namespace, t.Name)) &&
                    !reader.TypeDefinitions.Select(reader.GetTypeDefinition).Any(t => IsObject(t.Namespace, t.Name)))
                    facadeVersion = definition.Version;
                standard = reference;
                if (definition.Version > version) version = definition.Version;
            }
            if (name is "mscorlib" or "System.Private.CoreLib")
            {
                hasCore = true;
                libraries.Insert(0, reference);
            }
            else if (name is "System" or "System.Core") libraries.Add(reference);
            foreach (var handle in reader.AssemblyReferences)
            {
                var dependency = reader.GetAssemblyReference(handle);
                if (reader.StringComparer.Equals(dependency.Name, "netstandard") && dependency.Version > version)
                    version = dependency.Version;
            }
        }
        if (!hasCore || version is not { Major: 2, Minor: 0 or 1 } || facadeVersion >= version) return;
        if (standard != null) references.Remove(standard);
        var builder = new MetadataBuilder();
        StringHandle Text(string value) => builder.GetOrAddString(value);
        builder.AddModule(0, Text("netstandard.dll"), default, default, default);
        builder.AddAssembly(Text("netstandard"), version, default, builder.GetOrAddBlob(PublicKey), AssemblyFlags.PublicKey, AssemblyHashAlgorithm.None);
        builder.AddTypeDefinition(0, default, Text("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        HashSet<(string, string)> exported = [];
        foreach (var library in libraries)
        {
            using var metadata = (AssemblyMetadata)library.GetMetadata();
            var reader = metadata.GetModules()[0].GetMetadataReader();
            var assembly = reader.GetAssemblyDefinition();
            var target = builder.AddAssemblyReference(Text(reader.GetString(assembly.Name)), assembly.Version, default,
                builder.GetOrAddBlob(reader.GetBlobBytes(assembly.PublicKey)), assembly.Flags, default);
            foreach (var handle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(handle);
                if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public) continue;
                string space = reader.GetString(type.Namespace), name = reader.GetString(type.Name);
                if (exported.Add((space, name))) builder.AddExportedType((TypeAttributes)0x00200000, Text(space), Text(name), target, 0);
            }
        }
        var bytes = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(builder), new BlobBuilder()).Serialize(bytes);
        references.Add(MetadataReference.CreateFromImage(bytes.ToArray()));
    }
}

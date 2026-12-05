using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs;

static class Managed
{
    public static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    public static SyntaxTree Declaration(Getter g)
    {
        bool Identifier(string value) =>
            SyntaxFacts.IsValidIdentifier(value)
            && SyntaxFacts.GetKeywordKind(value) == SyntaxKind.None;
        if (
            !Identifier(g.Type)
            || !Identifier(g.Name)
            || (g.Namespace.Length != 0 && !g.Namespace.Split('.').All(Identifier))
            || !g.Image.EndsWith(".dll", StringComparison.Ordinal)
            || !Identifier(g.Image[..^4])
        )
            throw new InvalidDataException("Unsupported declaration name.");
        var prefix = g.Namespace.Length == 0 ? "" : $"namespace {g.Namespace};\n\n";
        return CSharpSyntaxTree.ParseText(
            $"{prefix}public static class {g.Type}\n{{\n    public static double {g.Name}()\n    {{\n        throw new global::System.NotImplementedException();\n    }}\n}}\n"
        );
    }

    public static SyntaxTree Replace(SyntaxTree tree, double value)
    {
        if (!double.IsFinite(value))
            throw new InvalidDataException("Unsupported nonfinite constant.");
        var root = tree.GetRoot();
        var placeholder = root.DescendantNodes().OfType<ThrowStatementSyntax>().Single();
        return tree.WithRootAndOptions(
            root.ReplaceNode(
                placeholder,
                SyntaxFactory
                    .ParseStatement($"return {Number(value)}d;")
                    .WithTriviaFrom(placeholder)
            ),
            tree.Options
        );
    }

    public static CSharpCompilation Compile(
        Getter g,
        SyntaxTree tree,
        IEnumerable<string> references
    ) =>
        CSharpCompilation.Create(
            g.Image[..^4],
            [tree],
            references.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                deterministic: true
            )
        );

    public static MethodDefinitionHandle Method(PEReader pe, Getter g)
    {
        var reader = pe.GetMetadataReader();
        if (
            reader.GetString(reader.GetAssemblyDefinition().Name) != g.Image[..^4]
            || reader.TypeDefinitions.Count != 2
            || reader.MethodDefinitions.Count != 1
            || reader.FieldDefinitions.Count != 0
            || reader.PropertyDefinitions.Count != 0
            || reader.EventDefinitions.Count != 0
        )
            return default;
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            if (
                (
                    type.Attributes
                    & (
                        TypeAttributes.VisibilityMask
                        | TypeAttributes.ClassSemanticsMask
                        | TypeAttributes.Abstract
                        | TypeAttributes.Sealed
                    )
                ) != (TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed)
            )
                continue;
            if (
                reader.GetString(type.Name) != g.Type
                || reader.GetString(type.Namespace) != g.Namespace
            )
                continue;
            foreach (var handle in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(handle);
                if (
                    reader.GetString(method.Name) == g.Name
                    && method.ImplAttributes == MethodImplAttributes.IL
                    && method.Attributes
                        == (
                            MethodAttributes.HideBySig
                            | MethodAttributes.Public
                            | MethodAttributes.Static
                        )
                    && reader
                        .GetBlobBytes(method.Signature)
                        .AsSpan()
                        .SequenceEqual((ReadOnlySpan<byte>)[0, 0, 13])
                )
                    return handle;
            }
        }
        return default;
    }

    public static double? Constant(byte[] assembly, Getter g, out string obligation)
    {
        obligation = "Pair the original declaration with a managed method.";
        using var pe = new PEReader(new MemoryStream(assembly));
        var handle = Method(pe, g);
        var reader = pe.GetMetadataReader();
        foreach (var attribute in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var constructor = reader.GetCustomAttribute(attribute).Constructor;
            if (constructor.Kind != HandleKind.MemberReference)
                continue;
            var parent = reader.GetMemberReference((MemberReferenceHandle)constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference)
                continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)parent);
            if (
                reader.StringComparer.Equals(type.Namespace, "System.Runtime.CompilerServices")
                && reader.StringComparer.Equals(type.Name, "ReferenceAssemblyAttribute")
            )
            {
                obligation = "Supply an implementation assembly instead of a reference assembly.";
                return null;
            }
        }
        if (handle.IsNil)
            return null;
        obligation = "Prove a constant double return with no other effects.";
        var method = reader.GetMethodDefinition(handle);
        if (method.RelativeVirtualAddress == 0)
            return null;
        var body = pe.GetMethodBody(method.RelativeVirtualAddress);
        var il = body.GetILReader();
        if (il.Length == 6 && il.ReadByte() == (byte)ILOpCode.Newobj)
        {
            il.ReadInt32();
            if (il.ReadByte() == (byte)ILOpCode.Throw)
                obligation = "Replace the throwing body.";
            return null;
        }
        il.Reset();
        if (
            body.ExceptionRegions.Length != 0
            || il.Length != 10
            || il.ReadByte() != (byte)ILOpCode.Ldc_r8
        )
            return null;
        double value = il.ReadDouble();
        return il.ReadByte() == (byte)ILOpCode.Ret ? value : null;
    }
}

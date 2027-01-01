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
        string result = g.Result switch { "System.Double" => "double", "System.Int32" => "int", "System.Boolean" => "bool", "System.Single" => "float", _ => throw new InvalidDataException("Unsupported scalar type.") };
        return CSharpSyntaxTree.ParseText(
            $"{prefix}public static class {g.Type}\n{{\n    public static {result} {g.Name}()\n    {{\n        throw new global::System.NotImplementedException();\n    }}\n}}\n"
        );
    }

    public static SyntaxTree Replace(SyntaxTree tree, string result, double value)
    {
        if (!double.IsFinite(value))
            throw new InvalidDataException("Unsupported nonfinite constant.");
        var root = tree.GetRoot();
        var placeholder = root.DescendantNodes().OfType<ThrowStatementSyntax>().Single();
        return tree.WithRootAndOptions(
            root.ReplaceNode(
                placeholder,
                SyntaxFactory
                    .ParseStatement($"return {ScalarReturn.Expression(result, value)};")
                    .WithTriviaFrom(placeholder)
            ),
            tree.Options
        );
    }

    public static CSharpCompilation Compile(
        Getter g,
        SyntaxTree tree,
        IEnumerable<string> references,
        Dictionary<string, byte[]>? snapshot = null
    ) =>
        CSharpCompilation.Create(
            g.Image[..^4],
            [tree],
            references.Select(path => snapshot == null ? MetadataReference.CreateFromFile(path) : MetadataReference.CreateFromImage(snapshot[path])),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                deterministic: true
            )
        );

    public static MethodDefinitionHandle Method(PEReader pe, Getter g, bool allowPrivateHelpers = false)
    {
        var reader = pe.GetMetadataReader();
        if (
            reader.GetString(reader.GetAssemblyDefinition().Name) != g.Image[..^4]
            || reader.GetAssemblyDefinition() is not { Flags: 0, Culture.IsNil: true, PublicKey.IsNil: true } definition
            || definition.Version != new Version(0, 0, 0, 0)
            || reader.TypeDefinitions.Count != 2
            || reader.MethodDefinitions.Count != 1 && (!allowPrivateHelpers || reader.MethodDefinitions.Count(h => !PrivateHelper(reader.GetMethodDefinition(h))) != 1)
            || reader.FieldDefinitions.Count != 0
            || reader.PropertyDefinitions.Count != 0
            || reader.EventDefinitions.Count != 0
        )
            return default;
        static bool PrivateHelper(MethodDefinition method) =>
            method.Attributes == (MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig) &&
            method.ImplAttributes == MethodImplAttributes.IL && method.RelativeVirtualAddress != 0 && method.GetCustomAttributes().Count == 0;
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            if (type.GetCustomAttributes().Count != 0) return default;
            if (type.Attributes != (TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit))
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
                    && method.GetCustomAttributes().Count == 0
                    && method.GetParameters().Count == 0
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
                        .SequenceEqual((ReadOnlySpan<byte>)[0, 0, g.Result switch { "System.Double" => 13, "System.Single" => 12, "System.Int32" => 8, "System.Boolean" => 2, _ => 0 }])
                )
                    return handle;
            }
        }
        return default;
    }

    public static byte[]? EmitDeclaration(CSharpCompilation expected, StageTimings? timings)
    {
        using var stream = new MemoryStream();
        return StageTimings.Emit(expected, stream, timings).Success ? stream.ToArray() : null;
    }

    public static bool SameGlobals(byte[]? expected, byte[] candidate)
    {
        if (expected == null) return false;
        using var original = new PEReader(new MemoryStream(expected));
        using var actual = new PEReader(new MemoryStream(candidate));
        return DeclarationMetadata.Matches(original, actual, globalsOnly: true);
    }

    public static double? Constant(byte[] assembly, Getter g, out string obligation, out string? declarationObligation, out MethodDefinitionHandle handle)
    {
        declarationObligation = null;
        obligation = "Pair the original declaration with a managed method.";
        using var pe = new PEReader(new MemoryStream(assembly));
        handle = Method(pe, g, allowPrivateHelpers: true);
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
        {
            var names = new CallNames(reader);
            string owner = g.Namespace.Length == 0 ? g.Type : g.Namespace + "." + g.Type;
            string signature = $"{g.Image}!{owner}::{g.Name}()->{g.Result}";
            var matches = reader.MethodDefinitions.Where(h =>
            {
                var method = reader.GetMethodDefinition(h);
                return reader.StringComparer.Equals(method.Name, g.Name) && method.Attributes.HasFlag(MethodAttributes.Static) &&
                    method.GetGenericParameters().Count == 0 && names.Method(h) == signature;
            }).Take(2).ToArray();
            if (matches is not [var paired]) return null;
            handle = paired;
            declarationObligation = "Check the complete assembly declaration set before publication.";
        }
        obligation = "Prove a constant scalar return with no other effects.";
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
        return body.ExceptionRegions.Length == 0 ? ScalarParity.Read(il, g.Result) : null;
    }
}

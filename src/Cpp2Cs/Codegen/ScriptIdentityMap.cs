using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs;

record ScriptIdentity(string Assembly, string Namespace, string TypeName, string DeterministicGuid, int FileId11500000);
record ScriptIdentityMap(int SchemaVersion, ScriptIdentity[] Scripts)
{
    public static ScriptIdentityMap Create(IEnumerable<(string Image, CSharpCompilation Compilation)> compilations)
    {
        List<ScriptIdentity> scripts = [];
        HashSet<string> guids = new(StringComparer.Ordinal);
        foreach (var (assembly, compilation) in compilations)
        {
            HashSet<INamedTypeSymbol> seen = new(SymbolEqualityComparer.Default);
            foreach (var tree in compilation.SyntaxTrees)
            {
                var model = compilation.GetSemanticModel(tree);
                foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
                {
                    if (model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol type || !seen.Add(type))
                        continue;
                    Stack<string> names = new();
                    bool generated = false;
                    for (var owner = type; owner != null; owner = owner.ContainingType)
                    {
                        names.Push(owner.MetadataName);
                        generated |= owner.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CompilerGeneratedAttribute");
                    }
                    if (generated || !HasScriptBase(type))
                        continue;
                    string space = type.ContainingNamespace.IsGlobalNamespace ? "" : string.Join('.', NamespaceParts(type.ContainingNamespace));
                    string name = string.Join('+', names);
                    string guid = Reports.Hash(Encoding.UTF8.GetBytes(string.Join('\0', "cpp2cs.script.v1", assembly, space, name)))[..32];
                    if (!guids.Add(guid))
                        throw new InvalidDataException("Duplicate script identity.");
                    scripts.Add(new(assembly, space, name, guid, 11500000));
                }
            }
        }
        return new(1, scripts.OrderBy(s => s.Assembly, StringComparer.Ordinal).ThenBy(s => s.Namespace, StringComparer.Ordinal).ThenBy(s => s.TypeName, StringComparer.Ordinal).ToArray());
    }

    static IEnumerable<string> NamespaceParts(INamespaceSymbol space)
    {
        Stack<string> names = new();
        for (; !space.IsGlobalNamespace; space = space.ContainingNamespace)
            names.Push(space.Name);
        return names;
    }

    static bool HasScriptBase(INamedTypeSymbol type)
    {
        HashSet<INamedTypeSymbol> visited = new(SymbolEqualityComparer.Default);
        for (var parent = type.BaseType; parent != null && parent.TypeKind != TypeKind.Error && visited.Add(parent.OriginalDefinition); parent = parent.BaseType)
            if (parent.ContainingAssembly.Name is "UnityEngine" or "UnityEngine.CoreModule" && parent.ToDisplayString() is "UnityEngine.MonoBehaviour" or "UnityEngine.ScriptableObject")
                return true;
        return false;
    }
}

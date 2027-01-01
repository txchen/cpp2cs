using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

sealed partial class UnityAssetAudit
{
    sealed record PackageScript(string Name, Lazy<HashSet<string>?> Fields);
    readonly Dictionary<string, PackageScript> packageScripts;
    static readonly Regex PackageScriptReference = new(
        $@"(?m)^  m_Script: *\{{\s*fileID:\s*11500000,\s*guid:\s*({GuidPattern}),\s*type:\s*3\s*\}}");
    static readonly Regex SerializedKey = new(@"(?m)^  ([\p{L}_][\w]*):");

    Dictionary<string, PackageScript> IndexPackageScripts(string[] files)
    {
        var scripts = AssetsByGuid(files.Where(p => Ends(p, ".cs.meta")).ToArray());
        var sources = new Lazy<CSharpCompilation>(() =>
        {
            var options = new CSharpParseOptions(preprocessorSymbols: ["UNITY_EDITOR"]);
            var trees = files.Where(p => Ends(p, ".cs")).Order(StringComparer.Ordinal).Select(p =>
                CSharpSyntaxTree.ParseText(File.ReadAllText(p), options, p));
            return CSharpCompilation.Create("PackageScripts", trees, CoreRef == null ? [] : [CoreRef]);
        });
        Dictionary<string, PackageScript> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (var group in scripts)
        {
            if (assets.Contains(group.Key) || group.ToArray() is not [var path]) continue;
            string name = Path.GetFileNameWithoutExtension(path);
            result.Add(group.Key, new(name, new(() => PackageFields(sources.Value, path, name))));
        }
        return result;
    }

    static HashSet<string>? PackageFields(CSharpCompilation sources, string path, string name)
    {
        var tree = sources.SyntaxTrees.FirstOrDefault(t => t.FilePath == path);
        if (tree == null) return null;
        var classes = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Where(c => c.Identifier.ValueText == name && c.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax);
        if (classes.ToArray() is not [var declaration]) return null;
        var type = sources.GetSemanticModel(tree).GetDeclaredSymbol(declaration);
        HashSet<string> names = new(StringComparer.Ordinal);
        while (type != null)
        {
            if (type.Name == "MonoBehaviour") return names;
            if (type.TypeKind == TypeKind.Error || type.DeclaringSyntaxReferences.Length == 0) return null;
            if (type.DeclaringSyntaxReferences.Length != 1 ||
                type.ContainingNamespace.GetTypeMembers(type.Name, type.Arity).Length != 1) return null;
            if (type.DeclaringSyntaxReferences[0].GetSyntax() is not ClassDeclarationSyntax node ||
                node.ContainsDiagnostics || node.Modifiers.Any(SyntaxKind.PartialKeyword)) return null;
            // An inactive branch can replace the whole class.
            foreach (var trivia in node.SyntaxTree.GetRoot().DescendantTrivia().Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia)))
                foreach (Match word in Regex.Matches(trivia.ToString(), @"[\p{L}_]\w*")) names.Add(word.Value);
            foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
            {
                if (!ShimAudit.IsSerializedField(field, allowUnresolvedAttributes: true)) continue;
                names.Add(field.Name);
                foreach (var attribute in field.GetAttributes())
                {
                    if (attribute.AttributeClass?.Name is not ("FormerlySerializedAs" or "FormerlySerializedAsAttribute")) continue;
                    if (attribute.ApplicationSyntaxReference?.GetSyntax() is not AttributeSyntax { ArgumentList.Arguments: [var arg] } ||
                        sources.GetSemanticModel(arg.SyntaxTree).GetConstantValue(arg.Expression).Value is not string oldName) return null;
                    names.Add(oldName);
                }
            }
            type = type.BaseType;
        }
        return null;
    }

    void CheckPackageFields(string text, Action<string, string> add)
    {
        var headers = Document.Matches(text);
        for (int i = 0; i < headers.Count; i++)
        {
            var header = headers[i];
            if (header.Groups[1].Value != "114") continue;
            int end = i + 1 < headers.Count ? headers[i + 1].Index : text.Length;
            int start = header.Index + header.Length;
            var reference = PackageScriptReference.Match(text, start, end - start);
            if (!reference.Success) continue;
            string guid = reference.Groups[1].Value;
            if (urp != null && guid.Equals(urp.LightGuid, StringComparison.OrdinalIgnoreCase))
                CheckLight2D(header.Groups[2].Value, text[start..end], urp, add);
            if (!packageScripts.TryGetValue(guid, out var script) || script.Fields.Value is not { } fields) continue;
            foreach (Match key in SerializedKey.Matches(text[start..end]))
            {
                string field = key.Groups[1].Value;
                if (ShimAudit.IsUnityHeader(field) || field is "serializedVersion" or "references" || fields.Contains(field)) continue;
                add("PREFAB_UNCONSUMED_PACKAGE_FIELD",
                    $"HIGH: Object &{header.Groups[2].Value} sets {script.Name}.{field}, but the package declares no matching serialized field.");
            }
        }
    }
}

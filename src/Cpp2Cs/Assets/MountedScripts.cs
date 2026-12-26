using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

static class MountedScripts
{
    internal record Mount(string Path, string Owner, string? Method = null, string Mode = "", bool Static = false);
    static readonly Regex Script = new(@"(?m)(?:^[ \t]*(?:-[ \t]+)?|[{,][ \t]*)m_Script:\s*(\{[^{}]*\})");
    static readonly Regex FileId = new(@"\bfileID:\s*(-?\d+)\b");
    static readonly Regex Guid = new(@"\bguid:\s*([0-9a-fA-F]{32})\b");

    public static bool IsScriptAsset(string extension) => extension is ".unity" or ".prefab" or ".asset" or ".playable";

    public static IEnumerable<Mount> Read(string project, IEnumerable<string> owners, ISet<string> unresolved, ISet<string> ambiguous)
    {
        string assets = Path.Combine(project, "Assets");
        if (!Directory.Exists(assets) || new DirectoryInfo(assets).LinkTarget != null)
            throw new InvalidDataException("Supply a project with an Assets directory without links.");
        var files = AssetPaths.Entries(assets).Where(path => IsScriptAsset(Path.GetExtension(path).ToLowerInvariant()) ||
            path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".dll.meta", StringComparison.OrdinalIgnoreCase)).Where(File.Exists).Order(StringComparer.Ordinal).ToArray();
        var assemblies = files.Where(path => path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(path => Path.GetDirectoryName(path)!, UnityAssetAudit.AssemblyName);
        var metas = files.Where(path => path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            .ToLookup(ScriptIndex.ReadGuid, StringComparer.OrdinalIgnoreCase);
        static string TypeName(string owner) => owner[(owner.IndexOf('!') + 1)..];
        var byType = owners.ToLookup(TypeName);
        var byImage = owners.ToLookup(owner => owner[..owner.IndexOf('!')], StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string[]> sources = [];
        Dictionary<string, ILookup<int, string>> libraries = [];

        string[] ResolveSource(string path)
        {
            string? assembly = null;
            for (string? dir = Path.GetDirectoryName(path); dir != null; dir = Path.GetDirectoryName(dir))
                if (assemblies.TryGetValue(dir, out assembly)) break;
            List<string> matches = [];
            foreach (string name in SourceTypes(path).Distinct())
            {
                var candidates = byType[name].Where(owner => assembly == null ||
                    owner.StartsWith(assembly + ".dll!", StringComparison.Ordinal));
                if (candidates.Take(2).ToArray() is [var match]) matches.Add(match);
            }
            return [.. matches];
        }

        string[] Resolve(string reference)
        {
            if (!int.TryParse(FileId.Match(reference).Groups[1].Value, out int id) || id == 0) return [];
            string guid = Guid.Match(reference).Groups[1].Value;
            if (guid.All(c => c == '0') || metas[guid].Take(2).ToArray() is not [var meta]) return [];
            string path = meta[..^5];
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                if (!sources.TryGetValue(path, out var found)) sources[path] = found = ResolveSource(path);
                return found;
            }
            if (!libraries.TryGetValue(path, out var ids))
                libraries[path] = ids = byImage[Path.GetFileName(path)].ToLookup(owner =>
                {
                    string name = TypeName(owner);
                    int dot = name.LastIndexOf('.');
                    return ScriptFileId.For(dot < 0 ? "" : name[..dot], name[(dot + 1)..]);
                });
            return ids[id].ToArray() is [var match] ? [match] : [];
        }

        HashSet<string> mounted = [];
        foreach (string file in files.Where(path => IsScriptAsset(Path.GetExtension(path).ToLowerInvariant())))
        {
            using var input = File.OpenText(file);
            if (input.Peek() == 0) continue;
            string text = input.ReadToEnd();
            if (!text.Contains("m_Script:") && !text.Contains("m_MethodName:")) continue;
            text = UnityAssetAudit.WithoutComments(text);
            string relative = Path.GetRelativePath(project, file).Replace(Path.DirectorySeparatorChar, '/');
            foreach (Match script in Script.Matches(text))
            {
                string reference = script.Groups[1].Value;
                if (FileId.Match(reference).Groups[1].Value == "0") continue;
                var matches = Resolve(reference);
                if (matches.Length == 0) unresolved.Add($"{relative}: {reference}");
                foreach (string owner in matches)
                    if (mounted.Add(owner)) yield return new(relative, owner);
            }
            if (!text.Contains("m_MethodName:")) continue;
            foreach (var target in UnityAssetAudit.EventTargets(text))
            {
                string[] candidates = Resolve(target.Script);
                if (candidates.Length == 0 && target.Type.Split(',', 3, StringSplitOptions.TrimEntries) is [var type, var assembly, ..])
                    candidates = byType[type].Where(owner => owner.StartsWith(assembly + ".dll!", StringComparison.Ordinal)).ToArray();
                if (candidates is [var owner]) yield return new(relative, owner, target.Method, target.Mode, target.Static);
                else (candidates.Length > 1 ? ambiguous : unresolved).Add($"{relative}: {target.Type}::{target.Method}");
            }
        }
    }

    static IEnumerable<string> SourceTypes(string path)
    {
        if (!File.Exists(path)) yield break;
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        var types = root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .OfType<TypeDeclarationSyntax>().Where(t => t is ClassDeclarationSyntax or StructDeclarationSyntax).ToArray();
        string stem = Path.GetFileNameWithoutExtension(path);
        var named = types.Where(t => t.Identifier.ValueText == stem).ToArray();
        foreach (var type in named.Length == 0 ? types : named)
        {
            var space = type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse()
                .SelectMany(n => n.Name.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText));
            yield return string.Join('.', space.Append(type.Identifier.ValueText));
        }
    }
}

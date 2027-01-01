using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

sealed partial class UnityAssetAudit
{
    const string UniversalPackage = "com.unity.render-pipelines.universal";
    const string CommonPackage = BuiltInPackageGuids.CommonPackage;
    const string CommonDefine = "USING_2DCOMMON";
    readonly UrpPackage? urp;

    sealed record UrpPackage(string LightGuid, HashSet<string> RendererGuids, string? TessellationFailure,
        bool IgnoresOffset, AssignmentExpressionSyntax[] CookieWrites, bool HasSource, Lazy<ILookup<string, string>> PackageAssets);

    UrpPackage? ReadUrpPackage(string root, BuiltInPackageGuids.PackageFolder[] packages)
    {
        bool hasDependencies = BuiltInPackageGuids.TryReadDependencies(root, out var dependencies);
        BuiltInPackageGuids.TryReadDependencies(root, out var manifest, manifestOnly: true);
        string? Dependency(string name) => (dependencies.GetValueOrDefault(name) ?? manifest.GetValueOrDefault(name))?.Version;
        var universal = packages.FirstOrDefault(p => p.Name == UniversalPackage);
        if (universal == null && Dependency(UniversalPackage) == null) return null;
        string? directory = universal?.Directory;
        var files = universal?.Files ?? [];
        string? RuntimeFile(string name) => files.Where(p => Path.GetFileName(p) == name &&
            AssetPaths.Contains(Path.Combine(directory!, "Runtime"), p)).ToArray() is [var path] ? path : null;
        string ScriptGuid(string name, string standard)
        {
            string? path = RuntimeFile(name + ".cs");
            string guid = path != null && files.Contains(path + ".meta")
                ? MetaGuid.Match(File.ReadAllText(path + ".meta")).Groups[1].Value : standard;
            return assets.Contains(guid) ? "" : guid;
        }

        var installedCommon = packages.FirstOrDefault(p => p.Name == CommonPackage);
        string? common = installedCommon?.Version ?? Dependency(CommonPackage);
        bool mayHaveTransitiveCommon = !File.Exists(Path.Combine(root, "Packages", "packages-lock.json")) &&
            manifest.Keys.Concat(packages.Select(p => p.Name)).Any(name =>
                name is "com.unity.feature.2d" or "com.unity.2d.animation" or "com.unity.2d.spriteshape");
        bool hasCommon = common != null || installedCommon != null || mayHaveTransitiveCommon;
        string? version = universal?.Version ?? Dependency(UniversalPackage);
        string? utility = RuntimeFile("LightUtility.cs");
        string? shader = files.FirstOrDefault(p => Ends(p, Path.Combine("Shaders", "2D", "Light2D.shader")));
        string? failure = null;
        bool ignoresOffset = false;
        bool needsCommon = version?.StartsWith("17.", StringComparison.Ordinal) == true;
        if (utility != null)
        {
            string? assembly = files.Where(p => Ends(p, ".asmdef") && AssetPaths.Contains(Path.GetDirectoryName(p)!, utility))
                .OrderByDescending(p => Path.GetDirectoryName(p)!.Length).FirstOrDefault();
            bool enabled = hasCommon && (assembly == null || DefinesCommon(assembly, common));
            var options = new CSharpParseOptions(preprocessorSymbols: enabled ? [CommonDefine] : []);
            string source = File.ReadAllText(utility);
            needsCommon |= source.Contains(CommonDefine);
            var tree = CSharpSyntaxTree.ParseText(source, options).GetRoot();
            var mesh = tree.DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.Text == "GenerateShapeMesh");
            if (mesh != null && !mesh.ContainsDiagnostics && !mesh.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Any(call => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Tessellate" } ||
                    call.Expression is IdentifierNameSyntax { Identifier.Text: "Tessellate" }))
                failure = "LightUtility.GenerateShapeMesh has no active tessellator.";
            bool usesOffset = tree.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Any(n => n.Identifier.Text is "shapeLightFalloffOffset" or "m_ShapeLightFalloffOffset");
            ignoresOffset = !usesOffset && shader != null && !ShaderUsesOffset(shader, directory!, files);
        }
        if (hasDependencies && !hasCommon && needsCommon)
            failure = $"{CommonPackage} is absent from the package dependencies.";

        // The default GUIDs come from the URP runtime script metadata, not from scene names or fields.
        HashSet<string> renderers = new(StringComparer.OrdinalIgnoreCase)
        {
            ScriptGuid("Renderer2DData", "11145981673336645838492a2d98e247"),
            ScriptGuid("UniversalRendererData", "de640fe3d0db1804a85f9fc8f5cadab6"),
            ScriptGuid("ForwardRendererData", "f971995892640ec4f807ef396269e91e"),
            ScriptGuid("ScriptableRendererData", "56aa82b8bdef84972bf84cf772d3c550")
        };
        renderers.Remove("");
        return new(ScriptGuid("Light2D", "073797afb82c5a1438f328866b10b3f0"), renderers, failure, ignoresOffset,
            CookieWrites(RuntimeFile("Light2D.cs")), directory != null,
            new(() => AssetsByGuid(packages.SelectMany(p => p.Files))));
    }

    static bool MeetsMinimum(string version, string minimum)
    {
        string[] actual = version.Split('+', 2)[0].Split('-', 2);
        string[] required = minimum.Split('+', 2)[0].Split('-', 2);
        if (!Version.TryParse(actual[0], out var current) || !Version.TryParse(required[0], out var threshold)) return true;
        if (current != threshold) return current > threshold;
        if (actual.Length == 1 || required.Length == 1) return actual.Length == 1;

        string[] left = actual[1].Split('.'), right = required[1].Split('.');
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            if (left[i] == right[i]) continue;
            bool leftNumeric = left[i].All(char.IsAsciiDigit), rightNumeric = right[i].All(char.IsAsciiDigit);
            if (leftNumeric != rightNumeric) return !leftNumeric;
            if (leftNumeric && left[i].Length != right[i].Length) return left[i].Length > right[i].Length;
            return string.CompareOrdinal(left[i], right[i]) > 0;
        }
        return left.Length >= right.Length;
    }

    static bool DefinesCommon(string assembly, string? version)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(assembly));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("versionDefines", out var defines) ||
                defines.ValueKind != JsonValueKind.Array) return false;
            foreach (var entry in defines.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("name", out var name) || name.ToString() != CommonPackage ||
                    !entry.TryGetProperty("define", out var define) || define.ToString() != CommonDefine) continue;
                if (version == null || !entry.TryGetProperty("expression", out var expression) ||
                    MeetsMinimum(version, expression.ToString())) return true;
            }
        }
        catch (JsonException) { return true; }
        return false;
    }

    static bool ShaderUsesOffset(string path, string directory, string[] files)
    {
        const string prefix = "Packages/" + UniversalPackage + "/";
        var sources = files.ToHashSet(StringComparer.Ordinal);
        string? Resolve(string source, string include)
        {
            if (Path.IsPathRooted(include)) return null;
            string target = include.StartsWith(prefix, StringComparison.Ordinal)
                ? Path.GetFullPath(include[prefix.Length..], directory)
                : Path.GetFullPath(include, Path.GetDirectoryName(source)!);
            return sources.Contains(target) ? target : null;
        }
        string shader = File.ReadAllText(path);
        var programs = ShaderPrograms.Read(path, shader, Resolve);
        string code = programs.Length == 0 ? ShaderPrograms.MaskStrings(shader) : string.Join('\n', programs.Select(p => p.Code));
        code = Regex.Replace(code, @"(?m)^\s*#if\s+0\s*$[\s\S]*?^\s*#(?:else|endif)\b", "");
        return Regex.IsMatch(code, @"(?:[=+*/(,?:-]|\breturn)\s*(?:\w+\.)*(?:_L2D_FALLOFF_OFFSET|_?(?:[Ss]hapeLight)?[Ff]alloffOffset)\b");
    }
}

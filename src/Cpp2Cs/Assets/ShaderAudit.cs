using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

public static class ShaderAudit
{
    internal sealed record Shader(string Path, string? Name, string Guid, bool Dummy, HashSet<string> Properties, string Text, string PropertyBlock, string BodyText);
    sealed record ShaderUsage(Shader Shader, bool CompleteBody, HashSet<string> Identifiers)
    {
        public bool References(string property) => !CompleteBody ||
            Identifiers.Contains(property) ||
            Identifiers.Contains(property + "_ST") ||
            Identifiers.Contains(property + "_TexelSize") ||
            Identifiers.Contains(property + "_HDR") ||
            Identifiers.Contains("sampler" + property);
    }

    static readonly HashSet<string> BuiltInShaders = new(StringComparer.Ordinal)
    {
        "Standard", "Standard (Specular setup)", "Diffuse", "Specular", "Bumped Diffuse", "Bumped Specular", "VertexLit",
        "Hidden/InternalErrorShader", "Hidden/Internal-Colored", "Hidden/Internal-DepthNormalsTexture",
        "Legacy Shaders/Diffuse", "Legacy Shaders/Specular", "Legacy Shaders/Bumped Diffuse", "Legacy Shaders/Bumped Specular",
        "Legacy Shaders/VertexLit", "Legacy Shaders/Transparent/Diffuse", "Legacy Shaders/Transparent/VertexLit",
        "Legacy Shaders/Transparent/Cutout/Diffuse", "Legacy Shaders/Particles/Additive", "Legacy Shaders/Particles/Alpha Blended",
        "Sprites/Default", "Sprites/Diffuse", "UI/Default", "UI/DefaultETC1",
        "Unlit/Color", "Unlit/Texture", "Unlit/Transparent", "Unlit/Transparent Cutout",
        "Skybox/6 Sided", "Skybox/Cubemap", "Skybox/Panoramic", "Skybox/Procedural"
    };

    internal static readonly HashSet<string> BuiltInKeywords = new(StringComparer.Ordinal)
    {
        "FOG_LINEAR", "FOG_EXP", "FOG_EXP2", "INSTANCING_ON", "PROCEDURAL_INSTANCING_ON", "DOTS_INSTANCING_ON",
        "STEREO_INSTANCING_ON", "STEREO_MULTIVIEW_ON", "LIGHTMAP_ON", "DYNAMICLIGHTMAP_ON", "DIRLIGHTMAP_COMBINED",
        "SHADOWS_SHADOWMASK", "SHADOWS_SCREEN", "SHADOWS_DEPTH", "SHADOWS_CUBE", "SHADOWS_SOFT",
        "LIGHTMAP_SHADOW_MIXING", "VERTEXLIGHT_ON", "POINT", "SPOT", "DIRECTIONAL", "POINT_COOKIE", "DIRECTIONAL_COOKIE",
        "EDITOR_VISUALIZATION", "LOD_FADE_CROSSFADE", "ETC1_EXTERNAL_ALPHA", "PIXELSNAP_ON"
    };

    static readonly Regex Tokens = new("//[^\\n]*|/\\*[\\s\\S]*?(?:\\*/|$)|\"(?:\\\\.|[^\"\\\\])*(?:\"|$)|[a-zA-Z_][a-zA-Z_0-9]*|[^\\s]", RegexOptions.Compiled);
    static readonly Regex ShaderIdentifier = new(@"\b[A-Za-z_]\w*\b", RegexOptions.Compiled);
    static readonly Regex BracketProperty = new(@"\[\s*([A-Za-z_]\w*)\s*\]", RegexOptions.Compiled);
    static readonly Regex UsePassDirective = new(@"\bUsePass\s+""([^""]+)""", RegexOptions.Compiled);
    static readonly Regex PassHeader = new(@"\bPass\s*\{", RegexOptions.Compiled);
    static readonly Regex PassNameDirective = new(@"\bName\s+""([^""]+)""", RegexOptions.Compiled);

    sealed record PassUsage(bool Complete, HashSet<string> Identifiers);

    static Dictionary<string, PassUsage> ExtractNamedPasses(Shader shader, string maskedBody, ShaderPrograms.Program[] programs)
    {
        var result = new Dictionary<string, PassUsage>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in PassHeader.Matches(maskedBody))
        {
            int open = match.Index + match.Length - 1;
            int depth = 1, i = open + 1;
            for (; i < maskedBody.Length && depth > 0; i++)
            {
                if (maskedBody[i] == '{') depth++;
                else if (maskedBody[i] == '}') depth--;
            }
            if (depth != 0) continue;
            var nameMatch = PassNameDirective.Match(shader.BodyText, open, i - open);
            if (!nameMatch.Success) continue;
            string passName = nameMatch.Groups[1].Value;
            var passPrograms = programs.Where(p => p.Start >= open && p.Start < i).ToArray();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in passPrograms)
                foreach (Match id in ShaderIdentifier.Matches(p.Code))
                    ids.Add(id.Value);
            foreach (Match prop in BracketProperty.Matches(maskedBody[open..i]))
                ids.Add(prop.Groups[1].Value);
            bool complete = passPrograms.All(p => p.Complete);
            if (result.TryGetValue(passName, out var existing))
            {
                existing.Identifiers.UnionWith(ids);
                result[passName] = new(existing.Complete && complete, existing.Identifiers);
            }
            else result[passName] = new(complete, ids);
        }
        return result;
    }

    public static void Check(string[] files, Action<string, string, string> finding) =>
        Check(files, finding, CSharpCompilation.Create("ShaderSources", files.Where(path => Ends(path, ".cs"))
            .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path))), null);

    internal static void Check(string[] files, Action<string, string, string> finding, CSharpCompilation sources, string? root, string? original = null, HashSet<string>? uiShaders = null)
    {
        var paths = files.ToHashSet(StringComparer.Ordinal);
        string[] packages = root == null ? [] : InstalledPackageFiles(root).ToArray();
        paths.UnionWith(packages);
        var shaders = files.Where(path => Ends(path, ".shader")).AsParallel().Select(path => ReadShader(path, paths)).ToArray();
        uiShaders ??= UnityAssetAudit.UiBindings(files).Shaders;
        var bound = shaders.Where(s => uiShaders.Contains(s.Guid)).GroupBy(s => s.Guid, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).Select(g => g.Single().Path).ToHashSet(StringComparer.Ordinal);
        if (original != null) CheckTextures(original, shaders, paths, finding);
        var shaderNames = shaders.Select(s => s.Name)
            .Concat(packages.Where(path => Ends(path, ".shader")).Select(path => ReadShader(path, paths).Name))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        ILookup<string, string>? packageIncludes = root == null ? null : packages
            .Select(path => (Path: path, Parts: Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)))
            .Where(entry => entry.Parts is ["Library", "PackageCache", _, ..])
            .ToLookup(entry => "Packages/" + entry.Parts[2].Split('@', 2)[0] + "/" + string.Join('/', entry.Parts.Skip(3)),
                entry => entry.Path, StringComparer.Ordinal);
        string? Resolve(string source, string include)
        {
            if (Path.IsPathRooted(include)) return null;
            string relative = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, include));
            if (paths.Contains(relative)) return relative;
            if (root == null) return null;
            string fromRoot = Path.GetFullPath(Path.Combine(root, include));
            if (paths.Contains(fromRoot)) return fromRoot;
            return packageIncludes![include.Replace('\\', '/')].Take(2).ToArray() is [var installed] ? installed : null;
        }
        HashSet<string> runtimeKeywords = new(StringComparer.Ordinal);
        foreach (var source in sources.SyntaxTrees)
        {
            var model = sources.GetSemanticModel(source);
            HashSet<string> missing = new(StringComparer.Ordinal);
            foreach (var call in source.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.ArgumentList.Arguments is not [{ Expression: LiteralExpressionSyntax literal }] || !literal.IsKind(SyntaxKind.StringLiteralExpression)) continue;
                string value = literal.Token.ValueText;
                if (call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Find" } find &&
                    UnityReceiver(model, find.Expression, ["UnityEngine.Shader"], allowUnqualifiedShader: true) &&
                    !BuiltInShaders.Contains(value) && !shaderNames.Contains(value) && missing.Add(value))
                    finding(source.FilePath, "SHADER_FIND_MISSING", value);
                if (call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "EnableKeyword" or "DisableKeyword" } keyword &&
                    UnityReceiver(model, keyword.Expression, ["UnityEngine.Shader", "UnityEngine.Material", "UnityEngine.ComputeShader"]) &&
                    !BuiltInKeywords.Contains(value) &&
                    !value.StartsWith("UNITY_", StringComparison.Ordinal) && !value.StartsWith("SHADER_API_", StringComparison.Ordinal))
                    runtimeKeywords.Add(value);
            }
        }
        var rawUsages = new Dictionary<string, (Shader Shader, bool Complete, HashSet<string> Ids, (string ShaderName, string PassName)[] UsePasses, Dictionary<string, PassUsage> NamedPasses)>(StringComparer.Ordinal);
        foreach (var shader in shaders)
        {
            var programs = ShaderPrograms.Read(shader.Path, shader.Text, Resolve);
            CheckSemantics(shader, programs, runtimeKeywords, bound.Contains(shader.Path), finding);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var program in programs)
                foreach (Match id in ShaderIdentifier.Matches(program.Code))
                    ids.Add(id.Value);
            string maskedBody = ShaderPrograms.MaskStrings(shader.BodyText);
            foreach (Match prop in BracketProperty.Matches(maskedBody))
                ids.Add(prop.Groups[1].Value);
            bool hasBody = programs.Length != 0 || Regex.IsMatch(maskedBody, @"\bSubShader\b");
            bool complete = hasBody && programs.All(p => p.Complete);
            var usePasses = UsePassDirective.Matches(shader.BodyText)
                .Select(m => m.Groups[1].Value)
                .Select(v => v.LastIndexOf('/') is int slash && slash > 0 && slash + 1 < v.Length
                    ? (v[..slash], v[(slash + 1)..])
                    : ("", ""))
                .ToArray();
            var namedPasses = ExtractNamedPasses(shader, maskedBody, programs);
            rawUsages[shader.Path] = (shader, complete, ids, usePasses, namedPasses);
        }
        var byShaderName = shaders.Where(s => !string.IsNullOrEmpty(s.Name))
            .GroupBy(s => s.Name!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().Path, StringComparer.OrdinalIgnoreCase);
        var shaderUsages = new Dictionary<string, ShaderUsage>(StringComparer.Ordinal);
        foreach (var shader in shaders)
        {
            var raw = rawUsages[shader.Path];
            var ids = new HashSet<string>(raw.Ids, StringComparer.Ordinal);
            bool complete = raw.Complete;
            foreach (var (targetName, passName) in raw.UsePasses)
            {
                if (targetName.Length == 0 || passName.Length == 0 ||
                    !byShaderName.TryGetValue(targetName, out string? targetPath) ||
                    !rawUsages[targetPath].NamedPasses.TryGetValue(passName, out var passUsage))
                {
                    complete = false;
                    continue;
                }
                if (!passUsage.Complete) complete = false;
                ids.UnionWith(passUsage.Identifiers);
            }
            shaderUsages[shader.Path] = new(raw.Shader, complete, ids);
        }
        var assigned = shaders.Where(s => s.Guid.Length != 0).GroupBy(s => s.Guid, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => shaderUsages[g.Single().Path], StringComparer.OrdinalIgnoreCase);
        var counts = new ConcurrentDictionary<string, int>();
        Parallel.ForEach(files, path =>
        {
            bool material = Ends(path, ".mat");
            if (!material && !Ends(path, ".asset")) return;
            using var reader = File.OpenText(path);
            if (reader.Peek() is not ('%' or '-' or 'M')) return;
            var referenced = new HashSet<string>();
            foreach (var doc in Regex.Split(reader.ReadToEnd(), @"(?m)(?=^--- !u!)"))
            {
                if (!material)
                {
                    if (Regex.IsMatch(doc, @"(?m)^\s*m_Script:[ \t]*\{fileID:[ \t]*13312\b") || doc.Contains("m_ColliderType:") && doc.Contains("m_Transform:") && doc.Contains("m_Sprite:"))
                    {
                        var sprite = Regex.Match(doc, @"(?m)^[ \t]*m_Sprite:[ \t]*([^\r\n]*)");
                        if (!Regex.IsMatch(sprite.Groups[1].Value, @"(?:\{|,)\s*fileID:\s*[+-]?0*[1-9][0-9]*\s*[,}]")) finding(path, "TILE_EMPTY_SPRITE", "Tile has no sprite reference.");
                    }
                    continue;
                }
                var reference = Regex.Match(doc, @"(?m)^[ \t]*m_Shader:[ \t]*\{([^}\r\n]*)\}");
                var fields = reference.Groups[1].Value;
                var guid = Regex.Match(fields, @"\bguid:\s*([\da-fA-F]{32})\b").Groups[1].Value;
                var usage = Regex.IsMatch(fields, @"\bfileID:\s*-?[1-9]\d*\b") ? assigned.GetValueOrDefault(guid) : null;
                var shader = usage?.Shader;
                CheckCutoff(path, doc, shader, finding);
                if (shader == null || usage == null) continue;
                if (shader.Dummy) { referenced.Add(shader.Path); continue; }
                var missing = SavedProperties(doc).Where(p => !shader.Properties.Contains(p) && usage.References(p)).Distinct().Order(StringComparer.Ordinal).ToArray();
                if (missing.Length != 0) finding(path, "MATERIAL_SHADER_PROP_MISSING", $"Shader {shader.Name} does not declare {string.Join(", ", missing)}.");
            }
            foreach (var shader in referenced) counts.AddOrUpdate(shader, 1, (_, count) => count + 1);
        });
        foreach (var shader in shaders.Where(s => s.Dummy))
            finding(shader.Path, "DUMMY_SHADER_PRESENT", $"Dummy shader {shader.Name}. Referencing materials: {counts.GetValueOrDefault(shader.Path)}.");
    }

    static bool Ends(string path, string suffix) => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    static IEnumerable<string> InstalledPackageFiles(string root)
    {
        string packages = Path.Combine(root, "Packages");
        string cache = Path.Combine(root, "Library", "PackageCache");
        var files = AssetPaths.PackageFiles(root).ToArray();
        foreach (string path in files.Where(path => AssetPaths.Contains(packages, path))) yield return path;
        string lockPath = Path.Combine(packages, "packages-lock.json");
        string manifest = File.Exists(lockPath) ? lockPath : Path.Combine(packages, "manifest.json");
        static JsonDocument? ReadManifest(string path)
        {
            try { return File.Exists(path) ? JsonDocument.Parse(File.ReadAllBytes(path)) : null; }
            catch (JsonException) { return null; }
        }
        using var document = ReadManifest(manifest);
        if (document == null || document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("dependencies", out var dependencies) || dependencies.ValueKind != JsonValueKind.Object) yield break;
        var cached = files.Where(path => AssetPaths.Contains(cache, path))
            .GroupBy(path => Path.GetRelativePath(cache, path).Split(Path.DirectorySeparatorChar, 2)[0], StringComparer.Ordinal)
            .ToLookup(folder => folder.Key.Split('@', 2)[0], StringComparer.Ordinal);
        foreach (var entry in dependencies.EnumerateObject())
        {
            var value = entry.Value;
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("version", out var version)) value = version;
            if (value.ValueKind != JsonValueKind.String) continue;
            string expected = entry.Name + "@" + value.GetString();
            var folders = cached[entry.Name].ToArray();
            var folder = folders.FirstOrDefault(candidate => candidate.Key == expected);
            if (folder == null && folders is [var only] &&
                !Regex.IsMatch(only.Key, @"@\d+\.\d+\.\d+(?:[-+].*)?$")) folder = only;
            if (folder != null) foreach (string path in folder) yield return path;
        }
    }

    static bool UnityReceiver(SemanticModel model, ExpressionSyntax expression, string[] names, bool allowUnqualifiedShader = false)
    {
        var symbol = model.GetSymbolInfo(expression).Symbol;
        var type = symbol as INamedTypeSymbol ?? model.GetTypeInfo(expression).Type;
        if (type != null && type.TypeKind != TypeKind.Error)
            return !type.Locations.Any(location => location.IsInSource) && names.Contains(type.ToDisplayString(), StringComparer.Ordinal);
        string Name(SyntaxNode node) => string.Concat(node.DescendantTokens().Select(token => token.ValueText))
            .Replace("global::", "", StringComparison.Ordinal);
        string name = Name(expression);
        if (symbol?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is { } declaration)
            name = declaration switch
            {
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variable, Initializer.Value: ObjectCreationExpressionSyntax creation }
                    when variable.Type.IsVar => Name(creation.Type),
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variable } => Name(variable.Type),
                ParameterSyntax { Type: { } parameter } => Name(parameter),
                PropertyDeclarationSyntax property => Name(property.Type),
                _ => name
            };
        if (names.Contains(name, StringComparer.Ordinal)) return true;
        if (type?.ToDisplayString() is { } typeName && names.Contains(typeName, StringComparer.Ordinal)) return true;
        if (allowUnqualifiedShader && name == "Shader") return true;
        if (!names.Contains("UnityEngine." + name, StringComparer.Ordinal)) return false;
        return expression.Ancestors().SelectMany(node => node switch
        {
            CompilationUnitSyntax unit => unit.Usings,
            BaseNamespaceDeclarationSyntax space => space.Usings,
            _ => default
        }).Any(import => import.Alias == null && import.Name?.ToString() == "UnityEngine") ||
            expression.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any(space => space.Name.ToString() == "UnityEngine");
    }

    static void CheckTextures(string original, Shader[] shaders, HashSet<string> paths, Action<string, string, string> finding)
    {
        var byGuid = shaders.ToLookup(s => s.Guid, StringComparer.OrdinalIgnoreCase);
        var byName = shaders.ToLookup(s => s.Name, StringComparer.Ordinal);
        var byFile = shaders.ToLookup(s => Path.GetFileName(s.Path), StringComparer.OrdinalIgnoreCase);
        var files = AssetPaths.Entries(original).Where(path => Ends(path, ".shader") || Ends(path, ".shader.meta"))
            .Where(File.Exists).ToHashSet(StringComparer.Ordinal);
        foreach (var path in files.Select(p => Ends(p, ".meta") ? p[..^5] : p).Distinct())
        {
            string text = files.Contains(path) ? File.ReadAllText(path) : "";
            string meta = files.Contains(path + ".meta") ? File.ReadAllText(path + ".meta") : "";
            var required = ShaderYaml.Textures(text).Concat(ShaderYaml.Textures(meta)).Distinct().ToArray();
            if (required.Length == 0) continue;
            string guid = ShaderYaml.Guid(meta), name = ShaderYaml.Name(text);
            if (name.Length == 0) name = Regex.Match(text, @"\bShader\s+""([^""]+)""").Groups[1].Value;
            var matches = guid.Length != 0 && byGuid.Contains(guid) ? byGuid[guid] :
                name.Length != 0 && byName.Contains(name) ? byName[name] : byFile[Path.GetFileName(path)];
            if (matches.ToArray() is not [var shader]) continue;
            string targetMeta = paths.Contains(shader.Path + ".meta") ? File.ReadAllText(shader.Path + ".meta") : "";
            var present = ShaderYaml.Textures(shader.Text).Concat(ShaderYaml.Textures(targetMeta)).ToHashSet();
            foreach (var texture in required.Where(t => !present.Contains(t)))
                finding(shader.Path, "SHADER_NON_MODIFIABLE_TEXTURE_MISSING", texture.Name);
        }
    }

    internal static Shader ReadShader(string path, HashSet<string> paths)
    {
        string? name = null;
        var guid = paths.Contains(path + ".meta") ? ShaderYaml.Guid(File.ReadAllText(path + ".meta")) : "";
        var props = new HashSet<string>();
        bool dummy = false;
        string previous = "", candidate = "";
        int depth = 0, propertyDepth = -1;
        int propertyStart = 0, propertyEnd = 0;
        string text = File.ReadAllText(path);
        if (text.Contains("  m_ParsedForm:", StringComparison.Ordinal))
            return new(path, ShaderYaml.Name(text), guid, false, props, text, "", "");
        char[] clean = text.ToCharArray();
        foreach (Match token in Tokens.Matches(text))
        {
            var word = token.Value;
            if (word.StartsWith("//", StringComparison.Ordinal) || word.StartsWith("/*", StringComparison.Ordinal))
            {
                dummy |= Regex.IsMatch(word, @"\bDummyShader(?:TextExporter)?\b", RegexOptions.IgnoreCase);
                for (int i = token.Index; i < token.Index + token.Length; i++)
                    if (clean[i] is not ('\n' or '\r')) clean[i] = ' ';
                continue;
            }
            if (depth == 0 && previous == "Shader" && word.StartsWith('"')) name = word.Trim('"');
            if (word == "{")
            {
                depth++;
                if (depth == 2 && previous == "Properties")
                {
                    propertyDepth = depth;
                    propertyStart = token.Index + 1;
                }
            }
            else if (word == "}")
            {
                if (depth == propertyDepth)
                {
                    propertyDepth = -1;
                    propertyEnd = token.Index;
                }
                depth--;
            }
            else if (depth == propertyDepth && previous == "(" && word.StartsWith('"') && candidate.Length != 0) props.Add(candidate);
            candidate = word == "(" && previous.Length != 0 && (previous[0] == '_' || char.IsAsciiLetter(previous[0])) ? previous : "";
            previous = word;
        }
        string cleanText = new string(clean);
        string propertyBlock = propertyEnd >= propertyStart ? new string(clean, propertyStart, propertyEnd - propertyStart) : "";
        string bodyText;
        if (propertyEnd > propertyStart)
        {
            char[] body = (char[])clean.Clone();
            for (int i = propertyStart; i < propertyEnd; i++)
                if (body[i] is not ('\n' or '\r')) body[i] = ' ';
            bodyText = new string(body);
        }
        else bodyText = cleanText;
        return new(path, name, guid, dummy, props, cleanText, propertyBlock, bodyText);
    }

    static void CheckSemantics(Shader shader, ShaderPrograms.Program[] programs, HashSet<string> runtimeKeywords, bool boundToUi,
        Action<string, string, string> finding)
    {
        foreach (string detail in ShaderPrograms.PropertyMismatches(shader.PropertyBlock, programs))
            finding(shader.Path, "SHADER_PROPERTY_TYPE_MISMATCH", detail);

        bool ui = boundToUi || shader.Name?.StartsWith("UI/", StringComparison.Ordinal) == true || ShaderPrograms.HasGuiZTest(shader.Text) ||
            programs.Any(program => program.HasIdentifier("UNITY_UI_CLIP_RECT") || program.HasIdentifier("unity_GUIZTestMode"));
        var spritePrograms = programs.Where(program => program.SpritePass || program.HasIdentifier("unity_SpriteProps")).ToArray();
        if (spritePrograms.Length == 0 && Regex.IsMatch(shader.Text, ShaderPrograms.SpriteTag)) spritePrograms = programs;
        if (!ui && spritePrograms.Any(program => program.Complete && !ShaderPrograms.UsesRendererColor(program)))
            finding(shader.Path, "SHADER_SPRITE_MISSING_RENDERER_COLOR", "The sprite shader has no renderer color.");
        if (boundToUi && !IsTextMeshProShader(shader) && Regex.Match(ShaderPrograms.MaskStrings(shader.PropertyBlock), @"((?:\[[^\]]+\]\s*)*)\b_MainTex\s*\(") is { Success: true } mainTexture &&
            !Regex.IsMatch(mainTexture.Groups[1].Value, @"\[\s*PerRendererData\s*\]"))
            finding(shader.Path, "SHADER_UI_MISSING_PER_RENDERER_DATA", "_MainTex has no PerRendererData attribute.");

        HashSet<string> missing = new(StringComparer.Ordinal);
        foreach (var program in programs.Where(program => program.Complete))
        {
            var declared = DirectiveTokens(program.Pragmas, @"pragma[ \t]+(?:multi_compile|shader_feature)\w*[ \t]+")
                .ToHashSet(StringComparer.Ordinal);
            foreach (string keyword in DirectiveTokens(program.Code, @"(?:if|elif|ifdef|ifndef)\b"))
                if (runtimeKeywords.Contains(keyword) && !declared.Contains(keyword)) missing.Add(keyword);
        }
        foreach (string keyword in missing)
            finding(shader.Path, "SHADER_RUNTIME_KEYWORD_STRIPPED", $"The shader tests {keyword} without declaring a variant.");
        foreach (string fragment in programs.Where(program => program.Complete).SelectMany(ShaderPrograms.DoubleTint).Distinct())
            finding(shader.Path, "SHADER_DOUBLE_VERTEX_COLOR", $"{fragment} multiplies the same channels by vertex color twice.");
    }

    static bool IsTextMeshProShader(Shader shader) =>
        shader.Name?.StartsWith("TextMeshPro/", StringComparison.Ordinal) == true ||
        shader.Name?.StartsWith("Hidden/TextMeshPro/", StringComparison.Ordinal) == true;

    static IEnumerable<string> DirectiveTokens(string text, string directive) =>
        Regex.Matches(text, $@"(?m)^[ \t]*#[ \t]*{directive}([^\r\n]*)")
            .SelectMany(match => Regex.Matches(match.Groups[1].Value, @"\b[A-Za-z_]\w*\b").Select(token => token.Value));

    static void CheckCutoff(string path, string doc, Shader? shader, Action<string, string, string> finding)
    {
        doc = UnityAssetAudit.WithoutComments(doc);
        var cutoff = Regex.Match(doc, @"(?m)^[ \t]*(?:-[ \t]+)?_Cutoff:[ \t]*(\S+)");
        if (!double.TryParse(cutoff.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
            !double.IsFinite(value) || value < 0.99) return;

        bool alphaTest = Regex.IsMatch(doc, @"(?m)^[ \t]*m_ShaderKeywords:[^\r\n]*\b_ALPHATEST_ON\b") ||
            Regex.IsMatch(doc, @"(?m)^( *)m_ValidKeywords:[ \t]*(?:\[[^\r\n]*\b_ALPHATEST_ON\b|[ \t]*\r?\n(?:\1[ \t]*- [^\r\n]*\r?\n)*?\1[ \t]*- [ \t]*_ALPHATEST_ON\b)") ||
            Regex.IsMatch(doc, """(?m)^[ \t]*(?:m_CustomRenderQueue:[ \t]*2450|Queue:[ \t]*['"]?AlphaTest(?:[+-]\d+)?['"]?|RenderType:[ \t]*['"]?(?:TransparentCutout|AlphaTest)['"]?)[ \t]*\r?$""");
        if (!alphaTest && shader != null)
        {
            var queue = Regex.Match(doc, @"(?m)^[ \t]*m_CustomRenderQueue:[ \t]*(-?\d+)");
            alphaTest = ((!queue.Success || queue.Groups[1].Value == "-1") &&
                Regex.IsMatch(shader.Text, """"Queue"\s*=\s*"AlphaTest(?:[+-]\d+)?"""")) ||
                Regex.IsMatch(shader.Text, """"RenderType"\s*=\s*"(?:TransparentCutout|AlphaTest)"""");
        }
        if (alphaTest)
            finding(path, "MATERIAL_ALPHATEST_CUTOFF_ONE", $"AlphaTest uses a cutoff of {cutoff.Groups[1].Value}.");
    }

    static IEnumerable<string> SavedProperties(string doc)
    {
        int savedIndent = -1, sectionIndent = -1, firstIndent = -1;
        foreach (var line in doc.Split('\n'))
        {
            var field = line.TrimStart(' ');
            int indent = line.Length - field.Length;
            field = field.TrimEnd();
            if (field.Length == 0 || field.StartsWith('#')) continue;
            if (firstIndent >= 0)
            {
                if (indent > firstIndent && field.StartsWith("name: ", StringComparison.Ordinal)) yield return field[6..].Trim();
                firstIndent = -1;
            }
            if (field == "m_SavedProperties:") { savedIndent = indent; sectionIndent = -1; continue; }
            if (indent <= savedIndent) savedIndent = -1;
            if (savedIndent < 0) continue;
            if (field is "m_Floats:" or "m_Ints:" or "m_Colors:" or "m_TexEnvs:") { sectionIndent = indent; continue; }
            if (sectionIndent >= 0 && indent >= sectionIndent && field.StartsWith("- ", StringComparison.Ordinal))
            {
                int colon = field.IndexOf(':');
                if (field == "- first:") firstIndent = indent;
                else if (colon > 2) yield return field[2..colon].Trim();
            }
            else if (indent <= sectionIndent) sectionIndent = -1;
        }
    }
}

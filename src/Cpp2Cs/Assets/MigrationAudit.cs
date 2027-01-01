using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

sealed partial class UnityAssetAudit
{
    void CheckExecutionOrders(PlayerData player, IEnumerable<(INamedTypeSymbol Type, string Assembly, string Path)> types,
        Action<string, string, string> finding)
    {
        const string code = "MONOSCRIPT_EXECUTION_ORDER_DRIFT";
        var sources = new Dictionary<(string Assembly, string Class, string Namespace), (string Meta, string Report)>();
        void Register((string, string, string) key, string meta, string report)
        {
            if (!sources.TryAdd(key, (meta, report)) && sources[key].Meta != meta) sources[key] = ("", "");
        }
        foreach (var (type, assembly, path) in types)
        {
            if (type.ContainingType != null || Path.GetFileNameWithoutExtension(path) != type.Name) continue;
            string ns = type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString();
            Register((assembly, type.Name, ns), path + ".meta", path + ".meta");
        }
        var names = player.Orders.Keys.Select(k => k.Class).ToHashSet(StringComparer.Ordinal);
        foreach (var package in Packages)
        {
            var definitions = package.Files.Where(p => Ends(p, ".asmdef"))
                .Select(p => (Directory: Path.GetDirectoryName(p)!, Name: AssemblyName(p)))
                .OrderByDescending(d => d.Directory.Length).ToArray();
            foreach (string path in package.Files.Where(p => Ends(p, ".cs")))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                if (!names.Contains(name)) continue;
                string? assembly = definitions.FirstOrDefault(d => AssetPaths.Contains(d.Directory, path)).Name;
                if (assembly == null) continue;
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path));
                foreach (var type in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
                    .Where(t => t.Identifier.ValueText == name && t.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax))
                {
                    string ns = string.Join(".", type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name));
                    string report = Path.Combine(projectRoot, "Packages", package.Name, Path.GetRelativePath(package.Directory, path));
                    Register((assembly, name, ns), path + ".meta", report + ".meta");
                }
            }
        }
        foreach (var (key, expected) in player.Orders)
        {
            if (expected == null) continue;
            string identity = $"{key.Assembly}:{(key.Namespace.Length == 0 ? "" : key.Namespace + ".")}{key.Class}";
            if (!sources.TryGetValue(key, out var source) || source.Meta.Length != 0 && !File.Exists(source.Meta))
            {
                if (expected != 0)
                    finding(source.Report ?? Path.Combine(projectRoot, "Assets"), code,
                        $"HIGH: {identity} has no matching .cs.meta (absent). Retail executionOrder is {expected}.");
                continue;
            }
            if (source.Meta.Length == 0) continue;
            string metadata = File.ReadAllText(source.Meta);
            string value = TopField(metadata, "executionOrder");
            if (value.Length == 0 && metadata.Contains("MonoImporter:")) value = "0";
            if (int.TryParse(value, CultureInfo.InvariantCulture, out int actual) && actual != expected)
                finding(source.Report, code, $"HIGH: {identity} executionOrder mismatch: retail {expected}, restored {actual}.");
        }
    }

    bool ScriptIs(string body, string type, string standardGuid)
    {
        string script = Mapping(body, "m_Script");
        if (ReferenceId(script) != "11500000") return false;
        string guid = ReferenceGuid(script);
        if (EmptyGuid(guid)) return false;
        if (assets.Contains(guid))
            return AssetPath(guid) is { } path && scriptTypes.GetValueOrDefault(path)?.Name == type;
        return packageScripts.TryGetValue(guid, out var source) ? source.Name == type :
            guid.Equals(standardGuid, StringComparison.OrdinalIgnoreCase);
    }

    void CheckFaces(string text, PlayerData player, Action<string, string> add)
    {
        foreach (var (id, obj) in Objects(text))
        {
            if (obj.Kind != "114" || !ScriptIs(obj.Body, "TMP_FontAsset", "71c1514a6bd24e1e882cebbe1904ce04")) continue;
            string name = TopField(obj.Body, "m_Name");
            if (player.Faces.GetValueOrDefault(name) is not { } expected) continue;
            var blocks = Sections(obj.Body, "m_FaceInfo").Where(s => obj.Body.AsSpan(s.Start).StartsWith("  m_FaceInfo:")).ToArray();
            if (blocks.Length == 0 && !obj.Body.Contains("m_FaceInfo:"))
                add("TMP_FONT_FACEINFO_DRIFT", $"HIGH: {name} &{id} has no m_FaceInfo. Retail has runtime metrics.");
            string metrics;
            if (blocks is [var face]) metrics = face.Body;
            else if (TopField(obj.Body, "m_FaceInfo") is ['{', .., '}'] flow)
                metrics = flow[1..^1].Replace(',', '\n');
            else continue;
            List<string> changes = [];
            bool high = false;
            for (int i = 0; i < expected.Length; i++)
            {
                string key = PlayerData.Metrics[i];
                string value = Scalar(Field(metrics, key));
                if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float actual)) continue;
                if (float.IsFinite(actual) && Math.Abs(expected[i] - actual) <= Math.Max(0.0001f, Math.Abs(expected[i]) * 0.00001f)) continue;
                changes.Add(FormattableString.Invariant($"{key}: {expected[i]} -> {actual}"));
                high |= i < 4 || key == "m_DescentLine";
            }
            if (changes.Count > 0)
                add("TMP_FONT_FACEINFO_DRIFT", $"{(high ? "HIGH" : "MEDIUM")}: {name} &{id} m_FaceInfo (retail -> restored): {string.Join(", ", changes)}.");
        }
    }

    internal static string Mapping(string body, string key)
    {
        var match = Regex.Match(body, $@"(?m)^[ \t]*(?:- )?{key}:[ \t]*(?:\r?\n[ \t]+)?(\{{[^{{}}]*\}})");
        if (match.Success) return FoldFlow(match.Groups[1].Value);
        var block = Blocks(body, key).FirstOrDefault();
        return block == null ? "" : FoldFlow(block);
    }

    (string Path, string Body)? BoundAsset(string reference, string owner, out bool binary)
    {
        binary = false;
        string guid = ReferenceGuid(reference), id = ReferenceId(reference);
        string? path = EmptyGuid(guid) ? owner : urp != null ? UrpAsset(guid) : AssetPath(guid);
        if (path == null || !Ends(path, ".asset") || id is "" or "0") return null;
        using var reader = File.OpenText(path);
        binary = reader.Peek() is not ('%' or '-' or -1);
        if (binary) return null;
        var obj = Objects(reader.ReadToEnd()).GetValueOrDefault(id);
        return obj?.Kind == "114" ? (path, obj.Body) : null;
    }

    void CheckPipelines(string text, PlayerData player, Action<string, string> add)
    {
        if (player.Qualities is not [var quality]) return;
        string platform = quality.Platform;
        var levels = ListItems(Blocks(text, "m_QualitySettings").FirstOrDefault() ?? "")
            .Select((body, index) => (Body: body, Index: index, Name: Scalar(Field(body, "name"))))
            .Where(level => !BlockAndField(level.Body, "excludedTargetPlatforms").Any(value =>
                Regex.IsMatch(WithoutComments(value), $@"\b{platform}\b"))).ToArray();
        var defaults = Blocks(text, "m_PerPlatformDefaultQuality").FirstOrDefault() ?? "";
        bool hasDefault = int.TryParse(Scalar(Field(defaults, platform)), CultureInfo.InvariantCulture, out int selected);
        for (int i = 0; i < quality.Tiers.Length; i++)
        {
            var tier = quality.Tiers[i];
            if (!player.Pipelines.TryGetValue(tier.Pipeline, out var retail)) continue;
            var matches = levels.Where(l => l.Name == tier.Name).ToArray();
            if (matches.Length == 0 && levels.Length == quality.Tiers.Length &&
                !quality.Tiers.Any(t => t.Name == levels[i].Name)) matches = [levels[i]];
            if (matches.Length == 0 && levels.Length < quality.Tiers.Length)
                add("QUALITY_PIPELINE_ASSET_DRIFT", $"HIGH: {platform} tier {tier.Name} is missing. Retail binds {retail.Name}.");
            if (matches is not [var level]) continue;
            string site = $"{platform} tier {tier.Name} -> {level.Name} (retail {retail.Name})";
            List<string> changes = [];
            if (hasDefault && i == quality.Current && level.Index != selected)
                changes.Add($"default index {level.Index} -> {selected}");
            string reference = Mapping(level.Body, "customRenderPipeline");
            string owner = qualityPath;
            if (ReferenceId(reference) == "0")
            {
                owner = Path.Combine(projectRoot, "ProjectSettings", "GraphicsSettings.asset");
                if (File.Exists(owner)) reference = Mapping(File.ReadAllText(owner), "m_CustomRenderPipeline");
            }
            if (BoundAsset(reference, owner, out bool binaryPipeline) is not { } pipeline ||
                !ScriptIs(pipeline.Body, "UniversalRenderPipelineAsset", "bf2edee5c58d82540a51f03df9d42094"))
            {
                if (!binaryPipeline) changes.Add("missing or unresolved URP asset");
            }
            else
            {
                site += $" binds {TopField(pipeline.Body, "m_Name")}";
                string hdr = TopField(pipeline.Body, "m_SupportsHDR");
                if (hdr != (retail.Hdr ? "1" : "0") && hdr != (retail.Hdr ? "true" : "false"))
                    changes.Add($"m_SupportsHDR {(retail.Hdr ? 1 : 0)} -> {(hdr.Length == 0 ? "missing" : hdr)}");
                var slots = ReferenceEntries(pipeline.Body, "m_RendererDataList").ToArray();
                if (slots.Length == 0 && Mapping(pipeline.Body, "m_RendererData") is { Length: > 0 } single) slots = [single];
                string defaultIndex = TopField(pipeline.Body, "m_DefaultRendererIndex");
                if (defaultIndex.Length == 0) defaultIndex = "0";
                if (!int.TryParse(defaultIndex, CultureInfo.InvariantCulture, out int index) || index != retail.DefaultRenderer)
                    changes.Add($"default renderer {retail.DefaultRenderer} -> {defaultIndex}");
                for (int j = 0; j < retail.Renderers.Length; j++)
                {
                    if (retail.Renderers[j].Id == 0) continue;
                    string slot = j < slots.Length ? slots[j] : "";
                    if (BoundAsset(slot, pipeline.Path, out bool binaryRenderer) is not { } bound)
                    {
                        if (!binaryRenderer) changes.Add($"renderer[{j}] missing");
                    }
                    else if (player.Renderers.TryGetValue(retail.Renderers[j], out var expected))
                    {
                        string actual = TopField(bound.Body, "m_Name");
                        if (actual != expected.Name || !RendererMatches(bound.Body, expected.Class))
                            changes.Add($"renderer[{j}] {expected.Name} ({expected.Class}) -> {actual}");
                    }
                }
            }
            if (changes.Count > 0)
                add("QUALITY_PIPELINE_ASSET_DRIFT", $"HIGH: {site}: {string.Join(", ", changes)}.");
        }
    }

    bool RendererMatches(string body, string type) =>
        type == "Renderer2DData" ? ScriptIs(body, type, "11145981673336645838492a2d98e247") :
        ScriptIs(body, "ForwardRendererData", "f971995892640ec4f807ef396269e91e") ||
        ScriptIs(body, "UniversalRendererData", "de640fe3d0db1804a85f9fc8f5cadab6");
}

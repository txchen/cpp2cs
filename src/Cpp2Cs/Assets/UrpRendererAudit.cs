using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed partial class UnityAssetAudit
{
    static readonly Regex FeatureResource = new(@"(?m)^[ \t]*(?:- )?(?:(\w+):[ \t]*)?(\{\s*fileID:[^{}]*\})");

    void CheckRendererFeatures(string text, Action<string, string> add)
    {
        var objects = Objects(text);
        foreach (var (id, renderer) in objects)
        {
            if (renderer.Kind != "114" || !renderer.Body.Contains("m_RendererFeatures:")) continue;
            string script = TopField(renderer.Body, "m_Script");
            if (ReferenceId(script) != "11500000" || !IsRendererData(ReferenceGuid(script))) continue;
            int index = 0;
            foreach (string entry in FeatureEntries(renderer.Body))
            {
                string site = $"Renderer &{id} m_RendererFeatures[{index++}]";
                string guid = ReferenceGuid(entry), fileId = ReferenceId(entry);
                if (fileId is "" or "0")
                {
                    add(FeatureUnbound, $"HIGH: {site} cannot resolve feature fileID {fileId}.");
                    continue;
                }
                var features = objects;
                if (!EmptyGuid(guid))
                {
                    string? path = UrpAsset(guid);
                    if (path == null && !urp!.HasSource) continue;
                    if (path == null || !Ends(path, ".asset"))
                    {
                        add(FeatureUnbound, $"HIGH: {site} cannot resolve feature GUID {guid}.");
                        continue;
                    }
                    using var reader = File.OpenText(path);
                    if (reader.Peek() is not ('%' or '-' or -1)) continue;
                    features = Objects(reader.ReadToEnd());
                }
                if (!features.TryGetValue(fileId, out var feature) || feature.Kind != "114")
                {
                    add(FeatureUnbound, $"HIGH: {site} cannot resolve feature fileID {fileId}.");
                    continue;
                }
                string binding = TopField(feature.Body, "m_Script");
                if (!ValidFeatureScript(ReferenceGuid(binding), ReferenceId(binding)))
                    add(FeatureUnbound, $"HIGH: {site} feature &{fileId} has a missing or invalid script: {binding}.");
                if (!urp!.HasSource || TopField(feature.Body, "m_Active") is "0" or "false") continue;
                foreach (Match match in FeatureResource.Matches(WithoutComments(feature.Body)))
                {
                    string key = match.Groups[1].Value, value = FoldFlow(match.Groups[2].Value);
                    string resource = ReferenceGuid(value), resourceId = ReferenceId(value);
                    if (EmptyGuid(resource) || resourceId is "" or "0" ||
                        resource.Equals("0000000000000000f000000000000000", StringComparison.OrdinalIgnoreCase) ||
                        resource.Equals("0000000000000000e000000000000000", StringComparison.OrdinalIgnoreCase)) continue;
                    if (resourceId is not ("2100000" or "4800000" or "7200000") &&
                        !Ends(key, "shader") && !Ends(key, "material")) continue;
                    if (key.Length == 0) key = "resource";
                    if (UrpAsset(resource) == null)
                        add(FeatureUnbound, $"MEDIUM: {site} active feature &{fileId} cannot resolve {key} GUID {resource}.");
                }
            }
        }
    }

    bool ValidFeatureScript(string guid, string scriptId)
    {
        if (EmptyGuid(guid) || scriptId is "" or "0") return false;
        string? source = UrpAsset(guid);
        if (source == null) return !urp!.HasSource;
        if (Ends(source, ".dll")) return true;
        if (!Ends(source, ".cs") || scriptId != "11500000") return false;
        if (!scriptTypes.TryGetValue(source, out var type)) return true;
        for (var parent = type.BaseType; parent != null; parent = parent.BaseType)
        {
            if (parent.Name == "ScriptableRendererFeature") return true;
            if (parent.Name is "MonoBehaviour" or "ScriptableObject" || RendererBase(parent.Name)) return false;
        }
        return true;
    }

    static bool RendererBase(string name) => name is "ScriptableRendererData" or "Renderer2DData" or "UniversalRendererData";

    bool IsRendererData(string guid)
    {
        if (urp!.RendererGuids.Contains(guid)) return true;
        if (AssetPath(guid) is not { } path || !scriptTypes.TryGetValue(path, out var type)) return false;
        for (var parent = type.BaseType; parent != null; parent = parent.BaseType)
            if (RendererBase(parent.Name)) return true;
        return false;
    }

    string? UrpAsset(string guid) => assets[guid].Concat(urp!.PackageAssets.Value[guid]).Take(2).ToArray() is [var path] ? path : null;

    static IEnumerable<string> FeatureEntries(string body)
    {
        string inline = TopField(body, "m_RendererFeatures");
        if (inline.StartsWith('['))
        {
            foreach (Match match in Regex.Matches(inline, @"\{[^{}]*\}")) yield return match.Value;
            yield break;
        }
        foreach (var section in Sections(body, "m_RendererFeatures"))
            if (body.AsSpan(section.Start).StartsWith("  m_RendererFeatures:"))
                foreach (string item in ListItems(section.Body)) yield return FoldFlow(item);
    }
}

using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed partial class UnityAssetAudit
{
    const string MaterialDrift = "MATERIAL_SHADER_KEYWORD_DRIFT";

    static readonly HashSet<string> StandardKeywords = new(ShaderAudit.BuiltInKeywords, StringComparer.Ordinal)
    {
        "_ALPHATEST_ON", "_ALPHABLEND_ON", "_ALPHAPREMULTIPLY_ON", "_ALPHAMODULATE_ON",
        "_NORMALMAP", "_EMISSION", "_METALLICGLOSSMAP", "_SPECGLOSSMAP", "_PARALLAXMAP",
        "_DETAIL_MULX2", "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A", "_SPECULARHIGHLIGHTS_OFF",
        "_GLOSSYREFLECTIONS_OFF", "_ENVIRONMENTREFLECTIONS_OFF", "_RECEIVE_SHADOWS_OFF",
        "_SURFACE_TYPE_TRANSPARENT", "_SPECULAR_SETUP", "_OCCLUSIONMAP", "UNITY_UI_CLIP_RECT",
        "UNITY_UI_ALPHACLIP", "UNITY_SINGLE_PASS_STEREO", "UNITY_HDR_ON", "LOD_FADE_PERCENTAGE",
        "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE", "_MAIN_LIGHT_SHADOWS_SCREEN",
        "_ADDITIONAL_LIGHTS", "_ADDITIONAL_LIGHTS_VERTEX", "_ADDITIONAL_LIGHT_SHADOWS",
        "_SHADOWS_SOFT", "_FORWARD_PLUS", "_CLUSTER_LIGHT_LOOP", "LIGHTPROBE_SH", "SHADOWS_NATIVE"
    };

    internal static void CheckKeywords(string path, string doc, HashSet<string> declared, Action<string, string, string> finding)
    {
        if (!doc.Contains("m_ValidKeywords:") && !doc.Contains("m_ShaderKeywords:")) return;
        var enabled = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string key in new[] { "m_ValidKeywords", "m_ShaderKeywords" })
        {
            string value = TopField(doc, key);
            if (!value.StartsWith('['))
            {
                var lines = Regex.Match(doc, $@"(?m)^  {key}:[^\n]*(?:\n(?:  - |    )[^\n]*)*").Value;
                if (lines.Length != 0) value = WithoutComments(lines[(lines.IndexOf(':') + 1)..]);
            }
            foreach (Match word in Regex.Matches(value, @"\b[A-Za-z_]\w*\b"))
                if (!StandardKeywords.Contains(word.Value) && !declared.Contains(word.Value)) enabled.Add(word.Value);
        }
        if (enabled.Count > 0)
            finding(path, MaterialDrift, $"MEDIUM: The bound shader does not declare enabled keywords: {string.Join(", ", enabled)}.");
    }

    internal string? RetailMaterialName(string doc)
    {
        if (original == null || !doc.Contains("Material:")) return null;
        string name = TopField(doc, "m_Name");
        return original.Materials.GetValueOrDefault(name) != null ? name : null;
    }

    internal void CheckTextureSlots(string name, string path, string doc, Action<string, string, string> finding)
    {
        var expected = original!.Materials[name]!;
        Dictionary<string, string> slots = [];
        var blocks = Blocks(WithoutComments(doc), "m_TexEnvs").ToArray();
        if (blocks is [var block])
        {
            var keys = Regex.Matches(block, @"(?m)^( *)(?:- +)?([^ :\r\n][^:\r\n]*):");
            if (keys.Count == 0) return;
            var entries = keys.Where(k => k.Groups[1].Length == keys[0].Groups[1].Length).ToArray();
            for (int i = 0; i < entries.Length; i++)
            {
                int end = i + 1 < entries.Length ? entries[i + 1].Index : block.Length;
                string entry = block[(entries[i].Index + entries[i].Length)..end];
                string slot = Scalar(entries[i].Groups[2].Value);
                if (slot == "first" && Blocks(entry, "second").FirstOrDefault() is { } second)
                {
                    slot = Scalar(Field(entry, "name"));
                    entry = second;
                }
                string reference = Mapping(entry, "m_Texture");
                if (slot.Length == 0 || reference.Length == 0 || !slots.TryAdd(slot, reference)) return;
            }
        }
        else if (!Regex.IsMatch(doc, @"(?m)^ +m_TexEnvs: *(\[\]|\{\}) *\r?$")) return;
        List<string> changes = [];
        foreach (var (slot, target) in expected.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!slots.TryGetValue(slot, out var reference))
            {
                if (target.Id != 0) changes.Add($"{slot} missing");
                continue;
            }
            string id = ReferenceId(reference);
            if (id.Length == 0) continue;
            if (target.Id == 0 && id != "0") changes.Add($"{slot} added");
            else if (target.Id != 0 && id == "0") changes.Add($"{slot} cleared");
            else if (target.Id != 0 && original.TextureNames.TryGetValue(target, out var texture))
            {
                string guid = ReferenceGuid(reference);
                if (EmptyGuid(guid) || AssetPath(guid) is not { } asset) continue;
                if (Path.GetExtension(asset).ToLowerInvariant() is not (".png" or ".tga" or ".jpg" or ".jpeg" or ".exr" or ".psd")) continue;
                string actual = Path.GetFileNameWithoutExtension(asset);
                if (actual != texture && !Regex.IsMatch(actual, "^" + Regex.Escape(texture) + @"_\d+$"))
                    changes.Add($"{slot} {texture} -> {actual}");
            }
        }
        if (changes.Count > 0)
            finding(path, MaterialDrift, $"MEDIUM: {name} texture slots (retail -> restored): {string.Join(", ", changes)}.");
    }
}

using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed partial class UnityAssetAudit
{
    public bool LinearColorSpace { get; }
    sealed record TextureSettings(bool Srgb, string InvalidLutFields);
    readonly ConcurrentDictionary<string, TextureSettings> textureSettings = new();

    static TextureSettings ReadTextureSettings(string path)
    {
        string meta = WithoutComments(File.ReadAllText(path + ".meta"));
        string? importer = Blocks(meta, "TextureImporter").FirstOrDefault();
        if (importer == null || Scalar(Field(importer, "textureShape")) is not ("" or "1")) return new(false, "");
        List<string> invalid = [];
        foreach (string key in new[] { "sRGBTexture", "enableMipMap", "textureType" })
            if (int.TryParse(Field(importer, key), out int value) && value != 0) invalid.Add(key);
        var platforms = Blocks(importer, "platformSettings").SelectMany(ListItems).ToArray();
        bool Default(string entry) => Field(entry, "buildTarget") == "DefaultTexturePlatform";
        bool compressed = platforms.Any(entry => (Default(entry) || Field(entry, "overridden") == "1") &&
            int.TryParse(Field(entry, "textureCompression"), out int value) && value != 0);
        if (compressed || !platforms.Any(Default) && Regex.IsMatch(importer, @"(?m)^  textureCompression:[ \t]*-?0*[1-9]\d*[ \t]*\r?$"))
            invalid.Add("textureCompression");
        bool srgb = Field(importer, "sRGBTexture") == "1" && Scalar(Field(importer, "textureType")) is "" or "0" or "2" or "8";
        return new(srgb, string.Join(", ", invalid));
    }

    TextureSettings? Texture(string reference)
    {
        string guid = ReferenceGuid(reference);
        if (EmptyGuid(guid) || ReferenceId(reference) != "2800000" || AssetPath(guid) is not { } path || !File.Exists(path)) return null;
        return textureSettings.GetOrAdd(path, ReadTextureSettings);
    }

    void CheckColorLookup(string text, Action<string, string> add)
    {
        const string colorLookupScript = "e021b4c809a781e468c2988c016ebbea";
        foreach (string doc in Regex.Split(WithoutComments(text), @"(?m)(?=^--- !u!)"))
        {
            string script = ReferenceGuid(Field(doc, "m_Script"));
            if (Scalar(Field(doc, "m_Name")) != "ColorLookup" && !script.Equals(colorLookupScript, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(AssetPath(script)) != "ColorLookup.cs" &&
                !Regex.IsMatch(Scalar(Field(doc, "m_EditorClassIdentifier")), @"(?:^|::|\.)ColorLookup$") &&
                !Regex.IsMatch(doc, @"(?m)^ColorLookup:")) continue;
            foreach (Match match in Regex.Matches(doc, @"(?m)^[ \t]*(?:m_Texture|texture):[ \t]*(\{[^}]*\})"))
                Check(match.Groups[1].Value);
            foreach (string block in Blocks(doc, "texture").Concat(Blocks(doc, "m_Texture")))
                Check(Regex.Match(block, @"(?m)^[ \t]*m_Value:\s*(\{[^}]*\})").Groups[1].Value);
        }

        void Check(string reference)
        {
            if (Texture(reference) is { InvalidLutFields.Length: > 0 } settings)
                add("LUT_INVALID_IMPORT_SETTINGS", $"HIGH: ColorLookup texture {ReferenceGuid(reference)} requires zero for {settings.InvalidLutFields}.");
        }
    }

    void CheckMaterialTextures(string text, Action<string, string> add)
    {
        foreach (string entry in Blocks(WithoutComments(text), "m_TexEnvs").SelectMany(ListItems))
        {
            string slot = Regex.Match(entry, @"^\s*-\s+([\w]+):").Groups[1].Value;
            if (slot is not ("_BumpMap" or "_NormalMap" or "_Mask" or "_AlphaMask" or "_BleedMask" or "_RoughTex" or
                "_MetallicGlossMap" or "_OcclusionMap" or "_Distortion_Map") && !slot.StartsWith("_Noise", StringComparison.Ordinal)) continue;
            string reference = Regex.Match(entry, @"\bm_Texture:\s*(\{[^}]*\})").Groups[1].Value;
            if (Texture(reference)?.Srgb == true)
                add("TEXTURE_LINEAR_MARKED_SRGB", $"MEDIUM: {slot} uses texture {ReferenceGuid(reference)} with sRGBTexture: 1 in Linear color space.");
        }
    }

    static void CheckLights(string text, Action<string, string> add)
    {
        if (!Regex.IsMatch(text, @"(?m)^(?:--- !u!108 |Light:)") ||
            !Regex.IsMatch(text, @"(?m)^[ \t]*m_RenderingLayerMask:[ \t]*0[ \t]*(?:#.*)?\r?$")) return;
        var objects = Objects(text);
        if (objects.Count == 0 && Regex.IsMatch(text, @"(?m)^Light:")) objects.Add("", new("108", text));
        var lights = objects.Where(p => p.Value.Kind == "108" && Scalar(Field(p.Value.Body, "m_Enabled")) != "0" &&
            Scalar(Field(p.Value.Body, "m_RenderingLayerMask")) == "0").ToArray();
        if (lights.Length == 0) return;
        Dictionary<string, string> parents = [];
        foreach (var transform in objects.Values.Where(o => o.Kind is "4" or "224"))
        {
            string owner = ReferenceId(Field(transform.Body, "m_GameObject"));
            string father = ReferenceId(Field(transform.Body, "m_Father"));
            if (objects.TryGetValue(father, out var parent)) parents[owner] = ReferenceId(Field(parent.Body, "m_GameObject"));
        }
        bool Active(string owner)
        {
            HashSet<string> visited = [];
            while (objects.TryGetValue(owner, out var obj) && obj.Kind == "1" && visited.Add(owner))
            {
                if (Scalar(Field(obj.Body, "m_IsActive")) == "0") return false;
                owner = parents.GetValueOrDefault(owner, "");
            }
            return owner == "" || !objects.ContainsKey(owner);
        }
        foreach (var (id, light) in lights)
            if (Active(ReferenceId(Field(light.Body, "m_GameObject"))))
                add("RENDERING_LAYER_MASK_ZERO", $"MEDIUM: Light {id} has m_RenderingLayerMask: 0.");
    }
}

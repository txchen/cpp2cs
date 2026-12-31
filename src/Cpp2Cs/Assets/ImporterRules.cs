using System.Globalization;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

public sealed partial class ImporterRules
{
    readonly HashSet<string> atlases = new(StringComparer.OrdinalIgnoreCase);

    readonly HashSet<string> uiTextures;
    readonly ILookup<string, TextureRecord> originals;
    readonly ILookup<string, string> images;
    readonly string project;

    ImporterRules(string[] files, PlayerData? original, HashSet<string> uiTextures, string project)
    {
        this.project = project;
        this.uiTextures = uiTextures;
        originals = (original?.Textures ?? []).ToLookup(t => t.Name, StringComparer.OrdinalIgnoreCase);
        images = files.Where(p => Path.GetExtension(p).ToLowerInvariant() is ".png" or ".tga")
            .ToLookup(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase);
    }

    public static ImporterRules Load(string[] projectFiles) => Load(projectFiles, null, [], ".");

    internal static ImporterRules Load(string[] projectFiles, PlayerData? original, HashSet<string> uiTextures, string project)
    {
        var rules = new ImporterRules(projectFiles, original, uiTextures, project);
        foreach (var path in projectFiles.Where(p => Path.GetExtension(p).Equals(".asset", StringComparison.OrdinalIgnoreCase)))
        {
            using var reader = File.OpenText(path);
            if (reader.Peek() is not ('%' or '-' or 'M')) continue;
            string text = reader.ReadToEnd();
            if (!text.Contains("m_FaceInfo:", StringComparison.Ordinal)) continue;
            foreach (var doc in Documents(text).Where(IsFont))
                foreach (Match field in Regex.Matches(doc, @"(?m)^  (?:atlas: *\{[^\n]+|m_AtlasTextures:[^\n]*(?:\n  (?:- |  )[^\n]*)*)"))
                    foreach (Match guid in Regex.Matches(field.Value, @"\bguid: *([a-fA-F0-9]{32})\b")) rules.atlases.Add(guid.Groups[1].Value);
        }
        return rules;
    }

    static string[] Documents(string text) => Regex.Split(text, @"(?m)(?=^--- !u!)");
    static bool IsFont(string doc) => Regex.IsMatch(doc, @"(?m)^MonoBehaviour: *\r?$") && Regex.IsMatch(doc, @"(?m)^  m_FaceInfo: *\r?$") && Regex.IsMatch(doc, @"(?m)^  m_Atlas(?:RenderMode|Textures):");

    internal static HashSet<string> PremultipliedTextures(string[] files)
    {
        var paths = files.ToHashSet(StringComparer.Ordinal);
        HashSet<string> textures = new(StringComparer.Ordinal);
        foreach (string atlas in files.Where(path => path.EndsWith(".atlas.txt", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".atlas", StringComparison.OrdinalIgnoreCase)))
            foreach (string page in Regex.Split(File.ReadAllText(atlas).Trim(), @"\r?\n[ \t]*\r?\n"))
            {
                var lines = page.Split('\n');
                string name = lines[0].Trim();
                if (Path.GetExtension(name).ToLowerInvariant() is not (".png" or ".tga") || Path.IsPathRooted(name)) continue;
                if (!lines.Skip(1).TakeWhile(line => line.Contains(':')).Any(line => Regex.IsMatch(line, @"^\s*pma:\s*true\s*$"))) continue;
                string meta = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(atlas)!, name + ".meta"));
                if (paths.Contains(meta)) textures.Add(meta);
            }
        return textures;
    }

    internal static void Audit(string path, string text, HashSet<string> pmaTextures, Action<string, string, string> finding)
    {
        if (!text.Contains("TextureImporter:", StringComparison.Ordinal)) return;
        Importer(text, "TextureImporter", root =>
        {
            if (path.EndsWith(".png.meta", StringComparison.OrdinalIgnoreCase))
                UnityAssetAudit.CheckSpriteOutlines(path, root, finding);
            if (pmaTextures.Contains(path) && Regex.IsMatch(root, @"(?m)^  alphaIsTransparency:[ \t]*1[ \t]*\r?$"))
                finding(path, "SPINE_PMA_ALPHA_IS_TRANSPARENCY", "The premultiplied atlas page enables alphaIsTransparency.");
            if (Regex.IsMatch(root, @"(?m)^  textureShape:[ \t]*[48][ \t]*\r?$") &&
                Regex.IsMatch(root, @"(?m)^  flipbook(?:Rows|Columns):[ \t]*0[ \t]*\r?$"))
                finding(path, "TEXTURE3D_ZERO_FLIPBOOK", "The 3D or flipbook texture has zero rows or columns.");
            return root;
        });
    }

    public string Repair(string path, string text, Action<string, string> issue) =>
        Process(path, text, (fix, audit, _) => issue(fix, audit), null, false);

    internal string Process(string path, string text, Action<string, string, string> issue, Action<string, string>? finding, bool restoreCompression)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string result, repair, audit;
        if (ext == ".asset" && text.Contains("m_UnitsPerEM:", StringComparison.Ordinal))
        {
            result = string.Concat(Documents(text).Select(doc => !IsFont(doc) ? doc : Regex.Replace(doc, @"(?m)(^  m_FaceInfo:[ \t]*\r?\n(?:    [^\n]*\n)*?    m_UnitsPerEM: *)0(?=[ \t]*\r?$)", "${1}1000")));
            (repair, audit) = ("TMP_SDF_META", "TMP_ZERO_UNITS_PER_EM");
        }
        else if (ext is ".prefab" or ".unity" && text.Contains("SpriteMask:", StringComparison.Ordinal))
        {
            result = Regex.Replace(text, @"(?m)^SpriteMask:[ \t]*\r?\n(?:  [^\n]*\n)*?  m_MaskAlphaCutoff: *(\S+?)(?=[ \t]*\r?$)", m =>
            {
                var number = m.Groups[1];
                return double.TryParse(number.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cutoff) && cutoff >= 0.99
                    ? m.Value[..(number.Index - m.Index)] + "0.9" : m.Value;
            });
            (repair, audit) = ("ALPHA_CUTOFF", "SPRITE_MASK_CUTOFF_ONE");
        }
        else if (ext == ".meta")
        {
            string asset = Path.GetFileNameWithoutExtension(path);
            string type = Path.GetExtension(asset).ToLowerInvariant();
            if (type == ".ogg" && text.Contains("AudioImporter:", StringComparison.Ordinal))
            {
                result = Importer(text, "AudioImporter", root => Regex.Replace(root, @"(?m)(^  quality: *|^  defaultSettings:[ \t]*\r?\n(?:    [^\n]*\n)*?    quality: *)0(?:\.0+)?(?=[ \t]*\r?$)", "${1}1"));
                (repair, audit) = ("AUDIO_QUALITY_META", "AUDIO_META_QUALITY_ZERO");
            }
            else if (text.Contains("TextureImporter:", StringComparison.Ordinal))
            {
                var guid = Regex.Match(text, @"(?m)^guid: *([a-fA-F0-9]{32})[ \t]*\r?$");
                bool sdf = type is ".png" or ".tga" && (atlases.Contains(guid.Groups[1].Value) || Path.GetFileNameWithoutExtension(asset).Contains(" SDF Atlas", StringComparison.OrdinalIgnoreCase));
                if (sdf)
                {
                    result = Importer(text, "TextureImporter", Atlas);
                    (repair, audit) = ("TMP_SDF_META", "TMP_ATLAS_NOT_ALPHA8");
                }
                else return Importer(text, "TextureImporter", root =>
                    Texture(path, guid.Groups[1].Value, root, issue, finding, restoreCompression));
            }
            else return text;
        }
        else return text;
        if (result != text) issue(repair, audit, "");
        return result;
    }

    static string Importer(string text, string name, Func<string, string> apply) => Regex.Replace(text, $@"(?m)^{name}:[ \t]*\r?$(?:\n(?: +[^\n]*|\r?$))*", m => apply(m.Value));

    static readonly Regex DataTextureToken = new(
        @"(?:^|[_\-\s.])(?:lut|luts|densitymap|scattermap|noise|ramp|gradient)(?:$|[_\-\s.\d])",
        RegexOptions.IgnoreCase);
    static readonly Regex DataTextureSuffix = new(
        @"(?:Lut|LUT|DensityMap|ScatterMap|Noise|Ramp|Gradient)(?:[_\-\s.\d]|$)");

    internal static bool IsDataLookupTexture(string assetStem) =>
        DataTextureToken.IsMatch(assetStem) || DataTextureSuffix.IsMatch(assetStem);

    const string PlatformEntry = @"(?m)^  - (?:serializedVersion|buildTarget):[^\n]*(?:\n    [^\n]*)*";

    static bool DefaultPlatform(string entry) =>
        Regex.IsMatch(entry, @"(?m)^(?:  - |    )buildTarget:[ \t]*DefaultTexturePlatform[ \t]*\r?$");

    static bool DisabledPlatform(string entry) =>
        !DefaultPlatform(entry) &&
        Regex.IsMatch(entry, @"(?m)^    overridden:[ \t]*0[ \t]*\r?$");

    static string Atlas(string root)
    {
        string newline = root.Contains("\r\n", StringComparison.Ordinal) || root.EndsWith('\r') ? "\r\n" : "\n";
        string Set(string block, string key, int value, string indent, string fallback)
        {
            string field = $@"(?m)^({indent}{key}: *)-?\d+(?=[ \t]*\r?$)";
            if (Regex.IsMatch(block, field)) return Regex.Replace(block, field, "${1}" + value);
            int end = block.IndexOf('\n');
            end = end < 0 ? block.Length : end;
            if (end > 0 && block[end - 1] == '\r') end--;
            return block.Insert(end, newline + fallback + key + ": " + value);
        }
        root = Regex.Replace(root, @"(?m)^(  (?:alphaUsage|alphaSource): *)-?\d+(?=[ \t]*\r?$)", "${1}1");
        const string mipmaps = @"(?m)^  mipmaps:[ \t]*\r?$(?:\n    [^\n]*)*";
        if (Regex.IsMatch(root, mipmaps)) root = Regex.Replace(root, mipmaps, m => Set(m.Value, "sRGBTexture", 0, "    ", "    "));
        else root = Set(root, "sRGBTexture", 0, "  ", "  ");
        root = Regex.Replace(root, @"(?m)^(  textureCompression: *)-?\d+(?=[ \t]*\r?$)", "${1}0");
        bool hasDefault = false;
        root = Regex.Replace(root, PlatformEntry, m =>
        {
            hasDefault |= DefaultPlatform(m.Value);
            return DisabledPlatform(m.Value) ? m.Value : Set(Set(m.Value, "textureFormat", 1, "    ", "    "), "textureCompression", 0, "    ", "    ");
        });
        if (hasDefault) return root;
        if (Regex.IsMatch(root, @"(?m)^  textureFormat: *-?\d+[ \t]*\r?$"))
            return Set(Set(root, "textureFormat", 1, "  ", "  "), "textureCompression", 0, "  ", "  ");
        if (Regex.IsMatch(root, @"(?m)^  platformSettings:(?: *\[\])? *\r?$"))
            return Regex.Replace(root, @"(?m)^  platformSettings:(?: *\[\])? *(?=\r?$)", "  platformSettings:" + newline + "  - buildTarget: DefaultTexturePlatform" + newline + "    textureFormat: 1" + newline + "    textureCompression: 0");
        return root.Insert("TextureImporter:".Length, newline + "  platformSettings:" + newline + "  - buildTarget: DefaultTexturePlatform" + newline + "    textureFormat: 1" + newline + "    textureCompression: 0");
    }
}

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

static class PlayerAssetChecks
{
    static readonly Regex MetaGuid = new(@"(?m)^guid:[ \t]*([0-9a-fA-F]{32})[ \t]*\r?$");
    static readonly Regex ScriptGuid = new(@"(?m)^[ \t]*m_Script:[ \t]*\{[^}]*\bguid:[ \t]*([0-9a-fA-F]{32})\b");
    static readonly Regex AtlasSingleRef = new(@"(?m)^[ \t]*atlas:[ \t]*\{[^}]*\bfileID:[ \t]*2800000\b[^}]*\bguid:[ \t]*([0-9a-fA-F]{32})\b");
    static readonly Regex AtlasTexturesSection = new(@"(?m)^[ \t]*m_AtlasTextures:[ \t]*\r?\n((?:[ \t]*-[ \t]*\{[^\r\n]*\}\r?\n?)*)");
    static readonly Regex InlineAtlasRef = new(@"\{[^}]*\bfileID:[ \t]*2800000\b[^}]*\bguid:[ \t]*([0-9a-fA-F]{32})\b");
    static readonly Regex AssetName = new(@"(?m)^[ \t]*m_Name:[ \t]*([^\r\n]+)");
    static readonly Regex DocHeader = new(@"(?m)^--- !u!(\d+) &(-?\d+)(?: stripped)?[ \t]*\r?$");
    static readonly HashSet<string> YamlReservedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "true", "false", "null", "~", "yes", "no", "on", "off", "y", "n", ".nan", ".inf", "-.inf"
    };

    public static void Audit(
        string projectRoot,
        string[] files,
        PlayerData original,
        PlayerData? builtData,
        HashSet<string> reportedPixelArtMetas,
        Action<string, string, string> add,
        string? packageCache = null)
    {
        var allByName = original.Textures
            .Where(t => t.Name.Length != 0)
            .ToLookup(t => t.Name, StringComparer.OrdinalIgnoreCase);
        var pointUncompressedByName = original.Textures
            .Where(t => t.ClassId == 28 && t.FilterMode == 0 && t.IsUncompressed && t.Name.Length != 0)
            .ToLookup(t => t.Name, StringComparer.OrdinalIgnoreCase);

        foreach (string path in files)
        {
            if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(path);
                var matches = allByName[stem].ToArray();
                if (matches.Length == 1 && matches[0].IsHdr &&
                    ImageCodecs.TryReadPngBitDepth(path, out _, out _, out byte bitDepth, out _) &&
                    bitDepth == 8)
                {
                    var source = matches[0];
                    add(path, "HDR_CUBEMAP_CLIPPED_TO_UNORM",
                        $"HDR texture {source.Name} (format {source.TextureFormat}) was exported as an 8-bit PNG.");
                }
            }
            else if (path.EndsWith(".png.meta", StringComparison.OrdinalIgnoreCase) && !reportedPixelArtMetas.Contains(path))
            {
                string pngPath = path[..^5];
                string stem = Path.GetFileNameWithoutExtension(pngPath);
                if (pointUncompressedByName.Contains(stem) && !ImporterRules.IsDataLookupTexture(stem))
                {
                    string meta = File.ReadAllText(path);
                    if (HasLossyCompression(meta))
                    {
                        var source = pointUncompressedByName[stem].First();
                        add(path, "PIXEL_ART_LOSSY_COMPRESSION",
                            $"Point-filtered uncompressed source {source.Name} has texture compression enabled.");
                    }
                }
            }
        }

        if (builtData != null && original.RuntimeInits.Count != 0)
        {
            var builtSet = builtData.RuntimeInits.ToHashSet();
            string reportPath = Path.Combine(projectRoot, "ProjectSettings", "RuntimeInitializeOnLoads.json");
            foreach (var callback in original.RuntimeInits.Distinct())
            {
                if (!builtSet.Contains(callback))
                    add(reportPath, "RUNTIME_INIT_ON_LOAD_MISSING", callback.Key);
            }
        }

        RepairTmpAtlas(projectRoot, files, original, add, dryRun: true, audit: true, packageCache: packageCache, plannedText: null);
        RepairResourcePaths(projectRoot, files, original, add, dryRun: true, audit: true, deletedPaths: null, createdPaths: null);
        RepairMonoBehaviourFields(files, original, add, dryRun: true, audit: true, plannedText: null, plannedScripts: null);
    }

    static bool HasLossyCompression(string meta)
    {
        string[] lines = meta.Split('\n');
        bool inPlatformSettings = false;
        int platformIndent = -1;
        bool inEntry = false;
        bool isDefaultPlatform = false;
        bool overridden = false;
        int entryCompression = 0;

        bool CheckPendingEntry()
        {
            if (!inEntry) return false;
            return (isDefaultPlatform || overridden) && entryCompression != 0;
        }

        for (int i = 0; i < lines.Length; i++)
        {
            string raw = lines[i].TrimEnd('\r');
            int indent = 0;
            while (indent < raw.Length && raw[indent] == ' ') indent++;
            string trimmed = raw[indent..];
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            if (inPlatformSettings)
            {
                if (indent < platformIndent || (indent == platformIndent && !trimmed.StartsWith("- ", StringComparison.Ordinal)))
                {
                    if (CheckPendingEntry()) return true;
                    inPlatformSettings = false;
                    inEntry = false;
                }
                else
                {
                    if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                    {
                        if (CheckPendingEntry()) return true;
                        inEntry = true;
                        isDefaultPlatform = false;
                        overridden = false;
                        entryCompression = 0;
                        trimmed = trimmed[2..].TrimStart();
                    }
                    if (trimmed.StartsWith("buildTarget:", StringComparison.Ordinal))
                        isDefaultPlatform = trimmed["buildTarget:".Length..].Trim().Equals("DefaultTexturePlatform", StringComparison.Ordinal);
                    else if (trimmed.StartsWith("overridden:", StringComparison.Ordinal))
                        overridden = trimmed["overridden:".Length..].Trim() == "1";
                    else if (trimmed.StartsWith("textureCompression:", StringComparison.Ordinal) &&
                             int.TryParse(trimmed["textureCompression:".Length..].Trim(), out int c))
                        entryCompression = c;
                    continue;
                }
            }

            if (trimmed.StartsWith("platformSettings:", StringComparison.Ordinal))
            {
                inPlatformSettings = true;
                platformIndent = indent;
                inEntry = false;
                continue;
            }

            if (trimmed.StartsWith("textureCompression:", StringComparison.Ordinal) &&
                int.TryParse(trimmed["textureCompression:".Length..].Trim(), out int topComp) &&
                topComp != 0)
                return true;
        }
        return CheckPendingEntry();
    }

    public static void Repair(
        string stageRoot,
        string[] files,
        PlayerData original,
        Action<string, string, string> add,
        bool dryRun = false,
        string? packageCache = null,
        IReadOnlyDictionary<string, string>? plannedText = null,
        IReadOnlyDictionary<string, (string Assembly, string Namespace, string Class)>? plannedScripts = null)
    {
        var (deleted, created) = RepairHdrExr(files, original, add, dryRun);
        RepairTmpAtlas(stageRoot, files, original, add, dryRun, audit: false, packageCache, plannedText);
        RepairResourcePaths(stageRoot, files, original, add, dryRun, audit: false, deleted, created);
        RepairMonoBehaviourFields(files, original, add, dryRun, audit: false, plannedText, plannedScripts);
    }

    static (HashSet<string> Deleted, List<string> Created) RepairHdrExr(string[] files, PlayerData original, Action<string, string, string> add, bool dryRun)
    {
        var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var created = new List<string>();
        // Check name uniqueness across ALL original textures (HDR and non-HDR alike).
        var allByName = original.Textures
            .Where(t => t.Name.Length != 0)
            .ToLookup(t => t.Name, StringComparer.OrdinalIgnoreCase);
        if (allByName.Count == 0) return (deleted, created);

        var pngsByStem = files
            .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(f))
            .ToLookup(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase);

        foreach (var group in pngsByStem)
        {
            if (group.Count() != 1) continue; // Ambiguous exported PNG stem
            var candidates = allByName[group.Key].ToArray();
            if (candidates.Length != 1) continue; // Ambiguous original texture name (e.g. HDR + non-HDR collision)

            var tex = candidates[0];
            if (tex.TextureFormat is not (17 or 20 or 24)) continue;
            string pngPath = group.Single();
            byte[]? payload = original.ReadPayload(tex);
            if (payload == null) continue;
            try
            {
                byte[] rgbHalf = ImageCodecs.DecodeHdrToRgbHalf(tex.TextureFormat, tex.Width, tex.Height, tex.ImageCount, payload, tex.MipCount);
                string exrPath = Path.ChangeExtension(pngPath, ".exr");
                if (File.Exists(exrPath)) continue;
                int totalHeight = checked(tex.Height * tex.ImageCount);
                if (!dryRun)
                {
                    ImageCodecs.WriteRgbHalfExr(exrPath, rgbHalf, tex.Width, totalHeight);
                    File.Delete(pngPath);
                    string pngMeta = pngPath + ".meta";
                    string exrMeta = exrPath + ".meta";
                    if (File.Exists(pngMeta) && !File.Exists(exrMeta))
                        File.Move(pngMeta, exrMeta);
                }
                deleted.Add(pngPath);
                created.Add(exrPath);
                add(exrPath, "HDR_PROBE_EXR", $"Decoded {tex.Name} ({tex.Width}x{totalHeight}) from format {tex.TextureFormat}.");
            }
            catch (InvalidDataException) { }
        }
        return (deleted, created);
    }

    static void RepairTmpAtlas(
        string stageRoot,
        string[] files,
        PlayerData original,
        Action<string, string, string> add,
        bool dryRun,
        bool audit,
        string? packageCache,
        IReadOnlyDictionary<string, string>? plannedText)
    {
        // Check name uniqueness across ALL original textures BEFORE filtering by Alpha8/RGBA32.
        var allTexturesByName = original.Textures
            .Where(t => t.Name.Length != 0)
            .ToLookup(t => t.Name, StringComparer.OrdinalIgnoreCase);
        if (allTexturesByName.Count == 0) return;

        var knownGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void IndexMeta(string meta)
        {
            var m = MetaGuid.Match(File.ReadAllText(meta));
            if (m.Success) knownGuids.Add(m.Groups[1].Value);
        }
        foreach (string meta in files.Where(f => f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) && File.Exists(f)))
            IndexMeta(meta);
        foreach (string meta in BuiltInPackageGuids.SelectProjectPackageFiles(stageRoot, packageCache)
            .Where(f => f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) && File.Exists(f) && File.Exists(f[..^5])))
            IndexMeta(meta);

        var plannedOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string assetPath in files.Where(f => f.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) && File.Exists(f)).OrderBy(f => f, StringComparer.Ordinal))
        {
            string text = plannedText != null && plannedText.TryGetValue(assetPath, out var staged) ? staged : File.ReadAllText(assetPath);
            if (!text.Contains("atlas:", StringComparison.Ordinal) && !text.Contains("m_AtlasTextures:", StringComparison.Ordinal))
                continue;

            List<string> missingGuids = [];
            foreach (Match m in AtlasSingleRef.Matches(text))
            {
                string guid = m.Groups[1].Value;
                if (!knownGuids.Contains(guid) && !missingGuids.Contains(guid, StringComparer.OrdinalIgnoreCase))
                    missingGuids.Add(guid);
            }
            foreach (Match section in AtlasTexturesSection.Matches(text))
            {
                foreach (Match g in InlineAtlasRef.Matches(section.Groups[1].Value))
                {
                    string guid = g.Groups[1].Value;
                    if (!knownGuids.Contains(guid) && !missingGuids.Contains(guid, StringComparer.OrdinalIgnoreCase))
                        missingGuids.Add(guid);
                }
            }
            if (missingGuids.Count != 1) continue;

            string fontName = AssetName.Match(text) is { Success: true } nm
                ? nm.Groups[1].Value.Trim()
                : Path.GetFileNameWithoutExtension(assetPath);
            var atlasMatches = allTexturesByName[fontName + " Atlas"].ToArray();
            if (atlasMatches.Length == 0) atlasMatches = allTexturesByName[fontName].ToArray();
            if (atlasMatches.Length != 1) continue;
            var tex = atlasMatches[0];
            if (tex.ClassId != 28 || tex.TextureFormat is not (1 or 4) || tex.Width <= 0 || tex.Height <= 0) continue;

            byte[]? payload = original.ReadPayload(tex);
            if (payload == null) continue;
            if (!ImageCodecs.CanEncodePng(tex.Width, tex.Height, payload.Length, tex.TextureFormat == 1)) continue;
            try
            {
                if (string.IsNullOrWhiteSpace(tex.Name) ||
                    tex.Name.IndexOfAny(['/', '\\', '\0']) >= 0 ||
                    tex.Name.Contains("..", StringComparison.Ordinal) ||
                    Path.GetFileName(tex.Name) != tex.Name)
                    continue;
                string dir = Path.GetDirectoryName(assetPath)!;
                string outPng = Path.GetFullPath(Path.Combine(dir, tex.Name + ".png"));
                string outMeta = Path.GetFullPath(outPng + ".meta");
                if (!AssetPaths.Contains(stageRoot, outPng) || !AssetPaths.Contains(stageRoot, outMeta))
                    continue;
                if (!audit && (File.Exists(outPng) || File.Exists(outMeta) || !plannedOutputs.Add(outPng)))
                    continue;
                string guid = missingGuids[0].ToLowerInvariant();
                if (!dryRun)
                {
                    byte[] pngBytes = ImageCodecs.EncodePng(tex.Width, tex.Height, payload, alpha8: tex.TextureFormat == 1);
                    File.WriteAllBytes(outPng, pngBytes);
                    string meta = $$"""
                        fileFormatVersion: 2
                        guid: {{guid}}
                        TextureImporter:
                          internalIDToNameTable: []
                          externalObjects: {}
                          serializedVersion: 12
                          mipmaps:
                            enableMipMap: 0
                          sRGBTexture: 0
                          alphaIsTransparency: 0
                          textureCompression: 0
                          textureFormat: {{(tex.TextureFormat == 1 ? 1 : 4)}}
                          filterMode: {{tex.FilterMode}}
                        """;
                    File.WriteAllText(outMeta, meta, new UTF8Encoding(false));
                }
                if (audit)
                    add(assetPath, "TMP_ATLAS_MISSING", $"Missing atlas texture {tex.Name} ({tex.Width}x{tex.Height}) for {Path.GetFileName(assetPath)}.");
                else
                {
                    knownGuids.Add(guid);
                    add(outPng, "TMP_ATLAS_RESTORE", $"Reconstructed {tex.Name} ({tex.Width}x{tex.Height}) for {Path.GetFileName(assetPath)}.");
                }
            }
            catch (InvalidDataException) { }
        }
    }

    static bool TryGetResourceKey(string assetsDir, string filePath, out string key)
    {
        key = "";
        if (!AssetPaths.Contains(assetsDir, filePath)) return false;
        string[] parts = Path.GetRelativePath(assetsDir, filePath).Split(Path.DirectorySeparatorChar);
        int resourcesIndex = -1;
        for (int i = 0; i < parts.Length - 1; i++)
            if (parts[i].Equals("Resources", StringComparison.OrdinalIgnoreCase))
                resourcesIndex = i;
        if (resourcesIndex < 0) return false;
        string[] tail = parts[(resourcesIndex + 1)..];
        tail[^1] = Path.GetFileNameWithoutExtension(tail[^1]);
        key = string.Join('/', tail);
        return key.Length != 0;
    }

    static void RepairResourcePaths(
        string stageRoot,
        string[] files,
        PlayerData original,
        Action<string, string, string> add,
        bool dryRun,
        bool audit,
        HashSet<string>? deletedPaths,
        List<string>? createdPaths)
    {
        if (original.Resources.Count == 0) return;
        string assetsDir = Path.Combine(stageRoot, "Assets");
        string resourcesDir = Path.Combine(assetsDir, "Resources");

        var createdSet = createdPaths == null
            ? null
            : new HashSet<string>(createdPaths, StringComparer.OrdinalIgnoreCase);
        bool IsLive(string f) =>
            (createdSet != null && createdSet.Contains(f)) ||
            (File.Exists(f) && (deletedPaths == null || !deletedPaths.Contains(f)));

        var declaredKeys = original.Resources
            .Select(e => e.ResourcePath.Replace('\\', '/').TrimStart('/'))
            .Where(k => k.Length != 0 && !k.Contains("..", StringComparison.Ordinal))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var existingResourceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<string> candidates = [];
        var allLive = createdPaths == null ? files : files.Concat(createdPaths);
        foreach (string f in allLive.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsLive(f) || f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || !AssetPaths.Contains(assetsDir, f)) continue;
            if (TryGetResourceKey(assetsDir, f, out string key))
            {
                existingResourceKeys.Add(key);
                if (declaredKeys.Contains(key)) continue;
            }
            candidates.Add(f);
        }

        var byStem = candidates.ToLookup(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase);
        var movedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plannedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in original.Resources)
        {
            if (string.IsNullOrWhiteSpace(entry.ResourcePath) || string.IsNullOrWhiteSpace(entry.ObjectName)) continue;
            string cleanRel = entry.ResourcePath.Replace('\\', '/').TrimStart('/');
            if (cleanRel.Length == 0 || cleanRel.Contains("..", StringComparison.Ordinal)) continue;
            if (existingResourceKeys.Contains(cleanRel)) continue;

            var matches = byStem[entry.ObjectName].Where(f => IsLive(f) && !movedSources.Contains(f)).ToArray();
            if (matches.Length != 1) continue;
            string source = matches[0];
            string ext = Path.GetExtension(source);
            string dest = Path.GetFullPath(Path.Combine(resourcesDir, cleanRel + ext));
            if (!AssetPaths.Contains(resourcesDir, dest) || File.Exists(dest) || !plannedDestinations.Add(dest)) continue;
            movedSources.Add(source);
            existingResourceKeys.Add(cleanRel);

            if (!dryRun)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(source, dest);
                string sourceMeta = source + ".meta";
                string destMeta = dest + ".meta";
                if (File.Exists(sourceMeta) && !File.Exists(destMeta))
                    File.Move(sourceMeta, destMeta);
            }
            if (audit)
                add(source, "RESOURCE_PATH_MISPLACED", $"Resource {entry.ObjectName} belongs at Resources/{cleanRel}{ext}.");
            else
                add(dest, "RESOURCE_PATH_RESTORE", $"Moved {entry.ObjectName} to Resources/{cleanRel}{ext}.");
        }
    }

    static string NormalizeAssemblyName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Assembly-CSharp";
        return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    static string ReadAsmdefName(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                return n.GetString() ?? "Assembly-CSharp";
        }
        catch (JsonException) { }
        return "Assembly-CSharp";
    }

    static void RepairMonoBehaviourFields(
        string[] files,
        PlayerData original,
        Action<string, string, string> add,
        bool dryRun,
        bool audit,
        IReadOnlyDictionary<string, string>? plannedText,
        IReadOnlyDictionary<string, (string Assembly, string Namespace, string Class)>? plannedScripts)
    {
        var byIdentity = original.MonoBehaviours
            .Where(mb => !string.IsNullOrWhiteSpace(mb.ScriptClassName))
            .GroupBy(mb => (mb.PathId, Assembly: NormalizeAssemblyName(mb.ScriptAssembly), Namespace: mb.ScriptNamespace ?? "", Class: mb.ScriptClassName!))
            .Where(g => g.Count() == 1 && g.Single().Fields.Count != 0)
            .ToDictionary(g => g.Key, g => g.Single());
        if (byIdentity.Count == 0) return;

        var asmdefs = files.Where(f => f.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) && File.Exists(f))
            .Select(f => (Dir: Path.GetDirectoryName(f)!, Name: NormalizeAssemblyName(ReadAsmdefName(f))))
            .ToArray();

        // Map script GUID -> full (Assembly, Namespace, ClassName) from project .cs + .cs.meta
        var scriptGuidToIdentity = new Dictionary<string, (string Assembly, string Namespace, string Class)>(StringComparer.OrdinalIgnoreCase);
        foreach (string meta in files.Where(f => f.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase) && File.Exists(f)))
        {
            string csPath = meta[..^5];
            if (!File.Exists(csPath)) continue;
            var m = MetaGuid.Match(File.ReadAllText(meta));
            if (!m.Success) continue;
            string stem = Path.GetFileNameWithoutExtension(csPath);
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(csPath));
            var classes = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().ToArray();
            var cls = classes.FirstOrDefault(c => c.Identifier.ValueText == stem) ?? (classes.Length == 1 ? classes[0] : null);
            if (cls == null) continue;
            string ns = string.Join(".", cls.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));
            string asm = asmdefs.Where(a => AssetPaths.Contains(a.Dir, csPath))
                .OrderByDescending(a => a.Dir.Length).Select(a => a.Name).FirstOrDefault() ?? "Assembly-CSharp";
            scriptGuidToIdentity.TryAdd(m.Groups[1].Value, (asm, ns, cls.Identifier.ValueText));
        }
        if (plannedScripts != null)
            foreach (var (guid, id) in plannedScripts)
                scriptGuidToIdentity[guid] = (NormalizeAssemblyName(id.Assembly), id.Namespace, id.Class);
        if (scriptGuidToIdentity.Count == 0) return;

        var yamlFiles = files.Where(f => File.Exists(f) &&
            Path.GetExtension(f).ToLowerInvariant() is ".unity" or ".prefab" or ".asset").ToArray();
        string ReadYaml(string path) => plannedText != null && plannedText.TryGetValue(path, out var staged) ? staged : File.ReadAllText(path);

        // First pass: count project-wide occurrences of each (PathId, FullScriptIdentity) so multi-scene collisions are skipped.
        var exportCounts = new Dictionary<(long PathId, string Assembly, string Namespace, string Class), int>();
        foreach (string path in yamlFiles)
        {
            string text = ReadYaml(path);
            if (!text.Contains("--- !u!114 &", StringComparison.Ordinal)) continue;
            var headers = DocHeader.Matches(text);
            for (int i = 0; i < headers.Count; i++)
            {
                var h = headers[i];
                if (h.Groups[1].Value != "114" || !long.TryParse(h.Groups[2].Value, out long pathId)) continue;
                int docEnd = i + 1 < headers.Count ? headers[i + 1].Index : text.Length;
                var sm = ScriptGuid.Match(text[h.Index..docEnd]);
                if (!sm.Success || !scriptGuidToIdentity.TryGetValue(sm.Groups[1].Value, out var id)) continue;
                var key = (pathId, id.Assembly, id.Namespace, id.Class);
                exportCounts[key] = exportCounts.GetValueOrDefault(key) + 1;
            }
        }

        foreach (string path in yamlFiles)
        {
            string text = ReadYaml(path);
            if (!text.Contains("--- !u!114 &", StringComparison.Ordinal)) continue;

            var headers = DocHeader.Matches(text);
            if (headers.Count == 0) continue;

            var sb = new StringBuilder(text.Length);
            int cursor = 0;
            bool changed = false;
            List<string> restoredFields = [];

            for (int i = 0; i < headers.Count; i++)
            {
                var h = headers[i];
                int docStart = h.Index;
                int docEnd = i + 1 < headers.Count ? headers[i + 1].Index : text.Length;
                if (h.Groups[1].Value != "114" || !long.TryParse(h.Groups[2].Value, out long pathId)) continue;

                string doc = text[docStart..docEnd];
                var sm = ScriptGuid.Match(doc);
                if (!sm.Success || !scriptGuidToIdentity.TryGetValue(sm.Groups[1].Value, out var id)) continue;
                var key = (pathId, id.Assembly, id.Namespace, id.Class);
                if (exportCounts.GetValueOrDefault(key) != 1 || !byIdentity.TryGetValue(key, out var mb)) continue;

                List<string> toInsert = [];
                foreach (var (fieldName, fieldVal) in mb.Fields)
                {
                    if (Regex.IsMatch(doc, $@"(?m)^[ \t]*{Regex.Escape(fieldName)}:")) continue;
                    if (fieldVal.Kind == "pptr" && fieldVal.PPtrFileId != 0)
                        continue; // Never rewrite unresolvable external PPtrs into local fileIDs.
                    string yaml = fieldVal.Kind == "string"
                        ? FormatYamlString(fieldVal.YamlValue)
                        : fieldVal.YamlValue;
                    toInsert.Add($"  {fieldName}: {yaml}");
                    restoredFields.Add($"{pathId}.{fieldName}");
                }
                if (toInsert.Count != 0)
                {
                    sb.Append(text, cursor, docEnd - cursor);
                    if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                    foreach (string line in toInsert) sb.Append(line).Append('\n');
                    cursor = docEnd;
                    changed = true;
                }
            }

            if (changed)
            {
                if (!dryRun)
                {
                    sb.Append(text, cursor, text.Length - cursor);
                    File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                }
                if (audit)
                    add(path, "MONOBEHAVIOUR_FIELD_DROPPED", $"Missing {string.Join(", ", restoredFields)}.");
                else
                    add(path, "MONOBEHAVIOUR_FIELD_RESTORE", $"Restored {string.Join(", ", restoredFields)}.");
            }
        }
    }

    internal static string FormatYamlString(string value)
    {
        if (value.Length == 0) return "\"\"";
        bool needsQuote = char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) ||
            YamlReservedWords.Contains(value) ||
            double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _) ||
            value[0] is '*' or '&' or '!' or '%' or '@' or '`' or '[' or ']' or '{' or '}' or ',' or '>' or '|' or '\'' or '"' or '?' or '-' or '#' or ':';
        if (!needsQuote)
        {
            foreach (char c in value)
            {
                if (char.IsControl(c) || c is ':' or '#' or '"' or '\'' or '\\' or '[' or ']' or '{' or '}' or '\u2028' or '\u2029')
                {
                    needsQuote = true;
                    break;
                }
            }
        }
        if (!needsQuote) return value;
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\0': sb.Append("\\0"); break;
                case '\a': sb.Append("\\a"); break;
                case '\b': sb.Append("\\b"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\v': sb.Append("\\v"); break;
                case '\f': sb.Append("\\f"); break;
                case '\r': sb.Append("\\r"); break;
                case '\u001b': sb.Append("\\e"); break;
                case '\u0085': sb.Append("\\N"); break;
                case '\u2028': sb.Append("\\L"); break;
                case '\u2029': sb.Append("\\P"); break;
                default:
                    if (char.IsControl(c)) sb.Append($"\\x{(int)c:X2}");
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed record ShaderCoverage(
    [property: JsonPropertyName("total_shaders")] int Total,
    [property: JsonPropertyName("dxbc_matched")] int Matched,
    [property: JsonPropertyName("incomplete_passes")] int Incomplete,
    [property: JsonPropertyName("unlifted_marker_count")] int Markers,
    [property: JsonPropertyName("compute_shaders_seen")] int Compute)
{
    public static int CountMarkers(string text) => Regex.Count(text, @"//[ \t]*UNLIFTED:");
    public bool Complete() => Total > 0 && Matched == Total && Incomplete == 0 && Markers == 0;
    public override string ToString() => $"total_shaders {Total}; dxbc_matched {Matched}; incomplete_passes {Incomplete}; unlifted_marker_count {Markers}; compute_shaders_seen {Compute}";
}

static class ShaderVerification
{
    internal sealed record Finding(string Code, string Severity, string Path, string Shader, string Detail);
    internal sealed record Report(int SchemaVersion, int Shaders, int MatchedDxbc, int IncompletePasses, bool ForwardPlus, Finding[] Items, int MatchedGroups, ShaderCoverage Coverage);
    delegate void AddFinding(string code, string detail, string severity = "HIGH");

    static readonly Regex GlobalKeyword = new("""
        ^(?:UNITY_|SHADER_API_|_MAIN_LIGHT_SHADOWS|_ADDITIONAL_LIGHTS|_ADDITIONAL_LIGHT_SHADOWS|FOG_|DIRLIGHTMAP_|
            _SHADOWS_SOFT|_REFLECTION_PROBE_|_DBUFFER_MRT|_?PROBE_VOLUMES_|_LIGHT_COOKIES$|_LIGHT_LAYERS$|
            _CLUSTER_LIGHT_LOOP$|_FORWARD_PLUS$|_SCREEN_SPACE_OCCLUSION$|_WRITE_RENDERING_LAYERS$|
            _RENDER_PASS_ENABLED$|_MIXED_LIGHTING_SUBTRACTIVE$)
        """, RegexOptions.IgnorePatternWhitespace);
    static readonly Regex BufferRead = new(@"\b(\w+)\s*(?:\[|\.\s*Load\d?\s*\()");
    static readonly Regex HalfContrast = new("""
        [\w\])]\s*-\s*0?\.50*[fhFH]?\s*\)+\s*\*\s*\(?\s*_?Contrast\b |
        \b_?Contrast\s*\*\s*\([^;{}]*?-\s*0?\.50*[fhFH]?\s*\) |
        \b(?<color>\w+(?:\.\w+)?)\s*-=\s*0?\.50*[fhFH]?\s*;\s*\k<color>\s*\*=\s*_?Contrast\b
        """, RegexOptions.IgnorePatternWhitespace);
    static readonly Regex Premultiply = new("""
        \b\w*premult\w*\s*\( |
        (?:\.(?:rgb|xyz)|\brgb)\s*\*=?\s*(?:\w+\.[aw]|alpha|a)\b |
        (?:\.[aw]|\balpha|\ba)\s*\*\s*(?:\w+\.(?:rgb|xyz)|rgb)\b
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);

    public static int Run(string project, string? dxbc, string? json, string? tsv, bool strict, bool checkConstants, bool requireCoverage = false)
    {
        project = AssetPaths.DirectoryInput(project);
        if (dxbc != null) dxbc = AssetPaths.Resolve(dxbc);
        HashSet<string> outputs = new(StringComparer.OrdinalIgnoreCase);
        string? Output(string? path)
        {
            if (path == null) return null;
            string full = AssetPaths.Resolve(path);
            if (!outputs.Add(full.Normalize()) || AssetPaths.Contains(project, full) || dxbc != null && AssetPaths.Contains(dxbc, full))
                throw new InvalidDataException("Write distinct reports outside the project and DXBC input.");
            return full;
        }
        json = Output(json);
        tsv = Output(tsv);
        var report = Check(project, dxbc, checkConstants, strict);
        if (json != null)
        {
            using var file = File.Create(json);
            JsonSerializer.Serialize(file, report, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });
        }
        if (tsv != null)
        {
            using var writer = File.CreateText(tsv);
            writer.WriteLine("code\tseverity\tpath\tshader\tdetail");
            static string Cell(string value) => value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
            foreach (var item in report.Items)
                writer.WriteLine($"{item.Code}\t{item.Severity}\t{Cell(item.Path)}\t{Cell(item.Shader)}\t{Cell(item.Detail)}");
        }
        Console.WriteLine($"Shaders: {report.Shaders}. DXBC matches: {report.MatchedDxbc}. Groups: {report.MatchedGroups}. Incomplete passes: {report.IncompletePasses}. Findings: {report.Items.Length}.");
        foreach (var item in report.Items) Console.WriteLine($"{item.Severity} {item.Code} {item.Path} ({item.Shader}): {item.Detail}");
        Console.WriteLine(report.Coverage);
        return requireCoverage && !report.Coverage.Complete() || report.Items.Any(item => strict || item.Severity == "HIGH") ? 2 : 0;
    }

    internal static Report Check(string project, string? dxbc, bool checkConstants = false, bool strict = false)
    {
        if (checkConstants && dxbc == null) throw new InvalidDataException("Supply --dxbc with --check-constants.");
        string assets = Path.Combine(project, "Assets");
        if (!Directory.Exists(assets) || new DirectoryInfo(assets).LinkTarget != null)
            throw new InvalidDataException("Supply a project with an Assets directory without links.");
        var files = AssetPaths.Entries(assets).Where(p => Path.GetExtension(p).ToLowerInvariant() is ".shader" or ".mat" or ".asset" or ".compute" or ".hlsl" or ".cginc" or ".hlsli" ||
            p.EndsWith(".shader.meta", StringComparison.OrdinalIgnoreCase))
            .Where(File.Exists).ToHashSet(StringComparer.Ordinal);
        IEnumerable<string> Files(string suffix) => files.Where(p => p.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        bool forwardPlus = Files(".asset").Any(ForwardPlus);
        var originals = dxbc == null ? [] : ShaderEvidence.Read(dxbc);
        var byGuid = originals.ToLookup(s => s.Guid, StringComparer.OrdinalIgnoreCase);
        var byName = originals.ToLookup(s => s.Name, StringComparer.Ordinal);
        var shaders = Files(".shader").Select(path => ShaderAudit.ReadShader(path, files)).Where(s => s.Name != null && s.BodyText.Length > 0).ToArray();
        var names = shaders.ToLookup(s => s.Name);
        var guids = shaders.ToLookup(s => s.Guid, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<string>> keywords = new(StringComparer.OrdinalIgnoreCase);
        List<Finding> findings = [];
        int matched = 0, groups = 0, incomplete = 0, incompleteCoverage = 0;
        ShaderSource reader = new(project);
        string Relative(string path) => Path.GetRelativePath(project, path).Replace(Path.DirectorySeparatorChar, '/');
        foreach (var shader in shaders)
        {
            string name = shader.Name!;
            bool uniqueGuid = shader.Guid.Length > 0 && guids[shader.Guid].Count() == 1;
            var matches = uniqueGuid && byGuid.Contains(shader.Guid) ? byGuid[shader.Guid] : [];
            var candidates = names[name].Count() == 1 && matches.All(s => s.Name == name) ? byName[name] : matches;
            var records = candidates.Where(s => s.Programs.Any(p => p.Model.Split('_')[0] is "ps" or "vs" or "gs" or "hs" or "ds")).ToArray();
            if (records.Length > 1) records = [.. records.DistinctBy(ProgramSet)];
            var variants = records.Select(s => ShaderEvidence.Collect(s, checkConstants)).ToArray();
            if (variants.Length > 0) matched++;
            groups += variants.Length;
            var passes = reader.Read(shader, variants.Any(v => v.NoVertexColor), checkConstants && variants.Length > 0).ToArray();
            int unresolved = passes.Count(p => !p.Complete);
            incomplete += unresolved;
            bool usePass = Regex.IsMatch(shader.BodyText, @"\bUsePass\s+");
            bool missingDisassembly = records.Any(r => r.Programs.Any(p => p.Instructions is not { Count: > 0 }));
            incompleteCoverage += missingDisassembly ? passes.Length : unresolved;
            if (usePass || passes.Length == 0) incompleteCoverage++;
            for (int group = 0; group < Math.Max(1, variants.Length); group++)
            {
                var evidence = variants.ElementAtOrDefault(group);
                string prefix = variants.Length > 1 ? $"Group {group + 1}/{variants.Length}: " : "";
                void Add(string code, string detail, string severity) => findings.Add(new(code, severity, Relative(shader.Path), name,
                    code == "SHADER_PREMULTIPLY_ALPHA_MISSING" ? detail : prefix + detail));
                foreach (var (index, pass) in passes.Index())
                    CheckPass(pass, index, evidence, !usePass && passes.Length == 1, forwardPlus, Add);
                if (!usePass && evidence != null && passes.Length > 0) CheckResources(passes, evidence, Add, strict);
            }
            if (!usePass && uniqueGuid && passes.All(p => p.Complete)) keywords[shader.Guid] = passes.SelectMany(p => p.Keywords).ToHashSet();
        }
        foreach (string path in Files(".mat"))
        {
            string text = UnityAssetAudit.WithoutComments(File.ReadAllText(path));
            foreach (string doc in Regex.Split(text, @"(?m)(?=^--- !u!)"))
            {
                string reference = Regex.Match(doc, @"(?m)^[ \t]*m_Shader:\s*\{([^}]*)\}").Groups[1].Value;
                if (Regex.IsMatch(reference, @"\bfileID:\s*0+\b")) continue;
                string guid = Regex.Match(reference, @"\bguid:\s*([0-9a-fA-F]{32})\b").Groups[1].Value;
                if (!keywords.TryGetValue(guid, out var declared)) continue;
                foreach (string word in ValidKeywords(doc).Except(declared))
                    if (!ShaderAudit.BuiltInKeywords.Contains(word) && !GlobalKeyword.IsMatch(word))
                        findings.Add(new("SHADER_UNDECLARED_MATERIAL_KEYWORD", "MEDIUM", Relative(path), guids[guid].Single().Name!, $"No shader variant declares {word}."));
            }
        }
        int compute = Files(".compute").Count();
        int total = Files(".shader").Count() + compute;
        int markers = files.Where(path => Path.GetExtension(path).ToLowerInvariant() is ".shader" or ".compute" or ".hlsl" or ".cginc" or ".hlsli")
            .Sum(path => ShaderCoverage.CountMarkers(File.ReadAllText(path)));
        var coverage = new ShaderCoverage(total, matched, incompleteCoverage, markers, compute);
        return new(1, shaders.Length, matched, incomplete, forwardPlus, [.. findings.Distinct().OrderBy(f => f.Code, StringComparer.Ordinal)
            .ThenBy(f => f.Path, StringComparer.Ordinal).ThenBy(f => f.Shader, StringComparer.Ordinal).ThenBy(f => f.Detail, StringComparer.Ordinal)], groups, coverage);
    }

    static string ProgramSet(ShaderInspection.Shader shader)
    {
        return string.Join('\n', shader.Programs.Select(p => JsonSerializer.Serialize(p with
        {
            Block = 0, Offset = 0, Keywords = p.Keywords?.Order(StringComparer.Ordinal).ToArray()
        })).Distinct().Order(StringComparer.Ordinal));
    }

    static bool CheckDiscard(ShaderSourcePass pass, string label, ShaderEvidence evidence, AddFinding add)
    {
        // The inspection format has no program-to-pass index.
        if (evidence.Passes.Length > 1) return false;
        if (evidence.Passes is [var original])
        {
            string? mode = original.Tags?.FirstOrDefault(t => t.Key.Equals("LightMode", StringComparison.OrdinalIgnoreCase)).Value;
            if (!string.IsNullOrEmpty(mode) && !mode.Equals(pass.LightMode, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(original.Name) && pass.Name.Length > 0 && !original.Name.Equals(pass.Name, StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrEmpty(mode) && pass.Forward == Regex.IsMatch(original.Name ?? "", @"(?i)depth|shadow|meta|motionvectors|gbuffer")) return false;
        }
        static bool? Discard(ShaderProgram program)
        {
            if (program.Instructions is not { Count: > 0 } lines) return null;
            if (lines.Any(line => Regex.IsMatch(line, @"^\s*discard_(?:nz|z)\b"))) return true;
            return lines.Any(line => Regex.IsMatch(line, @"^\s*(?:0x|$)")) ? null : false;
        }
        bool covered = false;
        foreach (var group in evidence.Pixels.GroupBy(p => p.Keywords == null ? null : string.Join(' ', p.Keywords.Order(StringComparer.Ordinal))))
        {
            if (group.Select(Discard).Distinct().ToArray() is not [bool expected] ||
                pass.Discards(group.First().Keywords) is not bool actual) continue;
            covered = true;
            if (expected == actual) continue;
            string variant = group.Key switch { null => "", "" => " (no keywords)", _ => $" ({group.Key})" };
            if (expected) add("SHADER_MISSING_DISCARD", $"{label}{variant}: pixel DXBC discards, but the fragment has no clip or discard.");
            else add("SHADER_EXTRA_DISCARD", $"{label}{variant}: the fragment clips or discards, but pixel DXBC has no discard.");
        }
        return covered;
    }

    static void CheckPass(ShaderSourcePass pass, int index, ShaderEvidence? evidence, bool singlePass, bool forwardPlus, AddFinding add)
    {
        string label = $"Pass {index + 1} {pass.Name} {pass.LightMode}".TrimEnd();
        if (pass.UsesVertexColor && evidence?.NoVertexColor == true)
            add("SHADER_VERTEX_INPUT_MISMATCH", $"{label}: the pass consumes vertex COLOR, but no DXBC vs_5_0 input signature reads COLOR.");
        bool pixelEvidence = evidence?.Pixels.Any(p => p.Instructions is { Count: > 0 }) == true;
        bool coveredDiscard = singlePass && pixelEvidence && CheckDiscard(pass, label, evidence!, add);
        if (!pass.Pixel.Available) return;
        string fragment = pass.Pixel.Code;
        if (evidence?.LinearMidpoint == true && !Regex.IsMatch(fragment, @"(?<![\w.])0?\.217637640*[fhFH]?\b") &&
            HalfContrast.IsMatch(fragment))
            add("SHADER_LINEAR_CONTRAST_MIDPOINT", $"{label}: contrast subtracts 0.5. Pixel DXBC uses the linear midpoint 0.21763764.");
        bool cutout = Regex.IsMatch(pass.Queue, @"(?i)^AlphaTest(?:[+-]\d+)?$") && pass.Blend.ToUpperInvariant() is "" or "ONE ZERO" or "OFF";
        if (!coveredDiscard && pass.Forward && cutout && !Regex.IsMatch(fragment, @"\b(?:(?:clip|AlphaDiscard)\s*\(|discard\b)"))
            add("SHADER_MISSING_DISCARD", $"{label}: no clip or discard for opaque AlphaTest.");
        if (pass.Blend.Equals("One OneMinusSrcAlpha", StringComparison.OrdinalIgnoreCase) && !Premultiply.IsMatch(fragment) &&
            !Regex.IsMatch(fragment, @"\breturn\s+(?:half|fixed|float)4\([^;]*,\s*1(?:\.0*)?[fh]?\s*\)\s*;"))
            add("SHADER_PREMULTIPLY_ALPHA_MISSING", $"{label}: no RGB by alpha multiply. DXBC: {evidence?.Alpha ?? "unknown"}.", "MEDIUM");
        if (!forwardPlus || !Regex.IsMatch(pass.LightMode, @"(?i)^UniversalForward(?:Only)?$")) return;
        bool lights = Regex.IsMatch(fragment, @"\bGetAdditionalLight(?:sCount)?\s*\(");
        bool missingLoop = lights && (!pass.ClusterVariant || !Regex.IsMatch(fragment, @"\bLIGHT_LOOP_BEGIN\s*\("));
        bool missingVariant = evidence?.AdditionalLights == true && !pass.Keywords.Any(k => k is "_ADDITIONAL_LIGHTS" or "_ADDITIONAL_LIGHTS_VERTEX");
        if (missingLoop || missingVariant)
            add("SHADER_MISSING_FORWARD_PLUS", $"{label}: check {(missingLoop ? "_CLUSTER_LIGHT_LOOP and LIGHT_LOOP_BEGIN" : "_ADDITIONAL_LIGHTS variants")}.");
    }

    static void CheckResources(ShaderSourcePass[] passes, ShaderEvidence evidence, AddFinding add, bool strict)
    {
        // DXBC has stage information but no pass index. Require coverage across passes.
        List<ShaderResources> resources = [];
        bool inputs = passes.All(p => p.Inputs.Available);
        if (inputs) resources.Add(evidence.Inputs);
        if (passes.All(p => p.Pixel.Available)) resources.Add(evidence.Pixel);
        if (passes.All(p => p.Tessellation.Available)) resources.Add(evidence.Tessellation);
        if (resources.Count == 0) return;
        var stages = passes.SelectMany(p => new[] { p.Pixel, p.Inputs, p.Tessellation }).Where(s => s.Available).ToArray();
        var code = stages.Select(s => s.Code).ToArray();
        var sampled = stages.SelectMany(s => s.Sampled);
        foreach (string texture in resources.SelectMany(r => r.Textures).Except(sampled))
            add("SHADER_UNUSED_DXBC_TEXTURE", $"No sample or load of {texture}.");
        if (resources.Any(r => r.Uniforms.Count > 0))
        {
            var referenced = code.SelectMany(body => ShaderSource.Identifier.Matches(body)).Select(m => m.Value);
            foreach (string uniform in resources.SelectMany(r => r.Uniforms).Except(referenced))
                add("SHADER_UNUSED_DXBC_UNIFORM", $"No reachable reference to DXBC uniform {uniform}.");
        }
        if (resources.Any(r => r.Constants.Count > 0))
            foreach (var value in ShaderConstants.Missing(resources.SelectMany(r => r.Constants), code))
                add("SHADER_CONST_MISMATCH", FormattableString.Invariant($"No reachable literal matches DXBC constant {value:R}."), strict ? "HIGH" : "MEDIUM");
        if (!inputs) return;
        var read = passes.SelectMany(p => BufferRead.Matches(p.Inputs.Code)).Select(m => m.Groups[1].Value);
        foreach (string buffer in evidence.Buffers.Except(read))
            add("SHADER_VFX_BUFFER_MISSING", $"No vertex or geometry read of {buffer}.");
    }

    static bool ForwardPlus(string path)
    {
        using var reader = File.OpenText(path);
        if (reader.Peek() is not ('%' or '-' or 'M' or 'U' or ' ' or 'm')) return false;
        bool renderer = false, clustered = false;
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("--- !u!", StringComparison.Ordinal)) renderer = clustered = false;
            if (!line.Contains(':') || line.Length > 1024) continue;
            string field = line.Split('#', 2)[0].Trim();
            renderer |= field.Contains("UniversalRendererData", StringComparison.Ordinal) ||
                field.StartsWith("m_RendererFeatures:", StringComparison.Ordinal) || field.StartsWith("m_RendererFeatureMap:", StringComparison.Ordinal) ||
                field.Contains("de640fe3d0db1804a85f9fc8f5cadab6", StringComparison.Ordinal);
            clustered |= field.StartsWith("m_RenderingMode:", StringComparison.Ordinal) && field["m_RenderingMode:".Length..].Trim() == "2";
            if (renderer && clustered) return true;
        }
        return false;
    }

    static IEnumerable<string> ValidKeywords(string doc)
    {
        var field = Regex.Match(doc, @"(?m)^[ \t]*m_ValidKeywords:[ \t]*(\[[^\]]*\]|(?:\r?\n[ \t]*-[ \t]+[^\r\n]*)*)");
        return Regex.Matches(field.Groups[1].Value, @"\b[A-Za-z_]\w*\b").Select(m => m.Value);
    }
}

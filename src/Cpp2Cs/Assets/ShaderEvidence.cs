using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed record ShaderEvidence(bool Discard, bool AdditionalLights, string Alpha, HashSet<string> Textures, HashSet<string> Buffers)
{
    sealed record Report(ShaderInspection.Shader[] Shaders);
    static readonly Regex EngineResource = new(@"^(?:unity_|UnityPer|_Camera|_MainLight|_AdditionalLight|_AdditionalShadow|hlslcc_|_ScreenParams|_ScreenSpace|_ReflectionProbe|_ShadowMap|_Lightmap|_ForwardPlus|_ZBin|_TileList|_DBuffer|_GBuffer|_Cluster|_ProbeVolume)");
    static readonly Regex Light = new(@"^_?AdditionalLights?(?:$|Count|Buffer|Indices|Position|Color|Attenuation|SpotDir|Occlusion|LayerMasks|Shadow)");
    static readonly Regex ReadSlot = new(@"^(?:sample(?:_[cldb]\w*)?|gather4\w*|ld(?:_ms)?)(?:_offset\([^)]*\))?\s+.*?\bt(\d+)\b");

    public static ShaderInspection.Shader[] Read(string path)
    {
        using var file = File.OpenRead(path);
        var report = JsonSerializer.Deserialize<Report>(file, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        if (report?.Shaders is not { Length: > 0 } shaders || shaders.Any(Invalid))
            throw new InvalidDataException("Supply JSON from inspect-shaders --disasm.");
        return shaders;
    }

    static bool Invalid(ShaderInspection.Shader shader) =>
        shader == null || shader.Programs == null ||
        shader.SubShaders?.Any(s => s?.Passes == null || s.Passes.Any(p => p == null)) == true ||
        shader.Programs.Any(p => p == null || string.IsNullOrEmpty(p.Model) ||
            p.Bindings?.Any(b => b == null || string.IsNullOrEmpty(b.Name) || string.IsNullOrEmpty(b.Kind) || b.BindPoint < 0 || b.Count < 0) == true ||
            p.Buffers?.Any(b => b?.Name == null || b.Variables?.Any(v => v?.Name == null) == true) == true ||
            p.Instructions?.Any(line => line == null) == true);

    public static ShaderEvidence Collect(ShaderInspection.Shader shader)
    {
        HashSet<string> textures = [], buffers = [];
        bool lights = false;
        List<bool> discards = [];
        HashSet<string> alpha = [];
        foreach (var program in shader.Programs)
        {
            string stage = program.Model.Split('_')[0];
            if (stage is not ("ps" or "vs" or "gs" or "hs" or "ds")) continue;
            var lines = program.Instructions;
            if (stage == "ps")
            {
                discards.Add(lines?.Any(line => Regex.IsMatch(line, @"^discard_(?:nz|z)\b")) == true);
                alpha.Add(AlphaOutput(lines));
            }
            lights |= program.Buffers?.Any(b => Light.IsMatch(b.Name) || b.Variables?.Any(v => Light.IsMatch(v.Name)) == true) == true;
            HashSet<int> sampled = [];
            if (lines != null)
                foreach (string line in lines)
                    if (int.TryParse(ReadSlot.Match(line).Groups[1].Value, out int slot)) sampled.Add(slot);
            foreach (var binding in program.Bindings ?? [])
            {
                string name = binding.Name;
                lights |= Light.IsMatch(name);
                if (EngineResource.IsMatch(name) || Light.IsMatch(name)) continue;
                if (stage is "vs" or "gs" && (binding.Kind is "structured" or "byte_address" or "uav_structured" or "uav_byte_address" ||
                    name is "attributeBuffer" or "deadListBuffer" or "indirectBuffer")) buffers.Add(name);
                else if (binding.Kind == "texture" && (lines is not { Count: > 0 } ||
                    sampled.Any(slot => slot >= binding.BindPoint && slot - binding.BindPoint < Math.Max(1, binding.Count)))) textures.Add(name);
            }
        }
        // Inspection does not map individual DXBC programs to ShaderLab passes.
        var passes = (shader.SubShaders ?? []).SelectMany(sub => sub.Passes).ToArray();
        bool onlyAuxiliary = passes.Length > 0 && passes.All(p => Regex.IsMatch(
            p.Tags?.FirstOrDefault(t => t.Key.Equals("LightMode", StringComparison.OrdinalIgnoreCase)).Value ?? p.Name ?? "",
            @"(?i)depth|shadow|meta|motionvectors|gbuffer"));
        bool covered = !onlyAuxiliary && discards.Count >= passes.Length;
        bool discard = covered && discards.Contains(true) && (passes.Length == 1 || discards.All(d => d));
        return new(discard, !onlyAuxiliary && lights, covered && alpha.Count == 1 ? alpha.Single() : "unknown", textures, buffers);
    }

    static string AlphaOutput(List<string>? lines)
    {
        if (lines == null) return "unknown";
        string? factor = null, alpha = null;
        bool direct = false;
        foreach (string line in lines)
        {
            if (line.StartsWith("dcl_", StringComparison.Ordinal)) continue;
            if (Regex.IsMatch(line, @"^(if_|loop|switch|0x)")) return "unknown";
            if (!Regex.IsMatch(line, @"^\w+ o0\b"))
            {
                var write = Regex.Match(line, @"^\w+ (r\d+)(?:\.([xyzw]+))?,");
                if (write.Success && (write.Groups[1].Value == factor || write.Groups[1].Value == alpha) &&
                    (!write.Groups[2].Success || write.Groups[2].Value.Contains('w'))) return "unknown";
                continue;
            }
            if (Regex.IsMatch(line, @"^sample\w* o0(?:\.xyzw)?,")) direct = true;
            else if (Regex.Match(line, @"^mul o0\.xyz, (?:[^,]+, )?([rv]\d+)\.w{1,4}(?:,|$)") is { Success: true } mul) factor = mul.Groups[1].Value;
            else if (Regex.Match(line, @"^mov o0\.w, ([rv]\d+)\.w+$") is { Success: true } mov) alpha = mov.Groups[1].Value;
            else return "unknown";
        }
        if (direct && factor == null && alpha == null) return "direct sample";
        return !direct && factor != null && factor == alpha ? "RGB multiplied by output alpha" : "unknown";
    }
}

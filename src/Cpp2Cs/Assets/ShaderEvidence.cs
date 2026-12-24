using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed record ShaderResources
{
    public HashSet<string> Textures { get; } = [];
    public HashSet<string> Uniforms { get; } = [];
    public HashSet<float> Constants { get; } = [];
}

sealed record ShaderEvidence(bool Discard, bool LinearMidpoint, bool AdditionalLights, string Alpha, ShaderResources Pixel, ShaderResources Inputs,
    ShaderResources Tessellation, HashSet<string> Buffers, bool NoVertexColor)
{
    sealed record Report(ShaderInspection.Shader[] Shaders);
    static readonly Regex EngineResource = new(@"^(?:unity_|UnityPer|_Camera|_Blit|MainLightShadows$|_MainLight|_AdditionalLight|_AdditionalShadow|hlslcc_|_ScreenParams|_ScreenSpace|_ReflectionProbe|_ShadowMap|_Lightmap|_ForwardPlus|_ZBin|_TileList|_DBuffer|_GBuffer|_Cluster|_ProbeVolume)");
    static readonly Regex EngineUniform = new("""
        ^(?:UNITY_|glstate_|CBUFFER_|_GlossyEnvironment|_ShaderGraph|_VFX|_TMP_|_Shapes_|_SSU_|_WorldSpaceLight|_LightColor|_ShadowBias|
            _CascadeShadowSplitSphere|_LightDirection|_LightPosition|_GlobalMipBias|_RTHandle|_ScreenSize|_ViewProjMatrix|_InvViewProjMatrix|VFX_|vfx_) |
        ^(?:_Time|_TimeParameters|_LastTimeParameters|_SinTime|_CosTime|_DeltaTime|_ProjectionParams|_ZBufferParams|
            _WorldSpaceCameraPos|_ScaledScreenParams|_OrthoParams|_FogColor|_FogParams|_AmbientColor|_AmbientSkyColor|
            _ShadowPancaking|_AmbientOcclusionParam|_SubtractiveShadowColor|_LightShadowData|_LightSplitsNear|_LightSplitsFar|
            _AmbientEquatorColor|_AmbientGroundColor|_Surface|_Blend|_Cull|_ZWrite|_ZWriteControl|_ZTest|
            _SrcBlend|_DstBlend|_SrcBlendAlpha|_DstBlendAlpha|_QueueOffset|_QueueControl|_ReceiveShadows|_AlphaClip|
            _AlphaToMask|_AlphaToMaskAvailable|_BlendModePreserveSpecular|nbMax|seed|deltaTime|systemSeed|totalTime|spawnCount|spawnIndex|
            particleIndex|deadCount|aliveCount|attributeBufferSize|maxParticleCount|systemBounds|systemTime|frameIndex)$ | _(?:ST|TexelSize|HDR)$
        """, RegexOptions.IgnorePatternWhitespace);
    static readonly Regex UniformType = new(@"^(?:bool|u?int|uint8|short|float|half|double|min(?:8|10|12|16)(?:float|u?int))(?:[1-4](?:x[1-4])?)?(?:\[\d+\])?$");
    static readonly Regex Light = new(@"^_?AdditionalLights?(?:$|Count|Buffer|Indices|Position|Color|Attenuation|SpotDir|Occlusion|LayerMasks|Shadow)");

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
            p.Inputs?.Any(i => i == null || string.IsNullOrEmpty(i.Name)) == true ||
            p.Outputs?.Any(i => i == null || string.IsNullOrEmpty(i.Name)) == true ||
            p.Keywords?.Any(k => k == null) == true ||
            p.Instructions?.Any(line => line == null) == true);

    public static ShaderEvidence Collect(ShaderInspection.Shader shader, bool checkConstants)
    {
        ShaderResources pixel = new(), inputs = new(), tessellation = new();
        HashSet<string> buffers = [];
        bool lights = false, linearMidpoint = false;
        List<bool> discards = [];
        HashSet<string> alpha = [];
        foreach (var program in shader.Programs)
        {
            string stage = program.Model.Split('_')[0];
            if (stage is not ("ps" or "vs" or "gs" or "hs" or "ds")) continue;
            var resources = stage switch { "ps" => pixel, "vs" or "gs" => inputs, _ => tessellation };
            var lines = program.Instructions;
            if (stage == "ps")
            {
                discards.Add(lines?.Any(line => Regex.IsMatch(line, @"^discard_(?:nz|z)\b")) == true);
                alpha.Add(AlphaOutput(lines));
                linearMidpoint |= lines?.Any(line => Regex.IsMatch(line, @"\bl\((?:[^()]*,)?\s*-?0\.21763764\s*[,)]")) == true;
            }
            foreach (var buffer in program.Buffers ?? [])
            {
                if (Light.IsMatch(buffer.Name) && (buffer.Variables?.Any(v => v.Used) == true ||
                    program.Bindings?.Any(b => b.Name == buffer.Name && b.Used != false) == true))
                    lights = true;
                foreach (var variable in buffer.Variables ?? [])
                {
                    string name = variable.Name;
                    if (!variable.Used) continue;
                    if (Light.IsMatch(name)) { lights = true; continue; }
                    if (EngineResource.IsMatch(name) || EngineUniform.IsMatch(name)) continue;
                    if (buffer.Name != "UnityPerMaterial" && EngineResource.IsMatch(buffer.Name)) continue;
                    if (variable.Type != null && !UniformType.IsMatch(variable.Type)) continue;
                    if (Regex.IsMatch(name, @"^[A-Za-z_]\w*$")) resources.Uniforms.Add(name);
                }
            }
            HashSet<int> sampled = [];
            if (lines != null)
                foreach (string line in lines)
                {
                    if (checkConstants) ShaderConstants.Collect(line, resources.Constants);
                    if (int.TryParse(ShaderDisassembly.TextureRead.Match(line).Groups[1].Value, out int slot)) sampled.Add(slot);
                }
            foreach (var binding in program.Bindings ?? [])
            {
                if (binding.Used == false) continue;
                string name = binding.Name;
                lights |= Light.IsMatch(name);
                if (EngineResource.IsMatch(name) || Light.IsMatch(name)) continue;
                if (stage is "vs" or "gs" && (binding.Kind is "structured" or "byte_address" or "uav_structured" or "uav_byte_address" ||
                    name is "attributeBuffer" or "deadListBuffer" or "indirectBuffer")) buffers.Add(name);
                else if (binding.Kind == "texture" && (lines is not { Count: > 0 } ||
                    sampled.Any(slot => slot >= binding.BindPoint && slot - binding.BindPoint < Math.Max(1, binding.Count)))) resources.Textures.Add(name);
            }
        }
        // Inspection does not map individual DXBC programs to ShaderLab passes.
        var passes = (shader.SubShaders ?? []).SelectMany(sub => sub.Passes).ToArray();
        bool onlyAuxiliary = passes.Length > 0 && passes.All(p => Regex.IsMatch(
            p.Tags?.FirstOrDefault(t => t.Key.Equals("LightMode", StringComparison.OrdinalIgnoreCase)).Value ?? p.Name ?? "",
            @"(?i)depth|shadow|meta|motionvectors|gbuffer"));
        bool covered = !onlyAuxiliary && discards.Count >= passes.Length;
        bool discard = covered && discards.Contains(true) && (passes.Length == 1 || discards.All(d => d));
        var vertices = shader.Programs.Where(p => p.Model == "vs_5_0").ToArray();
        // An empty list can mean the input signature was stripped.
        bool noVertexColor = vertices.Length > 0 && vertices.All(p => p.Inputs is { Count: > 0 } &&
            !p.Inputs.Any(i => Regex.IsMatch(i.Name, @"^(?i:COLOR)\d*$") && i.UsedMask != 0));
        return new(discard, linearMidpoint, !onlyAuxiliary && lights, covered && alpha.Count == 1 ? alpha.Single() : "unknown",
            pixel, inputs, tessellation, buffers, noVertexColor);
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

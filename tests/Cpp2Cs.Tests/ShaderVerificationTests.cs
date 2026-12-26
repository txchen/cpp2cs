using System.Text.Json;
using Cpp2Cs.Assets;
using Xunit;
using static Cpp2Cs.Tests.BinarySample;

namespace Cpp2Cs.Tests;

public sealed class ShaderVerificationTests : IDisposable
{
    const string Guid = "abcdef1234567890abcdef1234567890";
    const string Cutout = "Tags { \"QUEUE\"=\"AlphaTest+10\" \"RenderType\"=\"TransparentCutout\" }";
    const string Premult = "Blend One OneMinusSrcAlpha";
    const string Discard = "SHADER_MISSING_DISCARD";
    const string Forward = "SHADER_MISSING_FORWARD_PLUS";
    const string Alpha = "SHADER_PREMULTIPLY_ALPHA_MISSING";
    readonly string root = AssetPaths.Resolve(Directory.CreateTempSubdirectory().FullName);
    string Project => Path.Combine(root, "Project");
    string Dxbc => Path.Combine(root, "shaders.json");
    public void Dispose() => Directory.Delete(root, true);

    void Asset(string path, string text)
    {
        string file = Path.Combine(Project, "Assets", path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    void Shader(string fragment, string state = "", string header = "", string mode = "UniversalForward", string vertex = "return 0;",
        string properties = "")
    {
        Asset("Example.shader", $$"""
            Shader "ExampleCutout" {
                Properties { _Foo ("Texture", 2D) = "white" {} {{properties}} }
                SubShader {
                    {{state}}
                    Pass {
                        Tags { "LIGHTMODE"="{{mode}}" }
                        HLSLPROGRAM
                        #pragma vertex VS
                        #pragma fragment PS
                        {{header}}
                        float4 VS() : SV_Position { {{vertex}} }
                        half4 PS() : SV_Target { {{fragment}} }
                        ENDHLSL
                    }
                }
            }
            """);
        Asset("Example.shader.meta", "guid: " + Guid);
    }

    void Evidence(string model, ShaderBinding[] bindings, string[]? instructions = null, string name = "ExampleCutout", string guid = "")
    {
        ShaderProgram program = new(0, 0, model, [], [.. bindings], [], [], instructions?.ToList());
        ShaderInspection.Shader[] shaders = [new("Example.shader", name, guid, [], [], [], [program], [])];
        File.WriteAllText(Dxbc, JsonSerializer.Serialize(new { shaders }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    ShaderVerification.Report Check() => ShaderVerification.Check(Project, File.Exists(Dxbc) ? Dxbc : null);
    void Codes(params string[] expected) => Assert.Equal(expected, Check().Items.Select(i => i.Code));

    [Fact]
    public void EnforceCoverageOnlyOnRequest()
    {
        Shader("return 1;");
        Evidence("ps_5_0", [], ["ret"]);
        string[] args = ["verify-shaders", "--project", Project, "--dxbc", Dxbc];
        Assert.Equal(0, Program.Main([.. args, "--require-coverage"]));
        Asset("Helper.hlsl", "  // UNLIFTED: instruction");
        Assert.Equal(0, Program.Main(args));
        Assert.Equal(2, Program.Main([.. args, "--require-coverage"]));
        Asset("Kernel.compute", "#pragma kernel Main");
        Assert.Equal(new ShaderCoverage(2, 1, 0, 1, 1), Check().Coverage);
    }

    [Fact]
    public void ReportOnlyMissingDistinctiveConstantsAndPromoteInStrictMode()
    {
        Shader("return 1; /* 289.0 */", header: "float Unused() { return 2.4817283; }");
        Evidence("ps_5_0", [], ["mad r0.xy, v0.xy, l(289, 2.4817283, 289, 0), l(-289)"]);
        string path = Path.Combine(root, "report.json");
        int Run(params string[] flags) => Program.Main(["verify-shaders", "--project", Project, "--dxbc", Dxbc, "--json", path, .. flags]);
        ShaderVerification.Finding[] Items() => Reports.Load<ShaderVerification.Report>(path).Items;
        Assert.Equal(0, Run("--strict"));
        Assert.Empty(Items());
        Assert.Equal(0, Run("--check-constants"));
        var items = Items();
        Assert.Equal(2, items.Length);
        Assert.Contains(items, i => i.Detail.Contains("289"));
        Assert.Contains(items, i => i.Detail.Contains("2.4817283"));
        Assert.All(items, i => Assert.Equal(("SHADER_CONST_MISMATCH", "MEDIUM"), (i.Code, i.Severity)));
        Assert.Equal(2, Run("--check-constants", "--strict"));
        Assert.Equal(["HIGH", "HIGH"], Items().Select(i => i.Severity));
        Assert.Equal(1, Program.Main(["verify-shaders", "--project", Project, "--check-constants"]));
    }

    [Theory]
    [InlineData("289", "289.0f")]
    [InlineData("-2.4817283", "2.48")]
    [InlineData("3.063099", "-3.063099h")]
    [InlineData("0.45", "-.45")]
    [InlineData("0.21763764", "2.1764e-1F")]
    [InlineData("0.16666667", "1.0 / 6.0")]
    [InlineData("0.16666667", "c / 6")]
    [InlineData("0.05882353", "1.0 / 17.0")]
    [InlineData("-0.29411766", "-(1.0 + 2.0 * +2) / (20 - 3)")]
    [InlineData("9.424778", "3.0f * 3.14159265")]
    public void MatchReachableIncludeAndMacroLiterals(string dxbc, string expression)
    {
        Asset("Math.hlsl", $"#define SCALE ({expression})\nfloat Shade() {{ return SCALE; }}");
        Shader("return Shade();", header: "#include \"Math.hlsl\"");
        Evidence("ps_5_0", [], [$"mov r0.x, l({dxbc})"]);
        Assert.Empty(ShaderVerification.Check(Project, Dxbc, checkConstants: true).Items);
    }

    [Fact]
    public void DoNotFoldIntegerFractionsOrExpressionsAcrossUnknownOperands()
    {
        Shader("return float4(5 / 17, 5.0 / 0.0, 5.0 * gain + 17.0, 5.0 + 2.0 * 3.0);");
        Evidence("ps_5_0", [], ["mov r0, l(0.29411766, 22, 21, 85)"]);
        Assert.Equal(4, ShaderVerification.Check(Project, Dxbc, checkConstants: true).Items.Length);
    }

    [Theory]
    [InlineData("5.0 % 2.0", 1)]
    [InlineData("1.0 + 5.0 % 2.0", 6)]
    [InlineData("5.0 % 2.0 * 9.0", 18)]
    public void DoNotFoldAcrossModulo(string expression, float fabricated)
    {
        Assert.Equal(fabricated, Assert.Single(ShaderConstants.Missing([fabricated], [expression])));
    }

    [Fact]
    public void FoldOnlyReferencedGlobalArrayInitializers()
    {
        Shader("return Weights[i];", header: "static const float Weights[2] = {1.0 / 17.0, 9.0 / 17.0}; static const float Other[1] = {5.0 / 17.0};");
        Evidence("ps_5_0", [], ["mov r0, l(0.05882353, 0.5294118, 0.29411766)"]);
        var missing = Assert.Single(ShaderVerification.Check(Project, Dxbc, checkConstants: true).Items);
        Assert.Contains("0.29411766", missing.Detail);
    }

    [Fact]
    public void FollowOnlyReferencedGlobalConstants()
    {
        Asset("Weights.hlsl", "static const float Scale = 2.4817283; static const float Unused = 289;");
        Shader("return c * Scale;", header: "#include \"Weights.hlsl\"");
        Evidence("ps_5_0", [], ["mul r0, v0, l(289, 2.4817283)"]);
        var missing = Assert.Single(ShaderVerification.Check(Project, Dxbc, checkConstants: true).Items);
        Assert.Contains("289", missing.Detail);
    }

    [Fact]
    public void SkipCommonConstantsMasksAndNonfiniteValues()
    {
        Shader("return 0;");
        Evidence("ps_5_0", [], [
            "mov r0, l(-16, 7, 0.125, 0.75)", "mov r1, l(32, 128, 512, 1024)", "mov r2, l(100, 255, 360, 0.8)",
            "mov r3, l(0.0001, 1e-5, 5.9604645e-8, 0.01)", "mov r4, l(0.21260001, 0.7152, 0.0722, 0.33333334)",
            "mov r5, l(0.6666667, 3.1415927, 6.2831855, 0x7fffffff)", "mov r6, l(NaN, Infinity, -Infinity, 0.1)"
        ]);
        Assert.Empty(ShaderVerification.Check(Project, Dxbc, checkConstants: true).Items);
    }

    [Fact]
    public void RequireCompleteStageAndAnActualDivisor()
    {
        Shader("return 6.0 + 0.451;", vertex: "");
        Evidence("vs_5_0", [], ["mov r0, l(289)"]);
        Assert.Empty(ShaderVerification.Check(Project, Dxbc, checkConstants: true).Items);
        Evidence("ps_5_0", [], ["mov r0, l(0.16666667, 0.45)"]);
        var report = ShaderVerification.Check(Project, Dxbc, checkConstants: true);
        Assert.Equal(1, report.IncompletePasses);
        Assert.Equal(2, report.Items.Length);
    }

    [Theory]
    [InlineData("0.21763764", "return (c.rgb - .5) * _Contrast + .5;")]
    [InlineData("0.21763764", "c.rgb -= 0.5h; c.rgb *= _Contrast; return c.rgb + .5;")]
    [InlineData("-0.21763764", "return Contrast * (c - 0.5f) + 0.5f;")]
    public void RequireLinearContrastInReachablePixelCode(string literal, string expression)
    {
        Evidence("ps_5_0", [], [$"add r0.xyz, v0.xyzw, l(0, {literal}, 0, 0)"]);
        Shader("return Adjust(c);", header: $"float3 Adjust(float3 c) {{ {expression} }} float Unused() {{ return 0.21763764; }}");
        var finding = Assert.Single(Check().Items);
        Assert.Equal("SHADER_LINEAR_CONTRAST_MIDPOINT", finding.Code);
        Assert.Equal("HIGH", finding.Severity);
    }

    [Theory]
    [InlineData("ps", "0.5", "return (c - .5) * _Contrast + .5;")]
    [InlineData("ps", "0.217637641", "return (c - .5) * _Contrast + .5;")]
    [InlineData("vs", "0.21763764", "return (c - .5) * _Contrast + .5;")]
    [InlineData("ps", "0.21763764", "return (c - 0.21763764) * _Contrast + 0.21763764;")]
    [InlineData("ps", "0.21763764", "return (c - .5) * _Contrast + .21763764f;")]
    [InlineData("ps", "0.21763764", "return (c - .55) * _Contrast + .5;")]
    [InlineData("ps", "0.21763764", "return (c - .5) * _ContrastScale + .5;")]
    [InlineData("ps", "0.21763764", "float2 uv = i.uv - .5; return c * _Contrast;")]
    [InlineData("ps", "0.21763764", "return c; /* (c - .5) * Contrast */")]
    public void IgnoreUnrelatedMidpoints(string stage, string literal, string body)
    {
        Evidence(stage + "_5_0", [], [$"mov r0.x, l({literal})"]);
        Shader(body, vertex: "return (c - .5) * _Contrast + .5;");
        Codes();
    }

    [Fact]
    public void SkipIncompleteContrastFragment()
    {
        Evidence("ps_5_0", [], ["mov r0.x, l(-0.21763764)"]);
        Shader("return (c - .5) * _Contrast + .5;", header: "#include \"Missing.hlsl\"");
        Codes();
    }

    [Theory]
    [InlineData("DEPTH_ONLY")]
    [InlineData("SP_DepthOnly")]
    public void IsolatePassDefinesAcrossRecursiveIncludes(string macro)
    {
        Asset("Example.shader", $$"""
            Shader "ExampleCutout" {
                HLSLINCLUDE
                float4 Unused() { discard; return 0; }
                ENDHLSL
                SubShader { {{Cutout}} Blend One Zero ZWrite On Cull Back
                    Pass { Tags { "LightMode"="DepthOnly" }
                        HLSLPROGRAM
                        #define {{macro}} 1
                        #include "Shared/A.hlsl"
                        ENDHLSL
                    }
                    Pass { Tags { "LightMode"="UniversalForward" }
                        HLSLPROGRAM
                        #define FORWARD 1
                        #include "Assets/Shared/A.hlsl"
                        ENDHLSL
                    }
                }
            }
            """);
        Asset("Shared/A.hlsl", "#pragma fragment Main\n#include \"../B.cginc\"");
        Asset("B.cginc", $$"""
            #include "Shared/A.hlsl"
            half4 Main() : SV_Target {
                #if {{macro}}
                    clip(-1);
                #else
                    /* discard; */ return c;
                #endif
            }
            """);
        var item = Assert.Single(Check().Items);
        Assert.Equal(Discard, item.Code);
        Assert.Contains("UniversalForward", item.Detail);
        Asset("B.cginc", "#ifdef FORWARD\nvoid Mask() { clip(-1); }\n#endif\nhalf4 Main() { Mask(); return c; }");
        Codes();
    }

    [Fact]
    public void DoNotReachAnUnusedElseIfThroughAnEntryPointCondition()
    {
        Shader("if (c.a < 0) { return 0; } return c;", Cutout,
            "void Unused(bool cond) { if (cond) { return; } else if (!cond) { clip(-1); } }");
        Codes(Discard);
    }

    [Theory]
    [InlineData("#pragma surface surf Standard vertex:vert\nvoid surf() {}\nvoid vert() {}")]
    [InlineData("#include \"Packages/com.unity.render-pipelines.universal/ShaderLibrary/Example.hlsl\"")]
    public void DoNotInferMissingResourcesFromGeneratedOrUnavailableEntryPoints(string program)
    {
        Asset("Example.shader", $$"""
            Shader "ExampleCutout" {
                SubShader {
                    CGPROGRAM
                    {{program}}
                    ENDCG
                }
            }
            """);
        Evidence("vs_5_0", [new("_Foo", "texture", 0, 1, 4), new("attributeBuffer", "structured", 1, 1, 1)]);
        var report = Check();
        Assert.Equal(1, report.IncompletePasses);
        Assert.Empty(report.Items);
    }

    [Theory]
    [InlineData("_CLOUDS", "shader_feature")]
    [InlineData("CLOUDS", "multi_compile_local_fragment")]
    public void KeepLaterPassVariantsInSharedCodeWithoutDeclaringInactiveKeywords(string keyword, string pragma)
    {
        Asset("Example.shader", $$"""
            Shader "ExampleCutout" {
                HLSLINCLUDE
                half4 frag() : SV_Target {
                    #ifdef {{keyword}}
                        clip(c.a);
                    #endif
                    return c;
                }
                ENDHLSL
                SubShader { {{Cutout}}
                    Pass {
                        HLSLPROGRAM
                        #pragma fragment frag
                        #pragma {{pragma}} _ {{keyword}}
                        #if 0
                            #pragma shader_feature FILL_DISABLED
                        #endif
                        ENDHLSL
                    }
                }
            }
            """);
        Asset("Example.shader.meta", "guid: " + Guid);
        Asset("Example.mat", $"Material:\n  m_Shader: {{fileID: 4800000, guid: {Guid}}}\n  m_ValidKeywords: [{keyword}, FILL_DISABLED]");
        var item = Assert.Single(Check().Items);
        Assert.Equal("SHADER_UNDECLARED_MATERIAL_KEYWORD", item.Code);
        Assert.Contains("FILL_DISABLED", item.Detail);
    }

    [Theory]
    [InlineData("TEXTURE2D_ARGS(_BaseMap, sampler_BaseMap)")]
    [InlineData("UNITY_PASS_TEX2D(_BaseMap)")]
    public void RecognizeForwardedTextureAndUrpAlphaDiscard(string texture)
    {
        Evidence("ps_5_0", [new("_BaseMap", "texture", 0, 1, 4)]);
        Shader($"half4 c = SampleAlbedoAlpha(uv, {texture}); half alpha = c.a; AlphaDiscard(alpha, _Cutoff); return c;", Cutout);
        var report = Check();
        Assert.Equal(0, report.IncompletePasses);
        Assert.Empty(report.Items);
    }

    [Fact]
    public void IgnoreInactiveAndUncalledCodeAndRespectPassOverrides()
    {
        Shader("return 0;", Cutout, "#if 0\nvoid Clear() { discard; }\n#endif", vertex: "clip(-1); return 0;");
        Codes(Discard);
        Shader("discard; return 0;", Cutout);
        Codes();
        Shader("return 0;", Cutout + " Blend SrcAlpha OneMinusSrcAlpha");
        Codes();
        Shader("return 0;", Cutout, mode: "ShadowCaster");
        Codes();
    }

    [Theory]
    [InlineData(0x0304000d)]
    [InlineData(0x0300000d)]
    public void ConsumeActualInspectionDisassemblyAndWriteReports(int opcode)
    {
        byte[] code = Words(0x50, 6, opcode, 0x10000a, 0, 0x0100003e);
        byte[] data = [.. "DXBC"u8, .. new byte[16], .. Words(1, 44 + code.Length, 1, 36), .. "SHEX"u8, .. Words(code.Length), .. code];
        byte[] block = [0xf0, (byte)(data.Length - 15), .. data];
        string yaml = Path.Combine(root, "Example.shader");
        File.WriteAllText(yaml, $$"""
            Shader:
              m_Name: ExampleCutout
              platforms: [4]
              offsets: [0]
              compressedLengths: [{{block.Length}}]
              decompressedLengths: [{{data.Length}}]
              compressedBlob: {{Convert.ToHexString(block)}}
            """);
        Assert.Equal(0, Program.Main(["inspect-shaders", "--in", yaml, "--disasm", "--out", Dxbc]));
        Shader("return 0;");
        string json = Path.Combine(root, "result.json"), tsv = Path.Combine(root, "result.tsv");
        string[] args = ["verify-shaders", "--project", Project, "--dxbc", Dxbc, "--json", json, "--tsv", tsv];
        Assert.Equal(2, Program.Main(args));
        using var report = JsonDocument.Parse(File.ReadAllBytes(json));
        var item = Assert.Single(report.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(Discard, item.GetProperty("code").GetString());
        Assert.Equal("HIGH", item.GetProperty("severity").GetString());
        Assert.StartsWith(Discard + "\tHIGH\tAssets/Example.shader\tExampleCutout\t", File.ReadAllLines(tsv)[1]);
        Shader("clip(c.a); return c;");
        Assert.Equal(0, Program.Main(args));
    }

    [Theory]
    [InlineData("vs_5_0", "structured", "attributeBuffer", "attributeBuffer[0]")]
    [InlineData("gs_5_0", "byte_address", "indirectBuffer", "indirectBuffer.Load4(0)")]
    [InlineData("vs_5_0", "structured", "points", "points[0]")]
    public void RequireVfxReadsRatherThanDeclarations(string model, string kind, string name, string read)
    {
        Evidence(model, [new(name, kind, 0, 1, 1)], name: "ExampleVfxQuad", guid: Guid.ToUpperInvariant());
        string header = $"StructuredBuffer<float4> {name};\nfloat4 Unused() {{ return {read}; }}";
        Shader("return 0;", header: header);
        Codes("SHADER_VFX_BUFFER_MISSING");
        Shader("return 0;", header: header, vertex: $"return {read};");
        Codes();
    }

    [Theory]
    [InlineData("tex2D(_Foo, uv)")]
    [InlineData("SAMPLE_TEXTURE2D(_Foo, sampler_Foo, uv)")]
    [InlineData("_Foo.SampleLevel(s, uv, 0)")]
    [InlineData("_Foo.Load(pos)")]
    public void RequireSampledTextureByExactNameAndBoundSlot(string sample)
    {
        Evidence("ps_5_0", [new("_Foo", "texture", 3, 1, 4), new("_CameraDepthTexture", "texture", 0, 1, 4), new("_Unused", "texture", 1, 1, 4)],
            ["sample r0.xyzw, v0.xyzw, t3.xyzw, s0", "ld r1.xyzw, r2.xyzw, t0.xyzw", "dcl_resource_texture2d t1"]);
        Shader("return tex2D(_FooExtra, uv);", header: "TEXTURE2D(_Foo); // tex2D(_Foo, uv)");
        Assert.Contains("_Foo", Assert.Single(Check().Items).Detail);
        Shader("return Fetch();", header: $"half4 Fetch() {{ return {sample}; }}");
        Codes();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoverOnlyReadUnityShaderParametersWithoutReflection(bool disasm)
    {
        byte[] code = Words(0x10050, 34,
            0x04000059, 0x208000, 2, 5,
            0x06000036, 0x1000f2, 0, 0x208e46, 2, 1,
            0x09000045, 0x1000f2, 1, 0x101e46, 0, 0x107e46, 3, 0x106000, 0,
            0x090000a7, 0x1000f2, 2, 0x10000a, 1, 0x4001, 0, 0x107e46, 4,
            0x030000a1, 0x107000, 6, 0x0100003e);
        byte[] data = [.. "DXBC"u8, .. new byte[16], .. Words(1, 44 + code.Length, 1, 36), .. "SHEX"u8, .. Words(code.Length), .. code];
        byte[] block = [0xf0, (byte)(data.Length - 15), .. data];
        string yaml = Path.Combine(root, "ExampleWind.shader");
        File.WriteAllText(yaml, $$"""
            Shader:
              m_ParsedForm:
                m_SubShaders:
                - m_Passes:
                  - m_NameIndices:
                      UnityPerMaterial: 0
                      _ExampleWind: 1
                      _Padding: 2
                      _ExampleWater: 3
                      _ExamplePoints: 4
                      _UnusedBuffer: 5
                      _UnusedMap: 6
                    progVertex:
                      m_SubPrograms:
                      - m_BlobIndex: 0
                        m_GpuProgramType: 16
                        m_Parameters:
                          m_ConstantBufferBindings:
                          - m_NameIndex: 0
                            m_BindIndex: 2
                          m_TextureParams:
                          - m_NameIndex: 3
                            m_Index: 3
                            m_Dim: 2
                          - m_NameIndex: 6
                            m_Index: 13
                          m_BufferParams:
                          - m_NameIndex: 4
                            m_Index: 4
                          - m_NameIndex: 5
                            m_Index: 6
                      m_CommonParameters:
                        m_ConstantBuffers:
                        - serializedVersion: 2
                          m_NameIndex: 0
                          m_VectorParams:
                          - m_NameIndex: 1
                            m_Index: 16
                            m_Dim: 4
                          - m_NameIndex: 2
                            m_Index: 80
                            m_Dim: 4
                          m_Size: 96
                m_Name: ExampleCutout
              platforms: [4]
              offsets: [0]
              compressedLengths: [{{block.Length}}]
              decompressedLengths: [{{data.Length}}]
              compressedBlob: {{Convert.ToHexString(block)}}
            """);
        ShaderInspection.Run(yaml, null, disasm, Dxbc);
        var program = Assert.Single(Assert.Single(ShaderEvidence.Read(Dxbc)).Programs);
        var buffer = Assert.Single(program.Buffers);
        Assert.Equal("UnityPerMaterial", buffer.Name);
        Assert.Equal([new ShaderVariable("_ExampleWind", 16, 16, "float4", disasm),
            new ShaderVariable("_Padding", 80, 16, "float4", false)], buffer.Variables);
        Assert.Equal(5, program.Bindings.Count);
        Shader("return 0;");
        if (disasm)
        {
            var items = Check().Items;
            Assert.Equal(["SHADER_UNUSED_DXBC_TEXTURE", "SHADER_UNUSED_DXBC_UNIFORM", "SHADER_VFX_BUFFER_MISSING"], items.Select(i => i.Code));
            Assert.Contains("_ExampleWind", items[1].Detail);
            Shader("return tex2D(_ExampleWater, uv);", vertex: "return _ExampleWind * _ExamplePoints[0];");
        }
        Codes();
    }

    [Fact]
    public void RequireUsedUniformsInReachableBodiesAcrossStages()
    {
        File.WriteAllText(Dxbc, """
            {"shaders":[{"name":"ExampleCutout","programs":[
              {"model":"vs_5_0","buffers":[
                {"name":"$Globals","variables":[{"name":"_GlobalWindScale","type":"float","used":true}]},
                {"name":"UnityPerMaterial","variables":[{"name":"_MinWind","type":"float4","used":true},
                  {"name":"_Padding","type":"float","used":false}]}]},
              {"model":"ps_5_0","buffers":[{"name":"$Globals","variables":[
                {"name":"_GlobalWindScale","type":"float","used":true},{"name":"_Freq","type":"float"}]}]},
              {"model":"cs_5_0","buffers":[{"name":"$Globals","variables":[{"name":"_Compute","used":true}]}]}
            ]}]}
            """);
        const string header = """
            CBUFFER_START(UnityPerMaterial)
                float4 _MinWind;
            CBUFFER_END
            float _GlobalWindScale;
            #define SCALE _GlobalWindScale
            float Wind() { return SCALE; }
            float Unused() { return _MinWind.x; }
            """;
        Shader("return _MinWindExtra; // _MinWind\n", header: header, vertex: "\n#if 0\nreturn Wind();\n#endif\nreturn 0;",
            properties: "_MinWind (\"Minimum\", Vector) = (0,0,0,0)");
        var items = Check().Items;
        Assert.Equal(2, items.Length);
        Assert.All(items, item =>
        {
            Assert.Equal("HIGH", item.Severity);
            Assert.Equal("SHADER_UNUSED_DXBC_UNIFORM", item.Code);
        });
        Assert.Contains("_GlobalWindScale", items[0].Detail);
        Assert.Contains("_MinWind", items[1].Detail);
        Shader("return _MinWind;", header: header, vertex: "return Wind();");
        Codes();
        Shader("return 0;", header: "#include \"Missing.hlsl\"");
        Codes();
    }

    [Fact]
    public void ExcludeEngineUniformsAndVfxStateWithoutIgnoringCustomGlobals()
    {
        string[] names = ["unity_ObjectToWorld", "UNITY_MATRIX_VP", "glstate_light", "_Time", "_SinTime", "_CosTime", "_DeltaTime",
            "_ScreenParams", "_ScaledScreenParams", "_ProjectionParams", "_ZBufferParams", "_WorldSpaceCameraPos", "_MainLightColor",
            "_CascadeShadowSplitSpheres0", "_CascadeShadowSplitSpheres1", "_CascadeShadowSplitSpheres2", "_CascadeShadowSplitSpheres3",
            "_CascadeShadowSplitSphereRadii", "_ShadowPancaking", "_AmbientOcclusionParam", "_SubtractiveShadowColor",
            "_LightShadowData", "_LightSplitsNear", "_LightSplitsFar",
            "_TimeParameters", "_AlphaToMaskAvailable", "_ShaderGraphTime", "_VFX_State", "_TMP_Settings", "_Shapes_Params", "_SSU_Time",
            "_AdditionalLightsCount", "_GlossyEnvironmentColor", "_CameraDepthTexture", "_BlitScaleBias", "_Surface", "_Blend", "_Cull",
            "_ZWrite", "_SrcBlend", "_DstBlend", "_QueueOffset", "_ReceiveShadows", "_MainTex_ST", "_MainTex_TexelSize", "_Sky_HDR",
            "hlslcc_mtx4x4unity_ObjectToWorld", "CBUFFER_TEST", "nbMax", "seed", "deltaTime", "systemSeed", "_GlobalWindScale"];
        var variables = names.Select(name => new { name, used = true, type = "float" });
        object[] buffers = [
            new { name = "$Globals", variables },
            new { name = "MainLightShadows", variables = new[] { new { name = "_ShadowFilterWeights", used = true, type = "float4" } } }
        ];
        Programs(new { model = "vs_5_0", buffers });
        Shader("return 0;");
        var item = Assert.Single(Check().Items);
        Assert.Equal("SHADER_UNUSED_DXBC_UNIFORM", item.Code);
        Assert.Contains("_GlobalWindScale", item.Detail);
    }

    void Programs(params object[] programs)
    {
        File.WriteAllText(Dxbc, JsonSerializer.Serialize(new { shaders = new[] { new { name = "ExampleCutout", programs } } },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    static object VertexProgram(int colorMask) => new
    {
        model = "vs_5_0",
        inputs = new[] { new { name = "POSITION", mask = 15, usedMask = 7 }, new { name = "COLOR", mask = 15, usedMask = colorMask } }
    };

    void Vertex(string body, string header = "", string semantic = "COLOR0")
    {
        Asset("Example.shader", $$"""
            Shader "ExampleCutout" { SubShader { Pass {
                HLSLPROGRAM
                #pragma vertex Vert
                #pragma fragment Frag
                struct Attributes { float4 position : POSITION; float4 color : {{semantic}}; };
                {{header}}
                float4 Vert(Attributes v) : SV_POSITION { {{body}} }
                half4 Frag() : SV_Target { return 1; }
                ENDHLSL
            } } }
            """);
    }

    [Fact]
    public void RequireUnusedColorAcrossAllVertexSignatures()
    {
        Vertex("v.position.x += _Freq * v.color.r; return v.position;");
        Programs(VertexProgram(0));
        var item = Assert.Single(Check().Items);
        Assert.Equal("SHADER_VERTEX_INPUT_MISMATCH", item.Code);
        Assert.Equal("HIGH", item.Severity);
        Assert.Contains("COLOR", item.Detail);
        Programs(VertexProgram(0), VertexProgram(8));
        Codes();
        Programs(VertexProgram(0), new { model = "vs_5_0", inputs = Array.Empty<object>() });
        Codes();
        Programs(new { model = "vs_5_0", inputs = new[] { new { name = "COLOR", mask = 15 } } });
        Codes();
        Programs(new { model = "ps_5_0", inputs = new[] { new { name = "TEXCOORD", usedMask = 3 } } });
        Codes();
    }

    [Fact]
    public void BindTheInputSemanticAndFollowItsValueThroughHelpers()
    {
        Programs(new { model = "vs_5_0", inputs = new[] { new { name = "POSITION", usedMask = 7 } } });
        const string header = """
            float Mask(Attributes input) { return saturate(input.color.r); }
            float4 Unused(Attributes input) { return input.color; }
            """;
        const string body = "float sway = Mask(v); return v.position * sway;";
        Vertex(body, header, "COLOR");
        Codes("SHADER_VERTEX_INPUT_MISMATCH");
        Vertex(body, header, "TEXCOORD0");
        Codes();
        Vertex("return v.position * light.color.r;", header);
        Codes();
        Vertex("return v.position * v.color.a;", "#include \"Missing.hlsl\"");
        Codes();
    }

    [Fact]
    public void OnlyReportDefiniteReadsThroughLocalDisplacement()
    {
        Programs(VertexProgram(0));
        const string body = """

            float4 pos = v.position;
            #if defined(_VERTEX_COLOR)
                pos.y += sin(_Time.x) * v.color.g;
            #endif
            return pos;
            """;
        Vertex(body);
        Codes();
        Vertex(body, "#define _VERTEX_COLOR 1");
        Codes("SHADER_VERTEX_INPUT_MISMATCH");
    }

    [Theory]
    [InlineData("return point.tint;")]
    [InlineData("clip(point.tint.a - 0.5); return 1;")]
    [InlineData("return lerp(0, 1, point.tint.r);")]
    public void IgnoreUnreadColorCopiesInSharedVertexCode(string consume)
    {
        Asset("Surface.hlsl", $$"""
            #pragma vertex Vert
            #pragma fragment Frag
            struct Input { float4 position : POSITION; float4 mask : COLOR; };
            struct SurfacePoint { float4 pos : SV_POSITION; float4 tint : TEXCOORD0; };
            SurfacePoint Vert(Input input) {
                SurfacePoint o;
                o.pos = input.position;
                o.tint = input.mask;
                return o;
            }
            half4 Shade(SurfacePoint point) {
            #ifdef VertexColor
                {{consume}}
            #else
                return 1;
            #endif
            }
            half4 Frag(SurfacePoint i) : SV_Target { return Shade(i); }
            """);
        foreach (string name in new[] { "ExampleWind", "ExampleFoliage" })
            Asset(name + ".shader", $$"""
                Shader "{{name}}" { SubShader { Pass {
                    HLSLPROGRAM
                    {{(name == "ExampleWind" ? "#define VertexColor 1" : "")}}
                    #include "Surface.hlsl"
                    ENDHLSL
                } } }
                """);
        File.WriteAllText(Dxbc, """
            {"shaders":[
              {"name":"ExampleWind","programs":[{"model":"vs_5_0","inputs":[{"name":"POSITION","usedMask":7}]}]},
              {"name":"ExampleFoliage","programs":[{"model":"vs_5_0","inputs":[{"name":"POSITION","usedMask":7}]}]}
            ]}
            """);
        var report = Check();
        Assert.Equal(2, report.MatchedDxbc);
        var item = Assert.Single(report.Items);
        Assert.Equal("SHADER_VERTEX_INPUT_MISMATCH", item.Code);
        Assert.Equal("ExampleWind", item.Shader);
    }

    [Fact]
    public void ReflectionWithoutDisassemblyAndUnmatchedShader()
    {
        Shader("return 0;");
        Evidence("ps_4_0", [new("_Foo", "texture", 0, 1, 4)], name: "ExampleWater");
        Codes();
        Evidence("ps_4_0", [new("_Foo", "texture", 0, 1, 4), new("unity_Lightmap", "texture", 1, 1, 4)]);
        Codes("SHADER_UNUSED_DXBC_TEXTURE");
    }

    [Theory]
    [InlineData("tex.rgb *= tex.a; return tex;")]
    [InlineData("return half4(tex.xyz * alpha, alpha);")]
    [InlineData("return PremultiplyAlpha(tex);")]
    public void CheckPremultipliedOutput(string fixedBody)
    {
        Shader("return half4(tex.rgb, tex.a);", Premult);
        Codes(Alpha);
        Shader(fixedBody, Premult);
        Codes();
    }

    [Fact]
    public void DistinguishOutputAlphaFromUnrelatedDxbcMultiply()
    {
        Shader("return tex;", Premult);
        Evidence("ps_5_0", [], ["mul o0.xyz, r0.xyzw, r1.wwww", "mov o0.w, r1.w"]);
        Assert.Contains("RGB multiplied by output alpha", Assert.Single(Check().Items).Detail);
        Evidence("ps_5_0", [], ["mul r1.xyz, r0.xyzw, r1.wwww", "sample o0.xyzw, v0.xyzw, t0.xyzw, s0"]);
        Assert.Contains("direct sample", Assert.Single(Check().Items).Detail);
    }

    [Fact]
    public void RequireBothClusterVariantAndLoopInForwardPlusRenderer()
    {
        const string light = "return GetAdditionalLight(0, pos).color;";
        const string loop = "LIGHT_LOOP_BEGIN(GetAdditionalLightsCount()) " + light + " LIGHT_LOOP_END";
        const string variant = "#pragma multi_compile _ _CLUSTER_LIGHT_LOOP";
        Shader(light);
        Asset("Unrelated.asset", "MonoBehaviour:\n  m_RenderingMode: 2");
        Asset("Renderer.asset", "MonoBehaviour:\n  m_RendererFeatures: []\n  m_RenderingMode: 1");
        Codes();
        Asset("Renderer.asset", "UniversalRendererData:\n  m_RenderingMode: 2");
        Codes(Forward);
        Shader(light, header: variant);
        Codes(Forward);
        Shader(loop);
        Codes(Forward);
        Shader(loop, header: variant);
        Codes();
        Shader("return c;", header: "float Count() { return GetAdditionalLightsCount(); }");
        Codes();
    }

    [Fact]
    public void IgnoreUnboundAdditionalLightsInCommonParameters()
    {
        Asset("Renderer.asset", "UniversalRendererData:\n  m_RenderingMode: 2");
        Shader("return c;");
        var parameters = ShaderParameters.Parse("""
            Shader:
              m_ParsedForm:
                progFragment:
                  m_SubPrograms:
                  - m_BlobIndex: 0
                  m_CommonParameters:
                    m_ConstantBuffers:
                    - m_Name: AdditionalLights
                      m_VectorParams:
                      - {m_Name: _AdditionalLightsCount, m_Index: 0, m_Dim: 1}
            """);
        Assert.NotNull(parameters);
        ShaderProgram program = new(0, 0, "ps_5_0", [], [], [], [], ["mov r0, cb2[0]"]);
        parameters.Apply(4, "DXBC"u8, [program]);
        Assert.Equal("AdditionalLights", Assert.Single(program.Buffers).Name);
        Programs(program);
        var report = Check();
        Assert.True(report.ForwardPlus);
        Assert.Equal(1, report.MatchedDxbc);
        Assert.Empty(report.Items);
    }

    [Fact]
    public void RecoverMissingAdditionalLightVariantFromDxbc()
    {
        Asset("Renderer.asset", "MonoBehaviour:\n  m_RendererFeatures: []\n  m_RenderingMode: 2");
        Evidence("ps_5_0", [new("_AdditionalLightsBuffer", "structured", 1, 1, 1)]);
        Shader("return c;");
        Codes(Forward);
        Shader("return c;", header: "#pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS");
        Codes();
    }

    [Theory]
    [InlineData("[_EMISSION, SIMPLE_ELLIPSE, _ALPHATEST_ON, FOG_EXP2, _MAIN_LIGHT_SHADOWS_CASCADE]")]
    [InlineData("\n  - _EMISSION\n  - SIMPLE_ELLIPSE\n  - _ALPHATEST_ON\n  - INSTANCING_ON\n  - _ADDITIONAL_LIGHTS_VERTEX\n  - DIRLIGHTMAP_COMBINED")]
    public void CheckOnlyValidMaterialKeywordsAgainstAssignedShader(string words)
    {
        Asset("Example.mat", $"Material:\n  m_Shader: {{fileID: 4800000, guid: {Guid}}}\n  m_ValidKeywords: {words}\n  m_InvalidKeywords:\n  - FILL_TEST\n");
        Asset("Other.mat", "Material:\n  m_Shader: {fileID: 0}\n  m_ValidKeywords: [FILL_TEST]");
        Shader("return 0;", header: "#pragma shader_feature_local_fragment _ _EMISSION\n#include \"Keywords.hlsl\"");
        Asset("Keywords.hlsl", "#pragma multi_compile_fragment _ SIMPLE_ELLIPSE\n#if 0\n#pragma shader_feature _ALPHATEST_ON\n#endif");
        var item = Assert.Single(Check().Items);
        Assert.Equal("SHADER_UNDECLARED_MATERIAL_KEYWORD", item.Code);
        Assert.Contains("_ALPHATEST_ON", item.Detail);
        Assert.Equal("Assets/Example.mat", item.Path);
        Asset("Keywords.hlsl", "#pragma shader_feature_local SIMPLE_ELLIPSE _ALPHATEST_ON");
        Codes();
    }

    [Fact]
    public void CheckLocalBlitFragmentWithoutInferringVertexReads()
    {
        Asset("Example.shader", """
            Shader "ExampleCutout" { SubShader { Pass {
                Blend One OneMinusSrcAlpha
                HLSLPROGRAM
                #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"
                #pragma vertex Vert
                #pragma fragment Frag
                #include "Local.hlsl"
                ENDHLSL
            } } }
            """);
        Asset("Local.hlsl", "half4 Frag(Varyings i) : SV_Target { return color; }");
        File.WriteAllText(Dxbc, """
            {"shaders":[{"name":"ExampleCutout","programs":[
              {"model":"vs_5_0","buffers":[{"name":"$Globals","variables":[{"name":"_Offset","used":true}]}],
               "bindings":[{"name":"_VertexMap","kind":"texture"},{"name":"points","kind":"structured"}]},
              {"model":"ps_5_0","buffers":[{"name":"$Globals","variables":[{"name":"_Strength","used":true}]}],
               "bindings":[{"name":"_Mask","kind":"texture","bindPoint":1}],
               "instructions":["sample r0.xyzw, v0.xyzw, t1.xyzw, s0","discard_nz r0.x"]}
            ]}]}
            """);
        var report = Check();
        Assert.Equal(1, report.IncompletePasses);
        Assert.Equal([Discard, Alpha, "SHADER_UNUSED_DXBC_TEXTURE", "SHADER_UNUSED_DXBC_UNIFORM"], report.Items.Select(i => i.Code));
        Assert.Contains("_Mask", report.Items[2].Detail);
        Assert.Contains("_Strength", report.Items[3].Detail);
        Asset("Local.hlsl", "half4 Frag(Varyings i) : SV_Target { clip(_Strength); half4 c = tex2D(_Mask, i.uv); c.rgb *= c.a; return c; }");
        Codes();
    }

    [Theory]
    [InlineData("INSTANCING_ON")]
    [InlineData("PROCEDURAL_INSTANCING_ON")]
    public void FollowInstancedEntriesAcrossNestedIncludes(string variant)
    {
        Asset("Example.shader", """
            Shader "ExampleCutout" { SubShader { Pass {
                HLSLPROGRAM
                #pragma multi_compile_instancing
                #pragma instancing_options procedural:Setup
                #include_with_pragmas "Shared/Pass.hlsl"
                ENDHLSL
            } } }
            """);
        Asset("Shared/Pass.hlsl", """
            #define VFX_ENTRY VfxVertex
            #pragma vertex VFX_ENTRY
            #pragma fragment Frag
            #include "Vfx.hlsl"
            """);
        const string source = """
            struct Attributes { float4 position : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            UNITY_INSTANCING_BUFFER_START(Props)
              UNITY_DEFINE_INSTANCED_PROP(float4, _Tint)
            UNITY_INSTANCING_BUFFER_END(Props)
            #if defined(SHADER_STAGE_VERTEX)
            #ifdef VARIANT
            void Setup() { float4 data = instanceData[0]; }
            UNITY_VERTEX_ATTRIBUTE(0)
            float4
            VfxVertex(
                Attributes v,
                uint id : SV_InstanceID
            ) : SV_POSITION
            {
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_TRANSFER_INSTANCE_ID(v, output);
                return v.position;
            }
            #endif
            #endif
            #if defined(SHADER_STAGE_FRAGMENT)
            #define TARGET : SV_Target0
            half4 Frag(
                float4 p : SV_POSITION
            ) TARGET
            {
                return UNITY_ACCESS_INSTANCED_PROP(Props, _Tint);
            }
            #endif
            """;
        string active = source.Replace("VARIANT", variant);
        Asset("Shared/Vfx.hlsl", active);
        File.WriteAllText(Dxbc, """
            {"shaders":[{"name":"ExampleCutout","programs":[
              {"model":"vs_5_0","bindings":[{"name":"attributeBuffer","kind":"structured"},{"name":"instanceData","kind":"structured"}]},
              {"model":"ps_5_0","instructions":["discard_z r0.x"],
               "buffers":[{"name":"UnityPerMaterial","variables":[{"name":"_Tint","used":true}]}]}
            ]}]}
            """);
        var report = Check();
        Assert.Equal(0, report.IncompletePasses);
        Assert.Equal([Discard, "SHADER_VFX_BUFFER_MISSING"], report.Items.Select(i => i.Code));
        Asset("Shared/Vfx.hlsl", active.Replace("return v.position", "return attributeBuffer[id]")
            .Replace("return UNITY_ACCESS", "clip(p.x); return UNITY_ACCESS"));
        Codes();
    }

    [Theory]
    [InlineData("#pragma surface surf Standard", "return 1;")]
    [InlineData("#include \"Missing.hlsl\"", "return 1;")]
    [InlineData("", " /* no local code */ ")]
    public void SkipMissingPixelEvidenceForIncompleteOrEmptyBodies(string header, string body)
    {
        Shader(body, Cutout, header);
        Evidence("ps_5_0", [new("_Foo", "texture", 0, 1, 4)]);
        var report = Check();
        Assert.Equal(1, report.IncompletePasses);
        Assert.Empty(report.Items);
    }

    [Fact]
    public void DoNotInferMissingPixelResourcesAcrossAnUnresolvedFragment()
    {
        Asset("Example.shader", """
            Shader "ExampleCutout" { SubShader {
                Pass { HLSLPROGRAM
                    #pragma fragment Frag
                    float4 Frag() : SV_Target { return 1; }
                ENDHLSL }
                Pass { HLSLPROGRAM
                    #pragma fragment External
                    #pragma vertex Vert
                    float4 Vert() : SV_Position { return 0; }
                ENDHLSL }
            } }
            """);
        Evidence("ps_5_0", [new("_ExampleMap", "texture", 0, 1, 4)]);
        var report = Check();
        Assert.Equal(1, report.IncompletePasses);
        Assert.Empty(report.Items);
    }

    [Fact]
    public void CheckVertexReadsWhenOnlyTheFragmentIsMissing()
    {
        Shader("return 0;", header: "#ifdef SHADER_STAGE_FRAGMENT\n#include \"Absent.hlsl\"\n#endif");
        Evidence("vs_5_0", [new("points", "structured", 0, 1, 1)]);
        Codes("SHADER_VFX_BUFFER_MISSING");
    }

    [Fact]
    public void IsolateStageGuardsAndExpandOnlyCalledMacros()
    {
        const string header = """
            #define MASK(x) clip(x)
            #if defined(SHADER_STAGE_VERTEX)
              void ApplyMask() { MASK(-1); }
            #elif defined(SHADER_STAGE_FRAGMENT)
              void ApplyMask() { }
            #endif
            """;
        Shader("ApplyMask(); return c;", Cutout, header);
        Codes(Discard);
        Shader("MASK(c.a); return c;", Cutout, header);
        Codes();
    }

    [Fact]
    public void PreserveKeywordBranchesWithoutEnablingDepthCode()
    {
        const string header = """
            #pragma shader_feature_local _ALPHATEST_ON
            #define SP_DepthOnly 0
            void Mask() {
            #if SP_DepthOnly
                return;
            #elif defined(_ALPHATEST_ON)
                clip(c.a);
            #endif
            }
            """;
        Shader("Mask(); return c;", Cutout, header);
        Codes();
    }

    [Fact]
    public void SkipUnresolvedProjectIncludesAndDoNotReadOutsideProject()
    {
        File.WriteAllText(Path.Combine(root, "Other.hlsl"), "void Other() {}");
        Shader("return c;", Cutout, "#include \"../../Other.hlsl\"");
        var report = Check();
        Assert.Equal(1, report.IncompletePasses);
        Assert.Empty(report.Items);
        Shader("return c;", Cutout, "#if 0\n#include \"Absent.hlsl\"\n#endif");
        Codes(Discard);
    }

    [Fact]
    public void DistinguishAnEmptyKeywordSetFromMissingOrInvalidIndices()
    {
        string[]? Read(string field)
        {
            var parameters = ShaderParameters.Parse($$"""
                progFragment:
                  m_SubPrograms:
                  - m_BlobIndex: 0
                    {{field}}
                """)!;
            List<ShaderProgram> programs = [new(0, 0, "ps_5_0", [], [], [], [], ["ret"])];
            parameters.Apply(4, "DXBC"u8, programs);
            return programs[0].Keywords;
        }
        Assert.Empty(Read("m_KeywordIndices: []")!);
        Assert.Null(Read(""));
        Assert.Null(Read("m_KeywordIndices: 0100"));
    }

    [Theory]
    [InlineData("clip(c.a);")]
    [InlineData("discard;")]
    public void ReportExtraFragmentDiscardOnlyWithPixelEvidence(string statement)
    {
        Shader(statement + " return c;");
        Programs(new { model = "ps_5_0", instructions = new[] { "ret" } });
        Codes("SHADER_EXTRA_DISCARD");
        Programs(new { model = "ps_5_0", instructions = new[] { "discard_nz r0.x", "ret" } });
        Codes();
        Programs(new { model = "ps_5_0", instructions = new[] { "0x0100000D" } });
        Codes();
    }

    [Theory]
    [InlineData("#ifdef CUTOUT")]
    [InlineData("#if defined(CUTOUT)")]
    public void CompareOnlyActiveFragmentVariants(string guard)
    {
        Shader("Mask(); /* discard; */ return c;", header: $$"""
            #pragma shader_feature_local_fragment _ CUTOUT
            void Mask() {
                // clip(-1);
                {{guard}}
                clip(c.a);
                #endif
            }
            """, vertex: "discard; return 0;");
        object Pixel(bool enabled, bool discard) => new
        {
            model = "ps_5_0", keywords = enabled ? new[] { "CUTOUT" } : Array.Empty<string>(),
            instructions = discard ? new[] { "discard_z r0.x", "ret" } : new[] { "ret" }
        };
        Programs(Pixel(false, false), Pixel(true, true));
        Codes();
        Programs(Pixel(false, true), Pixel(true, false));
        var items = Check().Items;
        Assert.Contains(items, f => f.Code == Discard && f.Detail.Contains("no keywords"));
        Assert.Contains(items, f => f.Code == "SHADER_EXTRA_DISCARD" && f.Detail.Contains("CUTOUT"));
        Programs(Pixel(true, true), Pixel(true, false));
        Codes();
        Evidence("ps_5_0", [], ["ret"]);
        Codes();
    }

    [Fact]
    public void DoNotGuessAnUnknownKeywordOrShadowedClip()
    {
        Shader("Mask(); return c;", header: "void Mask() {\n#ifdef CUTOUT\nclip(c.a);\n#endif\n}");
        Evidence("ps_5_0", [], ["discard_nz r0.x", "ret"]);
        Codes();
        Shader("clip(c.a); return c;", header: "#define clip(x)");
        Evidence("ps_5_0", [], ["ret"]);
        Codes();
    }

    [Fact]
    public void UseAlphaTestFallbackOnlyWhenNoPixelVariantCanBeCompared()
    {
        Shader("return c;", Cutout);
        Evidence("ps_5_0", [], ["ret"]);
        Codes();
        Evidence("ps_5_0", [], ["0x0100000D"]);
        Codes(Discard);
    }

    [Fact]
    public void CheckAlphaTestForwardPassWhenPixelProgramsCannotIdentifyThePass()
    {
        Asset("Example.shader", """
            Shader "ExampleCutout" {
                SubShader { Tags { "Queue"="AlphaTest" }
                    Pass { Tags { "LightMode"="UniversalForward" }
                        CGPROGRAM half4 frag() { return c; } ENDCG
                    }
                    Pass { Tags { "LightMode"="ShadowCaster" }
                        CGPROGRAM half4 frag() { clip(c.a); return c; } ENDCG
                    }
                }
            }
            """);
        Evidence("ps_5_0", [], ["discard_z r0.x", "ret"]);
        var report = Check();
        Assert.Equal(1, report.MatchedDxbc);
        var item = Assert.Single(report.Items);
        Assert.Equal((Discard, "HIGH"), (item.Code, item.Severity));
        Assert.StartsWith("Pass 1", item.Detail);
    }

    [Theory]
    [InlineData("ShadowCaster")]
    [InlineData("DepthOnly")]
    public void DoNotAssignUntaggedForwardPixelProgramsToAuxiliaryPasses(string mode)
    {
        Shader("clip(c.a); return c;", mode: mode);
        File.WriteAllText(Dxbc, """
            {"shaders":[{"name":"ExampleCutout","subShaders":[{"passes":[{"name":""}]}],
              "programs":[{"model":"ps_5_0","keywords":[],"instructions":["ret"]}]}]}
            """);
        var report = Check();
        Assert.Equal(1, report.MatchedDxbc);
        Assert.Empty(report.Items);
    }

    [Fact]
    public void DoNotAssignShadowDiscardToForwardPass()
    {
        Shader("return c;");
        File.WriteAllText(Dxbc, """
            {"shaders":[{"name":"ExampleCutout","subShaders":[{"passes":[
              {"name":"Base","tags":{"LIGHTMODE":"UniversalForward"}},
              {"name":"Shadow","tags":{"LIGHTMODE":"ShadowCaster"}}]}],
              "programs":[{"model":"ps_5_0","instructions":["ret"]},
                          {"model":"ps_5_0","instructions":["discard_z r0.x","ret"]}]}]}
            """);
        Codes();
    }

    [Fact]
    public void CheckEachDistinctRetailProgramSetOnce()
    {
        Shader("return 0;");
        ShaderProgram Program(string texture) => new(0, 0, "ps_5_0", [], [new(texture, "texture", 0, 1, 4)], [], [], null);
        ShaderInspection.Shader Record(params ShaderProgram[] programs) => new("Sample.shader", "ExampleCutout", "", [], [], [], [.. programs], []);
        var a = Program("_A");
        var b = Program("_B");
        var shaders = new[] { Record(a, b) with { Guid = Guid }, Record(b, a with { Block = 3, Offset = 45 }), Record(Program("_C")) };
        File.WriteAllText(Dxbc, JsonSerializer.Serialize(new { shaders }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var report = Check();
        Assert.Equal((1, 2), (report.MatchedDxbc, report.MatchedGroups));
        Assert.Equal(3, report.Items.Length);
        Assert.Contains(report.Items, f => f.Detail == "Group 2/2: No sample or load of _C.");
    }

    [Theory]
    [InlineData("uv, flag ? _Left : _Right")]
    [InlineData("uv")]
    public void IgnoreUnboundTextureParameters(string argument)
    {
        var sampled = ShaderTextures.Sampled([
            ("Frag", "", $"return Read({argument});"),
            ("Read", "float2 uv", "return 0;"),
            ("Read", "float2 uv, Texture2D _Detail", "return _Detail.Load(0);")
        ]);
        Assert.Empty(sampled);
    }

    [Fact]
    public void KeepGlobalTextureReadsSeparateFromOverloadParameters()
    {
        var sampled = ShaderTextures.Sampled([
            ("Frag", "", "return Fetch(uv);"),
            ("Fetch", "float2 uv", "return _Map.Sample(s, uv);"),
            ("Fetch", "Texture2D _Map", "return 0;")
        ]);
        Assert.Equal("_Map", Assert.Single(sampled));
    }

    [Fact]
    public void FollowSampledArgumentsAcrossIncludesAndIgnoreDiscardedArguments()
    {
        Asset("Read.hlsl", """
            #define FETCH(t, uv) SAMPLE_TEXTURE2D(t, sampler_Foo, uv)
            float4 Read(float2 uv, Texture2D t, SamplerState s) { return FETCH((t), uv); }
            float4 Shade(Texture2D used, Texture2D unused) { return Read(float2(0, 1), used, sampler_Foo); }
            """);
        Shader("return Shade(INPUT, _Other);", header: """
            #define INPUT _Foo
            TEXTURE2D(_Foo); SAMPLER(sampler_Foo); TEXTURE2D(_Other);
            #include "Read.hlsl"
            """);
        Evidence("ps_5_0", [new("_Foo", "texture", 0, 1, 4), new("_Other", "texture", 1, 1, 4)]);
        Assert.Equal("No sample or load of _Other.", Assert.Single(Check().Items).Detail);
    }

    [Fact]
    public void IgnoreIntegerOperandsButKeepFloatInputsToConversions()
    {
        Shader("return 0;");
        string[] integer = ["xor", "and", "or", "iadd", "imul", "ishl", "ishr", "ushr", "utof", "itof", "imad", "udiv", "bfi", "ieq"];
        Evidence("ps_5_0", [], [.. integer.Select(op => $"{op} r1.x, l(123.456)"), "ftoi r0.x, l(23.125)", "movc r0.x, l(123.456), r1.x, r2.x"]);
        Assert.Contains("23.125", Assert.Single(ShaderVerification.Check(Project, Dxbc, checkConstants: true).Items).Detail);
    }

    [Fact]
    public void TraceLiveConstantLanesAcrossVertexOutputsAndPixelInputs()
    {
        Shader("return 0;");
        ShaderProgram vertex = new(0, 0, "vs_5_0", [], [], [], [
            new("SV_POSITION", 0, 0, 15, 0), new("TEXCOORD", 0, 1, 3, 12), new("COLOR", 0, 2, 15, 0)],
            ["mov r0.xy, l(23, 24, 25, 26)", "mov o1.xy, r0.yxxx", "mov o2, l(29)", "mov o0, l(30)"]);
        ShaderProgram pixel = new(0, 0, "ps_5_0", [], [], [new("TEXCOORD", 0, 1, 3, 1)], [],
            ["mov r0.x, l(34)", "mov r0.x, l(35)", "mov r1, l(36)", "add o0.x, v1.x, r0.x"]);
        ShaderInspection.Shader[] shaders = [new("Sample.shader", "ExampleCutout", "", [], [], [], [vertex, pixel], [])];
        File.WriteAllText(Dxbc, JsonSerializer.Serialize(new { shaders }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var report = ShaderVerification.Check(Project, Dxbc, checkConstants: true);
        Assert.Equal(["24", "30", "35"], report.Items.Select(i => i.Detail.Split(' ')[^1].TrimEnd('.')));
    }

    [Fact]
    public void DuplicateNamesDoNotShareEvidence()
    {
        Shader("return 0;");
        Asset("Second.shader", "Shader \"ExampleCutout\" { SubShader { Pass { CGPROGRAM half4 frag(){return c;} ENDCG } } }");
        Evidence("ps_5_0", [], ["discard_nz r0.x"]);
        Codes();
        Evidence("ps_5_0", [], ["discard_nz r0.x"], guid: Guid);
        Assert.Equal("Assets/Example.shader", Assert.Single(Check().Items).Path);
    }

    [Fact]
    public void ApplyPassBlendOverrideAndKeepSubshaderStateSeparate()
    {
        Asset("Example.shader", """
            Shader "ExampleFog" {
                SubShader { Tags { "Queue"="AlphaTest" } Blend One Zero
                    Pass { Blend SrcAlpha OneMinusSrcAlpha
                        CGPROGRAM half4 frag() { return c; } ENDCG
                    }
                    Pass { CGPROGRAM half4 frag() { return c; } ENDCG }
                }
                SubShader { Pass { CGPROGRAM half4 frag() { return c; } ENDCG } }
            }
            """);
        var item = Assert.Single(Check().Items);
        Assert.Equal(Discard, item.Code);
        Assert.StartsWith("Pass 2:", item.Detail);
    }

    [Fact]
    public void StrictExitAndInputValidation()
    {
        Shader("return c;", Premult);
        string[] args = ["verify-shaders", "--project", Project];
        Assert.Equal(0, Program.Main(args));
        Assert.Equal(2, Program.Main([.. args, "--strict"]));
        Assert.Equal(1, Program.Main(["verify-shaders"]));
        Assert.Equal(1, Program.Main([.. args, "--json", "--strict"]));
        Assert.Equal(1, Program.Main([.. args, "--tsv", Dxbc, "--json", Dxbc]));
        Assert.Equal(1, Program.Main([.. args, "--json", Path.Combine(Project, "Assets", "Example.shader")]));
        File.WriteAllText(Dxbc, "{}");
        Assert.Equal(1, Program.Main([.. args, "--dxbc", Dxbc]));
    }
}

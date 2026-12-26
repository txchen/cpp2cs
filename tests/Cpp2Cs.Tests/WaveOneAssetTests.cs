using System.Buffers.Binary;
using System.Text.Json;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed class WaveOneAssetTests : IDisposable
{
    const string ScriptGuid = "11111111111111111111111111111111";
    const string MotionGuid = "22222222222222222222222222222222";
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    string Project => Path.Combine(root, "project");
    string Report => Path.Combine(root, "report.json");

    void Write(string relative, string text) => Write(relative, System.Text.Encoding.UTF8.GetBytes(text));

    void Write(string relative, byte[] bytes)
    {
        string path = Path.Combine(Project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    void BindMaterial(string shader, bool ui = true)
    {
        Write(shader + ".meta", $"guid: {ScriptGuid}\n");
        Write("Assets/Panel.mat.meta", $"guid: {MotionGuid}\n");
        Write("Assets/Panel.mat", $"Material:\n  m_Shader: {{fileID: 4800000, guid: {ScriptGuid}, type: 3}}\n");
        Write("Assets/Panel.prefab", $$"""
            --- !u!222 &2
            CanvasRenderer:
              m_GameObject: {fileID: 1}
            --- !u!114 &3
            MonoBehaviour:
              m_GameObject: {fileID: {{(ui ? 1 : 4)}}}
              m_Material: {fileID: 2100000, guid: {{MotionGuid}}, type: 2}
            """);
    }

    string[] Audit(params string[] options)
    {
        int status = Program.Main(["audit-assets", "--project", Project, "--report", Report, .. options]);
        using var json = JsonDocument.Parse(File.ReadAllBytes(Report));
        string[] expected = ["schemaVersion", "command", "counts", "items"];
        if (options.Contains("--original")) expected = [.. expected, "originalCoverage"];
        Assert.Equal(expected, json.RootElement.EnumerateObject().Select(field => field.Name));
        var codes = json.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("code").GetString()!).ToArray();
        Assert.Equal(codes.Length == 0 ? 0 : 2, status);
        return codes;
    }

    [Fact]
    public void CompareOnlyDeclaredShaderPropertiesAndGlobalUniforms()
    {
        Write("Assets/Common.hlsl", "CBUFFER_START(UnityPerMaterial)\nhalf _Tint;\nfloat _Scale;\nCBUFFER_END");
        Write("Assets/Effects/Maps.cginc", "uniform float4 _Map;\nsamplerCUBE _Sky;\n");
        Write("Assets/Effects/Tint.shader", """
            Shader "Sample/Tint" {
            Properties {
                [NoScaleOffset] _Map ("Map, primary", 2D) = "white" {}
                _Tint ("Tint", Color) = (1,1,1,1)
                _Axis ("Axis", Vector) = (0,0,1,0)
                _Scale ("Scale", Range(0,1)) = 1
                _Count ("Count", Integer) = 0
                _Sky ("Sky", Cube) = "" {}
                _Layers ("Layers", 2DArray) = "" {}
                _Mask ("Mask", 2DShadow) = "" {}
                _Volume ("Volume", 3D) = "" {}
                _Unused ("Unused", Float) = 0
            }
            SubShader {
                CGPROGRAM
                #include "Maps.cginc"
                uniform half _Axis;
                sampler2D _Count;
                UNITY_DECLARE_TEX2D(_Mask);
                float4 frag(float _Sky) : SV_Target { float4 _Scale; return _Scale; }
                ENDCG
                HLSLPROGRAM
                #include "Assets/Common.hlsl"
                TEXTURE2D_ARRAY(_Layers);
                TEXTURE3D(_Volume);
                #if USE_SHADOW
                TEXTURE2D(_Mask);
                #else
                float _Mask;
                #endif
                // float _Sky;
                struct Input { float _Map; };
                ENDHLSL
            }}
            """);
        Assert.All(Audit(), code => Assert.Equal("SHADER_PROPERTY_TYPE_MISMATCH", code));
        var items = Reports.Load<Assets.AssetReport>(Report).Items;
        Assert.Equal(["_Axis", "_Count", "_Map", "_Tint"], items.Select(i => i.Detail.Split(':')[0]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AuditShaderMaterialAndImporterSemantics(bool broken)
    {
        Write("Assets/Tints.cs", $$"""
            class Tints
            {
                void Apply()
                {
                    UnityEngine.Shader.Find("{{(broken ? "Sample/Missing" : "Sample/Sprite")}}");
                    Shader.Find("Sprites/Default");
                    // Shader.Find("Sample/Comment");
                    var literal = "Shader.Find(\"Sample/Text\")";
                    UnityEngine.Shader.EnableKeyword(@"SAMPLE_TINT");
                    UnityEngine.Shader.DisableKeyword("FOG_LINEAR");
                }
            }
            """);
        Write("Assets/Sprite.shader", $$"""
            Shader "Sample/Sprite" {
                SubShader {
                    Pass {
                        Tags { "LightMode" = "Universal2D" }
                        HLSLPROGRAM
                        {{(broken ? "// _RendererColor" : "float4 unity_SpriteColor;")}}
                        #pragma fragment shade
                        {{(broken ? "// #pragma shader_feature SAMPLE_TINT" : "#pragma multi_compile_local_fragment _ SAMPLE_TINT")}}
                        #ifdef SAMPLE_TINT
                        #endif
                        #if defined(FOG_LINEAR)
                        #endif
                        half4 shade(Varyings input) : SV_Target {
                            half4 color = SampleColor() * input.color;
                            return {{(broken ? "color * input.color" : "color * unity_SpriteColor")}};
                        }
                        ENDHLSL
                    }
                }
            }
            """);
        Write("Assets/Menu.shader", $$"""
            Shader "UI/Sample" {
                Properties {
                    {{(broken ? "// [PerRendererData]" : "[PerRendererData]")}}
                    _MainTex ("Texture", 2D) = "white" {}
                }
            }
            """);
        BindMaterial("Assets/Menu.shader");
        Write("Assets/Cutout.mat", $$"""
            Material:
              m_ValidKeywords:
              - _ALPHATEST_ON
              m_SavedProperties:
                m_Floats:
                - _Cutoff: {{(broken ? "0.99" : "0.98")}}
            """);
        Write("Assets/Tiles.atlas.txt", $"Page.png\nsize: 64,64\npma: true\nregion\n  pma: false\n\nOther.tga\npma: false\n");
        Write("Assets/Page.png.meta", $"TextureImporter:\n  alphaIsTransparency: {(broken ? 1 : 0)}\n");
        Write("Assets/Other.tga.meta", "TextureImporter:\n  alphaIsTransparency: 1\n  textureShape: 1\n  flipbookRows: 0\n");
        Write("Assets/Volume.tga.meta", $"TextureImporter:\n  textureShape: 4\n  flipbookColumns: {(broken ? 0 : 1)}\n");
        Assert.Equal(broken ? [
            "MATERIAL_ALPHATEST_CUTOFF_ONE", "SHADER_DOUBLE_VERTEX_COLOR", "SHADER_FIND_MISSING",
            "SHADER_RUNTIME_KEYWORD_STRIPPED", "SHADER_SPRITE_MISSING_RENDERER_COLOR", "SHADER_UI_MISSING_PER_RENDERER_DATA",
            "SPINE_PMA_ALPHA_IS_TRANSPARENCY", "TEXTURE3D_ZERO_FLIPBOOK"
        ] : [], Audit());

        string copy = Path.Combine(root, "copy");
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Project, "--out", copy, "--report", Report]));
        Assert.Equal(File.ReadAllText(Path.Combine(Project, "Assets", "Page.png.meta")), File.ReadAllText(Path.Combine(copy, "Assets", "Page.png.meta")));
        using var report = JsonDocument.Parse(File.ReadAllBytes(Report));
        Assert.Equal(0, report.RootElement.GetProperty("items").GetArrayLength());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AuditAnimationEventsControllerAddressablesAndQuality(bool broken)
    {
        string method = broken ? "Missing" : "Receive";
        Write("Assets/Receiver.cs", "class Receiver : Parent {} class Decoy { void Missing() {} }");
        Write("Assets/Parent.cs", "class Parent { protected void Receive() {} }");
        Write("Assets/Receiver.cs.meta", $"guid: {ScriptGuid}\n");
        Write("Assets/Clip.anim", $"AnimationClip:\n  m_Events:\n  - time: 0\n    functionName: {(broken ? "Absent" : "Receive")}\n  other:\n    functionName: Ignore\n");
        if (!broken) Write("Assets/Clip.anim.meta", $"guid: {MotionGuid}\n");
        Write("Assets/State.controller", $"AnimatorState:\n  m_Motion: {{fileID: 7400000, guid: {MotionGuid}, type: 2}}\n");
        Write("Assets/AddressableAssetsData/AssetGroups/Sample.asset", $"MonoBehaviour:\n  m_SerializeEntries:\n  - m_AssetGUID: {MotionGuid}\n");
        Write("Assets/Event.prefab", $$"""
            %YAML 1.1
            --- !u!114 &10
            MonoBehaviour:
              m_Event:
                m_PersistentCalls:
                  m_Calls:
                  - m_Target: {fileID: 11}
                    m_MethodName: {{method}}
                  - m_Target: {fileID: {{(broken ? 0 : 11)}}}
                    m_MethodName: Receive
                  - m_Target: {fileID: 0}
                    m_MethodName:
            --- !u!114 &11
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{ScriptGuid}}, type: 3}
            """);
        Write("ProjectSettings/QualitySettings.asset", $$"""
            QualitySettings:
              m_CurrentQuality: {{(broken ? 1 : 0)}}
              m_QualitySettings:
              - serializedVersion: 4
                name: Default
                excludedTargetPlatforms:
                - Android
              m_PerPlatformDefaultQuality:
                {{(broken ? "Android: 0" : "Standalone: 0")}}
            """);
        Assert.Equal(broken ? [
            "ADDRESSABLE_GUID_MISSING", "ANIM_EVENT_MISSING_RECEIVER", "CONTROLLER_BROKEN_REF",
            "QUALITY_STANDALONE_MISMATCH", "QUALITY_STANDALONE_MISMATCH", "UNITY_EVENT_BROKEN_BINDING", "UNITY_EVENT_BROKEN_BINDING"
        ] : [], Audit());
        if (broken) Assert.Equal([
            ("ADDRESSABLE_GUID_MISSING", "Assets/AddressableAssetsData/AssetGroups/Sample.asset", MotionGuid),
            ("ANIM_EVENT_MISSING_RECEIVER", "Assets/Clip.anim", "Absent"),
            ("CONTROLLER_BROKEN_REF", "Assets/State.controller", MotionGuid),
            ("QUALITY_STANDALONE_MISMATCH", "ProjectSettings/QualitySettings.asset", "The Standalone default quality is missing."),
            ("QUALITY_STANDALONE_MISMATCH", "ProjectSettings/QualitySettings.asset", "The current quality index is outside the quality levels."),
            ("UNITY_EVENT_BROKEN_BINDING", "Assets/Event.prefab", "Receive has no target."),
            ("UNITY_EVENT_BROKEN_BINDING", "Assets/Event.prefab", "The target script does not declare a compatible Missing method.")
        ], Findings());
    }

    (string Code, string Path, string Detail)[] Findings()
    {
        using var report = JsonDocument.Parse(File.ReadAllBytes(Report));
        return report.RootElement.GetProperty("items").EnumerateArray().Select(item =>
            (item.GetProperty("code").GetString()!, item.GetProperty("path").GetString()!, item.GetProperty("detail").GetString()!)).ToArray();
    }

    [Fact]
    public void UseAnExplicitAddressablesSpecAndSkipAnimationEventsWithoutSource()
    {
        Write("Assets/Clip.anim", $"AnimationClip:\n  m_Events:\n  - functionName: Missing\n  m_AssetGUID: {MotionGuid}\n");
        Assert.Empty(Audit());
        string spec = Path.Combine(root, "spec.json");
        File.WriteAllText(spec, "[]");
        Assert.Equal(["ADDRESSABLE_GUID_MISSING"], Audit("--addressables-spec", spec));
        File.WriteAllText(spec, $$"""{"groups":[{"entries":[{"disk_guid":"{{ScriptGuid}}","orig_guids":["{{MotionGuid}}"]}]}]}""");
        Assert.Empty(Audit("--addressables-spec", spec));
        Assert.Equal(1, Program.Main(["audit-assets", "--project", Project, "--addressables-spec", spec, "--report", spec]));
        Assert.Equal(0, Program.Main(["audit-assets", "--help"]));
    }

    [Theory]
    [InlineData("AlphaTest", -1, true)]
    [InlineData("AlphaTest", 2000, false)]
    [InlineData("Geometry", 2450, true)]
    [InlineData("Geometry", -1, false)]
    public void AuditCutoffWithTheEffectiveMaterialQueue(string queue, int overrideQueue, bool finding)
    {
        Write("Assets/Tint.shader", $$"""
            Shader "Sample/Tint" {
                Properties { _Cutoff ("Cutoff", Float) = 1 }
                SubShader { Tags { "Queue" = "{{queue}}" } }
            }
            """);
        Write("Assets/Tint.shader.meta", $"guid: {MotionGuid}\n");
        Write("Assets/Tint.mat", $$"""
            Material:
              m_Shader: {fileID: 4800000, guid: {{MotionGuid}}, type: 3}
              m_CustomRenderQueue: {{overrideQueue}}
              m_SavedProperties:
                m_Floats:
                - _Cutoff: 1
            """);
        Assert.Equal(finding ? ["MATERIAL_ALPHATEST_CUTOFF_ONE"] : [], Audit());
    }

    [Fact]
    public void CheckUnityCreationAndFinalizersWithoutEngineAssemblies()
    {
        Write("Assets/Worker.cs", """
            using UnityEngine;
            class Base : MonoBehaviour {}
            class Worker : Base
            {
                Worker other = new();
                Camera camera;
                ~Worker()
                {
                    Destroy(camera);
                    new UnityEngine.GameObject();
                    Shader.Find("Standard");
                    camera.enabled = false;
                    Local.Application.Run();
                }
                void Start() { new Settings(); new Local.View(); Shader.Find("Standard"); }
            }
            class Settings : UnityEngine.ScriptableObject {}
            namespace Local {
                class MonoBehaviour {}
                class View : MonoBehaviour {}
                static class Application { public static void Run() {} }
            }
            """);
        Assert.Equal(["UNITY_FINALIZER_API", "UNITY_FINALIZER_API", "UNITY_FINALIZER_API", "UNITY_FINALIZER_API", "UNITY_OBJECT_NEW", "UNITY_OBJECT_NEW"], Audit());
    }

    [Fact]
    public void FinalizerChecksNullableEngineObjectsButNotTextureEnums()
    {
        Write("Assets/Worker.cs", """
            using UnityEngine;
            class Worker
            {
                Material? material;
                Camera? camera;
                RenderTexture target;
                ~Worker()
                {
                    material?.SetPass(0);
                    camera?.Render();
                    target.Release();
                    _ = TextureFormat.RGBA32;
                    _ = TextureWrapMode.Clamp;
                }
            }
            """);
        Assert.Equal(Enumerable.Repeat("UNITY_FINALIZER_API", 3), Audit());
        string report = File.ReadAllText(Report);
        Assert.DoesNotContain("TextureFormat", report);
        Assert.DoesNotContain("TextureWrapMode", report);
    }

    [Fact]
    public void RequireOneLiveLocalizationSharedAsset()
    {
        Write("Assets/Table.asset", $"m_SharedData: {{fileID: 11400000, guid: {MotionGuid}, type: 2}}");
        Write("Assets/Data.asset.meta", $"guid: {MotionGuid}");
        Assert.Equal(["LOCALIZATION_SHARED_DATA_MISSING"], Audit());
        const string header = "--- !u!114 &11400000\nMonoBehaviour:\n";
        Write("Assets/Data.asset", header + "  m_Name: Unrelated");
        Assert.Equal(["LOCALIZATION_SHARED_DATA_MISSING"], Audit());
        Write("Assets/Data.asset", header + "  m_TableCollectionName: Messages");
        Assert.Empty(Audit());
        Write("Assets/Unrelated.txt", "other");
        Write("Assets/Unrelated.txt.meta", $"guid: {MotionGuid}");
        Assert.Equal(["LOCALIZATION_SHARED_DATA_MISSING"], Audit());
    }

    [Fact]
    public void PreserveShaderTextureBindingsAcrossYamlAndImporter()
    {
        string original = Directory.CreateDirectory(Path.Combine(root, "original")).FullName;
        string path = Path.Combine(original, "Source.shader");
        string texture = $"{{fileID: 2800000, guid: {ScriptGuid}, type: 3}}";
        File.WriteAllText(path, $"Shader:\n  m_Name: Synthetic\n  m_NonModifiableTextures:\n    _Map: {texture}");
        File.WriteAllText(path + ".meta", $"guid: {MotionGuid}\nShaderImporter:\n  nonModifiableTextures:\n  - _Noise: {texture}");
        Write("Assets/Target.shader", "Shader \"Synthetic\" { SubShader { Pass {} } }");
        string meta = $"guid: {MotionGuid}\nShaderImporter:\n  nonModifiableTextures:\n  - _Map: {texture}";
        Write("Assets/Target.shader.meta", meta);
        Assert.Equal(["SHADER_NON_MODIFIABLE_TEXTURE_MISSING"], Audit("--original", original));
        Write("Assets/Target.shader.meta", meta + $"\n  - _Noise: {texture}");
        Assert.Empty(Audit("--original", original));
    }

    [Fact]
    public void CheckFloatWaveLoopInFramesAndRejectPartialData()
    {
        byte[] wav = [.. "RIFF"u8, .. BinarySample.Words(120), .. "WAVEsmpl"u8, .. BinarySample.Words(60),
            .. new byte[28], .. BinarySample.Words(1, 0, 0, 0, 0, 2, 0, 0), .. "fmt "u8,
            .. BinarySample.Words(16, 0x20003, 48000, 384000, 0x200008), .. "data"u8, .. BinarySample.Words(16), .. new byte[16]];
        Write("Assets/Loop.wav", wav);
        Assert.Empty(Audit());
        wav[68] = 3;
        Write("Assets/Loop.wav", wav);
        Assert.Equal(["WAV_INVALID_HEADER"], Audit());
        wav[68] = 2;
        wav[108] = 15;
        Write("Assets/Loop.wav", wav);
        Assert.Equal(["WAV_INVALID_HEADER"], Audit());
    }

    [Theory]
    [InlineData("wave", null)]
    [InlineData("magic", "WAV_INVALID_HEADER")]
    [InlineData("riff-size", "WAV_INVALID_HEADER")]
    [InlineData("chunk-size", "WAV_INVALID_HEADER")]
    [InlineData("format", "WAV_INVALID_HEADER")]
    [InlineData("align", "WAV_INVALID_HEADER")]
    [InlineData("byte-rate", "WAV_INVALID_HEADER")]
    [InlineData("rate-overflow", "WAV_INVALID_HEADER")]
    [InlineData("channel", "WAV_INVALID_HEADER")]
    [InlineData("sample-rate", "WAV_INVALID_HEADER")]
    [InlineData("no-data", "WAV_INVALID_HEADER")]
    public void AuditWaveChunks(string fault, string? code)
    {
        byte[] wav = Convert.FromHexString("5249464630000000574156454A554E4B010000000100666D7420100000000100010080BB0000007701000200100064617461020000000000");
        switch (fault)
        {
            case "magic": wav[0] = 0; break;
            case "riff-size": wav[4]++; break;
            case "chunk-size": wav[16] = 255; break;
            case "format": wav[30] = 0; break;
            case "align": wav[42] = 1; break;
            case "byte-rate": wav.AsSpan(38, 4).Clear(); break;
            case "rate-overflow":
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(34), uint.MaxValue);
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(38), uint.MaxValue - 1);
                break;
            case "channel": wav[32] = 0; break;
            case "sample-rate": wav.AsSpan(34, 4).Clear(); break;
            case "no-data": wav[46] = 0; break;
        }
        Write("Assets/Tone.wav", wav);
        Assert.Equal(code == null ? [] : [code], Audit());
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("magic")]
    [InlineData("truncated")]
    [InlineData("no-eos")]
    [InlineData("comment-framing")]
    [InlineData("comment-vendor")]
    [InlineData("comment-length")]
    [InlineData("identification")]
    [InlineData("setup-missing")]
    [InlineData("setup-invalid")]
    [InlineData("channels")]
    [InlineData("late-crc")]
    public void AuditVorbisHeadersAndEveryPage(string fault)
    {
        byte[] clip = OggHeaderTests.ValidClip;
        switch (fault)
        {
            case "magic": clip[0] = 0; break;
            case "truncated": clip = clip[..^1]; break;
            case "no-eos": clip = clip[..^29]; break;
            case "comment-framing": clip[58 + 44] = 0; UpdateCrc(clip.AsSpan(58, clip.Length - 58 - 29)); break;
            case "comment-vendor": clip[58 + 36] = 1; UpdateCrc(clip.AsSpan(58, clip.Length - 58 - 29)); break;
            case "comment-length": clip[58 + 40] = 1; UpdateCrc(clip.AsSpan(58, clip.Length - 58 - 29)); break;
            case "identification": clip[39] = 0; UpdateCrc(clip.AsSpan(0, 58)); break;
            case "setup-missing": clip = clip[..58]; break;
            case "setup-invalid": clip[58 + 49] = 0xff; UpdateCrc(clip.AsSpan(58, clip.Length - 58 - 29)); break;
            case "channels": clip = [.. OggHeaderTests.Mono, .. Convert.FromHexString(OggHeaderTests.StereoSetup), .. clip[^29..]]; break;
            case "late-crc": clip[^1] ^= 1; break;
        }
        Write("Assets/Tone.ogg", clip);
        Assert.Equal(fault == "valid" ? [] : ["AUDIO_OGG_CHANNEL_OR_CRC"], Audit());
        Assert.Equal(clip, File.ReadAllBytes(Path.Combine(Project, "Assets", "Tone.ogg")));
    }

    static void UpdateCrc(Span<byte> page)
    {
        page[22..26].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(page[22..], Assets.OggHeader.Checksum(page));
    }

    [Theory]
    [InlineData("[42]")]
    [InlineData("[\"not-a-guid\"]")]
    [InlineData("""{"guids":"abc"}""")]
    [InlineData("""{"guids":"abc","guids":[]}""")]
    [InlineData("""{"groups":{}}""")]
    [InlineData("""{"groups":[null]}""")]
    [InlineData("""{"groups":[{"entries":false}]}""")]
    [InlineData("""{"groups":[{"entries":[[]]}]}""")]
    [InlineData("""{"groups":[{"entries":[{"guid":null}]}]}""")]
    [InlineData("""{"groups":[{"entries":[{"disk_guid":"bad"}]}]}""")]
    [InlineData("""{"groups":[{"entries":[{"orig_guids":[false]}]}]}""")]
    public void RejectMalformedAddressablesFields(string json)
    {
        Write("Assets/Entry.asset", "MonoBehaviour:\n");
        string spec = Path.Combine(root, "spec.json");
        File.WriteAllText(spec, json);
        Assert.Equal(1, Program.Main(["audit-assets", "--project", Project, "--addressables-spec", spec, "--report", Report]));
        Assert.False(File.Exists(Report));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectAReportThatAliasesTheSpecThroughASymlink(bool reportIsLink)
    {
        Write("Assets/Entry.asset", "MonoBehaviour:\n");
        string spec = Path.Combine(root, "spec.json");
        File.WriteAllText(spec, "[]");
        File.CreateSymbolicLink(Report, spec);
        Assert.Equal(1, Program.Main(["audit-assets", "--project", Project, "--addressables-spec", reportIsLink ? spec : Report,
            "--report", reportIsLink ? Report : spec]));
        Assert.Equal("[]", File.ReadAllText(spec));
    }

    [Theory]
    [InlineData(2, 4, 8, "0400010001000000")]
    [InlineData(6, 8, 1, "")]
    [InlineData(7, 8, 1, "")]
    [InlineData(0x11, 4, 8, "0900")]
    [InlineData(0x50, 0, 1, "040000F4010008000000000000000000000000000000")]
    [InlineData(0x55, 0, 1, "010000000000800101000000")]
    public void ValidateCompressedWaveFormatExtensions(int tag, int bits, int alignment, string fields)
    {
        byte[] extension = Convert.FromHexString(fields);
        var format = new byte[18 + extension.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(format, (ushort)tag);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(4), 8000);
        BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(8), 8000);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(12), (ushort)alignment);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(14), (ushort)bits);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(16), (ushort)extension.Length);
        extension.CopyTo(format, 18);
        byte[] wav = [.. "RIFF"u8, .. BinarySample.Words(20 + format.Length), .. "WAVEfmt "u8,
            .. BinarySample.Words(format.Length), .. format, .. "data"u8, 0, 0, 0, 0];
        Write("Assets/Compressed.wav", wav);
        Assert.Empty(Audit());
        if (extension.Length == 0) wav[36] = 1;
        else wav[38] = 0;
        Write("Assets/Compressed.wav", wav);
        Assert.Equal(["WAV_INVALID_HEADER"], Audit());
    }

    [Theory]
    [InlineData(0x0001, 16)]
    [InlineData(0x0003, 32)]
    [InlineData(0x0006, 8)]
    [InlineData(0x0007, 8)]
    public void AcceptSixChannelExtensibleWaveSubtypes(int subtype, int bits)
    {
        const int channels = 6, sampleRate = 48000;
        int align = channels * bits / 8;
        var format = new byte[40];
        BinaryPrimitives.WriteUInt16LittleEndian(format, 0xfffe);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(2), channels);
        BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(4), sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(8), (uint)(sampleRate * align));
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(12), (ushort)align);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(14), (ushort)bits);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(16), 22);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(18), (ushort)bits);
        BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(20), 0x3f);
        new Guid(subtype, 0, 0x10, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71).TryWriteBytes(format.AsSpan(24));
        byte[] wav = [.. "RIFF"u8, .. BinarySample.Words(20 + format.Length + align), .. "WAVEfmt "u8,
            .. BinarySample.Words(format.Length), .. format, .. "data"u8, .. BinarySample.Words(align), .. new byte[align]];
        Write("Assets/Surround.wav", wav);
        Assert.Empty(Audit());
        wav[32]--;
        Write("Assets/Surround.wav", wav);
        Assert.Equal(["WAV_INVALID_HEADER"], Audit());
    }

    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(0, 0, false)]
    [InlineData(1, 1, false)]
    public void AcceptZeroPaddedVorbisCommentsWithAFramingBit(byte framing, byte padding, bool valid)
    {
        byte[] clip = OggHeaderTests.ValidClip;
        const int commentPage = 58, commentSizeLace = commentPage + 27, commentEnd = commentPage + 45;
        byte[] padded = [.. clip[..commentEnd], 0, padding, 0, .. clip[commentEnd..]];
        padded[commentSizeLace] += 3;
        padded[commentEnd - 1] = framing;
        UpdateCrc(padded.AsSpan(commentPage, padded.Length - commentPage - 29));
        Write("Assets/Padded.ogg", padded);
        Assert.Equal(valid ? [] : ["AUDIO_OGG_CHANNEL_OR_CRC"], Audit());
    }

    [Fact]
    public void AcceptChainedVorbisAndRejectOverlappingLogicalStreams()
    {
        byte[] clip = OggHeaderTests.ValidClip;
        byte[] next = [.. clip];
        foreach (var (start, length) in new[] { (0, 58), (58, next.Length - 58 - 29), (next.Length - 29, 29) })
        {
            next[start + 14] = 1;
            UpdateCrc(next.AsSpan(start, length));
        }
        Write("Assets/Chained.ogg", [.. clip, .. next]);
        Assert.Empty(Audit());
        Write("Assets/Chained.ogg", [.. clip[..58], .. next, .. clip[58..]]);
        Assert.Equal(["AUDIO_OGG_CHANNEL_OR_CRC"], Audit());
    }

    [Fact]
    public void ValidateLocalMotionIdsAndIgnoreOrphanMetadata()
    {
        Write("Assets/Unused.anim.meta", $"guid: {MotionGuid}\n");
        Write("Assets/Folder.meta", $"guid: {ScriptGuid}\n");
        Directory.CreateDirectory(Path.Combine(Project, "Assets", "Folder"));
        Write("Assets/AddressableAssetsData/AssetGroups/Sample.asset", $$"""
            MonoBehaviour:
              m_SerializeEntries:
              - m_AssetGUID: {{MotionGuid}}
              - m_AssetGUID: {{ScriptGuid}}
            """);
        Write("Assets/State.controller", $$"""
            --- !u!206 &3
            BlendTree:
              m_Childs:
              - m_Motion: {fileID: 3}
              - m_Motion: {fileID: 4}
              - m_Motion: {fileID: 0}
              - m_Motion: {fileID: 7400000, guid: {{MotionGuid}}}
            """);
        Assert.Equal(["ADDRESSABLE_GUID_MISSING", "CONTROLLER_BROKEN_REF", "CONTROLLER_BROKEN_REF"], Audit());
        Assert.Equal([
            ("ADDRESSABLE_GUID_MISSING", "Assets/AddressableAssetsData/AssetGroups/Sample.asset", MotionGuid),
            ("CONTROLLER_BROKEN_REF", "Assets/State.controller", MotionGuid),
            ("CONTROLLER_BROKEN_REF", "Assets/State.controller", "Local motion fileID 4 is missing.")
        ], Findings());
    }

    [Theory]
    [InlineData("    excludedTargetPlatforms: [Android, Standalone]")]
    [InlineData("    excludedTargetPlatforms:\n    - Standalone")]
    public void RejectAStandaloneLevelThatExcludesThePlatform(string exclusion)
    {
        Write("Assets/Settings.asset", "MonoBehaviour:\n");
        Write("ProjectSettings/QualitySettings.asset", """
            QualitySettings:
              m_CurrentQuality: 0
              m_PerPlatformDefaultQuality:
                Standalone: 0
              m_QualitySettings:
              - name: Default
            """ + "\n" + exclusion + "\n");
        Assert.Equal(["QUALITY_STANDALONE_MISMATCH"], Audit());
        Assert.Equal("The Standalone default quality level excludes Standalone.", Assert.Single(Findings()).Detail);
    }

    [Fact]
    public void CheckUnityEventAssembliesEvenWhenTheReceiverCannotResolve()
    {
        Write("Assets/Runtime/Scripts.asmdef", """{"name":"Example.Runtime"}""");
        string cache = Directory.CreateDirectory(Path.Combine(root, "cache")).FullName;
        File.WriteAllText(Path.Combine(cache, "Package.asmdef"), """{"name":"Example.Package"}""");
        Write("Assets/Bindings.prefab", """
            MonoBehaviour:
              m_PersistentCalls:
                m_Calls:
                - m_Target: {fileID: 42, guid: 11111111111111111111111111111111, type: 3}
                  m_TargetAssemblyTypeName: 'Example.Listener,
                    Old.Runtime, Version=1.0.0.0'
                  m_MethodName: Receive
                - m_TargetAssemblyTypeName: Example.Listener, Example.Runtime
                - m_TargetAssemblyTypeName: Example.Button, Example.Package
                - m_TargetAssemblyTypeName: UnityEngine.GameObject, UnityEngine.CoreModule
                - m_TargetAssemblyTypeName: Example.Other, Assembly-CSharp-firstpass
            """);
        Assert.Equal(["UNITY_EVENT_MISSING_ASSEMBLY"], Audit("--package-cache", cache));
        Assert.Equal("UnityEvent target Example.Listener references missing assembly Old.Runtime.", Assert.Single(Findings()).Detail);
    }

    [Fact]
    public void CheckTheOuterAssemblyOfAWrappedGenericUnityEventTarget()
    {
        Write("Assets/Listener.asset", """
            MonoBehaviour:
              m_TargetAssemblyTypeName: 'Example.Listener`1[[Example.Message, Assembly-CSharp,
                Version=1.0.0.0, Culture=neutral, PublicKeyToken=null]],
                Old.Runtime'
              m_MethodName: Receive
            """);
        Assert.Equal(["UNITY_EVENT_MISSING_ASSEMBLY"], Audit());
        Assert.EndsWith("references missing assembly Old.Runtime.", Assert.Single(Findings()).Detail);
    }

    [Fact]
    public void ResolveStaticAndInstanceUnityEventsWithSerializedArgumentTypes()
    {
        Write("Assets/Listener.cs", """
            class Value { }
            class Specific : Value { }
            class Unrelated { }
            class Parent { protected void Inherited(int value) { } }
            class Listener : Parent {
                public static void StaticCall() { }
                public void InstanceOnly() { }
                public void Number(int value) { }
                public void Payload(Value value) { }
                public void Other(Unrelated value) { }
            }
            """);
        Write("Assets/Listener.cs.meta", $"guid: {ScriptGuid}\n");
        Write("Assets/Uncertain.cs", "class Uncertain : UnavailableBase {}");
        Write("Assets/Uncertain.cs.meta", $"guid: {MotionGuid}\n");
        Write("Assets/Events.prefab", $$"""
            --- !u!114 &1
            MonoBehaviour:
              Event:
                m_PersistentCalls:
                  m_Calls:
                  - m_Target: {fileID: 0}
                    m_TargetAssemblyTypeName: Listener, Assembly-CSharp
                    m_MethodName: StaticCall
                    m_Mode: 1
                  - m_Target: {fileID: 0}
                    m_TargetAssemblyTypeName: Listener, Assembly-CSharp
                    m_MethodName: InstanceOnly
                    m_Mode: 1
                  - m_Target: {fileID: 6}
                    m_MethodName: Dangling
                    m_Mode: 1
                  - m_Target: {fileID: 3}
                    m_MethodName: NativeMethod
                    m_Mode: 1
                  - m_Target: {fileID: 2}
                    m_MethodName: Number
                    m_Mode: 4
                  - m_Target: {fileID: 2}
                    m_MethodName: Inherited
                    m_Mode: 3
                  - m_Target: {fileID: 2}
                    m_MethodName: Payload
                    m_Mode: 2
                    m_Arguments:
                      m_ObjectArgumentAssemblyTypeName: Specific, Assembly-CSharp
                  - m_Target: {fileID: 2}
                    m_MethodName: Other
                    m_Mode: 2
                    m_Arguments:
                      m_ObjectArgumentAssemblyTypeName: Specific, Assembly-CSharp
                  - m_Target: {fileID: 4}
                    m_MethodName: PossiblyInherited
                    m_Mode: 1
            --- !u!114 &2
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{ScriptGuid}}, type: 3}
            --- !u!4 &3
            Transform:
            --- !u!114 &4
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{MotionGuid}}, type: 3}
            """);
        Assert.Equal(Enumerable.Repeat("UNITY_EVENT_BROKEN_BINDING", 4), Audit());
        Assert.Equal([
            "Dangling targets missing local fileID 6.",
            "The target script does not declare a compatible InstanceOnly method.",
            "The target script does not declare a compatible Number method.",
            "The target script does not declare a compatible Other method."
        ], Findings().Select(item => item.Detail));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckAnimationEventSignaturesOnTheBoundGameObject(bool incomplete)
    {
        Write("Assets/Receiver.cs", $$"""
            class Receiver {{(incomplete ? ": UnavailableBase" : "")}} {
                void OnFrame(bool value) { }
                void OnEnd(float value) { }
            }
            class Decoy { void OnFrame() { } }
            """);
        Write("Assets/Receiver.cs.meta", $"guid: {ScriptGuid}\n");
        Write("Assets/Clip.anim", "AnimationClip:\n  m_Events:\n  - functionName: OnFrame\n  - functionName: OnEnd\n");
        Write("Assets/Clip.anim.meta", $"guid: {MotionGuid}\n");
        Write("Assets/Object.prefab", $$"""
            --- !u!1 &1
            GameObject:
              m_Component:
              - component: {fileID: 2}
              - component: {fileID: 3}
            --- !u!111 &2
            Animation:
              m_GameObject: {fileID: 1}
              m_Animation: {fileID: 7400000, guid: {{MotionGuid}}, type: 2}
            --- !u!114 &3
            MonoBehaviour:
              m_GameObject: {fileID: 1}
              m_Script: {fileID: 11500000, guid: {{ScriptGuid}}, type: 3}
            """);
        Assert.Equal(incomplete ? [] : ["ANIM_EVENT_MISSING_RECEIVER"], Audit());
        if (!incomplete) Assert.Equal("OnFrame on Assets/Object.prefab fileID 1", Assert.Single(Findings()).Detail);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void BindUnityEventToACompatiblePropertySetter(int mode, bool broken)
    {
        Write("Assets/Listener.cs", "class Listener { public int Score { get; set; } }");
        Write("Assets/Listener.cs.meta", $"guid: {ScriptGuid}\n");
        Write("Assets/Events.prefab", $$"""
            --- !u!114 &1
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{ScriptGuid}}, type: 3}
              ScoreChanged:
                m_PersistentCalls:
                  m_Calls:
                  - m_Target: {fileID: 1}
                    m_MethodName: set_Score
                    m_Mode: {{mode}}
                    m_Arguments:
                      m_IntArgument: 3
            """);
        Assert.Equal(broken ? ["UNITY_EVENT_BROKEN_BINDING"] : [], Audit());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReportAnimationEventOnAGameObjectWithOnlyBuiltInComponents(bool complete)
    {
        Write("Assets/Clip.anim", "AnimationClip:\n  m_Events:\n  - functionName: OnFrame\n");
        Write("Assets/Clip.anim.meta", $"guid: {MotionGuid}\n");
        Write("Assets/Object.prefab", $$"""
            --- !u!1 &1
            GameObject:
              m_Component:
              - component: {fileID: 2}
              - component: {fileID: {{(complete ? 3 : 4)}}}
            --- !u!111 &2
            Animation:
              m_GameObject: {fileID: 1}
              m_Animation: {fileID: 7400000, guid: {{MotionGuid}}, type: 2}
            --- !u!4 &3
            Transform:
              m_GameObject: {fileID: 1}
            """);
        Assert.Equal(complete ? ["ANIM_EVENT_MISSING_RECEIVER"] : [], Audit());
        if (complete) Assert.Equal("OnFrame on Assets/Object.prefab fileID 1", Assert.Single(Findings()).Detail);
    }

    [Theory]
    [InlineData("return i.color * x + y * i.color;")]
    [InlineData("half4 c; if (flag) { c = x * i.color; } else { c *= i.color; } return c;")]
    [InlineData("half4 c; if (flag) c = x * i.color; else c *= i.color; return c;")]
    public void DoNotCombineTintAcrossIndependentTermsOrBranches(string body)
    {
        Write("Assets/Tint.shader", $$"""
            Shader "Sample/Tint" {
                SubShader { Pass {
                    HLSLPROGRAM
                    #pragma fragment frag
                    half4 frag(Varyings i) : SV_Target { {{body}} }
                    ENDHLSL
                } }
            }
            """);
        Assert.Empty(Audit());
    }

    [Fact]
    public void ResolveInstalledPackageShadersAndSeparateProgramPragmas()
    {
        Write("Assets/Settings.cs", """
            class Settings {
                void Apply(UnityEngine.Material material) {
                    UnityEngine.Shader.Find("Universal Render Pipeline/Lit");
                    UnityEngine.Shader.Find("Legacy Shaders/Diffuse");
                    material.EnableKeyword("PER_PASS");
                    UnityEngine.Shader.EnableKeyword("FROM_INCLUDE");
                    UnityEngine.Shader.EnableKeyword("UNKNOWN_INCLUDE");
                    EnableKeyword("APP_ONLY");
                }
                void EnableKeyword(string keyword) {}
            }
            """);
        Write("Assets/Variants.hlsl", "#pragma multi_compile_local _ FROM_INCLUDE\n");
        Write("Assets/Variants.shader", """
            Shader "Sample/Variants" {
                SubShader { Pass {
                    HLSLPROGRAM
                    #pragma multi_compile _ PER_PASS
                    ENDHLSL
                } Pass {
                    HLSLPROGRAM
                    #include_with_pragmas "Variants.hlsl"
                    #if defined(PER_PASS) || defined(FROM_INCLUDE) || defined(APP_ONLY)
                    #endif
                    ENDHLSL
                } Pass {
                    HLSLPROGRAM
                    #include "Unknown.hlsl"
                    #ifdef UNKNOWN_INCLUDE
                    #endif
                    ENDHLSL
                } }
            }
            """);
        Assert.Equal(["SHADER_FIND_MISSING", "SHADER_RUNTIME_KEYWORD_STRIPPED"], Audit());
        Assert.Equal("The shader tests PER_PASS without declaring a variant.", Findings()[1].Detail);
        Write("Library/PackageCache/com.sample.pipeline@1.0.0/Lit.shader", "Shader \"Universal Render Pipeline/Lit\" {}");
        Write("Packages/packages-lock.json", """{"dependencies":{}}""");
        Assert.Equal(["SHADER_FIND_MISSING", "SHADER_RUNTIME_KEYWORD_STRIPPED"], Audit());
        Write("Packages/packages-lock.json", """{"dependencies":{"com.sample.pipeline":{"version":"1.0.0"}}}""");
        Assert.Equal(["SHADER_RUNTIME_KEYWORD_STRIPPED"], Audit());
        Write("Packages/packages-lock.json", """{"dependencies":{}}""");
        Write("Packages/com.sample.pipeline/Lit.shader", "Shader \"Universal Render Pipeline/Lit\" {}");
        Assert.Equal(["SHADER_RUNTIME_KEYWORD_STRIPPED"], Audit());
    }

    [Fact]
    public void IgnoreQuotedShaderLabelsAndYamlKeywordComments()
    {
        Write("Assets/Sprite.shader", """
            Shader "Sample/Sprite" {
                Properties { _Other ("unity_SpriteColor", Float) = 0 }
                SubShader { Pass {
                    Tags { "LightMode" = "Universal2D" }
                    HLSLPROGRAM
                    #pragma fragment frag
                    half4 frag(Varyings i) : SV_Target { return i.color; }
                    ENDHLSL
                } }
            }
            """);
        Write("Assets/Cutoff.mat", """
            Material:
              m_ShaderKeywords: OTHER # _ALPHATEST_ON
              m_ValidKeywords: # _ALPHATEST_ON
              - OTHER # _ALPHATEST_ON
              m_SavedProperties:
                m_Floats:
                - _Cutoff: 1
            """);
        Assert.Equal(["SHADER_SPRITE_MISSING_RENDERER_COLOR"], Audit());
        Write("Assets/Tint.hlsl", "float4 unity_SpriteColor;\n");
        string sprite = Path.Combine(Project, "Assets", "Sprite.shader");
        File.WriteAllText(sprite, File.ReadAllText(sprite)
            .Replace("#pragma fragment frag", "#include \"Tint.hlsl\"\n#pragma fragment frag", StringComparison.Ordinal)
            .Replace("return i.color;", "return i.color * unity_SpriteColor;", StringComparison.Ordinal));
        Assert.Empty(Audit());
    }

    [Theory]
    [InlineData("return i.color;", true)]
    [InlineData("float4 unity_SpriteColor; return i.color;", true)]
    [InlineData("return i.color * unity_SpriteColor;", false)]
    public void RequireExecutableRendererColorUse(string body, bool missing)
    {
        Write("Assets/Sprite.shader", $$"""
            Shader "Sample/Sprite" {
                SubShader { Pass {
                    Tags { "LightMode" = "Universal2D" }
                    HLSLPROGRAM
                    float4 unity_SpriteColor;
                    half4 frag(Varyings i) : SV_Target { {{body}} }
                    ENDHLSL
                } }
            }
            """);
        Assert.Equal(missing ? ["SHADER_SPRITE_MISSING_RENDERER_COLOR"] : [], Audit());
    }

    [Theory]
    [InlineData("#define TINT unity_SpriteColor", "return i.color * TINT;", false)]
    [InlineData("#define TINT unity_SpriteColor", "return i.color;", true)]
    [InlineData("#define APPLY_TINT(c) ((c) * _RendererColor)", "return APPLY_TINT(i.color);", false)]
    [InlineData("#define TINT(c) float4(1,1,1,1)", "return TINT(unity_SpriteColor);", true)]
    [InlineData("#define DROP(x) float4(1,1,1,1)\n#define WRAP(c) DROP(c)", "return WRAP(unity_SpriteColor);", true)]
    [InlineData("#define DROP(x) float4(1,1,1,1)\n#define TINT DROP(unity_SpriteColor)", "return i.color * TINT;", true)]
    [InlineData("#define TINT unity_SpriteColor\n#undef TINT", "return i.color * TINT;", false)]
    public void ResolveRendererColorThroughMacroAliases(string defines, string body, bool missing)
    {
        Write("Assets/Sprite.shader", $$"""
            Shader "Sample/Sprite" {
                SubShader { Pass {
                    Tags { "LightMode" = "Universal2D" }
                    HLSLPROGRAM
                    float4 unity_SpriteColor;
                    {{defines}}
                    half4 frag(Varyings i) : SV_Target { {{body}} }
                    ENDHLSL
                } }
            }
            """);
        Assert.Equal(missing ? ["SHADER_SPRITE_MISSING_RENDERER_COLOR"] : [], Audit());
    }

    [Theory]
    [InlineData("", "", true, true)]
    [InlineData("ZTest [unity_GUIZTestMode]", "[PerRendererData]", true, false)]
    [InlineData("ZTest [unity_GUIZTestMode]", "", false, false)]
    public void RequireMaterialOnTheCanvasRendererObject(string renderState, string attribute, bool bound, bool finding)
    {
        BindMaterial("Assets/Menu.shader", bound);
        Write("Assets/Menu.shader", $$"""
            Shader "Sample/Menu" {
                Properties {
                    _Other ("ZTest [unity_GUIZTestMode]", Float) = 0
                    {{attribute}} _MainTex ("Texture", 2D) = "white" {}
                }
                SubShader {
                    {{renderState}}
                    Pass {}
                }
            }
            """);
        Assert.Equal(finding ? ["SHADER_UI_MISSING_PER_RENDERER_DATA"] : [], Audit());
    }

    [Fact]
    public void SkipAnimationEventMissingReceiverWhenAttachedViaAddComponent()
    {
        Write("Assets/RuntimeReceiver.cs", """
            class RuntimeReceiver : MonoBehaviour
            {
                void OnHit() { }
                void OnStep(bool unsupported) { }
            }
            class FakeTarget : MonoBehaviour
            {
                void OnFakeLocal() { }
            }
            class PlainTarget
            {
                void OnPlain() { }
            }
            class Record : ExternalBase
            {
                void OnRecord() { }
            }
            class FakeHost
            {
                public T AddComponent<T>() => default;
            }
            class Spawner
            {
                void Setup(GameObject go, FakeHost host, ExternalRegistry registry)
                {
                    go.AddComponent<RuntimeReceiver>();
                    go.AddComponent<PlainTarget>();
                    host.AddComponent<FakeTarget>();
                    registry.AddComponent<Record>();
                }
            }
            """);
        Write("Assets/RuntimeReceiver.cs.meta", $"guid: {ScriptGuid}\n");
        Write("Assets/Clip.anim", "AnimationClip:\n  m_Events:\n  - functionName: OnHit\n  - functionName: OnStep\n  - functionName: OnFakeLocal\n  - functionName: OnPlain\n  - functionName: OnRecord\n  - functionName: OnGhost\n");
        Write("Assets/Clip.anim.meta", $"guid: {MotionGuid}\n");
        Write("Assets/Unit.prefab", $$"""
            --- !u!1 &1
            GameObject:
              m_Component:
              - component: {fileID: 2}
              - component: {fileID: 3}
            --- !u!111 &2
            Animation:
              m_GameObject: {fileID: 1}
              m_Animation: {fileID: 7400000, guid: {{MotionGuid}}, type: 2}
            --- !u!4 &3
            Transform:
              m_GameObject: {fileID: 1}
            """);
        Assert.Equal(5, Audit().Length);
        var details = Findings().Where(f => f.Code == "ANIM_EVENT_MISSING_RECEIVER").Select(f => f.Detail).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal([
            "OnFakeLocal on Assets/Unit.prefab fileID 1",
            "OnGhost on Assets/Unit.prefab fileID 1",
            "OnPlain on Assets/Unit.prefab fileID 1",
            "OnRecord on Assets/Unit.prefab fileID 1",
            "OnStep on Assets/Unit.prefab fileID 1"
        ], details);
    }

    [Fact]
    public void SkipAnimationEventMissingReceiverWhenAttachedViaGenericWrapper()
    {
        Write("Assets/Wrapper.cs", """
            class EventBridge : MonoBehaviour
            {
                void OnImpact(float force) { }
            }
            class UnattachedClass : MonoBehaviour
            {
                void OnUnused() { }
            }
            class FakeReceiver : MonoBehaviour
            {
                void OnFake() { }
            }
            class RegistryReceiver : MonoBehaviour
            {
                void OnRegistryHit() { }
            }
            static class ComponentHelper
            {
                public static T Attach<T>(this GameObject target) => target.AddComponent<T>();
                public static T GetOrAdd<T>(GameObject target) => target.AddComponent<T>();
                public static T UnusedWrapper<T>(this GameObject target) => target.AddComponent<T>();
                static bool CanAddComponent<T>() => true;
                static void Boot(GameObject go, ExternalRegistry registry)
                {
                    go.Attach<EventBridge>();
                    registry.GetOrAdd<RegistryReceiver>();
                    CanAddComponent<FakeReceiver>();
                }
            }
            """);
        Write("Assets/Wrapper.cs.meta", $"guid: {ScriptGuid}\n");
        Write("Assets/Clip.anim", "AnimationClip:\n  m_Events:\n  - functionName: OnImpact\n  - functionName: OnUnused\n  - functionName: OnFake\n  - functionName: OnRegistryHit\n  - functionName: OnMissing\n");
        Write("Assets/Clip.anim.meta", $"guid: {MotionGuid}\n");
        Write("Assets/Unit.prefab", $$"""
            --- !u!1 &1
            GameObject:
              m_Component:
              - component: {fileID: 2}
              - component: {fileID: 3}
            --- !u!111 &2
            Animation:
              m_GameObject: {fileID: 1}
              m_Animation: {fileID: 7400000, guid: {{MotionGuid}}, type: 2}
            --- !u!4 &3
            Transform:
              m_GameObject: {fileID: 1}
            """);
        Assert.Equal(4, Audit().Length);
        var details = Findings().Where(f => f.Code == "ANIM_EVENT_MISSING_RECEIVER").Select(f => f.Detail).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal([
            "OnFake on Assets/Unit.prefab fileID 1",
            "OnMissing on Assets/Unit.prefab fileID 1",
            "OnRegistryHit on Assets/Unit.prefab fileID 1",
            "OnUnused on Assets/Unit.prefab fileID 1"
        ], details);
    }

    [Fact]
    public void DynamicReceiverWithUnresolvedBaseAndConditionalAccess()
    {
        Write("Assets/Widget.cs", """
            class Widget : MonoBehaviour
            {
                void OnHit() { }
            }
            class FindReceiver : MonoBehaviour
            {
                void OnFindHit() { }
            }
            class Loader
            {
                void Attach(GameObject go)
                {
                    go?.AddComponent<Widget>();
                    UnityEngine.GameObject.Find("Unit").AddComponent<FindReceiver>();
                }
            }
            """);
        Write("Assets/Widget.cs.meta", $"guid: {ScriptGuid}\n");
        Write("Assets/Clip.anim", "AnimationClip:\n  m_Events:\n  - functionName: OnHit\n  - functionName: OnFindHit\n  - functionName: OnGhost\n");
        Write("Assets/Clip.anim.meta", $"guid: {MotionGuid}\n");
        Write("Assets/Unit.prefab", $$"""
            --- !u!1 &1
            GameObject:
              m_Component:
              - component: {fileID: 2}
              - component: {fileID: 3}
            --- !u!111 &2
            Animation:
              m_GameObject: {fileID: 1}
              m_Animation: {fileID: 7400000, guid: {{MotionGuid}}, type: 2}
            --- !u!4 &3
            Transform:
              m_GameObject: {fileID: 1}
            """);
        Assert.Equal(["ANIM_EVENT_MISSING_RECEIVER"], Audit());
        var details = Findings().Where(f => f.Code == "ANIM_EVENT_MISSING_RECEIVER").Select(f => f.Detail).ToArray();
        Assert.Equal(["OnGhost on Assets/Unit.prefab fileID 1"], details);
    }

    [Theory]
    [InlineData("Assets/DistanceField.shader", "TextMeshPro/Distance Field", false)]
    [InlineData("Assets/Overlay.shader", "Hidden/TextMeshPro/Overlay", false)]
    [InlineData("Assets/tmp_button.shader", "UI/Button", true)]
    [InlineData("Assets/Menu.shader", "Sample/Menu", true)]
    public void ExemptTextMeshProShadersFromUiPerRendererData(string path, string shaderName, bool finding)
    {
        BindMaterial(path);
        Write(path, $$"""
            Shader "{{shaderName}}" {
                Properties {
                    _MainTex ("Font Atlas", 2D) = "white" {}
                }
                SubShader {
                    ZTest [unity_GUIZTestMode]
                    Pass {}
                }
            }
            """);
        Assert.Equal(finding ? ["SHADER_UI_MISSING_PER_RENDERER_DATA"] : [], Audit());
    }

    [Fact]
    public void FlagStreamingAssetExistenceAndLineReads()
    {
        Write("Assets/Reader.cs", """
            class Reader {
                void Load() {
                    if (File.Exists(Application.streamingAssetsPath + "/list"))
                        File.ReadAllLines(Application.streamingAssetsPath + "/list");
                }
            }
            """);
        Assert.Equal(["WEBGL_STREAMING_ASSETS", "WEBGL_STREAMING_ASSETS"], Audit("--portability"));
    }

    [Fact]
    public void RespectDeviceGuardInSwitchSection()
    {
        Write("Assets/Input.cs", """
            class Input {
                void Read(int mode) {
                    switch (mode) {
                        case 1:
                            if (Keyboard.current == null) return;
                            var key = Keyboard.current.spaceKey;
                            break;
                    }
                }
            }
            """);
        Assert.Empty(Audit("--portability"));
    }

    [Fact]
    public void MatchPartiallyQualifiedPlayerApis()
    {
        Write("Assets/Player.cs", """
            class Player {
                void Run() {
                    var key = InputSystem.Keyboard.current.spaceKey;
                    IO.File.ReadAllBytes(Application.streamingAssetsPath);
                    Threading.Thread.Sleep(1);
                    OtherThreading.Thread.Sleep(1);
                }
            }
            """);
        Assert.Equal(["TOUCH_DEVICE_NULL", "WEBGL_STREAMING_ASSETS", "WEBGL_THREADING"], Audit("--portability"));
    }

    [Fact]
    public void PortabilityUsesPlayerBranchesAndDirectDeviceGuards()
    {
        Write("Assets/Editor/Tool.cs", "class Tool { void Run() => Task.Delay(10); }");
        Write("Assets/Input.cs", """
            class Input
            {
                static object key = Keyboard.current.spaceKey;
                static Input() { Mouse.current.position.ReadValue(); }
                void Load()
                {
            #if UNITY_EDITOR || UNITY_STANDALONE
                    Screen.SetResolution(800, 600, false);
                    Mouse.current.leftButton.ReadValue();
            #elif !UNITY_WEBGL
                    Task.Run(Load);
            #else
                    Task.Delay(10);
                    UniTask.Run(Load);
                    new System.Threading.Thread(Load);
                    Thread.Sleep(1);
                    var path = Path.Combine(Application.streamingAssetsPath, "level");
                    File.ReadAllBytes(path);
                    File.OpenRead(Application.streamingAssetsPath + "/level");
                    File.ReadAllText("level");
                    new FileStream(Application.streamingAssetsPath, FileMode.Open);
            #endif
            #if UNITY_ANDROID
                    Screen.SetResolution(800, 600, false);
                    Directory.Exists(Application.dataPath);
            #endif
                    Directory.Exists("Assets/Resources/Levels");
                    Directory.Exists(Application.persistentDataPath);
                    var button = Mouse.current?.leftButton;
                    if (Mouse.current != null) Mouse.current.leftButton.ReadValue();
                    if (Keyboard.current == null) return;
                    var down = Keyboard.current.spaceKey.isPressed;
                }
            }
            """);
        Assert.Empty(Audit());
        Assert.Equal(["DESKTOP_ASSET_DIRECTORY", "DESKTOP_ASSET_DIRECTORY", "DESKTOP_RESOLUTION",
            "TOUCH_DEVICE_NULL", "TOUCH_DEVICE_NULL", "WEBGL_STREAMING_ASSETS", "WEBGL_STREAMING_ASSETS",
            "WEBGL_STREAMING_ASSETS", "WEBGL_THREADING", "WEBGL_THREADING", "WEBGL_THREADING", "WEBGL_THREADING"], Audit("--portability"));
    }

    [Fact]
    public void ResolveNonPublicAnimationEventReceivers()
    {
        const string baseGuid = "33333333333333333333333333333333";
        const string controllerGuid = "44444444444444444444444444444444";
        Write("Assets/BaseReceiver.cs", """
            class MonoBehaviour { }
            class BaseReceiver : MonoBehaviour
            {
                private void OnBasePrivate() { }
                protected void OnBaseProtected(int step) { }
            }
            """);
        Write("Assets/BaseReceiver.cs.meta", $"guid: {baseGuid}\n");
        Write("Assets/Receiver.cs", """
            class Receiver : BaseReceiver
            {
                private void OnPrivate() { }
                protected void OnProtected(float weight) { }
                internal void OnInternal(string label) { }
                protected internal void OnProtectedInternal() { }
                private static void OnStatic() { }
            }
            """);
        Write("Assets/Receiver.cs.meta", $"guid: {ScriptGuid}\n");
        Write("Assets/Clip.anim", """
            AnimationClip:
              m_Events:
              - functionName: OnPrivate
              - functionName: OnProtected
              - functionName: OnInternal
              - functionName: OnProtectedInternal
              - functionName: OnBasePrivate
              - functionName: OnBaseProtected
              - functionName: OnStatic
              - functionName: OnMissing
            """);
        Write("Assets/Clip.anim.meta", $"guid: {MotionGuid}\n");
        Write("Assets/Rig.controller", $$"""
            --- !u!1102 &10
            AnimatorState:
              m_Motion: {fileID: 7400000, guid: {{MotionGuid}}, type: 2}
            """);
        Write("Assets/Rig.controller.meta", $"guid: {controllerGuid}\n");
        Write("Assets/Actor.prefab", $$"""
            --- !u!1 &1
            GameObject:
              m_Component:
              - component: {fileID: 2}
              - component: {fileID: 3}
            --- !u!95 &2
            Animator:
              m_GameObject: {fileID: 1}
              m_Controller: {fileID: 9100000, guid: {{controllerGuid}}, type: 2}
            --- !u!114 &3
            MonoBehaviour:
              m_GameObject: {fileID: 1}
              m_Script: {fileID: 11500000, guid: {{ScriptGuid}}, type: 3}
            """);
        Assert.Equal(2, Audit().Length);
        var details = Findings().Where(f => f.Code == "ANIM_EVENT_MISSING_RECEIVER").Select(f => f.Detail).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal([
            "OnMissing on Assets/Actor.prefab fileID 1",
            "OnStatic on Assets/Actor.prefab fileID 1"
        ], details);
    }

    public void Dispose() => Directory.Delete(root, true);
}

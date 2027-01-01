using System.Text;
using Cpp2Cs.Assets;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed partial class WaveTwoAssetTests
{
    const string OrderCode = "MONOSCRIPT_EXECUTION_ORDER_DRIFT";
    const string FaceCode = "TMP_FONT_FACEINFO_DRIFT";
    const string PipelineCode = "QUALITY_PIPELINE_ASSET_DRIFT";
    const string MaterialCode = "MATERIAL_SHADER_KEYWORD_DRIFT";
    const string UrpAssembly = "Unity.RenderPipelines.Universal.Runtime";
    const string UrpNamespace = "UnityEngine.Rendering.Universal";
    const string PipelineGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string ShaderGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    static byte[] Data(params object[] fields)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (object field in fields)
        {
            switch (field)
            {
                case int i: writer.Write(i); break;
                case long l: writer.Write(l); break;
                case float f: writer.Write(f); break;
                case byte[] bytes: writer.Write(bytes); break;
                case string s:
                    var utf8 = Encoding.UTF8.GetBytes(s);
                    writer.Write(utf8.Length);
                    writer.Write(utf8);
                    while (stream.Position % 4 != 0) writer.Write((byte)0);
                    break;
                default: throw new ArgumentException(nameof(fields));
            }
        }
        return stream.ToArray();
    }

    static byte[] Script(string name, int order, string ns = "Example", string assembly = "Assembly-CSharp") =>
        Data(name, order, new byte[16], name, ns, assembly + ".dll");

    void Retail()
    {
        const string version = "2020.3.1f1";
        WriteFile(Original, "globalgamemanagers", BuildSerializedFile(version, [], [], [], null,
            additional: [(1, 47, Data(0, 1, "Low", new byte[120], 1, 41L, 0), null)],
            externals: ["shared.assets"]));
        WriteFile(Original, "shared.assets", BuildSerializedFile(version, [], [], [], null, additional:
        [
            (10, 115, Script("Runner", -20), null),
            (11, 115, Script("Idle", 0), null),
            (12, 115, Script("TMP_FontAsset", 0, "TMPro", "Unity.TextMeshPro"), null),
            (13, 115, Script("UniversalRenderPipelineAsset", 0, UrpNamespace, UrpAssembly), null),
            (14, 115, Script("Renderer2DData", 0, UrpNamespace, UrpAssembly), null),
            (40, 114, Data(0, 0L, 1, 0, 12L, "Body", 101, 0, 0L, 0, "1.1.0", "", 0f, 0, 0L, 1, 0,
                "Family", "Regular", 16, 1f, 19.5f, 15f, 12f, 9f, 0f, -4f), null),
            (41, 114, Data(0, 0L, 1, 0, 13L, "Day", 6, 5, 1, 0, 0L, 1, 0, 42L, 0, 0, 1, 1, 1), null),
            (42, 114, Data(0, 0L, 1, 0, 14L, "Flat"), null),
            (43, 21, Data("Wall", 0, 50L, "", 0, 0, -1, 0, 0, 1, "_Albedo", 0, 80L, 1f, 1f, 0f, 0f), null)
        ]));
    }

    void Source(int order)
    {
        WriteText(Project, "Assets/Runner.cs", "namespace Example; class Runner {}");
        WriteText(Project, "Assets/Runner.cs.meta", $"MonoImporter:\n  executionOrder: {order}\n");
    }

    void Font(string metrics)
    {
        WriteText(Project, "Assets/Body.asset", """
            --- !u!114 &5
            MonoBehaviour:
              m_Script: {fileID: 11500000,
                guid: 71c1514a6bd24e1e882cebbe1904ce04, type: 3}
              m_Name: Body
              m_FaceInfo:
            """ + "\n" + metrics + "\n  other:\n    m_PointSize: 100\n--- !u!114 &6\nMonoBehaviour:\n  m_FaceInfo:\n    m_Scale: 17\n");
    }

    void Quality(int hdr, string renderer = "{fileID: 2}", int index = 0)
    {
        WriteText(Project, "ProjectSettings/QualitySettings.asset", $$"""
            --- !u!47 &1
            QualitySettings:
              m_CurrentQuality: 0
              m_QualitySettings:
              - name: Mobile
                customRenderPipeline: {fileID: 0}
                excludedTargetPlatforms: [Standalone]
              - name: Compact
                customRenderPipeline: {fileID: 1,
                  guid: {{PipelineGuid}}, type: 2}
                excludedTargetPlatforms: []
              m_PerPlatformDefaultQuality:
                Standalone: 1
            """);
        WriteText(Project, "Assets/Day.asset.meta", $"guid: {PipelineGuid}");
        WriteText(Project, "Assets/Day.asset", $$"""
            --- !u!114 &1
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: bf2edee5c58d82540a51f03df9d42094, type: 3}
              m_Name: Day
              m_RendererDataList:
              - {{renderer}}
              m_DefaultRendererIndex: {{index}}
              m_SupportsHDR: {{hdr}}
            --- !u!114 &2
            MonoBehaviour:
              m_Name: Flat
              m_Script: {fileID: 11500000, guid: 11145981673336645838492a2d98e247, type: 3}
            """);
    }

    void Wall(string keywords, long texture = 80, string include = "Flags.hlsl")
    {
        WriteText(Project, "Assets/Wall.mat", $$"""
            --- !u!21 &1
            Material:
              m_Name: Wall
              m_Shader: {fileID: 4800000,
                guid: {{ShaderGuid}}, type: 3}
            {{keywords}}
              m_InvalidKeywords:
              - UNUSED
              m_SavedProperties:
                m_TexEnvs:
                - _Albedo:
                    m_Texture: {fileID: {{texture}},
                      guid: cccccccccccccccccccccccccccccccc, type: 3}
            """);
        WriteText(Project, "Assets/Wall.shader.meta", $"guid: {ShaderGuid}");
        WriteText(Project, "Assets/Wall.shader", $$"""
            Shader "Sample/Wall" {
              SubShader { Pass {
                HLSLPROGRAM
                #include "{{include}}"
                #pragma multi_compile_fragment _ ROUGH
                // #pragma shader_feature OLD
                ENDHLSL
              } }
            }
            """);
        WriteText(Project, "Assets/Flags.hlsl", "#pragma shader_feature_local _ \\\nWET");
    }

    AssetItem[] Drift(bool retail = true)
    {
        RunAudit(retail ? ["--original", Original] : []);
        return Reports.Load<AssetReport>(Report).Items.Where(i =>
            i.Code is OrderCode or FaceCode or PipelineCode or MaterialCode).ToArray();
    }

    internal AssetItem[] MigrationFindings()
    {
        Retail();
        Source(0);
        Font("    m_LineHeight: 22");
        Quality(0);
        Wall("  m_ValidKeywords:\n  - OLD");
        return Drift();
    }

    [Fact]
    public void MatchOrdersByNamespaceAndDistinguishMissingFromChanged()
    {
        Retail();
        WriteText(Project, "Assets/Other/Runner.cs", "namespace Other; class Runner {}");
        WriteText(Project, "Assets/Other/Runner.cs.meta", "MonoImporter:\n  executionOrder: 50");
        var absent = Assert.Single(Drift());
        Assert.Contains("absent", absent.Detail);
        Assert.Contains("-20", absent.Detail);
        Source(-20);
        Assert.Empty(Drift());
        WriteText(Project, "Assets/Idle.cs", "namespace Example; class Idle {}");
        WriteText(Project, "Assets/Idle.cs.meta", "MonoImporter:\n  executionOrder: 5");
        var mismatch = Assert.Single(Drift());
        Assert.Equal("Assets/Idle.cs.meta", mismatch.Path);
        Assert.Contains("retail 0, restored 5", mismatch.Detail);
    }

    [Theory]
    [InlineData("Plugins", "Assembly-CSharp-firstpass")]
    [InlineData("Standard Assets", "Assembly-CSharp-firstpass")]
    [InlineData("Pro Standard Assets", "Assembly-CSharp-firstpass")]
    [InlineData("Plugins", "Effects")]
    [InlineData("Scripts/Plugins", "Assembly-CSharp")]
    public void MatchPartialScriptOrdersByAssemblyAndFile(string folder, string assembly)
    {
        WriteFile(Original, "scripts.assets", BuildSerializedFile("2022.3.0f1", [], [], [], null, additional:
        [
            (1, 115, Script("Runner", -20, assembly: assembly), null)
        ]));
        if (assembly == "Effects") WriteText(Project, $"Assets/{folder}/Effects.asmdef", """{"name":"Effects"}""");
        if (assembly != "Assembly-CSharp") WriteText(Project, "Assets/Runner.cs", "namespace Example; partial class Runner {}");
        string path = $"Assets/{folder}/Runtime/Runner.cs";
        WriteText(Project, path, "namespace Example; partial class Runner {} partial class Runner {}");
        WriteText(Project, path + ".meta", "MonoImporter:\n  executionOrder: 5");
        var mismatch = Assert.Single(Drift());
        Assert.Equal(path + ".meta", mismatch.Path);
        Assert.Contains("retail -20, restored 5", mismatch.Detail);
        WriteText(Project, $"Assets/{folder}/Other/Runner.cs", "namespace Example; partial class Runner {}");
        Assert.Empty(Drift());
    }

    [Fact]
    public void IgnoreFormattingAndCheckAllRuntimeMetricsInOneDocument()
    {
        Retail();
        Source(-20);
        Font("    m_PointSize: 16.0\n    m_LineHeight: 19.50001\n    m_Baseline: 1e-6");
        Assert.Empty(Drift());
        Font(string.Join('\n', PlayerData.Metrics.Select(key => $"    {key}: 8")));
        var face = Assert.Single(Drift());
        Assert.All(PlayerData.Metrics, key => Assert.Contains(key, face.Detail));
        Font("    m_CapLine: 8");
        Assert.StartsWith("MEDIUM:", Assert.Single(Drift()).Detail);
    }

    [Fact]
    public void ResolveQualityPlatformAndRendererSubAsset()
    {
        Retail();
        Source(-20);
        Quality(1);
        Assert.Empty(Drift());
        Quality(0, "{fileID: 0}", 2);
        string detail = Assert.Single(Drift()).Detail;
        Assert.Contains("Standalone tier Low -> Compact", detail);
        Assert.Contains("m_SupportsHDR 1 -> 0", detail);
        Assert.Contains("renderer[0] missing", detail);
        Assert.Contains("default renderer 0 -> 2", detail);
    }

    [Fact]
    public void SkipBinaryPipelineAndRendererButKeepKnownDrift()
    {
        Retail();
        Source(-20);
        const string rendererGuid = "dddddddddddddddddddddddddddddddd";
        Quality(0, $"{{fileID: 2, guid: {rendererGuid}, type: 2}}");
        WriteText(Project, "Assets/Flat.asset.meta", $"guid: {rendererGuid}");
        WriteFile(Project, "Assets/Flat.asset", new byte[64]);
        Assert.EndsWith("m_SupportsHDR 1 -> 0.", Assert.Single(Drift()).Detail);
        WriteFile(Project, "Assets/Day.asset", new byte[64]);
        Assert.Empty(Drift());
    }

    [Fact]
    public void ResolveSingleRendererBlockMapping()
    {
        Retail();
        Source(-20);
        Quality(1);
        string path = Path.Combine(Project, "Assets/Day.asset");
        File.WriteAllText(path, File.ReadAllText(path).ReplaceLineEndings("\n").Replace("m_RendererDataList:\n  - {fileID: 2}",
            "m_RendererData:\n    fileID: 2", StringComparison.Ordinal));
        Assert.Empty(Drift());
    }

    [Fact]
    public void CompareTextureBindingsIndependentlyOfVariantEvidence()
    {
        Retail();
        Source(-20);
        Wall("  m_ValidKeywords: [ROUGH,\n    WET, INSTANCING_ON, _NORMALMAP]");
        Assert.Empty(Drift());
        Wall("  m_ShaderKeywords: OLD", 0, "Unresolved.hlsl");
        Assert.Contains("_Albedo cleared", Assert.Single(Drift()).Detail);
        Wall("  m_ShaderKeywords: WET ROUGH\n    OLD FOG_LINEAR");
        Assert.EndsWith("keywords: OLD.", Assert.Single(Drift()).Detail);
    }

    [Fact]
    public void PreferTheRegisteredScriptOverAConflictingBundleCopy()
    {
        Source(-20);
        WriteFile(Original, "globalgamemanagers", BuildSerializedFile("2020.3.2f1", [], [], [], null, additional:
        [
            (1, 116, Data(0, 0, 1, 1, 10L), null)
        ], externals: ["scripts.assets"]));
        WriteFile(Original, "scripts.assets", BuildSerializedFile("2020.3.2f1", [], [], [], null, additional:
        [
            (10, 115, Script("Runner", 10), null)
        ]));
        var copy = BuildSerializedFile("2020.3.2f1", [], [], [], null, additional:
        [
            (10, 115, Script("Runner", -20), null)
        ]);
        WriteFile(Original, "copy.bundle", BuildUncompressedUnityFsBundle([("scripts.assets", copy, 4)]));
        Assert.Contains("retail 10, restored -20", Assert.Single(Drift()).Detail);
        File.Delete(Path.Combine(Original, "globalgamemanagers"));
        Assert.Empty(Drift());
    }

    [Fact]
    public void RespectEmbeddedPackagePrecedenceForOrdersAndKeywords()
    {
        WriteFile(Original, "scripts.assets", BuildSerializedFile("2022.3.0f1", [], [], [], null, additional:
        [
            (10, 115, Script("Runner", -20, "Example", "Effects"), null)
        ]));
        Wall("  m_ValidKeywords: [WET]", include: "Packages/com.example.effects/Flags.hlsl");
        WriteText(Project, "Packages/manifest.json", """{"dependencies":{"com.example.effects":"1.0.0"}}""");
        void Package(string folder, int order, string keyword)
        {
            WriteText(Project, folder + "/Effects.asmdef", """{"name":"Effects"}""");
            WriteText(Project, folder + "/Runner.cs", "namespace Example { class Runner {} }");
            WriteText(Project, folder + "/Runner.cs.meta", $"MonoImporter:\n  executionOrder: {order}\n");
            WriteText(Project, folder + "/Flags.hlsl", "#pragma multi_compile_local _ " + keyword);
        }
        Package("Library/PackageCache/com.example.effects@1.0.0", 1, "DRY");
        Assert.Equal([MaterialCode, OrderCode], Drift().Select(i => i.Code));
        Package("Packages/com.example.effects", -20, "WET");
        Assert.Empty(Drift());
    }

    [Fact]
    public void ReadUnityFiveTexturePairsBySlotName()
    {
        Retail();
        Source(-20);
        WriteText(Project, "Assets/Wall.mat", """
            --- !u!21 &1
            Material:
              m_Name: Wall
              m_SavedProperties:
                m_TexEnvs:
                - first:
                    name: _Detail
                  second:
                    m_Texture: {fileID: 80}
                - first:
                    name: _Albedo
                  second:
                    m_Texture: {fileID: 0}
            """);
        Assert.Contains("_Albedo cleared", Assert.Single(Drift()).Detail);
    }

    [Fact]
    public void AcceptTextureMapsAndRejectAmbiguousMaterialNames()
    {
        Retail();
        Source(-20);
        Wall("  m_ValidKeywords: []", 0);
        string mat = Path.Combine(Project, "Assets/Wall.mat");
        string mapped = File.ReadAllText(mat).Replace("- _Albedo:", "  _Albedo:", StringComparison.Ordinal);
        File.WriteAllText(mat, mapped);
        Assert.Contains("_Albedo cleared", Assert.Single(Drift()).Detail);
        WriteText(Project, "Assets/Copy.mat", mapped);
        Assert.Empty(Drift());
        File.Delete(Path.Combine(Project, "Assets/Copy.mat"));
        File.WriteAllText(mat, mapped.Replace("fileID: 0,", "fileID: 80,", StringComparison.Ordinal));
        Assert.Empty(Drift());
    }

    static byte[] Tree(params (byte Level, string Type, string Field, int Size)[] fields)
    {
        using var nodes = new MemoryStream();
        using var strings = new MemoryStream();
        int Offset(string value)
        {
            int start = (int)strings.Position;
            strings.Write(Encoding.UTF8.GetBytes(value + "\0"));
            return start;
        }
        foreach (var field in fields)
            nodes.Write(Data(field.Level << 16, Offset(field.Type), Offset(field.Field), field.Size, new byte[16]));
        return Data(fields.Length, (int)strings.Length, nodes.ToArray(), strings.ToArray(), 0);
    }

    [Fact]
    public void FollowNestedTypeTreeNamesInsteadOfAssumingMetricOffsets()
    {
        byte[] tree = Tree((1, "string", "m_Version", -1), (1, "FaceInfo", "m_FaceInfo", -1),
            (2, "string", "m_FamilyName", -1), (2, "float", "m_Scale", 4), (2, "int", "m_PointSize", 4),
            (2, "float", "m_Baseline", 4), (2, "float", "m_CapLine", 4), (2, "float", "m_AscentLine", 4),
            (2, "float", "m_DescentLine", 4), (2, "float", "m_MeanLine", 4), (2, "float", "m_LineHeight", 4));
        byte[] data = BuildSerializedFile("2022.3.0f1", [], [], [], null, additional:
        [
            (1, 115, Script("TMP_FontAsset", 0, "TMPro", "Unity.TextMeshPro"), null),
            (2, 114, Data(0, 0L, 1, 0, 1L, "Body", "1.2", "Family", 1f, 16, 0f, 12f, 15f, -4f, 9f, 20f), tree)
        ]);
        WriteFile(Original, "fonts.bundle", BuildUncompressedUnityFsBundle([("data", data, 4)]));
        Font("    m_DescentLine: -4\n    m_LineHeight: 18");
        Assert.EndsWith("m_LineHeight: 20 -> 18.", Assert.Single(Drift()).Detail);
        WriteFile(Original, "more.assets", data);
        Assert.Empty(Drift());
    }

    [Fact]
    public void CompareBoundTexturesByResolvedNameNotSerializedId()
    {
        var material = Data("Wall", 0, 50L, 0, 0, 0, 0, -1, 0, 0, 1, "_Albedo", 0, 7L, 1f, 1f, 0f, 0f);
        WriteFile(Original, "materials.assets", BuildSerializedFile("2022.3.1f1",
            [(7, 28, "Stone", 4, 4, 4, 1, 1, new byte[64], "", 0, 0)],
            [], [], null, additional: [(1, 21, material, null)]));
        Wall("  m_ValidKeywords: []", 2800000);
        const string meta = "guid: cccccccccccccccccccccccccccccccc";
        WriteText(Project, "Assets/Stone.png", "");
        WriteText(Project, "Assets/Stone.png.meta", meta);
        Assert.Empty(Drift());
        WriteText(Project, "Assets/Leaf.png", "");
        WriteText(Project, "Assets/Leaf.png.meta", meta);
        Assert.Empty(Drift());
        File.Delete(Path.Combine(Project, "Assets/Stone.png.meta"));
        Assert.Contains("_Albedo Stone -> Leaf", Assert.Single(Drift()).Detail);
    }

    [Fact]
    public void CheckDefaultTierAndFollowGraphicsFallbackWithTypedQualityData()
    {
        var quality = Tree((1, "int", "m_CurrentQuality", 4), (1, "vector", "m_QualitySettings", -1),
            (2, "Array", "Array", -1), (3, "int", "size", 4), (3, "QualitySetting", "data", -1),
            (4, "string", "name", -1), (4, "int", "pixelLightCount", 4),
            (4, "PPtr<MonoBehaviour>", "customRenderPipeline", 12));
        var pipeline = Tree((1, "vector", "m_RendererDataList", -1), (1, "int", "m_DefaultRendererIndex", 4),
            (1, "bool", "m_SupportsHDR", 1));
        WriteFile(Original, "shared.assets", BuildSerializedFile("2022.3.1f1", [], [], [], null, additional:
        [
            (1, 47, Data(0, 1, "Compact", 1, 0, 41L, 0), quality),
            (2, 115, Script("UniversalRenderPipelineAsset", 0, UrpNamespace, UrpAssembly), null),
            (41, 114, Data(0, 0L, 1, 0, 2L, "Day", 1, 0, 42L, 0, 1), pipeline)
        ]));
        Quality(1);
        string path = Path.Combine(Project, "ProjectSettings/QualitySettings.asset");
        string settings = File.ReadAllText(path).Replace("fileID: 1,", "fileID: 0,", StringComparison.Ordinal);
        File.WriteAllText(path, settings);
        Assert.Contains("missing or unresolved", Assert.Single(Drift()).Detail);
        WriteText(Project, "ProjectSettings/GraphicsSettings.asset",
            "GraphicsSettings:\n  m_CustomRenderPipeline:\n    fileID: 1\n    guid: " + PipelineGuid + "\n    type: 2");
        Assert.Empty(Drift());
        foreach (string value in new[] { "0", "'0' # default", "\"0\"" })
        {
            File.WriteAllText(path, settings.Replace("Standalone: 1", "Standalone: " + value, StringComparison.Ordinal));
            Assert.Contains("default index 1 -> 0", Assert.Single(Drift()).Detail);
        }
    }

    [Fact]
    public void IgnoreUnknownFontScriptsAndReportLostRuntimeFace()
    {
        Retail();
        Source(-20);
        Font("    m_PointSize: 0");
        string path = Path.Combine(Project, "Assets/Body.asset");
        string yaml = File.ReadAllText(path);
        File.WriteAllText(path, yaml.Replace("71c1514a6bd24e1e882cebbe1904ce04", ShaderGuid, StringComparison.Ordinal));
        Assert.Empty(Drift());
        File.WriteAllText(path, yaml.Replace("m_FaceInfo:", "m_AtlasWidth: 1024", StringComparison.Ordinal));
        Assert.Contains("no m_FaceInfo", Assert.Single(Drift()).Detail);
    }

    [Fact]
    public void OnlyVariantCheckRunsWithoutOriginal()
    {
        Source(1);
        Font("    m_Scale: 5");
        Quality(0);
        Wall("  m_ValidKeywords:\n  - WET\n  - OLD\n  - ROUGH", 0);
        Assert.Equal(MaterialCode, Assert.Single(Drift(false)).Code);
    }
}

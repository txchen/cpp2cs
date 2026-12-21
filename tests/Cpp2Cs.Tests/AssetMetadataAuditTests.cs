using System.Text.Json;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed class AssetMetadataAuditTests : IDisposable
{
    const string Guid = "1234567890abcdef1234567890abcdef";
    const string Reference = "{fileID: 2800000, guid: " + Guid + ", type: 3}";
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    string Project => Path.Combine(root, "Project");
    public void Dispose() => Directory.Delete(root, true);

    void Write(string relative, string contents)
    {
        string path = Path.Combine(Project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    void Texture(string name, string fields)
    {
        Write($"Assets/{name}.png", "");
        Write($"Assets/{name}.png.meta", $"guid: {Guid}\nTextureImporter:\n{fields}\n");
    }

    string[] Findings(string code)
    {
        string path = Path.Combine(root, "audit.json");
        int exit = Program.Main(["audit-assets", "--project", Project, "--report", path]);
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var items = json.RootElement.GetProperty("items");
        Assert.Equal(items.GetArrayLength() == 0 ? 0 : 2, exit);
        return [.. items.EnumerateArray().Where(i => i.GetProperty("code").GetString() == code)
            .Select(i => i.GetProperty("detail").GetString()!)];
    }

    [Theory]
    [InlineData("sRGBTexture", 1)]
    [InlineData("enableMipMap", 1)]
    [InlineData("textureType", 8)]
    [InlineData("textureCompression", 2)]
    [InlineData("textureCompression", 0)]
    public void FollowOnlyColorLookupTexturesInTheSameDocument(string field, int value)
    {
        Write("Assets/ExampleProfile.asset", $$"""
            --- !u!114 &1
            MonoBehaviour:
              m_Name: ColorLookup
              m_Texture: {{Reference}}
            --- !u!114 &2
            MonoBehaviour:
              m_Name: ExampleOther
              m_Texture: {{Reference}}
            --- !u!114 &3
            MonoBehaviour:
              m_EditorClassIdentifier: UnityEngine.Rendering.Universal.ColorLookup
              texture:
                m_OverrideState: 1
                m_Value: {{Reference}}
            """);
        Texture("ExampleLut", $"  {field}: {value}\n  platformSettings:\n  - buildTarget: Standalone\n    overridden: 0\n    textureCompression: 1");
        var details = Findings("LUT_INVALID_IMPORT_SETTINGS");
        Assert.Equal(value == 0 ? 0 : 2, details.Length);
        Assert.All(details, item => Assert.Contains(field, item));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    public void CheckDefaultLutCompressionByScriptGuid(int compression, int count)
    {
        Write("Assets/ExampleProfile.asset", $$"""
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: e021b4c809a781e468c2988c016ebbea, type: 3}
              texture:
                m_Value: {{Reference}}
            """);
        Texture("ExampleLut", $"  mipmaps:\n    sRGBTexture: 0\n    enableMipMap: 0\n  platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    textureCompression: {compression}");
        Assert.Equal(count, Findings("LUT_INVALID_IMPORT_SETTINGS").Length);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void CheckOnlyDataSlotsInLinearProjects(int linear, int srgb)
    {
        Write("ProjectSettings/ProjectSettings.asset", $"PlayerSettings:\n  m_ActiveColorSpace: {linear}");
        Texture("ExampleNormal", $"  mipmaps:\n    sRGBTexture: {srgb}");
        string[] data = ["_BumpMap", "_NormalMap", "_Mask", "_AlphaMask", "_BleedMask", "_RoughTex", "_MetallicGlossMap", "_OcclusionMap", "_Distortion_Map", "_NoiseDetail"];
        string[] slots = [.. data, "_MainTex", "_BaseMap", "_EmissionMap", "_MaskColor"];
        Write("Assets/ExampleWater.mat", "Material:\n  m_SavedProperties:\n    m_TexEnvs:\n" +
            string.Concat(slots.Select(slot => $"    - {slot}:\n        m_Texture: {Reference}\n")) +
            $"    - _NoiseOther:\n        m_Texture: {{fileID: 0, guid: {Guid}}}\n");
        var details = Findings("TEXTURE_LINEAR_MARKED_SRGB");
        if (linear == 1 && srgb == 1)
        {
            Assert.Equal(data.Length, details.Length);
            foreach (string slot in data) Assert.Contains(details, d => d.Contains(slot + " "));
        }
        else Assert.Empty(details);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public void IgnoreSrgbFlagForAlwaysLinearImporters(int textureType)
    {
        Write("ProjectSettings/ProjectSettings.asset", "PlayerSettings:\n  m_ActiveColorSpace: 1");
        Texture("ExampleNormal", $"  textureType: {textureType}\n  mipmaps:\n    sRGBTexture: 1");
        Write("Assets/ExampleWater.mat", $"Material:\n  m_SavedProperties:\n    m_TexEnvs:\n    - _BumpMap:\n        m_Texture: {Reference}\n");
        Assert.Empty(Findings("TEXTURE_LINEAR_MARKED_SRGB"));
    }

    [Theory]
    [InlineData("unity")]
    [InlineData("prefab")]
    public void RequireAnActiveLightWithAnExplicitZeroMask(string extension)
    {
        Write($"Assets/ExampleLight.{extension}", """
            --- !u!108 &10
            Light:
              m_Enabled: 1
              m_RenderingLayerMask: 0 # explicit
            --- !u!108 &11
            Light:
              m_Enabled: 0
              m_RenderingLayerMask: 0
            --- !u!108 &12
            Light:
              m_Enabled: 1
              m_RenderingLayerMask: 1
            --- !u!108 &13
            Light:
              m_Enabled: 1
            --- !u!23 &14
            MeshRenderer:
              m_RenderingLayerMask: 0
            --- !u!108 &15
            Light:
              m_GameObject: {fileID: 1}
              m_Enabled: 1
              m_RenderingLayerMask: 0
            --- !u!1 &1
            GameObject:
              m_IsActive: 0
            --- !u!4 &2
            Transform:
              m_GameObject: {fileID: 1}
            --- !u!1 &3
            GameObject:
              m_IsActive: 1
            --- !u!4 &4
            Transform:
              m_GameObject: {fileID: 3}
              m_Father: {fileID: 2}
            --- !u!108 &16
            Light:
              m_GameObject: {fileID: 3}
              m_Enabled: 1
              m_RenderingLayerMask: 0
            """);
        Assert.Contains("Light 10", Assert.Single(Findings("RENDERING_LAYER_MASK_ZERO")));
    }
}

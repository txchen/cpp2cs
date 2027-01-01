using System.IO.Compression;
using System.Text.Json;
using Cpp2Cs.Assets;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed partial class AssetMetadataAuditTests : IDisposable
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

    string[] Findings(string code) => [.. Audit().Where(i => i.Code == code).Select(i => i.Detail)];

    (string Code, string Detail)[] Audit(params string[] options)
    {
        string path = Path.Combine(root, "audit.json");
        int exit = Program.Main(["audit-assets", "--project", Project, "--report", path, .. options]);
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var items = json.RootElement.GetProperty("items");
        Assert.Equal(items.GetArrayLength() == 0 ? 0 : 2, exit);
        return [.. items.EnumerateArray().Select(i => (i.GetProperty("code").GetString()!, i.GetProperty("detail").GetString()!))];
    }

    [Fact]
    public void DecodeAlphaAcrossPngRowFiltersAndDataChunks()
    {
        string path = Path.Combine(root, "Filters.png");
        using var output = new MemoryStream();
        output.Write(ImageCodecs.EncodePng(2, 5, new byte[10], true).AsSpan(0, 33));
        using var data = new MemoryStream();
        using (var zlib = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
        {
            // Filtered RGBA rows alternate between alpha [0, 20] and [20, 0].
            zlib.Write([0, 0, 0, 0, 0, 0, 0, 0, 20]);
            zlib.Write([1, 0, 0, 0, 20, 0, 0, 0, 236]);
            zlib.Write([2, 0, 0, 0, 236, 0, 0, 0, 20]);
            zlib.Write([3, 0, 0, 0, 20, 0, 0, 0, 236]);
            zlib.Write([4, 0, 0, 0, 236, 0, 0, 0, 20]);
        }
        var bytes = data.ToArray();
        ImageCodecs.WriteChunk(output, "IDAT"u8, bytes.AsSpan(0, 5));
        ImageCodecs.WriteChunk(output, "IDAT"u8, bytes.AsSpan(5));
        ImageCodecs.WriteChunk(output, "IEND"u8, []);
        File.WriteAllBytes(path, output.ToArray());
        Assert.Equal(new byte[] { 0x66, 0x02 }, ImageCodecs.ReadPngVisibility(path, 2, 5, 8, 6));
    }

    byte[]? Visibility(int width, int height, byte depth, byte color, byte[] rows, byte[] transparency, byte interlace = 0)
    {
        string path = Path.Combine(root, "Mask.png");
        using var output = new MemoryStream();
        var header = ImageCodecs.EncodePng(width, height, new byte[width * height], true);
        output.Write(header.AsSpan(0, 8));
        header[24] = depth;
        header[25] = color;
        header[28] = interlace;
        ImageCodecs.WriteChunk(output, "IHDR"u8, header.AsSpan(16, 13));
        if (color == 3) ImageCodecs.WriteChunk(output, "PLTE"u8, [0, 0, 0, 255, 255, 255]);
        if (transparency.Length != 0) ImageCodecs.WriteChunk(output, "tRNS"u8, transparency);
        using var data = new MemoryStream();
        using (var zlib = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(rows);
        ImageCodecs.WriteChunk(output, "IDAT"u8, data.ToArray());
        ImageCodecs.WriteChunk(output, "IEND"u8, []);
        File.WriteAllBytes(path, output.ToArray());
        return ImageCodecs.ReadPngVisibility(path, width, height, depth, color);
    }

    [Fact]
    public void DecodePaletteAndColorKeyTransparency()
    {
        Assert.Equal(new byte[] { 2 }, Visibility(2, 1, 1, 3, [0, 0x40], [0]));
        Assert.Equal(new byte[] { 1 }, Visibility(2, 1, 8, 0, [0, 7, 9], [0, 9]));
        Assert.Equal(new byte[] { 2 }, Visibility(2, 1, 8, 2, [0, 1, 2, 3, 1, 2, 4], [0, 1, 0, 2, 0, 3]));
        Assert.Equal(new byte[] { 255 }, Visibility(8, 1, 1, 0, [0, 0], []));
    }

    [Fact]
    public void CompareBothBytesOfSixteenBitAlpha()
    {
        Assert.Equal(new byte[] { 2 }, Visibility(2, 1, 16, 4, [0, 0, 0, 8, 8, 0, 0, 8, 9], []));
    }

    [Fact]
    public void DecodeAllSevenAdam7Passes()
    {
        // Each pass contributes one or more rows to a diagonal from top left to bottom right.
        byte[] rows = [
            0, 1,
            0, 0,
            0, 0, 1,
            0, 0, 0, 0,
            0, 0, 1, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0
        ];
        Assert.Equal(new byte[] { 0x10, 0x11, 0x11, 0 }, Visibility(5, 5, 8, 0, rows, [0, 0], 1));
    }

    [Theory]
    [InlineData(1, 8, 0, "")]
    [InlineData(1, 9, 1, "")]
    [InlineData(0, 255, 0, "")]
    [InlineData(1, 255, 0, "textureType: 0")]
    [InlineData(1, 255, 1, "textureType: 8")]
    [InlineData(1, 255, 0, "alphaSource: 2")]
    [InlineData(1, 0, 1, "alphaSource: 0")]
    [InlineData(1, 255, 0, "", 3)]
    public void CheckTightOutlineAtVisibleEdge(int mesh, byte alpha, int expected, string setting, int mode = 1)
    {
        Texture("Icon", $$"""
              {{setting}}
              spriteMode: {{mode}}
              spriteMeshType: {{mesh}}
              spriteSheet:
                outline:
                - - {x: -1, y: -2}
                  - {x: 2, y: -2}
                  - {x: 2, y: 2}
                  - {x: -1, y: 2}
                physicsShape:
                - - {x: -2, y: -2}
                  - {x: 2, y: -2}
                  - {x: 2, y: 2}
                  - {x: -2, y: 2}
            """);
        byte[] pixels = new byte[16];
        pixels[0] = alpha;
        pixels[5] = 255;
        File.WriteAllBytes(Path.Combine(Project, "Assets/Icon.png"), ImageCodecs.EncodePng(4, 4, pixels, true));
        var details = Findings("SPRITE_OUTLINE_CLIPPED");
        Assert.Equal(expected, details.Length);
        if (expected != 0) Assert.Contains("(0, 0)", details[0]);
    }

    [Fact]
    public void DetectNotchInsideFullBoundsAndCombineOverlappingContoursPerSprite()
    {
        Texture("Sheet", """
              spriteMode: 2
              spriteSheet:
                sprites:
                - serializedVersion: 2
                  name: "Notched" # sprite
                  rect:
                    serializedVersion: 2
                    x: 1
                    y: 1
                    width: 4
                    height: 4
                  pivot: {x: 0, y: 1}
                  outline:
                  - - {x: -2, y: -2}
                    - {x: 2, y: -2}
                    - {x: 2, y: 2}
                    - {x: 0, y: 2}
                    - {x: 0, y: 0}
                    - {x: -1, y: 0}
                    - {x: -1, y: 2}
                    - {x: -2, y: 2}
                - name: Overlap
                  rect: {x: 5, y: 1, width: 4, height: 4}
                  outline:
                  - - {x: -2, y: -1}
                    - {x: 1, y: -1}
                    - {x: 1, y: 1}
                    - {x: -2, y: 1}
                  - - {x: -1, y: -1}
                    - {x: 1.5, y: -1}
                    - {x: 1.5, y: 1}
                    - {x: -1, y: 1}
                outline: []
            """);
        byte[] pixels = new byte[9 * 7];
        pixels[3 * 9 + 2] = 255;
        pixels[0] = 255;
        pixels.AsSpan(2 * 9 + 5, 4).Fill(255);
        File.WriteAllBytes(Path.Combine(Project, "Assets/Sheet.png"), ImageCodecs.EncodePng(9, 7, pixels, true));
        var detail = Assert.Single(Findings("SPRITE_OUTLINE_CLIPPED"));
        Assert.Contains("Sprite Notched outline", detail);
        Assert.Contains("(2, 3)", detail);
    }

    [Theory]
    [InlineData("prefab", "Library/PackageCache")]
    [InlineData("unity", "Packages")]
    public void CompareOnlyTopLevelFieldsOfResolvedPackageScripts(string extension, string packages)
    {
        string folder = $"{packages}/com.example.render";
        Write($"{folder}/View.cs.meta", $"guid: {Guid}\n");
        Write($"{folder}/View.cs", """
            using UnityEngine;
            using UnityEngine.Serialization;
            public class View : ViewBase
            {
                [SerializeField, FormerlySerializedAs("oldScale")] private float scale;
                [SerializeReference] private object settings;
                public int mode;
            #if EXAMPLE_FEATURE
                public int conditional;
            #endif
                public static int shared;
                [System.NonSerialized] public int transient;
                private bool privateFlag;
            }
            """);
        Write($"{folder}/ViewBase.cs", "public class ViewBase : UnityEngine.MonoBehaviour { public int inherited; }");
        Write($"Assets/View.{extension}", $$"""
            --- !u!114 &123
            MonoBehaviour:
              m_ObjectHideFlags: 0
              m_CorrespondingSourceObject: {fileID: 0}
              m_PrefabInstance: {fileID: 0}
              m_PrefabAsset: {fileID: 0}
              m_GameObject: {fileID: 1}
              m_Enabled: 1
              m_EditorHideFlags: 0
              m_Script: {fileID: 11500000, guid: {{Guid}}, type: 3}
              m_Name:
              m_EditorClassIdentifier:
              oldScale: 2
              scale: 2
              inherited: 1
              settings:
                nested: 1
              mode: 3
              conditional: 1
              customRule: 1
              shared: 1
              transient: 1
              privateFlag: 1
            --- !u!114 &124
            MonoBehaviour:
              m_Script: {fileID: 0}
              unrelated: 1
            """);
        var details = Findings("PREFAB_UNCONSUMED_PACKAGE_FIELD");
        Assert.Equal(4, details.Length);
        foreach (string field in new[] { "customRule", "shared", "transient", "privateFlag" })
            Assert.Contains(details, d => d.Contains($"&123 sets View.{field},"));
    }

    [Theory]
    [InlineData("class View : MissingBase { }", "")]
    [InlineData("class View : MonoBehaviour { }", "class View : OtherBase { }")]
    [InlineData("partial class View : MonoBehaviour { }", "#if OPTIONAL\npartial class View { public int unknown; }\n#endif")]
    [InlineData("#if OPTIONAL\nclass View : MonoBehaviour { public int unknown; }\n#else\nclass View : MonoBehaviour { }\n#endif", "")]
    public void SkipUncertainPackageFields(string source, string other)
    {
        Write("Packages/com.example/View.cs.meta", $"guid: {Guid}\n");
        Write("Packages/com.example/View.cs", source);
        Write("Packages/com.example/Z.cs", other);
        Write("Assets/View.prefab", $$"""
            --- !u!114 &123
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{Guid}}, type: 3}
              unknown: 1
            """);
        Assert.Empty(Findings("PREFAB_UNCONSUMED_PACKAGE_FIELD"));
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

using Cpp2Cs.Assets;
using Xunit;

namespace Cpp2Cs.Tests;

public class ImporterRulesTests
{
    static readonly ImporterRules Empty = ImporterRules.Load([]);

    static string Repair(ImporterRules rules, string file, string input, string fix, string audit)
    {
        var codes = new List<(string, string)>();
        string result = rules.Repair(Path.GetFullPath(file), input, (r, a) => codes.Add((r, a)));
        Assert.Equal([(fix, audit)], codes);
        Assert.Equal(result, rules.Repair(Path.GetFullPath(file), result, (_, _) => Assert.Fail("Repeated repair.")));
        return result;
    }

    [Fact]
    public void AudioQualityChangesOnlyRootAndDefaultSettings()
    {
        string input = "AudioImporter:\r\n  quality: 0.0\r\n  defaultSettings:\r\n    quality: 0.0\r\n  platformSettingOverrides:\r\n    Standalone:\r\n      compressionFormat: 0\r\n      quality: 0\r\n";
        Assert.Equal(input.Replace("quality: 0.0", "quality: 1"), Repair(Empty, "Tone.ogg.meta", input, "AUDIO_QUALITY_META", "AUDIO_META_QUALITY_ZERO"));
    }

    [Fact]
    public void SpriteMaskCutoffStaysInItsOwnDocument()
    {
        string input = "--- !u!331 &1\nSpriteMask:\n  m_MaskAlphaCutoff: 0.995\n--- !u!114 &2\nMonoBehaviour:\n  m_MaskAlphaCutoff: 1\n";
        Assert.Equal(input.Replace("0.995", "0.9"), Repair(Empty, "Panel.prefab", input, "ALPHA_CUTOFF", "SPRITE_MASK_CUTOFF_ONE"));
    }

    [Theory]
    [InlineData("Tone.wav.meta", "AudioImporter:\n  quality: 0\n")]
    [InlineData("Tone.ogg.meta", "AudioImporter:\n  anotherBlock:\n    quality: 0\n")]
    [InlineData("Notes.asset", "MonoBehaviour:\n  m_FaceInfo:\n    m_UnitsPerEM: 0\n")]
    [InlineData("Letters SDF Atlas.png.meta", "DefaultImporter:\n  alphaSource: 0\n")]
    [InlineData("Letters SDF Atlas.png.meta", "TextureImporter:\n  mipmaps:\n    sRGBTexture: 0\n  alphaUsage: 1\n  platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    textureFormat: 1\n    textureCompression: 0\n")]
    [InlineData("Grid.png.meta", "TextureImporter:\n  textureSettings:\n    filterMode: 1\n  textureCompression: 1\n")]
    public void LeavesUnrelatedSettingsAlone(string file, string text)
    {
        Assert.Equal(text, Empty.Repair(Path.GetFullPath(file), text, (_, _) => Assert.Fail("Unexpected repair.")));
    }

    [Theory]
    [InlineData("ColorLut.png.meta", false)]
    [InlineData("LUT_Day.png.meta", false)]
    [InlineData("DensityMap.png.meta", false)]
    [InlineData("CloudDensityMap.png.meta", false)]
    [InlineData("ScatterMap_01.png.meta", false)]
    [InlineData("PerlinNoise.png.meta", false)]
    [InlineData("ToonRamp.png.meta", false)]
    [InlineData("SkyGradient.png.meta", false)]
    [InlineData("Grid.png.meta", true)]
    [InlineData("Cramp.png.meta", true)]
    [InlineData("Flute.png.meta", true)]
    [InlineData("HeroSprite.png.meta", true)]
    public void ExemptDataLookupTexturesFromPixelArtLossyCompression(string file, bool flagged)
    {
        string stem = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(file));
        Assert.Equal(flagged, !ImporterRules.IsDataLookupTexture(stem));
    }

    [Fact]
    public void PointFilteringRemovesLossyCompressionFromPlatformSettings()
    {
        string input = "TextureImporter:\n  textureSettings:\n    filterMode: 0\n  platformSettings:\n  - serializedVersion: 3\n    buildTarget: DefaultTexturePlatform\n    textureCompression: 1\n  - serializedVersion: 3\n    buildTarget: Standalone\n    overridden: 1\n    textureFormat: 12\n    textureCompression: 2\n";
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string image = Path.Combine(dir.FullName, "Grid.png");
            File.WriteAllBytes(image, ImageCodecs.EncodePng(4, 4, new byte[64], false));
            Assert.Equal(input.Replace("Compression: 1", "Compression: 0").Replace("Compression: 2", "Compression: 0").Replace("Format: 12", "Format: 4"),
                Repair(ImporterRules.Load([image]), image + ".meta", input, "PIXEL_ART_META", "PIXEL_ART_LOSSY_COMPRESSION"));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyRepairActiveAtlasPlatform(bool active)
    {
        string input = "TextureImporter:\n  sRGBTexture: 0\n  platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    textureFormat: 1\n    textureCompression: 0\n  - buildTarget: Standalone\n    overridden: " + (active ? 1 : 0) + "\n    textureFormat: -1\n    textureCompression: 1\n";
        string path = Path.GetFullPath("Letters SDF Atlas.png.meta");
        if (active)
            Assert.Equal(input.Replace("textureFormat: -1", "textureFormat: 1").Replace("textureCompression: 1", "textureCompression: 0"),
                Repair(Empty, path, input, "TMP_SDF_META", "TMP_ATLAS_NOT_ALPHA8"));
        else Assert.Equal(input, Empty.Repair(path, input, (_, _) => Assert.Fail("Inactive override.")));
    }

    [Fact]
    public void DisabledPlatformDoesNotSupplyTheDefaultAtlasFormat()
    {
        const string input = "TextureImporter:\n  textureFormat: 4\n  textureCompression: 0\n  sRGBTexture: 0\n  platformSettings:\n  - buildTarget: Standalone\n    overridden: 0\n    textureFormat: -1\n    textureCompression: 1\n";
        Assert.Equal(input.Replace("textureFormat: 4", "textureFormat: 1"),
            Repair(Empty, "Letters SDF Atlas.png.meta", input, "TMP_SDF_META", "TMP_ATLAS_NOT_ALPHA8"));
    }

    [Fact]
    public void FontIndexesOnlyItsAtlasReferences()
    {
        const string guid = "aba00112233445566778899aabbccdde";
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string font = Path.Combine(dir, "Letters.asset");
            string input = $"%YAML 1.1\n--- !u!114 &1\nMonoBehaviour:\n  m_FaceInfo:\n    m_UnitsPerEM: 0\n  m_AtlasRenderMode: 4134\n  m_AtlasTextures:\n  - {{fileID: 2800000, guid: {guid}, type: 3}}\n";
            File.WriteAllText(font, input);
            var rules = ImporterRules.Load([font]);
            Assert.Equal(input.Replace("EM: 0", "EM: 1000"), Repair(rules, font, input, "TMP_SDF_META", "TMP_ZERO_UNITS_PER_EM"));
            string meta = $"guid: {guid}\nTextureImporter:\n  textureType: 0\n  alphaUsage: 0\n  isReadable: 0\n";
            foreach (string name in new[] { "Sheet.png.meta", "Letters SDF Atlas.tga.meta" })
            {
                var context = name.StartsWith("Sheet", StringComparison.Ordinal) ? rules : Empty;
                string result = Repair(context, name, meta, "TMP_SDF_META", "TMP_ATLAS_NOT_ALPHA8");
                Assert.Contains("alphaUsage: 1", result);
                Assert.Contains("sRGBTexture: 0", result);
                Assert.Contains("textureCompression: 0", result);
                Assert.Contains("textureFormat: 1", result);
                Assert.Contains("isReadable: 0", result);
            }
        }
        finally { Directory.Delete(dir, true); }
    }
}

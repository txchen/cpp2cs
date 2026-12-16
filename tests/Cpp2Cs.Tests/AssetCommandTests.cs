using System.Text.Json;
using Cpp2Cs.Assets;
using Xunit;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public sealed class AssetCommandTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    string Raw => Path.Combine(root, "raw");
    string Out => Path.Combine(root, "out");
    string Report => Path.Combine(root, "report.json");

    public AssetCommandTests() => Directory.CreateDirectory(Path.Combine(Raw, "Assets"));
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void StdoutIsOneJsonReportEvenOnFindings()
    {
        File.WriteAllText(Path.Combine(Raw, "Assets", "sample.ogg.meta"), "AudioImporter:\n  quality: 0\n");
        var previous = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            Assert.Equal(2, Program.Main(["audit-assets", "--project", Raw, "--report", "-"]));
            using var report = JsonDocument.Parse(output.ToString());
            Assert.Equal("AUDIO_META_QUALITY_ZERO", Assert.Single(Codes(report)));
            Assert.Equal(1, Program.Main(["audit-assets", "--project", Raw, "--json", "--write-manifest", Report]));
            Assert.False(File.Exists(Report));
        }
        finally { Console.SetOut(previous); }
    }

    [Fact]
    public void AuditAndRepairOnlyChangeTheCopy()
    {
        string clip = Path.Combine("Assets", "sound.ogg.meta");
        string mask = Path.Combine("Assets", "mask.prefab");
        string original = "fileFormatVersion: 2\nAudioImporter:\n  defaultSettings:\n    quality: 0\n";
        File.WriteAllText(Path.Combine(Raw, clip), original);
        File.WriteAllText(Path.Combine(Raw, mask), "%YAML 1.1\n--- !u!331 &1\nSpriteMask:\n  m_MaskAlphaCutoff: 1\n");
        File.WriteAllBytes(Path.Combine(Raw, "Assets", "sample.bytes"), [0, 1, 255]);
        string player = Directory.CreateDirectory(Path.Combine(root, "original")).FullName;
        File.WriteAllBytes(Path.Combine(player, "sprites.bundle"), SpriteIndexTests.Bundle(SpriteIndexTests.Serialized(), true));
        File.WriteAllText(Path.Combine(Raw, "Assets", "frame.asset"), SpriteIndexTests.Yaml);
        var ogg = OggHeaderTests.ValidClip;
        ogg[22] ^= 1;
        File.WriteAllBytes(Path.Combine(Raw, "Assets", "sound.ogg"), ogg);
        File.WriteAllBytes(Path.Combine(Raw, "Assets", "grid.png"), ImageCodecs.EncodePng(4, 4, new byte[64], false));
        File.WriteAllText(Path.Combine(Raw, "Assets", "grid.png.meta"), "TextureImporter:\n  filterMode: 0\n  textureCompression: 1\n");
        File.WriteAllText(Path.Combine(Raw, "Assets", "Letters SDF Atlas.tga.meta"), "TextureImporter:\n  sRGBTexture: 1\n");
        Assert.Equal(2, Program.Main(["audit-assets", "--project", Raw, "--original", player, "--report", Report]));
        using var before = JsonDocument.Parse(File.ReadAllBytes(Report));
        Assert.Equal(new[] { "AUDIO_META_QUALITY_ZERO", "AUDIO_OGG_CHANNEL_OR_CRC", "PIXEL_ART_LOSSY_COMPRESSION", "SPRITE_ATLAS_PADDING_LOST", "SPRITE_MASK_CUTOFF_ONE", "TMP_ATLAS_NOT_ALPHA8" }, Codes(before));
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Raw, "--out", Out, "--original", player, "--report", Report]));
        using var repaired = JsonDocument.Parse(File.ReadAllBytes(Report));
        Assert.Equal(new[] { "ALPHA_CUTOFF", "AUDIO_QUALITY_META", "OGG_HEADER_CRC", "PIXEL_ART_META", "SPRITE_PADDING", "TMP_SDF_META" }, Codes(repaired));
        Assert.Equal(original, File.ReadAllText(Path.Combine(Raw, clip)));
        Assert.Contains("quality: 1", File.ReadAllText(Path.Combine(Out, clip)));
        Assert.Equal(new byte[] { 0, 1, 255 }, File.ReadAllBytes(Path.Combine(Out, "Assets", "sample.bytes")));
        Assert.Equal(0, Program.Main(["audit-assets", "--project", Out, "--original", player, "--report", Report]));
        using var clean = JsonDocument.Parse(File.ReadAllBytes(Report));
        Assert.Empty(Codes(clean));
        string next = Path.Combine(root, "second");
        string embedded = Path.Combine(next, "reports", "repairs.json");
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Out, "--out", next, "--original", player, "--report", embedded]));
        using var repeated = JsonDocument.Parse(File.ReadAllBytes(embedded));
        Assert.Empty(Codes(repeated));
    }

    static string?[] Codes(JsonDocument doc) => doc.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()).ToArray();

    [Fact]
    public void RejectOverlappingTreesAndReports()
    {
        Assert.Equal(1, Program.Main(["repair-assets", "--raw", Raw, "--out", root]));
        Assert.Equal(1, Program.Main(["repair-assets", "--raw", Raw, "--out", Path.Combine(Raw, "stage")]));
        Assert.Equal(1, Program.Main(["audit-assets", "--project", Raw, "--report", Path.Combine(Raw, "result")]));
        Directory.CreateSymbolicLink(Out, Raw);
        Assert.Equal(1, Program.Main(["repair-assets", "--raw", Raw, "--out", Path.Combine(Out, "stage")]));
        Assert.False(Directory.Exists(Path.Combine(Raw, "stage")));
    }

    [Fact]
    public void RejectLinksInStagedProject()
    {
        File.WriteAllText(Report, "keep");
        File.CreateSymbolicLink(Path.Combine(Raw, "Assets", "linked"), Report);
        Assert.Equal(1, Program.Main(["repair-assets", "--raw", Raw, "--out", Out]));
        Assert.Equal("keep", File.ReadAllText(Report));
        Assert.False(Directory.Exists(Out));
    }

    [Fact]
    public void PackageIndexSkipsHiddenAndIgnoredDirectories()
    {
        string cache = Path.Combine(Raw, "Library", "PackageCache", "sample");
        foreach (string folder in new[] { "Runtime", ".hidden", "Samples~" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(cache, folder));
            File.WriteAllText(Path.Combine(dir.FullName, "Sample.dll.meta"), "");
        }
        Assert.Equal([Path.Combine(cache, "Runtime", "Sample.dll.meta")], AssetPaths.PackageScriptMetas(Raw));
        Assert.Empty(AssetPaths.ProjectFiles(Raw));
        Directory.CreateSymbolicLink(Path.Combine(cache, "linked"), root);
        Assert.Throws<InvalidDataException>(() => AssetPaths.PackageScriptMetas(Raw).ToArray());
    }

    [Fact]
    public void OnlyStagedFilesBecomeWritable()
    {
        string source = Path.Combine(Raw, "Assets", "readonly.bytes");
        File.WriteAllText(source, "sample");
        var attributes = File.GetAttributes(source);
        File.SetAttributes(source, attributes | FileAttributes.ReadOnly);
        try
        {
            Assert.Equal(0, Program.Main(["repair-assets", "--raw", Raw, "--out", Out]));
            Assert.True(File.GetAttributes(source).HasFlag(FileAttributes.ReadOnly));
            Assert.False(File.GetAttributes(Path.Combine(Out, "Assets", "readonly.bytes")).HasFlag(FileAttributes.ReadOnly));
        }
        finally { File.SetAttributes(source, attributes); }
    }

    [Fact]
    public void ReportCannotReplaceAnAssetInTheCopy()
    {
        string asset = Path.Combine("Assets", "existing.asset");
        File.WriteAllText(Path.Combine(Raw, asset), "keep");
        Assert.Equal(1, Program.Main(["repair-assets", "--raw", Raw, "--out", Out, "--report", Path.Combine(Out, asset)]));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(Raw, asset)));
        Assert.False(Directory.Exists(Out));
    }

    [Fact]
    public void RepairAssetsDryRunReportsWithoutModifyingOrCopying()
    {
        string clip = Path.Combine("Assets", "sound.ogg.meta");
        string mask = Path.Combine("Assets", "mask.prefab");
        string originalMeta = "fileFormatVersion: 2\nAudioImporter:\n  defaultSettings:\n    quality: 0\n";
        string originalMask = "%YAML 1.1\n--- !u!331 &1\nSpriteMask:\n  m_MaskAlphaCutoff: 1\n";
        File.WriteAllText(Path.Combine(Raw, clip), originalMeta);
        File.WriteAllText(Path.Combine(Raw, mask), originalMask);
        var ogg = OggHeaderTests.ValidClip;
        ogg[22] ^= 1;
        byte[] originalOgg = (byte[])ogg.Clone();
        File.WriteAllBytes(Path.Combine(Raw, "Assets", "sound.ogg"), ogg);
        string player = Directory.CreateDirectory(Path.Combine(root, "original")).FullName;
        File.WriteAllBytes(Path.Combine(player, "sprites.bundle"), SpriteIndexTests.Bundle(SpriteIndexTests.Serialized(), true));
        File.WriteAllText(Path.Combine(Raw, "Assets", "frame.asset"), SpriteIndexTests.Yaml);

        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Raw, "--dry-run", "--original", player, "--report", Report]));
        using var planned = JsonDocument.Parse(File.ReadAllBytes(Report));
        Assert.Equal("repair-assets", planned.RootElement.GetProperty("command").GetString());
        Assert.Equal(new[] { "ALPHA_CUTOFF", "AUDIO_QUALITY_META", "OGG_HEADER_CRC", "SPRITE_PADDING" }, Codes(planned));
        Assert.Equal(originalMeta, File.ReadAllText(Path.Combine(Raw, clip)));
        Assert.Equal(originalMask, File.ReadAllText(Path.Combine(Raw, mask)));
        Assert.Equal(originalOgg, File.ReadAllBytes(Path.Combine(Raw, "Assets", "sound.ogg")));
        Assert.False(Directory.Exists(Out));

        Directory.CreateDirectory(Out);
        string sentinel = Path.Combine(Out, "sentinel.txt");
        File.WriteAllText(sentinel, "preserve");
        Assert.Equal(1, Program.Main(["repair-assets", "--raw", Raw, "--out", Out, "--dry-run", "--report", sentinel]));
        Assert.Equal("preserve", File.ReadAllText(sentinel));
    }
}

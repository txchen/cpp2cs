using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cpp2Cs.Assets;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed partial class WaveTwoAssetTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    string Project => Path.Combine(root, "project");
    string Original => Path.Combine(root, "original");
    string Built => Path.Combine(root, "built");
    string Out => Path.Combine(root, "repaired");
    string Report => Path.Combine(root, "report.json");

    void WriteFile(string baseDir, string relative, byte[] bytes)
    {
        string path = Path.Combine(baseDir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    void WriteText(string baseDir, string relative, string text) =>
        WriteFile(baseDir, relative, Encoding.UTF8.GetBytes(text));

    string[] RunAudit(params string[] extra)
    {
        int status = Program.Main(["audit-assets", "--project", Project, "--report", Report, .. extra]);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Report));
        var codes = doc.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("code").GetString()!).ToArray();
        Assert.Equal(codes.Length == 0 ? 0 : 2, status);
        return codes;
    }

    [Fact]
    public void RequireDecodedOriginalAndReportTruncationAndFatalErrors()
    {
        Directory.CreateDirectory(Path.Combine(Project, "Assets"));
        WriteFile(Original, "old.assets", new byte[64]);
        string[] args = ["audit-assets", "--project", Project, "--original", Original, "--report", Report];
        Assert.Equal(0, Program.Main(args));
        Assert.Equal(2, Program.Main([.. args, "--require-original-coverage"]));
        var data = BuildSerializedFile("2022.3.0f1", [], [], [], (500, "Runner", 4.5f, "speed", true, -2, 0, 0));
        int offset = data.AsSpan().IndexOf(BinarySample.Words(unchecked((int)0x800000a1), 0, 4));
        BinarySample.Put(data, offset, 0);
        WriteFile(Original, "valid.assets", data);
        Assert.Equal(0, Program.Main([.. args, "--require-original-coverage"]));
        WriteFile(Original, "truncated.assets", data[..55]);
        Assert.Equal(2, Program.Main([.. args, "--require-original-coverage"]));
        Assert.Equal(new OriginalCoverage(3, 1, 1, 1, 5, 0), Reports.Load<AssetReport>(Report).OriginalCoverage);
    }

    sealed class SparseBundle(byte[] prefix, long padding) : MemoryStream(prefix)
    {
        public override long Length => base.Length + padding;
    }

    [Fact]
    public void RejectNegativeSliceLengthInLargeBundleNode()
    {
        const long padding = 3L << 30;
        byte[] prefix = BuildUncompressedUnityFsBundle([("CAB", new byte[48], 4)], padding);
        using var stream = new SparseBundle(prefix, padding);
        SerializedFile node = default;
        SpriteBundle.ReadNodes(stream, (file, _, _) => node = file);
        Assert.Equal(padding + 48, node.Length);
        Assert.Throws<InvalidDataException>(() => node.Slice(48, int.MinValue));
    }

    [Fact]
    public void AuditLargeBundlesWithoutKeepingTextureBytesOrUnmatchedFields()
    {
        const int count = 8192;
        byte[] file = BuildSerializedFile("2022.3.0f1",
            [(2, 28, "Image", 1, 1, 4, 0, 1, [], "archive:/CAB/data.resS", 16, 4),
             (3, 28, "SampleInline", 1, 1, 4, 0, 1, [1, 2, 3, 4], "", 0, 0)],
            [], [], (100, "Runner", 2.5f, new string('x', 256), true, -2, 0, 0), count);
        int label = file.AsSpan().IndexOf(BinarySample.Words(unchecked((int)0x80000348), 6, -1));
        BinarySample.Put(file, label, 0);
        byte[] resource = new byte[1024 * 1024];
        resource[16] = 42;
        WriteFile(Original, "one.bundle", BuildUncompressedUnityFsBundle([("CAB", file, 4), ("data.resS", resource, 0)]));
        var index = PlayerData.Load(Original, new HashSet<long> { 100 });
        Assert.All(index.Textures, t => Assert.True(t.Payload is { Length: 4, Data: null }));
        Assert.Equal("speed", Assert.Single(Assert.Single(index.MonoBehaviours).Value).Key);
        Assert.Equal(4L * count, index.TruncatedFields);

        const string guid = "0123456789abcdef0123456789abcdef";
        WriteText(Project, "Assets/Runner.cs", "public class Runner { public float speed; }");
        WriteText(Project, "Assets/Runner.cs.meta", $"guid: {guid}");
        WriteText(Project, "Assets/One.unity", $"--- !u!114 &100\nMonoBehaviour:\n  m_Script: {{fileID: 11500000, guid: {guid}}}\n");
        Assert.Contains("MONOBEHAVIOUR_FIELD_DROPPED", RunAudit("--original", Original));
        WriteFile(Original, "two.assets", file);
        Assert.DoesNotContain("MONOBEHAVIOUR_FIELD_DROPPED", RunAudit("--original", Original));
        Assert.Equal(new OriginalCoverage(2, 2, 0, 0, 8L * count, count), Reports.Load<AssetReport>(Report).OriginalCoverage);
    }

    [Fact]
    public void RestoreOnlyAlignedColorTexturesWithUniqueOriginalEvidence()
    {
        var serialized = BuildSerializedFile("2022.3.0f1", [
            (1L, 28, "Wall", 8, 8, 12, 1, 1, new byte[64], "", 0UL, 0u),
            (2L, 28, "Letters", 8, 8, 12, 1, 1, new byte[64], "", 0UL, 0u),
            (3L, 28, "Tile", 8, 8, 12, 1, 1, new byte[64], "", 0UL, 0u),
            (4L, 28, "Tile", 8, 8, 4, 1, 1, new byte[256], "", 0UL, 0u),
            (5L, 28, "Panel", 8, 8, 12, 1, 1, new byte[64], "", 0UL, 0u)
        ], [], [], null);
        WriteFile(Original, "shared.assets", serialized);
        const string meta = """
            guid: 11111111111111111111111111111111
            TextureImporter:
              textureType: 0
              isReadable: 0
              textureSettings:
                filterMode: 1
              platformSettings:
              - buildTarget: Standalone
                overridden: 1
                textureFormat: 4
                textureCompression: 0
              - buildTarget: Android
                overridden: 0
                textureFormat: 4
                textureCompression: 0
            """;
        var png = ImageCodecs.EncodePng(8, 8, new byte[256], false);
        foreach (var (index, name) in new[] { "Wall", "Letters", "Tile", "Other", "Panel" }.Index())
        {
            string settings = meta.Replace(new string('1', 32), new string((char)('1' + index), 32));
            if (name == "Letters") settings = settings.Replace("isReadable: 0", "isReadable: 1");
            WriteFile(Project, $"Assets/{name}.png", png);
            WriteText(Project, $"Assets/{name}.png.meta", settings);
        }
        WriteText(Project, "Assets/Menu.prefab", """
            --- !u!222 &2
            CanvasRenderer:
              m_GameObject: {fileID: 1}
            --- !u!114 &3
            MonoBehaviour:
              m_GameObject: {fileID: 1}
              m_Texture: {fileID: 2800000, guid: 55555555555555555555555555555555, type: 3}
            """);
        Assert.Equal(["TEXTURE_UNCOMPRESSED_EXPANSION"], RunAudit("--original", Original));
        string[] args = ["repair-assets", "--raw", Project, "--original", Original, "--report", Report];
        Assert.Equal(0, Program.Main([.. args, "--dry-run"]));
        Assert.Empty(Reports.Load<AssetReport>(Report).Items);
        Assert.Equal(0, Program.Main([.. args, "--dry-run", "--restore-compression"]));
        var plan = Reports.Load<AssetReport>(Report);
        Assert.Equal("TEXTURE_COMPRESSION_RESTORE", Assert.Single(plan.Items).Code);
        Assert.Equal(0, Program.Main([.. args, "--out", Out, "--restore-compression"]));
        Assert.Equal(plan.Items, Reports.Load<AssetReport>(Report).Items);
        Assert.Equal(meta, File.ReadAllText(Path.Combine(Project, "Assets/Wall.png.meta")));
        int android = meta.IndexOf("  - buildTarget: Android", StringComparison.Ordinal);
        string expected = meta[..android].Replace("Format: 4", "Format: 12").Replace("Compression: 0", "Compression: 1") + meta[android..];
        Assert.Equal(expected, File.ReadAllText(Path.Combine(Out, "Assets/Wall.png.meta")));
        Assert.Equal(0, Program.Main(["audit-assets", "--project", Out, "--original", Original]));
    }

    [Fact]
    public void PreserveMultiWordTextureBuildTarget()
    {
        WriteFile(Project, "Assets/Tile.png", ImageCodecs.EncodePng(5, 4, new byte[80], false));
        WriteText(Project, "Assets/Tile.png.meta", """
            TextureImporter:
              platformSettings:
              - buildTarget: Windows Store Apps
                overridden: 1
                textureFormat: 12
            """);
        RunAudit();
        Assert.StartsWith("Windows Store Apps:", Assert.Single(Reports.Load<AssetReport>(Report).Items).Detail);
    }

    [Fact]
    public void DistinguishLargeSheetsFromPixelArtAndCheckActiveBlockSettings()
    {
        byte[] header = ImageCodecs.EncodePng(4, 4, new byte[64], false)[..26];
        void Image(string name, int size, string settings)
        {
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(16), size);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(20), size);
            WriteFile(Project, $"Assets/{name}.png", header);
            WriteText(Project, $"Assets/{name}.png.meta", "TextureImporter:\n" + settings);
        }
        Image("Sheet", 2048, "  filterMode: 0\n  textureCompression: 1\n");
        Image("Sky", 4096, "  textureCompression: 0\n");
        Image("Detail", 2048, "  textureType: 1\n  textureCompression: 0\n");
        Image("Rock", 125, "  platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    textureFormat: 25\n");
        Image("Brick", 127, "  textureFormat: -1\n  crunchedCompression: 1\n");
        Image("Dust", 127, "  platformSettings:\n  - buildTarget: Standalone\n    overridden: 0\n    textureFormat: 12\n");
        Assert.Equal(["TEXTURE_BLOCK_MISALIGNED", "TEXTURE_BLOCK_MISALIGNED", "TEXTURE_UNCOMPRESSED_EXPANSION"], RunAudit());
    }

    [Fact]
    public void DecodeBc6hBlocksAndWriteValidOpenExr()
    {
        ulong lo = 3UL | (1023UL << 5) | (512UL << 15) | (0UL << 25) | (1023UL << 35) | (512UL << 45) | (0UL << 55);
        byte[] block = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(block, lo);

        Span<ushort> rgb = stackalloc ushort[16 * 3];
        ImageCodecs.DecodeBc6hBlock(block, signed: false, rgb);
        Assert.Equal((ushort)((0xFFFF * 31) >> 6), rgb[0]);
        Assert.True(rgb[1] > 0);
        Assert.Equal((ushort)0, rgb[2]);

        byte[] reserved = new byte[16];
        reserved[0] = 0x1F;
        ImageCodecs.DecodeBc6hBlock(reserved, signed: false, rgb);
        Assert.All(rgb.ToArray(), v => Assert.Equal((ushort)0, v));

        byte[] halfPixels = ImageCodecs.DecodeHdrToRgbHalf(24, 4, 4, 1, block);
        Assert.Equal(4 * 4 * 6, halfPixels.Length);
        string exrPath = Path.Combine(root, "probe.exr");
        ImageCodecs.WriteRgbHalfExr(exrPath, halfPixels, 4, 4);
        byte[] exr = File.ReadAllBytes(exrPath);
        Assert.Equal(20000630u, BinaryPrimitives.ReadUInt32LittleEndian(exr));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(exr.AsSpan(4)));
        Assert.Contains("channels", Encoding.ASCII.GetString(exr));

        Assert.Throws<InvalidDataException>(() => ImageCodecs.DecodeHdrToRgbHalf(24, 4, 4, 1, block[..8]));
        Assert.Throws<InvalidDataException>(() => ImageCodecs.DecodeHdrToRgbHalf(17, 0, 4, 1, block));
        // Validate before allocating: huge dimensions with tiny payload throw InvalidDataException cleanly
        Assert.Throws<InvalidDataException>(() => ImageCodecs.DecodeHdrToRgbHalf(17, 16384, 16384, 6, block));
    }

    [Fact]
    public void DecodeMipmappedSixFaceHdrCubemapReadsAllSixBaseFaces()
    {
        // 6 faces, 4x4 RGBAHalf, 3 mips per face: mip0=4x4 (128B), mip1=2x2 (32B), mip2=1x1 (8B) -> 168B/face
        const int faceStride = (4 * 4 + 2 * 2 + 1 * 1) * 8;
        byte[] payload = new byte[6 * faceStride];
        for (int face = 0; face < 6; face++)
        {
            int faceOff = face * faceStride;
            Half faceR = (Half)(face + 1);
            for (int p = 0; p < 16; p++)
                BinaryPrimitives.WriteHalfLittleEndian(payload.AsSpan(faceOff + p * 8, 2), faceR);
            // Fill mip 1 & 2 with sentinel 999
            for (int p = 16; p < 21; p++)
                BinaryPrimitives.WriteHalfLittleEndian(payload.AsSpan(faceOff + p * 8, 2), (Half)999f);
        }

        byte[] decoded = ImageCodecs.DecodeHdrToRgbHalf(17, 4, 4, 6, payload, mipCount: 3);
        Assert.Equal(4 * 4 * 6 * 6, decoded.Length);
        for (int face = 0; face < 6; face++)
        {
            int pixelOffset = face * 4 * 4 * 6;
            Half r = BinaryPrimitives.ReadHalfLittleEndian(decoded.AsSpan(pixelOffset, 2));
            Assert.Equal((Half)(face + 1), r);
        }
    }

    [Fact]
    public void AuditAndRepairHdrPixelArtRuntimeInitTmpAtlasResourcesAndMonoBehaviour()
    {
        const string probeGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string atlasGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string pixelGuid = "cccccccccccccccccccccccccccccccc";
        const string runnerGuid = "11111111222222223333333344444444";
        const string otherGuid = "55555555666666667777777788888888";

        byte[] bc6hBlock = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(bc6hBlock, 3UL | (512UL << 5) | (512UL << 35));
        WriteFile(Original, "probes.resS", bc6hBlock);

        byte[] origSf = BuildSerializedFile(
            unityVersion: "2022.3.0f1",
            textures: [
                (10L, 89, "EnvProbe", 4, 4, 24, 1, 1, [], "probes.resS", 0UL, 16u),
                (11L, 28, "PixelTile", 2, 2, 4, 0, 1, new byte[16], "", 0UL, 0u),
                (12L, 28, "HeroFont Atlas", 2, 2, 1, 1, 1, [0, 128, 255, 64], "", 0UL, 0u),
                (13L, 28, "IconTex", 2, 2, 4, 1, 1, new byte[16], "", 0UL, 0u)
            ],
            resources: [("ui/icon", 0, 13L)],
            runtimeInits: [
                ("Game.Core", "Game", "Boot", "InitA", 1),
                ("Game.Core", "Game", "Boot", "InitB", 2)
            ],
            monoBehaviour: (500L, "Runner", 2.5f, "*missing", true, (sbyte)-1, 2, 1234L));
        WriteFile(Original, "sharedassets0.assets", origSf);

        byte[] builtSf = BuildSerializedFile(
            unityVersion: "2022.3.0f1",
            textures: [],
            resources: [],
            runtimeInits: [("Game.Core", "Game", "Boot", "InitA", 1)],
            monoBehaviour: null);
        WriteFile(Built, "globalgamemanagers", builtSf);

        byte[] dummy8BitPng = ImageCodecs.EncodePng(2, 2, new byte[16], alpha8: false);
        WriteFile(Project, "Assets/Probes/EnvProbe.png", dummy8BitPng);
        WriteText(Project, "Assets/Probes/EnvProbe.png.meta", $"fileFormatVersion: 2\nguid: {probeGuid}\n");

        WriteFile(Project, "Assets/Sprites/PixelTile.png", dummy8BitPng);
        WriteText(Project, "Assets/Sprites/PixelTile.png.meta", $"fileFormatVersion: 2\nguid: {pixelGuid}\nTextureImporter:\n  textureCompression: 1\n");

        WriteFile(Project, "Assets/Art/IconTex.png", dummy8BitPng);
        WriteText(Project, "Assets/Art/IconTex.png.meta", "fileFormatVersion: 2\nguid: dddddddddddddddddddddddddddddddd\n");

        WriteText(Project, "Assets/Scripts/Runner.cs", "public class Runner {}");
        WriteText(Project, "Assets/Scripts/Runner.cs.meta", $"fileFormatVersion: 2\nguid: {runnerGuid}\n");
        WriteText(Project, "Assets/Scripts/OtherScript.cs", "public class OtherScript {}");
        WriteText(Project, "Assets/Scripts/OtherScript.cs.meta", $"fileFormatVersion: 2\nguid: {otherGuid}\n");

        WriteText(Project, "Assets/Fonts/HeroFont.asset", $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Name: HeroFont
              atlas: {fileID: 2800000, guid: {{atlasGuid}}, type: 3}
            """);

        WriteText(Project, "Assets/Scenes/Main.unity", $$"""
            %YAML 1.1
            --- !u!114 &500
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{runnerGuid}}, type: 3}
              m_Name: Runner
              m_EditorClassIdentifier:
            """);

        // Second scene with SAME local ID 500 but DIFFERENT script -> must NOT be modified!
        WriteText(Project, "Assets/Scenes/Other.unity", $$"""
            %YAML 1.1
            --- !u!114 &500
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{otherGuid}}, type: 3}
              m_Name: Other
              m_EditorClassIdentifier:
            """);

        var codes = RunAudit("--original", Original, "--built-data", Built);
        Assert.Contains("HDR_CUBEMAP_CLIPPED_TO_UNORM", codes);
        Assert.Contains("PIXEL_ART_LOSSY_COMPRESSION", codes);
        Assert.Contains("RUNTIME_INIT_ON_LOAD_MISSING", codes);
        Assert.Contains("TMP_ATLAS_MISSING", codes);
        Assert.Contains("RESOURCE_PATH_MISPLACED", codes);
        Assert.Contains("MONOBEHAVIOUR_FIELD_DROPPED", codes);

        string dryReport = Path.Combine(root, "dry-repairs.json");
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Project, "--dry-run", "--original", Original, "--report", dryReport]));
        using var dryDoc = JsonDocument.Parse(File.ReadAllBytes(dryReport));
        var dryItems = dryDoc.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => (i.GetProperty("code").GetString()!, i.GetProperty("path").GetString()!, i.GetProperty("detail").GetString()!)).ToArray();
        Assert.Contains(dryItems, i => i.Item1 == "HDR_PROBE_EXR");
        Assert.Contains(dryItems, i => i.Item1 == "TMP_ATLAS_RESTORE");
        Assert.Contains(dryItems, i => i.Item1 == "RESOURCE_PATH_RESTORE");
        Assert.Contains(dryItems, i => i.Item1 == "MONOBEHAVIOUR_FIELD_RESTORE");
        Assert.True(File.Exists(Path.Combine(Project, "Assets/Art/IconTex.png")));
        Assert.False(File.Exists(Path.Combine(Project, "Assets/Resources/ui/icon.png")));
        Assert.False(Directory.Exists(Out));

        int repairStatus = Program.Main(["repair-assets", "--raw", Project, "--out", Out, "--original", Original, "--report", Report]);
        Assert.Equal(0, repairStatus);
        using var repDoc = JsonDocument.Parse(File.ReadAllBytes(Report));
        var repairedItems = repDoc.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => (i.GetProperty("code").GetString()!, i.GetProperty("path").GetString()!, i.GetProperty("detail").GetString()!)).ToArray();
        Assert.Equal(dryItems, repairedItems);
        var repairedCodes = repairedItems.Select(i => i.Item1).ToArray();
        Assert.Contains("HDR_PROBE_EXR", repairedCodes);
        Assert.Contains("TMP_ATLAS_RESTORE", repairedCodes);
        Assert.Contains("RESOURCE_PATH_RESTORE", repairedCodes);
        Assert.Contains("MONOBEHAVIOUR_FIELD_RESTORE", repairedCodes);

        // HDR EXR replaced PNG and kept GUID
        string exrFile = Path.Combine(Out, "Assets/Probes/EnvProbe.exr");
        Assert.True(File.Exists(exrFile));
        Assert.False(File.Exists(Path.Combine(Out, "Assets/Probes/EnvProbe.png")));
        Assert.Contains(probeGuid, File.ReadAllText(exrFile + ".meta"));

        // TMP atlas PNG & meta with exact missing GUID
        string atlasPng = Path.Combine(Out, "Assets/Fonts/HeroFont Atlas.png");
        Assert.True(File.Exists(atlasPng));
        Assert.True(ImageCodecs.TryReadPngBitDepth(atlasPng, out int aw, out int ah, out byte abd, out _));
        Assert.Equal((2, 2, (byte)8), (aw, ah, abd));
        Assert.Contains(atlasGuid, File.ReadAllText(atlasPng + ".meta"));

        // ResourceManager path MOVED (not duplicated!) and all .meta GUIDs are unique
        Assert.True(File.Exists(Path.Combine(Out, "Assets/Resources/ui/icon.png")));
        Assert.False(File.Exists(Path.Combine(Out, "Assets/Art/IconTex.png")));
        var allMetaGuids = Directory.GetFiles(Out, "*.meta", SearchOption.AllDirectories)
            .Select(p => Regex.Match(File.ReadAllText(p), @"(?m)^guid:[ \t]*([0-9a-fA-F]{32})\b").Groups[1].Value)
            .Where(g => g.Length != 0)
            .ToArray();
        Assert.Equal(allMetaGuids.Length, allMetaGuids.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // MonoBehaviour fields restored ONLY on matching script (Runner), with signed SInt8, quoted YAML string, and external PPtr skipped
        string sceneText = File.ReadAllText(Path.Combine(Out, "Assets/Scenes/Main.unity"));
        Assert.Contains("  speed: 2.5", sceneText);
        Assert.Contains("  label: \"*missing\"", sceneText);
        Assert.Contains("  enabledFlag: 1", sceneText);
        Assert.Contains("  signedByte: -1", sceneText);
        Assert.DoesNotContain("extRef:", sceneText);

        // Verify YAML control-character escaping (Item 5)
        string escaped = PlayerAssetChecks.FormatYamlString("a\0b");
        Assert.Equal("\"a\\0b\"", escaped);
        Assert.DoesNotContain('\0', escaped);

        // Two-scene collision negative test (Item 4): two scenes with SAME Runner script & pathID 500 must be skipped!
        string collisionProject = Path.Combine(root, "proj_collide");
        string collisionOut = Path.Combine(root, "out_collide");
        WriteText(collisionProject, "Assets/Scripts/Runner.cs", "public class Runner {}");
        WriteText(collisionProject, "Assets/Scripts/Runner.cs.meta", $"fileFormatVersion: 2\nguid: {runnerGuid}\n");
        string collideYaml = $$"""
            %YAML 1.1
            --- !u!114 &500
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{runnerGuid}}, type: 3}
              m_Name: Runner
              m_EditorClassIdentifier:
            """;
        WriteText(collisionProject, "Assets/Scenes/SceneA.unity", collideYaml);
        WriteText(collisionProject, "Assets/Scenes/SceneB.unity", collideYaml);
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", collisionProject, "--out", collisionOut, "--original", Original]));
        Assert.DoesNotContain("speed:", File.ReadAllText(Path.Combine(collisionOut, "Assets/Scenes/SceneA.unity")));
        Assert.DoesNotContain("speed:", File.ReadAllText(Path.Combine(collisionOut, "Assets/Scenes/SceneB.unity")));
    }

    [Fact]
    public void RejectPathTraversalInTmpAtlasNameAndResolveBundleRelativeResS()
    {
        // 1. TMP atlas path traversal negative test (Item 1): texture named "../escape" must NEVER write outside staging root
        const string badAtlasGuid = "99999999888888887777777766666666";
        byte[] badSf = BuildSerializedFile(
            unityVersion: "2022.3.0f1",
            textures: [(10L, 28, "../escape", 2, 2, 1, 1, 1, [255, 255, 255, 255], "", 0UL, 0u)],
            resources: [], runtimeInits: [], monoBehaviour: null);
        string badOrig = Path.Combine(root, "orig_traversal");
        WriteFile(badOrig, "sharedassets0.assets", badSf);
        WriteText(Project, "Assets/Fonts/BadFont.asset", $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Name: ../escape
              atlas: {fileID: 2800000, guid: {{badAtlasGuid}}, type: 3}
            """);
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Project, "--out", Out, "--original", badOrig]));
        Assert.False(File.Exists(Path.Combine(Out, "Assets/escape.png")));
        Assert.False(File.Exists(Path.Combine(Out, "escape.png")));

        // 2. UnityFS bundle with root "shared.resS" and nested "textures/shared.resS" (Item 6)
        byte[] sfBundle = BuildSerializedFile(
            unityVersion: "2022.3.0f1",
            textures: [
                (1L, 28, "NestedTex", 1, 1, 4, 0, 1, [], "archive:/CAB-test/textures/shared.resS", 2UL, 4u),
                (2L, 28, "MissingTex", 1, 1, 4, 0, 1, [], "archive:/CAB-test/missing/shared.resS", 0UL, 4u)
            ],
            resources: [], runtimeInits: [], monoBehaviour: null);
        byte[] bundle = BuildUncompressedUnityFsBundle([
            ("CAB-test", sfBundle, 4),
            ("shared.resS", [1, 1, 1, 1], 0),
            ("textures/shared.resS", [0, 0, 9, 8, 7, 6, 0], 0)
        ]);
        string bundleDir = Path.Combine(root, "orig_bundle");
        WriteFile(bundleDir, "test.bundle", bundle);
        var loaded = PlayerData.Load(bundleDir);
        var nested = Assert.Single(loaded.Textures, t => t.Name == "NestedTex");
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, loaded.ReadPayload(nested));
        var missing = Assert.Single(loaded.Textures, t => t.Name == "MissingTex");
        Assert.Null(loaded.ReadPayload(missing));
    }

    [Fact]
    public void DecodeUnity2021Texture2DAndResolveOwnerScopedResS()
    {
        byte[] expectedPixels = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        byte[] sf2021 = BuildSerializedFile(
            unityVersion: "2021.3.16f1",
            textures: [(10L, 28, "LegacyTex", 2, 2, 4, 0, 1, expectedPixels, "", 0UL, 0u)],
            resources: [], runtimeInits: [], monoBehaviour: null);
        WriteFile(Original, "dirA/legacy.assets", sf2021);

        // Two same-named .resS files in different directories: owner directory must win, unrelated dirC must NOT fall back ambiguously
        WriteFile(Original, "dirA/shared.resS", [11, 22, 33, 44]);
        WriteFile(Original, "dirB/shared.resS", [55, 66, 77, 88]);
        byte[] sfA = BuildSerializedFile(
            unityVersion: "2022.3.0f1",
            textures: [(20L, 28, "TexA", 1, 1, 4, 0, 1, [], "shared.resS", 0UL, 4u)],
            resources: [], runtimeInits: [], monoBehaviour: null);
        byte[] sfC = BuildSerializedFile(
            unityVersion: "2022.3.0f1",
            textures: [(21L, 28, "TexC", 1, 1, 4, 0, 1, [], "shared.resS", 0UL, 4u)],
            resources: [], runtimeInits: [], monoBehaviour: null);
        WriteFile(Original, "dirA/a.assets", sfA);
        WriteFile(Original, "dirC/c.assets", sfC);

        // Unsupported Unity 2019.4 layout is skipped cleanly
        byte[] sf2019 = BuildSerializedFile(
            unityVersion: "2019.4.0f1",
            textures: [(30L, 28, "OldTex", 2, 2, 4, 0, 1, expectedPixels, "", 0UL, 0u)],
            resources: [], runtimeInits: [], monoBehaviour: null);
        WriteFile(Original, "old.assets", sf2019);

        var data = PlayerData.Load(Original);
        var legacy = Assert.Single(data.Textures, t => t.Name == "LegacyTex");
        Assert.Equal((2, 2, 4), (legacy.Width, legacy.Height, legacy.TextureFormat));
        Assert.Equal(expectedPixels, data.ReadPayload(legacy));

        var texA = Assert.Single(data.Textures, t => t.Name == "TexA");
        Assert.Equal(new byte[] { 11, 22, 33, 44 }, data.ReadPayload(texA));

        var texC = Assert.Single(data.Textures, t => t.Name == "TexC");
        Assert.Null(data.ReadPayload(texC));

        Assert.DoesNotContain(data.Textures, t => t.Name == "OldTex");
    }

    [Fact]
    public void SkipAmbiguousHdrNonAtlasRefsAndDisabledPlatformOverrides()
    {
        const string knownAtlasGuid = "11111111111111111111111111111111";
        const string unrelatedMissingGuid = "22222222222222222222222222222222";
        byte[] bc6hBlock = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(bc6hBlock, 3UL | (512UL << 5) | (512UL << 35));

        byte[] origSf = BuildSerializedFile(
            unityVersion: "2022.3.0f1",
            textures: [
                (10L, 89, "DupProbe", 4, 4, 24, 1, 1, bc6hBlock, "", 0UL, 0u),
                (11L, 28, "DupProbe", 4, 4, 4, 1, 1, new byte[64], "", 0UL, 0u), // HDR + non-HDR collision!
                (12L, 28, "PixelTile", 2, 2, 4, 0, 1, new byte[16], "", 0UL, 0u),
                (13L, 28, "MyFont Atlas", 2, 2, 1, 1, 1, [255, 255, 255, 255], "", 0UL, 0u)
            ],
            resources: [], runtimeInits: [], monoBehaviour: null);
        WriteFile(Original, "sharedassets0.assets", origSf);

        byte[] png = ImageCodecs.EncodePng(2, 2, new byte[16], alpha8: false);
        WriteFile(Project, "Assets/DupProbe.png", png);
        WriteFile(Project, "Assets/PixelTile.png", png);
        // Point-filtered (filterMode: 0) + uncompressed default + disabled Android override (overridden: 0)
        // MUST NOT report PIXEL_ART_LOSSY_COMPRESSION in EITHER ImporterRules or PlayerAssetChecks!
        WriteText(Project, "Assets/PixelTile.png.meta", """
            fileFormatVersion: 2
            guid: 33333333333333333333333333333333
            TextureImporter:
              filterMode: 0
              textureCompression: 0
              platformSettings:
              - buildTarget: DefaultTexturePlatform
                textureCompression: 0
                overridden: 0
              - buildTarget: Android
                textureCompression: 1
                overridden: 0
            """);
        WriteFile(Project, "Assets/KnownAtlas.png", png);
        WriteText(Project, "Assets/KnownAtlas.png.meta", $"fileFormatVersion: 2\nguid: {knownAtlasGuid}\n");
        WriteText(Project, "Assets/MyFont.asset", $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Name: MyFont
              atlas: {fileID: 2800000, guid: {{knownAtlasGuid}}, type: 3}
              otherTextures:
              - {fileID: 2800000, guid: {{unrelatedMissingGuid}}, type: 3}
            """);

        var auditCodes = RunAudit("--original", Original);
        Assert.Equal(1, Reports.Load<AssetReport>(Report).OriginalCoverage!.SkippedAmbiguousMatches);
        Assert.DoesNotContain("PIXEL_ART_LOSSY_COMPRESSION", auditCodes);
        // HDR + non-HDR sharing "DupProbe" name must NOT report HDR_CUBEMAP_CLIPPED_TO_UNORM in audit either!
        Assert.DoesNotContain("HDR_CUBEMAP_CLIPPED_TO_UNORM", auditCodes);

        // Repair must skip ambiguous DupProbe and must NOT restore unrelated otherTextures GUID
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Project, "--out", Out, "--original", Original, "--report", Report]));
        Assert.True(File.Exists(Path.Combine(Out, "Assets/DupProbe.png")));
        Assert.False(File.Exists(Path.Combine(Out, "Assets/DupProbe.exr")));
        Assert.False(File.Exists(Path.Combine(Out, "Assets/MyFont Atlas.png")));

        // Ambiguous TMP atlas (same-name Alpha8 + BC7 pair) must skip instead of writing Alpha8 pixels
        const string ambigAtlasGuid = "44444444444444444444444444444444";
        string ambigOrig = Path.Combine(root, "orig_ambig_tmp");
        string ambigOut = Path.Combine(root, "out_ambig_tmp");
        WriteFile(ambigOrig, "sharedassets0.assets", BuildSerializedFile(
            unityVersion: "2022.3.0f1",
            textures: [
                (1L, 28, "AmbigFont Atlas", 2, 2, 1, 1, 1, [255, 255, 255, 255], "", 0UL, 0u),
                (2L, 28, "AmbigFont Atlas", 4, 4, 25, 1, 1, new byte[16], "", 0UL, 0u) // BC7
            ],
            resources: [], runtimeInits: [], monoBehaviour: null));
        WriteText(Project, "Assets/AmbigFont.asset", $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Name: AmbigFont
              atlas: {fileID: 2800000, guid: {{ambigAtlasGuid}}, type: 3}
            """);
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Project, "--out", ambigOut, "--original", ambigOrig]));
        Assert.False(File.Exists(Path.Combine(ambigOut, "Assets/AmbigFont Atlas.png")));
    }

    [Fact]
    public void EmptyListDependsOnTheConstructedType()
    {
        const string guid = "112233445566778899aabbccddeeff00";
        string dir = Path.Combine(Project, "Assets");
        WriteText(dir, "Samples.cs", """
            using System.Collections.Generic;
            public class Samples {
                public List<int> empty = new();
                public List<int> seeded = new SeededList();
            }
            public class SeededList : List<int> { public SeededList() { Add(2); } }
            """);
        WriteText(dir, "Samples.cs.meta", $"guid: {guid}");
        WriteText(dir, "Scene.unity", $"--- !u!114 &1\nMonoBehaviour:\n  m_Script: {{fileID: 11500000, guid: {guid}}}\n  empty: []\n  seeded: []\n");
        List<string> details = [];
        ShimAudit.Check(Project, AssetPaths.ProjectFiles(Project), [dir], (_, _, detail) => details.Add(detail));
        Assert.Contains("Samples.seeded", Assert.Single(details));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitShimGuidTakesPrecedenceOverPathMatch(bool reverse)
    {
        string guid = new string('1', 32);
        WriteText(Project, "Assets/North/Settings.cs.meta", $"guid: {guid}");
        WriteText(Project, "Assets/South/Settings.cs.meta", $"guid: {new string('2', 32)}");
        WriteText(Project, "Assets/Scene.unity", $"--- !u!114 &1\nMonoBehaviour:\n  m_Script: {{fileID: 11500000, guid: {guid}}}\n  keep: 1\n  other: 1\n");
        string fallback = Path.Combine(root, "North"), owner = Path.Combine(root, "Owner");
        WriteText(fallback, "Settings.cs", "namespace North { public class Settings { public int other; } }");
        WriteText(owner, "Settings.cs", "namespace Owner { public class Settings { public int keep; } }");
        WriteText(owner, "Settings.cs.meta", $"guid: {guid}");

        List<(string Code, string Detail)> findings = [];
        ShimAudit.Check(Project, AssetPaths.ProjectFiles(Project), reverse ? [owner, fallback] : [fallback, owner],
            (_, code, detail) => findings.Add((code, detail)));
        Assert.Contains("Settings.keep", Assert.Single(findings, f => f.Code == "SHIM_FIELD_UNREAD").Detail);
        Assert.Contains(guid, Assert.Single(findings, f => f.Code == "SHIM_SCRIPT_AMBIGUOUS").Detail);
    }

    [Fact]
    public void DuplicateScriptNamesNeedAPathMatchOrMetaFile()
    {
        var shims = new List<string>();
        foreach (var (folder, guid) in new[] { ("North", new string('1', 32)), ("South", new string('2', 32)) })
        {
            WriteText(Project, $"Assets/{folder}/Settings.cs.meta", $"guid: {guid}");
            WriteText(Project, $"Assets/{folder}/Scene.unity", $"--- !u!114 &1\nMonoBehaviour:\n  m_Script: {{fileID: 11500000, guid: {guid}}}\n  number: 3\n");
            string dir = Path.Combine(root, "shims", folder == "North" ? folder : "Other");
            WriteText(dir, "Settings.cs", $"namespace {folder} {{ public class Settings {{ public int number; }} }}");
            shims.Add(dir);
        }
        List<(string Path, string Code)> findings = [];
        ShimAudit.Check(Project, AssetPaths.ProjectFiles(Project), [.. shims], (path, code, _) => findings.Add((path, code)));
        Assert.Equal(Path.Combine(Project, "Assets", "North", "Scene.unity"), Assert.Single(findings, f => f.Code == "SHIM_FIELD_UNREAD").Path);
        Assert.Single(findings, f => f.Code == "SHIM_SCRIPT_AMBIGUOUS");
    }

    [Fact]
    public void AuditShimUnreadFieldsShadowingAttributesAndClipTransitions()
    {
        const string shimGuid = "1234567890abcdef1234567890abcdef";
        string shimDir = Path.Combine(Project, "Assets", "Shims");
        WriteText(shimDir, "MotionShim.cs", """
            using UnityEngine;
            public class MotionShim : MonoBehaviour
            {
                public float speed = 1.0f;
                [SerializeField] private bool loop = false;
                public int unusedCount = 0;
                public int sample;
                public string notes;
                public int assignedOnly = 0;
                public int outOnly = 0;
                public float shadowed = 0f;
                [SerializeReference] private object refData;
                [System.NonSerializedAttribute] public int transientVal = 0;

                void Update()
                {
                    assignedOnly = 42;
                    WriteOut(out outOnly);
                    if (speed > 0f) { }
                }

                void WriteOut(out int v) { v = 1; }

                void Shadow(float shadowed)
                {
                    if (shadowed > 0f) { }
                }
            }
            """);
        WriteText(shimDir, "MotionShim.cs.meta", $"fileFormatVersion: 2\nguid: {shimGuid}\n");

        WriteText(Project, "Assets/Scene.unity", $$"""
            %YAML 1.1
            --- !u!114 &100
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{shimGuid}}, type: 3}
              speed: 2.5
              loop: 1
              unusedCount: 0
              sample: 4
              notes:
              assignedOnly: 7
              outOnly: 9
              shadowed: 3.0
              refData: {rid: 1}
              transientVal: 99
              _Intro:
                _Clip: {fileID: 7400000, guid: eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee, type: 2}
                _Events:
                  _NormalizedTimes:
                    - 0.25
                    - 0.75 # early end comment
              _Outro:
                _Clip: {fileID: 7400000, guid: ffffffffffffffffffffffffffffffff, type: 2}
                _Events:
                  _NormalizedTimes: [0.5, 1.0] # full length
              _EmptyClip:
                _Clip: {fileID: 0}
                _Events:
                  _NormalizedTimes: [0.2]
            """);

        string helperDir = Path.Combine(Project, "Assets", "Helpers");
        WriteText(helperDir, "Sampler.cs", "class Sampler : UnityEngine.MonoBehaviour { int Read() { foreach (var item in GetComponentsInChildren<MotionShim>(true)) return item.sample; return 0; } }");
        var codes = RunAudit("--shim-dir", shimDir, "--shim-dir", helperDir);
        // Unread: loop, assignedOnly, outOnly (out arg is write-only), shadowed (parameter shadows field), refData ([SerializeReference]) -> 5 SHIM_FIELD_UNREAD
        // transientVal ([System.NonSerializedAttribute]) -> ignored
        // _Intro indented sequence with comment -> 1 CLIP_TRANSITION_EARLY_END
        Assert.Equal([
            "CLIP_TRANSITION_EARLY_END",
            "SHIM_FIELD_UNREAD", "SHIM_FIELD_UNREAD", "SHIM_FIELD_UNREAD", "SHIM_FIELD_UNREAD", "SHIM_FIELD_UNREAD"
        ], codes);

        // Also verify empty-location single-file compilation (includeCoreReference: false) produces identical results!
        List<string> singleFileCodes = [];
        ShimAudit.Check(Project, AssetPaths.ProjectFiles(Project), [shimDir, helperDir], (_, code, _) => singleFileCodes.Add(code), includeCoreReference: false);
        singleFileCodes.Sort(StringComparer.Ordinal);
        Assert.Equal(codes, singleFileCodes);
    }

    [Fact]
    public void InspectComputesSceneRootedStubFrontierWithNonZeroDistanceAndReportValidation()
    {
        const string scriptGuid = "abcdef0123456789abcdef0123456789";
        // Build a 3-method synthetic PE on DoubleConstReturnSample:
        //   0: Start (void, lifecycle root) -> calls StepA (direct call)
        //   1: StepA (void, distance 1)     -> ret
        //   2: Orphan (void, unreachable)   -> ret
        var sample = BuildFrontierSample();

        WriteText(Project, "Assets/DoubleConstReturnSample.cs", "public class DoubleConstReturnSample { public void Start() {} public void StepA() {} public void Orphan() {} }");
        WriteText(Project, "Assets/DoubleConstReturnSample.cs.meta", $"fileFormatVersion: 2\nguid: {scriptGuid}\n");
        WriteText(Project, "Assets/Main.unity", $$"""
            %YAML 1.1
            --- !u!114 &10
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{scriptGuid}}, type: 3}
            --- !u!114 &11
            MonoBehaviour:
              m_OnClick:
                m_PersistentCalls:
                  m_Calls:
                  - m_Target: {fileID: 10, guid: 99999999999999999999999999999999, type: 3}
                    m_MethodName: Orphan
                    m_Mode: 1
            """);

        sample.Files((pePath, metaPath) =>
        {
            using var peFile = new MappedFile(pePath);
            using var metaFile = new MappedFile(metaPath);
            var pe = BinaryImages.Open(peFile);
            var metadata = new Metadata(metaFile);
            var reg = Registrations.Find(pe, metadata);
            var types = new RuntimeTypes(pe, metadata, reg);
            string binHash = Reports.Hash(peFile.Bytes);
            string metaHash = Reports.Hash(metaFile.Bytes);

            var frontier = SceneFrontier.Compute(pe, metadata, reg, types, [], Project, null, binHash, metaHash);
            // Start (distance 0) -> StepA (distance 1); Orphan is unreachable (external guid & invalid m_Mode 99 ignored!)
            Assert.Equal(2, frontier.Length);
            Assert.Equal(0, frontier[0].Distance);
            Assert.Equal("Sample.dll!0x06000001", frontier[0].MethodKey);
            Assert.Equal(1, frontier[1].Distance);
            Assert.Equal("Sample.dll!0x06000002", frontier[1].MethodKey);
            Assert.Equal(["Sample.dll!0x06000001", "Sample.dll!0x06000002"], frontier[1].Path);
            Assert.DoesNotContain(frontier, e => e.MethodKey == "Sample.dll!0x06000003");

            // Valid needs-review.json with matching binary/metadata hashes, Scope="all", and exact Checked=3 filters to only StepA
            string outDir = Path.Combine(root, "ws");
            Directory.CreateDirectory(outDir);
            Reports.Save(Path.Combine(outDir, "needs-review.json"),
                new Report(1, new Input(binHash, metaHash, ""), "policy", "all", 3, 2,
                    [new Review("Sample.dll!0x06000002", "parity", 0, null, [], [], ["open"])]));
            var filtered = SceneFrontier.Compute(pe, metadata, reg, types, [], Project, outDir, binHash, metaHash);
            var single = Assert.Single(filtered);
            Assert.Equal("Sample.dll!0x06000002", single.MethodKey);

            // Corrupted report (Checked=3, Passed=0, Items=[]) MUST be rejected!
            Reports.Save(Path.Combine(outDir, "needs-review.json"),
                new Report(1, new Input(binHash, metaHash, ""), "policy", "all", 3, 0, []));
            Assert.Throws<InvalidDataException>(() =>
                SceneFrontier.Compute(pe, metadata, reg, types, [], Project, outDir, binHash, metaHash));

            // Unknown/out-of-scope MethodDef key in report.Items MUST be rejected!
            Reports.Save(Path.Combine(outDir, "needs-review.json"),
                new Report(1, new Input(binHash, metaHash, ""), "policy", "all", 3, 2,
                    [
                        new Review("Sample.dll!0x06000002", "parity", 0, null, [], [], ["open"]),
                        new Review("Sample.dll!0x06009999", "parity", 0, null, [], [], ["unknown"])
                    ]));
            Assert.Throws<InvalidDataException>(() =>
                SceneFrontier.Compute(pe, metadata, reg, types, [], Project, outDir, binHash, metaHash));

            // Incomplete Checked count (2 instead of 3) MUST be rejected!
            Reports.Save(Path.Combine(outDir, "needs-review.json"),
                new Report(1, new Input(binHash, metaHash, ""), "policy", "all", 2, 2, []));
            Assert.Throws<InvalidDataException>(() =>
                SceneFrontier.Compute(pe, metadata, reg, types, [], Project, outDir, binHash, metaHash));

            // URL-encoded assembly scope matches Sample.dll
            Reports.Save(Path.Combine(outDir, "needs-review.json"),
                new Report(1, new Input(binHash, metaHash, ""), "policy", "assemblies:Sample%2Edll", 3, 2,
                    [new Review("Sample.dll!0x06000002", "parity", 0, null, [], [], ["open"])]));
            var urlDecoded = SceneFrontier.Compute(pe, metadata, reg, types, new SortedSet<string>(StringComparer.Ordinal) { "Sample.dll" }, Project, outDir, binHash, metaHash);
            Assert.Single(urlDecoded);

            // Method-scoped needs-review.json MUST be rejected when inspecting all assemblies (Item 9)!
            Reports.Save(Path.Combine(outDir, "needs-review.json"),
                new Report(1, new Input(binHash, metaHash, ""), "policy", "Sample.dll!0x06000001", 1, 1, []));
            Assert.Throws<InvalidDataException>(() =>
                SceneFrontier.Compute(pe, metadata, reg, types, [], Project, outDir, binHash, metaHash));

            // Stale needs-review.json (wrong binary hash) MUST throw instead of silently hiding frontier!
            Reports.Save(Path.Combine(outDir, "needs-review.json"),
                new Report(1, new Input("stale-hash", metaHash, ""), "policy", "all", 3, 0, []));
            Assert.Throws<InvalidDataException>(() =>
                SceneFrontier.Compute(pe, metadata, reg, types, [], Project, outDir, binHash, metaHash));
            Assert.Equal(1, Program.Main(["inspect", "--binary", pePath, "--metadata", metaPath, "--project", Project, "--out", outDir]));
            Assert.Equal(1, Program.Main(["inspect", "--binary", pePath, "--metadata", metaPath, "--out", outDir]));
            return 0;
        });
    }

    static BinarySample BuildFrontierSample()
    {
        var sample = new BinarySample();
        int startName = sample.Name("Start");
        int stepAName = sample.Name("StepA");
        int orphanName = sample.Name("Orphan");

        // Replace type 0 (System.Double) in MetadataRegistration.types with ELEMENT_TYPE_VOID (1) so Start/StepA/Orphan return System.Void!
        int voidDescOff = 2000;
        BinarySample.Put(sample.Image, 1024 + voidDescOff + 8, 1 << 16); // ELEMENT_TYPE_VOID
        sample.Pointer(336, voidDescOff); // types[0] = System.Void

        // Instance void methods (Flags = 0x86: Public | HideBySig, NOT Static 0x10!)
        var m0 = sample.Tables[5].GetRange(0, 32).ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(m0.AsSpan(0), startName);
        BinaryPrimitives.WriteInt32LittleEndian(m0.AsSpan(8), 0); // returnType = types[0] (System.Void)
        BinaryPrimitives.WriteUInt32LittleEndian(m0.AsSpan(20), 0x06000001);
        BinaryPrimitives.WriteUInt16LittleEndian(m0.AsSpan(24), 0x86); // instance method
        var m1 = (byte[])m0.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(m1.AsSpan(0), stepAName);
        BinaryPrimitives.WriteUInt32LittleEndian(m1.AsSpan(20), 0x06000002);
        var m2 = (byte[])m0.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(m2.AsSpan(0), orphanName);
        BinaryPrimitives.WriteUInt32LittleEndian(m2.AsSpan(20), 0x06000003);
        sample.Tables[5].Clear();
        sample.Tables[5].AddRange([.. m0, .. m1, .. m2]);
        sample.Tables[19][64] = 3;

        new byte[] { 0xe8, 0x1b, 0x00, 0x00, 0x00, 0xc3 }.CopyTo(sample.Image, 512);
        sample.Image[512 + 0x20] = 0xc3;
        sample.Image[512 + 0x40] = 0xc3;

        int ptrTableOff = 2100;
        BinaryPrimitives.WriteUInt64LittleEndian(sample.Image.AsSpan(1024 + ptrTableOff), BinarySample.Base + 0x1000);
        BinaryPrimitives.WriteUInt64LittleEndian(sample.Image.AsSpan(1024 + ptrTableOff + 8), BinarySample.Base + 0x1020);
        BinaryPrimitives.WriteUInt64LittleEndian(sample.Image.AsSpan(1024 + ptrTableOff + 16), BinarySample.Base + 0x1040);
        BinaryPrimitives.WriteUInt64LittleEndian(sample.Image.AsSpan(1024 + 48), 3UL);
        BinaryPrimitives.WriteUInt64LittleEndian(sample.Image.AsSpan(1024 + 56), BinarySample.Base + 8192 + (ulong)ptrTableOff);
        return sample;
    }

    static byte[] BuildUncompressedUnityFsBundle((string Name, byte[] Data, int Flags)[] nodes, long padding = 0)
    {
        static void WriteBeInt(MemoryStream ms, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); ms.Write(b); }
        static void WriteBeLong(MemoryStream ms, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); ms.Write(b); }
        static void WriteBeShort(MemoryStream ms, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); ms.Write(b); }

        var payload = new MemoryStream();
        var dir = new MemoryStream();
        dir.Write(new byte[16]); // uncompressedDataHash
        WriteBeInt(dir, 1);      // 1 block
        long totalLen = nodes.Sum(n => (long)n.Data.Length) + padding;
        WriteBeInt(dir, (int)totalLen);
        WriteBeInt(dir, (int)totalLen);
        WriteBeShort(dir, 0); // uncompressed

        WriteBeInt(dir, nodes.Length);
        long cursor = 0;
        foreach (var (index, (name, data, flags)) in nodes.Index())
        {
            WriteBeLong(dir, cursor);
            WriteBeLong(dir, data.Length + (index == nodes.Length - 1 ? padding : 0));
            WriteBeInt(dir, flags);
            dir.Write(Encoding.UTF8.GetBytes(name));
            dir.WriteByte(0);
            payload.Write(data);
            cursor += data.Length;
        }
        byte[] dirBytes = dir.ToArray();
        byte[] dataBytes = payload.ToArray();

        var header = new MemoryStream();
        header.Write("UnityFS\0"u8);
        WriteBeInt(header, 6); // version 6 (no 16-byte align)
        header.Write("5.x.x\0"u8);
        header.Write("2022.3.0f1\0"u8);
        long totalFileSize = header.Length + 20 + dirBytes.Length + dataBytes.Length + padding;
        WriteBeLong(header, totalFileSize);
        WriteBeInt(header, dirBytes.Length);
        WriteBeInt(header, dirBytes.Length);
        WriteBeInt(header, 0x40); // flags: uncompressed, directory at start
        header.Write(dirBytes);
        header.Write(dataBytes);
        return header.ToArray();
    }

    static byte[] BuildSerializedFile(
        string unityVersion,
        (long PathId, int ClassId, string Name, int W, int H, int Format, int Filter, int Images, byte[] Inline, string StreamPath, ulong StreamOff, uint StreamSize)[] textures,
        (string Path, int FileId, long PathId)[] resources,
        (string Asm, string Ns, string Cls, string Method, int LoadType)[] runtimeInits,
        (long PathId, string ScriptClass, float Speed, string Label, bool Flag, sbyte SignedByte, int ExtFileId, long ExtPathId)? monoBehaviour, int behaviourCount = 1,
        (long Id, int Class, byte[] Data, byte[]? Tree)[]? additional = null, string[]? externals = null)
    {
        static void Align(MemoryStream ms) { while (ms.Length % 4 != 0) ms.WriteByte(0); }
        static void WriteInt(MemoryStream ms, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); ms.Write(b); }
        static void WriteLong(MemoryStream ms, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, v); ms.Write(b); }
        static void WriteStr(MemoryStream ms, string s)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            WriteInt(ms, utf8.Length);
            ms.Write(utf8);
            Align(ms);
        }

        bool hasMipmapLimit = unityVersion.StartsWith("2022.", StringComparison.Ordinal) || unityVersion.StartsWith("2023.", StringComparison.Ordinal);

        var dataMs = new MemoryStream();
        var objects = new List<(long PathId, long Offset, int Size, int TypeIndex)>();
        var types = new List<(int ClassId, byte[]? TypeTree)>();
        int GetType(int classId, byte[]? tree = null)
        {
            if (tree == null)
            {
                int idx = types.FindIndex(t => t.ClassId == classId && t.TypeTree == null);
                if (idx >= 0) return idx;
            }
            types.Add((classId, tree));
            return types.Count - 1;
        }

        foreach (var t in textures)
        {
            int ti = GetType(t.ClassId);
            long start = dataMs.Length;
            WriteStr(dataMs, t.Name);
            WriteInt(dataMs, 0); dataMs.WriteByte(0); dataMs.WriteByte(0); Align(dataMs);
            WriteInt(dataMs, t.W); WriteInt(dataMs, t.H); WriteInt(dataMs, t.Inline.Length); WriteInt(dataMs, 0);
            WriteInt(dataMs, t.Format); WriteInt(dataMs, 1);
            dataMs.WriteByte(0); dataMs.WriteByte(0);
            if (hasMipmapLimit)
            {
                dataMs.WriteByte(0); Align(dataMs);
                WriteStr(dataMs, "");
                dataMs.WriteByte(0); Align(dataMs);
            }
            else
            {
                // Unity 2021.3: 4 consecutive 1-byte flags (m_IsReadable, m_IsPreProcessed, m_IgnoreMasterTextureLimit, m_StreamingMipmaps) before alignment
                dataMs.WriteByte(0); dataMs.WriteByte(0); Align(dataMs);
            }
            WriteInt(dataMs, 0); WriteInt(dataMs, t.Images); WriteInt(dataMs, t.ClassId == 89 ? 4 : 2);
            WriteInt(dataMs, t.Filter); WriteInt(dataMs, 1); WriteInt(dataMs, 0); WriteInt(dataMs, 0); WriteInt(dataMs, 0); WriteInt(dataMs, 0);
            WriteInt(dataMs, 0); WriteInt(dataMs, 1);
            WriteInt(dataMs, 0); Align(dataMs);
            WriteInt(dataMs, t.Inline.Length); dataMs.Write(t.Inline); Align(dataMs);
            WriteLong(dataMs, (long)t.StreamOff); WriteInt(dataMs, (int)t.StreamSize); WriteStr(dataMs, t.StreamPath);
            objects.Add((t.PathId, start, (int)(dataMs.Length - start), ti));
        }

        if (resources.Length > 0)
        {
            int ti = GetType(147);
            long start = dataMs.Length;
            WriteInt(dataMs, resources.Length);
            foreach (var r in resources) { WriteStr(dataMs, r.Path); WriteInt(dataMs, r.FileId); WriteLong(dataMs, r.PathId); }
            objects.Add((200L, start, (int)(dataMs.Length - start), ti));
        }

        if (runtimeInits.Length > 0)
        {
            int ti = GetType(300);
            long start = dataMs.Length;
            WriteInt(dataMs, runtimeInits.Length);
            foreach (var c in runtimeInits) { WriteStr(dataMs, c.Asm); WriteStr(dataMs, c.Ns); WriteStr(dataMs, c.Cls); }
            WriteInt(dataMs, runtimeInits.Length);
            for (int i = 0; i < runtimeInits.Length; i++) { WriteInt(dataMs, i); WriteStr(dataMs, runtimeInits[i].Method); WriteInt(dataMs, runtimeInits[i].LoadType); }
            objects.Add((300L, start, (int)(dataMs.Length - start), ti));
        }

        foreach (var obj in additional ?? [])
        {
            objects.Add((obj.Id, dataMs.Length, obj.Data.Length, GetType(obj.Class, obj.Tree)));
            dataMs.Write(obj.Data);
        }
        bool hasTypeTree = monoBehaviour.HasValue || types.Any(t => t.TypeTree != null);
        if (monoBehaviour is { } mb)
        {
            // MonoScript (class 115) at pathId = 1
            int scriptTi = GetType(115);
            long scriptStart = dataMs.Length;
            WriteStr(dataMs, mb.ScriptClass);
            WriteInt(dataMs, 0);
            dataMs.Write(new byte[16]);
            WriteStr(dataMs, mb.ScriptClass);
            WriteStr(dataMs, "");
            WriteStr(dataMs, "Assembly-CSharp.dll");
            objects.Add((1L, scriptStart, (int)(dataMs.Length - scriptStart), scriptTi));

            // TypeTree for MonoBehaviour: float speed, string label, bool enabledFlag, SInt8 signedByte, PPtr<Object> extRef
            var tt = new MemoryStream();
            byte[] strBuf = "speed\0label\0enabledFlag\0signedByte\0extRef\0"u8.ToArray();
            void WriteNode(byte level, uint typeOff, uint nameOff, int byteSize, int metaFlag)
            {
                Span<byte> n = stackalloc byte[32];
                n[2] = level;
                BinaryPrimitives.WriteUInt32LittleEndian(n[4..], typeOff);
                BinaryPrimitives.WriteUInt32LittleEndian(n[8..], nameOff);
                BinaryPrimitives.WriteInt32LittleEndian(n[12..], byteSize);
                BinaryPrimitives.WriteInt32LittleEndian(n[20..], metaFlag);
                tt.Write(n);
            }
            WriteInt(tt, 6);
            WriteInt(tt, strBuf.Length);
            WriteNode(0, 0x80000000u | 263u, 0x80000000u | 55u, -1, 0); // MonoBehaviour Base
            WriteNode(1, 0x80000000u | 161u, 0u, 4, 0);                 // float speed
            WriteNode(1, 0x80000000u | 840u, 6u, -1, 0);                // string label
            WriteNode(1, 0x80000000u | 76u, 12u, 1, 0x4000);            // bool enabledFlag
            WriteNode(1, 0x80000000u | 821u, 24u, 1, 0x4000);           // SInt8 signedByte
            WriteNode(1, 0x80000000u | 633u, 35u, 12, 0);               // PPtr<Object> extRef
            tt.Write(strBuf);
            WriteInt(tt, 0);

            int ti = GetType(114, tt.ToArray());
            long start = dataMs.Length;
            WriteInt(dataMs, 0); WriteLong(dataMs, 0);
            dataMs.WriteByte(1); Align(dataMs);
            WriteInt(dataMs, 0); WriteLong(dataMs, 1); // m_Script -> pathId 1 (MonoScript)
            WriteStr(dataMs, mb.ScriptClass);
            WriteInt(dataMs, BitConverter.SingleToInt32Bits(mb.Speed));
            WriteStr(dataMs, mb.Label);
            dataMs.WriteByte(mb.Flag ? (byte)1 : (byte)0); Align(dataMs);
            dataMs.WriteByte(unchecked((byte)mb.SignedByte)); Align(dataMs);
            WriteInt(dataMs, mb.ExtFileId); WriteLong(dataMs, mb.ExtPathId);
            for (int i = 0; i < behaviourCount; i++)
                objects.Add((mb.PathId + i, start, (int)(dataMs.Length - start), ti));
        }

        var metaMs = new MemoryStream();
        metaMs.Write(Encoding.ASCII.GetBytes(unityVersion));
        metaMs.WriteByte(0);
        WriteInt(metaMs, 19);
        metaMs.WriteByte(hasTypeTree ? (byte)1 : (byte)0);
        WriteInt(metaMs, types.Count);
        foreach (var (cid, tt) in types)
        {
            WriteInt(metaMs, cid);
            metaMs.Write(new byte[cid == 114 ? 35 : 19]);
            if (hasTypeTree)
            {
                if (tt != null) metaMs.Write(tt);
                else { WriteInt(metaMs, 0); WriteInt(metaMs, 0); WriteInt(metaMs, 0); }
            }
        }
        WriteInt(metaMs, objects.Count);
        foreach (var o in objects)
        {
            Align(metaMs);
            WriteLong(metaMs, o.PathId);
            WriteLong(metaMs, o.Offset);
            WriteInt(metaMs, o.Size);
            WriteInt(metaMs, o.TypeIndex);
        }
        WriteInt(metaMs, 0);
        WriteInt(metaMs, externals?.Length ?? 0);
        foreach (string path in externals ?? [])
        {
            metaMs.Write(new byte[21]);
            metaMs.Write(Encoding.UTF8.GetBytes(path));
            metaMs.WriteByte(0);
        }

        byte[] metaBytes = metaMs.ToArray();
        byte[] dataBytes = dataMs.ToArray();
        long dataOffset = 48 + metaBytes.Length;
        long totalSize = dataOffset + dataBytes.Length;

        byte[] file = new byte[totalSize];
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(8), 22);
        file[16] = 0;
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(20), metaBytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(file.AsSpan(24), totalSize);
        BinaryPrimitives.WriteInt64BigEndian(file.AsSpan(32), dataOffset);
        metaBytes.CopyTo(file, 48);
        dataBytes.CopyTo(file, (int)dataOffset);
        return file;
    }

    [Fact]
    public void DryRunMatchesRealRepairAcrossInteractingPasses()
    {
        const string oldDllGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string newScriptGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string probeGuid = "cccccccccccccccccccccccccccccccc";
        int fileId = ScriptFileId.For("", "Hero");

        byte[] probeRaw = new byte[4 * 8]; // 2x2 RGBAHalf
        for (int i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteHalfLittleEndian(probeRaw.AsSpan(i * 8 + 0), (Half)2.0f);
            BinaryPrimitives.WriteHalfLittleEndian(probeRaw.AsSpan(i * 8 + 2), (Half)1.0f);
            BinaryPrimitives.WriteHalfLittleEndian(probeRaw.AsSpan(i * 8 + 4), (Half)0.5f);
            BinaryPrimitives.WriteHalfLittleEndian(probeRaw.AsSpan(i * 8 + 6), (Half)1.0f);
        }

        WriteFile(Original, "sharedassets0.assets", BuildSerializedFile(
            unityVersion: "2022.3.0f1",
            textures: [(10, 28, "SkyProbe", 2, 2, 17, 1, 1, probeRaw, "", 0, 0)],
            resources: [("probes/SkyProbe", 0, 10)],
            runtimeInits: [],
            monoBehaviour: (500, "Hero", 4.5f, "hero", true, -2, 0, 0)
        ));

        byte[] png = ImageCodecs.EncodePng(2, 2, new byte[2 * 2 * 4], alpha8: false);
        WriteFile(Project, "Assets/Probes/SkyProbe.png", png);
        WriteText(Project, "Assets/Probes/SkyProbe.png.meta", $"fileFormatVersion: 2\nguid: {probeGuid}\n");
        WriteFile(Project, "Assets/Plugins/Assembly-CSharp.dll", [0]);
        WriteText(Project, "Assets/Plugins/Assembly-CSharp.dll.meta", $"fileFormatVersion: 2\nguid: {oldDllGuid}\n");
        WriteText(Project, "Assets/Scenes/Main.unity", $$"""
            %YAML 1.1
            --- !u!114 &500
            MonoBehaviour:
              m_Script: {fileID: {{fileId}}, guid: {{oldDllGuid}}, type: 3}
              m_Name: Hero
            """);

        string codeDir = Path.Combine(root, "recovered-code");
        WriteText(codeDir, "Assembly-CSharp/Hero.cs", "public class Hero {}\n");
        string mapPath = Path.Combine(root, "script-identity-map.json");
        Reports.Save(mapPath, new ScriptIdentityMap(1, [new("Assembly-CSharp.dll", "", "Hero", newScriptGuid, 11500000)]));

        string dryReport = Path.Combine(root, "dry.json");
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Project, "--dry-run", "--original", Original, "--code", codeDir, "--identity-map", mapPath, "--report", dryReport]));
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Project, "--out", Out, "--original", Original, "--code", codeDir, "--identity-map", mapPath, "--report", Report]));

        static (string, string, string)[] Items(string path)
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            return doc.RootElement.GetProperty("items").EnumerateArray()
                .Select(i => (i.GetProperty("code").GetString()!, i.GetProperty("path").GetString()!, i.GetProperty("detail").GetString()!))
                .ToArray();
        }

        var dryItems = Items(dryReport);
        var realItems = Items(Report);
        Assert.Equal(realItems, dryItems);
        Assert.Contains(dryItems, i => i.Item1 == "HDR_PROBE_EXR");
        Assert.Contains(dryItems, i => i.Item1 == "SCRIPT_REMAP");
        Assert.Contains(dryItems, i => i.Item1 == "MONOBEHAVIOUR_FIELD_RESTORE");
        Assert.Contains(dryItems, i => i.Item1 == "RESOURCE_PATH_RESTORE" && i.Item2 == "Assets/Resources/probes/SkyProbe.exr");
        Assert.True(File.Exists(Path.Combine(Out, "Assets/Resources/probes/SkyProbe.exr")));
        Assert.Equal(0, Program.Main(["audit-assets", "--project", Out, "--original", Original]));

        // Verify destination .asmdef mismatch keeps dry-run and real repair identical
        string asmProject = Path.Combine(root, "asm-proj");
        string asmOut = Path.Combine(root, "asm-out");
        WriteFile(asmProject, "Assets/Plugins/Assembly-CSharp.dll", [0]);
        WriteText(asmProject, "Assets/Plugins/Assembly-CSharp.dll.meta", $"fileFormatVersion: 2\nguid: {oldDllGuid}\n");
        WriteText(asmProject, "Assets/Scripts/Assembly-CSharp/Custom.asmdef", """{ "name": "CustomAsm" }""");
        WriteText(asmProject, "Assets/Scenes/Main.unity", $$"""
            %YAML 1.1
            --- !u!114 &500
            MonoBehaviour:
              m_Script: {fileID: {{fileId}}, guid: {{oldDllGuid}}, type: 3}
              m_Name: Hero
            """);
        string asmDry = Path.Combine(root, "asm-dry.json");
        string asmReal = Path.Combine(root, "asm-real.json");
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", asmProject, "--dry-run", "--original", Original, "--code", codeDir, "--identity-map", mapPath, "--report", asmDry]));
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", asmProject, "--out", asmOut, "--original", Original, "--code", codeDir, "--identity-map", mapPath, "--report", asmReal]));
        Assert.Equal(Items(asmReal), Items(asmDry));
        Assert.DoesNotContain(Items(asmDry), i => i.Item1 == "MONOBEHAVIOUR_FIELD_RESTORE");

        // When --code overwrites that destination .asmdef with "Assembly-CSharp", dry-run and real repair both restore fields
        string replaceCodeDir = Path.Combine(root, "replace-asm-code");
        WriteText(replaceCodeDir, "Assembly-CSharp/Custom.asmdef", """{ "name": "Assembly-CSharp" }""");
        WriteText(replaceCodeDir, "Assembly-CSharp/Hero.cs", "public class Hero {}\n");
        string replaceOut = Path.Combine(root, "asm-replace-out");
        string replaceDry = Path.Combine(root, "asm-replace-dry.json");
        string replaceReal = Path.Combine(root, "asm-replace-real.json");
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", asmProject, "--dry-run", "--original", Original, "--code", replaceCodeDir, "--identity-map", mapPath, "--report", replaceDry]));
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", asmProject, "--out", replaceOut, "--original", Original, "--code", replaceCodeDir, "--identity-map", mapPath, "--report", replaceReal]));
        Assert.Equal(Items(replaceReal), Items(replaceDry));
        Assert.Contains(Items(replaceDry), i => i.Item1 == "MONOBEHAVIOUR_FIELD_RESTORE");
    }

    [Fact]
    public void AcceptNestedResourcesPackageTmpAtlasAndRejectOversizedAtlas()
    {
        const string pkgAtlasGuid = "12121212121212121212121212121212";
        const string stalePkgAtlasGuid = "13131313131313131313131313131313";
        const string bigAtlasGuid = "34343434343434343434343434343434";
        const string orphanPkgAtlasGuid = "78787878787878787878787878787878";
        const string competeGuidA = "91919191919191919191919191919191";
        const string competeGuidB = "92929292929292929292929292929292";

        WriteFile(Original, "sharedassets0.assets", BuildSerializedFile(
            unityVersion: "2022.3.0f1",
            textures:
            [
                (10, 28, "PkgFont Atlas", 2, 2, 1, 1, 1, [1, 2, 3, 4], "", 0, 0),
                (11, 28, "HugeFont Atlas", 32768, 1, 1, 1, 1, new byte[32768], "", 0, 0),
                (12, 28, "Badge", 2, 2, 4, 1, 1, new byte[16], "", 0, 0),
                (13, 28, "WrongBadge", 2, 2, 4, 1, 1, new byte[16], "", 0, 0),
                (14, 28, "OrphanPkg Atlas", 2, 2, 1, 1, 1, [1, 2, 3, 4], "", 0, 0),
                (15, 28, "SharedFont Atlas", 2, 2, 1, 1, 1, [1, 2, 3, 4], "", 0, 0),
                (16, 28, "StalePkg Atlas", 2, 2, 1, 1, 1, [1, 2, 3, 4], "", 0, 0)
            ],
            resources: [("icons/Badge", 0, 12), ("icons/WrongBadge", 0, 13)],
            runtimeInits: [],
            monoBehaviour: null
        ));

        byte[] png = ImageCodecs.EncodePng(2, 2, new byte[16], alpha8: false);
        WriteText(Project, "Packages/packages-lock.json", """
            { "dependencies": { "com.example.fonts": { "version": "2.0.0", "source": "registry" } } }
            """);
        WriteFile(Project, "Assets/UI/Resources/icons/Badge.png", png);
        WriteText(Project, "Assets/UI/Resources/icons/Badge.png.meta", "fileFormatVersion: 2\nguid: 56565656565656565656565656565656\n");
        WriteFile(Project, "Assets/UI/Resources/wrong/WrongBadge.png", png);
        WriteText(Project, "Assets/UI/Resources/wrong/WrongBadge.png.meta", "fileFormatVersion: 2\nguid: 57575757575757575757575757575757\n");
        WriteFile(Project, "Library/PackageCache/com.example.fonts@2.0.0/PkgFont Atlas.png", png);
        WriteText(Project, "Library/PackageCache/com.example.fonts@2.0.0/PkgFont Atlas.png.meta", $"fileFormatVersion: 2\nguid: {pkgAtlasGuid}\n");
        // Inactive 1.0.0 folder in Library/PackageCache must NOT satisfy locked 2.0.0 dependency
        WriteFile(Project, "Library/PackageCache/com.example.fonts@1.0.0/StalePkg Atlas.png", png);
        WriteText(Project, "Library/PackageCache/com.example.fonts@1.0.0/StalePkg Atlas.png.meta", $"fileFormatVersion: 2\nguid: {stalePkgAtlasGuid}\n");
        // Package .meta WITHOUT companion PNG must NOT satisfy TMP atlas check
        WriteText(Project, "Library/PackageCache/com.example.fonts@2.0.0/OrphanPkg Atlas.png.meta", $"fileFormatVersion: 2\nguid: {orphanPkgAtlasGuid}\n");
        WriteText(Project, "Assets/Fonts/PkgFont.asset", $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Name: PkgFont
              atlas: {fileID: 2800000, guid: {{pkgAtlasGuid}}, type: 3}
            """);
        WriteText(Project, "Assets/Fonts/StalePkg.asset", $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Name: StalePkg
              atlas: {fileID: 2800000, guid: {{stalePkgAtlasGuid}}, type: 3}
            """);
        WriteText(Project, "Assets/Fonts/OrphanPkg.asset", $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Name: OrphanPkg
              atlas: {fileID: 2800000, guid: {{orphanPkgAtlasGuid}}, type: 3}
            """);
        WriteText(Project, "Assets/Fonts/HugeFont.asset", $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Name: HugeFont
              atlas: {fileID: 2800000, guid: {{bigAtlasGuid}}, type: 3}
            """);
        // Two competing fonts in the same directory targeting the same output atlas path
        WriteText(Project, "Assets/Fonts/CompeteA.asset", $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Name: SharedFont
              atlas: {fileID: 2800000, guid: {{competeGuidA}}, type: 3}
            """);
        WriteText(Project, "Assets/Fonts/CompeteB.asset", $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Name: SharedFont
              atlas: {fileID: 2800000, guid: {{competeGuidB}}, type: 3}
            """);

        Assert.Equal(2, Program.Main(["audit-assets", "--project", Project, "--original", Original, "--report", Report]));
        using var auditDoc = JsonDocument.Parse(File.ReadAllBytes(Report));
        var auditItems = auditDoc.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => (Code: i.GetProperty("code").GetString()!, Path: i.GetProperty("path").GetString()!))
            .ToArray();
        Assert.DoesNotContain(auditItems, i => i.Code == "RESOURCE_PATH_MISPLACED" && i.Path.EndsWith("Badge.png", StringComparison.Ordinal) && !i.Path.EndsWith("WrongBadge.png", StringComparison.Ordinal));
        Assert.Contains(auditItems, i => i.Code == "RESOURCE_PATH_MISPLACED" && i.Path == "Assets/UI/Resources/wrong/WrongBadge.png");
        Assert.DoesNotContain(auditItems, i => i.Code == "TMP_ATLAS_MISSING" && i.Path == "Assets/Fonts/PkgFont.asset");
        Assert.DoesNotContain(auditItems, i => i.Code == "TMP_ATLAS_MISSING" && i.Path == "Assets/Fonts/HugeFont.asset");
        Assert.Contains(auditItems, i => i.Code == "TMP_ATLAS_MISSING" && i.Path == "Assets/Fonts/StalePkg.asset");
        Assert.Contains(auditItems, i => i.Code == "TMP_ATLAS_MISSING" && i.Path == "Assets/Fonts/OrphanPkg.asset");
        // Audit reports BOTH competing fonts independently
        Assert.Contains(auditItems, i => i.Code == "TMP_ATLAS_MISSING" && i.Path == "Assets/Fonts/CompeteA.asset");
        Assert.Contains(auditItems, i => i.Code == "TMP_ATLAS_MISSING" && i.Path == "Assets/Fonts/CompeteB.asset");

        string dryReport = Path.Combine(root, "dry-edge.json");
        string realReport = Path.Combine(root, "real-edge.json");
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Project, "--dry-run", "--original", Original, "--report", dryReport]));
        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Project, "--out", Out, "--original", Original, "--report", realReport]));

        static (string, string, string)[] ReadItems(string path)
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            return doc.RootElement.GetProperty("items").EnumerateArray()
                .Select(i => (i.GetProperty("code").GetString()!, i.GetProperty("path").GetString()!, i.GetProperty("detail").GetString()!))
                .ToArray();
        }
        Assert.Equal(ReadItems(realReport), ReadItems(dryReport));
        Assert.True(File.Exists(Path.Combine(Out, "Assets/Resources/icons/WrongBadge.png")));

        // After repair writes one atlas PNG for CompeteA, audit still reports TMP_ATLAS_MISSING for CompeteB
        string postAuditReport = Path.Combine(root, "post-audit.json");
        Assert.Equal(2, Program.Main(["audit-assets", "--project", Out, "--original", Original, "--report", postAuditReport]));
        var postItems = ReadItems(postAuditReport);
        Assert.DoesNotContain(postItems, i => i.Item1 == "TMP_ATLAS_MISSING" && i.Item2 == "Assets/Fonts/CompeteA.asset");
        Assert.Contains(postItems, i => i.Item1 == "TMP_ATLAS_MISSING" && i.Item2 == "Assets/Fonts/CompeteB.asset");
    }

    public void Dispose() => Directory.Delete(root, true);
}

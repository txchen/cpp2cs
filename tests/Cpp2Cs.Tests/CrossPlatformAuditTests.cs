using System.Text;
using System.Text.Json;
using Cpp2Cs.Assets;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed class CrossPlatformAuditTests : IDisposable
{
    readonly string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"cpp2cs-xplat-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(root, true);

    void Write(string relative, string content)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    AssetReport AuditReport(bool portability = false)
    {
        string reportPath = Path.Combine(root, "report.json");
        string projectDir = Path.Combine(root, "Project");
        Directory.CreateDirectory(Path.Combine(projectDir, "Assets"));
        AssetCommands.Run(projectDir, null, null, null, null, reportPath, portability: portability);
        return Reports.Load<AssetReport>(reportPath);
    }

    [Fact]
    public void DetectCultureDependentFloatingPointParseAndAllowInvariantCulture()
    {
        Write("Project/Assets/Editor/EditorParser.cs", """
            class EditorParser {
                float Load(string s) => float.Parse(s);
            }
            """);
        Write("Project/Assets/CustomSingle.cs", """
            namespace Demo {
                static class Single {
                    public static float Parse(string s) => 0f;
                }
                class LocalCaller {
                    float Run(string s) => Single.Parse(s);
                }
            }
            """);
        Write("Project/Assets/Parser.cs", """
            using System;
            using System.Globalization;

            class Parser
            {
                void Bad(string s, UnknownUiField ui)
                {
                    _ = float.Parse(s);
                    _ = double.Parse(s);
                    _ = decimal.Parse(s);
                    _ = Single.Parse(s, NumberStyles.Float);
                    _ = float.TryParse(s, out _);
                    _ = double.TryParse(s, out _);
                    _ = decimal.TryParse(s, out _);
                    _ = float.Parse(s, null);
                    _ = float.Parse(ui.text);
                }

                void Good(string s, UnknownUiField ui)
                {
                    _ = float.Parse(s, CultureInfo.InvariantCulture);
                    _ = double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
                    _ = decimal.Parse(s, provider: CultureInfo.InvariantCulture);
                    _ = double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
                    _ = float.TryParse(s, CultureInfo.InvariantCulture, out _);
                    _ = float.Parse(ui.text, CultureInfo.InvariantCulture);
                    _ = int.Parse(s);
                }
            }
            """);

        Assert.DoesNotContain(AuditReport(portability: false).Items, i => i.Code == "CULTURE_DEPENDENT_PARSE");

        var items = AuditReport(portability: true).Items.Where(i => i.Code == "CULTURE_DEPENDENT_PARSE").ToArray();
        Assert.Equal(9, items.Length);
        Assert.All(items, i => Assert.Equal("Assets/Parser.cs", i.Path));
        Assert.DoesNotContain(items, i => i.Detail.Contains("Line 20:", StringComparison.Ordinal));
    }

    static string EdgeColliderYaml(int fileId, int points, int adjStart = 0, int adjEnd = 0, int enabled = 1, int isTrigger = 0)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"--- !u!68 &{fileId}");
        sb.AppendLine("EdgeCollider2D:");
        sb.AppendLine("  serializedVersion: 3");
        sb.AppendLine($"  m_Enabled: {enabled}");
        sb.AppendLine($"  m_IsTrigger: {isTrigger}");
        sb.AppendLine("  m_Points:");
        for (int i = 0; i < points; i++)
            sb.AppendLine($"  - {{x: {i}, y: 0}}");
        sb.AppendLine($"  m_UseAdjacentStartPoint: {adjStart}");
        sb.AppendLine($"  m_UseAdjacentEndPoint: {adjEnd}");
        return sb.ToString();
    }

    [Fact]
    public void ReportSingleProjectSummaryForBareTwoPointEdgeColliderClusters()
    {
        // Clean case 1: below threshold (9 bare 2-point colliders) + non-bare / 3-point / trigger / disabled colliders.
        var cleanScene = new StringBuilder("%YAML 1.1\n");
        for (int i = 0; i < 9; i++)
            cleanScene.Append(EdgeColliderYaml(100 + i, points: 2));
        cleanScene.Append(EdgeColliderYaml(200, points: 3));
        cleanScene.Append(EdgeColliderYaml(201, points: 2, adjStart: 1));
        cleanScene.Append(EdgeColliderYaml(202, points: 2, adjEnd: 1));
        cleanScene.Append(EdgeColliderYaml(203, points: 2, isTrigger: 1));
        cleanScene.Append(EdgeColliderYaml(204, points: 2, enabled: 0));
        Write("Project/Assets/Scenes/ZoneA.unity", cleanScene.ToString());

        Assert.DoesNotContain(AuditReport().Items, i => i.Code == "PHYSICS2D_BARE_EDGE_SEAMS");

        // Positive case: add 4 bare 2-point colliders in a prefab -> total 13 >= 10 -> emit exactly ONE summary.
        var prefab = new StringBuilder("%YAML 1.1\n");
        for (int i = 0; i < 4; i++)
            prefab.Append(EdgeColliderYaml(300 + i, points: 2));
        Write("Project/Assets/Prefabs/WallSegment.prefab", prefab.ToString());

        var finding = Assert.Single(AuditReport().Items, i => i.Code == "PHYSICS2D_BARE_EDGE_SEAMS");
        Assert.Equal("Assets", finding.Path);
        Assert.Contains("13 bare 2-point EdgeCollider2D", finding.Detail);
        Assert.Contains("Assets/Scenes/ZoneA.unity (9)", finding.Detail);
        Assert.Contains("Assets/Prefabs/WallSegment.prefab (4)", finding.Detail);
        Assert.Contains("x64 -> arm64/Wasm", finding.Detail);
    }

    static string StringTableYaml(string locale, params string[] localizedEntries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("%YAML 1.1");
        sb.AppendLine("--- !u!114 &11400000");
        sb.AppendLine("MonoBehaviour:");
        sb.AppendLine("  m_LocaleId:");
        sb.AppendLine($"    m_Code: {locale}");
        sb.AppendLine("  m_TableData:");
        for (int i = 0; i < localizedEntries.Length; i++)
        {
            sb.AppendLine($"  - m_Id: {i + 1}");
            sb.AppendLine($"    m_Localized: {localizedEntries[i]}");
        }
        return sb.ToString();
    }

    static string TmpFontYaml(int atlasMode, string sourceGuid, params int[] unicodes)
    {
        var sb = new StringBuilder();
        sb.AppendLine("%YAML 1.1");
        sb.AppendLine("--- !u!114 &11400000");
        sb.AppendLine("MonoBehaviour:");
        sb.AppendLine($"  m_SourceFontFile: {{fileID: 12800000, guid: {sourceGuid}, type: 3}}");
        sb.AppendLine($"  m_AtlasPopulationMode: {atlasMode}");
        sb.AppendLine("  m_CharacterTable:");
        foreach (int cp in unicodes)
        {
            sb.AppendLine("  - m_ElementType: 1");
            sb.AppendLine($"    m_Unicode: {cp}");
        }
        return sb.ToString();
    }

    [Fact]
    public void DetectMissingNonAsciiGlyphsInStaticTmpFontsWithoutNoiseOnCleanProjects()
    {
        // Clean 1: StringTable present, no TMP_FontAsset -> 0 noise.
        Write("Project/Assets/Localization/Menu_en.asset", StringTableYaml("en", "Start Game", "Options"));
        Write("Project/Assets/Localization/Menu_ja.asset", StringTableYaml("ja", "\"\\u65E5\\u672C\\u8A9E\"", "開始"));
        Assert.DoesNotContain(AuditReport().Items, i => i.Code == "TMP_CJK_MISSING_GLYPHS");

        // Clean 2: Only a healthy dynamic TMP font with a resolvable source font file -> 0 noise.
        const string fontGuid = "11111111111111111111111111111111";
        Write("Project/Assets/Fonts/Dynamic.ttf", "fake-ttf");
        Write("Project/Assets/Fonts/Dynamic.ttf.meta", $"fileFormatVersion: 2\nguid: {fontGuid}\n");
        Write("Project/Assets/Fonts/DynamicFont.asset", TmpFontYaml(atlasMode: 1, sourceGuid: fontGuid, 0x0041));
        Assert.DoesNotContain(AuditReport().Items, i => i.Code == "TMP_CJK_MISSING_GLYPHS");

        // Clean 3: Static TMP font that covers all localized non-ASCII glyphs (日=65E5, 本=672C, 語=8A9E, 開=958B, 始=59CB).
        Write("Project/Assets/Fonts/StaticUi.asset", TmpFontYaml(atlasMode: 0, sourceGuid: "00000000000000000000000000000000",
            0x65E5, 0x672C, 0x8A9E, 0x958B, 0x59CB));
        Assert.DoesNotContain(AuditReport().Items, i => i.Code == "TMP_CJK_MISSING_GLYPHS");

        // Positive: Add zh locale with missing codepoints (中=4E2D, 文=6587) and an uncovered ja glyph (終=7D42).
        Write("Project/Assets/Localization/Menu_zh.asset", StringTableYaml("zh", "中文"));
        Write("Project/Assets/Localization/Dialog_ja.asset", StringTableYaml("ja", "\"\\u7D42\""));

        var findings = AuditReport().Items.Where(i => i.Code == "TMP_CJK_MISSING_GLYPHS").ToArray();
        Assert.Equal(2, findings.Length);

        var ja = Assert.Single(findings, f => f.Detail.Contains("Locale 'ja'", StringComparison.Ordinal));
        Assert.Contains("missing 1/6", ja.Detail);
        Assert.Contains("U+7D42", ja.Detail);

        var zh = Assert.Single(findings, f => f.Detail.Contains("Locale 'zh'", StringComparison.Ordinal));
        Assert.Contains("missing 2/2", zh.Detail);
        Assert.Contains("U+4E2D", zh.Detail);
        Assert.Contains("U+6587", zh.Detail);
    }
}

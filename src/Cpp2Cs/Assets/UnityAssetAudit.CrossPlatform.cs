using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Cpp2Cs.Assets;

sealed partial class UnityAssetAudit
{
    const int BareEdgeColliderThreshold = 10;

    readonly string projectRoot;
    readonly ConcurrentBag<(string Path, int Count)> bareEdgeFiles = [];
    readonly ConcurrentBag<(string Locale, string Path, HashSet<int> Codepoints)> localizationTables = [];
    readonly ConcurrentBag<(string Path, bool IsStatic, bool HasDynamicSource, HashSet<int> Codepoints)> tmpFonts = [];

    void CheckCrossPlatformAssets(string path, string extension, string text)
    {
        if (extension is ".unity" or ".prefab" && text.Contains("EdgeCollider2D:", StringComparison.Ordinal))
        {
            int bare = CountBareTwoPointEdgeColliders(text);
            if (bare > 0) bareEdgeFiles.Add((path, bare));
        }

        if (extension == ".asset")
        {
            if (text.Contains("m_TableData:", StringComparison.Ordinal) && text.Contains("m_Localized:", StringComparison.Ordinal))
                RecordLocalizationTable(path, text);
            if (text.Contains("m_CharacterTable:", StringComparison.Ordinal) &&
                (text.Contains("m_AtlasPopulationMode:", StringComparison.Ordinal) ||
                 text.Contains("m_FaceInfo:", StringComparison.Ordinal) ||
                 text.Contains("m_GlyphTable:", StringComparison.Ordinal)))
                RecordTmpFontAsset(path, text);
        }
    }

    public void Complete(Action<string, string, string> finding)
    {
        ReportBareEdgeSeams(finding);
        ReportTmpMissingGlyphs(finding);
    }

    void ReportBareEdgeSeams(Action<string, string, string> finding)
    {
        if (bareEdgeFiles.IsEmpty) return;
        var ordered = bareEdgeFiles
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.Path, StringComparer.Ordinal)
            .ToArray();
        int total = ordered.Sum(entry => entry.Count);
        if (total < BareEdgeColliderThreshold) return;

        string Rel(string full) => Path.GetRelativePath(projectRoot, full).Replace(Path.DirectorySeparatorChar, '/');
        string top = string.Join(", ", ordered.Take(3).Select(entry => $"{Rel(entry.Path)} ({entry.Count})"));
        finding(
            Path.Combine(projectRoot, "Assets"),
            "PHYSICS2D_BARE_EDGE_SEAMS",
            $"{total} bare 2-point EdgeCollider2D components across {ordered.Length} scene/prefab files have m_UseAdjacentStartPoint: 0 and m_UseAdjacentEndPoint: 0 (top: {top}). Bare endpoints risk cross-platform x64 -> arm64/Wasm Box2D seam snags.");
    }

    void ReportTmpMissingGlyphs(Action<string, string, string> finding)
    {
        if (localizationTables.IsEmpty || tmpFonts.IsEmpty) return;
        var fonts = tmpFonts.ToArray();
        int staticCount = fonts.Count(f => f.IsStatic);
        if (staticCount == 0) return;

        int dynamicWithSource = fonts.Count(f => !f.IsStatic && f.HasDynamicSource);
        HashSet<int> covered = [];
        foreach (var font in fonts)
            covered.UnionWith(font.Codepoints);

        foreach (var group in localizationTables.GroupBy(t => t.Locale, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            HashSet<int> required = [];
            foreach (var table in group)
                required.UnionWith(table.Codepoints);
            if (required.Count == 0) continue;

            var missing = required.Where(cp => !covered.Contains(cp)).Order().ToArray();
            if (missing.Length == 0) continue;

            string reportPath = group
                .OrderBy(t => t.Path, StringComparer.Ordinal)
                .FirstOrDefault(t => t.Codepoints.Any(cp => !covered.Contains(cp))).Path
                ?? Path.Combine(projectRoot, "Assets");

            string samples = string.Join(", ", missing.Take(8).Select(cp => $"U+{cp:X4}"));
            string fontSummary = dynamicWithSource > 0
                ? $"{staticCount} static, {dynamicWithSource} dynamic with source"
                : $"{staticCount} static";
            finding(
                reportPath,
                "TMP_CJK_MISSING_GLYPHS",
                $"Locale '{group.Key}' is missing {missing.Length}/{required.Count} non-ASCII glyphs in TMP_FontAsset character tables ({fontSummary}); sample missing: {samples}.");
        }
    }

    internal static int CountBareTwoPointEdgeColliders(string text)
    {
        int count = 0;
        int searchPos = 0;
        while (searchPos < text.Length)
        {
            int idx = text.IndexOf("EdgeCollider2D:", searchPos, StringComparison.Ordinal);
            if (idx < 0) break;
            searchPos = idx + 15;
            if (idx > 0 && text[idx - 1] != '\n' && text[idx - 1] != '\r') continue;

            int lineEnd = text.IndexOf('\n', searchPos);
            int pos = lineEnd < 0 ? text.Length : lineEnd + 1;

            bool disabled = false;
            bool trigger = false;
            bool useAdjStart = false;
            bool useAdjEnd = false;
            int pointCount = 0;
            bool inPoints = false;
            int pointsIndent = -1;

            while (pos < text.Length)
            {
                int nl = text.IndexOf('\n', pos);
                int len = (nl < 0 ? text.Length : nl) - pos;
                var raw = text.AsSpan(pos, len).TrimEnd('\r');
                pos = nl < 0 ? text.Length : nl + 1;

                if (raw.StartsWith("--- !u!", StringComparison.Ordinal)) break;
                var trimmed = raw.TrimStart(' ');
                if (trimmed.IsEmpty || trimmed[0] == '#') continue;
                int indent = raw.Length - trimmed.Length;

                if (inPoints)
                {
                    if (indent < pointsIndent || indent == pointsIndent && !trimmed.StartsWith("- ", StringComparison.Ordinal))
                    {
                        inPoints = false;
                    }
                    else
                    {
                        if (indent == pointsIndent && trimmed.StartsWith("- ", StringComparison.Ordinal))
                            pointCount++;
                        continue;
                    }
                }

                if (trimmed.StartsWith("m_Enabled:", StringComparison.Ordinal))
                {
                    var val = TrimYamlScalar(trimmed[10..]);
                    if (val.SequenceEqual("0")) disabled = true;
                }
                else if (trimmed.StartsWith("m_IsTrigger:", StringComparison.Ordinal))
                {
                    var val = TrimYamlScalar(trimmed[12..]);
                    if (val.SequenceEqual("1")) trigger = true;
                }
                else if (trimmed.StartsWith("m_UseAdjacentStartPoint:", StringComparison.Ordinal))
                {
                    var val = TrimYamlScalar(trimmed[24..]);
                    if (val.SequenceEqual("1")) useAdjStart = true;
                }
                else if (trimmed.StartsWith("m_UseAdjacentEndPoint:", StringComparison.Ordinal))
                {
                    var val = TrimYamlScalar(trimmed[22..]);
                    if (val.SequenceEqual("1")) useAdjEnd = true;
                }
                else if (trimmed.StartsWith("m_Points:", StringComparison.Ordinal))
                {
                    var rest = TrimYamlScalar(trimmed[9..]);
                    if (rest.IsEmpty)
                    {
                        inPoints = true;
                        pointsIndent = indent;
                    }
                    else if (rest[0] == '[')
                    {
                        int braces = 0;
                        foreach (char ch in rest)
                            if (ch == '{') braces++;
                        pointCount = braces;
                    }
                }
            }

            if (!disabled && !trigger && pointCount == 2 && !useAdjStart && !useAdjEnd)
                count++;
        }
        return count;
    }

    void RecordLocalizationTable(string path, string text)
    {
        string locale = ExtractLocaleCode(text);
        if (locale.Length == 0)
            locale = Path.GetFileNameWithoutExtension(path);

        HashSet<int> codepoints = [];
        int pos = 0;
        bool inTable = false;
        int tableIndent = -1;

        while (pos < text.Length)
        {
            int nl = text.IndexOf('\n', pos);
            int len = (nl < 0 ? text.Length : nl) - pos;
            var raw = text.AsSpan(pos, len).TrimEnd('\r');
            pos = nl < 0 ? text.Length : nl + 1;

            if (raw.StartsWith("--- !u!", StringComparison.Ordinal))
            {
                inTable = false;
                continue;
            }
            var trimmed = raw.TrimStart(' ');
            if (trimmed.IsEmpty || trimmed[0] == '#') continue;
            int indent = raw.Length - trimmed.Length;

            if (!inTable)
            {
                if (trimmed.StartsWith("m_TableData:", StringComparison.Ordinal))
                {
                    inTable = true;
                    tableIndent = indent;
                }
                continue;
            }

            if (indent < tableIndent || indent == tableIndent && !trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                inTable = false;
                continue;
            }

            var content = trimmed.StartsWith("- ", StringComparison.Ordinal) ? trimmed[2..].TrimStart(' ') : trimmed;
            if (!content.StartsWith("m_Localized:", StringComparison.Ordinal)) continue;

            int keyIndent = indent + (trimmed.Length - content.Length);
            var firstVal = content[12..].TrimStart(" \t");
            StringBuilder valueBuilder = new();
            valueBuilder.Append(firstVal);

            // Gather YAML multiline scalar continuations indented deeper than m_Localized:.
            while (pos < text.Length)
            {
                int nextNl = text.IndexOf('\n', pos);
                int nextLen = (nextNl < 0 ? text.Length : nextNl) - pos;
                var nextRaw = text.AsSpan(pos, nextLen).TrimEnd('\r');
                var nextTrim = nextRaw.TrimStart(' ');
                if (nextRaw.StartsWith("--- !u!", StringComparison.Ordinal)) break;
                if (nextTrim.IsEmpty)
                {
                    pos = nextNl < 0 ? text.Length : nextNl + 1;
                    continue;
                }
                int nextIndent = nextRaw.Length - nextTrim.Length;
                if (nextIndent <= keyIndent) break;
                if (nextTrim.StartsWith("m_", StringComparison.Ordinal) && nextTrim.Contains(':')) break;
                valueBuilder.Append('\n');
                valueBuilder.Append(nextTrim);
                pos = nextNl < 0 ? text.Length : nextNl + 1;
            }

            string decoded = DecodeYamlString(valueBuilder.ToString());
            foreach (var rune in decoded.EnumerateRunes())
            {
                if (rune.Value <= 0x7F) continue;
                var cat = Rune.GetUnicodeCategory(rune);
                if (cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator or
                    UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or
                    UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
                    continue;
                codepoints.Add(rune.Value);
            }
        }

        localizationTables.Add((locale, path, codepoints));
    }

    void RecordTmpFontAsset(string path, string text)
    {
        int atlasMode = 0;
        bool hasDynamicSource = false;
        HashSet<int> codepoints = [];

        int pos = 0;
        bool inCharTable = false;
        int charTableIndent = -1;

        while (pos < text.Length)
        {
            int nl = text.IndexOf('\n', pos);
            int len = (nl < 0 ? text.Length : nl) - pos;
            var raw = text.AsSpan(pos, len).TrimEnd('\r');
            pos = nl < 0 ? text.Length : nl + 1;

            if (raw.StartsWith("--- !u!", StringComparison.Ordinal))
            {
                inCharTable = false;
                continue;
            }
            var trimmed = raw.TrimStart(' ');
            if (trimmed.IsEmpty || trimmed[0] == '#') continue;
            int indent = raw.Length - trimmed.Length;

            if (inCharTable)
            {
                if (indent < charTableIndent || indent == charTableIndent && !trimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    inCharTable = false;
                }
                else
                {
                    var item = trimmed.StartsWith("- ", StringComparison.Ordinal) ? trimmed[2..].TrimStart(' ') : trimmed;
                    if (item.StartsWith("m_Unicode:", StringComparison.Ordinal))
                    {
                        var val = TrimYamlScalar(item[10..]);
                        if (uint.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint cp) && cp <= 0x10FFFF)
                            codepoints.Add((int)cp);
                    }
                    continue;
                }
            }

            if (trimmed.StartsWith("m_AtlasPopulationMode:", StringComparison.Ordinal))
            {
                var val = TrimYamlScalar(trimmed[22..]);
                int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out atlasMode);
            }
            else if (trimmed.StartsWith("m_SourceFontFile:", StringComparison.Ordinal))
            {
                string guid = ReferenceGuid(trimmed[17..].ToString());
                if (guid.Length != 0 && !EmptyGuid(guid) && assets.Contains(guid))
                    hasDynamicSource = true;
            }
            else if (trimmed.StartsWith("m_CharacterTable:", StringComparison.Ordinal))
            {
                var rest = TrimYamlScalar(trimmed[17..]);
                if (rest.IsEmpty)
                {
                    inCharTable = true;
                    charTableIndent = indent;
                }
            }
        }

        // Treat dynamic fonts without a resolvable source font file as static at runtime.
        bool isStatic = atlasMode != 1 || !hasDynamicSource;
        tmpFonts.Add((path, isStatic, hasDynamicSource, codepoints));
    }

    static string ExtractLocaleCode(string text)
    {
        int idx = text.IndexOf("m_LocaleId:", StringComparison.Ordinal);
        if (idx >= 0)
        {
            int pos = text.IndexOf('\n', idx);
            if (pos >= 0)
            {
                pos++;
                for (int lines = 0; lines < 4 && pos < text.Length; lines++)
                {
                    int nl = text.IndexOf('\n', pos);
                    var raw = text.AsSpan(pos, (nl < 0 ? text.Length : nl) - pos).TrimEnd('\r').Trim();
                    pos = nl < 0 ? text.Length : nl + 1;
                    if (raw.StartsWith("m_Code:", StringComparison.Ordinal))
                        return DecodeYamlString(raw[7..].Trim().ToString()).Trim();
                }
            }
        }
        return Scalar(Field(text, "m_Code"));
    }

    static ReadOnlySpan<char> TrimYamlScalar(ReadOnlySpan<char> span)
    {
        int hash = span.IndexOf('#');
        if (hash >= 0 && (hash == 0 || char.IsWhiteSpace(span[hash - 1])))
            span = span[..hash];
        return span.Trim().Trim("'\"");
    }

    internal static string DecodeYamlString(string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 0) return "";
        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
            return raw[1..^1].Replace("''", "'", StringComparison.Ordinal);
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            StringBuilder sb = new(raw.Length - 2);
            for (int i = 1; i < raw.Length - 1; i++)
            {
                char ch = raw[i];
                if (ch != '\\' || i + 1 >= raw.Length - 1)
                {
                    sb.Append(ch);
                    continue;
                }
                char esc = raw[++i];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case '0': sb.Append('\0'); break;
                    case '\n': break;
                    case 'x' when i + 2 < raw.Length - 1 &&
                        int.TryParse(raw.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int xVal):
                        sb.Append((char)xVal);
                        i += 2;
                        break;
                    case 'u' when i + 4 < raw.Length - 1 &&
                        int.TryParse(raw.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int uVal):
                        sb.Append((char)uVal);
                        i += 4;
                        break;
                    case 'U' when i + 8 < raw.Length - 1 &&
                        int.TryParse(raw.AsSpan(i + 1, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int bigVal) &&
                        Rune.TryCreate(bigVal, out var rune):
                        sb.Append(rune);
                        i += 8;
                        break;
                    default:
                        sb.Append(esc);
                        break;
                }
            }
            return sb.ToString();
        }
        return WithoutComments(raw).Trim();
    }
}

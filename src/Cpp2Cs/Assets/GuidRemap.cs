using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed class GuidRemap
{
    static readonly Regex Hex32 = new(@"\A[0-9a-fA-F]{32}\z");
    static readonly JsonDocumentOptions StrictJson = new() { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false };

    sealed record Rule(string FromGuid, long? FromFileId, string ToGuid, long? ToFileId);

    readonly Dictionary<(string Guid, long? FileId), Rule> rules = [];
    readonly Dictionary<string, long>? shaderIds;

    GuidRemap(Dictionary<(string, long?), Rule> rules) => this.rules = rules;
    GuidRemap(Dictionary<string, long> shaderIds) => this.shaderIds = shaderIds;

    public static GuidRemap? ShaderSources(string[] files)
    {
        if (!files.Any(p => Path.GetExtension(p).ToLowerInvariant() is ".shader" or ".compute")) return null;
        var ids = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in UnityAssetAudit.AssetsByGuid(files))
        {
            if (group.Count() != 1 || group.Key.All(c => c == '0')) continue;
            string path = group.Single();
            long id = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".shader" => 4800000,
                ".compute" => 7200000,
                _ => 0
            };
            if (id == 0 || !File.Exists(path)) continue;
            string? first = File.ReadLines(path).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))?.TrimStart();
            if (first == null || first.StartsWith("%YAML", StringComparison.Ordinal) || first.StartsWith("--- !u!", StringComparison.Ordinal)) continue;
            ids.Add(group.Key, id);
        }
        return ids.Count == 0 ? null : new GuidRemap(ids);
    }

    public static GuidRemap Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path), StrictJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("GUID remap file must be a JSON object.");

        var rootSeen = new HashSet<string>(StringComparer.Ordinal);
        int? schemaVersion = null;
        JsonElement? remapsElement = null;
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (!rootSeen.Add(prop.Name))
                throw new InvalidDataException($"Duplicate GUID remap property: {prop.Name}.");
            if (prop.Name == "schemaVersion" && prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int v))
                schemaVersion = v;
            else if (prop.Name == "remaps" && prop.Value.ValueKind == JsonValueKind.Array)
                remapsElement = prop.Value;
            else
                throw new InvalidDataException($"Unsupported GUID remap property: {prop.Name}.");
        }
        if (schemaVersion != 1 || remapsElement == null)
            throw new InvalidDataException("GUID remap file requires schemaVersion 1 and a remaps array.");

        var map = new Dictionary<(string, long?), Rule>();
        foreach (var item in remapsElement.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Each GUID remap entry must be a JSON object.");
            var itemSeen = new HashSet<string>(StringComparer.Ordinal);
            string? fromGuid = null, toGuid = null;
            long? fromFileId = null, toFileId = null;
            foreach (var prop in item.EnumerateObject())
            {
                if (!itemSeen.Add(prop.Name))
                    throw new InvalidDataException($"Duplicate GUID remap entry field: {prop.Name}.");
                switch (prop.Name)
                {
                    case "fromGuid" when prop.Value.ValueKind == JsonValueKind.String:
                        fromGuid = prop.Value.GetString();
                        break;
                    case "toGuid" when prop.Value.ValueKind == JsonValueKind.String:
                        toGuid = prop.Value.GetString();
                        break;
                    case "fromFileId" when prop.Value.ValueKind == JsonValueKind.Null:
                        fromFileId = null;
                        break;
                    case "fromFileId" when prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out long fid):
                        fromFileId = fid;
                        break;
                    case "toFileId" when prop.Value.ValueKind == JsonValueKind.Null:
                        toFileId = null;
                        break;
                    case "toFileId" when prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out long tid):
                        toFileId = tid;
                        break;
                    default:
                        throw new InvalidDataException($"Invalid GUID remap field: {prop.Name}.");
                }
            }
            if (fromGuid == null || !Hex32.IsMatch(fromGuid) || toGuid == null || !Hex32.IsMatch(toGuid))
                throw new InvalidDataException("GUID remap entries require valid 32-hex fromGuid and toGuid.");
            var key = (fromGuid.ToLowerInvariant(), fromFileId);
            if (!map.TryAdd(key, new(key.Item1, fromFileId, toGuid.ToLowerInvariant(), toFileId)))
                throw new InvalidDataException($"Duplicate GUID remap key ({fromGuid}, {fromFileId?.ToString() ?? "*"}).");
        }
        if (map.Count == 0)
            throw new InvalidDataException("GUID remap file must contain at least one remap entry.");
        return new(map);
    }

    public string Apply(string text, out int replacements)
    {
        int count = 0;
        var output = new StringBuilder(text.Length);
        bool inSingle = false, inDouble = false;
        int blockScalarIndent = -1;
        int plainScalarIndent = -1;
        int flowDepth = 0;
        bool startAtToken = true;
        int pos = 0;
        while (pos < text.Length)
        {
            int lineEnd = text.IndexOf('\n', pos);
            int nextPos = lineEnd < 0 ? text.Length : lineEnd + 1;
            string line = text[pos..nextPos];

            if (flowDepth == 0 && blockScalarIndent >= 0)
            {
                if (string.IsNullOrWhiteSpace(line) || LeadingSpaces(line) > blockScalarIndent)
                {
                    output.Append(line);
                    pos = nextPos;
                    startAtToken = true;
                    continue;
                }
                blockScalarIndent = -1;
            }

            if (flowDepth == 0 && plainScalarIndent >= 0)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    output.Append(line);
                    pos = nextPos;
                    startAtToken = true;
                    continue;
                }
                if (line.StartsWith("---", StringComparison.Ordinal) ||
                    line.StartsWith("...", StringComparison.Ordinal) ||
                    LeadingSpaces(line) <= plainScalarIndent)
                {
                    plainScalarIndent = -1;
                }
                else
                {
                    output.Append(line);
                    pos = nextPos;
                    startAtToken = true;
                    continue;
                }
            }

            int next = RewriteFromLine(text, pos, nextPos, output, ref count, ref inSingle, ref inDouble, ref blockScalarIndent, ref plainScalarIndent, ref flowDepth, startAtToken);
            startAtToken = next == nextPos && !inSingle && !inDouble;
            pos = next;
        }
        replacements = count;
        return output.ToString();
    }

    static int LeadingSpaces(string line)
    {
        int n = 0;
        while (n < line.Length && line[n] == ' ') n++;
        return n;
    }

    static int KeyColumn(string line)
    {
        int n = LeadingSpaces(line);
        while (n + 1 < line.Length && line[n] == '-' && line[n + 1] == ' ')
        {
            n += 2;
            while (n < line.Length && line[n] == ' ') n++;
        }
        return n;
    }

    static bool IsBlockScalarTail(string line, int index)
    {
        int i = index + 1;
        while (i < line.Length && (line[i] is '+' or '-' || (line[i] >= '1' && line[i] <= '9'))) i++;
        while (i < line.Length && line[i] is ' ' or '\t') i++;
        return i >= line.Length || line[i] is '\r' or '\n' || line[i] == '#';
    }

    static int ScanNodeProperty(string line, int start)
    {
        if (line[start] == '!' && start + 1 < line.Length && line[start + 1] == '<')
        {
            int end = line.IndexOf('>', start + 2);
            return end >= 0 ? end + 1 : line.Length;
        }
        int i = start + 1;
        while (i < line.Length && line[i] is not (' ' or '\t' or '\r' or '\n' or ',' or ']' or '}')) i++;
        return i;
    }

    int RewriteFromLine(string text, int lineStart, int lineEnd, StringBuilder sb, ref int count, ref bool inSingle, ref bool inDouble, ref int blockScalarIndent, ref int plainScalarIndent, ref int flowDepth, bool initialAtTokenStart)
    {
        string line = text[lineStart..lineEnd];
        bool atTokenStart = initialAtTokenStart && !inSingle && !inDouble;
        bool justClosedQuote = false;
        bool sawColonOutsideFlow = false;
        int lastDashCol = -1;
        int i = 0;
        while (i < line.Length)
        {
            char c = line[i];
            if (inSingle)
            {
                sb.Append(c);
                if (c == '\'' && i + 1 < line.Length && line[i + 1] == '\'') { sb.Append(line[++i]); }
                else if (c == '\'') { inSingle = false; justClosedQuote = true; }
                i++;
                continue;
            }
            if (inDouble)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < line.Length) { sb.Append(line[++i]); }
                else if (c == '"') { inDouble = false; justClosedQuote = true; }
                i++;
                continue;
            }
            if (c is ' ' or '\t')
            {
                sb.Append(c);
                i++;
                continue;
            }
            if (c is '\r' or '\n')
            {
                justClosedQuote = false;
                sb.Append(c);
                i++;
                continue;
            }
            if (c == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1])))
            {
                plainScalarIndent = -1;
                sb.Append(line, i, line.Length - i);
                return lineEnd;
            }
            if (atTokenStart && c is '&' or '!')
            {
                int end = ScanNodeProperty(line, i);
                sb.Append(line, i, end - i);
                i = end;
                justClosedQuote = false;
                continue;
            }
            if (c == '\'' && atTokenStart) { inSingle = true; atTokenStart = false; justClosedQuote = false; plainScalarIndent = -1; sb.Append(c); i++; continue; }
            if (c == '"' && atTokenStart) { inDouble = true; atTokenStart = false; justClosedQuote = false; plainScalarIndent = -1; sb.Append(c); i++; continue; }
            if ((c == '|' || c == '>') && atTokenStart && flowDepth == 0 && IsBlockScalarTail(line, i))
            {
                blockScalarIndent = sawColonOutsideFlow ? KeyColumn(line) : (lastDashCol >= 0 ? lastDashCol : LeadingSpaces(line));
                plainScalarIndent = -1;
                sb.Append(line, i, line.Length - i);
                return lineEnd;
            }
            if (c == '{' && atTokenStart)
            {
                justClosedQuote = false;
                int absOpen = lineStart + i;
                int absClose = FindMappingClose(text, absOpen + 1);
                if (absClose > absOpen && TryRewriteMapping(text[(absOpen + 1)..absClose], out string rewritten))
                {
                    sb.Append('{').Append(rewritten).Append('}');
                    count++;
                    atTokenStart = false;
                    plainScalarIndent = -1;
                    if (absClose < lineEnd)
                    {
                        i = (absClose - lineStart) + 1;
                        continue;
                    }
                    return absClose + 1;
                }
                flowDepth++;
                atTokenStart = true;
                plainScalarIndent = -1;
                sb.Append(c);
                i++;
                continue;
            }
            if (c == '[' && atTokenStart) { flowDepth++; atTokenStart = true; justClosedQuote = false; plainScalarIndent = -1; sb.Append(c); i++; continue; }
            if (c is '}' or ']' && flowDepth > 0) { flowDepth--; atTokenStart = false; justClosedQuote = false; sb.Append(c); i++; continue; }
            if (c == ',' && flowDepth > 0) { atTokenStart = true; justClosedQuote = false; sb.Append(c); i++; continue; }
            if (c == ':' && ((flowDepth > 0 && justClosedQuote) || i + 1 >= line.Length || line[i + 1] is ' ' or '\t' or '\r' or '\n' || (flowDepth > 0 && line[i + 1] is ',' or '}' or ']')))
            {
                if (flowDepth == 0) sawColonOutsideFlow = true;
                atTokenStart = true;
                justClosedQuote = false;
                plainScalarIndent = -1;
                sb.Append(c);
                i++;
                continue;
            }
            if (c == '-' && atTokenStart && flowDepth == 0 && (i + 1 >= line.Length || line[i + 1] is ' ' or '\t' or '\r' or '\n'))
            {
                lastDashCol = i;
                atTokenStart = true;
                justClosedQuote = false;
                sb.Append(c);
                i++;
                continue;
            }
            if (atTokenStart && flowDepth == 0 && (sawColonOutsideFlow || lastDashCol >= 0))
                plainScalarIndent = sawColonOutsideFlow ? KeyColumn(line) : lastDashCol;
            atTokenStart = false;
            justClosedQuote = false;
            sb.Append(c);
            i++;
        }
        return lineEnd;
    }

    static int FindMappingClose(string text, int start)
    {
        bool inSingle = false, inDouble = false, atStart = true;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (inSingle)
            {
                if (c == '\'' && i + 1 < text.Length && text[i + 1] == '\'') { i++; continue; }
                if (c == '\'') inSingle = false;
                continue;
            }
            if (inDouble)
            {
                if (c == '\\') { i++; continue; }
                if (c == '"') inDouble = false;
                continue;
            }
            if (c is ' ' or '\t' or '\r' or '\n') continue;
            if (c == '#' && (i == start || char.IsWhiteSpace(text[i - 1])))
            {
                int nl = text.IndexOf('\n', i);
                if (nl < 0) return -1;
                i = nl;
                continue;
            }
            if (c == '\'' && atStart) { inSingle = true; atStart = false; continue; }
            if (c == '"' && atStart) { inDouble = true; atStart = false; continue; }
            if (c is '{' or '[') return -1;
            if (c == '}') return i;
            if (c is ',' or ':') { atStart = true; continue; }
            atStart = false;
        }
        return -1;
    }

    bool TryRewriteMapping(string inner, out string rewritten)
    {
        rewritten = "";
        int p = 0;
        void SkipWsAndComments()
        {
            while (p < inner.Length)
            {
                char c = inner[p];
                if (c is ' ' or '\t' or '\r' or '\n') { p++; continue; }
                if (c == '#' && (p == 0 || char.IsWhiteSpace(inner[p - 1])))
                {
                    int nl = inner.IndexOf('\n', p);
                    p = nl < 0 ? inner.Length : nl + 1;
                    continue;
                }
                break;
            }
        }

        bool ReadScalar(bool stopAtColon, out string rawText, out bool quoted)
        {
            rawText = "";
            quoted = false;
            if (p >= inner.Length) return false;
            int start = p;
            char first = inner[p];
            if (first == '\'')
            {
                quoted = true;
                p++;
                while (p < inner.Length)
                {
                    if (inner[p] == '\'' && p + 1 < inner.Length && inner[p + 1] == '\'') { p += 2; continue; }
                    if (inner[p] == '\'') { p++; rawText = inner[start..p]; return true; }
                    p++;
                }
                return false;
            }
            if (first == '"')
            {
                quoted = true;
                p++;
                while (p < inner.Length)
                {
                    if (inner[p] == '\\' && p + 1 < inner.Length) { p += 2; continue; }
                    if (inner[p] == '"') { p++; rawText = inner[start..p]; return true; }
                    p++;
                }
                return false;
            }
            while (p < inner.Length)
            {
                char c = inner[p];
                if (c is '{' or '[' or '}' or ']') return false;
                if (c == ',') break;
                if (stopAtColon && c == ':' && (p + 1 >= inner.Length || inner[p + 1] is ' ' or '\t' or '\r' or '\n' or ',')) break;
                if (c == '#' && p > start && char.IsWhiteSpace(inner[p - 1])) break;
                p++;
            }
            rawText = inner[start..p].Trim();
            return rawText.Length != 0;
        }

        static bool TryParseStrictHex(ReadOnlySpan<char> hex, out int value)
        {
            value = 0;
            foreach (char h in hex)
                if (!char.IsAsciiHexDigit(h)) return false;
            return int.TryParse(hex, System.Globalization.NumberStyles.AllowHexSpecifier, null, out value);
        }

        static bool TryDecodeScalar(string raw, bool quoted, out string decoded)
        {
            decoded = raw;
            if (!quoted) return true;
            if (raw.Length < 2) return false;
            if (raw[0] == '\'')
            {
                decoded = raw[1..^1].Replace("''", "'", StringComparison.Ordinal);
                return true;
            }
            var sb = new StringBuilder(raw.Length - 2);
            int end = raw.Length - 1;
            for (int i = 1; i < end; i++)
            {
                char ch = raw[i];
                if (ch != '\\') { sb.Append(ch); continue; }
                if (++i >= end) return false;
                char esc = raw[i];
                switch (esc)
                {
                    case '0': sb.Append('\0'); break;
                    case 'a': sb.Append('\a'); break;
                    case 'b': sb.Append('\b'); break;
                    case 't' or '\t': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'v': sb.Append('\v'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'e': sb.Append('\u001B'); break;
                    case ' ': sb.Append(' '); break;
                    case '"': sb.Append('"'); break;
                    case '/': sb.Append('/'); break;
                    case '\\': sb.Append('\\'); break;
                    case 'N': sb.Append('\u0085'); break;
                    case '_': sb.Append('\u00A0'); break;
                    case 'L': sb.Append('\u2028'); break;
                    case 'P': sb.Append('\u2029'); break;
                    case '\r' or '\n':
                        if (esc == '\r' && i + 1 < end && raw[i + 1] == '\n') i++;
                        while (i + 1 < end && raw[i + 1] is ' ' or '\t') i++;
                        break;
                    case 'x':
                        if (i + 2 >= end || !TryParseStrictHex(raw.AsSpan(i + 1, 2), out int hex2))
                            return false;
                        sb.Append((char)hex2);
                        i += 2;
                        break;
                    case 'u':
                        if (i + 4 >= end || !TryParseStrictHex(raw.AsSpan(i + 1, 4), out int hex4))
                            return false;
                        sb.Append((char)hex4);
                        i += 4;
                        break;
                    case 'U':
                        if (i + 8 >= end || !TryParseStrictHex(raw.AsSpan(i + 1, 8), out int hex8) || !Rune.TryCreate(hex8, out var rune))
                            return false;
                        sb.Append(rune.ToString());
                        i += 8;
                        break;
                    default:
                        return false;
                }
            }
            decoded = sb.ToString();
            return true;
        }

        long? fileId = null;
        string? guid = null;
        bool hasType3 = false;
        int type2Offset = -1;
        bool seenFileId = false, seenGuid = false, seenType = false;
        var entries = new List<(string RawKey, string Key, string Value, bool QuotedValue)>();

        while (true)
        {
            SkipWsAndComments();
            if (p >= inner.Length) break;
            if (!ReadScalar(stopAtColon: true, out string rawKey, out bool keyQuoted)) return false;
            SkipWsAndComments();
            if (p >= inner.Length || inner[p] != ':') return false;
            if (!keyQuoted && p + 1 < inner.Length && inner[p + 1] is not (' ' or '\t' or '\r' or '\n' or ',')) return false;
            p++; // consume ':'
            SkipWsAndComments();
            int valueStart = p;
            if (!ReadScalar(stopAtColon: false, out string val, out bool valQuoted)) return false;

            if (!TryDecodeScalar(rawKey, keyQuoted, out string key)) return false;
            if (!TryDecodeScalar(val, valQuoted, out string decodedVal)) return false;
            entries.Add((rawKey, key, val, valQuoted));
            switch (key)
            {
                case "fileID":
                    if (seenFileId || valQuoted || !long.TryParse(val, out long parsedFid)) return false;
                    seenFileId = true;
                    fileId = parsedFid;
                    break;
                case "guid":
                    if (seenGuid || !Hex32.IsMatch(decodedVal)) return false;
                    seenGuid = true;
                    guid = decodedVal.ToLowerInvariant();
                    break;
                case "type":
                    if (seenType || valQuoted) return false;
                    seenType = true;
                    hasType3 = val == "3";
                    if (val == "2") type2Offset = valueStart;
                    break;
            }

            SkipWsAndComments();
            if (p < inner.Length)
            {
                if (inner[p] != ',') return false;
                p++;
            }
        }

        if (fileId == null || guid == null) return false;
        if (shaderIds != null)
        {
            if (type2Offset < 0 || entries.Count != 3 || !shaderIds.TryGetValue(guid, out long id) || fileId != id) return false;
            rewritten = inner[..type2Offset] + "3" + inner[(type2Offset + 1)..];
            return true;
        }
        if (!hasType3) return false;
        if (!rules.TryGetValue((guid, fileId.Value), out var rule) && !rules.TryGetValue((guid, null), out rule))
            return false;

        long newFid = rule.ToFileId ?? fileId.Value;
        string newGuid = rule.ToGuid;
        if (newFid == fileId.Value && string.Equals(newGuid, guid, StringComparison.OrdinalIgnoreCase))
            return false;

        var rebuilt = new List<string>(entries.Count);
        foreach (var (rawKey, key, val, valQuoted) in entries)
        {
            if (key == "fileID") rebuilt.Add($"{rawKey}: {newFid}");
            else if (key == "guid")
            {
                string formattedGuid = valQuoted ? $"{val[0]}{newGuid}{val[0]}" : newGuid;
                rebuilt.Add($"{rawKey}: {formattedGuid}");
            }
            else rebuilt.Add($"{rawKey}: {val}");
        }
        rewritten = string.Join(", ", rebuilt);
        return true;
    }
}

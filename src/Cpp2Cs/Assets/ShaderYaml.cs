using System.Buffers.Binary;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed record ShaderPass(string Name, Dictionary<string, string> State, Dictionary<string, string> Tags);
sealed record SubShader(Dictionary<string, string> Tags, List<ShaderPass> Passes);
sealed record ShaderTexture(string Name, string Guid, string FileId);
sealed record ShaderBlock(int Platform, int Offset, int CompressedLength, int DecompressedLength)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kernel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Variant { get; init; }
}

static class ShaderYaml
{
    public static string Guid(string meta) =>
        Regex.Match(meta, @"(?m)^guid:[ \t]*([0-9a-fA-F]{32})\b").Groups[1].Value.ToLowerInvariant();

    public static string Name(string text)
    {
        string name = "";
        bool parsed = false;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            var value = line.TrimEnd();
            if (value.SequenceEqual("  m_ParsedForm:")) parsed = true;
            if (parsed && value.StartsWith("    m_Name:")) return Scalar(value[11..].ToString());
            if (value.StartsWith("  m_Name:")) name = Scalar(value[9..].ToString());
        }
        return name;
    }

    static string Scalar(string value) => value.Trim().Trim('"', '\'');

    public static IEnumerable<ShaderTexture> Textures(string text)
    {
        if (!text.Contains("nonModifiableTextures:", StringComparison.OrdinalIgnoreCase)) yield break;
        int indent = -1;
        string? first = null;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            string entry = line.Trim();
            if (entry.Length == 0) continue;
            int spaces = line.Length - line.TrimStart().Length;
            if (entry is "nonModifiableTextures:" or "m_NonModifiableTextures:")
            {
                indent = spaces;
                first = null;
                continue;
            }
            if (indent < 0) continue;
            if (spaces < indent || spaces == indent && !entry.StartsWith("- ", StringComparison.Ordinal))
            {
                indent = -1;
                first = null;
                continue;
            }
            if (entry.Contains('{'))
                while (!entry.Contains('}') && reader.ReadLine() is { } continuation)
                    entry += " " + continuation.Trim();
            string[] pair = entry.TrimStart('-', ' ').Split(':', 2);
            if (pair.Length != 2) continue;
            string key = Scalar(pair[0]);
            if (key == "first") { first = Scalar(pair[1]); continue; }
            if (key == "second" && first != null)
            {
                key = first;
                first = null;
            }
            string guid = Regex.Match(pair[1], @"\bguid:\s*([0-9a-fA-F]{32})\b").Groups[1].Value;
            string id = Regex.Match(pair[1], @"\bfileID:\s*(-?\d+)").Groups[1].Value;
            if (guid.Length == 0 && id.Length == 0) continue;
            yield return new(key, guid.ToLowerInvariant(), id);
        }
    }

    public static List<SubShader> SubShaders(string text)
    {
        List<SubShader> result = [];
        Stack<(int Indent, string Key)> parents = new();
        foreach (string line in text.Split('\n'))
        {
            string field = line.TrimStart();
            int indent = line.Length - field.Length;
            if (indent == 2 && field.StartsWith("platforms:", StringComparison.Ordinal)) break;
            if (field.Length == 0) continue;
            bool item = field.StartsWith("- ", StringComparison.Ordinal);
            while (parents.TryPeek(out var top) && (top.Indent > indent || top.Indent == indent && !item)) parents.Pop();
            string? parent = parents.Count == 0 ? null : parents.Peek().Key;
            if (item)
            {
                if (parent == "m_SubShaders") result.Add(new([], []));
                else if (parent == "m_Passes" && result.Count != 0) result[^1].Passes.Add(new("", [], []));
                field = field[2..];
                indent += 2;
            }
            int colon = field.IndexOf(':');
            if (colon < 0) continue;
            string key = field[..colon], value = Scalar(field[(colon + 1)..]);
            if (value.Length == 0)
            {
                parents.Push((indent, key));
                continue;
            }
            if (result.Count == 0) continue;
            var passes = result[^1].Passes;
            bool pass = passes.Count != 0 && parents.Any(p => p.Key == "m_Passes");
            if (key is "m_Tags" or "tags" && value.StartsWith('{'))
            {
                var tags = pass ? passes[^1].Tags : result[^1].Tags;
                foreach (Match pair in Regex.Matches(value, @"([\w.]+):\s*([^,{}]+)"))
                    tags[pair.Groups[1].Value] = Scalar(pair.Groups[2].Value);
            }
            else if (parent == "m_Tags" || parent == "tags")
                (pass ? passes[^1].Tags : result[^1].Tags)[key] = value;
            else if (pass && key == "m_Name" && parent is "m_State" or "m_Passes")
                passes[^1] = passes[^1] with { Name = value };
            else if (pass && parents.Any(p => p.Key == "m_State") && key != "serializedVersion")
            {
                var path = parents.TakeWhile(p => p.Key != "m_State").Reverse().Select(p => p.Key);
                passes[^1].State[string.Join('.', key == "val" ? path : path.Append(key))] = value;
            }
        }
        return result;
    }

    static byte[] Blob(string hex)
    {
        try { return Convert.FromHexString(Scalar(hex)); }
        catch (FormatException) { throw new InvalidDataException("Invalid shader blob hex data."); }
    }

    public static IEnumerable<(ShaderBlock Block, ReadOnlyMemory<byte> Code)> DecodedBlocks(string text, bool compute)
    {
        if (!compute || text.Contains("compressedBlob:", StringComparison.Ordinal))
        {
            var (blocks, blob) = Programs(text);
            foreach (var block in blocks)
            {
                var data = blob.AsMemory(block.Offset, block.CompressedLength);
                bool raw = compute && block.CompressedLength == block.DecompressedLength && data.Span.StartsWith("DXBC"u8);
                yield return (block, raw ? data : SpriteBundle.DecodeLz4(data, block.DecompressedLength));
            }
        }
        if (!compute) yield break;

        int renderer = 0, kernelsIndent = -1, kernelIndent = -1, variant = 0;
        string? kernel = null;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            string entry = line.TrimStart();
            int indent = line.Length - entry.Length;
            if (entry.StartsWith("- ", StringComparison.Ordinal))
            {
                entry = entry[2..];
                indent += 2;
            }
            int colon = entry.IndexOf(':');
            if (colon < 0) continue;
            string key = entry[..colon];
            if (indent <= kernelsIndent)
            {
                kernelsIndent = -1;
                kernel = null;
            }
            if (key == "targetRenderer")
            {
                if (!int.TryParse(entry.AsSpan(colon + 1), out renderer))
                    throw new InvalidDataException("Invalid compute shader renderer.");
            }
            if (key == "kernels")
            {
                kernelsIndent = indent;
                kernelIndent = -1;
                continue;
            }
            if (kernelsIndent < 0) continue;
            if (kernelIndent < 0) kernelIndent = indent;
            if (key == "name" && indent == kernelIndent)
            {
                kernel = Scalar(entry[(colon + 1)..]);
                variant = 0;
            }
            else if (key == "code" && kernel != null)
            {
                byte[] code = Blob(entry[(colon + 1)..]);
                yield return (new ShaderBlock(renderer, 0, code.Length, code.Length) { Kernel = kernel, Variant = variant++ }, code);
            }
        }
    }

    public static (ShaderBlock[] Blocks, byte[] Blob) Programs(string text)
    {
        Dictionary<string, List<string>> tables = new();
        string? current = null;
        byte[] blob = [];
        foreach (string line in text.Split('\n'))
        {
            string value = line.Trim();
            if (current != null && (value == "-" || value.StartsWith("- ", StringComparison.Ordinal)))
            {
                tables[current].Add(value == "-" ? "" : Scalar(value[2..]));
                continue;
            }
            current = null;
            if (!line.StartsWith("  ", StringComparison.Ordinal) || line.StartsWith("   ", StringComparison.Ordinal)) continue;
            int colon = value.IndexOf(':');
            if (colon < 0) continue;
            string key = value[..colon];
            if (key == "compressedBlob")
            {
                blob = Blob(value[(colon + 1)..]);
                continue;
            }
            if (key is not ("platforms" or "offsets" or "compressedLengths" or "decompressedLengths")) continue;
            current = key;
            tables[key] = [];
            if (value.Length > colon + 1) tables[key].Add(Scalar(value[(colon + 1)..]));
        }
        int[] Values(string key) => [.. tables.GetValueOrDefault(key, []).SelectMany(Numbers)];
        var rows = tables.GetValueOrDefault("offsets", []).Select(Numbers).ToArray();
        int[] offsets = [.. rows.SelectMany(row => row)], compressed = Values("compressedLengths"), decoded = Values("decompressedLengths");
        int[] platforms = Values("platforms");
        if (offsets.Length != compressed.Length || offsets.Length != decoded.Length || blob.Length > 0 && offsets.Length == 0)
            throw new InvalidDataException("Shader block tables do not match.");
        // A packed Unity word can contain only decimal digits. Retry only if the decimal sizes cannot describe the blob.
        if (tables.GetValueOrDefault("platforms") is [var platform] && IsPacked(platform) &&
            tables.Values.SelectMany(table => table).All(row => row.Length == 0 || IsPacked(row)) &&
            offsets.Index().Any(p => p.Item > blob.Length - compressed[p.Index] || decoded[p.Index] > 255L * compressed[p.Index]))
        {
            offsets = [.. tables["offsets"].SelectMany(PackedNumbers)];
            compressed = [.. tables["compressedLengths"].SelectMany(PackedNumbers)];
            decoded = [.. tables["decompressedLengths"].SelectMany(PackedNumbers)];
        }
        if (rows.Length == platforms.Length)
            platforms = [.. rows.SelectMany((row, i) => Enumerable.Repeat(platforms[i], row.Length))];
        if (platforms.Length != offsets.Length) throw new InvalidDataException("Shader platform count does not match the block table.");
        ShaderBlock[] blocks = new ShaderBlock[offsets.Length];
        for (int i = 0; i < blocks.Length; i++)
        {
            if (offsets[i] > blob.Length - compressed[i]) throw new InvalidDataException("Shader block exceeds the blob.");
            blocks[i] = new(platforms[i], offsets[i], compressed[i], decoded[i]);
        }
        return (blocks, blob);
    }

    static bool IsPacked(string value) => value.Length >= 8 && value.Length % 8 == 0 && value.All(char.IsAsciiHexDigit);

    static int[] PackedNumbers(string value)
    {
        byte[] bytes = Convert.FromHexString(value);
        int[] numbers = new int[bytes.Length / 4];
        for (int i = 0; i < numbers.Length; i++)
            numbers[i] = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4 * i)));
        return numbers;
    }

    static int[] Numbers(string value)
    {
        if (IsPacked(value) && (value.Length > 8 || value[0] == '0' || !value.All(char.IsAsciiDigit)))
            return PackedNumbers(value);
        return [.. value.Split(['[', ']', ',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(n =>
            int.TryParse(n, out int number) && number >= 0 ? number : throw new InvalidDataException("Invalid shader block number."))];
    }
}

using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

public static class ShaderAudit
{
    sealed record Shader(string Path, string Name, string Guid, bool Dummy, HashSet<string> Properties);

    static readonly Regex Tokens = new("//[^\\n]*|/\\*[\\s\\S]*?(?:\\*/|$)|\"(?:\\\\.|[^\"\\\\])*(?:\"|$)|[a-zA-Z_][a-zA-Z_0-9]*|[^\\s]", RegexOptions.Compiled);

    public static void Check(string[] files, Action<string, string, string> finding)
    {
        var paths = files.ToHashSet(StringComparer.Ordinal);
        var shaders = files.Where(path => Ends(path, ".shader")).AsParallel().Select(path => ReadShader(path, paths)).ToArray();
        var assigned = shaders.Where(s => s.Guid.Length != 0).GroupBy(s => s.Guid, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);
        var counts = new ConcurrentDictionary<string, int>();
        Parallel.ForEach(files, path =>
        {
            bool material = Ends(path, ".mat");
            if (!material && !Ends(path, ".asset")) return;
            using var reader = File.OpenText(path);
            if (reader.Peek() is not ('%' or '-' or 'M')) return;
            var referenced = new HashSet<string>();
            foreach (var doc in Regex.Split(reader.ReadToEnd(), @"(?m)(?=^--- !u!)"))
            {
                if (!material)
                {
                    if (Regex.IsMatch(doc, @"(?m)^\s*m_Script:[ \t]*\{fileID:[ \t]*13312\b") || doc.Contains("m_ColliderType:") && doc.Contains("m_Transform:") && doc.Contains("m_Sprite:"))
                    {
                        var sprite = Regex.Match(doc, @"(?m)^[ \t]*m_Sprite:[ \t]*([^\r\n]*)");
                        if (!Regex.IsMatch(sprite.Groups[1].Value, @"(?:\{|,)\s*fileID:\s*[+-]?0*[1-9][0-9]*\s*[,}]")) finding(path, "TILE_EMPTY_SPRITE", "Tile has no sprite reference.");
                    }
                    continue;
                }
                var reference = Regex.Match(doc, @"(?m)^[ \t]*m_Shader:[ \t]*\{([^}\r\n]*)\}");
                var fields = reference.Groups[1].Value;
                if (!Regex.IsMatch(fields, @"\bfileID:\s*-?[1-9]\d*\b")) continue;
                var guid = Regex.Match(fields, @"\bguid:\s*([\da-fA-F]{32})\b").Groups[1].Value;
                if (!assigned.TryGetValue(guid, out var shader)) continue;
                if (shader.Dummy) { referenced.Add(shader.Path); continue; }
                var missing = SavedProperties(doc).Where(p => !shader.Properties.Contains(p)).Distinct().Order(StringComparer.Ordinal).ToArray();
                if (missing.Length != 0) finding(path, "MATERIAL_SHADER_PROP_MISSING", $"Shader {shader.Name} does not declare {string.Join(", ", missing)}.");
            }
            foreach (var shader in referenced) counts.AddOrUpdate(shader, 1, (_, count) => count + 1);
        });
        foreach (var shader in shaders.Where(s => s.Dummy))
            finding(shader.Path, "DUMMY_SHADER_PRESENT", $"Dummy shader {shader.Name}. Referencing materials: {counts.GetValueOrDefault(shader.Path)}.");
    }

    static bool Ends(string path, string suffix) => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    static Shader ReadShader(string path, HashSet<string> paths)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        var guid = paths.Contains(path + ".meta") ? Regex.Match(File.ReadAllText(path + ".meta"), @"(?m)^guid:[ \t]*([\da-fA-F]{32})\b").Groups[1].Value : "";
        var props = new HashSet<string>();
        bool dummy = false;
        string previous = "", candidate = "";
        int depth = 0, propertyDepth = -1;
        foreach (Match token in Tokens.Matches(File.ReadAllText(path)))
        {
            var word = token.Value;
            if (word.StartsWith("//", StringComparison.Ordinal) || word.StartsWith("/*", StringComparison.Ordinal))
            {
                dummy |= Regex.IsMatch(word, @"\bDummyShader(?:TextExporter)?\b", RegexOptions.IgnoreCase);
                continue;
            }
            if (depth == 0 && previous == "Shader" && word.StartsWith('"')) name = word.Trim('"');
            if (word == "{")
            {
                depth++;
                if (depth == 2 && previous == "Properties") propertyDepth = depth;
            }
            else if (word == "}")
            {
                if (depth == propertyDepth) propertyDepth = -1;
                depth--;
            }
            else if (depth == propertyDepth && previous == "(" && word.StartsWith('"') && candidate.Length != 0) props.Add(candidate);
            candidate = word == "(" && previous.Length != 0 && (previous[0] == '_' || char.IsAsciiLetter(previous[0])) ? previous : "";
            previous = word;
        }
        return new(path, name, guid, dummy, props);
    }

    static IEnumerable<string> SavedProperties(string doc)
    {
        int savedIndent = -1, sectionIndent = -1, firstIndent = -1;
        foreach (var line in doc.Split('\n'))
        {
            var field = line.TrimStart(' ');
            int indent = line.Length - field.Length;
            field = field.TrimEnd();
            if (field.Length == 0 || field.StartsWith('#')) continue;
            if (firstIndent >= 0)
            {
                if (indent > firstIndent && field.StartsWith("name: ", StringComparison.Ordinal)) yield return field[6..].Trim();
                firstIndent = -1;
            }
            if (field == "m_SavedProperties:") { savedIndent = indent; sectionIndent = -1; continue; }
            if (indent <= savedIndent) savedIndent = -1;
            if (savedIndent < 0) continue;
            if (field is "m_Floats:" or "m_Ints:" or "m_Colors:" or "m_TexEnvs:") { sectionIndent = indent; continue; }
            if (sectionIndent >= 0 && indent >= sectionIndent && field.StartsWith("- ", StringComparison.Ordinal))
            {
                int colon = field.IndexOf(':');
                if (field == "- first:") firstIndent = indent;
                else if (colon > 2) yield return field[2..colon].Trim();
            }
            else if (indent <= sectionIndent) sectionIndent = -1;
        }
    }
}

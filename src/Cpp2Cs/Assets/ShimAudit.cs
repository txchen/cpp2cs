using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

static class ShimAudit
{
    static readonly HashSet<string> UnityHeaderFields = new(StringComparer.Ordinal)
    {
        "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset",
        "m_GameObject", "m_Enabled", "m_EditorHideFlags", "m_Script", "m_Name", "m_EditorClassIdentifier"
    };

    static readonly Regex MetaGuid = new(@"(?m)^guid:[ \t]*([0-9a-fA-F]{32})[ \t]*\r?$");
    static readonly Regex DocHeader = new(@"(?m)^--- !u!(\d+) &(-?\d+)(?: stripped)?[ \t]*\r?$");
    static readonly Regex ScriptGuid = new(@"(?m)^[ \t]*m_Script:[ \t]*\{[^}]*\bguid:[ \t]*([0-9a-fA-F]{32})\b");
    static readonly Regex TopField = new(@"^  ([A-Za-z_][A-Za-z0-9_]*):(?:[ \t]*(.*))?$");
    static readonly Regex FileIdRx = new(@"\bfileID:[ \t]*(-?\d+)\b");
    static readonly Regex GuidRx = new(@"\bguid:[ \t]*([0-9a-fA-F]{32})\b");

    const string UnityStubs = """
        namespace UnityEngine
        {
            [System.AttributeUsage(System.AttributeTargets.Field)] public sealed class SerializeField : System.Attribute { }
            [System.AttributeUsage(System.AttributeTargets.Field)] public sealed class SerializeReference : System.Attribute { }
            public class Object { }
            public class Component : Object { }
            public class Behaviour : Component { }
            public class MonoBehaviour : Behaviour { }
            public class ScriptableObject : Object { }
        }
        """;

    const string CoreFallbackStubs = """
        namespace System
        {
            public class Object { }
            public class ValueType : Object { }
            public class Attribute : Object { }
            public struct Void { }
            public struct Boolean { }
            public struct Int32 { }
            public struct Single { }
            public struct Double { }
            public class String : Object { }
            [AttributeUsage(AttributeTargets.All)] public sealed class AttributeUsageAttribute : Attribute { public AttributeUsageAttribute(AttributeTargets t) { } }
            public enum AttributeTargets { All = 0x7FFF, Field = 0x0100 }
            [AttributeUsage(AttributeTargets.Field)] public sealed class NonSerializedAttribute : Attribute { }
        }
        """;

    sealed record ShimField(IFieldSymbol Symbol, string Name, string TypeName, string? DefaultLiteral);
    sealed record ShimType(string ClassName, Dictionary<string, ShimField> Fields);

    public static void Check(string projectRoot, string[] projectFiles, string shimDir, Action<string, string, string> add) =>
        Check(projectRoot, projectFiles, shimDir, add, includeCoreReference: true);

    internal static void Check(string projectRoot, string[] projectFiles, string shimDir, Action<string, string, string> add, bool includeCoreReference)
    {
        var (byGuid, readFields) = AnalyzeShims(projectFiles, shimDir, includeCoreReference);

        foreach (string path in projectFiles)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".unity" or ".prefab" or ".asset")) continue;
            string text = File.ReadAllText(path);
            if (!text.Contains("--- !u!114 &", StringComparison.Ordinal) &&
                !text.Contains("_NormalizedTimes:", StringComparison.Ordinal))
                continue;

            var headers = DocHeader.Matches(text);
            if (headers.Count == 0)
            {
                CheckDocument(path, "0", text, byGuid, readFields, add);
                continue;
            }
            for (int i = 0; i < headers.Count; i++)
            {
                var h = headers[i];
                if (h.Groups[1].Value != "114") continue;
                int start = h.Index + h.Length;
                int end = i + 1 < headers.Count ? headers[i + 1].Index : text.Length;
                CheckDocument(path, h.Groups[2].Value, text[start..end], byGuid, readFields, add);
            }
        }
    }

    static (Dictionary<string, ShimType> ByGuid, HashSet<IFieldSymbol> ReadFields) AnalyzeShims(string[] projectFiles, string shimDir, bool includeCoreReference)
    {
        var csFiles = AssetPaths.Entries(shimDir)
            .Where(f => File.Exists(f) && f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var projectScriptGuids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string meta in projectFiles.Where(f => f.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase)))
        {
            var m = MetaGuid.Match(File.ReadAllText(meta));
            if (m.Success)
                projectScriptGuids.TryAdd(Path.GetFileNameWithoutExtension(meta[..^5]), m.Groups[1].Value.ToLowerInvariant());
        }

        var trees = csFiles.Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), path: p)).ToArray();
        var stubTree = CSharpSyntaxTree.ParseText(UnityStubs, path: "<unity-stubs>");
        var coreRef = includeCoreReference ? UnityAssetAudit.CoreRef : null;
        List<SyntaxTree> allTrees = [.. trees, stubTree];
        var references = coreRef == null ? Array.Empty<MetadataReference>() : [coreRef];
        if (coreRef == null)
            allTrees.Add(CSharpSyntaxTree.ParseText(CoreFallbackStubs, path: "<core-stubs>"));
        var compilation = CSharpCompilation.Create("ShimAudit", allTrees, references);

        var byGuid = new Dictionary<string, ShimType>(StringComparer.OrdinalIgnoreCase);
        var readFields = new HashSet<IFieldSymbol>(SymbolEqualityComparer.Default);

        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();

            foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (!IsExecutableRead(id)) continue;
                if (model.GetSymbolInfo(id).Symbol is IFieldSymbol fieldSym)
                    readFields.Add(fieldSym.OriginalDefinition);
            }

            string csPath = tree.FilePath;
            string? guid = null;
            string siblingMeta = csPath + ".meta";
            if (File.Exists(siblingMeta) && MetaGuid.Match(File.ReadAllText(siblingMeta)) is { Success: true } sm)
                guid = sm.Groups[1].Value.ToLowerInvariant();
            else if (projectScriptGuids.TryGetValue(Path.GetFileNameWithoutExtension(csPath), out string? pg))
                guid = pg;

            if (guid == null) continue;

            string stem = Path.GetFileNameWithoutExtension(csPath);
            var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>().ToArray();
            var primary = classes.FirstOrDefault(c => c.Identifier.ValueText == stem) ?? classes.FirstOrDefault();
            if (primary == null) continue;

            var fields = new Dictionary<string, ShimField>(StringComparer.Ordinal);
            foreach (var member in primary.Members.OfType<FieldDeclarationSyntax>())
            {
                string typeName = member.Declaration.Type.ToString();
                foreach (var variable in member.Declaration.Variables)
                {
                    if (model.GetDeclaredSymbol(variable) is not IFieldSymbol fieldSym) continue;
                    if (!IsSerializedField(fieldSym)) continue;
                    string? defLit = variable.Initializer?.Value.ToString().Trim();
                    fields[fieldSym.Name] = new(fieldSym.OriginalDefinition, fieldSym.Name, typeName, defLit);
                }
            }
            byGuid[guid] = new(primary.Identifier.ValueText, fields);
        }

        return (byGuid, readFields);
    }

    static bool IsSerializedField(IFieldSymbol field)
    {
        if (field.IsStatic || field.IsConst || field.IsReadOnly)
            return false;
        bool hasSerialize = false;
        foreach (var attr in field.GetAttributes())
        {
            string? name = attr.AttributeClass?.ToDisplayString();
            if (name == "System.NonSerializedAttribute") return false;
            if (name is "UnityEngine.SerializeField" or "UnityEngine.SerializeReference")
                hasSerialize = true;
        }
        return field.DeclaredAccessibility == Accessibility.Public || hasSerialize;
    }

    static bool IsExecutableRead(IdentifierNameSyntax id)
    {
        // Must be inside an executable body (method, ctor, accessor, property/indexer expression body, local function)
        bool inBody = false;
        for (SyntaxNode? cur = id.Parent; cur != null; cur = cur.Parent)
        {
            if (cur is FieldDeclarationSyntax) return false;
            if (cur is TypeSyntax && cur != id && cur.Parent is VariableDeclarationSyntax or ParameterSyntax or MethodDeclarationSyntax or PropertyDeclarationSyntax)
                return false;
            if (cur is BlockSyntax or ArrowExpressionClauseSyntax)
            {
                inBody = true;
                break;
            }
        }
        if (!inBody) return false;

        // Skip nameof(x)
        if (id.Parent is ArgumentSyntax arg &&
            arg.Parent?.Parent is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } })
            return false;

        // Skip pure write target on LHS of simple assignment (x = ... or this.x = ...)
        ExpressionSyntax target = id.Parent is MemberAccessExpressionSyntax member && member.Name == id ? member : id;
        if (target.Parent is AssignmentExpressionSyntax assignment &&
            assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
            assignment.Left == target)
            return false;

        // Skip out arguments (e.g. TryParse("1", out speed)) which are write-only at the call site.
        if (target.Parent is ArgumentSyntax outArg &&
            outArg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) &&
            outArg.Expression == target)
            return false;

        return true;
    }

    static void CheckDocument(
        string path,
        string fileId,
        string doc,
        Dictionary<string, ShimType> byGuid,
        HashSet<IFieldSymbol> readFields,
        Action<string, string, string> add)
    {
        string[] lines = doc.Split('\n');
        for (int i = 0; i < lines.Length; i++)
            lines[i] = lines[i].TrimEnd('\r');

        if (doc.Contains("_NormalizedTimes:", StringComparison.Ordinal))
        {
            foreach (var (fieldPath, endTime) in FindEarlyClipTransitions(lines))
                add(path, "CLIP_TRANSITION_EARLY_END",
                    $"Object &{fileId} {fieldPath} ends at normalized time {endTime.ToString("G", CultureInfo.InvariantCulture)} (< 1.0).");
        }

        var scriptMatch = ScriptGuid.Match(doc);
        if (!scriptMatch.Success) return;
        string guid = scriptMatch.Groups[1].Value.ToLowerInvariant();
        if (!byGuid.TryGetValue(guid, out var shim)) return;

        foreach (string line in lines)
        {
            var m = TopField.Match(line);
            if (!m.Success) continue;
            string fieldName = m.Groups[1].Value;
            if (UnityHeaderFields.Contains(fieldName)) continue;
            if (!shim.Fields.TryGetValue(fieldName, out var field)) continue;
            if (readFields.Contains(field.Symbol)) continue;

            string rawVal = StripYamlComment(m.Groups[2].Value).Trim();
            if (IsDefaultValue(rawVal, field)) continue;

            add(path, "SHIM_FIELD_UNREAD",
                $"{shim.ClassName}.{fieldName} is authored ({(rawVal.Length == 0 ? "<nested>" : rawVal)}) in &{fileId} but never read in shim code.");
        }
    }

    static string StripYamlComment(string text)
    {
        bool inSingle = false, inDouble = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle && (i == 0 || text[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '#' && !inSingle && !inDouble && (i == 0 || char.IsWhiteSpace(text[i - 1])))
                return text[..i];
        }
        return text;
    }

    static bool IsDefaultValue(string yamlVal, ShimField field)
    {
        string def = field.DefaultLiteral?.Trim() ?? "";
        if (def.Length == 0)
        {
            // Implicit C# type default
            return yamlVal is "0" or "0.0" or "false" or "[]" or "{}" or "\"\"" or "''" or "{fileID: 0}" or "{x: 0, y: 0}" or "{x: 0, y: 0, z: 0}" or "{x: 0, y: 0, z: 0, w: 0}" or "{r: 0, g: 0, b: 0, a: 0}";
        }
        if (def == "false" && yamlVal is "0" or "false") return true;
        if (def == "true" && yamlVal is "1" or "true") return true;
        if (def == "null" && yamlVal is "{fileID: 0}" or "\"\"" or "''" or "") return true;
        if (def.StartsWith('"') && def.EndsWith('"') && def.Length >= 2)
        {
            string unquoted = def[1..^1];
            string yamlUnquoted = yamlVal.Trim('"', '\'');
            if (unquoted == yamlUnquoted) return true;
        }
        string cleanDef = def.TrimEnd('f', 'F', 'd', 'D', 'm', 'M', 'u', 'U', 'l', 'L');
        if (double.TryParse(cleanDef, NumberStyles.Float, CultureInfo.InvariantCulture, out double dDef) &&
            double.TryParse(yamlVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double dYaml) &&
            Math.Abs(dDef - dYaml) < 1e-6)
            return true;
        return string.Equals(yamlVal, def, StringComparison.Ordinal);
    }

    static List<(string FieldPath, double EndTime)> FindEarlyClipTransitions(string[] lines)
    {
        var keys = new List<(int Indent, string Key, int LineIndex)>();
        var listSizes = new Dictionary<string, int>(StringComparer.Ordinal);
        var clips = new Dictionary<string, (string FileId, string? Guid)>(StringComparer.Ordinal);
        var ends = new Dictionary<string, double>(StringComparer.Ordinal);

        string ParentKey(int count) => string.Join(".", keys.Take(count).Select(k => $"{k.Key}@{k.LineIndex}"));
        string DisplayPath(int count) => string.Join(".", keys.Take(count).Select(k => k.Key));
        var displayNames = new Dictionary<string, string>(StringComparer.Ordinal);

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            int indent = 0;
            while (indent < line.Length && line[indent] == ' ') indent++;
            string value = line[indent..];
            if (value.StartsWith("- ", StringComparison.Ordinal))
            {
                while (keys.Count > 0 && keys[^1].Indent > indent) keys.RemoveAt(keys.Count - 1);
                string seqKey = ParentKey(keys.Count) + $"#{indent}";
                int idx = listSizes.GetValueOrDefault(seqKey);
                listSizes[seqKey] = idx + 1;
                keys.Add((indent + 1, $"[{idx}]", i));
                indent += 2;
                value = value[2..];
            }

            int colon = value.IndexOf(':');
            if (colon <= 0) continue;
            string key = value[..colon];
            string scalar = StripYamlComment(value[(colon + 1)..]).Trim();

            while (keys.Count > 0 && keys[^1].Indent >= indent) keys.RemoveAt(keys.Count - 1);
            string parent = ParentKey(keys.Count);
            displayNames[parent] = DisplayPath(keys.Count);

            if (key == "_Clip")
            {
                var fid = FileIdRx.Match(scalar);
                if (fid.Success && long.TryParse(fid.Groups[1].Value, out long id) && id != 0)
                {
                    var gm = GuidRx.Match(scalar);
                    clips[parent] = (fid.Groups[1].Value, gm.Success ? gm.Groups[1].Value : null);
                }
            }
            else if (key == "_NormalizedTimes" && keys.Count > 0 && keys[^1].Key == "_Events")
            {
                string lastToken = "";
                if (scalar.StartsWith('[') && scalar.EndsWith(']'))
                {
                    var parts = scalar[1..^1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0) lastToken = parts[^1];
                }
                else if (scalar.Length == 0)
                {
                    int seqIndent = -1;
                    for (int j = i + 1; j < lines.Length; j++)
                    {
                        string nextLine = StripYamlComment(lines[j]);
                        if (string.IsNullOrWhiteSpace(nextLine)) continue;
                        int nextIndent = 0;
                        while (nextIndent < nextLine.Length && nextLine[nextIndent] == ' ') nextIndent++;
                        string nextVal = nextLine[nextIndent..];
                        if (seqIndent < 0)
                        {
                            if (nextIndent < indent || !nextVal.StartsWith("- ", StringComparison.Ordinal)) break;
                            seqIndent = nextIndent;
                        }
                        else if (nextIndent != seqIndent || !nextVal.StartsWith("- ", StringComparison.Ordinal))
                        {
                            break;
                        }
                        lastToken = nextVal[2..].Trim();
                    }
                }
                if (double.TryParse(lastToken, NumberStyles.Float, CultureInfo.InvariantCulture, out double endVal) &&
                    double.IsFinite(endVal))
                {
                    string grandParent = ParentKey(keys.Count - 1);
                    displayNames[grandParent] = DisplayPath(keys.Count - 1);
                    ends[grandParent] = endVal;
                }
            }

            keys.Add((indent, key, i));
        }

        List<(string FieldPath, double EndTime)> hits = [];
        foreach (var (parent, endVal) in ends)
        {
            if (endVal < 1.0 && clips.ContainsKey(parent))
            {
                string display = displayNames.GetValueOrDefault(parent, "");
                hits.Add((display.Length == 0 ? "_Events._NormalizedTimes" : display + "._Events._NormalizedTimes", endVal));
            }
        }
        return hits;
    }
}

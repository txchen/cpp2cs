using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

static class ShaderPrograms
{
    static readonly Regex StringsAndComments = new(""" "(?:\\.|[^"\r\n])*"|'(?:\\.|[^'\r\n])*'|//[^\r\n]*|/\*[\s\S]*?(?:\*/|$) """, RegexOptions.IgnorePatternWhitespace);
    internal static readonly Regex Blocks = new(@"\b(CG|HLSL)(PROGRAM|INCLUDE)\b([\s\S]*?)\bEND\1\b");
    static readonly Regex Include = new("""(?m)^[ \t]*#[ \t]*include(_with_pragmas)?[ \t]*["<]([^">\r\n]+)[">]""");
    static readonly Regex IncludeDirective = new(@"(?m)^[ \t]*#[ \t]*include(?:_with_pragmas)?\b");
    static readonly Regex FunctionBody = new(@"\b\w+\s+\w+\s*\([^;{}]*\)\s*(?::\s*\w+)?\s*\{");
    internal const string SpriteTag = """(?:"LightMode"\s*=\s*"Universal2D"|\bName\s+"Sprite\s+(?:Lit|Unlit)")""";

    internal sealed record Block(string Text, string Language, bool Shared, int[] Scope, bool SpritePass, int Start);
    internal sealed record Program(string Code, string Pragmas, bool Complete, bool SpritePass, int Start)
    {
        public bool HasIdentifier(string name) =>
            Regex.IsMatch(Code, $@"\b{name}\b");
    }

    static string Blank(string text) => new(text.Select(character => character is '\n' or '\r' ? character : ' ').ToArray());

    internal static string MaskStrings(string text) => StringsAndComments.Replace(text, match => Blank(match.Value));
    internal static bool HasGuiZTest(string shader) =>
        Regex.IsMatch(Blocks.Replace(MaskStrings(shader), match => Blank(match.Value)), @"\bZTest\s*\[\s*unity_GUIZTestMode\s*\]");
    internal static string MaskComments(string text) => StringsAndComments.Replace(text,
        match => match.Value.StartsWith('/') ? Blank(match.Value) : match.Value);

    internal static IEnumerable<(Block Program, IEnumerable<Block> Parts)> Split(string shader)
    {
        string masked = MaskStrings(shader);
        Stack<int> scope = new();
        List<Block> blocks = [];
        int index = 0;
        foreach (Match match in Blocks.Matches(masked))
        {
            for (; index < match.Index; index++)
            {
                if (masked[index] == '{') scope.Push(index);
                else if (masked[index] == '}' && scope.Count != 0) scope.Pop();
            }
            var body = match.Groups[3];
            int start = scope.Count == 0 ? 0 : scope.Peek();
            blocks.Add(new(shader.Substring(body.Index, body.Length), match.Groups[1].Value,
                match.Groups[2].Value == "INCLUDE", scope.Reverse().ToArray(),
                Regex.IsMatch(shader[start..match.Index], SpriteTag), match.Index));
            index = match.Index + match.Length;
        }
        foreach (var program in blocks.Where(block => !block.Shared))
            yield return (program, blocks.Where(shared => shared.Shared && shared.Language == program.Language &&
                program.Scope.AsSpan().StartsWith(shared.Scope)).Append(program));
    }

    internal static Program[] Read(string path, string shader, Func<string, string, string?> resolve) =>
        Split(shader).Select(pair => Expand(pair.Program, pair.Parts, path, resolve)).ToArray();

    static Program Expand(Block program, IEnumerable<Block> blocks, string path, Func<string, string, string?> resolve)
    {
        bool complete = true;
        int remaining = 512;
        List<string> code = [], pragmas = [];
        HashSet<(string Path, bool Pragmas)> visited = [];
        void ReadPart(string body, string source, bool allowPragmas, int depth)
        {
            if (--remaining < 0 || depth > 32) { complete = false; return; }
            string clean = MaskComments(body).Replace("\\\r\n", " ", StringComparison.Ordinal).Replace("\\\n", " ", StringComparison.Ordinal);
            var includes = Include.Matches(clean);
            if (includes.Count != IncludeDirective.Matches(MaskStrings(clean)).Count) complete = false;
            var content = MaskStrings(Include.Replace(clean, match => Blank(match.Value)));
            code.Add(content);
            if (allowPragmas) pragmas.Add(content);
            foreach (Match include in includes)
            {
                string? target = resolve(source, include.Groups[2].Value);
                bool pragmaInclude = allowPragmas && include.Groups[1].Success;
                if (target == null) complete = false;
                else if (visited.Add((target, pragmaInclude)))
                    ReadPart(File.ReadAllText(target), target, pragmaInclude, depth + 1);
            }
        }
        foreach (var block in blocks) ReadPart(block.Text, path, true, 0);
        return new(string.Join('\n', code), string.Join('\n', pragmas), complete, program.SpritePass, program.Start);
    }

    static readonly Regex Property = new(@"\b([A-Za-z_]\w*)\s*\(\s*,\s*(2DArray|2DShadow|2D|Cube|3D|Float|Range|Int|Integer|Vector|Color)\b");
    static readonly Regex Declaration = new("""
        (?m)^[ \t]*\#[^\r\n]* | [(){}] |
        \b(?<macro>UNITY_DECLARE_TEX(?:2D|2DARRAY|3D|CUBE)|TEXTURE(?:2D|2D_ARRAY|3D|CUBE)(?:_SHADOW)?)\s*\(\s*(?<name>\w+)\s*\) |
        \b(?<local>(?:static|const)\s+)*(?:uniform\s+)?
        (?<type>(?<texture>(?:sampler|Texture)(?:2DArray|2D|3D|Cube|CUBE)(?:_float|_half)?)|(?:float|half|fixed|int|uint|bool)(?<vector>[234])?)
        \s+(?<name>[A-Za-z_]\w*)(?:\s*,\s*(?<name>[A-Za-z_]\w*))*\s*;
        """, RegexOptions.IgnorePatternWhitespace);

    internal static IEnumerable<string> PropertyMismatches(string block, Program[] programs)
    {
        var properties = Property.Matches(MaskStrings(block)).ToLookup(m => m.Groups[1].Value, m => m.Groups[2].Value);
        if (properties.Count == 0) yield break;
        HashSet<string> reported = [];
        foreach (var program in programs)
        {
            Dictionary<string, string?> conflicts = [];
            int depth = 0;
            foreach (Match match in Declaration.Matches(program.Code))
            {
                if (match.ValueSpan is "{" or "(") { depth++; continue; }
                if (match.ValueSpan is "}" or ")") { if (depth > 0) depth--; continue; }
                if (depth != 0 || match.Groups["local"].Success || !match.Groups["name"].Success) continue;
                bool texture = match.Groups["texture"].Success || match.Groups["macro"].Success;
                bool vector = match.Groups["vector"].Success;
                foreach (Capture capture in match.Groups["name"].Captures)
                {
                    string name = capture.Value;
                    if (properties[name].ToArray() is not [var property]) continue;
                    bool matches = property switch
                    {
                        "Vector" or "Color" => vector,
                        "Float" or "Range" or "Int" or "Integer" => !texture && !vector,
                        _ => texture
                    };
                    if (matches) conflicts[name] = null;
                    else
                    {
                        string type = match.Groups["macro"].Success ? match.Groups["macro"].Value : match.Groups["type"].Value;
                        conflicts.TryAdd(name, $"{name}: Properties declares {property}. The program declares {type}.");
                    }
                }
            }
            foreach (var (name, detail) in conflicts)
                if (detail != null && reported.Add(name)) yield return detail;
        }
    }

    static readonly Regex DefineDirective = new(@"(?m)^[ \t]*#[ \t]*define[ \t]+([A-Za-z_]\w*)(?:\(([^)]*)\))?[ \t]*([^\r\n]*)");
    static readonly Regex UndefDirective = new(@"(?m)^[ \t]*#[ \t]*undef[ \t]+([A-Za-z_]\w*)\b");
    static readonly Regex IdentifierToken = new(@"\b[A-Za-z_]\w*\b");

    sealed record MacroDef(bool IsUndef, bool IsFunctionLike, string[] Parameters, string Body);

    internal static bool UsesRendererColor(Program program)
    {
        var macros = ParseMacros(program.Code);
        string code = Regex.Replace(program.Code, @"(?m)^[ \t]*#[^\r\n]*", "");
        foreach (Match function in FunctionBody.Matches(code))
        {
            int open = function.Index + function.Length - 1;
            int end = BodyEnd(code, open + 1);
            if (end < 0) continue;
            var body = SyntaxFactory.ParseStatement(code[open..(end + 1)]);
            foreach (var identifier in body.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (IsDiscardedMacroArgument(identifier, macros)) continue;
                ExpressionSyntax expression = identifier.Parent is MemberAccessExpressionSyntax member && member.Name == identifier ? member : identifier;
                if (expression.Parent is AssignmentExpressionSyntax assignment &&
                    assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) && assignment.Left == expression) continue;
                bool? resolved = ResolveRendererColor(identifier.Identifier.ValueText, macros, new HashSet<string>(StringComparer.Ordinal));
                if (resolved != false) return true;
            }
        }
        return false;
    }

    static bool IsDiscardedMacroArgument(SyntaxNode node, Dictionary<string, List<MacroDef>> macros)
    {
        for (SyntaxNode? cur = node; cur != null; cur = cur.Parent)
        {
            if (cur is ArgumentSyntax arg &&
                arg.Parent is ArgumentListSyntax argList &&
                argList.Parent is InvocationExpressionSyntax { Expression: IdentifierNameSyntax callee } &&
                macros.TryGetValue(callee.Identifier.ValueText, out var defs) &&
                defs is [{ IsUndef: false, IsFunctionLike: true } def] &&
                !def.Body.Contains("##", StringComparison.Ordinal))
            {
                int index = argList.Arguments.IndexOf(arg);
                if (index >= 0 && index < def.Parameters.Length &&
                    !ParameterConsumed(def, index, macros, new HashSet<string>(StringComparer.Ordinal) { callee.Identifier.ValueText }))
                    return true;
            }
        }
        return false;
    }

    static bool ParameterConsumed(MacroDef def, int paramIndex, Dictionary<string, List<MacroDef>> macros, HashSet<string> visiting)
    {
        if (def.Body.Contains("##", StringComparison.Ordinal)) return true;
        string param = def.Parameters[paramIndex];
        var expr = SyntaxFactory.ParseExpression(def.Body);
        if (expr.ContainsDiagnostics)
            return IdentifierToken.Matches(def.Body).Any(m => m.Value == param);

        foreach (var id in expr.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
        {
            if (id.Identifier.ValueText != param) continue;
            bool discarded = false;
            for (SyntaxNode? cur = id; cur != null; cur = cur.Parent)
            {
                if (cur is ArgumentSyntax arg &&
                    arg.Parent is ArgumentListSyntax argList &&
                    argList.Parent is InvocationExpressionSyntax { Expression: IdentifierNameSyntax innerCallee } &&
                    macros.TryGetValue(innerCallee.Identifier.ValueText, out var innerDefs) &&
                    innerDefs is [{ IsUndef: false, IsFunctionLike: true } innerDef])
                {
                    int innerIdx = argList.Arguments.IndexOf(arg);
                    if (innerIdx >= 0 && innerIdx < innerDef.Parameters.Length && visiting.Add(innerCallee.Identifier.ValueText))
                    {
                        bool innerUsed = ParameterConsumed(innerDef, innerIdx, macros, visiting);
                        visiting.Remove(innerCallee.Identifier.ValueText);
                        if (!innerUsed) { discarded = true; break; }
                    }
                }
            }
            if (!discarded) return true;
        }
        return false;
    }

    static Dictionary<string, List<MacroDef>> ParseMacros(string code)
    {
        Dictionary<string, List<MacroDef>> macros = new(StringComparer.Ordinal);
        void Add(string name, MacroDef def)
        {
            if (!macros.TryGetValue(name, out var list)) macros[name] = list = [];
            list.Add(def);
        }
        foreach (Match match in DefineDirective.Matches(code))
        {
            bool fnLike = match.Groups[2].Success;
            string[] parameters = fnLike
                ? match.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                : [];
            Add(match.Groups[1].Value, new(false, fnLike, parameters, match.Groups[3].Value.Trim()));
        }
        foreach (Match match in UndefDirective.Matches(code))
            Add(match.Groups[1].Value, new(true, false, [], ""));
        return macros;
    }

    static bool? ResolveRendererColor(string name, Dictionary<string, List<MacroDef>> macros, HashSet<string> visiting)
    {
        if (name is "_RendererColor" or "unity_SpriteColor") return true;
        if (!macros.TryGetValue(name, out var defs)) return false;
        if (!visiting.Add(name)) return false;
        try
        {
            if (defs.Count > 1)
            {
                foreach (var def in defs)
                    if (!def.IsUndef && ResolveMacroBody(def, macros, visiting) != false) return null;
                return false;
            }
            var single = defs[0];
            return single.IsUndef ? false : ResolveMacroBody(single, macros, visiting);
        }
        finally { visiting.Remove(name); }
    }

    static bool? ResolveMacroBody(MacroDef def, Dictionary<string, List<MacroDef>> macros, HashSet<string> visiting)
    {
        if (def.Body.Length == 0) return false;
        if (def.Body.Contains("##", StringComparison.Ordinal)) return null;
        var expression = SyntaxFactory.ParseExpression(def.Body);
        if (!expression.ContainsDiagnostics)
        {
            bool uncertain = false;
            foreach (var identifier in expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            {
                if (IsDiscardedMacroArgument(identifier, macros)) continue;
                string id = identifier.Identifier.ValueText;
                if (def.Parameters.Contains(id)) continue;
                ExpressionSyntax target = identifier.Parent is MemberAccessExpressionSyntax member && member.Name == identifier ? member : identifier;
                if (target.Parent is AssignmentExpressionSyntax assignment &&
                    assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) && assignment.Left == target) continue;
                bool? resolved = ResolveRendererColor(id, macros, visiting);
                if (resolved == true) return true;
                if (resolved == null) uncertain = true;
            }
            return uncertain ? null : false;
        }
        bool fallbackUncertain = false;
        foreach (Match token in IdentifierToken.Matches(def.Body))
        {
            string id = token.Value;
            if (def.Parameters.Contains(id)) continue;
            bool? resolved = ResolveRendererColor(id, macros, visiting);
            if (resolved == true) return true;
            if (resolved == null) fallbackUncertain = true;
        }
        return fallbackUncertain ? null : false;
    }

    internal static int BodyEnd(string code, int start)
    {
        int depth = 1;
        for (int i = start; i < code.Length; i++)
        {
            if (code[i] == '{') depth++;
            if (code[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }

    internal static IEnumerable<string> DoubleTint(Program program)
    {
        var fragments = Regex.Matches(program.Pragmas, @"(?m)^[ \t]*#[ \t]*pragma[ \t]+fragment[ \t]+(\w+)")
            .Select(match => match.Groups[1].Value).Append("frag").Distinct();
        foreach (string fragment in fragments)
            foreach (Match match in Regex.Matches(program.Code, $@"\b(?:half4|float4|fixed4)\s+{fragment}\s*\(\s*\w+\s+(\w+)[^)]*\)[^{{;]*\{{"))
            {
                int start = match.Index + match.Length;
                int end = BodyEnd(program.Code, start);
                if (end >= 0 && DoubleColor(program.Code[start..end], match.Groups[1].Value)) yield return fragment;
            }
    }

    static bool DoubleColor(string body, string input)
    {
        if (Regex.IsMatch(body, @"[{}#]|\b(?:if|else|switch|for|while|do|discard|break|continue)\b")) return false;
        Dictionary<string, int> tinted = new(StringComparer.Ordinal);
        bool duplicate = false;
        static int Mask(string swizzle) => swizzle switch { "rgb" => 1, "a" => 2, "rgba" or "" => 3, _ => 0 };
        int Channels(ExpressionSyntax expression, int mask)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parentheses:
                    return Channels(parentheses.Expression, mask);
                case IdentifierNameSyntax identifier:
                    return tinted.GetValueOrDefault(identifier.Identifier.ValueText) & mask;
                case MemberAccessExpressionSyntax access:
                    if (access.Expression is IdentifierNameSyntax owner && owner.Identifier.ValueText == input &&
                        access.Name.Identifier.ValueText == "color") return mask;
                    return Channels(access.Expression, mask & Mask(access.Name.Identifier.ValueText));
                case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.MultiplyExpression):
                    int left = Channels(binary.Left, mask), right = Channels(binary.Right, mask);
                    duplicate |= (left & right) != 0;
                    return left | right;
                case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression) || binary.IsKind(SyntaxKind.SubtractExpression):
                    Channels(binary.Left, mask);
                    Channels(binary.Right, mask);
                    return 0;
                default:
                    return 0;
            }
        }
        foreach (string statement in body.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var step = Regex.Match(statement, @"^(?:(?:(?:half|float|fixed)\d?\s+)?(\w+)(?:\.(\w+))?\s*(\*?=)(?!=)|return\b)\s*([\s\S]+)$");
            if (!step.Success) { tinted.Clear(); continue; }
            string name = step.Groups[1].Value;
            int mask = Mask(step.Groups[2].Value);
            if (mask == 0) { tinted.Remove(name); continue; }
            var expression = SyntaxFactory.ParseExpression(step.Groups[4].Value);
            if (expression.ContainsDiagnostics) { tinted.Remove(name); continue; }
            int prior = tinted.GetValueOrDefault(name);
            int channels = Channels(expression, mask);
            if (step.Groups[3].Value == "*=")
            {
                duplicate |= (channels & prior & mask) != 0;
                channels |= prior & mask;
            }
            if (duplicate) return true;
            if (name.Length != 0) tinted[name] = (prior & ~mask) | channels;
            else break;
        }
        return false;
    }
}

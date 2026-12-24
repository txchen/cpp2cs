using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

static class ShaderTextures
{
    static readonly Regex Sample = new("""
        \b(?:(?:UNITY_)?(?:SAMPLE|LOAD|GATHER)_\w+|tex(?:1D|2D|3D|CUBE)\w*|
            TEXTURE\w+_ARGS|UNITY_PASS_TEX\w*)\s*\(\s*(\w+)\b |
        \b(\w+)\s*\.\s*(?:Sample\w*|Gather\w*|Load)\s*\(
        """, RegexOptions.IgnorePatternWhitespace);
    static readonly Regex Call = new(@"\b(\w+)\s*\(");

    public static IEnumerable<string> Sampled(List<(string Name, string Parameters, string Body)> reachable)
    {
        var functions = reachable.Index().ToLookup(f => f.Item.Name, f => f.Index);
        var formals = reachable.Select(f => f.Parameters.Split(',').Select(Identifier).ToArray()).ToArray();
        var callers = new Dictionary<(int, string), List<(int, string)>>();
        Queue<(int Index, string Name)> pending = new();
        HashSet<(int, string)> seen = [];
        foreach (var (index, (_, _, body)) in reachable.Index())
        {
            foreach (Match m in Sample.Matches(body))
                pending.Enqueue((index, m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));
            foreach (Match call in Call.Matches(body))
            {
                foreach (var helper in functions[call.Groups[1].Value])
                {
                    var parameters = formals[helper];
                    int start = call.Index + call.Length, depth = 0, position = 0;
                    for (int i = start; i < body.Length && position < parameters.Length; i++)
                    {
                        if (body[i] == '(') depth++;
                        if (body[i] == ')' && depth > 0) { depth--; continue; }
                        if (depth != 0 || body[i] is not (',' or ')')) continue;
                        string arg = body[start..i].Trim(' ', '\t', '\r', '\n', '(', ')');
                        if (parameters[position++] is string formal && Regex.IsMatch(arg, @"^\w+$"))
                        {
                            var key = (helper, formal);
                            if (!callers.TryGetValue(key, out var list)) callers[key] = list = [];
                            list.Add((index, arg));
                        }
                        if (body[i] == ')') break;
                        start = i + 1;
                    }
                }
            }
        }

        while (pending.TryDequeue(out var use))
        {
            if (!seen.Add(use)) continue;
            if (!formals[use.Index].Contains(use.Name)) yield return use.Name;
            else if (callers.TryGetValue(use, out var sites))
                foreach (var site in sites) pending.Enqueue(site);
        }
    }

    static string? Identifier(string parameter) => ShaderSource.Identifier.Matches(parameter.Split(':')[0]).LastOrDefault()?.Value;
}

using System.Text;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

readonly record struct ShaderStage(string Code, bool Complete, string[] Sampled)
{
    public bool Available => Complete && Code.Length > 0;
    public ShaderStage Combine(ShaderStage other) => new(Code + other.Code, Complete && other.Complete, [.. Sampled, .. other.Sampled]);
}

sealed record ShaderSourcePass(string Name, string LightMode, string Queue, string RenderType, string Blend, string ZWrite, string Cull,
    HashSet<string> Keywords, bool ClusterVariant, ShaderStage Pixel, ShaderStage Inputs, ShaderStage Tessellation, bool UsesVertexColor,
    Func<string[]?, bool?> Discards)
{
    public bool Complete => Pixel.Complete && Inputs.Complete && Tessellation.Complete &&
        (Pixel.Available || Inputs.Available || Tessellation.Available);
    public bool Forward => LightMode.ToUpperInvariant() switch
    {
        "UNIVERSALFORWARD" or "UNIVERSALFORWARDONLY" or "FORWARDBASE" or "SRPDEFAULTUNLIT" => true,
        "" => !Regex.IsMatch(Name, @"(?i)depth|shadow|meta|motionvectors|gbuffer"),
        _ => false
    };
}

sealed class ShaderSource(string root)
{
    static readonly Regex State = new("""
        \bTags\s*\{(?<tags>[^{}]*)\} | \bName\s*"(?<name>[^"]*)" |
        \b(?<key>Blend)\s+(?:0\s+)?(?<value>One\s+\w+|\w+|\[\w+\]) |
        \b(?<key>ZWrite|Cull)\s+(?<value>\w+|\[\w+\]) | "[^"]*" | [{}]
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);
    static readonly Regex Tag = new(""" "(\w+)"\s*=\s*"([^"]*)" """, RegexOptions.IgnorePatternWhitespace);
    static readonly Regex Directive = new(@"^\s*#\s*(\w+)\s*(.*)");
    static readonly Regex VariantPragma = new(@"(?m)^[ \t]*#[ \t]*pragma[ \t]+(?:multi_compile|shader_feature)\w*[ \t]+([^\r\n]*)");
    static readonly Regex Function = new("""
        \b(\w+)\s+(\w+)\s*\( ((?:[^;{}()]|\([^;{}()]*\))*) \)
        \s*(?::\s*\w+|\w+)?\s*(?:\[[^\]{};]*\]\s*)*\{
        """, RegexOptions.IgnorePatternWhitespace);
    internal static readonly Regex Identifier = new(@"\b[A-Za-z_]\w*\b");
    readonly Dictionary<string, string> includes = new(StringComparer.Ordinal);

    static string JoinLines(string text) => text.Replace("\\\r\n", " ").Replace("\\\n", " ");

    public IEnumerable<ShaderSourcePass> Read(ShaderAudit.Shader shader, bool checkVertexColor, bool checkConstants = false)
    {
        var states = States(shader.BodyText);
        foreach (var (program, parts) in ShaderPrograms.Split(shader.BodyText))
        {
            string Get(string key) => program.Scope.Reverse().Select(index => states.GetValueOrDefault(index)?.GetValueOrDefault(key))
                .OfType<string>().FirstOrDefault() ?? "";
            var sources = parts.Select(part => JoinLines(part.Text)).ToArray();
            var hintKeywords = sources.SelectMany(text => VariantPragma.Matches(text))
                .SelectMany(match => Identifier.Matches(match.Groups[1].Value)).Select(token => token.Value).ToHashSet(StringComparer.Ordinal);
            PassSource Expand(string stage, bool requireKnown = false, string[]? variant = null)
            {
                var source = new PassSource(this, stage, hintKeywords, requireKnown, variant);
                foreach (string text in sources) source.Process(text, shader.Path, 0);
                source.IndexFunctions(checkConstants);
                return source;
            }
            var pixel = Expand("FRAGMENT");
            var vertex = pixel.StageGuard ? Expand("VERTEX") : pixel;
            var geometry = pixel.StageGuard ? Expand("GEOMETRY") : pixel;
            var keywords = pixel.Keywords;
            keywords.UnionWith(vertex.Keywords);
            keywords.UnionWith(geometry.Keywords);
            var fragment = pixel.Reachable("fragment");
            var vertexCode = vertex.Reachable("vertex");
            var inputs = vertexCode.Combine(geometry.Reachable("geometry"));
            var tessellation = vertex.Reachable("hull").Combine(vertex.Reachable("domain"));
            // A possible branch can supply a missing resource, but cannot prove a color read.
            bool usesColor = checkVertexColor && fragment.Complete && vertexCode.Available && inputs.Complete && tessellation.Complete && ShaderVertexColor.Consumed(
                vertex.UnknownGuards ? Expand("VERTEX", true) : vertex, pixel.UnknownGuards ? Expand("FRAGMENT", true) : pixel);
            bool? Discards(string[]? variant)
            {
                var source = variant != null && (pixel.UnknownGuards || pixel.NeedsKeywords)
                    ? Expand("FRAGMENT", variant: variant) : pixel;
                return source.FragmentDiscard();
            }
            yield return new(Get("Name"), Get("LightMode"), Get("Queue"), Get("RenderType"), Get("Blend"), Get("ZWrite"), Get("Cull"),
                keywords, pixel.ClusterVariant, fragment, inputs, tessellation, usesColor, Discards);
        }
    }

    static Dictionary<int, Dictionary<string, string>> States(string body)
    {
        var lab = body.ToCharArray();
        foreach (Match program in ShaderPrograms.Blocks.Matches(ShaderPrograms.MaskStrings(body)))
            lab.AsSpan(program.Index, program.Length).Fill(' ');
        Dictionary<int, Dictionary<string, string>> states = [];
        Stack<Dictionary<string, string>> stack = new();
        foreach (Match token in State.Matches(new string(lab)))
        {
            if (token.Value == "{") stack.Push(states[token.Index] = new(StringComparer.OrdinalIgnoreCase));
            else if (token.Value == "}") stack.TryPop(out _);
            else if (stack.TryPeek(out var scope))
            {
                if (token.Groups["tags"].Success)
                    foreach (Match pair in Tag.Matches(token.Groups["tags"].Value)) scope[pair.Groups[1].Value] = pair.Groups[2].Value;
                else if (token.Groups["name"].Success) scope["Name"] = token.Groups["name"].Value;
                else if (token.Groups["key"].Success) scope[token.Groups["key"].Value] = Regex.Replace(token.Groups["value"].Value, @"\s+", " ");
            }
        }
        return states;
    }

    string? Resolve(string source, string name)
    {
        name = name.Replace('\\', '/');
        if (Path.IsPathRooted(name) || Path.GetExtension(name).ToLowerInvariant() is not (".hlsl" or ".cginc")) return null;
        foreach (string parent in new[] { Path.GetDirectoryName(source)!, root })
        {
            string path = Path.GetFullPath(name, parent);
            if (!path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            if (includes.ContainsKey(path)) return path;
            if (AssetPaths.Resolve(path) != path || !File.Exists(path)) continue;
            includes[path] = JoinLines(ShaderPrograms.MaskComments(File.ReadAllText(path)));
            return path;
        }
        return null;
    }

    internal sealed record FunctionBody(string Result, string Parameters, string Body);

    internal sealed class PassSource(ShaderSource project, string stage, HashSet<string> hintKeywords, bool requireKnown, string[]? variant = null)
    {
        readonly Dictionary<string, string> defines = [], parameters = [];
        readonly HashSet<string> undefined = [], visiting = [];
        readonly Dictionary<string, List<FunctionBody>> bodies = [];
        readonly Dictionary<string, HashSet<string>> entries = [];
        readonly HashSet<string> instanceSetup = [];
        readonly StringBuilder code = new();
        public string Text { get; private set; } = "";
        public bool NeedsKeywords { get; private set; }
        public bool UnknownGuards { get; private set; }
        public bool Complete { get; private set; } = true;
        public bool StageGuard { get; private set; }
        public bool ClusterVariant { get; private set; }
        public HashSet<string> Keywords { get; } = [];
        int remaining = 512;

        bool? Condition(string op, string expression)
        {
            StageGuard |= expression.Contains("SHADER_STAGE_", StringComparison.Ordinal);
            if (op is "ifdef" or "ifndef") expression = (op == "ifndef" ? "!" : "") + "defined(" + expression + ")";
            var test = Regex.Match(expression, @"^(!?)\s*(?:(defined)\s*)?\(?\s*(\w+)\s*\)?$");
            if (!test.Success) return null;
            string name = test.Groups[3].Value;
            bool? result;
            if (name is "0" or "1") result = name == "1";
            else if (defines.TryGetValue(name, out var value)) result = test.Groups[2].Success || value.Trim('(', ')', ' ') != "0";
            else if (name.StartsWith("SHADER_STAGE_", StringComparison.Ordinal)) result = name == "SHADER_STAGE_" + stage;
            else if (undefined.Contains(name)) result = false;
            else if (variant != null && (variant.Contains(name) || Keywords.Contains(name) || hintKeywords.Contains(name))) result = variant.Contains(name);
            else if (Regex.IsMatch(name, @"(?i)depth_?only|shadow_?caster|depth_?normals")) result = false;
            else if (name is "INSTANCING_ON" or "PROCEDURAL_INSTANCING_ON" or "DOTS_INSTANCING_ON" ||
                Keywords.Contains(name) || hintKeywords.Contains(name) || Regex.IsMatch(name, @"^(?:_|UNITY_|SHADER_|USE_)")) result = null;
            else
            {
                NeedsKeywords = variant == null;
                result = false;
            }
            return test.Groups[1].Length > 0 ? !result : result;
        }

        public void Process(string text, string path, int depth)
        {
            if (depth > 32 || --remaining < 0 || code.Length > 16 * 1024 * 1024) { Complete = false; return; }
            Stack<(bool Parent, bool Taken)> branches = new();
            bool active = true;
            foreach (var line in text.AsSpan().EnumerateLines())
            {
                if (!line.TrimStart().StartsWith('#'))
                {
                    if (active) code.Append(line).AppendLine();
                    continue;
                }
                var directive = Directive.Match(line.ToString());
                string op = directive.Groups[1].Value, argument = directive.Groups[2].Value.Trim();
                if (op is "if" or "ifdef" or "ifndef")
                {
                    var condition = Condition(op, argument);
                    UnknownGuards |= active && condition == null;
                    branches.Push((active, condition ?? requireKnown));
                    active &= condition ?? !requireKnown;
                }
                else if (op is "elif" or "else" or "endif")
                {
                    if (!branches.TryPop(out var prior)) { Complete = false; continue; }
                    active = prior.Parent;
                    if (op == "endif") continue;
                    var condition = op == "else" ? true : Condition(op, argument);
                    UnknownGuards |= active && !prior.Taken && condition == null;
                    branches.Push((active, prior.Taken || (condition ?? requireKnown)));
                    active &= !prior.Taken && (condition ?? !requireKnown);
                }
                else if (active) Apply(op, argument, path, depth);
            }
            if (branches.Count != 0) Complete = false;
        }

        void Apply(string op, string argument, string path, int depth)
        {
            if (op is "include" or "include_with_pragmas")
            {
                string name = argument.Trim('"', '<', '>');
                string? target = project.Resolve(path, name);
                if (target == null)
                {
                    if (!name.StartsWith("Packages/com.unity.", StringComparison.Ordinal) && !name.StartsWith("Unity", StringComparison.Ordinal) &&
                        name is not ("Lighting.cginc" or "AutoLight.cginc" or "HLSLSupport.cginc")) Complete = false;
                }
                else if (visiting.Add(target))
                {
                    Process(project.includes[target], target, depth + 1);
                    visiting.Remove(target);
                }
            }
            else if (op is "define" or "undef")
            {
                var define = Regex.Match(argument, @"^(\w+)(?:\(([^)]*)\))?\s*(.*)");
                string name = define.Groups[1].Value;
                if (op == "undef") { defines.Remove(name); undefined.Add(name); }
                else
                {
                    defines[name] = define.Groups[3].Value;
                    parameters[name] = define.Groups[2].Value;
                }
            }
            else if (op == "pragma")
            {
                var words = Identifier.Matches(argument).Select(m => m.Value).ToArray();
                if (words is ["multi_compile_instancing", ..]) Keywords.Add("INSTANCING_ON");
                if (words is ["instancing_options", ..] && Regex.Match(argument, @"\bprocedural\s*:\s*(\w+)") is { Success: true } setup)
                {
                    Keywords.Add("PROCEDURAL_INSTANCING_ON");
                    instanceSetup.Add(setup.Groups[1].Value);
                }
                if (words is ["surface", ..]) Complete = false;
                if (words.Length < 2) return;
                bool multi = words[0].StartsWith("multi_compile", StringComparison.Ordinal);
                if (multi || words[0].StartsWith("shader_feature", StringComparison.Ordinal))
                {
                    Keywords.UnionWith(words.Skip(1));
                    ClusterVariant |= multi && words.Contains("_CLUSTER_LIGHT_LOOP");
                }
                else if (words[0] is "fragment" or "vertex" or "geometry" or "hull" or "domain")
                {
                    if (!entries.TryGetValue(words[0], out var names)) entries[words[0]] = names = [];
                    names.Add(words[1]);
                }
            }
        }

        string Alias(string name)
        {
            for (int depth = 0; depth < 16 && defines.TryGetValue(name, out var value) && Regex.IsMatch(value, @"^\w+$"); depth++)
                name = value;
            return name;
        }

        public void IndexFunctions(bool checkConstants)
        {
            Text = ShaderPrograms.MaskStrings(code.ToString());
            if (checkConstants) ShaderConstants.IndexGlobals(Text, defines);
            foreach (Match match in Function.Matches(Text))
            {
                string function = Alias(match.Groups[2].Value);
                if (function is "if" or "for" or "while" or "switch") continue;
                int start = match.Index + match.Length;
                int end = ShaderPrograms.BodyEnd(Text, start);
                if (end < 0) { Complete = false; continue; }
                if (!bodies.TryGetValue(function, out var list)) bodies[function] = list = [];
                list.Add(new(match.Groups[1].Value, match.Groups[3].Value, Text[start..end]));
            }
        }

        IEnumerable<string> EntryNames(string entry) => entries.TryGetValue(entry, out var names) ? names.Select(Alias) : entry switch
        {
            "fragment" => ["frag", "Frag", "Fragment", "PS"],
            "vertex" => ["vert", "Vert", "VS"],
            "geometry" => ["geom", "Geom", "GS"],
            _ => [entry]
        };

        public FunctionBody? SingleFunction(string name) => bodies.GetValueOrDefault(name) is [var function] ? function : null;
        public FunctionBody? Entry(string entry) =>
            EntryNames(entry).Where(bodies.ContainsKey).ToArray() is [var name] ? SingleFunction(name) : null;

        public bool? FragmentDiscard()
        {
            if (UnknownGuards || NeedsKeywords || Entry("fragment") == null || defines.ContainsKey("clip") || defines.ContainsKey("discard")) return null;
            var stage = Reachable("fragment", requireUnique: true);
            if (!stage.Available) return null;
            if (Regex.IsMatch(stage.Code, @"\b(?:clip\s*\(|discard\b)")) return true;
            return Regex.IsMatch(stage.Code, @"\bAlphaDiscard\s*\(") ? null : false;
        }

        public ShaderStage Reachable(string entry, bool requireUnique = false)
        {
            var names = EntryNames(entry).ToArray();
            bool complete = Complete && (!entries.ContainsKey(entry) || names.All(name =>
                bodies.TryGetValue(name, out var functions) && functions.All(f => !string.IsNullOrWhiteSpace(f.Body))));
            Queue<string> pending = new(names.Where(bodies.ContainsKey));
            if (entry == "vertex" && pending.Count > 0)
                foreach (string setup in instanceSetup) pending.Enqueue(Alias(setup));
            HashSet<string> seen = [];
            StringBuilder result = new();
            List<(string Name, string Parameters, string Body)> reachable = [];
            void Add(string name, string args, string body)
            {
                if (string.IsNullOrWhiteSpace(body)) return;
                result.AppendLine(body);
                reachable.Add((name, args, body));
                foreach (Match token in Identifier.Matches(body))
                    if (defines.ContainsKey(token.Value) || bodies.ContainsKey(token.Value)) pending.Enqueue(token.Value);
            }
            while (pending.TryDequeue(out string? id))
            {
                if (!seen.Add(id)) continue;
                if (defines.TryGetValue(id, out var macro)) Add(id, parameters.GetValueOrDefault(id, ""), macro);
                if (bodies.TryGetValue(id, out var functions))
                {
                    if (requireUnique && functions.Count != 1) complete = false;
                    foreach (var function in functions) Add(id, function.Parameters, function.Body);
                }
            }
            return new(result.ToString(), complete, requireUnique ? [] : [.. ShaderTextures.Sampled(reachable).Select(Alias)]);
        }
    }
}

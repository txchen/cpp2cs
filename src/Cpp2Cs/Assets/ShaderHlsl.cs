using System.Text;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed partial class ShaderHlsl(ShaderProgram program)
{
    const string Lanes = "xyzw";
    readonly StringBuilder body = new(), declarations = new();
    readonly List<string> returns = [];
    readonly HashSet<string> registers = [], mapped = [];
    readonly Stack<string> blocks = [];
    string? threads;
    public int Unlifted { get; private set; }
    public int Unmapped { get; private set; }

    static string Comment(string? value) => (value ?? "").ReplaceLineEndings(" ").Replace('\\', '/');
    static string Identifier(string name) => Regex.IsMatch(name, @"^[a-zA-Z_]\w*\z") ? name : "_" + Regex.Replace(name, @"\W", "_");
    static string Width(int width) => width == 1 ? "" : width.ToString();
    static string Mask(int bits) => new([.. Lanes.Where((_, n) => (bits & 1 << n) != 0)]);
    static string Select(string swizzle, string mask)
    {
        if (swizzle.Length == 0) return mask;
        if (swizzle.Length == 1) return new(swizzle[0], mask.Length);
        if (swizzle.Length == 4) return new([.. mask.Select(c => swizzle[Lanes.IndexOf(c)])]);
        if (swizzle.Length == mask.Length) return swizzle;
        if (mask.All(c => Lanes.IndexOf(c) < swizzle.Length)) return new([.. mask.Select(c => swizzle[Lanes.IndexOf(c)])]);
        throw new NotSupportedException();
    }

    void Line(string line) => body.Append(' ', 4 * (1 + Math.Min(64, blocks.Count))).AppendLine(line);

    public string Emit(string? name, string? guid, int index)
    {
        string? origin = string.IsNullOrWhiteSpace(guid) ? name : guid;
        declarations.AppendLine(SourceHeader.Format("shader!" + Comment(origin), "lift-shader"));
        declarations.AppendLine($"// Shader: {Comment(name)} | GUID: {Comment(guid)} | Stage: {Comment(program.Model)} | Program: {index}");
        if (program.Keywords is { Length: > 0 }) declarations.AppendLine("// Keywords: " + Comment(string.Join(' ', program.Keywords)));
        bool input = program.Inputs is { Count: > 0 }, output = program.Outputs is { Count: > 0 };
        List<string> parameters = [], initialize = [];
        if (input)
        {
            Signature("Input", program.Inputs!, initialize);
            parameters.Add("Input input");
        }
        if (output) Signature("Output", program.Outputs!, returns);
        returns.Add(output ? "return output;" : "return;");
        Uniforms();
        foreach (var raw in program.Instructions!)
        {
            int before = body.Length;
            try
            {
                var (op, args) = Parse(raw.Trim());
                if (op.StartsWith("dcl_", StringComparison.Ordinal)) Declare(op, args, raw);
                else if (!Flow(op, args)) Translate(op, args);
            }
            catch (NotSupportedException)
            {
                body.Length = before;
                Line("// UNLIFTED: " + Comment(raw));
                Unlifted++;
            }
        }
        foreach (var (reg, length) in fallback)
            declarations.AppendLine($"float4 {reg}[{length}]; // Unmapped constant registers. Supply engine bindings.");
        ResourceDeclarations();
        foreach (var (reg, semantic) in new[] { ("vThreadID", "SV_DispatchThreadID"), ("vThreadGroupID", "SV_GroupID"),
            ("vThreadIDInGroup", "SV_GroupThreadID"), ("vThreadIDInGroupFlattened", "SV_GroupIndex"), ("vPrim", "SV_PrimitiveID"), ("vCoverage", "SV_Coverage") })
        {
            if (!registers.Contains(reg) || program.Inputs?.Any(i => i.Name.Equals(semantic, StringComparison.OrdinalIgnoreCase)) == true) continue;
            bool scalar = semantic is "SV_GroupIndex" or "SV_PrimitiveID" or "SV_Coverage";
            parameters.Add($"uint{(scalar ? "" : "3")} id_{reg} : {semantic}");
            mapped.Add(reg);
            initialize.Add($"{reg}.{(scalar ? "x" : "xyz")} = asfloat(id_{reg});");
        }
        declarations.AppendLine();
        if (threads != null) declarations.AppendLine($"[numthreads({threads})]");
        declarations.AppendLine($"{(output ? "Output" : "void")} main({string.Join(", ", parameters)})").AppendLine("{");
        if (output) declarations.AppendLine("    Output output = (Output)0;");
        foreach (string reg in registers.Order(StringComparer.Ordinal))
        {
            bool missing = reg[0] != 'r' && !mapped.Contains(reg);
            if (missing) Unmapped++;
            declarations.AppendLine($"    float4 {reg} = 0;" + (missing ? " // Unmapped signature register." : ""));
        }
        foreach (string line in initialize) declarations.AppendLine("    " + line);
        if (output && program.Instructions.LastOrDefault() != "ret") Return();
        return declarations.Append(body).AppendLine("}").ToString().ReplaceLineEndings("\n");
    }

    void Signature(string kind, List<ShaderSemantic> fields, List<string> transfers)
    {
        declarations.AppendLine($"struct {kind}").AppendLine("{");
        bool input = kind == "Input";
        foreach (var field in fields)
        {
            string semantic = Identifier(field.Name);
            string upper = semantic.ToUpperInvariant();
            if (field.Index != 0 || upper is "TEXCOORD" or "SV_TARGET") semantic += field.Index;
            string mask = Mask(field.Mask);
            if (mask.Length == 0) mask = "x";
            string type = field.ComponentType ?? (upper is "SV_VERTEXID" or "SV_INSTANCEID" or "SV_PRIMITIVEID" or "SV_SAMPLEINDEX" or "SV_ISFRONTFACE" or "SV_COVERAGE" ? "uint" : "float");
            if (type is not ("int" or "uint" or "float")) throw new InvalidDataException("Invalid signature component type.");
            string reg = field.Register == uint.MaxValue ? upper switch
            {
                "SV_COVERAGE" => input ? "vCoverage" : "oMask", "SV_PRIMITIVEID" => "vPrim", _ => "oDepth"
            } : (input ? "v" : "o") + field.Register;
            string id = semantic.ToLowerInvariant();
            string qualifier = input && program.Model.StartsWith("ps_", StringComparison.Ordinal) ? Interpolation(reg, mask, type) : "";
            mapped.Add(reg);
            declarations.AppendLine($"    {qualifier}{type}{Width(mask.Length)} {id} : {semantic}; // {reg}.{mask}");
            registers.Add(reg);
            string value = input ? "input." + id : reg + "." + mask;
            if (type != "float") value = $"as{(input ? "float" : type)}({value})";
            transfers.Add(input ? $"{reg}.{mask} = {value};" : $"output.{id} = {value};");
        }
        declarations.AppendLine("};");
    }

    string Interpolation(string reg, string mask, string type)
    {
        if (type != "float") return "nointerpolation ";
        foreach (string line in program.Instructions!)
        {
            if (!line.StartsWith("dcl_input_ps", StringComparison.Ordinal)) continue;
            var match = Regex.Match(line, @"^dcl_input_ps\w* (constant|linear(?: noperspective)?(?: centroid| sample)?) (v\d+)(?:\.([xyzw]+))?\b");
            if (match.Groups[2].Value != reg || match.Groups[3].Success && !match.Groups[3].Value.Any(mask.Contains)) continue;
            string mode = match.Groups[1].Value;
            return mode switch { "constant" => "nointerpolation ", "linear" => "", _ => mode[7..] + " " };
        }
        return "";
    }

    static (string Op, string[] Args) Parse(string line)
    {
        int split = line.IndexOf(' ');
        if (split >= 0 && line[..split].Contains("_offset(", StringComparison.Ordinal))
        {
            int end = line.IndexOf(')');
            if (end < 0) throw new NotSupportedException();
            split = line.IndexOf(' ', end);
        }
        if (split < 0) return (line, []);
        List<string> args = [];
        int depth = 0, start = split + 1;
        for (int i = start; i < line.Length; i++)
        {
            if (line[i] == '(') depth++;
            if (line[i] == ')' && --depth < 0) throw new NotSupportedException();
            if (depth == 0 && line[i] == ',')
            {
                args.Add(line[start..i].Trim());
                start = i + 1;
            }
        }
        if (depth != 0) throw new NotSupportedException();
        args.Add(line[start..].Trim());
        return (line[..split].Replace(" ", ""), [.. args]);
    }

    void Declare(string op, string[] args, string raw)
    {
        if (op == "dcl_temps" && args is [var count] && int.TryParse(count, out int n) && n is >= 0 and <= 4096)
        {
            for (int i = 0; i < n; i++) registers.Add("r" + i);
        }
        else if (op == "dcl_thread_group" && args.Length == 3 && args.All(a => uint.TryParse(a, out _))) threads = string.Join(", ", args);
        else if (op is "dcl_input" or "dcl_input_sgv" or "dcl_input_siv" or "dcl_input_ps" or "dcl_input_ps_sgv" or "dcl_input_ps_siv" or
            "dcl_output" or "dcl_output_sgv" or "dcl_output_siv" or "dcl_constantbuffer" or "dcl_globalFlags")
            Line("// " + Comment(raw));
        else DeclareResource(op, args);
    }

    void Return()
    {
        foreach (string line in returns) Line(line);
    }

    bool Flow(string op, string[] args)
    {
        if (args.Length == 0)
        {
            switch (op)
            {
                case "ret": Return(); break;
                case "loop": Line("while (true) {"); blocks.Push("loop"); break;
                case "else" when blocks.TryPeek(out var block) && block == "if":
                    blocks.Pop(); Line("} else {"); blocks.Push("else"); break;
                case "endif" when blocks.TryPeek(out var block) && block is "if" or "else":
                case "endloop" when blocks.TryPeek(out var loop) && loop == "loop":
                    blocks.Pop(); Line("}"); break;
                case "break": case "continue": Line(op + ";"); break;
                case "nop": Line("// nop"); break;
                default: return false;
            }
            return true;
        }
        if (args.Length != 1 || Regex.Match(op, @"^(if|breakc|continuec|retc|discard)_(nz|z)$") is not { Success: true } match) return false;
        string test = $"if ({Read(args[0], "x", "uint")} {(match.Groups[2].Value == "nz" ? "!=" : "==")} 0)";
        string command = match.Groups[1].Value;
        if (command == "if") { Line(test + " {"); blocks.Push("if"); }
        else if (command == "retc") Line(test + " { " + string.Join(' ', returns) + " }");
        else Line(test + " " + command.TrimEnd('c') + ";");
        return true;
    }
}

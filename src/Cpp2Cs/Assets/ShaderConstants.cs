using System.Globalization;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

static class ShaderConstants
{
    static readonly Regex Immediate = new(@"\bl\(([^()]*)\)");
    static readonly Regex Token = new(@"(?<![\w.])(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?[fFhHuU]?(?![\w.])|\w+|\+\+|--|\S");
    static readonly Regex Global = new(@"[{}]|\bconst\s+(?:static\s+)?\w+\s+(\w+)\s*(?:\[\s*\d*\s*\]\s*)?=\s*([^;{}]+|\{[^;{}]*\})\s*;");

    public static void IndexGlobals(string text, Dictionary<string, string> defines)
    {
        int depth = 0;
        foreach (Match match in Global.Matches(text))
        {
            if (match.ValueSpan is "{") depth++;
            else if (match.ValueSpan is "}") depth--;
            else if (depth == 0) defines.TryAdd(match.Groups[1].Value, match.Groups[2].Value);
        }
    }

    static readonly Regex Destination = new(@"^\w+\s+([ro]\d+)(?:\.([xyzw]+))?,");
    static readonly Regex Source = new(@"\b(r\d+)(?:\.([xyzw]+))?");
    static readonly Regex Control = new(@"^\s*(?:0x|if_|switch|loop|call|retc|emit|imul|umul|udiv|sincos|swapc)");
    static readonly Regex Integer = new(@"^(?:and|or|xor|not|i(?:add|eq|ge|lt|mad|max|min|mul|ne|neg|shl|shr|tof|bfe)|u(?:div|lt|ge|mul|mad|max|min|shr|tof|bfe)|f16tof32|countbits|firstbit_\w+|bfi|bfrev|ld\w*|resinfo|case|switch|if_\w+|discard_\w+|(?:imm_)?atomic_\w+)(?:_sat)?\b");

    public static void Collect(ShaderProgram program, IEnumerable<ShaderProgram> programs, HashSet<float> constants)
    {
        var lines = program.Instructions!;
        var pixels = programs.Where(p => p.Model.StartsWith("ps_", StringComparison.Ordinal)).ToArray();
        bool link = program.Model.StartsWith("vs_", StringComparison.Ordinal) && pixels.Length > 0 &&
            pixels.All(p => p.Inputs is { Count: > 0 }) && !programs.Any(p => p.Model.Split('_')[0] is "gs" or "hs" or "ds");
        int Output(string register)
        {
            if (!link || program.Outputs == null) return 15;
            int used = 0, known = 0;
            foreach (var output in program.Outputs.Where(o => "o" + o.Register == register))
            {
                known |= output.Mask;
                if (output.Name.StartsWith("SV_", StringComparison.OrdinalIgnoreCase) || output.Name == "POSITION")
                    used |= output.Mask;
                foreach (var input in pixels.SelectMany(p => p.Inputs))
                    if (input.Name.Equals(output.Name, StringComparison.OrdinalIgnoreCase) && input.Index == output.Index)
                        used |= input.UsedMask ?? input.Mask;
            }
            return used | (15 & ~known);
        }

        // Without a complete straight-line output chain, retain all possible producers.
        bool trace = lines.Any(l => Regex.IsMatch(l, @"^\s*\w+\s+o\d+\b")) && !lines.Any(Control.IsMatch);
        Dictionary<string, int> live = [];
        for (int n = lines.Count - 1; n >= 0; n--)
        {
            string line = lines[n].Trim();
            if (line.StartsWith("dcl_", StringComparison.Ordinal)) continue;
            int mask = 15, start = 0;
            if (trace && Destination.Match(line) is { Success: true } dest)
            {
                string register = dest.Groups[1].Value;
                int needed = live.GetValueOrDefault(register, register[0] == 'o' ? Output(register) : 0);
                int written = dest.Groups[2].Success ? Mask(dest.Groups[2].Value) : 15;
                live[register] = needed & ~written;
                mask = written & needed;
                if (mask == 0) continue;
                if (line.StartsWith("dp", StringComparison.Ordinal) && line[2] is '2' or '3' or '4')
                    mask = (1 << (line[2] - '0')) - 1;
                else if (line.StartsWith("sample", StringComparison.Ordinal) || line.StartsWith("gather", StringComparison.Ordinal) ||
                    line.StartsWith("ld", StringComparison.Ordinal)) mask = 15;
                start = dest.Length;
            }
            if (trace)
                foreach (Match source in Source.Matches(line, start))
                {
                    string temp = source.Groups[1].Value, lanes = source.Groups[2].Value;
                    int read = lanes.Length switch
                    {
                        0 => mask,
                        4 => Mask(lanes.Where((_, i) => (mask & 1 << i) != 0)),
                        _ => Mask(lanes)
                    };
                    live[temp] = live.GetValueOrDefault(temp) | read;
                }
            if (!Integer.IsMatch(line)) Collect(line, mask, constants);
        }
    }

    static int Mask(IEnumerable<char> lanes) => lanes.Aggregate(0, (bits, c) => bits | 1 << "xyzw".IndexOf(c));

    static void Collect(string instruction, int mask, HashSet<float> constants)
    {
        foreach (Match operand in Immediate.Matches(instruction))
        {
            if (instruction.StartsWith("movc", StringComparison.Ordinal) &&
                instruction.AsSpan(0, operand.Index).Count(',') == 1) continue;
            var lanes = operand.Groups[1].ValueSpan;
            int index = 0;
            bool vector = lanes.Count(',') == 3;
            foreach (var lane in lanes.Split(','))
            {
                if (vector && (mask & 1 << index++) == 0) continue;
                var text = lanes[lane].Trim();
                if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) || !float.IsFinite(value)) continue;
                value = MathF.Abs(value);
                if (!Common(value)) constants.Add(value);
            }
        }
    }

    static bool Common(float v) => v <= 0.0001f || v <= 16 && float.IsInteger(v) || float.IsPow2(v) ||
        v is 0.001f or 0.01f or 0.1f or 0.2f or 0.3f or 0.4f or 0.6f or 0.75f or 0.8f or 0.9f or 100 or 255 or 360 ||
        MathF.Abs(v - MathF.PI) < 0.0001f || MathF.Abs(v - MathF.Tau) < 0.0001f ||
        v is >= 0.2126f and < 0.2127f or >= 0.7152f and < 0.7153f or >= 0.0722f and < 0.0723f or
            >= 0.3333f and < 0.3334f or >= 0.6666f and < 0.6667f;

    static void CollectExpressions(string body, List<double> values)
    {
        var tokens = Token.Matches(body);
        int index = 0;
        string Current() => index < tokens.Count ? tokens[index].Value : "";
        static int Precedence(string op) => op switch { "+" or "-" => 1, "*" or "/" or "%" => 2, _ => 0 };

        (double Value, bool Integer) Expression(int minimum, int depth)
        {
            if (depth > 64 || index == tokens.Count) return (double.NaN, false);
            string token = tokens[index++].Value;
            if (token is "return" or "," or ";" or "{" or "}" or "=") return (double.NaN, false);
            double value;
            bool integer;
            if (token is "+" or "-")
            {
                (value, integer) = Expression(3, depth + 1);
                if (token == "-") value = -value;
            }
            else if (token == "(")
            {
                bool call = index >= 2 && tokens[index - 2].Value is var previous && previous != "return" && char.IsLetterOrDigit(previous[^1]);
                (value, integer) = Expression(1, depth + 1);
                if (Current() != ")") return (double.NaN, false);
                index++;
                if (call) value = double.NaN;
            }
            else
            {
                integer = int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int whole);
                if (integer) value = whole;
                else if (!double.TryParse(token.AsSpan().TrimEnd("fFhHuU"), NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
                    !double.IsFinite(value)) value = double.NaN;
                if (double.IsFinite(value)) values.Add(value);
                if (token[^1] is 'u' or 'U') value = double.NaN;
            }

            while (Precedence(Current()) >= minimum)
            {
                string op = tokens[index++].Value;
                var right = Expression(Precedence(op) + 1, depth + 1);
                if (op == "/" && double.IsNaN(value) && double.IsFinite(right.Value) && right.Value != 0)
                    values.Add(Math.Abs(1 / right.Value));
                integer &= right.Integer;
                value = op switch
                {
                    "+" => value + right.Value,
                    "-" => value - right.Value,
                    "*" => value * right.Value,
                    "/" when right.Value != 0 => value / right.Value,
                    _ => double.NaN
                };
                value = integer ? Math.Truncate(value) : (float)value;
                if (!double.IsFinite(value) || integer && (value < int.MinValue || value > int.MaxValue)) value = double.NaN;
                else values.Add(Math.Abs(value));
            }
            return (value, integer);
        }

        while (index < tokens.Count) Expression(1, 0);
    }

    public static IEnumerable<float> Missing(IEnumerable<float> expected, string[] code)
    {
        List<double> values = [];
        foreach (string body in code) CollectExpressions(body, values);
        values.Sort();
        foreach (float value in expected.Distinct())
        {
            double tolerance = Math.Max(1e-4, value * 1e-3);
            int index = values.BinarySearch(value - tolerance);
            if (index < 0 && (~index == values.Count || values[~index] > value + tolerance)) yield return value;
        }
    }
}

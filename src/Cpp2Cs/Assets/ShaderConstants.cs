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

    public static void Collect(string instruction, HashSet<float> constants)
    {
        foreach (Match operand in Immediate.Matches(instruction))
        {
            var lanes = operand.Groups[1].ValueSpan;
            foreach (var lane in lanes.Split(','))
            {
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

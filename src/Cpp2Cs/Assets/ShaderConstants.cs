using System.Globalization;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

static class ShaderConstants
{
    static readonly Regex Immediate = new(@"\bl\(([^()]*)\)");
    static readonly Regex Literal = new(@"(?<![\w.])(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?[fFhHuU]?(?![\w.])");
    static readonly Regex Global = new(@"[{}]|\bconst\s+(?:static\s+)?\w+\s+(\w+)\s*=\s*([^;{}]+);");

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

    public static IEnumerable<float> Missing(IEnumerable<float> expected, string[] code)
    {
        List<double> values = [];
        foreach (string body in code)
            foreach (var match in Literal.EnumerateMatches(body))
            {
                var token = body.AsSpan(match.Index, match.Length);
                if (char.IsAsciiLetter(token[^1])) token = token[..^1];
                if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value)) continue;
                values.Add(value);
                var before = body.AsSpan(0, match.Index).TrimEnd();
                if (before.EndsWith('-') || before.EndsWith('+')) before = before[..^1].TrimEnd();
                if (value != 0 && before.EndsWith('/')) values.Add(1 / value);
            }
        values.Sort();
        foreach (float value in expected.Distinct())
        {
            double tolerance = Math.Max(1e-4, value * 1e-3);
            int index = values.BinarySearch(value - tolerance);
            if (index < 0 && (~index == values.Count || values[~index] > value + tolerance)) yield return value;
        }
    }
}

using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed partial class ShaderHlsl
{
    sealed record Uniform(string Name, string Type, int Offset, int Size, int Rows, int Columns, bool Array, bool Matrix, bool Transpose);
    readonly Dictionary<string, List<Uniform>> uniforms = [];
    readonly Dictionary<string, int> fallback = [];
    static readonly Regex VariableType = new(@"^(?:(row_major|column_major) )?(float|half|int|uint|bool|short|min16float|min16int|min16uint)([1-4])?(?:x([1-4]))?(\[\d+\])?$");
    static readonly Regex Register = new(@"^([rvo]\d+|oDepth|oMask|vPrim|vCoverage|vThreadID|vThreadGroupID|vThreadIDInGroup(?:Flattened)?|cb\d+\[\d+\])(?:\.([xyzw]{1,4}))?$");
    static readonly Regex Literal = new(@"^(?:0x[\da-fA-F]{1,8}|-?(?:\d+\.?\d*|\.\d+)(?:[Ee][+-]?\d+)?)$");

    void Uniforms()
    {
        var bindings = (program.Bindings ?? []).Where(b => b.Kind == "cbuffer").ToLookup(b => b.BindPoint);
        foreach (var slots in bindings)
        {
            if (slots.Select(b => b.Name).Distinct().ToArray() is not [var name]) continue;
            var buffers = (program.Buffers ?? []).Where(b => b.Name == name).ToArray();
            if (buffers is not [var buffer]) continue;
            List<Uniform> fields = [];
            uniforms["cb" + slots.Key] = fields;
            foreach (var variable in buffer.Variables ?? [])
            {
                var match = VariableType.Match(variable.Type ?? "");
                if (!match.Success || variable.Offset < 0 || variable.Offset % 4 != 0 || variable.Size <= 0) continue;
                string id = Identifier(variable.Name), scalar = match.Groups[2].Value;
                int first = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 1;
                bool matrix = match.Groups[4].Success, transpose = match.Groups[1].Value == "column_major";
                int rows = matrix ? first : 1, columns = matrix ? int.Parse(match.Groups[4].Value) : first;
                if (transpose) (rows, columns) = (columns, rows);
                string array = match.Groups[5].Value;
                fields.Add(new(id, scalar, variable.Offset, variable.Size, rows, columns, array.Length > 0, matrix, transpose));
                string type = match.Value[..(match.Length - array.Length)];
                if (matrix && !match.Groups[1].Success) type = "row_major " + type;
                declarations.AppendLine($"{type} {id}{array}; // {Comment(name)} cb{slots.Key}[{variable.Offset / 16}].{Lanes[variable.Offset % 16 / 4]}");
            }
        }
    }

    string Constant(string reg, string lanes)
    {
        int bracket = reg.IndexOf('[');
        string slot = reg[..bracket];
        if (!int.TryParse(reg.AsSpan(bracket + 1, reg.Length - bracket - 2), out int index) || index >= 4096) throw new NotSupportedException();
        (string Name, char Lane, string Type) Resolve(char lane)
        {
            int offset = index * 16 + Lanes.IndexOf(lane) * 4;
            if (uniforms.TryGetValue(slot, out var fields))
            {
                var matches = fields.Where(f => offset >= f.Offset && offset - f.Offset < f.Size).Take(2).ToArray();
                if (matches is [var field])
                {
                    int delta = offset - field.Offset, row = delta / 16, column = delta % 16 / 4;
                    if (column < field.Columns && (field.Array || row < field.Rows))
                    {
                        string id = field.Name;
                        if (field.Array) id += $"[{row / field.Rows}]";
                        if (field.Transpose) id = $"transpose({id})";
                        if (field.Matrix) id += $"[{row % field.Rows}]";
                        return (id, field.Columns == 1 ? '\0' : Lanes[column], field.Type);
                    }
                }
            }
            fallback[slot] = Math.Max(index + 1, fallback.GetValueOrDefault(slot));
            Unmapped++;
            return (reg, lane, "float");
        }
        var parts = lanes.Select(Resolve).ToArray();
        string Value(int start, int count)
        {
            var (name, lane, type) = parts[start];
            if (lane != '\0') name += "." + new string([.. parts.Skip(start).Take(count).Select(p => p.Lane)]);
            else if (count > 1) name += "." + new string('x', count);
            return type switch
            {
                "int" or "uint" => $"asfloat({name})",
                "bool" => $"asfloat(({name}) ? 1u : 0u)",
                _ => name
            };
        }
        if (parts.All(p => p.Name == parts[0].Name)) return Value(0, lanes.Length);
        return $"float{lanes.Length}({string.Join(", ", Enumerable.Range(0, lanes.Length).Select(i => Value(i, 1)))})";
    }

    static string Number(string token)
    {
        if (!Literal.IsMatch(token)) throw new NotSupportedException();
        if (token is "-0" or "-0.0") return "asfloat(0x80000000u)";
        if (token.StartsWith("0x", StringComparison.Ordinal)) return $"asfloat({token}u)";
        return token.AsSpan().ContainsAny('.', 'E', 'e') ? token : token + ".0";
    }

    string Read(string arg, string mask, string kind = "float")
    {
        bool negative = arg.StartsWith('-');
        if (negative) arg = arg[1..];
        bool absolute = arg.StartsWith("abs(", StringComparison.Ordinal) && arg.EndsWith(')');
        if (absolute) arg = arg[4..^1];
        string result;
        if (arg.StartsWith("l(", StringComparison.Ordinal) && arg.EndsWith(')'))
        {
            string[] values = arg[2..^1].Split(',', StringSplitOptions.TrimEntries);
            if (values.Length is not (1 or 4)) throw new NotSupportedException();
            string[] selected = [.. mask.Select(c => Number(values[values.Length == 1 ? 0 : Lanes.IndexOf(c)]))];
            result = mask.Length == 1 ? selected[0] : $"float{mask.Length}({string.Join(", ", selected)})";
        }
        else
        {
            var match = Register.Match(arg);
            if (!match.Success) throw new NotSupportedException();
            string reg = match.Groups[1].Value, lanes = Select(match.Groups[2].Value, mask);
            if (reg.StartsWith("cb", StringComparison.Ordinal)) result = Constant(reg, lanes);
            else
            {
                registers.Add(reg);
                result = reg + "." + lanes;
            }
        }
        if (kind == "uint" && !absolute && !negative) return $"asuint({result})";
        // DXBC integer source modifiers operate on signed bits, even for unsigned consumers.
        if (kind != "float") result = $"asint({result})";
        if (absolute) result = $"abs({result})";
        if (negative) result = $"-({result})";
        return kind == "uint" ? $"(uint{Width(mask.Length)})({result})" : result;
    }

    (string Target, string Mask) Destination(string arg)
    {
        var match = Register.Match(arg);
        if (!match.Success || arg[0] is not ('o' or 'r')) throw new NotSupportedException();
        registers.Add(match.Groups[1].Value);
        string mask = match.Groups[2].Value;
        return (arg, mask.Length > 0 ? mask : arg is "oDepth" or "oMask" ? "x" : Lanes);
    }
}

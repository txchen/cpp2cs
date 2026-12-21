namespace Cpp2Cs.Assets;

sealed partial class ShaderHlsl
{
    readonly HashSet<string> helpers = [];

    void Translate(string op, string[] args)
    {
        bool sat = op.EndsWith("_sat", StringComparison.Ordinal);
        if (sat) op = op[..^4];
        if (args.Length < 2) throw new NotSupportedException();
        if (op is "store_raw" or "store_structured" or "store_uav_typed" ||
            op.StartsWith("atomic_", StringComparison.Ordinal) || op.StartsWith("imm_atomic_", StringComparison.Ordinal))
        {
            Store(op, args);
            return;
        }
        string Saturate(string value) => sat ? $"saturate({value})" : value;
        // Both results read the original operands even when one destination aliases a source.
        if (op == "sincos" || op is "imul" or "umul" or "udiv" && args.Length == 4)
        {
            if (args.Length != (op == "sincos" ? 3 : 4)) throw new NotSupportedException();
            List<string> writes = [];
            Line("{");
            for (int i = 0; i < 2; i++)
            {
                if (args[i] == "null") continue;
                var (target, lanes) = Destination(args[i]);
                string operation = op switch
                {
                    "sincos" => i == 0 ? "sin" : "cos", "udiv" => i == 0 ? "quotient" : "remainder",
                    _ => i == 0 ? op + "_high" : op
                };
                string value = Arithmetic(operation, args[2..], lanes);
                Line($"    float{Width(lanes.Length)} result{i} = {Saturate(value)};");
                writes.Add($"    {target} = result{i};");
            }
            foreach (string write in writes) Line(write);
            Line("}");
            return;
        }
        var (dest, mask) = Destination(args[0]);
        string expression = op.StartsWith("sample", StringComparison.Ordinal) || op.StartsWith("ld_", StringComparison.Ordinal) || op == "ld"
            ? Load(op, args[1..], mask) : Arithmetic(op, args[1..], mask);
        Line($"{dest} = {Saturate(expression)};");
    }

    string Arithmetic(string op, string[] args, string mask)
    {
        string F(int i) => Read(args[i], mask);
        string U(int i) => Read(args[i], mask, "uint");
        string I(int i) => Read(args[i], mask, "int");
        string width = Width(mask.Length);
        if (args.Length == 1)
        {
            string function = op switch
            {
                "deriv_rtx" => "ddx", "deriv_rty" => "ddy", "deriv_rtx_fine" => "ddx_fine", "deriv_rty_fine" => "ddy_fine",
                "deriv_rtx_coarse" => "ddx_coarse", "deriv_rty_coarse" => "ddy_coarse", "round_ne" => "round", "round_ni" => "floor",
                "round_pi" => "ceil", "round_z" => "trunc", "frc" => "frac", "exp" => "exp2", "log" => "log2", "rsq" => "rsqrt",
                "sqrt" or "sin" or "cos" or "abs" => op, _ => ""
            };
            if (function != "") return $"{function}({F(0)})";
            return op switch
            {
                "mov" => F(0), "rcp" => $"1.0 / {F(0)}", "ineg" => $"asfloat(-({I(0)}))", "not" => $"asfloat(~{U(0)})",
                "ftoi" => $"asfloat((int{width}){F(0)})", "ftou" => $"asfloat((uint{width}){F(0)})",
                "itof" => $"(float{width}){I(0)}", "utof" => $"(float{width}){U(0)}",
                "f32tof16" => $"asfloat(f32tof16({F(0)}))", "f16tof32" => $"f16tof32({U(0)})",
                "countbits" => $"asfloat(countbits({U(0)}))", "bfrev" => $"asfloat(reversebits({U(0)}))",
                _ => throw new NotSupportedException()
            };
        }
        if (args.Length == 2)
        {
            if (op is "dp2" or "dp3" or "dp4")
            {
                string lanes = Lanes[..(op[2] - '0')];
                return $"dot({Read(args[0], lanes)}, {Read(args[1], lanes)})";
            }
            string comparison = op switch
            {
                "lt" or "ilt" or "ult" => "<", "ge" or "ige" or "uge" => ">=", "eq" or "ieq" => "==", "ne" or "ine" => "!=", _ => ""
            };
            if (comparison != "")
            {
                string Compare(int i) => op[0] switch { 'i' => I(i), 'u' => U(i), _ => F(i) };
                return $"asfloat(({Compare(0)} {comparison} {Compare(1)}) ? 0xffffffffu : 0u)";
            }
            return op switch
            {
                "add" => $"{F(0)} + {F(1)}", "mul" => $"{F(0)} * {F(1)}", "div" => $"{F(0)} / {F(1)}",
                "min" or "max" => $"{op}({F(0)}, {F(1)})",
                "iadd" => $"asfloat({I(0)} + {I(1)})", "imul" or "umul" => $"asfloat({U(0)} * {U(1)})",
                "imin" or "imax" => $"asfloat({op[1..]}({I(0)}, {I(1)}))", "umin" or "umax" => $"asfloat({op[1..]}({U(0)}, {U(1)}))",
                "and" => $"asfloat({U(0)} & {U(1)})", "or" => $"asfloat({U(0)} | {U(1)})", "xor" => $"asfloat({U(0)} ^ {U(1)})",
                "ishl" => $"asfloat({U(0)} << ({U(1)} & 31u))", "ishr" => $"asfloat({I(0)} >> ({U(1)} & 31u))",
                "ushr" => $"asfloat({U(0)} >> ({U(1)} & 31u))", "quotient" => $"asfloat({U(0)} / {U(1)})",
                "remainder" => $"asfloat({U(0)} % {U(1)})", "imul_high" or "umul_high" => BitFunction(op, args, mask),
                _ => throw new NotSupportedException()
            };
        }
        if (args.Length == 3) return op switch
        {
            "movc" => $"({U(0)} != 0) ? {F(1)} : {F(2)}", "mad" => $"mad({F(0)}, {F(1)}, {F(2)})",
            "imad" or "umad" => $"asfloat({U(0)} * {U(1)} + {U(2)})", "ubfe" or "ibfe" => BitFunction(op, args, mask),
            _ => throw new NotSupportedException()
        };
        if (op == "bfi" && args.Length == 4) return BitFunction(op, args, mask);
        throw new NotSupportedException();
    }

    string BitFunction(string op, string[] args, string mask)
    {
        if (helpers.Add(op))
        {
            if (op == "bfi") declarations.AppendLine("""
                uint dx_bfi(uint width, uint offset, uint value, uint original) {
                    uint bits = ((1u << (width & 31u)) - 1u) << (offset & 31u);
                    return (original & ~bits) | ((value << (offset & 31u)) & bits);
                }
                """);
            else if (op is "ibfe" or "ubfe") declarations.AppendLine($$"""
                uint dx_{{op}}(uint width, uint offset, uint value) {
                    offset &= 31u;
                    width = min(width & 31u, 32u - offset);
                    if (width == 0u) return 0u;
                    return ({{(op == "ibfe" ? "int" : "uint")}})(value << (32u - width - offset)) >> (32u - width);
                }
                """);
            else declarations.AppendLine($$"""
                uint dx_{{op}}(uint a, uint b) {
                    uint lo = (a & 65535u) * (b & 65535u);
                    uint mid = (a >> 16) * (b & 65535u) + (lo >> 16);
                    uint carry = (a & 65535u) * (b >> 16) + (mid & 65535u);
                    uint hi = (a >> 16) * (b >> 16) + (mid >> 16) + (carry >> 16);
                    return hi{{(op == "imul_high" ? " - ((a >> 31) * b) - ((b >> 31) * a)" : "")}};
                }
                """);
        }
        string Lane(char lane) => $"dx_{op}({string.Join(", ", args.Select(a => Read(a, lane.ToString(), "uint")))})";
        return mask.Length == 1 ? $"asfloat({Lane(mask[0])})" : $"asfloat(uint{mask.Length}({string.Join(", ", mask.Select(Lane))}))";
    }
}

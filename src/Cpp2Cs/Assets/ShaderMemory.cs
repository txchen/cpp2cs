using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed partial class ShaderHlsl
{
    sealed record Resource(string Name, string Kind, string Scalar, int Stride);
    readonly Dictionary<string, Resource> resources = [];
    static readonly Regex ResourceOperand = new(@"^([tsu])(\d+)(?:\.([xyzw]{1,4}))?$");

    void DeclareResource(string op, string[] args)
    {
        if (args.Length == 0) throw new NotSupportedException();
        string kind = op switch
        {
            "dcl_sampler" => args.ElementAtOrDefault(1) == "mode_comparison" ? "comparison" : "sampler",
            "dcl_resource_raw" or "dcl_uav_raw" => "raw",
            "dcl_resource_structured" or "dcl_uav_structured" => "structured",
            _ when op.StartsWith("dcl_resource_", StringComparison.Ordinal) => op[13..],
            _ when op.StartsWith("dcl_uav_typed_", StringComparison.Ordinal) => op[14..],
            _ => throw new NotSupportedException()
        };
        if (kind is not ("structured" or "raw" or "sampler" or "comparison" or "buffer" or "texture1d" or "texture1darray" or "texture2d" or
            "texture2darray" or "texture2dms" or "texture2dmsarray" or "texture3d" or "texturecube" or "texturecubearray")) throw new NotSupportedException();
        int stride = 0;
        if (kind == "structured" && (!int.TryParse(args.ElementAtOrDefault(1), out stride) || stride is <= 0 or > 2048 || stride % 4 != 0))
            throw new NotSupportedException();
        string scalar = args.ElementAtOrDefault(1)?.Trim('(', ')').Split(',')[0] switch { "uint" => "uint", "int" => "int", _ => "float" };
        Bind(args[0], kind, scalar, stride);
    }

    Resource Bind(string arg, string hint, string scalar = "float", int stride = 0)
    {
        var match = ResourceOperand.Match(arg);
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out int slot)) throw new NotSupportedException();
        char prefix = arg[0];
        string key = prefix.ToString() + slot;
        if (resources.TryGetValue(key, out var value)) return value;
        var matches = (program.Bindings ?? []).Where(b => b.Kind != "cbuffer" && slot >= b.BindPoint && slot - b.BindPoint < Math.Max(1, b.Count) &&
            (b.Kind == "sampler" ? 's' : b.Kind.StartsWith("uav", StringComparison.Ordinal) ? 'u' : 't') == prefix).Take(2).ToArray();
        string name = key, kind = hint;
        if (matches is [var binding])
        {
            name = Identifier(binding.Name);
            if (binding.Count > 1) name += "_" + (slot - binding.BindPoint);
            if (hint == "") kind = binding.Kind switch
            {
                "byte_address" or "uav_byte_address" => "raw", "structured" or "uav_structured" or "uav_counter" or "uav_append" or "uav_consume" => "structured",
                "texture" when binding.Used != null => binding.Dimension switch
                {
                    3 => "texture3d", 4 => "texturecube", 5 => "texture2darray", 6 => "texturecubearray", _ => "texture2d"
                },
                _ => binding.Dimension switch
                {
                    1 => "buffer", 2 => "texture1d", 3 => "texture1darray",
                    5 => "texture2darray", 6 => "texture2dms", 7 => "texture2dmsarray", 8 => "texture3d", 9 => "texturecube",
                    10 => "texturecubearray", _ => "texture2d"
                }
            };
        }
        else Unmapped++;
        if (kind == "") kind = "texture2d";
        return resources[key] = new(name, kind, scalar, stride);
    }

    void ResourceDeclarations()
    {
        foreach (var (key, resource) in resources)
        {
            var (name, kind, scalar, stride) = resource;
            string rw = key[0] == 'u' ? "RW" : "";
            if (kind == "structured") declarations.AppendLine($"struct Element_{key} {{ uint data[{(stride > 0 ? stride / 4 : 4)}]; }};" +
                (stride == 0 ? " // Unknown stride. Check the element layout." : ""));
            string declaration = kind switch
            {
                "sampler" => $"SAMPLER({name})", "comparison" => $"SamplerComparisonState {name}",
                "structured" => $"{rw}StructuredBuffer<Element_{key}> {name}", "raw" => $"{rw}ByteAddressBuffer {name}",
                "texture2d" when rw == "" && scalar == "float" => $"TEXTURE2D({name})",
                _ => $"{rw}{kind.Replace("texture", "Texture").Replace("buffer", "Buffer").Replace("array", "Array").Replace("cube", "Cube").Replace("ms", "MS").Replace('d', 'D')}<{scalar}4> {name}"
            };
            declarations.AppendLine($"{declaration}; // {key}");
        }
    }

    static int Dimensions(string kind) => kind switch
    {
        "texture1d" or "buffer" => 1, "texture1darray" or "texture2d" or "texture2dms" => 2, "texturecubearray" => 4, _ => 3
    };
    static string Components(string resource) => ResourceOperand.Match(resource).Groups[3].Value;
    string Address(string arg, string lanes = "x") => Read(arg, lanes, "uint");

    string Load(string op, string[] args, string mask)
    {
        var offset = Regex.Match(op, @"^(sample(?:_[a-z_]+)?|ld|ld_ms)_offset\((-?\d+),(-?\d+),(-?\d+)\)$");
        if (offset.Success) op = offset.Groups[1].Value;
        if (op is "ld_structured" or "ld_raw")
        {
            bool structured = op == "ld_structured";
            if (args.Length != (structured ? 3 : 2)) throw new NotSupportedException();
            var buffer = Bind(args[^1], structured ? "structured" : "raw");
            string address = Address(args[^2]);
            string lanes = Select(Components(args[^1]), mask);
            string Word(char lane) => structured
                ? $"{buffer.Name}[{Address(args[0])}].data[({address} >> 2) + {Lanes.IndexOf(lane)}]"
                : $"{buffer.Name}.Load({address} + {4 * Lanes.IndexOf(lane)})";
            return lanes.Length == 1 ? $"asfloat({Word(lanes[0])})" : $"asfloat(uint{lanes.Length}({string.Join(", ", lanes.Select(Word))}))";
        }
        if (args.Length < 2) throw new NotSupportedException();
        var texture = Bind(args[1], "");
        string t = texture.Name;
        int dimensions = Dimensions(texture.Kind);
        int spatial = texture.Kind.EndsWith("array", StringComparison.Ordinal) ? dimensions - 1 : dimensions;
        string displacement = "";
        if (offset.Success)
        {
            if (texture.Kind.Contains("cube", StringComparison.Ordinal) || texture.Kind == "buffer") throw new NotSupportedException();
            string values = string.Join(", ", Enumerable.Range(2, spatial).Select(i => offset.Groups[i].Value));
            displacement = $", int{Width(spatial)}({values})";
        }
        string expression;
        if (op is "ld" or "ld_ms" or "ld_uav_typed")
        {
            if (args.Length != (op == "ld_ms" ? 3 : 2)) throw new NotSupportedException();
            string index = Read(args[0], Lanes[..dimensions], "int");
            if (op == "ld_uav_typed") expression = $"{t}[{index}]";
            else if (op == "ld_ms") expression = $"{t}.Load({index}, {Address(args[2])}{displacement})";
            else if (texture.Kind == "buffer") expression = $"{t}.Load({index})";
            else
            {
                string mip = Read(args[0], "w", "int");
                if (texture.Kind == "texture2d" && displacement == "")
                    expression = mip == "asint(0.0)" ? $"LOAD_TEXTURE2D({t}, {index})" : $"LOAD_TEXTURE2D_LOD({t}, {index}, {mip})";
                else expression = $"{t}.Load(int{dimensions + 1}({index}, {mip}){displacement})";
            }
        }
        else
        {
            if (args.Length < 3) throw new NotSupportedException();
            string coords = Read(args[0], Lanes[..dimensions]);
            bool compare = op is "sample_c" or "sample_c_lz";
            string s = Bind(args[2], compare ? "comparison" : "sampler").Name;
            string method = op switch
            {
                "sample" when args.Length == 3 => "Sample", "sample_l" when args.Length == 4 => "SampleLevel",
                "sample_b" when args.Length == 4 => "SampleBias", "sample_d" when args.Length == 5 => "SampleGrad",
                "sample_c" when args.Length == 4 => "SampleCmp", "sample_c_lz" when args.Length == 4 => "SampleCmpLevelZero",
                _ => throw new NotSupportedException()
            };
            string gradient = Lanes[..spatial];
            string extra = string.Concat(args.Skip(3).Select(a => ", " + Read(a, op == "sample_d" ? gradient : "x")));
            if (compare) return $"{t}.{method}({s}, {coords}{extra}{displacement})";
            if (texture.Kind == "texture2d" && displacement == "")
            {
                string suffix = op switch { "sample_b" => "_BIAS", "sample_l" => "_LOD", "sample_d" => "_GRAD", _ => "" };
                expression = $"SAMPLE_TEXTURE2D{suffix}({t}, {s}, {coords}{extra})";
            }
            else expression = $"{t}.{method}({s}, {coords}{extra}{displacement})";
        }
        expression += "." + Select(Components(args[1]), mask);
        return texture.Scalar == "float" ? expression : $"asfloat({expression})";
    }

    void Store(string op, string[] args)
    {
        bool immediate = op.StartsWith("imm_atomic_", StringComparison.Ordinal);
        string[] a = immediate ? args[1..] : args;
        if (a.Length == 0 || !a[0].StartsWith('u')) throw new NotSupportedException();
        var buffer = Bind(a[0], op switch { "store_raw" => "raw", "store_structured" => "structured", _ => "" });
        string t = buffer.Name, mask = Components(a[0]);
        if (mask == "") mask = Lanes;
        if (op is "store_raw" or "store_structured" or "store_uav_typed")
        {
            if (a.Length != (op == "store_structured" ? 4 : 3)) throw new NotSupportedException();
            if (op == "store_uav_typed")
            {
                string value = Read(a[2], mask, buffer.Scalar);
                Line($"{t}[{Address(a[1], Lanes[..Dimensions(buffer.Kind)])}].{mask} = {value};");
                return;
            }
            string address = Address(a[^2]);
            foreach (char lane in mask)
            {
                int n = Lanes.IndexOf(lane);
                string value = Address(a[^1], lane.ToString());
                Line(op == "store_raw" ? $"{t}.Store({address} + {n * 4}, {value});" :
                    $"{t}[{Address(a[1])}].data[({address} >> 2) + {n}] = {value};");
            }
            return;
        }
        string atomic = op[(immediate ? 11 : 7)..];
        if (atomic is "alloc" or "consume" && immediate && a.Length == 1)
        {
            var (target, _) = Destination(args[0]);
            Line($"{target} = asfloat({t}.{(atomic == "alloc" ? "Increment" : "Decrement")}Counter());");
            return;
        }
        string function = atomic switch
        {
            "iadd" => "Add", "and" => "And", "or" => "Or", "xor" => "Xor", "imax" or "umax" => "Max", "imin" or "umin" => "Min",
            "cmp_store" => "CompareStore", "cmp_exch" => "CompareExchange", "exch" => "Exchange", _ => throw new NotSupportedException()
        };
        if (a.Length != (atomic is "cmp_store" or "cmp_exch" ? 4 : 3)) throw new NotSupportedException();
        bool raw = buffer.Kind == "raw";
        string location = buffer.Kind switch
        {
            "raw" => Address(a[1]), "structured" => $"{t}[{Address(a[1])}].data[{Address(a[1], "y")} >> 2]",
            _ => $"{t}[{Address(a[1], Lanes[..Dimensions(buffer.Kind)])}].x"
        };
        string type = atomic is "imax" or "imin" || buffer.Scalar == "int" ? "int" : "uint";
        string values = string.Join(", ", a.Skip(2).Select(v => Read(v, "x", type)));
        string call = $"{(raw ? t + "." : "")}Interlocked{function}({location}, {values}";
        if (!immediate) Line(call + ");");
        else Line($"{{ {type} original; {call}, original); {Destination(args[0]).Target} = asfloat(original); }}");
    }
}

using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

static class ShaderDisassembly
{
    internal static readonly Regex TextureRead = new(@"^(?:sample(?:_[cldb]\w*)?|gather4\w*|ld(?:_ms)?)(?:_offset\([^)]*\))?(?:_sat)?\s+.*?\bt(\d+)\b");

    static readonly string[] Opcodes = ("add and break breakc call callc case continue continuec cut default deriv_rtx deriv_rty discard div dp2 dp3 dp4 " +
        "else emit emitThenCut endif endloop endswitch eq exp frc ftoi ftou ge iadd if ieq ige ilt imad imax imin imul ine ineg ishl ishr itof " +
        "label ld ld_ms log loop lt mad min max customdata mov movc mul ne nop not or resinfo ret retc round_ne round_ni round_pi round_z rsq " +
        "sample sample_c sample_c_lz sample_l sample_d sample_b sqrt switch sincos udiv ult uge umul umad umax umin ushr utof xor " +
        "dcl_resource dcl_constantbuffer dcl_sampler dcl_indexrange dcl_outputtopology dcl_inputprimitive dcl_maxout dcl_input dcl_input_sgv " +
        "dcl_input_siv dcl_input_ps dcl_input_ps_sgv dcl_input_ps_siv dcl_output dcl_output_sgv dcl_output_siv dcl_temps dcl_indexableTemp " +
        "dcl_globalFlags").Split(' ');

    public static void Read(ReadOnlySpan<byte> body, List<string> lines)
    {
        if (body.Length < 8 || body.Length % 4 != 0 || BinaryPrimitives.ReadUInt32LittleEndian(body[4..]) != body.Length / 4)
            throw new InvalidDataException("Invalid DXBC instruction stream length.");
        var words = new uint[body.Length / 4];
        for (int i = 0; i < words.Length; i++) words[i] = BinaryPrimitives.ReadUInt32LittleEndian(body[(4 * i)..]);
        for (int i = 2; i < words.Length;)
        {
            int opcode = (int)(words[i] & 0x7ff);
            int length = (int)(words[i] >> 24 & 127);
            if (opcode == 53 && i + 1 < words.Length) length = checked((int)words[i + 1]);
            if (length < 1 || length > words.Length - i) throw new InvalidDataException("Invalid DXBC instruction length.");
            var instruction = words.AsSpan(i, length);
            try { lines.Add(Decode(opcode, instruction)); }
            catch (InvalidDataException) { lines.Add(string.Join(' ', instruction.ToArray().Select(w => $"0x{w:X8}"))); }
            i += length;
        }
    }

    static string Decode(int opcode, ReadOnlySpan<uint> words)
    {
        uint token = Take(ref words);
        string name = opcode < Opcodes.Length ? Opcodes[opcode] : opcode switch
        {
            108 => "lod", 109 => "gather4", 110 => "sample_pos", 111 => "sample_info",
            122 => "deriv_rtx_coarse", 123 => "deriv_rtx_fine", 124 => "deriv_rty_coarse", 125 => "deriv_rty_fine",
            126 => "gather4_c", 127 => "gather4_po", 128 => "gather4_po_c", 129 => "rcp",
            130 => "f32tof16", 131 => "f16tof32", 134 => "countbits", 135 => "firstbit_hi", 136 => "firstbit_lo",
            137 => "firstbit_shi", 138 => "ubfe", 139 => "ibfe", 140 => "bfi", 141 => "bfrev", 142 => "swapc",
            155 => "dcl_thread_group", 156 => "dcl_uav_typed", 157 => "dcl_uav_raw", 158 => "dcl_uav_structured",
            161 => "dcl_resource_raw", 162 => "dcl_resource_structured", 163 => "ld_uav_typed", 164 => "store_uav_typed",
            165 => "ld_raw", 166 => "store_raw", 167 => "ld_structured", 168 => "store_structured",
            169 => "atomic_and", 170 => "atomic_or", 171 => "atomic_xor", 172 => "atomic_cmp_store",
            173 => "atomic_iadd", 174 => "atomic_imax", 175 => "atomic_imin", 176 => "atomic_umax", 177 => "atomic_umin",
            178 => "imm_atomic_alloc", 179 => "imm_atomic_consume", 180 => "imm_atomic_iadd", 181 => "imm_atomic_and",
            182 => "imm_atomic_or", 183 => "imm_atomic_xor", 184 => "imm_atomic_exch", 185 => "imm_atomic_cmp_exch",
            186 => "imm_atomic_imax", 187 => "imm_atomic_imin", 188 => "imm_atomic_umax", 189 => "imm_atomic_umin",
            _ => throw new InvalidDataException()
        };
        if (opcode == 53) throw new InvalidDataException();
        for (uint ext = token; (ext & 0x80000000) != 0;)
        {
            ext = Take(ref words);
            if ((ext & 63) == 1) name += $"_offset({Signed(ext >> 9)}, {Signed(ext >> 13)}, {Signed(ext >> 17)})";
            else throw new InvalidDataException();
        }
        int flags = (int)(token >> 11 & 0x1fff);
        if (opcode is 3 or 5 or 8 or 13 or 31 or 63) name += (token & 0x40000) == 0 ? "_z" : "_nz";
        if (opcode is < 88 or (>= 122 and <= 125) or 129 && (token & 0x2000) != 0) name += "_sat";
        if (opcode == 106) return $"{name} 0x{flags:X}";
        if (opcode is 88 or 156) name += "_" + ((flags & 31) switch
        {
            1 => "buffer", 2 => "texture1d", 3 => "texture2d", 4 => "texture2dms", 5 => "texture3d",
            6 => "texturecube", 7 => "texture1darray", 8 => "texture2darray", 9 => "texture2dmsarray", 10 => "texturecubearray",
            _ => "unknown"
        });
        if (opcode is 98 or 100) name += (flags & 15) switch
        {
            1 => " constant", 2 => " linear", 3 => " linear centroid", 4 => " linear noperspective", 5 => " linear noperspective centroid",
            6 => " linear sample", 7 => " linear noperspective sample", _ => ""
        };
        List<string> args = [];
        while (!words.IsEmpty)
        {
            if (opcode is 94 or 104 or 105 or 155 || args.Count > 0 && opcode is 91 or 96 or 97 or 99 or 100 or 102 or 103 or 158 or 162)
            {
                uint value = Take(ref words);
                args.Add(opcode is 96 or 97 or 99 or 100 or 102 or 103 ? value switch
                {
                    1 => "position", 2 => "clip_distance", 3 => "cull_distance", 4 => "render_target_array_index", 5 => "viewport_array_index",
                    6 => "vertex_id", 7 => "primitive_id", 8 => "instance_id", 9 => "is_front_face", 10 => "sample_index", _ => $"system{value}"
                } : value.ToString(CultureInfo.InvariantCulture));
            }
            else if (opcode is 88 or 156 && args.Count == 1)
            {
                uint types = Take(ref words);
                args.Add("(" + string.Join(",", Enumerable.Range(0, 4).Select(i => (types >> (i * 4) & 15) switch
                {
                    1 => "unorm", 2 => "snorm", 3 => "int", 4 => "uint", 5 => "float", 6 => "mixed", 7 => "double", _ => "unknown"
                })) + ")");
            }
            else args.Add(Operand(ref words, 0));
        }
        if (opcode == 89) args.Add((flags & 1) == 0 ? "immediateIndexed" : "dynamicIndexed");
        if (opcode == 90) args.Add(flags == 1 ? "mode_comparison" : "mode_default");
        return args.Count == 0 ? name : name + " " + string.Join(", ", args);
    }

    static int Signed(uint value) => (int)(value << 28) >> 28;

    static string Operand(ref ReadOnlySpan<uint> words, int depth)
    {
        if (depth > 4) throw new InvalidDataException();
        uint token = Take(ref words);
        int modifier = 0;
        if ((token & 0x80000000) != 0)
        {
            uint ext = Take(ref words);
            if ((ext & 0x8000003f) != 1) throw new InvalidDataException();
            modifier = (int)(ext >> 6 & 255);
        }
        int kind = (int)(token >> 12 & 255);
        string result = kind switch
        {
            0 => "r", 1 => "v", 2 => "o", 3 => "x", 4 => "l", 6 => "s", 7 => "t", 8 => "cb", 9 => "icb", 10 => "label",
            11 => "vPrim", 12 => "oDepth", 13 => "null", 15 => "oMask", 30 => "u", 31 => "g", 32 => "vThreadID",
            33 => "vThreadGroupID", 34 => "vThreadIDInGroup", 35 => "vCoverage", 36 => "vThreadIDInGroupFlattened",
            _ => throw new InvalidDataException()
        };
        if (kind == 4)
        {
            int count = (token & 3) switch { 1 => 1, 2 => 4, _ => throw new InvalidDataException() };
            List<string> values = [];
            for (int i = 0; i < count; i++)
            {
                uint bits = Take(ref words);
                float value = BitConverter.UInt32BitsToSingle(bits);
                values.Add(bits == 0x80000000 || float.IsSubnormal(value) || !float.IsFinite(value) ? $"0x{bits:X8}" : value.ToString("R", CultureInfo.InvariantCulture));
            }
            result += "(" + string.Join(", ", values) + ")";
        }
        for (int i = 0; i < (token >> 20 & 3); i++)
        {
            int mode = (int)(token >> (22 + 3 * i) & 7);
            if (mode is not (0 or 2 or 3)) throw new InvalidDataException();
            string index = mode == 2 ? "" : Take(ref words).ToString(CultureInfo.InvariantCulture);
            if (mode != 0) index += (mode == 3 ? " + " : "") + Operand(ref words, depth + 1);
            result += i == 0 && mode == 0 ? index : $"[{index}]";
        }
        if (kind != 4 && (token & 3) == 2)
        {
            const string xyzw = "xyzw";
            string suffix = (token >> 2 & 3) switch
            {
                0 => new string([.. xyzw.Where((_, i) => (token & (16 << i)) != 0)]),
                1 => new string([.. Enumerable.Range(0, 4).Select(i => xyzw[(int)(token >> (4 + 2 * i) & 3)])]),
                2 => xyzw[(int)(token >> 4 & 3)].ToString(),
                _ => throw new InvalidDataException()
            };
            if (suffix.Length > 0) result += "." + suffix;
        }
        return modifier switch { 0 => result, 1 => "-" + result, 2 => $"abs({result})", 3 => $"-abs({result})", _ => throw new InvalidDataException() };
    }

    static uint Take(ref ReadOnlySpan<uint> words)
    {
        if (words.IsEmpty) throw new InvalidDataException();
        uint value = words[0];
        words = words[1..];
        return value;
    }
}

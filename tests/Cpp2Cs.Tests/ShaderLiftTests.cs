using System.Text.Json;
using Cpp2Cs.Assets;
using Xunit;
using static Cpp2Cs.Tests.BinarySample;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public sealed class ShaderLiftTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    string Report => Path.Combine(root, "shaders.json");
    public void Dispose() => Directory.Delete(root, true);

    static ShaderProgram Pixel(params string[] lines) => new(0, 0, "ps_5_0", [], [], [], [], [.. lines]);

    void Write(params ShaderProgram[] programs)
    {
        var shaders = new[] { new { name = "Example/Cutout", guid = "abc123", programs } };
        File.WriteAllText(Report, JsonSerializer.Serialize(new { shaders }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    string Run(params string[] args)
    {
        var previous = Console.Out;
        using var text = new StringWriter();
        try
        {
            Console.SetOut(text);
            Assert.Equal(0, Program.Main(["lift-shader", "--dxbc", Report, .. args]));
            return text.ToString();
        }
        finally { Console.SetOut(previous); }
    }

    [Fact]
    public void LiftReflectedPixelProgramToStdoutAndFile()
    {
        var pixel = Pixel("dcl_input_ps linear centroid v1.zw", "dcl_temps 2", "sample r0.xyzw, v1.zwzz, t2.xyzw, s3", "dp3 r1.w, r0.xyzw, cb4[1].xyzw",
            "mad_sat r0.xyz, -abs(r0.xyzw), cb4[0].yyyy, l(0.21763764)", "if_nz r1.w", "discard_nz r0.x", "else", "loop",
            "breakc_nz r0.y", "endloop", "endif", "movc o0.xyz, r1.wwww, r0.xyzw, cb4[1].zyxx", "mov o0.w, cb4[0].xxxx",
            "mov r1.y, cb0[42].xyzw", "0x010007FE", "ret") with
        {
            Keywords = ["EXAMPLE_CUTOUT"],
            Inputs = [new("SV_Position", 0, 0, 15, 3), new("COLOR", 0, 1, 3, 1), new("TEXCOORD", 2, 1, 12, 12)],
            Outputs = [new("SV_Target", 0, 0, 15, 0)],
            Buffers = [new("ExampleMaterial", 32, [new("_Brightness", 0, 4, "float"), new("_Contrast", 4, 4, "float"), new("_ShadowColor", 16, 16, "float4")])],
            Bindings = [new("ExampleMaterial", "cbuffer", 4, 1, 0), new("_Map", "texture", 2, 1, 4), new("sampler_Map", "sampler", 3, 1, 0)]
        };
        Write(pixel);
        string source = Run("--shader", "CUTout");
        Assert.StartsWith($"// cpp2cs: shader!abc123 | method=lift-shader | tool={SourceHeader.ToolVersion}\n// Shader:", source);
        foreach (string expected in new[] { "Example/Cutout", "abc123", "ps_5_0", "Program: 0", "EXAMPLE_CUTOUT", "struct Input", "struct Output",
            "float4 sv_position : SV_Position", "centroid float2 texcoord2 : TEXCOORD2", "v1.zw = input.texcoord2;", "v1.xy = input.color;", "float4 sv_target0 : SV_Target0",
            "TEXTURE2D(_Map)", "SAMPLER(sampler_Map)", "float4 r1 = 0;", "SAMPLE_TEXTURE2D(_Map, sampler_Map, v1.zw)", "r1.w = dot(r0.xyz, _ShadowColor.xyz);",
            "r0.xyz = saturate(mad(-(abs(r0.xyz)), _Contrast.xxx, float3(0.21763764", "if (asuint(r1.w) != 0)", "if (asuint(r0.x) != 0) discard;",
            "} else {", "while (true)", "if (asuint(r0.y) != 0) break;", "o0.xyz = (asuint(r1.www) != 0) ? r0.xyz : _ShadowColor.zyx;",
            "o0.w = _Brightness;", "cb0[42].y", "// Unmapped", "// UNLIFTED: 0x010007FE", "output.sv_target0 = o0.xyzw;", "return output;" })
            Assert.Contains(expected, source);
        string file = Path.Combine(root, "example.hlsl");
        string ledger = Path.Combine(root, "coverage.json");
        string summary = Run("--shader", "ABC123", "--out", file, "--json", ledger);
        Assert.Contains("unlifted_marker_count 1", summary);
        Assert.Equal(source, File.ReadAllText(file) + "// " + summary);
        Assert.Equal(1, JsonDocument.Parse(File.ReadAllBytes(ledger)).RootElement.GetProperty("coverage").GetProperty("unlifted_marker_count").GetInt32());
        Assert.Equal(2, Program.Main(["lift-shader", "--dxbc", Report, "--all", "--out", file, "--require-coverage"]));
    }

    [Fact]
    public void LiftUnityParametersThroughInspectionJson()
    {
        byte[] code = Words(0x10050, 24, 0x06000036, 0x100012, 0, 0x208e46, 2, 1,
            0x06000036, 0x1000f2, 1, 0x208e46, 2, 4,
            0x09000045, 0x1000f2, 2, 0x101e46, 0, 0x107e46, 3, 0x106000, 0, 0x0100003e);
        byte[] data = [.. "DXBC"u8, .. new byte[16], .. Words(1, 44 + code.Length, 1, 36), .. "SHEX"u8, .. Words(code.Length), .. code];
        byte[] block = [0xf0, (byte)(data.Length - 15), .. data];
        string file = Path.Combine(root, "ExampleWind.shader");
        File.WriteAllText(file, $$"""
            Shader:
              m_ParsedForm:
                m_Name: ExampleWind
                m_KeywordNames:
                - EXAMPLE_LOW
                - EXAMPLE_HIGH
                m_NameIndices: {UnityPerMaterial: 0, _GlobalWindMultiplier: 1, unity_ObjectToWorld: 2, _Wind: 3}
                progVertex:
                  m_SubPrograms:
                  - m_BlobIndex: 0
                    m_KeywordIndices: 0100
                    m_Parameters:
                      m_ConstantBufferBindings:
                      - {m_NameIndex: 0, m_BindIndex: 2}
                      m_TextureParams:
                      - {m_NameIndex: 3, m_Index: 3, m_SamplerIndex: 0, m_Dim: 2}
                  m_CommonParameters:
                    m_ConstantBuffers:
                    - m_NameIndex: 0
                      m_VectorParams:
                      - {m_NameIndex: 1, m_Index: 16, m_Dim: 1}
                      m_MatrixParams:
                      - {m_NameIndex: 2, m_Index: 32, m_RowCount: 3}
              platforms: [4]
              offsets: [0]
              compressedLengths: [{{block.Length}}]
              decompressedLengths: [{{data.Length}}]
              compressedBlob: {{Convert.ToHexString(block)}}
            """);
        ShaderInspection.Run(file, null, true, Report);
        string source = Run("--all");
        Assert.Contains("// Keywords: EXAMPLE_HIGH", source);
        Assert.Contains("r0.x = _GlobalWindMultiplier;", source);
        Assert.Contains("r1.xyzw = unity_ObjectToWorld[2].xyzw;", source);
        Assert.Contains("SAMPLE_TEXTURE2D(_Wind, sampler_Wind, v0.xy)", source);
    }

    [Fact]
    public void RespectPackedFieldsAndMatrixOrientation()
    {
        var program = Pixel("mov r0.zw, cb1[0].xywz", "mov r1.xyz, cb1[4].xyzw", "mov r2.xy, cb1[6].yxzw", "ret") with
        {
            Buffers = [new("ExampleLayout", 112, [new("_A", 8, 4, "float"), new("_B", 12, 4, "float"),
                new("_Rows", 16, 64, "row_major float2x3[2]"), new("_Columns", 80, 32, "column_major float2x2")])],
            Bindings = [new("ExampleLayout", "cbuffer", 1, 1, 0)]
        };
        string source = new ShaderHlsl(program).Emit("Example", "", 0);
        Assert.StartsWith($"// cpp2cs: shader!Example | method=lift-shader | tool={SourceHeader.ToolVersion}\n", source);
        Assert.Contains("r0.zw = float2(_B, _A);", source);
        Assert.Contains("r1.xyz = _Rows[1][1].xyz;", source);
        Assert.Contains("r2.xy = transpose(_Columns)[1].yx;", source);
    }

    [Fact]
    public void ChooseCleanStageVariantsAndKeepOriginalIndices()
    {
        var vertex = Pixel("mov o0.xyzw, v0.xyzw", "ret") with
        {
            Model = "vs_4_0", Inputs = [new("POSITION", 0, 0, 15, 15), new("SV_VertexID", 0, 1, 1, 1), new("SV_InstanceID", 0, 2, 1, 1)],
            Outputs = [new("SV_Position", 0, 0, 15, 0)]
        };
        Write(Pixel("unknown r1, v2"), vertex, Pixel("ret"), Pixel("ret") with { Model = "gs_5_0" });
        string folder = Path.Combine(root, "lifts");
        Run("--all", "--out", folder);
        Assert.Equal(2, Directory.GetFiles(folder).Length);
        Assert.Contains("Program: 2", Run("--all", "--stage", "ps"));
        Assert.Contains("// UNLIFTED: unknown r1, v2", Run("--all", "--program", "0"));
        string vs = Run("--all", "--stage", "vs", "--program", "1");
        Assert.Contains("uint sv_vertexid : SV_VertexID", vs);
        Assert.Contains("v2.x = asfloat(input.sv_instanceid);", vs);
        Assert.Contains("output.sv_position = o0.xyzw;", vs);
        Run("--all", "--all-programs", "--out", folder);
        Assert.Equal(3, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public void DisambiguateNamesAndKeepFilesInsideDirectory()
    {
        File.WriteAllText(Report, """
            {"shaders":[{"name":"../Example","programs":[{"model":"ps_5_0","instructions":["ret"]}]},
                         {"name":"ExampleWind","programs":[{"model":"ps_5_0","instructions":["ret"]}]}]}
            """);
        Assert.Equal(1, Program.Main(["lift-shader", "--dxbc", Report, "--shader", "example"]));
        string folder = Path.Combine(root, "out");
        Run("--all", "--shader", "example", "--out", folder);
        Assert.Equal(2, Directory.GetFiles(folder).Length);
        Assert.Single(Directory.GetFiles(root));
    }

    [Theory]
    [InlineData("")]
    [InlineData("--all --program -1")]
    [InlineData("--all --program 3")]
    [InlineData("--all --program 0 --all-programs")]
    [InlineData("--all --stage vs")]
    [InlineData("--all --stage gs")]
    [InlineData("--shader Absent")]
    public void RejectInvalidSelection(string options)
    {
        Write(Pixel("ret"));
        Assert.Equal(1, Program.Main(["lift-shader", "--dxbc", Report, .. options.Split(' ', StringSplitOptions.RemoveEmptyEntries)]));
    }

    [Fact]
    public void ProtectInputAndRequireInstructions()
    {
        Write(Pixel("ret"));
        string original = File.ReadAllText(Report);
        Assert.Equal(1, Program.Main(["lift-shader", "--dxbc", Report, "--all", "--out", Report]));
        Assert.Equal(original, File.ReadAllText(Report));
        Write(Pixel() with { Instructions = null });
        Assert.Equal(1, Program.Main(["lift-shader", "--dxbc", Report, "--all"]));
    }

    [Theory]
    [InlineData("iadd r0.x, r1.x, -r2.x", "asfloat(asint(r1.x) + -(asint(r2.x)))")]
    [InlineData("itof r0.x, abs(r1.x)", "(float)abs(asint(r1.x))")]
    [InlineData("imax r0.x, r1.x, -r1.x", "max(asint(r1.x), -(asint(r1.x)))")]
    [InlineData("ineg r0.x, -r1.x", "asfloat(-(-(asint(r1.x))))")]
    [InlineData("utof r0.yw, -abs(r1.wzyx)", "(float2)(uint2)(-(abs(asint(r1.zx))))")]
    [InlineData("not r0.xyz, -r1.xyzw", "~(uint3)(-(asint(r1.xyz)))")]
    [InlineData("imad r0.xyzw, -r1.xyzw, r2.xyzw, r3.xyzw", "(uint4)(-(asint(r1.xyzw))) * asuint(r2.xyzw)")]
    [InlineData("ubfe r0.y, r1.x, r1.y, -r2.x", "dx_ubfe(asuint(r1.x), asuint(r1.y), (uint)(-(asint(r2.x))))")]
    [InlineData("discard_nz -r2.x", "if ((uint)(-(asint(r2.x))) != 0) discard;")]
    [InlineData("ld r0.x, -r2.xyzw, t0.xyzw", "LOAD_TEXTURE2D_LOD(t0, -(asint(r2.xy)), -(asint(r2.w)))")]
    public void ApplyIntegerModifiersAfterBitcast(string instruction, string expected)
    {
        string source = new ShaderHlsl(Pixel(instruction)).Emit("Example", "", 0);
        Assert.Contains(expected, source);
        Assert.DoesNotContain("asint(-(", source);
        Assert.DoesNotContain("asuint(-(", source);
    }

    [Fact]
    public void ApplyIntegerModifiersToAddressesStoresAndAtomicValues()
    {
        var program = Pixel("dcl_uav_raw u0", "dcl_uav_typed_texture2d u1, (int,int,int,int)",
            "atomic_iadd u0, abs(r1.x), -r2.x", "atomic_imax u0, r1.y, -abs(r2.y)",
            "store_uav_typed u1.xy, -r1.xyzw, abs(r2.xyzw)") with { Model = "cs_5_0" };
        string source = new ShaderHlsl(program).Emit("Example", "", 0);
        Assert.Contains("u0.InterlockedAdd((uint)(abs(asint(r1.x))), (uint)(-(asint(r2.x))));", source);
        Assert.Contains("u0.InterlockedMax(asuint(r1.y), -(abs(asint(r2.y))));", source);
        Assert.Contains("u1[(uint2)(-(asint(r1.xy)))].xy = abs(asint(r2.xy));", source);
    }

    [Fact]
    public void PreserveSignBitImmediateThroughDisassemblyAndLifting()
    {
        List<string> lines = [];
        ShaderDisassembly.Read(Words(0x50, 7, 0x05000036, 0x100012, 0, 0x4001, int.MinValue), lines);
        Assert.Equal("mov r0.x, l(0x80000000)", Assert.Single(lines));
        Assert.Contains("r0.x = asfloat(0x80000000u);", new ShaderHlsl(Pixel([.. lines])).Emit("Example", "", 0));
    }

    [Theory]
    [InlineData("-0")]
    [InlineData("-0.0")]
    public void RecoverSignBitFromLegacyNegativeZero(string token)
    {
        Write(Pixel($"and r0.x, r1.x, l({token})"));
        Assert.Contains("asuint(r1.x) & asuint(asfloat(0x80000000u))", Run("--all"));
    }

    [Fact]
    public void DecodeLiteralBitsAndAtomicOpcodesBeforeLifting()
    {
        List<string> lines = [];
        ShaderDisassembly.Read(Words(0x50050, 18, 0x05000036, 0x100012, 0, 0x4001, 0x3e5edc67,
            0x0300009d, 0x11e000, 0, 0x070000ad, 0x11e000, 0, 0x4001, 0, 0x4001, 1, 0x0100003e), lines);
        var program = Pixel([.. lines]) with { Model = "cs_5_0" };
        string source = new ShaderHlsl(program).Emit("Example", "", 0);
        Assert.Contains("r0.x = 0.21763764;", source);
        Assert.Contains("u0.InterlockedAdd(", source);
        Assert.Contains("asfloat(0x00000001u)", source);
    }

    [Fact]
    public void LiftComputeMemoryAndAtomicInstructions()
    {
        var compute = Pixel("dcl_thread_group 8, 8, 1", "dcl_resource_structured t0, 32", "dcl_uav_raw u1", "dcl_uav_structured u2, 16",
            "ld_structured r0.xy, vThreadID.x, l(0), t0.yxzw", "store_raw u1.xy, r1.x, r0.xyzw", "ld_raw r2.z, r1.x, u1.xyzw",
            "store_structured u2.x, r1.x, l(0), r2.z", "atomic_iadd u1, r1.x, r2.z", "imm_atomic_xor r3.x, u1, r1.y, r2.x", "ret") with
        {
            Model = "cs_5_0", Bindings = [new("_Input", "structured", 0, 1, 1), new("_Bytes", "uav_byte_address", 1, 1, 1),
                new("_Output", "uav_structured", 2, 1, 1)]
        };
        Write(compute);
        string source = Run("--all", "--stage", "cs");
        foreach (string expected in new[] { "[numthreads(8, 8, 1)]", "uint3 id_vThreadID : SV_DispatchThreadID", "uint data[8]", "StructuredBuffer<Element_t0> _Input",
            "RWByteAddressBuffer _Bytes", "RWStructuredBuffer<Element_u2> _Output", "_Bytes.Store(", "_Bytes.Load(", "_Input[", "_Output[",
            "_Bytes.InterlockedAdd(", "_Bytes.InterlockedXor(", "r3.x = asfloat(original);" }) Assert.Contains(expected, source);
        Assert.DoesNotContain("UNLIFTED", source);
    }

    [Theory]
    [InlineData("mov r0.yw, l(1, -0.21763764, 2, 0xFFFFFFFF)", "r0.yw = float2(-0.21763764, asfloat(0xFFFFFFFFu));")]
    [InlineData("ge r0.xy, r1.yxzw, r2.z", "asfloat((r1.yx >= r2.zz) ? 0xffffffffu : 0u)")]
    [InlineData("ishr r0.y, r1.xyzw, r2.w", "asint(r1.y) >> (asuint(r2.w) & 31u)")]
    [InlineData("imul null, r1.z, r0.xyzw, r1.x", "asuint(r0.z) * asuint(r1.x)")]
    [InlineData("sincos r0.x, r0.y, r0.xyzw", "result1 = cos(r0.y)")]
    [InlineData("deriv_rtx_fine_sat r0.xy, r1.zwxy", "saturate(ddx_fine(r1.zw))")]
    [InlineData("ubfe r1.y, r0.x, r1.z, r2.w", "dx_ubfe(asuint(r0.x), asuint(r1.z), asuint(r2.w))")]
    [InlineData("sample_l r1.z, r0.xyzw, t0.wzyx, s0, r0.w", "SAMPLE_TEXTURE2D_LOD(t0, s0, r0.xy, r0.w).y")]
    [InlineData("ld r1.xy, l(0, 0, 0, 0), t0.xyzw", "LOAD_TEXTURE2D(t0,")]
    [InlineData("sample_offset(1, -2, 0)_sat r1.xy, v0.xyzw, t2.wzyx, s0", "saturate(t2.Sample(s0, v0.xy, int2(1, -2)).wz)")]
    [InlineData("sample_c_lz r0.x, r1.xyzw, t0.x, s0, r2.z", "t0.SampleCmpLevelZero(s0, r1.xy, r2.z)")]
    [InlineData("discard_z r0.y", "if (asuint(r0.y) == 0) discard;")]
    [InlineData("mov r1.x, cb0[r0.y].x", "// UNLIFTED: mov r1.x, cb0[r0.y].x")]
    public void TranslateWithoutLosingMasksOrSigns(string instruction, string expected) =>
        Assert.Contains(expected, new ShaderHlsl(Pixel(instruction)).Emit("Example", "", 0));
}

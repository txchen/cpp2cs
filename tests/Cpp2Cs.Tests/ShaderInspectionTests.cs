using System.Text.Json;
using Cpp2Cs.Assets;
using Xunit;
using static Cpp2Cs.Tests.BinarySample;

namespace Cpp2Cs.Tests;

public sealed class ShaderInspectionTests
{
    static byte[] LiteralBlock(byte[] bytes) => [0xf0, 255, checked((byte)(bytes.Length - 270)), .. bytes];

    static byte[] Container(int model = 0x50, int flags = 3)
    {
        byte[] reflection = [.. Words(1, 60, 1, 84, 0x500, 0, 0), .. new byte[32],
            .. Words(172, 1, 116, 48, 0, 0), .. Words(194, 2, 5, 4, 0, 3, 1, 0),
            .. Words(189, 16, 16, flags, 156, 0, -1, 0, -1, 0), .. Words(0x30001, 0x40001, 0, 0),
            .. "UnityPerMaterial\0Tint\0Surface\0"u8];
        byte[] signature = [.. Words(1, 8, 32, 1, 0, 3, 2, 0x303), .. "TEXCOORD\0\0\0\0"u8];
        byte[] code = Words(model, 9, 0x05000036, 0x100012, 0, 0x4001, 0x3f800000, 0x010007fe, 0x0100003e);
        int input = 48 + 8 + reflection.Length, output = input + 8 + signature.Length, instructions = output + 8 + signature.Length;
        return [.. "DXBC"u8, .. new byte[16], .. Words(1, instructions + 8 + code.Length, 4, 48, input, output, instructions),
            .. "RDEF"u8, .. Words(reflection.Length), .. reflection, .. "ISGN"u8, .. Words(signature.Length), .. signature,
            .. "OSGN"u8, .. Words(signature.Length), .. signature, .. "SHEX"u8, .. Words(code.Length), .. code];
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void DecodeOnlyTheUsedBitInVariableFlags(int flags, bool used)
    {
        var program = Assert.Single(Dxbc.Read(Container(flags: flags), 0, false));
        Assert.Equal(used, program.Buffers[0].Variables[0].Used);
    }

    [Fact]
    public void MatchBlobDirectoryAcrossSegmentsAndKeepReflectionAuthoritative()
    {
        var parameters = ShaderParameters.Parse("""
            Shader:
              m_ParsedForm:
                m_NameIndices:
                - first: UnityPerMaterial
                  second: 0
                - first: _ExampleWind
                  second: 1
                progFragment:
                  m_SubPrograms:
                  - m_BlobIndex: 1
                    m_Parameters:
                      m_ConstantBuffers:
                      - m_NameIndex: 0
                        m_MatrixParams:
                        - {m_NameIndex: 1, m_Index: 16, m_RowCount: 3}
                      m_ConstantBufferBindings:
                      - {m_NameIndex: 0, m_Index: 2}
                  - m_BlobIndex: 0
                    m_TextureBindings:
                    - {m_Name: _ExampleWater, m_BindIndex: 3}
            """);
        Assert.NotNull(parameters);
        var reflected = Assert.Single(Dxbc.Read(Container(flags: 0), 1, false)) with { Offset = 100, Instructions = ["mov r0, cb2[1]"] };
        var first = new ShaderProgram(1, 100, "ps_5_0", [], [], [], [], ["mov r0, cb2[3].xyzw"]);
        var second = new ShaderProgram(1, 200, "ps_5_0", [], [], [], [], ["sample r0, v0, t3, s0"]);
        parameters.Apply(4, Words(2, 200, 40, 1, 100, 100, 1), []);
        parameters.Apply(4, new byte[240], [reflected, first, second]);
        Assert.False(Assert.Single(Assert.Single(reflected.Buffers).Variables).Used);
        Assert.Equal("Surface", Assert.Single(reflected.Bindings).Name);
        Assert.Equal(new ShaderVariable("_ExampleWind", 16, 48, "float3x4", true),
            Assert.Single(Assert.Single(first.Buffers).Variables));
        Assert.Empty(second.Buffers);
        Assert.True(Assert.Single(second.Bindings).Used);
    }

    [Fact]
    public void DistinguishPackedLanesAndRejectIndirectRegistersAndAmbiguousVariants()
    {
        var parameters = ShaderParameters.Parse("""
            Shader:
              m_ParsedForm:
                progVertex:
                  m_SubPrograms:
                  - m_BlobIndex: 0
                  - m_BlobIndex: 0
                  - m_BlobIndex: 1
                    m_TextureParams:
                    - {m_Name: _ExampleOther, m_Index: 2}
                  - m_BlobIndex: 1
                  m_CommonParameters:
                    m_ConstantBuffers:
                    - m_Name: UnityPerMaterial
                      m_VectorParams:
                      - {m_Name: _ExampleX, m_Index: 16, m_Dim: 1}
                      - {m_Name: _ExampleY, m_Index: 20, m_Dim: 1}
                      - {m_Name: _ExampleZ, m_Index: 32, m_Dim: 1}
                    m_ConstantBufferBindings:
                    - {m_Name: UnityPerMaterial, m_Index: 2}
            """);
        Assert.NotNull(parameters);
        ShaderProgram first = new(0, 0, "vs_5_0", [], [], [], [],
            ["mov r0.x, cb2[1].xyzw", "mov r1, cb2[2 + r0.y]", "mov r2, cb12[2]"]);
        ShaderProgram second = new(0, 4, "vs_5_0", [], [], [], [], ["sample r1, v0, t2, s0"]);
        parameters.Apply(4, "DXBCDXBC"u8, [first, second]);
        Assert.Equal([true, false, false], Assert.Single(first.Buffers).Variables.Select(v => v.Used));
        Assert.Empty(second.Bindings);
    }

    static void ApplyParameters(string yaml, ShaderProgram program)
    {
        var parameters = ShaderParameters.Parse(yaml);
        Assert.NotNull(parameters);
        parameters.Apply(4, "DXBC"u8, [program]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void DoNotSupplementPartialReflection(bool buffer, bool binding)
    {
        ShaderProgram program = new(0, 0, "vs_5_0", [], [], [], [], ["mov r0, cb2[0]"]);
        if (buffer) program.Buffers.Add(new("ExampleConstants", 16, []));
        if (binding) program.Bindings.Add(new("ExampleConstants", "cbuffer", 2, 1, 0));
        ApplyParameters("""
            Shader:
              m_ParsedForm:
                progVertex:
                  m_SubPrograms:
                  - m_BlobIndex: 0
                    m_ConstantBuffers:
                    - m_Name: UnityPerMaterial
                    m_ConstantBufferBindings:
                    - {m_Name: UnityPerMaterial, m_Index: 2}
                    m_TextureParams:
                    - {m_Name: _ExampleWater, m_Index: 0}
            """, program);
        Assert.Equal(buffer ? 1 : 0, program.Buffers.Count);
        Assert.Equal(binding ? 1 : 0, program.Bindings.Count);
    }

    [Fact]
    public void RejectReadsOfCollidingConstantBufferSlots()
    {
        ShaderProgram program = new(0, 0, "vs_5_0", [], [], [], [], ["mov r0, cb2[0]"]);
        ApplyParameters("""
            Shader:
              m_ParsedForm:
                progVertex:
                  m_SubPrograms:
                  - m_BlobIndex: 0
                    m_ConstantBufferBindings:
                    - {m_Name: AdditionalLights, m_Index: 2}
                  m_CommonParameters:
                    m_ConstantBuffers:
                    - m_Name: UnityPerMaterial
                      m_VectorParams:
                      - {m_Name: _ExampleWind, m_Index: 0, m_Dim: 4}
                    m_ConstantBufferBindings:
                    - {m_Name: UnityPerMaterial, m_Index: 2}
            """, program);
        Assert.False(Assert.Single(Assert.Single(program.Buffers).Variables).Used);
        Assert.Equal(2, program.Bindings.Count);
        Assert.All(program.Bindings, b => Assert.False(b.Used));
    }

    [Theory]
    [InlineData("dp2_sat r0.x, cb2[0].xyzw, r1.xyzw", false)]
    [InlineData("dp3_sat r0.x, cb2[0].xyzw, r1.xyzw", true)]
    [InlineData("frc r0.xy, cb2[0].xyzw", false)]
    [InlineData("deriv_rtx_coarse_sat r0.y, cb2[0].xzwy", true)]
    public void RespectPackedScalarReadMasks(string instruction, bool readsZ)
    {
        ShaderProgram program = new(0, 0, "vs_5_0", [], [], [], [], [instruction]);
        ApplyParameters("""
            Shader:
              m_ParsedForm:
                progVertex:
                  m_SubPrograms:
                  - m_BlobIndex: 0
                    m_ConstantBuffers:
                    - m_Name: UnityPerMaterial
                      m_VectorParams:
                      - {m_Name: _ExampleZ, m_Index: 8, m_Dim: 1}
                      - {m_Name: _ExampleW, m_Index: 12, m_Dim: 1}
                    m_ConstantBufferBindings:
                    - {m_Name: UnityPerMaterial, m_Index: 2}
            """, program);
        Assert.Equal([readsZ, false], Assert.Single(program.Buffers).Variables.Select(v => v.Used));
    }

    [Fact]
    public void InspectPackedTablesAndProgramsInsideUnityHeaders()
    {
        byte[] data = [.. Words(42), .. Container()];
        byte[] block = LiteralBlock(data);
        string yaml = $$"""
            Shader:
              m_Name: Example
              m_ParsedForm:
                m_SubShaders:
                - m_Passes:
                  - m_State:
                      zWrite:
                        val: 1
                      stencilOp:
                        comp: 4
                    m_Name: Base
                  m_Tags:
                    tags:
                      Queue: Geometry
                m_Name: Synthetic/Example
              platforms: 04000000
              offsets:
              - 02000000
              compressedLengths:
              - {{Convert.ToHexString(Words(block.Length))}}
              decompressedLengths: [{{data.Length}}]
              compressedBlob: 0000{{Convert.ToHexString(block)}}
              m_NonModifiableTextures:
                _Surface: {fileID: 12}
            """;
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, "Shaders")).FullName;
            string path = Path.Combine(dir, "Example.shader");
            File.WriteAllText(path, yaml);
            File.WriteAllText(path + ".meta", "guid: 11111111111111111111111111111111");
            string other = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "Nested")).FullName, "Copy.shader");
            File.Copy(path, other);
            File.Copy(path + ".meta", other + ".meta");
            File.WriteAllText(Path.Combine(dir, "Other.shader"), yaml.Replace("Example", "Other"));
            string report = Path.Combine(root, "report.json");
            Assert.Equal(0, Program.Main(["inspect-shaders", "--in", dir, "--shader", "example", "--disasm", "--out", report]));
            using var json = JsonDocument.Parse(File.ReadAllBytes(report));
            var shaders = json.RootElement.GetProperty("shaders");
            Assert.Equal(2, shaders.GetArrayLength());
            var shader = shaders[0];
            Assert.Equal(2, shader.GetProperty("warnings").GetArrayLength());
            Assert.Equal("_Surface", shader.GetProperty("nonModifiableTextures")[0].GetProperty("name").GetString());
            var sub = shader.GetProperty("subShaders")[0];
            Assert.Equal("Geometry", sub.GetProperty("tags").GetProperty("Queue").GetString());
            Assert.Equal("1", sub.GetProperty("passes")[0].GetProperty("state").GetProperty("zWrite").GetString());
            var program = shader.GetProperty("programs")[0];
            Assert.Equal(4, program.GetProperty("offset").GetInt32());
            Assert.Equal("ps_5_0", program.GetProperty("model").GetString());
            Assert.Equal("UnityPerMaterial", program.GetProperty("buffers")[0].GetProperty("name").GetString());
            var variable = program.GetProperty("buffers")[0].GetProperty("variables")[0];
            Assert.Equal("float4", variable.GetProperty("type").GetString());
            Assert.True(variable.GetProperty("used").GetBoolean());
            Assert.Equal(16, variable.GetProperty("offset").GetInt32());
            Assert.Equal(3, program.GetProperty("bindings")[0].GetProperty("bindPoint").GetInt32());
            Assert.Equal(3, program.GetProperty("inputs")[0].GetProperty("usedMask").GetInt32());
            Assert.Equal(2, program.GetProperty("inputs")[0].GetProperty("register").GetInt32());
            Assert.Equal("TEXCOORD", program.GetProperty("outputs")[0].GetProperty("name").GetString());
            Assert.Equal(["mov r0.x, l(1)", "0x010007FE", "ret"], program.GetProperty("instructions").EnumerateArray().Select(i => i.GetString()));
            string text = Path.Combine(root, "report.txt");
            Assert.Equal(0, Program.Main(["inspect-shaders", "--in", path, "--out", text]));
            Assert.Contains("float4 Tint", File.ReadAllText(text));
            Assert.DoesNotContain("mov r0", File.ReadAllText(text));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void InspectComputeKernelVariantsAndCompressedPrograms()
    {
        byte[] code = Container(0x50050);
        byte[] block = LiteralBlock(code);
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, "Shaders")).FullName;
            File.WriteAllText(Path.Combine(dir, "Clear.asset"), $$"""
                --- !u!72 &7200000
                ComputeShader:
                  m_Name: Clear
                  variants:
                  - targetRenderer: 2
                    kernels:
                    - serializedVersion: 3
                      name: Fill
                      uniqueVariants:
                      - serializedVersion: 2
                        textures:
                        - name: Surface
                        code: {{Convert.ToHexString(code)}}
                      - serializedVersion: 2
                        code: {{Convert.ToHexString(code)}}
                """);
            File.WriteAllText(Path.Combine(dir, "Update.compute"), $$"""
                --- !u!72 &7200000
                ComputeShader:
                  m_Name: Update
                  platforms: [2]
                  offsets: [0]
                  compressedLengths: [{{block.Length}}]
                  decompressedLengths: [{{code.Length}}]
                  compressedBlob: {{Convert.ToHexString(block)}}
                """);
            string report = Path.Combine(root, "report.txt");
            ShaderInspection.Run(dir, null, true, report);
            string text = File.ReadAllText(report);
            Assert.Contains("platform 2 kernel Fill variant 1", text);
            Assert.Equal(3, text.Split("cs_5_0").Length - 1);
            Assert.Contains("mov r0.x, l(1)", text);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void DecodeShaderModelFourSamplingAndFlowControl()
    {
        byte[] code = Words(0x40, 17, 0x02000068, 2, 0x0304001f, 0x10000a, 0,
            0x09000045, 0x1000f2, 1, 0x101e46, 0, 0x107e46, 3, 0x106000, 0, 0x01000015);
        byte[] data = [.. "DXBC"u8, .. new byte[16], .. Words(1, 44 + code.Length, 1, 36), .. "SHDR"u8, .. Words(code.Length), .. code];
        var program = Assert.Single(Dxbc.Read(data, 0, true));
        Assert.Equal("ps_4_0", program.Model);
        Assert.Equal(["dcl_temps 2", "if_nz r0.x", "sample r1.xyzw, v0.xyzw, t3.xyzw, s0", "endif"], program.Instructions);
    }

    [Fact]
    public void ReadWrappedTextureReferencesWithoutLeakingPairNames()
    {
        var textures = ShaderYaml.Textures("""
            ShaderImporter:
              nonModifiableTextures:
              - first: _Map
                second: {fileID: 2800000,
                  guid: 11111111111111111111111111111111,
                  type: 3}
              - ignored: {}
              - second: {fileID: 7}
            """);
        Assert.Equal([new ShaderTexture("_Map", "11111111111111111111111111111111", "2800000"),
            new ShaderTexture("second", "", "7")], textures);
    }

    [Fact]
    public void KeepPlatformRowsAndEightDigitDecimalLengths()
    {
        var (blocks, _) = ShaderYaml.Programs("""
            Shader:
              platforms: [4, 5]
              offsets:
              -
              - 00000000
              compressedLengths:
              -
              - 1
              decompressedLengths:
              -
              - 12345678
              compressedBlob: 00
            """);
        Assert.Equal(new ShaderBlock(5, 0, 1, 12345678), Assert.Single(blocks));
    }

    [Fact]
    public void RecoverDigitOnlyPackedWordsWhenDecimalSizesCannotFit()
    {
        var (blocks, _) = ShaderYaml.Programs("""
            Shader:
              platforms: 04000000
              offsets:
              - 00000000
              compressedLengths:
              - 12000000
              decompressedLengths:
              - 10000000
              compressedBlob: f00141414141414141414141414141414141
            """);
        Assert.Equal(new ShaderBlock(4, 0, 18, 16), Assert.Single(blocks));
    }

    [Fact]
    public void PreserveSaturationOnShaderModelFiveMath()
    {
        byte[] code = Words(0x50, 12, 0x05002081, 0x100012, 0, 0x10000a, 1,
            0x0500207a, 0x100012, 1, 0x10000a, 0);
        List<string> lines = [];
        ShaderDisassembly.Read(code, lines);
        Assert.Equal(["rcp_sat r0.x, r1.x", "deriv_rtx_coarse_sat r1.x, r0.x"], lines);
    }

    [Fact]
    public void DecodeOverlappingLz4Run()
    {
        byte[] block = [0x14, (byte)'A', 1, 0, 0x50, .. "BCDEF"u8];
        Assert.Equal("AAAAAAAAABCDEF"u8.ToArray(), SpriteBundle.DecodeLz4(block, 14));
    }

    [Fact]
    public void RejectTruncatedAndOutOfRangeShaderData()
    {
        var data = Container();
        Assert.Throws<InvalidDataException>(() => Dxbc.Read(data.AsSpan(0, data.Length - 1), 0, false));
        Words(data.Length).CopyTo(data, 32);
        Assert.Throws<InvalidDataException>(() => Dxbc.Read(data, 0, false));
        Assert.Throws<InvalidDataException>(() => SpriteBundle.DecodeLz4(new byte[] { 0, 1, 0 }, 4));
    }
}

using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Serialization;

namespace Cpp2Cs.Assets;

sealed record ShaderVariable(string Name, int Offset, int Size, string Type, bool Used = false);
sealed record ShaderBuffer(string Name, int Size, List<ShaderVariable> Variables);
sealed record ShaderBinding(string Name, string Kind, int BindPoint, int Count, int Dimension)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Used { get; init; }
}
sealed record ShaderSemantic(string Name, int Index, uint Register, int Mask, int? UsedMask)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ComponentType { get; init; }
}
sealed record ShaderProgram(int Block, int Offset, string Model, List<ShaderBuffer> Buffers, List<ShaderBinding> Bindings,
    List<ShaderSemantic> Inputs, List<ShaderSemantic> Outputs, List<string>? Instructions)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Keywords { get; init; }
}

static class Dxbc
{
    public static List<ShaderProgram> Read(ReadOnlySpan<byte> data, int block, bool disasm)
    {
        List<ShaderProgram> programs = [];
        int start = 0;
        while (start < data.Length)
        {
            int index = data[start..].IndexOf("DXBC"u8);
            if (index < 0) break;
            start += index;
            var header = data[start..];
            int size = Number(header, 24), count = Number(header, 28);
            var container = Slice(header, 0, size);
            var directory = Table(container, 32, count, 4);
            ShaderProgram program = new(block, start, "unknown", [], [], [], [], disasm ? [] : null);
            for (int i = 0; i < count; i++)
            {
                int offset = Number(directory, i * 4);
                var chunk = Slice(container, offset, 8);
                var body = Slice(container, offset + 8, Number(chunk, 4));
                switch (Encoding.ASCII.GetString(chunk[..4]))
                {
                    case "RDEF": Reflection(body, program); break;
                    case "ISGN": Signature(body, program.Inputs); break;
                    case "OSGN": Signature(body, program.Outputs); break;
                    case "SHDR": case "SHEX":
                        uint version = Word(body, 0);
                        string stage = (version >> 16) switch { 0 => "ps", 1 => "vs", 2 => "gs", 3 => "hs", 4 => "ds", 5 => "cs", _ => "unknown" };
                        program = program with { Model = $"{stage}_{(version >> 4) & 15}_{version & 15}" };
                        if (program.Instructions != null) ShaderDisassembly.Read(body, program.Instructions);
                        break;
                }
            }
            programs.Add(program);
            start += size;
        }
        return programs;
    }

    static void Reflection(ReadOnlySpan<byte> data, ShaderProgram program)
    {
        int version = (int)(Word(data, 16) & 0xffff);
        int bindingSize = version >= 0x501 ? 40 : 32;
        var bindings = Table(data, Number(data, 12), Number(data, 8), bindingSize);
        for (; !bindings.IsEmpty; bindings = bindings[bindingSize..])
        {
            string kind = Number(bindings, 4) switch
            {
                0 => "cbuffer", 1 => "tbuffer", 2 => "texture", 3 => "sampler", 4 => "uav",
                5 => "structured", 6 => "uav_structured", 7 => "byte_address", 8 => "uav_byte_address",
                9 => "uav_append", 10 => "uav_consume", 11 => "uav_counter", var value => $"resource{value}"
            };
            program.Bindings.Add(new(Name(data, bindings), kind, Number(bindings, 20), Number(bindings, 24), Number(bindings, 12)));
        }
        int stride = version >= 0x500 ? 40 : 24;
        var buffers = Table(data, Number(data, 4), Number(data, 0), 24);
        for (; !buffers.IsEmpty; buffers = buffers[24..])
        {
            ShaderBuffer buffer = new(Name(data, buffers), Number(buffers, 12), []);
            var variables = Table(data, Number(buffers, 8), Number(buffers, 4), stride);
            for (; !variables.IsEmpty; variables = variables[stride..])
            {
                var type = Slice(data, Number(variables, 16), 16);
                int rows = Short(type, 4), columns = Short(type, 6), elements = Short(type, 8);
                string scalar = Short(type, 2) switch
                {
                    0 => "void", 1 => "bool", 2 => "int", 3 => "float", 19 => "uint", 20 => "uint8",
                    39 => "double", 52 => "min8float", 53 => "min10float", 54 => "min16float",
                    55 => "min12int", 56 => "min16int", 57 => "min16uint", var value => $"type{value}"
                };
                string typeName = Short(type, 0) switch
                {
                    1 => $"{scalar}{columns}", 2 => $"row_major {scalar}{rows}x{columns}",
                    3 => $"column_major {scalar}{rows}x{columns}", 5 => "struct", _ => scalar
                };
                if (elements > 0) typeName += $"[{elements}]";
                int offset = Number(variables, 4), size = Number(variables, 8);
                if (offset > buffer.Size - size) throw new InvalidDataException("DXBC variable exceeds its buffer.");
                const uint D3D_SVF_USED = 2;
                bool used = (Word(variables, 12) & D3D_SVF_USED) != 0;
                buffer.Variables.Add(new(Name(data, variables), offset, size, typeName, used));
            }
            program.Buffers.Add(buffer);
        }
    }

    static void Signature(ReadOnlySpan<byte> data, List<ShaderSemantic> result)
    {
        var entries = Table(data, 8, Number(data, 0), 24);
        for (; !entries.IsEmpty; entries = entries[24..])
            result.Add(new(Name(data, entries), Number(entries, 4), Word(entries, 16), entries[20], entries[21])
            {
                ComponentType = Word(entries, 12) switch { 1 => "uint", 2 => "int", 3 => "float", _ => null }
            });
    }

    static string Name(ReadOnlySpan<byte> data, ReadOnlySpan<byte> record)
    {
        int offset = Number(record, 0);
        int end = offset >= data.Length ? -1 : data[offset..].IndexOf((byte)0);
        if (end < 0)
            throw new InvalidDataException("Invalid DXBC string.");
        return Encoding.UTF8.GetString(data.Slice(offset, end));
    }

    static ReadOnlySpan<byte> Table(ReadOnlySpan<byte> data, int offset, int count, int stride) =>
        Slice(data, offset, checked(count * stride));
    static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data, int offset, int size) =>
        offset <= data.Length - size ? data.Slice(offset, size) : throw new InvalidDataException("DXBC range exceeds its container or chunk.");
    static int Short(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    static uint Word(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(Slice(data, offset, 4));
    static int Number(ReadOnlySpan<byte> data, int offset) => checked((int)Word(data, offset));
}

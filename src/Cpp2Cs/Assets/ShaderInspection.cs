using System.Text.Json;

namespace Cpp2Cs.Assets;

static class ShaderInspection
{
    internal sealed record Shader(string Path, string Name, string Guid, List<SubShader> SubShaders, ShaderTexture[] NonModifiableTextures,
        List<ShaderBlock> Blocks, List<ShaderProgram> Programs, List<string> Warnings);

    static bool ShaderFile(string path)
    {
        if (path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".compute", StringComparison.OrdinalIgnoreCase))
            return File.Exists(path);
        if (!path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return false;
        using var reader = File.OpenText(path);
        Span<char> header = stackalloc char[256];
        ReadOnlySpan<char> prefix = header[..reader.ReadBlock(header)];
        return prefix.Contains("--- !u!48 ", StringComparison.Ordinal) || prefix.Contains("--- !u!72 ", StringComparison.Ordinal) ||
            prefix.StartsWith("ComputeShader:");
    }

    public static int Run(string input, string? filter, bool disasm, string? output)
    {
        input = AssetPaths.Resolve(input);
        bool directory = Directory.Exists(input);
        string root = directory ? input : Path.GetDirectoryName(input)!;
        string[] files = directory ? [.. AssetPaths.Entries(root).Where(ShaderFile).Order(StringComparer.Ordinal)] : [input];
        List<Shader> shaders = [];
        foreach (string path in files)
        {
            string text = File.ReadAllText(path);
            bool compute = text.StartsWith("ComputeShader:", StringComparison.Ordinal) || text.Contains("\nComputeShader:", StringComparison.Ordinal);
            if (!compute && !text.Contains("compressedBlob:", StringComparison.Ordinal) && !text.Contains("m_ParsedForm:", StringComparison.Ordinal)) continue;
            string name = ShaderYaml.Name(text);
            if (filter != null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            if (new FileInfo(path + ".meta").LinkTarget != null) throw new InvalidDataException("Use a shader metadata file without links.");
            string meta = File.Exists(path + ".meta") ? File.ReadAllText(path + ".meta") : "";
            List<ShaderBlock> blocks = [];
            List<ShaderProgram> programs = [];
            var parameters = compute ? null : ShaderParameters.Parse(text);
            foreach (var (block, code) in ShaderYaml.DecodedBlocks(text, compute))
            {
                var decoded = Dxbc.Read(code.Span, blocks.Count, disasm);
                parameters?.Apply(block.Platform, code.Span, decoded);
                programs.AddRange(decoded);
                blocks.Add(block);
            }
            shaders.Add(new(Path.GetRelativePath(root, path), name, ShaderYaml.Guid(meta), compute ? [] : ShaderYaml.SubShaders(text),
                [.. ShaderYaml.Textures(text).Concat(ShaderYaml.Textures(meta)).Distinct()], blocks, programs, []));
        }
        if (shaders.Count == 0) throw new InvalidDataException("No matching serialized shader YAML found.");
        foreach (var group in shaders.Where(s => s.Name.Length > 0).GroupBy(s => s.Name).Where(g => g.Count() > 1))
            foreach (var shader in group) shader.Warnings.Add("Duplicate shader name.");
        foreach (var group in shaders.Where(s => s.Guid.Length > 0).GroupBy(s => s.Guid).Where(g => g.Count() > 1))
            foreach (var shader in group) shader.Warnings.Add("Duplicate shader GUID.");
        if (output == null) Print(shaders, Console.Out);
        else
        {
            output = AssetPaths.Resolve(output);
            if (AssetPaths.Contains(input, output) || AssetPaths.Contains(input + ".meta", output))
                throw new InvalidDataException("Write the report outside the shader input.");
            using var file = File.Create(output);
            if (output.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                JsonSerializer.Serialize(file, new { shaders }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });
            else
            {
                using var writer = new StreamWriter(file);
                Print(shaders, writer);
            }
        }
        return 0;
    }

    static void Print(List<Shader> shaders, TextWriter writer)
    {
        static string Properties(Dictionary<string, string> fields) => string.Join(' ', fields.Select(p => $"{p.Key}={p.Value}"));
        foreach (var shader in shaders)
        {
            writer.WriteLine($"Shader {shader.Name} ({shader.Path}) GUID {shader.Guid}");
            foreach (string warning in shader.Warnings) writer.WriteLine($"  Warning: {warning}");
            foreach (var texture in shader.NonModifiableTextures) writer.WriteLine($"  Non-modifiable texture {texture.Name} {texture.Guid}:{texture.FileId}");
            foreach (var sub in shader.SubShaders)
            {
                writer.WriteLine($"  SubShader {Properties(sub.Tags)}");
                foreach (var pass in sub.Passes)
                {
                    writer.WriteLine($"    Pass {pass.Name} {Properties(pass.Tags)}");
                    foreach (var (key, value) in pass.State) writer.WriteLine($"      {key}: {value}");
                }
            }
            foreach (var (i, block) in shader.Blocks.Index())
            {
                string kernel = block.Kernel == null ? "" : $" kernel {block.Kernel} variant {block.Variant}";
                writer.WriteLine($"  Block {i} platform {block.Platform}{kernel} at {block.Offset}: {block.CompressedLength} -> {block.DecompressedLength} bytes");
            }
            writer.WriteLine($"  DXBC programs: {shader.Programs.Count}");
            foreach (var program in shader.Programs)
            {
                writer.WriteLine($"    {program.Model} block {program.Block} +{program.Offset}");
                foreach (var buffer in program.Buffers)
                {
                    writer.WriteLine($"      cbuffer {buffer.Name} ({buffer.Size} bytes)");
                    foreach (var variable in buffer.Variables) writer.WriteLine($"        +{variable.Offset}: {variable.Type} {variable.Name} ({variable.Size} bytes, used={variable.Used})");
                }
                foreach (var binding in program.Bindings) writer.WriteLine($"      {binding.Kind} {binding.Name} slot {binding.BindPoint} count {binding.Count} dimension {binding.Dimension}{(binding.Used is bool used ? $" used={used}" : "")}");
                void Signature(string label, List<ShaderSemantic> values)
                {
                    foreach (var v in values) writer.WriteLine($"      {label} {v.Name}{v.Index} register {v.Register} mask 0x{v.Mask:X} usedMask 0x{v.UsedMask:X}");
                }
                Signature("in", program.Inputs);
                Signature("out", program.Outputs);
                if (program.Instructions != null)
                    foreach (string line in program.Instructions) writer.WriteLine($"      {line}");
            }
        }
    }
}

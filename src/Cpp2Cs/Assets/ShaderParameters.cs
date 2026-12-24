using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed class ShaderParameters
{
    sealed record Field(string Key, string Value)
    {
        public readonly List<Field> Children = [];
        public string Get(string key) => Children.FirstOrDefault(f => f.Key == key)?.Value ?? "";
        public int Number(string key, int fallback = -1) => int.TryParse(Get(key), out int n) ? n : fallback;
        public IEnumerable<Field> Items(string key) => Children.Where(f => f.Key == key).SelectMany(f => f.Children);
    }

    sealed record Layout(List<ShaderBuffer> Buffers, List<ShaderBinding> Bindings);
    sealed record Variant(string Stage, Layout Common, Layout Local, string[]? Keywords);
    string[] keywordNames = [];
    readonly Dictionary<int, List<Variant>> variants = [];
    readonly Dictionary<int, List<(int Start, int Length, int Blob)>> segments = [];
    int platform = -1, segment;

    public static ShaderParameters? Parse(string text)
    {
        if (!text.Contains("m_SubPrograms:") && !text.Contains("m_PlayerSubPrograms:")) return null;
        ShaderParameters result = new();
        Field root = new("", "");
        Stack<(int Indent, Field Field)> parents = new();
        parents.Push((-1, root));
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            var entry = line.TrimStart();
            int indent = line.Length - entry.Length;
            if (indent == 2 && (entry.StartsWith("platforms:") || entry.StartsWith("compressedBlob:"))) break;
            if (entry.IsEmpty || entry[0] == '#') continue;
            bool item = entry.StartsWith("- ") || entry.TrimEnd() is "-";
            while (parents.Peek().Indent > indent || parents.Peek().Indent == indent && !item) parents.Pop();
            while (item)
            {
                Field row = new("", "");
                parents.Peek().Field.Children.Add(row);
                parents.Push((indent + 1, row));
                indent += 2;
                entry = entry[1..].TrimStart();
                item = entry.StartsWith("- ");
            }
            if (entry.StartsWith("{") && entry.TrimEnd().EndsWith("}"))
            {
                AddPairs(parents.Peek().Field, entry.ToString());
                continue;
            }
            int colon = entry.IndexOf(':');
            if (colon < 0)
            {
                if (parents.Peek().Field.Key == "" && !entry.IsEmpty)
                    parents.Peek().Field.Children.Add(new("", Scalar(entry)));
                continue;
            }
            Field field = new(Scalar(entry[..colon]), Scalar(entry[(colon + 1)..]));
            parents.Peek().Field.Children.Add(field);
            if (field.Value.Length == 0)
                parents.Push((indent, field));
            else if (field.Key == "m_NameIndices") AddPairs(field, field.Value);
        }
        var shader = root.Children.FirstOrDefault(f => f.Key == "Shader") ?? root;
        var form = shader.Children.FirstOrDefault(f => f.Key == "m_ParsedForm") ?? shader;
        result.keywordNames = Values(form, "m_KeywordNames");
        var names = result.ReadScope(form, []);
        foreach (var sub in form.Items("m_SubShaders"))
        {
            var subNames = result.ReadScope(sub, new(names));
            foreach (var pass in sub.Items("m_Passes")) result.ReadScope(pass, new(subNames));
        }
        return result;
    }

    static string Scalar(ReadOnlySpan<char> value) => value.Trim().ToString().Trim('\'', '"');

    static string[] Values(Field field, string key)
    {
        string value = field.Get(key);
        if (value.StartsWith('[') && value.EndsWith(']'))
            return [.. value[1..^1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(s => Scalar(s))];
        return [.. field.Items(key).SelectMany(item => item.Children).Select(f => f.Value)];
    }

    string[]? Keywords(Field row)
    {
        string[] names = Values(row, "m_Keywords");
        if (names.Length != 0) return names;
        string packed = row.Get("m_KeywordIndices");
        if (packed.Length == 0 && !row.Items("m_KeywordIndices").Any())
            return row.Children.Any(f => (f.Key is "m_Keywords" or "m_KeywordIndices") && (f.Value is "" or "[]")) ? [] : null;
        List<int> indices = [];
        if (packed.Length > 0 && packed.Length % 4 == 0 && packed.All(char.IsAsciiHexDigit))
        {
            byte[] bytes = Convert.FromHexString(packed);
            for (int i = 0; i < bytes.Length; i += 2) indices.Add(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i)));
        }
        else foreach (string item in Values(row, "m_KeywordIndices"))
        {
            if (!int.TryParse(item, out int index)) return null;
            indices.Add(index);
        }
        if (indices.Count == 0 && packed != "[]") return null;
        return indices.All(i => i >= 0 && i < keywordNames.Length) ? [.. indices.Select(i => keywordNames[i])] : null;
    }

    static void AddPairs(Field parent, string map)
    {
        foreach (string pair in map.Trim().Trim('{', '}').Split(','))
        {
            int colon = pair.IndexOf(':');
            if (colon >= 0) parent.Children.Add(new(Scalar(pair.AsSpan(0, colon)), Scalar(pair.AsSpan(colon + 1))));
        }
    }

    Dictionary<int, string> ReadScope(Field scope, Dictionary<int, string> names)
    {
        foreach (var row in scope.Items("m_NameIndices"))
        {
            var field = row.Key == "" && row.Children.Count == 1 ? row.Children[0] : row;
            string key = field.Key == "" ? field.Get("first") : field.Key;
            string value = field.Key == "" ? field.Get("second") : field.Value;
            if (int.TryParse(value, out int index) && index >= 0) names[index] = key;
            else if (int.TryParse(key, out index) && index >= 0) names[index] = value;
        }
        foreach (var group in scope.Children.Prepend(scope))
        {
            if (!group.Children.Any(f => f.Key is "m_SubPrograms" or "m_PlayerSubPrograms")) continue;
            string stage = group.Key switch
            {
                "progVertex" => "vs", "progFragment" => "ps", "progGeometry" => "gs",
                "progHull" => "hs", "progDomain" => "ds", _ => ""
            };
            var common = ReadLayout(group.Children.Where(f => f.Key == "m_CommonParameters"), names);
            var player = group.Items("m_PlayerSubPrograms").SelectMany(row => row.Children.Any(f => f.Key == "")
                ? row.Children : [row]);
            foreach (var row in group.Items("m_SubPrograms").Concat(player))
            {
                int gpu = row.Number("m_GpuProgramType");
                if (gpu > 0 && gpu is not (>= 13 and <= 22)) continue;
                string model = gpu switch
                {
                    13 or 15 or 16 => "vs", 14 or 17 or 18 => "ps", 19 or 20 => "gs", 21 => "hs", 22 => "ds", _ => stage
                };
                int blob = row.Number("m_BlobIndex");
                if (!variants.TryGetValue(blob, out var list)) variants[blob] = list = [];
                var local = ReadLayout(row.Children.Where(f => f.Key is "m_Parameters" or "m_Bindings").Prepend(row), names);
                list.Add(new(model, common, local, Keywords(row)));
            }
        }
        return names;
    }

    static Layout ReadLayout(IEnumerable<Field> fields, Dictionary<int, string> names)
    {
        string Name(Field field) => names.GetValueOrDefault(field.Number("m_NameIndex"), field.Get("m_Name"));
        Layout layout = new([], []);
        foreach (var field in fields)
        {
            foreach (var cb in field.Items("m_ConstantBuffers"))
            {
                string name = Name(cb);
                if (name.Length == 0) continue;
                List<ShaderVariable> variables = [];
                foreach (var table in cb.Children.Where(t => t.Key is "m_VectorParams" or "m_MatrixParams"))
                foreach (var parameter in table.Children)
                {
                    string variable = Name(parameter);
                    bool matrix = table.Key == "m_MatrixParams";
                    int offset = parameter.Number("m_Index"), count = parameter.Number("m_ArraySize", 0);
                    int dim = matrix ? parameter.Number("m_RowCount", 4) : parameter.Number("m_Dim", 1);
                    if (variable.Length == 0 || offset < 0 || count < 0 || dim is < 1 or > 4) continue;
                    int width = matrix ? dim * 16 : dim * 4;
                    long size = width + Math.Max(0L, count - 1L) * (matrix ? width : 16);
                    if (offset + size > int.MaxValue) continue;
                    string type = parameter.Number("m_Type") switch { 1 => "int", 2 => "bool", 3 => "half", 4 => "short", 5 => "uint", _ => "float" };
                    if (matrix) type += $"{dim}x4";
                    else if (dim > 1) type += dim;
                    if (count > 0) type += $"[{count}]";
                    variables.Add(new(variable, offset, (int)size, type));
                }
                layout.Buffers.Add(new(name, cb.Number("m_Size", variables.Select(v => v.Offset + v.Size).DefaultIfEmpty().Max()), variables));
            }
            foreach (var table in field.Children)
            {
                string? kind = table.Key switch
                {
                    "m_ConstantBufferBindings" => "cbuffer", "m_TextureParams" or "m_TextureBindings" => "texture",
                    "m_BufferParams" or "m_BufferBindings" => "structured", "m_UAVParams" or "m_UAVBindings" => "uav", _ => null
                };
                if (kind == null) continue;
                foreach (var row in table.Children)
                {
                    string name = Name(row);
                    int slot = row.Number("m_BindIndex", row.Number("m_Index"));
                    if (slot < 0 || name.Length == 0) continue;
                    layout.Bindings.Add(new(name, kind, slot, Math.Max(1, row.Number("m_ArraySize")), row.Number("m_Dim", 0)));
                    int sampler = row.Number("m_SamplerIndex");
                    if (kind == "texture" && sampler is >= 0 and < 16)
                        layout.Bindings.Add(new("sampler" + name, "sampler", sampler, 1, 0));
                }
            }
        }
        return layout;
    }

    public void Apply(int target, ReadOnlySpan<byte> data, List<ShaderProgram> programs)
    {
        if (platform != target)
        {
            platform = target;
            segment = 0;
            segments.Clear();
            // Unity 2019.3 and later put the directory for all segments in segment zero.
            int count = data.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(data) : 0;
            if (count > 0 && count <= (data.Length - 4) / 12)
                for (int i = 0; i < count; i++)
                {
                    var entry = data[(4 + i * 12)..];
                    int part = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
                    if (!segments.TryGetValue(part, out var list)) segments[part] = list = [];
                    list.Add((BinaryPrimitives.ReadInt32LittleEndian(entry), BinaryPrimitives.ReadInt32LittleEndian(entry[4..]), i));
                }
        }
        var ranges = segments.GetValueOrDefault(segment++);
        int next = 0;
        ranges?.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int ordinal = 0; ordinal < programs.Count; ordinal++)
        {
            var program = programs[ordinal];
            int blob = ordinal;
            if (ranges != null)
            {
                while (next < ranges.Count && ranges[next].Start <= program.Offset) next++;
                if (next == 0) continue;
                var range = ranges[next - 1];
                if (range.Start < 0 || range.Length > data.Length - range.Start || program.Offset - range.Start >= range.Length) continue;
                blob = range.Blob;
            }
            else if (segments.Count != 0 || !data.StartsWith("DXBC"u8) && programs.Count != 1) continue;
            if (!variants.TryGetValue(blob, out var choices) && (programs.Count != 1 || !variants.TryGetValue(-1, out choices))) continue;
            string stage = program.Model.Split('_')[0];
            var candidates = choices.Where(c => c.Stage == "" || c.Stage == stage).ToArray();
            if (candidates.Length == 0) continue;
            var variant = candidates[0];
            if (variant.Keywords != null && candidates.All(c => c.Keywords?.SequenceEqual(variant.Keywords) == true))
                programs[ordinal] = program = program with { Keywords = variant.Keywords };
            if (candidates.Skip(1).All(c => Same(c.Common, variant.Common) && Same(c.Local, variant.Local)))
                Recover(program, variant);
        }
    }

    static bool Same(Layout a, Layout b) => a == b ||
        a.Bindings.SequenceEqual(b.Bindings) && a.Buffers.Count == b.Buffers.Count &&
        a.Buffers.Zip(b.Buffers).All(pair => pair.First.Name == pair.Second.Name && pair.First.Size == pair.Second.Size &&
            pair.First.Variables.SequenceEqual(pair.Second.Variables));

    static readonly Regex Constant = new(@"\bcb(\d+)\[(\d+)\](?:\.([xyzw]+))?");
    static readonly Regex BufferLoad = new(@"^ld_(?:raw|structured)\s+.*?\bt(\d+)\b");

    static readonly Regex ComponentWrite = new(
        @"^(?:mov|movc|add|mul|mad|div|min|max|and|or|xor|not|ftoi|ftou|itof|utof|eq|ne|lt|ge|rcp|rsq|sqrt|" +
        @"frc|exp|log|round_(?:ne|ni|pi|z)|iadd|imad|imax|imin|ineg|ishl|ishr|ushr|umad|umax|umin|ieq|ine|ige|ilt|uge|ult|" +
        @"deriv_rt[xy](?:_coarse|_fine)?|f32tof16|f16tof32)(?:_sat)? \w+\.([xyzw]+),");

    static int ReadMask(string line, string swizzle)
    {
        if (swizzle.Length == 0) return 15;
        const string lanes = "xyzw";
        int mask = 0;
        if (swizzle.Length == 4 && ComponentWrite.Match(line) is { Success: true } write)
        {
            foreach (char dest in write.Groups[1].Value)
                mask |= 1 << lanes.IndexOf(swizzle[lanes.IndexOf(dest)]);
            return mask;
        }
        int count = line.StartsWith("dp2 ") || line.StartsWith("dp2_sat ") ? 2 :
            line.StartsWith("dp3 ") || line.StartsWith("dp3_sat ") ? 3 : 4;
        foreach (char lane in swizzle.AsSpan(0, Math.Min(count, swizzle.Length))) mask |= 1 << lanes.IndexOf(lane);
        return mask;
    }

    static void Recover(ShaderProgram program, Variant variant)
    {
        if (program.Buffers.Count > 0 || program.Bindings.Count > 0) return;
        var bindings = variant.Common.Bindings.Concat(variant.Local.Bindings).Distinct().ToArray();
        Dictionary<(int Slot, int Register), int> reads = [];
        HashSet<int> textures = [], buffers = [];
        foreach (string line in program.Instructions ?? [])
        {
            if (line.StartsWith("dcl_", StringComparison.Ordinal)) continue;
            foreach (Match match in Constant.Matches(line))
            {
                if (!int.TryParse(match.Groups[1].Value, out int slot) || !int.TryParse(match.Groups[2].Value, out int reg)) continue;
                int mask = ReadMask(line, match.Groups[3].Value);
                reads[(slot, reg)] = reads.GetValueOrDefault((slot, reg)) | mask;
            }
            if (int.TryParse(ShaderDisassembly.TextureRead.Match(line).Groups[1].Value, out int texture))
            {
                textures.Add(texture);
                if (line.StartsWith("ld ", StringComparison.Ordinal)) buffers.Add(texture);
            }
            if (int.TryParse(BufferLoad.Match(line).Groups[1].Value, out int buffer)) buffers.Add(buffer);
        }
        bool Ambiguous(int slot, string name) =>
            bindings.Any(b => b.Kind == "cbuffer" && b.BindPoint == slot && b.Name != name);

        foreach (var group in variant.Common.Buffers.Concat(variant.Local.Buffers).GroupBy(b => b.Name))
        {
            int[] slots = [.. bindings.Where(b => b.Kind == "cbuffer" && b.Name == group.Key).Select(b => b.BindPoint).Distinct()];
            bool Used(ShaderVariable v)
            {
                if (slots is not [var slot] || Ambiguous(slot, group.Key)) return false;
                int first = v.Offset / 16, last = (v.Offset + v.Size - 1) / 16;
                if (first != last) return reads.Keys.Any(k => k.Slot == slot && k.Register >= first && k.Register <= last);
                int mask = ((1 << (v.Size / 4)) - 1) << (v.Offset % 16 / 4);
                return (reads.GetValueOrDefault((slot, first)) & mask) != 0;
            }
            program.Buffers.Add(new(group.Key, group.Max(b => b.Size), [.. group.SelectMany(b => b.Variables).Distinct()
                .Select(v => v with { Used = Used(v) })]));
        }
        foreach (var binding in bindings)
        {
            if (binding.Kind is "sampler" or "uav")
            {
                program.Bindings.Add(binding);
                continue;
            }
            if (binding.Kind == "cbuffer")
            {
                bool ambiguous = Ambiguous(binding.BindPoint, binding.Name);
                program.Bindings.Add(binding with { Used = !ambiguous && reads.Keys.Any(k => k.Slot == binding.BindPoint) });
                continue;
            }
            var slots = binding.Kind == "texture" ? textures : buffers;
            bool used = slots.Any(slot => slot >= binding.BindPoint && slot - binding.BindPoint < binding.Count);
            program.Bindings.Add(binding with { Used = used });
        }
    }
}

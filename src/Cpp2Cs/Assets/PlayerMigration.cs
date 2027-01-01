namespace Cpp2Cs.Assets;

sealed partial class PlayerData
{
    internal readonly record struct Target(string File, long Id);
    internal sealed record Pipeline(string Name, bool Hdr, int DefaultRenderer, Target[] Renderers);
    internal sealed record Tier(string Name, Target Pipeline);
    internal sealed record Quality(string Platform, int Current, Tier[] Tiers);
    sealed record NamedAsset(Target Key, Target Script, string Name, float[]? Face, Pipeline? Pipeline);

    internal static readonly string[] Metrics = ["m_PointSize", "m_Scale", "m_LineHeight", "m_AscentLine",
        "m_CapLine", "m_MeanLine", "m_Baseline", "m_DescentLine"];
    internal Dictionary<(string Assembly, string Class, string Namespace), int?> Orders { get; } = [];
    internal Dictionary<string, float[]?> Faces { get; } = [];
    internal Dictionary<Target, Pipeline> Pipelines { get; } = [];
    internal Dictionary<Target, (string Name, string Class)> Renderers { get; } = [];
    internal List<Quality> Qualities { get; } = [];
    internal Dictionary<string, Dictionary<string, Target>?> Materials { get; } = [];
    internal Dictionary<Target, string> TextureNames { get; } = [];
    readonly List<NamedAsset> namedAssets = [];

    readonly Dictionary<Target, int> scriptOrders = [];
    readonly HashSet<Target> registeredScripts = [];

    void ReadMonoManager(SpriteReader reader, string source, string?[] files, string version)
    {
        if (!version.StartsWith("2020.3.", StringComparison.Ordinal)) return;
        reader.Array(32); // Script identifiers and property hashes.
        reader.Array(20); // Assembly identifiers and flags.
        int count = reader.Count(12);
        if (reader.Left != count * 12) return;
        var scripts = new HashSet<Target>();
        for (int i = 0; i < count; i++) scripts.Add(Pointer(reader, source, files));
        registeredScripts.UnionWith(scripts);
    }

    static Target Pointer(SpriteReader reader, string source, string?[] files)
    {
        int file = reader.Int();
        long id = reader.Long();
        if (file == 0) return new(source, id);
        if (file > 0 && file <= files.Length && files[file - 1] is string owner) return new(owner, id);
        throw new InvalidDataException("Invalid external file index.");
    }

    void ReadQuality(SpriteReader reader, string source, string?[] files, string version, int platform, TypeTreeNode[]? nodes)
    {
        var fields = nodes?.FirstOrDefault(n => n.Name == "m_QualitySettings").Children;
        if (fields == null && !version.StartsWith("2020.3.", StringComparison.Ordinal)) return;
        if (fields != null && (nodes is not [{ Name: "m_CurrentQuality" }, { Name: "m_QualitySettings" }, ..] ||
            fields is not [{ Name: "name", Type: "string" }, ..])) return;
        string? target = platform switch
        {
            2 or 5 or 19 or 24 => "Standalone", 9 => "iPhone", 13 => "Android", 20 => "WebGL", _ => null
        };
        int current = reader.Int(), count = reader.Count(16);
        if (target == null || count > 256 || (uint)current >= count) return;
        var tiers = new Tier[count];
        for (int i = 0; i < tiers.Length; i++)
        {
            string name = ReadString(reader);
            if (name.Length == 0) return;
            if (fields == null)
            {
                // Unity 2020.3 player QualitySetting: pixelLightCount through resolutionScalingFixedDPIFactor.
                reader.Take(120);
                tiers[i] = new(name, Pointer(reader, source, files));
                continue;
            }
            foreach (var field in fields.Skip(1))
            {
                if (field.Name == "customRenderPipeline" && field.Type.StartsWith("PPtr<", StringComparison.Ordinal))
                    tiers[i] = new(name, Pointer(reader, source, files));
                else if (field.Size > 0) reader.Take(field.Size);
                else if (field.Type == "string") reader.String();
                else return;
                if ((field.MetaFlag & 0x4000) != 0) reader.Align();
            }
            if (tiers[i] == null) return;
        }
        if (reader.Int() == 0 && reader.Left == 0) Qualities.Add(new(target, current, tiers));
    }

    void ReadMigrationAsset(SpriteReader r, string source, long id, string?[] files, string version, TypeTreeNode[]? nodes)
    {
        if (r.Int() != 0 || r.Long() != 0) return;
        r.Take(4);
        var script = Pointer(r, source, files);
        string name = ReadString(r);
        if (name.Length == 0 || script.Id == 0) return;
        float[]? face = null;
        Pipeline? pipeline = null;
        try
        {
            if (nodes != null)
            {
                int index = -1;
                Target[]? slots = null;
                foreach (var node in nodes)
                {
                    if (node.Name == "m_FaceInfo" && node.Children != null)
                    {
                        face = ReadFace(r, node.Children);
                        break;
                    }
                    if (node.Name == "m_RendererDataList")
                        slots = ReadSlots(r, source, files);
                    else if (node.Name == "m_DefaultRendererIndex" && node.Type == "int")
                        index = r.Int();
                    else if (node.Name == "m_SupportsHDR" && node.Type == "bool")
                    {
                        if (slots != null && (uint)index < slots.Length && r.Byte() is <= 1 and var hdr)
                            pipeline = new(name, hdr == 1, index, slots);
                        break;
                    }
                    else if (!TryReadFieldValue(r, node, out _)) break;
                    if ((node.MetaFlag & 0x4000) != 0) r.Align();
                }
            }
            else if (version.StartsWith("2020.3.", StringComparison.Ordinal))
            {
                int first = r.Int();
                if (first == 6)
                {
                    // URP asset version 6: previous version, renderer type and deprecated renderer pointer.
                    r.Take(20);
                    var slots = ReadSlots(r, source, files);
                    int index = r.Int();
                    r.Take(12); // Depth/opaque flags, downsampling and terrain holes.
                    if ((uint)index < slots.Length && r.Byte() is <= 1 and var hdr)
                        pipeline = new(name, hdr == 1, index, slots);
                }
                else
                {
                    r.Take(16); // TMP material pointer and material hash.
                    if (ReadString(r) == "1.1.0")
                    {
                        r.String();
                        r.Take(24); // Offset, source font pointer, population mode and face index.
                        r.String();
                        r.String();
                        int pointSize = r.Int();
                        face = [pointSize, .. r.Values(7)];
                    }
                }
            }
        }
        catch (InvalidDataException) { }
        namedAssets.Add(new(new(source, id), script, name, face, pipeline));
    }

    static Target[] ReadSlots(SpriteReader r, string source, string?[] files)
    {
        int count = r.Count(12);
        if (count > 256) throw new InvalidDataException("Invalid renderer count.");
        var slots = new Target[count];
        for (int i = 0; i < count; i++) slots[i] = Pointer(r, source, files);
        return slots;
    }

    float[]? ReadFace(SpriteReader reader, TypeTreeNode[] fields)
    {
        float[] result = new float[Metrics.Length];
        int seen = 0;
        foreach (var node in fields)
        {
            int i = Array.IndexOf(Metrics, node.Name);
            if (i >= 0)
            {
                if ((seen & (1 << i)) != 0) return null;
                if (node.Type == "float") result[i] = reader.Values(1)[0];
                else if (node.Type is "int" or "SInt32") result[i] = reader.Int();
                else return null;
                seen |= 1 << i;
                if (seen == (1 << Metrics.Length) - 1) return result;
            }
            else if (!TryReadFieldValue(reader, node, out _)) break;
            if ((node.MetaFlag & 0x4000) != 0) reader.Align();
        }
        return null;
    }

    void ResolveMigrationAssets()
    {
        if (auditIds == null) return;
        foreach (var (target, order) in scriptOrders)
        {
            if (registeredScripts.Count != 0 && !registeredScripts.Contains(target)) continue;
            var script = monoScripts[(target.File, target.Id)];
            if (!Orders.TryAdd(script, order) && Orders[script] != order) Orders[script] = null;
        }
        scriptOrders.Clear();
        registeredScripts.Clear();
        foreach (var asset in namedAssets)
        {
            if (!monoScripts.TryGetValue((asset.Script.File, asset.Script.Id), out var script)) continue;
            if (script is ("Unity.TextMeshPro", "TMP_FontAsset", "TMPro"))
            {
                if (!Faces.TryAdd(asset.Name, asset.Face)) Faces[asset.Name] = null;
            }
            else if (script.Assembly == "Unity.RenderPipelines.Universal.Runtime" &&
                script.Namespace is "UnityEngine.Rendering.Universal" or "UnityEngine.Experimental.Rendering.Universal")
            {
                if (script.ClassName == "UniversalRenderPipelineAsset" && asset.Pipeline != null)
                    Pipelines[asset.Key] = asset.Pipeline;
                else if (script.ClassName is "Renderer2DData" or "ForwardRendererData" or "UniversalRendererData")
                    Renderers[asset.Key] = (asset.Name, script.ClassName);
            }
        }
        namedAssets.Clear();
        foreach (var texture in Textures)
            if (texture.Name.Length != 0) TextureNames[new(texture.SourceFile, texture.PathId)] = texture.Name;
    }

    void ReadMaterial(SpriteReader r, string source, string?[] files, string version, string name)
    {
        if (!Materials.TryAdd(name, null))
        {
            Materials[name] = null;
            return;
        }
        if (!TryParseUnityVersion(version, out int major, out int minor) || major is < 2020 or > 2023 and not 6000) return;
        r.Take(12);
        if (major > 2021 || major == 2021 && minor >= 3)
        {
            SkipStrings(r);
            SkipStrings(r);
        }
        else r.String();
        r.Take(12); // Lightmap flags, instancing, double-sided GI and render queue.
        int tags = r.Count(8);
        for (int i = 0; i < tags; i++) { r.String(); r.String(); }
        SkipStrings(r);
        int count = r.Count(32);
        Dictionary<string, Target> slots = [];
        for (int i = 0; i < count; i++)
        {
            string slot = ReadString(r);
            if (slot.Length == 0 || !slots.TryAdd(slot, Pointer(r, source, files))) return;
            r.Take(16);
        }
        Materials[name] = slots;

        static void SkipStrings(SpriteReader reader)
        {
            int count = reader.Count(4);
            for (int i = 0; i < count; i++) reader.String();
        }
    }
}

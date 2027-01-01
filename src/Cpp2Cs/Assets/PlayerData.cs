using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Cpp2Cs.Assets;

sealed record TextureRecord(
    string SourceFile,
    string OwnerDirectory,
    long PathId,
    int ClassId,
    string Name,
    int Width,
    int Height,
    int TextureFormat,
    int MipCount,
    int FilterMode,
    int ImageCount,
    string StreamPath,
    ulong StreamOffset,
    uint StreamSize,
    SpriteBundle.Payload? Payload)
{
    public bool IsReadable { get; init; }
    public int Dimension { get; init; }
    public bool IsHdr => TextureFormat is 17 or 20 or 22 or 24;
    public bool IsUncompressed => TextureFormat is 1 or 3 or 4 or 5;
}

sealed record ResourceEntry(string ResourcePath, int FileId, long PathId, string ExternalFile, string? ObjectName);

sealed record RuntimeInitCallback(string Assembly, string Namespace, string ClassName, string MethodName, int LoadType)
{
    public string Key => $"{Assembly}:{Namespace}.{ClassName}.{MethodName} (loadType={LoadType})";
}

sealed record SerializedFieldValue(string Kind, string YamlValue, int PPtrFileId = 0);

sealed partial class PlayerData
{
    static readonly Dictionary<uint, string> CommonStrings = new()
    {
        [0] = "AABB", [5] = "AnimationClip", [19] = "AnimationCurve", [34] = "AnimationState",
        [49] = "Array", [55] = "Base", [60] = "BitField", [69] = "bitset", [76] = "bool",
        [81] = "char", [86] = "ColorRGBA", [96] = "Component", [106] = "data", [111] = "deque",
        [117] = "double", [124] = "dynamic_array", [138] = "FastPropertyName", [155] = "first",
        [161] = "float", [167] = "Font", [172] = "GameObject", [183] = "Generic Mono",
        [196] = "GradientNEW", [208] = "GUID", [213] = "GUIStyle", [222] = "int", [226] = "list",
        [231] = "long long", [241] = "map", [245] = "Matrix4x4f", [256] = "MdFour",
        [263] = "MonoBehaviour", [277] = "MonoScript", [288] = "m_ByteSize", [299] = "m_Curve",
        [307] = "m_EditorClassIdentifier", [331] = "m_EditorHideFlags", [349] = "m_Enabled",
        [359] = "m_ExtensionPtr", [374] = "m_GameObject", [387] = "m_Index", [395] = "m_IsArray",
        [405] = "m_IsStatic", [416] = "m_MetaFlag", [427] = "m_Name", [434] = "m_ObjectHideFlags",
        [452] = "m_PrefabInternal", [469] = "m_PrefabParentObject", [490] = "m_Script",
        [499] = "m_StaticEditorFlags", [519] = "m_Type", [526] = "m_Version", [536] = "Object",
        [543] = "pair", [548] = "PPtr<Component>", [564] = "PPtr<GameObject>", [581] = "PPtr<Material>",
        [596] = "PPtr<MonoBehaviour>", [616] = "PPtr<MonoScript>", [633] = "PPtr<Object>",
        [646] = "PPtr<Prefab>", [659] = "PPtr<Sprite>", [672] = "PPtr<TextAsset>", [688] = "PPtr<Texture>",
        [702] = "PPtr<Texture2D>", [718] = "PPtr<Transform>", [734] = "Prefab", [741] = "Quaternionf",
        [753] = "Rectf", [759] = "RectInt", [767] = "RectOffset", [778] = "second", [785] = "set",
        [789] = "short", [795] = "size", [800] = "SInt16", [807] = "SInt32", [814] = "SInt64",
        [821] = "SInt8", [827] = "staticvector", [840] = "string", [847] = "TextAsset",
        [857] = "TextMesh", [866] = "Texture", [874] = "Texture2D", [884] = "Transform",
        [894] = "TypelessData", [907] = "UInt16", [914] = "UInt32", [921] = "UInt64",
        [928] = "UInt8", [934] = "unsigned int", [947] = "unsigned long long", [966] = "unsigned short",
        [981] = "vector", [988] = "Vector2f", [997] = "Vector3f", [1006] = "Vector4f",
        [1015] = "m_ScriptingClassIdentifier", [1042] = "Gradient", [1051] = "Type*",
        [1057] = "int2_storage", [1070] = "int3_storage", [1083] = "BoundsInt", [1093] = "m_CorrespondingSourceObject",
        [1121] = "m_PrefabInstance", [1138] = "m_PrefabAsset", [1152] = "FileSize", [1161] = "Hash128"
    };

    readonly record struct TypeTreeNode(string Type, string Name, int MetaFlag, TypeTreeNode[]? Children = null, int Size = -1);
    readonly record struct TypeEntry(int ClassId, TypeTreeNode[]? Nodes);
    readonly record struct PendingBehaviour(long PathId, string ScriptFile, long ScriptId, Dictionary<string, SerializedFieldValue>? Fields);

    public string RootDirectory { get; }
    public List<TextureRecord> Textures { get; } = [];
    public List<ResourceEntry> Resources { get; } = [];
    public List<RuntimeInitCallback> RuntimeInits { get; } = [];
    public int Decoded { get; private set; }
    public int Unsupported { get; private set; }
    public HashSet<string> FailedContainers { get; } = [];
    public long TruncatedFields { get; private set; }
    public int AmbiguousMatches { get; set; }
    public Dictionary<(long PathId, string Assembly, string Namespace, string Class), Dictionary<string, SerializedFieldValue>> MonoBehaviours { get; } = [];
    readonly IReadOnlySet<long>? auditIds;
    readonly Dictionary<(string File, long PathId), string> objectNames = [];
    readonly Dictionary<(string File, long PathId), (string Assembly, string ClassName, string Namespace)> monoScripts = [];

    PlayerData(string rootDirectory, IReadOnlySet<long>? auditIds) => (RootDirectory, this.auditIds) = (rootDirectory, auditIds);

    public static PlayerData Load(string directory, IReadOnlySet<long>? auditIds = null)
    {
        var data = new PlayerData(directory, auditIds);
        List<(string SourceFile, List<(string Path, int FileId, long PathId)> RawResources, string[] Externals)> pendingResources = [];
        List<PendingBehaviour> pendingMonoBehaviours = [];

        Span<byte> head = stackalloc byte[12];
        foreach (string path in AssetPaths.Entries(directory))
        {
            if (!File.Exists(path)) continue;
            string name = Path.GetFileName(path);
            string relPath = Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/');
            string ownerDir = Path.GetDirectoryName(path) ?? directory;
            if (name.Equals("RuntimeInitializeOnLoads.json", StringComparison.OrdinalIgnoreCase))
            {
                data.ReadRuntimeInitJson(path);
                continue;
            }
            string ext = Path.GetExtension(path);
            if (ext.Equals(".resS", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".resource", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".so", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                using var stream = File.OpenRead(path);
                bool named = ext.ToLowerInvariant() is ".assets" or ".bundle" or ".unity3d" || name == "globalgamemanagers";
                int size = stream.ReadAtLeast(head, head.Length, false);
                bool bundle = head[..size].StartsWith("UnityFS\0"u8);
                bool serialized = size == head.Length && BinaryPrimitives.ReadInt32BigEndian(head[8..]) == 22;
                if (!named && !bundle && !serialized) continue;
                if (stream.Length < 48) throw new InvalidDataException("Truncated player container.");
                bool decoded = false;
                if (bundle)
                {
                    SpriteBundle.ReadNodes(stream, (nodeStream, nodeName, readResource) =>
                        decoded |= data.ReadSerializedFile(nodeStream, $"{relPath}::{(nodeName.Length != 0 ? nodeName : name)}", ownerDir, readResource, pendingResources, pendingMonoBehaviours));
                }
                else if (serialized)
                    decoded = data.ReadSerializedFile(new(stream), relPath, ownerDir, null, pendingResources, pendingMonoBehaviours);
                if (decoded) data.Decoded++;
                else data.Unsupported++;
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or OverflowException)
            {
                data.FailedContainers.Add(path);
            }
        }

        foreach (var (sourceFile, raw, externals) in pendingResources)
        {
            foreach (var (resPath, fileId, pathId) in raw)
            {
                string targetFile = fileId == 0
                    ? sourceFile
                    : (fileId > 0 && fileId <= externals.Length ? ResolveExternalOwner(sourceFile, externals[fileId - 1]) ?? "" : "");
                data.objectNames.TryGetValue((targetFile, pathId), out string? objName);
                data.Resources.Add(new(resPath, fileId, pathId, targetFile, objName));
            }
        }
        HashSet<(long, string, string, string)> seen = [], ambiguous = [];
        foreach (var mb in pendingMonoBehaviours)
        {
            if (!data.monoScripts.TryGetValue((mb.ScriptFile, mb.ScriptId), out var script) || string.IsNullOrWhiteSpace(script.ClassName)) continue;
            var key = (mb.PathId, script.Assembly, script.Namespace, script.ClassName);
            if (!seen.Add(key))
            {
                ambiguous.Add(key);
                data.MonoBehaviours.Remove(key);
            }
            else if (mb.Fields is { Count: > 0 }) data.MonoBehaviours.Add(key, mb.Fields);
        }
        data.AmbiguousMatches += ambiguous.Count;
        data.ResolveMigrationAssets();
        data.objectNames.Clear();
        data.objectNames.TrimExcess();
        data.monoScripts.Clear();
        data.monoScripts.TrimExcess();
        return data;
    }

    static string? ResolveExternalOwner(string sourceKey, string externalPath)
    {
        string extNorm = externalPath.Replace('\\', '/').TrimStart('/');
        if (extNorm.Length == 0) return null;
        int sep = sourceKey.IndexOf("::", StringComparison.Ordinal);
        if (sep >= 0)
        {
            string bundlePrefix = sourceKey[..(sep + 2)];
            string nodeRel = extNorm.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                ? extNorm[(extNorm.IndexOf('/', "archive:/".Length) + 1)..]
                : extNorm;
            return bundlePrefix + nodeRel.TrimStart('/');
        }
        string dirRel = Path.GetDirectoryName(sourceKey)?.Replace(Path.DirectorySeparatorChar, '/') ?? "";
        return dirRel.Length == 0 ? extNorm : $"{dirRel}/{extNorm}";
    }

    public byte[]? ReadPayload(TextureRecord texture)
    {
        if (texture.Payload is { } payload) return payload.Data;
        if (texture.StreamSize == 0 || string.IsNullOrWhiteSpace(texture.StreamPath)) return null;
        if (texture.StreamSize > SpriteBinary.MaxSlice) return null;
        string clean = texture.StreamPath.Replace('\\', '/');
        if (clean.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
            return null; // Unresolved archive:/ path must not fall back to filesystem.
        if (clean.Length == 0 || clean.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(clean))
            return null;

        string candidate = Path.GetFullPath(Path.Combine(texture.OwnerDirectory, clean));
        if (!AssetPaths.Contains(RootDirectory, candidate) || !File.Exists(candidate))
            return null;
        using var stream = File.OpenRead(candidate);
        if (texture.StreamOffset > (ulong)stream.Length || texture.StreamSize > (ulong)stream.Length - texture.StreamOffset)
            return null;
        stream.Position = (long)texture.StreamOffset;
        byte[] bytes = new byte[texture.StreamSize];
        stream.ReadExactly(bytes);
        return bytes;
    }

    void ReadRuntimeInitJson(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("root", out var root) || root.ValueKind != JsonValueKind.Array)
                return;
            foreach (var item in root.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string asm = item.TryGetProperty("assemblyName", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "";
                string ns = item.TryGetProperty("nameSpace", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
                string cls = item.TryGetProperty("className", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                string method = item.TryGetProperty("methodName", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
                int loadType = item.TryGetProperty("loadTypes", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : 0;
                if (cls.Length != 0 && method.Length != 0)
                    RuntimeInits.Add(new(asm, ns, cls, method, loadType));
            }
        }
        catch (JsonException) { }
    }

    bool ReadSerializedFile(SerializedFile file, string sourceName, string ownerDirectory, SpriteBundle.ReadResource? readBundleResource,
        List<(string SourceFile, List<(string Path, int FileId, long PathId)> RawResources, string[] Externals)> pendingResources,
        List<PendingBehaviour> pendingMonoBehaviours)
    {
        if (file.Length < 48) throw new InvalidDataException("Truncated serialized file.");
        var bytes = file.Slice(0, 48);
        if (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8)) != 22) return false;
        var header = new SpriteReader(bytes, true);
        header.Take(16);
        bool big = header.Byte() != 0;
        header.Take(3);
        int metadataSize = header.Int();
        if (header.Long() != file.Length) throw new InvalidDataException("Invalid serialized file length.");
        long dataOffset = header.Long();
        header.Take(8);
        if (dataOffset < 48 || dataOffset > file.Length || metadataSize <= 0 || metadataSize > dataOffset - 48) throw new InvalidDataException("Invalid serialized metadata range.");

        var r = new SpriteReader(file.Slice(48, metadataSize), big);
        string unityVersion = r.TerminatedString();
        int platform = r.Int();
        bool enableTypeTree = r.Byte() != 0;

        int typeCount = r.Count(23);
        var types = new TypeEntry[typeCount];
        for (int i = 0; i < typeCount; i++)
        {
            int classId = r.Int();
            r.Take(classId == 114 ? 35 : 19);
            TypeTreeNode[]? nodes = null;
            if (enableTypeTree)
            {
                int nodeCount = r.Count(32);
                int stringLen = r.Int();
                if ((uint)stringLen > r.Left) throw new InvalidDataException("Invalid type tree string buffer.");
                var rawNodes = r.Take(nodeCount * 32);
                var strBuf = r.Take(stringLen).Span;
                r.Array(4); // m_TypeDependencies
                if ((classId == 114 || auditIds != null && classId == 47) && nodeCount != 0) nodes = ParseTypeTree(rawNodes.Span, strBuf, nodeCount, big);
            }
            types[i] = new(classId, nodes);
        }

        int objCount = r.Count(24);
        if (objCount != 0) r.Align();
        var objects = new SpriteReader(r.Take(checked(objCount * 24)), big);

        // Skip m_ScriptTypes (count * 12 bytes: int fileID + long pathID)
        string[] externals = [];
        try
        {
            if (r.Left >= 4)
            {
                int scriptCount = r.Count(12);
                for (int i = 0; i < scriptCount; i++) { r.Int(); r.Align(); r.Long(); }
            }
            if (r.Left >= 4)
            {
                int extCount = r.Int();
                if (extCount is >= 0 and <= 4096)
                {
                    var list = new List<string>(extCount);
                    for (int i = 0; i < extCount; i++)
                    {
                        r.Terminated(); // tempEmpty
                        r.Take(16);     // guid
                        r.Int();        // type
                        list.Add(r.TerminatedString()); // pathName
                    }
                    externals = list.ToArray();
                }
            }
        }
        catch (InvalidDataException) { }

        var scriptFiles = externals.Select(path => ResolveExternalOwner(sourceName, path)).ToArray();
        for (int i = 0; i < objCount; i++)
        {
            var obj = (PathId: objects.Long(), Offset: objects.Long(), Size: objects.Int(), TypeIndex: objects.Int());
            if ((uint)obj.TypeIndex >= types.Length || obj.Offset < 0 || obj.Offset > file.Length - dataOffset || obj.Size < 0 || obj.Size > file.Length - dataOffset - obj.Offset)
                throw new InvalidDataException("Invalid serialized object range.");
            var type = types[obj.TypeIndex];
            try
            {
                bool strippedBehaviour = type.ClassId == 114 && type.Nodes == null;
                if (strippedBehaviour && auditIds == null) continue;
                int length = strippedBehaviour ? Math.Min(obj.Size, 2048) :
                    type.ClassId is 28 or 89 or 147 or 300 or 115 or 114 || auditIds != null && type.ClassId is 21 or 47 or 116
                        ? obj.Size : Math.Min(obj.Size, 260);
                var slice = file.Slice(dataOffset + obj.Offset, length);
                var reader = new SpriteReader(slice, big);
                switch (type.ClassId)
                {
                    case 28 or 89: // Texture2D / Cubemap
                        var tex = ReadTexture(reader, sourceName, ownerDirectory, obj.PathId, type.ClassId, unityVersion, readBundleResource, auditIds != null);
                        Textures.Add(tex);
                        if (tex.Name.Length != 0) objectNames[(sourceName, obj.PathId)] = tex.Name;
                        break;
                    case 147: // ResourceManager
                        var rawRes = ReadResourceManager(reader);
                        if (rawRes.Count != 0) pendingResources.Add((sourceName, rawRes, externals));
                        break;
                    case 300: // RuntimeInitializeOnLoadManager
                        RuntimeInits.AddRange(ReadRuntimeInitManager(reader));
                        break;
                    case 115: // MonoScript
                        if (TryReadMonoScript(reader, out string asm, out string cls, out string ns, out int order))
                        {
                            var identity = (PlayerAssetChecks.NormalizeAssemblyName(asm), cls, ns);
                            monoScripts[(sourceName, obj.PathId)] = identity;
                            if (auditIds != null && asm.Length != 0) scriptOrders[new(sourceName, obj.PathId)] = order;
                        }
                        break;
                    case 114: // MonoBehaviour
                        if (type.Nodes != null && ReadMonoBehaviour(reader, sourceName, obj.PathId, type.Nodes, scriptFiles) is { } mb)
                            pendingMonoBehaviours.Add(mb);
                        if (auditIds != null)
                            ReadMigrationAsset(new(slice, big), sourceName, obj.PathId, scriptFiles, unityVersion, type.Nodes);
                        break;
                    case 116 when auditIds != null:
                        ReadMonoManager(reader, sourceName, scriptFiles, unityVersion);
                        break;
                    case 47 when auditIds != null:
                        ReadQuality(reader, sourceName, scriptFiles, unityVersion, platform, type.Nodes);
                        break;
                    case 21 when auditIds != null:
                        string material = ReadString(reader);
                        if (material.Length == 0) break;
                        objectNames[(sourceName, obj.PathId)] = material;
                        ReadMaterial(reader, sourceName, scriptFiles, unityVersion, material);
                        break;
                    default:
                        // Capture m_Name for other named assets (Sprites, Materials, TextAssets, etc.)
                        if (obj.Size >= 4)
                        {
                            int nameLen = reader.Int();
                            if (nameLen is > 0 and <= 256 && nameLen <= reader.Left)
                            {
                                string objName = Encoding.UTF8.GetString(reader.Take(nameLen).Span);
                                if (!objName.Any(char.IsControl)) objectNames[(sourceName, obj.PathId)] = objName;
                            }
                        }
                        break;
                }
            }
            catch (InvalidDataException) { }
        }
        return true;
    }

    static string ReadString(SpriteReader r)
    {
        int len = r.Count(1);
        string s = Encoding.UTF8.GetString(r.Take(len).Span);
        r.Align();
        return s;
    }

    static TypeTreeNode[] ParseTypeTree(ReadOnlySpan<byte> raw, ReadOnlySpan<byte> strBuf, int count, bool big, int level = 1)
    {
        List<TypeTreeNode> nodes = [];
        for (int i = 0; i < count; i++)
        {
            var n = raw.Slice(i * 32, 32);
            if (n[2] != level) continue;
            uint typeOff = big ? BinaryPrimitives.ReadUInt32BigEndian(n[4..]) : BinaryPrimitives.ReadUInt32LittleEndian(n[4..]);
            uint nameOff = big ? BinaryPrimitives.ReadUInt32BigEndian(n[8..]) : BinaryPrimitives.ReadUInt32LittleEndian(n[8..]);
            int metaFlag = big ? BinaryPrimitives.ReadInt32BigEndian(n[20..]) : BinaryPrimitives.ReadInt32LittleEndian(n[20..]);
            string name = ResolveTypeString(strBuf, nameOff);
            if (nodes.Count == 0 && name is "m_GameObject" or "m_Enabled" or "m_Script" or "m_Name") continue;
            TypeTreeNode[]? children = null;
            if (level == 1 && name is "m_FaceInfo" or "m_QualitySettings")
            {
                int end = i + 1;
                while (end < count && raw[end * 32 + 2] > level) end++;
                children = ParseTypeTree(raw[((i + 1) * 32)..], strBuf, end - i - 1, big, name == "m_FaceInfo" ? 2 : 4);
            }
            int size = big ? BinaryPrimitives.ReadInt32BigEndian(n[12..]) : BinaryPrimitives.ReadInt32LittleEndian(n[12..]);
            nodes.Add(new(ResolveTypeString(strBuf, typeOff), name, metaFlag, children, size));
        }
        return [.. nodes];
    }

    static string ResolveTypeString(ReadOnlySpan<byte> local, uint offset)
    {
        if ((offset & 0x80000000u) != 0)
            return CommonStrings.GetValueOrDefault(offset & 0x7FFFFFFFu, "");
        if (offset >= (uint)local.Length) return "";
        int start = (int)offset;
        int end = local[start..].IndexOf((byte)0);
        return end < 0 ? "" : Encoding.UTF8.GetString(local.Slice(start, end));
    }

    static bool TryReadMonoScript(SpriteReader r, out string assemblyName, out string className, out string ns, out int order)
    {
        order = 0;
        assemblyName = ""; className = ""; ns = "";
        try
        {
            ReadString(r); // m_Name
            order = r.Int();
            r.Take(16);    // m_PropertiesHash
            className = ReadString(r);
            ns = ReadString(r);
            assemblyName = r.Left >= 4 ? ReadString(r) : "";
            return className.Length != 0;
        }
        catch (InvalidDataException) { return false; }
    }

    static bool TryParseUnityVersion(string version, out int major, out int minor)
    {
        major = minor = 0;
        var parts = version.Split('.');
        if (parts.Length < 2) return false;
        return int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out major) &&
               int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor);
    }

    static TextureRecord ReadTexture(SpriteReader r, string sourceFile, string ownerDirectory, long pathId, int classId,
        string unityVersion, SpriteBundle.ReadResource? readBundleResource, bool audit)
    {
        if (!TryParseUnityVersion(unityVersion, out int major, out int minor) ||
            major < 2020 || (major == 2020 && minor < 2))
            throw new InvalidDataException($"Unsupported Unity version '{unityVersion}' for stripped Texture2D.");

        bool hasMipmapLimit = major > 2022 || (major == 2022 && minor >= 2);
        string name = ReadString(r);
        r.Int();  // m_ForcedFallbackFormat
        r.Byte(); // m_DownscaleFallback
        r.Byte(); // m_IsAlphaChannelOptional
        r.Align();
        int width = r.Int();
        int height = r.Int();
        r.Int(); // m_CompleteImageSize
        r.Int(); // m_MipsStripped
        int textureFormat = r.Int();
        int mipCount = r.Int();
        bool readable = r.Byte() != 0;
        r.Byte(); // m_IsPreProcessed
        if (hasMipmapLimit)
        {
            r.Byte(); // m_IgnoreMipmapLimit (Unity 2022.2+)
            r.Align();
            ReadString(r); // m_MipmapLimitGroupName (Unity 2022.2+)
            r.Byte(); // m_StreamingMipmaps
            r.Align();
        }
        else
        {
            // Unity 2020.2..2022.1 packs m_IsReadable, m_IsPreProcessed, m_IgnoreMasterTextureLimit, m_StreamingMipmaps consecutively before alignment.
            r.Byte(); // m_IgnoreMasterTextureLimit
            r.Byte(); // m_StreamingMipmaps
            r.Align();
        }
        r.Int(); // m_StreamingMipmapsPriority
        int imageCount = r.Int();
        int dimension = r.Int();
        int filterMode = r.Int();
        r.Int(); // m_Aniso
        r.Int(); // m_MipBias (float)
        r.Int(); // m_WrapU
        r.Int(); // m_WrapV
        r.Int(); // m_WrapW
        r.Int(); // m_LightmapFormat
        r.Int(); // m_ColorSpace
        int blobSize = r.Count(1);
        r.Take(blobSize);
        r.Align();
        int imgSize = r.Count(1);
        var inlineData = r.Take(imgSize);
        r.Align();
        ulong streamOffset = 0;
        uint streamSize = 0;
        string streamPath = "";
        if (r.Left >= 16)
        {
            streamOffset = (ulong)r.Long();
            streamSize = (uint)r.Int();
            streamPath = ReadString(r);
        }
        if (r.Left != 0)
            throw new InvalidDataException($"Texture2D layout did not consume exact object bytes ({r.Left} bytes remaining).");

        SpriteBundle.Payload? payload = imgSize == 0 ? null : new(imgSize, audit ? null : inlineData.ToArray());
        if (inlineData.Length == 0 && streamSize > 0 && readBundleResource != null && streamPath.Length != 0)
        {
            string normalized = streamPath.Replace('\\', '/');
            string? bundleRel = null;
            if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
            {
                string rest = normalized["archive:/".Length..];
                int slash = rest.IndexOf('/');
                if (slash >= 0 && slash + 1 < rest.Length)
                    bundleRel = rest[(slash + 1)..].TrimStart('/');
            }
            else
            {
                bundleRel = normalized.TrimStart('/');
            }
            if (!string.IsNullOrEmpty(bundleRel) && !bundleRel.Contains("..", StringComparison.Ordinal))
                payload = readBundleResource(bundleRel, streamOffset, streamSize, audit);
        }
        return new(sourceFile, ownerDirectory, pathId, classId, name, width, height, textureFormat,
            mipCount <= 0 ? 1 : mipCount, filterMode, imageCount <= 0 ? 1 : imageCount,
            streamPath, streamOffset, streamSize, payload) { IsReadable = readable, Dimension = dimension };
    }

    static List<(string Path, int FileId, long PathId)> ReadResourceManager(SpriteReader r)
    {
        int count = r.Count(16);
        var entries = new List<(string, int, long)>(count);
        for (int i = 0; i < count; i++)
        {
            string resPath = ReadString(r);
            int fileId = r.Int();
            long pathId = r.Long();
            entries.Add((resPath, fileId, pathId));
        }
        return entries;
    }

    static List<RuntimeInitCallback> ReadRuntimeInitManager(SpriteReader r)
    {
        var result = new List<RuntimeInitCallback>();
        int classCount = r.Count(12);
        var classes = new (string Assembly, string Namespace, string ClassName)[classCount];
        for (int i = 0; i < classCount; i++)
        {
            string asm = ReadString(r);
            string ns = ReadString(r);
            string cls = ReadString(r);
            classes[i] = (asm, ns, cls);
        }
        int methodCount = r.Count(12);
        for (int i = 0; i < methodCount; i++)
        {
            int classIdx = r.Int();
            string method = ReadString(r);
            int loadType = r.Int();
            if ((uint)classIdx < classes.Length)
            {
                var c = classes[classIdx];
                result.Add(new(c.Assembly, c.Namespace, c.ClassName, method, loadType));
            }
        }
        return result;
    }

    PendingBehaviour? ReadMonoBehaviour(SpriteReader r, string sourceFile, long pathId, TypeTreeNode[] nodes, string?[] scriptFiles)
    {
        // Standard MonoBehaviour header: m_GameObject (PPtr: int + long), m_Enabled (byte + align), m_Script (PPtr: int + long), m_Name (string)
        r.Int(); r.Long(); // m_GameObject
        r.Byte(); r.Align(); // m_Enabled
        int scriptFileId = r.Int();
        long scriptPathId = r.Long();
        r.String();

        var fields = auditIds == null || auditIds.Contains(pathId) ? new Dictionary<string, SerializedFieldValue>(StringComparer.Ordinal) : null;
        for (int i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            if (!TryReadFieldValue(r, node, out var value))
            {
                TruncatedFields += nodes.Length - i;
                break;
            }
            if (fields != null)
                fields[node.Name] = auditIds == null || value.PPtrFileId != 0 ? value : Present;
            if ((node.MetaFlag & 0x4000) != 0) r.Align();
        }
        string? scriptFile = scriptFileId == 0 ? sourceFile :
            scriptFileId > 0 && scriptFileId <= scriptFiles.Length ? scriptFiles[scriptFileId - 1] : null;
        return scriptFile == null ? null : new(pathId, scriptFile, scriptPathId, fields);
    }

    static readonly SerializedFieldValue Present = new("present", "");

    bool TryReadFieldValue(SpriteReader r, TypeTreeNode node, out SerializedFieldValue value)
    {
        value = default!;
        switch (node.Type)
        {
            case "int" or "SInt32":
                value = new("int", r.Int().ToString(CultureInfo.InvariantCulture));
                return true;
            case "unsigned int" or "UInt32":
                value = new("uint", ((uint)r.Int()).ToString(CultureInfo.InvariantCulture));
                return true;
            case "SInt64" or "long long":
                value = new("long", r.Long().ToString(CultureInfo.InvariantCulture));
                return true;
            case "UInt64" or "unsigned long long":
                value = new("ulong", ((ulong)r.Long()).ToString(CultureInfo.InvariantCulture));
                return true;
            case "float":
                float f = BitConverter.Int32BitsToSingle(r.Int());
                value = new("float", f.ToString("G9", CultureInfo.InvariantCulture));
                return true;
            case "double":
                double d = BitConverter.Int64BitsToDouble(r.Long());
                value = new("double", d.ToString("G17", CultureInfo.InvariantCulture));
                return true;
            case "bool":
                value = new("bool", r.Byte() != 0 ? "1" : "0");
                return true;
            case "SInt8":
                value = new("sbyte", unchecked((sbyte)r.Byte()).ToString(CultureInfo.InvariantCulture));
                return true;
            case "UInt8" or "char":
                value = new("byte", r.Byte().ToString(CultureInfo.InvariantCulture));
                return true;
            case "string":
                if (auditIds == null) value = new("string", ReadString(r));
                else { r.String(); value = Present; }
                return true;
            case "Vector2Int":
                int vx = r.Int(), vy = r.Int();
                value = new("vector2int", $"{{x: {vx}, y: {vy}}}");
                return true;
            default:
                if (node.Type.StartsWith("PPtr<", StringComparison.Ordinal))
                {
                    int fid = r.Int();
                    long pid = r.Long();
                    value = new("pptr", fid == 0 ? $"{{fileID: {pid}}}" : "", fid);
                    return true;
                }
                return false;
        }
    }
}

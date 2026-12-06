using System.Text.RegularExpressions;
using Cpp2Cs.Assets;
using Iced.Intel;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs;

static class SceneFrontier
{
    static readonly HashSet<string> ZeroArgLifecycleMethods = new(StringComparer.Ordinal)
    {
        "Awake", "OnEnable", "Start", "Update", "FixedUpdate", "LateUpdate", "OnDisable", "OnDestroy"
    };

    static readonly HashSet<string> OneArgLifecycleMethods = new(StringComparer.Ordinal)
    {
        "OnTriggerEnter", "OnTriggerEnter2D", "OnCollisionEnter", "OnCollisionEnter2D",
        "OnPointerClick", "OnPointerDown", "OnPointerUp", "OnBeginDrag", "OnDrag", "OnEndDrag"
    };

    static readonly Regex MetaGuid = new(@"(?m)^guid:[ \t]*([0-9a-fA-F]{32})[ \t]*\r?$");
    static readonly Regex DocHeader = new(@"(?m)^--- !u!(\d+) &(-?\d+)(?: stripped)?[ \t]*\r?$");
    static readonly Regex ScriptRef = new(@"(?m)^[ \t]*m_Script:[ \t]*\{[^}]*\bfileID:[ \t]*(-?\d+)\b[^}]*\bguid:[ \t]*([0-9a-fA-F]{32})\b");
    static readonly Regex PersistentCallItem = new(@"(?m)^[ \t]*-[ \t]*m_Target:[ \t]*\{([^}\r\n]*)\}");
    static readonly Regex FileIdRx = new(@"\bfileID:[ \t]*(-?\d+)\b");
    static readonly Regex GuidRx = new(@"\bguid:[ \t]*([0-9a-fA-F]{32})\b");
    static readonly Regex MethodNameRx = new(@"(?m)^[ \t]*m_MethodName:[ \t]*([^\r\n]+)");
    static readonly Regex ModeRx = new(@"(?m)^[ \t]*m_Mode:[ \t]*(\d+)");
    static readonly Regex ObjectArgTypeRx = new(@"(?m)^[ \t]*m_ObjectArgumentAssemblyTypeName:[ \t]*([^\r\n]+)");

    static readonly Dictionary<string, (string ParamType, string InterfaceName)> EventSystemCallbacks = new(StringComparer.Ordinal)
    {
        ["OnPointerClick"] = ("UnityEngine.EventSystems.PointerEventData", "UnityEngine.EventSystems.IPointerClickHandler"),
        ["OnPointerDown"] = ("UnityEngine.EventSystems.PointerEventData", "UnityEngine.EventSystems.IPointerDownHandler"),
        ["OnPointerUp"] = ("UnityEngine.EventSystems.PointerEventData", "UnityEngine.EventSystems.IPointerUpHandler"),
        ["OnBeginDrag"] = ("UnityEngine.EventSystems.PointerEventData", "UnityEngine.EventSystems.IBeginDragHandler"),
        ["OnDrag"] = ("UnityEngine.EventSystems.PointerEventData", "UnityEngine.EventSystems.IDragHandler"),
        ["OnEndDrag"] = ("UnityEngine.EventSystems.PointerEventData", "UnityEngine.EventSystems.IEndDragHandler")
    };

    static readonly Dictionary<string, string> UnityEngineBaseTypes = new(StringComparer.Ordinal)
    {
        ["UnityEngine.Texture2D"] = "UnityEngine.Texture",
        ["UnityEngine.RenderTexture"] = "UnityEngine.Texture",
        ["UnityEngine.Cubemap"] = "UnityEngine.Texture",
        ["UnityEngine.Texture"] = "UnityEngine.Object",
        ["UnityEngine.Sprite"] = "UnityEngine.Object",
        ["UnityEngine.Material"] = "UnityEngine.Object",
        ["UnityEngine.Shader"] = "UnityEngine.Object",
        ["UnityEngine.AudioClip"] = "UnityEngine.Object",
        ["UnityEngine.GameObject"] = "UnityEngine.Object",
        ["UnityEngine.ScriptableObject"] = "UnityEngine.Object",
        ["UnityEngine.MonoBehaviour"] = "UnityEngine.Behaviour",
        ["UnityEngine.Behaviour"] = "UnityEngine.Component",
        ["UnityEngine.RectTransform"] = "UnityEngine.Transform",
        ["UnityEngine.Transform"] = "UnityEngine.Component",
        ["UnityEngine.Component"] = "UnityEngine.Object"
    };

    static readonly HashSet<string> ValidReviewReasons = new(StringComparer.Ordinal)
    {
        "draft", "unknown", "unpaired", "compile", "parity"
    };
    static readonly Dictionary<string, string> PhysicsCallbackParamTypes = new(StringComparer.Ordinal)
    {
        ["OnCollisionEnter"] = "UnityEngine.Collision",
        ["OnCollisionExit"] = "UnityEngine.Collision",
        ["OnCollisionStay"] = "UnityEngine.Collision",
        ["OnCollisionEnter2D"] = "UnityEngine.Collision2D",
        ["OnCollisionExit2D"] = "UnityEngine.Collision2D",
        ["OnCollisionStay2D"] = "UnityEngine.Collision2D",
        ["OnTriggerEnter"] = "UnityEngine.Collider",
        ["OnTriggerExit"] = "UnityEngine.Collider",
        ["OnTriggerStay"] = "UnityEngine.Collider",
        ["OnTriggerEnter2D"] = "UnityEngine.Collider2D",
        ["OnTriggerExit2D"] = "UnityEngine.Collider2D",
        ["OnTriggerStay2D"] = "UnityEngine.Collider2D"
    };

    public sealed record FrontierEntry(int Distance, string MethodKey, string RootReason, string[] Path);

    public static FrontierEntry[] Compute(
        IBinaryImage image,
        Metadata metadata,
        Registration registration,
        RuntimeTypes types,
        SortedSet<string> filters,
        string projectDir,
        string? outDir,
        string? binaryHash = null,
        string? metadataHash = null)
    {
        // Validate needs-review.json up front when --out is supplied so stale/mismatched reports fail fast.
        HashSet<string>? openKeys = null;
        if (outDir != null)
        {
            string reportPath = Path.Combine(outDir, "needs-review.json");
            if (!File.Exists(reportPath))
                throw new InvalidDataException("Workspace has no needs-review.json report.");
            var report = Reports.Load<Report>(reportPath);
            if (report.SchemaVersion != 1)
                throw new InvalidDataException("Unsupported needs-review.json schema version.");
            if (binaryHash != null && report.Input.BinarySha256 != binaryHash ||
                metadataHash != null && report.Input.MetadataSha256 != metadataHash)
                throw new InvalidDataException("Workspace needs-review.json does not match the current binary or metadata.");
            if (!ScopeCovers(report.Scope, filters))
                throw new InvalidDataException("Workspace needs-review.json does not cover the requested inspection scope.");
            var (scopeMethodKeys, scopeTypeKeys) = GetKeysInScope(metadata, report.Scope);
            if (report.Checked != scopeMethodKeys.Count || report.Passed < 0 || report.Passed > report.Checked || report.Items == null)
                throw new InvalidDataException("Workspace needs-review.json has an invalid checked or passed count.");
            var seenReviewKeys = new HashSet<string>(StringComparer.Ordinal);
            int failingMethods = 0;
            foreach (var item in report.Items)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Method) || !ValidReviewReasons.Contains(item.Reason) || !seenReviewKeys.Add(item.Method))
                    throw new InvalidDataException("Workspace needs-review.json contains an invalid review item.");
                bool isMethod = scopeMethodKeys.Contains(item.Method);
                bool isType = !isMethod && scopeTypeKeys.Contains(item.Method);
                if (!isMethod && !isType)
                    throw new InvalidDataException($"Workspace needs-review.json contains an unknown or out-of-scope item key: {item.Method}.");
                if (isMethod) failingMethods++;
            }
            if (failingMethods != report.Checked - report.Passed)
                throw new InvalidDataException("Workspace needs-review.json item count does not match checked minus passed.");
            openKeys = report.Items.Select(i => i.Method).ToHashSet(StringComparer.Ordinal);
        }

        projectDir = AssetPaths.DirectoryInput(projectDir);
        string[] projectFiles = AssetPaths.ProjectFiles(projectDir);

        // Map metadata types by (Namespace, Name), simple Name, and ScriptFileId
        var typesInScope = new List<int>();
        for (int t = 0; t < metadata.Types.Length; t++)
        {
            string imgName = metadata.Images[metadata.TypeImages[t]].Name;
            if (filters.Count == 0 || filters.Contains(imgName))
                typesInScope.Add(t);
        }

        var byFullName = typesInScope.ToLookup(t => types.Name(t), StringComparer.Ordinal);
        var bySimpleName = typesInScope.ToLookup(t => metadata.Types[t].Name, StringComparer.Ordinal);
        var byFileId = typesInScope.ToLookup(t => ScriptFileId.For(metadata.Types[t].Namespace, metadata.Types[t].Name));
        var typeByName = typesInScope.GroupBy(types.Name).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal);

        // Index .cs.meta GUID -> class names + declared UnityEvent field arities from Roslyn syntax, and .dll.meta GUID -> assembly stem
        var csGuidToTypes = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        var csEventFieldArities = new Dictionary<(string TypeName, string FieldName), string[]>();
        var dllGuidToAssembly = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string metaPath in projectFiles.Where(f => f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)))
        {
            var m = MetaGuid.Match(File.ReadAllText(metaPath));
            if (!m.Success) continue;
            string guid = m.Groups[1].Value.ToLowerInvariant();
            string assetPath = metaPath[..^5];
            if (assetPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && File.Exists(assetPath))
            {
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(assetPath));
                var matched = new HashSet<int>();
                var root = tree.GetRoot();
                var fileUsings = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                    .Where(u => u.Alias == null && u.Name != null)
                    .Select(u => u.Name!.ToString())
                    .ToArray();
                foreach (var cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    string name = cls.Identifier.ValueText;
                    string ns = string.Join(".", cls.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));
                    string full = ns.Length == 0 ? name : ns + "." + name;
                    foreach (int t in byFullName[full]) matched.Add(t);
                    if (matched.Count == 0)
                        foreach (int t in bySimpleName[name]) matched.Add(t);
                    foreach (var field in cls.Members.OfType<FieldDeclarationSyntax>())
                    {
                        if (ParseUnityEventArgTypes(field.Declaration.Type, fileUsings, ns, typeByName) is { } argTypes)
                            foreach (var v in field.Declaration.Variables)
                                csEventFieldArities.TryAdd((full, v.Identifier.ValueText), argTypes);
                    }
                }
                if (matched.Count == 0)
                    foreach (int t in bySimpleName[Path.GetFileNameWithoutExtension(assetPath)]) matched.Add(t);
                if (matched.Count != 0) csGuidToTypes[guid] = matched;
            }
            else if (assetPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                dllGuidToAssembly[guid] = Path.GetFileName(assetPath);
            }
        }

        // Discover root methods from .unity and .prefab files
        var rootMethods = new Dictionary<int, string>();
        void AddRoot(int methodIndex, string reason)
        {
            if (registration.Entries[methodIndex] != 0)
                rootMethods.TryAdd(methodIndex, reason);
        }

        IEnumerable<int> ResolveScript(int fileId, string guid)
        {
            if (csGuidToTypes.TryGetValue(guid, out var csTypes)) return csTypes;
            if (dllGuidToAssembly.TryGetValue(guid, out string? asm))
            {
                var inAsm = byFileId[fileId].Where(t => metadata.Images[metadata.TypeImages[t]].Name.Equals(asm, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (inAsm.Length != 0) return inAsm;
            }
            if (fileId != 11500000)
                return byFileId[fileId];
            return [];
        }

        foreach (string path in projectFiles.Where(f =>
            f.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ||
            f.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)))
        {
            string text = File.ReadAllText(path);
            var headers = DocHeader.Matches(text);
            var docScripts = new Dictionary<string, int[]>(StringComparer.Ordinal);
            var docs = new List<(string Id, string Body)>(headers.Count);

            for (int i = 0; i < headers.Count; i++)
            {
                var h = headers[i];
                int start = h.Index + h.Length;
                int end = i + 1 < headers.Count ? headers[i + 1].Index : text.Length;
                string body = text[start..end];
                string id = h.Groups[2].Value;
                docs.Add((id, body));

                if (h.Groups[1].Value == "114")
                {
                    var sm = ScriptRef.Match(body);
                    if (sm.Success && int.TryParse(sm.Groups[1].Value, out int fid))
                    {
                        var resolved = ResolveScript(fid, sm.Groups[2].Value.ToLowerInvariant()).ToArray();
                        if (resolved.Length != 0)
                        {
                            docScripts[id] = resolved;
                            foreach (int t in resolved)
                            {
                                var methods = metadata.Types[t].Methods;
                                for (int m = methods.Start; m < methods.Start + methods.Count; m++)
                                {
                                    if (IsValidLifecycleMethod(metadata, types, typeByName, t, m))
                                        AddRoot(m, $"lifecycle {types.Name(t)}.{metadata.Methods[m].Name}");
                                }
                            }
                        }
                    }
                }
            }

            foreach (var (ownerId, body) in docs)
            {
                if (!body.Contains("m_PersistentCalls:", StringComparison.Ordinal)) continue;
                docScripts.TryGetValue(ownerId, out var ownerTypes);
                var callMatches = PersistentCallItem.Matches(body);
                for (int ci = 0; ci < callMatches.Count; ci++)
                {
                    int start = callMatches[ci].Index;
                    int end = ci + 1 < callMatches.Count ? callMatches[ci + 1].Index : body.Length;
                    string itemBody = body[start..end];
                    string targetFields = callMatches[ci].Groups[1].Value;
                    var fidMatch = FileIdRx.Match(targetFields);
                    if (!fidMatch.Success) continue;
                    string targetId = fidMatch.Groups[1].Value;
                    if (targetId == "0") continue;

                    // Do not treat an external reference ({fileID: ..., guid: ...}) as a local object ID.
                    var extGuid = GuidRx.Match(targetFields);
                    int[]? targetTypes = null;
                    if (extGuid.Success)
                    {
                        if (csGuidToTypes.TryGetValue(extGuid.Groups[1].Value, out var extSet) && extSet.Count == 1)
                            targetTypes = extSet.ToArray();
                    }
                    else if (docScripts.TryGetValue(targetId, out var localTypes) && localTypes.Length == 1)
                    {
                        targetTypes = localTypes;
                    }
                    if (targetTypes == null) continue;

                    var methodMatch = MethodNameRx.Match(itemBody);
                    if (!methodMatch.Success) continue;
                    string methodName = methodMatch.Groups[1].Value.Trim().Trim('\'', '"');
                    if (methodName.Length == 0) continue;

                    int mode = ModeRx.Match(itemBody) is { Success: true } mm && int.TryParse(mm.Groups[1].Value, out int parsedMode) ? parsedMode : 0;
                    string? objectArgType = ObjectArgTypeRx.Match(itemBody) is { Success: true } ot
                        ? ot.Groups[1].Value.Trim().Trim('\'', '"').Split(',')[0].Trim()
                        : null;
                    string[]? dynamicParamTypes = ResolveDynamicEventParams(body, start, ownerTypes, metadata, types, csEventFieldArities);

                    int targetType = targetTypes[0];
                    var methods = metadata.Types[targetType].Methods;
                    List<int> compatible = [];
                    for (int m = methods.Start; m < methods.Start + methods.Count; m++)
                    {
                        if (metadata.Methods[m].Name != methodName) continue;
                        if (!IsCompatibleUnityEventListener(metadata, types, typeByName, m, mode, objectArgType, dynamicParamTypes)) continue;
                        compatible.Add(m);
                    }
                    if (compatible.Count == 1)
                        AddRoot(compatible[0], $"UnityEvent {types.Name(targetType)}.{methodName}");
                }
            }
        }

        if (rootMethods.Count == 0) return [];

        string MethodKey(int m) => $"{metadata.Images[metadata.TypeImages[metadata.Methods[m].Owner]].Name}!0x{metadata.Methods[m].Token:X8}";

        // Native call graph over concrete methods in scope
        var entriesByAddress = Enumerable.Range(0, metadata.Methods.Length)
            .Where(m => registration.Entries[m] != 0)
            .ToLookup(m => registration.Entries[m]);
        var sorted = registration.Entries.Concat(registration.SpecEntries).Where(a => a != 0).Distinct().Order().ToArray();
        var traceCache = new Dictionary<ulong, int[]>();

        int[] Callees(int m)
        {
            ulong entry = registration.Entries[m];
            if (entry == 0) return [];
            if (traceCache.TryGetValue(entry, out var cached)) return cached;
            var trace = PhysicalMethods.Trace(image, entry, sorted);
            var targets = new HashSet<int>();
            foreach (var op in trace.Instructions)
            {
                if (op.FlowControl == FlowControl.Call)
                {
                    foreach (int callee in entriesByAddress[op.NearBranchTarget])
                        if (callee != m) targets.Add(callee);
                }
            }
            foreach (ulong tail in trace.TailTargets.Values)
            {
                foreach (int callee in entriesByAddress[tail])
                    if (callee != m) targets.Add(callee);
            }
            return traceCache[entry] = targets.Order().ToArray();
        }

        // BFS from all roots (ordered deterministically by method key)
        var distance = new Dictionary<int, int>();
        var parent = new Dictionary<int, int>();
        var rootLabel = new Dictionary<int, string>();
        var queue = new Queue<int>();

        foreach (var (m, reason) in rootMethods.OrderBy(kv => MethodKey(kv.Key), StringComparer.Ordinal))
        {
            distance[m] = 0;
            rootLabel[m] = reason;
            queue.Enqueue(m);
        }

        while (queue.TryDequeue(out int current))
        {
            int nextDist = distance[current] + 1;
            foreach (int callee in Callees(current))
            {
                if (distance.ContainsKey(callee)) continue;
                distance[callee] = nextDist;
                parent[callee] = current;
                rootLabel[callee] = rootLabel[current];
                queue.Enqueue(callee);
            }
        }

        var entries = new List<FrontierEntry>();
        foreach (var (m, dist) in distance)
        {
            string key = MethodKey(m);
            if (openKeys != null && !openKeys.Contains(key)) continue;
            var pathKeys = new List<string>();
            int cur = m;
            while (true)
            {
                pathKeys.Add(MethodKey(cur));
                if (!parent.TryGetValue(cur, out int prev)) break;
                cur = prev;
            }
            pathKeys.Reverse();
            entries.Add(new(dist, key, rootLabel[m], pathKeys.ToArray()));
        }

        return entries
            .OrderBy(e => e.Distance)
            .ThenBy(e => e.MethodKey, StringComparer.Ordinal)
            .ToArray();
    }

    static bool ScopeCovers(string reportScope, SortedSet<string> filters)
    {
        if (reportScope == "all") return true;
        if (filters.Count == 0) return false;
        if (!reportScope.StartsWith("assemblies:", StringComparison.Ordinal) ||
            reportScope.Contains(';', StringComparison.Ordinal))
            return false;
        var covered = reportScope["assemblies:".Length..]
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Uri.UnescapeDataString)
            .ToHashSet(StringComparer.Ordinal);
        return filters.All(covered.Contains);
    }

    static (HashSet<string> Methods, HashSet<string> Types) GetKeysInScope(Metadata metadata, string reportScope)
    {
        HashSet<string>? covered = null;
        if (reportScope != "all")
        {
            covered = reportScope["assemblies:".Length..]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Uri.UnescapeDataString)
                .ToHashSet(StringComparer.Ordinal);
        }
        var methods = new HashSet<string>(StringComparer.Ordinal);
        for (int m = 0; m < metadata.Methods.Length; m++)
        {
            string img = metadata.Images[metadata.TypeImages[metadata.Methods[m].Owner]].Name;
            if (covered == null || covered.Contains(img))
                methods.Add($"{img}!0x{metadata.Methods[m].Token:X8}");
        }
        var typeKeys = new HashSet<string>(StringComparer.Ordinal);
        for (int t = 0; t < metadata.Types.Length; t++)
        {
            string img = metadata.Images[metadata.TypeImages[t]].Name;
            if (covered == null || covered.Contains(img))
                typeKeys.Add($"{img}!0x{metadata.Types[t].Token:X8}");
        }
        return (methods, typeKeys);
    }

    static readonly Dictionary<string, string> KnownUnitySimpleTypes = new(StringComparer.Ordinal)
    {
        ["PointerEventData"] = "UnityEngine.EventSystems.PointerEventData",
        ["BaseEventData"] = "UnityEngine.EventSystems.BaseEventData",
        ["AxisEventData"] = "UnityEngine.EventSystems.AxisEventData",
        ["Object"] = "UnityEngine.Object",
        ["GameObject"] = "UnityEngine.GameObject",
        ["Transform"] = "UnityEngine.Transform",
        ["Component"] = "UnityEngine.Component",
        ["Texture"] = "UnityEngine.Texture",
        ["Texture2D"] = "UnityEngine.Texture2D",
        ["Sprite"] = "UnityEngine.Sprite",
        ["AudioClip"] = "UnityEngine.AudioClip",
        ["Vector2"] = "UnityEngine.Vector2",
        ["Vector3"] = "UnityEngine.Vector3",
        ["Color"] = "UnityEngine.Color"
    };

    static string[]? ParseUnityEventArgTypes(TypeSyntax typeSyntax, string[] usings, string enclosingNs, Dictionary<string, int> typeByName)
    {
        string ResolveTypeName(string raw)
        {
            string trimmed = raw.Trim();
            if (trimmed.EndsWith("[]", StringComparison.Ordinal))
                return ResolveTypeName(trimmed[..^2]) + "[]";
            switch (trimmed)
            {
                case "int": return "System.Int32";
                case "float": return "System.Single";
                case "double": return "System.Double";
                case "bool": return "System.Boolean";
                case "string": return "System.String";
                case "object": return "System.Object";
            }
            if (trimmed.Contains('.')) return trimmed;
            if (enclosingNs.Length != 0 && typeByName.ContainsKey($"{enclosingNs}.{trimmed}"))
                return $"{enclosingNs}.{trimmed}";
            // 1. Prefer exact match in metadata type table across using directives
            foreach (string u in usings)
            {
                string candidate = $"{u}.{trimmed}";
                if (typeByName.ContainsKey(candidate))
                    return candidate;
            }
            // 2. Match known Unity types when their namespace is imported
            if (KnownUnitySimpleTypes.TryGetValue(trimmed, out string? knownFull))
            {
                string knownNs = knownFull[..knownFull.LastIndexOf('.')];
                if (usings.Contains(knownNs, StringComparer.Ordinal))
                    return knownFull;
            }
            return trimmed;
        }
        if (typeSyntax is QualifiedNameSyntax qn) typeSyntax = qn.Right;
        if (typeSyntax is IdentifierNameSyntax { Identifier.ValueText: "UnityEvent" or "ButtonClickedEvent" })
            return [];
        if (typeSyntax is GenericNameSyntax { Identifier.ValueText: "UnityEvent" } gen)
            return gen.TypeArgumentList.Arguments.Select(a => ResolveTypeName(a.ToString())).ToArray();
        return null;
    }

    static string FormatStorageType(StorageType sig, Metadata metadata, RuntimeTypes types, int depth = 0)
    {
        if (depth > 8) return "";
        switch (sig.Code)
        {
            case 2: return "System.Boolean";
            case 3: return "System.Char";
            case 4: return "System.SByte";
            case 5: return "System.Byte";
            case 6: return "System.Int16";
            case 7: return "System.UInt16";
            case 8: return "System.Int32";
            case 9: return "System.UInt32";
            case 10: return "System.Int64";
            case 11: return "System.UInt64";
            case 12: return "System.Single";
            case 13: return "System.Double";
            case 14: return "System.String";
            case 28: return "System.Object";
            case 0x11 or 0x12 when sig.Definition >= 0:
                return types.Name(sig.Definition);
            case 0x1D when sig.Arguments is [var elem]:
            {
                string inner = FormatStorageType(elem, metadata, types, depth + 1);
                return inner.Length == 0 ? "" : inner + "[]";
            }
            case 0x14 when sig.Arguments is [var elem] && sig.Rank > 0:
            {
                string inner = FormatStorageType(elem, metadata, types, depth + 1);
                return inner.Length == 0 ? "" : $"{inner}[{new string(',', sig.Rank - 1)}]";
            }
            case 0x15 when sig.Definition >= 0 && sig.Arguments is { Length: > 0 }:
            {
                var parts = sig.Arguments.Select(a => FormatStorageType(a, metadata, types, depth + 1)).ToArray();
                return parts.Any(string.IsNullOrEmpty) ? "" : $"{types.Name(sig.Definition)}<{string.Join(",", parts)}>";
            }
            default:
                return "";
        }
    }

    static string[]? ResolveDynamicEventParams(
        string docBody,
        int callOffset,
        int[]? ownerTypes,
        Metadata metadata,
        RuntimeTypes types,
        Dictionary<(string TypeName, string FieldName), string[]> csEventFieldArities)
    {
        string prefix = docBody[..callOffset];
        int pcIdx = prefix.LastIndexOf("m_PersistentCalls:", StringComparison.Ordinal);
        if (pcIdx < 0) return null;
        string before = prefix[..pcIdx].TrimEnd();
        int lineStart = before.LastIndexOf('\n') + 1;
        string fieldLine = before[lineStart..].Trim();
        int colon = fieldLine.IndexOf(':');
        if (colon <= 0) return null;
        string fieldName = fieldLine[..colon].Trim();

        // 1. Prefer structured native metadata field signature (UnityEvent / UnityEvent`1..4) first, then project C# source.
        if (ownerTypes is [int ownerType])
        {
            var fields = metadata.Types[ownerType].Fields;
            for (int f = fields.Start; f < fields.Start + fields.Count; f++)
            {
                if (metadata.Fields[f].Name != fieldName) continue;
                var sig = types.StorageSignature(metadata.Fields[f].Type);
                if (sig != null && sig.Definition >= 0)
                {
                    string defName = types.Name(sig.Definition);
                    if (defName is "UnityEngine.Events.UnityEvent" or "UnityEngine.UI.Button+ButtonClickedEvent")
                        return [];
                    if (defName is "UnityEngine.Events.UnityEvent`1" or "UnityEngine.Events.UnityEvent`2" or "UnityEngine.Events.UnityEvent`3" or "UnityEngine.Events.UnityEvent`4" &&
                        sig.Arguments != null)
                    {
                        var formatted = sig.Arguments.Select(a => FormatStorageType(a, metadata, types)).ToArray();
                        if (formatted.All(s => s.Length != 0)) return formatted;
                    }
                }
            }
            string ownerName = types.Name(ownerType);
            if (csEventFieldArities.TryGetValue((ownerName, fieldName), out var csArgs))
                return csArgs;
        }
        // 2. Built-in Unity UI Button.onClick
        if (fieldName is "m_OnClick" or "onClick") return [];
        return null;
    }

    static bool ImplementsInterface(int typeIndex, string requiredInterface, Metadata metadata, RuntimeTypes types, Dictionary<string, int> typeByName)
    {
        var visited = new HashSet<int>();
        int current = typeIndex;
        while (current >= 0 && visited.Add(current))
        {
            var td = metadata.Types[current];
            for (int i = 0; i < td.Interfaces.Count; i++)
            {
                string iface = types.Type(metadata.Interfaces[td.Interfaces.Start + i]);
                if (iface == requiredInterface) return true;
            }
            if (td.Parent < 0 || !typeByName.TryGetValue(types.Type(td.Parent), out current))
                break;
        }
        return false;
    }

    static bool IsValidLifecycleMethod(Metadata metadata, RuntimeTypes types, Dictionary<string, int> typeByName, int ownerType, int methodIndex)
    {
        var method = metadata.Methods[methodIndex];
        if ((method.Flags & 0x10) != 0) return false; // Must be instance method (not Static).
        string ret = types.Type(method.Result);
        bool coroutineAllowed = method.Name is "Start" or "OnPointerClick" || PhysicsCallbackParamTypes.ContainsKey(method.Name);
        if (ret != "System.Void" && !(coroutineAllowed && ret == "System.Collections.IEnumerator"))
            return false;
        if (ZeroArgLifecycleMethods.Contains(method.Name)) return method.Parameters.Count == 0;
        if (PhysicsCallbackParamTypes.TryGetValue(method.Name, out string? expectedPhysicsParam))
        {
            if (method.Parameters.Count == 0) return true;
            return method.Parameters.Count == 1 && types.Type(metadata.Parameters[method.Parameters.Start].Type) == expectedPhysicsParam;
        }
        foreach (var (cbName, ev) in EventSystemCallbacks)
        {
            string shortIface = ev.InterfaceName[(ev.InterfaceName.LastIndexOf('.') + 1)..];
            bool isExplicit = method.Name == $"{ev.InterfaceName}.{cbName}" || method.Name == $"{shortIface}.{cbName}";
            bool isImplicit = method.Name == cbName;
            if (!isExplicit && !isImplicit) continue;
            if (method.Parameters.Count != 1 ||
                types.Type(metadata.Parameters[method.Parameters.Start].Type) != ev.ParamType ||
                !ImplementsInterface(ownerType, ev.InterfaceName, metadata, types, typeByName))
                return false;
            if (isImplicit)
            {
                // If the type declares an explicit interface implementation for this callback, root ONLY the explicit one.
                var siblingMethods = metadata.Types[ownerType].Methods;
                for (int s = siblingMethods.Start; s < siblingMethods.Start + siblingMethods.Count; s++)
                {
                    var sm = metadata.Methods[s];
                    if ((sm.Flags & 0x10) == 0 &&
                        (sm.Name == $"{ev.InterfaceName}.{cbName}" || sm.Name == $"{shortIface}.{cbName}") &&
                        sm.Parameters.Count == 1 &&
                        types.Type(metadata.Parameters[sm.Parameters.Start].Type) == ev.ParamType)
                        return false;
                }
            }
            return true;
        }
        return false;
    }

    static bool IsCompatibleUnityEventListener(
        Metadata metadata,
        RuntimeTypes types,
        Dictionary<string, int> typeByName,
        int methodIndex,
        int mode,
        string? objectArgType,
        string[]? dynamicParamTypes)
    {
        if (mode is < 0 or > 6) return false;
        var method = metadata.Methods[methodIndex];
        if (types.Type(method.Result) != "System.Void") return false;
        int count = method.Parameters.Count;
        return mode switch
        {
            0 => dynamicParamTypes != null && count == dynamicParamTypes.Length &&
                 Enumerable.Range(0, count).All(i => types.Type(metadata.Parameters[method.Parameters.Start + i].Type) == dynamicParamTypes[i]),
            1 => count == 0,
            2 => count == 1 && IsCompatibleObjectArg(types.Type(metadata.Parameters[method.Parameters.Start].Type), types.IsReference(metadata.Parameters[method.Parameters.Start].Type), objectArgType, metadata, types, typeByName),
            3 => count == 1 && types.Type(metadata.Parameters[method.Parameters.Start].Type) == "System.Int32",
            4 => count == 1 && types.Type(metadata.Parameters[method.Parameters.Start].Type) == "System.Single",
            5 => count == 1 && types.Type(metadata.Parameters[method.Parameters.Start].Type) == "System.String",
            6 => count == 1 && types.Type(metadata.Parameters[method.Parameters.Start].Type) == "System.Boolean",
            _ => false
        };
    }

    static bool IsCompatibleObjectArg(
        string paramType,
        bool isRef,
        string? objectArgType,
        Metadata metadata,
        RuntimeTypes types,
        Dictionary<string, int> typeByName)
    {
        if (!isRef || paramType == "System.String") return false;
        if (string.IsNullOrWhiteSpace(objectArgType)) return paramType is "UnityEngine.Object" or "System.Object";
        if (paramType == objectArgType || paramType == "System.Object") return true;

        // Walk metadata base classes & interfaces + known UnityEngine hierarchy
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var work = new Stack<string>();
        work.Push(objectArgType);
        while (work.TryPop(out string? current))
        {
            if (!visited.Add(current)) continue;
            if (current == paramType) return true;
            if (UnityEngineBaseTypes.TryGetValue(current, out string? engineBase))
                work.Push(engineBase);
            if (typeByName.TryGetValue(current, out int tIdx))
            {
                var td = metadata.Types[tIdx];
                if (td.Parent >= 0) work.Push(types.Type(td.Parent));
                for (int i = 0; i < td.Interfaces.Count; i++)
                    work.Push(types.Type(metadata.Interfaces[td.Interfaces.Start + i]));
            }
        }
        return false;
    }

    public static void Write(TextWriter output, FrontierEntry[] frontier)
    {
        output.WriteLine("Frontier:");
        foreach (var entry in frontier)
        {
            if (entry.Distance == 0)
                output.WriteLine($"  distance 0 {entry.MethodKey} (root {entry.RootReason})");
            else
                output.WriteLine($"  distance {entry.Distance} {entry.MethodKey} (path {string.Join(" -> ", entry.Path)})");
        }
    }
}

using System.Reflection.Metadata;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

sealed partial class UnityAssetAudit
{
    const string GuidPattern = @"[0-9a-fA-F]{32}";
    static readonly Regex MetaGuid = new($@"(?m)^guid:[ \t]*({GuidPattern})[ \t]*\r?$");
    static readonly Regex Document = new(@"(?m)^--- !u!(\d+) &(-?\d+)(?: stripped)?[ \t]*\r?$");
    static readonly Regex Motion = new(@"(?m)^[ \t]*(?:- )?m_Motion:[ \t]*(\{[^}]*\})");
    readonly ILookup<string, string> assets;
    readonly HashSet<string> specGuids = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> eventAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "Assembly-CSharp", "Assembly-CSharp-firstpass", "mscorlib", "netstandard"
    };
    readonly bool addressables;
    readonly string qualityPath;
    readonly PlayerData? original;
    internal BuiltInPackageGuids.PackageFolder[] Packages { get; }
    readonly bool completeSources;
    readonly ILookup<string, IMethodSymbol> receivers;
    readonly ILookup<string, (INamedTypeSymbol Type, string Assembly)> namedTypes;
    readonly Dictionary<string, INamedTypeSymbol> scriptTypes = new(StringComparer.Ordinal);
    readonly HashSet<INamedTypeSymbol> dynamicComponents = new(SymbolEqualityComparer.Default);
    readonly ILookup<string, AnimationTarget> animationTargets;
    internal static readonly MetadataReference? CoreRef = CreateCoreReference();

    static unsafe MetadataReference? CreateCoreReference() =>
        typeof(object).Assembly.TryGetRawMetadata(out byte* blob, out int length)
            ? AssemblyMetadata.Create(ModuleMetadata.CreateFromMetadata((nint)blob, length)).GetReference()
            : null;

    public CSharpCompilation Sources { get; }

    sealed record SceneObject(string Kind, string Body);
    sealed record AnimationTarget(string Site, INamedTypeSymbol?[] Components);

    internal static ILookup<string, string> AssetsByGuid(IEnumerable<string> files) =>
        files.Where(path => path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) &&
            (File.Exists(path[..^5]) || Directory.Exists(path[..^5])))
            .Select(path => (Guid: MetaGuid.Match(File.ReadAllText(path)).Groups[1].Value, Path: path[..^5]))
            .Where(entry => entry.Guid.Length != 0)
            .ToLookup(entry => entry.Guid, entry => entry.Path, StringComparer.OrdinalIgnoreCase);

    public UnityAssetAudit(string root, string[] files, string? spec, Action<string, string, string> finding, string? packageCache, PlayerData? original = null)
    {
        this.original = original;
        projectRoot = root;
        assets = AssetsByGuid(files);
        addressables = spec != null || files.Any(path =>
            Path.GetFileName(Path.GetDirectoryName(path)) == "AssetGroups" &&
            Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path))) is "AddressableAssetsData" or "AddressableAssetData" &&
            path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase));
        if (spec != null) LoadSpec(spec, specGuids);
        qualityPath = Path.Combine(root, "ProjectSettings", "QualitySettings.asset");
        string settings = Path.Combine(root, "ProjectSettings", "ProjectSettings.asset");
        LinearColorSpace = files.Contains(settings) && Scalar(Field(File.ReadAllText(settings), "m_ActiveColorSpace")) == "1";
        var trees = files.Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path)).ToArray();
        Sources = CSharpCompilation.Create("ProjectScripts", trees,
            references: CoreRef == null ? [] : [CoreRef]);
        var assemblies = files.Where(path => path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
            .Select(path => (Directory: Path.GetDirectoryName(path)!, Name: AssemblyName(path))).ToArray();
        eventAssemblies.UnionWith(assemblies.Select(entry => entry.Name));
        Packages = BuiltInPackageGuids.SelectProjectPackages(root, packageCache);
        var packages = Packages.SelectMany(p => p.Files).ToArray();
        packageScripts = IndexPackageScripts(packages);
        urp = ReadUrpPackage(root, Packages);
        foreach (string path in files.Where(path => Ends(path, ".dll")).Concat(packages))
        {
            if (Ends(path, ".asmdef")) eventAssemblies.Add(AssemblyName(path));
            if (!Ends(path, ".dll")) continue;
            try
            {
                if (System.Reflection.AssemblyName.GetAssemblyName(path).Name is string name) eventAssemblies.Add(name);
            }
            catch (BadImageFormatException) { }
        }
        List<(INamedTypeSymbol Type, string Assembly, string Path)> types = [];
        List<IMethodSymbol> methods = [];
        foreach (var tree in trees)
        {
            var model = Sources.GetSemanticModel(tree);
            var nodes = tree.GetRoot().DescendantNodes().ToArray();
            CheckScript(model, nodes, finding);
            var declarations = nodes.OfType<ClassDeclarationSyntax>()
                .Where(type => type.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax).ToArray();
            string name = Path.GetFileNameWithoutExtension(tree.FilePath);
            var named = declarations.Where(type => type.Identifier.ValueText == name).ToArray();
            var candidates = named.Length == 0 ? declarations : named;
            if (candidates is [var type] && model.GetDeclaredSymbol(type) is INamedTypeSymbol symbol)
                scriptTypes.Add(tree.FilePath, symbol);
            string assembly = assemblies.Where(entry => AssetPaths.Contains(entry.Directory, tree.FilePath))
                .OrderByDescending(entry => entry.Directory.Length).Select(entry => entry.Name).FirstOrDefault()
                ?? DefaultAssembly(root, tree.FilePath);
            foreach (var node in nodes.OfType<BaseTypeDeclarationSyntax>())
                if (model.GetDeclaredSymbol(node) is INamedTypeSymbol declared) types.Add((declared, assembly, tree.FilePath));
            foreach (var node in nodes.OfType<MethodDeclarationSyntax>())
                if (model.GetDeclaredSymbol(node) is IMethodSymbol method) methods.Add(method);
        }
        receivers = methods.ToLookup(method => method.Name, StringComparer.Ordinal);
        namedTypes = types.Select(entry => (entry.Type, entry.Assembly)).Distinct()
            .ToLookup(entry => TypeName(entry.Type), StringComparer.Ordinal);
        if (original?.Orders.Count > 0) CheckExecutionOrders(original, types, finding);
        var simpleTypes = types.Select(entry => entry.Type).Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .ToLookup(type => type.Name, StringComparer.Ordinal);
        CollectDynamicComponents(trees, simpleTypes);
        completeSources = trees.Length > 0 && !trees.Any(tree => tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) &&
            !files.Any(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase) && !File.Exists(path[..^5])) &&
            !types.Any(entry => MissingBase(entry.Type.BaseType));
        animationTargets = FindAnimationTargets(root, files).ToLookup(entry => entry.Clip, entry => entry.Target, StringComparer.Ordinal);
    }

    static void CheckScript(SemanticModel model, SyntaxNode[] nodes, Action<string, string, string> finding)
    {
        void Report(SyntaxNode site, string code, string detail) =>
            finding(model.SyntaxTree.FilePath, code, $"Line {site.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {detail}");

        static string? UnityBase(ITypeSymbol? type)
        {
            for (var current = type; current?.BaseType is { } parent; current = parent)
            {
                if (parent.Name is not ("MonoBehaviour" or "ScriptableObject")) continue;
                if (parent.TypeKind == TypeKind.Error)
                {
                    if (current.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ClassDeclarationSyntax declaration &&
                        declaration.BaseList?.Types.Any(b => UnityName(b.Type, b.Type.ToString()) == parent.Name) == true))
                        return parent.Name;
                }
                else if (parent.ContainingNamespace.ToDisplayString() == "UnityEngine") return parent.Name;
            }
            return null;
        }

        foreach (var creation in nodes.OfType<BaseObjectCreationExpressionSyntax>())
        {
            var type = model.GetTypeInfo(creation).Type;
            if (UnityBase(type) is not { } parent) continue;
            string factory = parent == "MonoBehaviour" ? "AddComponent" : "CreateInstance";
            Report(creation, "UNITY_OBJECT_NEW", $"Use {factory} for {type}.");
        }

        static bool MainThreadType(string? owner) =>
            owner is "RenderSettings" or "Shader" or "GameObject" or "Material" or "Resources" or "Camera" or "Application" or
                "Texture" or "Texture2D" or "Texture3D" or "Texture2DArray" or "Cubemap" or "CubemapArray" or
                "RenderTexture" or "CustomRenderTexture" or "SparseTexture" or "WebCamTexture";

        foreach (var destructor in nodes.OfType<DestructorDeclarationSyntax>())
        foreach (var node in destructor.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
        {
            if (node is BaseObjectCreationExpressionSyntax creation)
            {
                var created = model.GetTypeInfo(creation).Type;
                string? typeName = created?.ContainingNamespace?.ToDisplayString() == "UnityEngine" ? created.Name :
                    created?.TypeKind == TypeKind.Error && creation is ObjectCreationExpressionSyntax explicitNew ?
                        UnityName(creation, explicitNew.Type.ToString()) : null;
                if (MainThreadType(typeName)) Report(creation, "UNITY_FINALIZER_API", $"Do not create UnityEngine.{typeName} in a finalizer.");
                continue;
            }
            if (node is not SimpleNameSyntax member || member.Ancestors().OfType<InvocationExpressionSyntax>()
                .Any(i => i.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" })) continue;
            var receiver = member.Parent switch
            {
                MemberAccessExpressionSyntax access when access.Name == member => access.Expression,
                MemberBindingExpressionSyntax => member.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression,
                _ => null
            };
            var symbol = model.GetSymbolInfo(member).Symbol;
            string name = member.Identifier.ValueText;
            string? owner = null;
            if (symbol is IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol)
            {
                if (symbol is IFieldSymbol { IsConst: true }) continue;
                if (symbol.ContainingType?.ContainingNamespace?.ToDisplayString() == "UnityEngine") owner = symbol.ContainingType.Name;
            }
            else if (receiver != null)
            {
                var type = model.GetTypeInfo(receiver).Type;
                if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [var underlying] })
                    type = underlying;
                if (type == null || type.TypeKind == TypeKind.Error)
                {
                    var declaration = model.GetSymbolInfo(receiver).Symbol?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
                    var declaredType = declaration switch
                    {
                        VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variable } => variable.Type,
                        PropertyDeclarationSyntax property => property.Type,
                        _ => null
                    };
                    owner = declaredType != null ? UnityName(declaredType, declaredType.ToString()) : UnityName(receiver, receiver.ToString());
                }
                else if (type.ContainingNamespace?.ToDisplayString() == "UnityEngine") owner = type.Name;
            }
            else if (name.StartsWith("Destroy", StringComparison.Ordinal) && member.Parent is InvocationExpressionSyntax &&
                UnityBase(model.GetEnclosingSymbol(member.SpanStart)?.ContainingType) != null)
                owner = "Object";
            if (MainThreadType(owner) || owner == "Object" && name.StartsWith("Destroy", StringComparison.Ordinal))
                Report(member, "UNITY_FINALIZER_API", $"Do not use UnityEngine.{owner}.{name} in a finalizer.");
        }
    }

    static string? UnityName(SyntaxNode site, string name)
    {
        name = name.Replace("global::", "", StringComparison.Ordinal).TrimEnd('?');
        if (name.StartsWith("UnityEngine.", StringComparison.Ordinal)) return name[12..];
        foreach (var import in site.Ancestors().SelectMany(node => node switch
        {
            CompilationUnitSyntax unit => unit.Usings,
            BaseNamespaceDeclarationSyntax space => space.Usings,
            _ => default
        }))
        {
            if (import.Alias == null && import.Name?.ToString() == "UnityEngine") return name;
            if (import.Alias?.Name.Identifier.ValueText == name && import.Name?.ToString() is { } target &&
                target.StartsWith("UnityEngine.", StringComparison.Ordinal)) return target[12..];
        }
        return null;
    }

    static string DefaultAssembly(string root, string path)
    {
        bool Under(string folder) => AssetPaths.Contains(Path.Combine(root, "Assets", folder), path);
        return Under("Plugins") || Under("Standard Assets") || Under("Pro Standard Assets")
            ? "Assembly-CSharp-firstpass" : "Assembly-CSharp";
    }

    internal static string AssemblyName(string path)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("name", out var name) &&
                name.ValueKind == JsonValueKind.String) return name.GetString() ?? "";
        }
        catch (JsonException) { }
        return "";
    }

    public void Check(string path, string extension, string text, Action<string, string, string> finding)
    {
        void Add(string code, string detail) => finding(path, code, detail);
        if (extension == ".mat")
        {
            if (LinearColorSpace) CheckMaterialTextures(text, Add);
            return;
        }
        CheckCrossPlatformAssets(path, extension, text);
        if (original != null && extension == ".asset")
        {
            if (path == qualityPath) CheckPipelines(text, original, Add);
            if (text.Contains("m_FaceInfo:") || text.Contains("m_AtlasWidth:")) CheckFaces(text, original, Add);
        }
        if (extension == ".asset" && urp != null && text.Contains("m_RendererFeatures:"))
            CheckRendererFeatures(text, Add);
        if (extension is ".unity" or ".prefab" && (packageScripts.Count > 0 || urp != null) && text.Contains("m_Script:"))
            CheckPackageFields(text, Add);
        if (extension == ".asset" && (text.Contains("m_Texture:") || text.Contains("texture:"))) CheckColorLookup(text, Add);
        if (extension is ".unity" or ".prefab" && text.Contains("m_RenderingLayerMask:")) CheckLights(text, Add);
        if (extension == ".anim")
            foreach (string events in Blocks(text, "m_Events"))
                foreach (Match match in Regex.Matches(events, @"(?m)^[ \t]*(?:- )?functionName:[ \t]*([^\r\n]*)"))
                {
                    string method = Scalar(match.Groups[1].Value);
                    if (method.Length == 0) continue;
                    if (animationTargets.Contains(path))
                    {
                        if (!HasDynamicReceiver(method))
                            foreach (var target in animationTargets[path])
                                if (target.Components.All(type => type != null &&
                                    HasMethod(type, method, AnimationReceiver) == false))
                                    Add("ANIM_EVENT_MISSING_RECEIVER", $"{method} on {target.Site}");
                    }
                    else if (completeSources && receivers[method].All(candidate => AnimationReceiver(candidate) == false))
                        Add("ANIM_EVENT_MISSING_RECEIVER", method);
                }

        if (extension == ".controller")
        {
            var objects = Objects(text);
            foreach (Match match in Motion.Matches(text))
            {
                string motion = match.Groups[1].Value, guid = ReferenceGuid(motion), id = ReferenceId(motion);
                if (!EmptyGuid(guid))
                {
                    if (!assets.Contains(guid)) Add("CONTROLLER_BROKEN_REF", guid);
                }
                else if (id.Length != 0 && id != "0" && !objects.ContainsKey(id))
                    Add("CONTROLLER_BROKEN_REF", $"Local motion fileID {id} is missing.");
            }
        }

        if (text.Contains("m_SharedData:", StringComparison.Ordinal))
            foreach (Match match in Regex.Matches(text, @"(?m)^[ \t]*(?:- )?m_SharedData:[ \t]*(\{[^}]*\})"))
            {
                string guid = ReferenceGuid(match.Groups[1].Value);
                if (guid.Length != 0 && !SharedDataExists(guid, ReferenceId(match.Groups[1].Value)))
                    Add("LOCALIZATION_SHARED_DATA_MISSING", guid);
            }

        if (addressables)
            foreach (Match match in Regex.Matches(text, $@"(?m)^[ \t]*(?:- )?m_AssetGUID:[ \t]*['""]?({GuidPattern})\b"))
            {
                string guid = match.Groups[1].Value;
                if (!EmptyGuid(guid) && !assets.Contains(guid) && !specGuids.Contains(guid)) Add("ADDRESSABLE_GUID_MISSING", guid);
            }

        if (path == qualityPath) CheckQuality(text, Add);
        if (MountedScripts.IsScriptAsset(extension) && text.Contains("m_TargetAssemblyTypeName:", StringComparison.Ordinal))
            CheckEventAssemblies(text, Add);
        if (text.Contains("m_PersistentCalls:", StringComparison.Ordinal)) CheckEvents(text, Add);
    }

    bool SharedDataExists(string guid, string id)
    {
        if (AssetPath(guid) is not { } path || !Ends(path, ".asset") || !File.Exists(path)) return false;
        using var reader = File.OpenText(path);
        if (reader.Peek() is not ('%' or '-')) return reader.Peek() != -1;
        var objects = Objects(reader.ReadToEnd());
        return objects.TryGetValue(id, out var data) && data.Kind == "114" &&
            (data.Body.Contains("m_TableCollectionName:", StringComparison.Ordinal) ||
             data.Body.Contains("SharedTableData", StringComparison.Ordinal));
    }

    IEnumerable<(string Clip, AnimationTarget Target)> FindAnimationTargets(string root, string[] files)
    {
        if (!files.Any(path => Ends(path, ".anim"))) yield break;
        Dictionary<string, string[]> controllers = new(StringComparer.Ordinal);
        foreach (var path in files.Where(path => Ends(path, ".controller")))
            controllers.Add(path, Motion.Matches(File.ReadAllText(path))
                .Select(match => AssetPath(ReferenceGuid(match.Groups[1].Value))).OfType<string>()
                .Where(clip => Ends(clip, ".anim")).Distinct().ToArray());
        foreach (var path in files.Where(path => Ends(path, ".unity") || Ends(path, ".prefab")))
        {
            var objects = Objects(File.ReadAllText(path));
            foreach (var (componentId, entry) in objects.Where(item => item.Value.Kind is "95" or "111"))
            {
                string gameObject = ReferenceId(Field(entry.Body, "m_GameObject"));
                if (gameObject.Length == 0 || gameObject == "0") continue;
                IEnumerable<string> clips = [];
                if (entry.Kind == "95" && AssetPath(ReferenceGuid(Field(entry.Body, "m_Controller"))) is { } controller)
                    clips = controllers.GetValueOrDefault(controller) ?? [];
                if (entry.Kind == "111")
                    clips = BlockAndField(entry.Body, "m_Animations").Append(Field(entry.Body, "m_Animation"))
                        .SelectMany(value => Regex.Matches(value, $@"\bguid:[ \t]*({GuidPattern})\b"))
                        .Select(match => AssetPath(match.Groups[1].Value)).OfType<string>().Where(clip => Ends(clip, ".anim"));
                var boundClips = clips.Distinct().ToArray();
                if (boundClips.Length == 0) continue;
                string[] ids = objects.GetValueOrDefault(gameObject) is { Kind: "1" } owner ? [.. ComponentIds(owner.Body)] : [];
                var components = ids.Select(id => objects.GetValueOrDefault(id)).ToArray();
                INamedTypeSymbol?[] targets = ids.Contains(componentId) && components.All(component => component != null)
                    ? [.. components.OfType<SceneObject>().Where(component => component.Kind == "114").Select(ScriptType)]
                    : [null];
                foreach (string clip in boundClips)
                    yield return (clip, new($"{Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/')} fileID {gameObject}", targets));
            }
        }
    }

    internal static (HashSet<string> Shaders, HashSet<string> Textures) UiBindings(string[] files)
    {
        HashSet<string> materials = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> textures = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> shaders = new(StringComparer.OrdinalIgnoreCase);

        static void Add(HashSet<string> set, string value)
        {
            string guid = ReferenceGuid(value);
            if (!EmptyGuid(guid) && ReferenceId(value) is not ("" or "0")) set.Add(guid);
        }

        static bool Graphic(string body) =>
            ReferenceGuid(Field(body, "m_Script")).ToLowerInvariant() is "fe87c0e1cc204ed48ad3b37840f39efc" or "5f7201a12d95ffc409449d95f23cf332" ||
            Regex.IsMatch(Field(body, "m_EditorClassIdentifier"), @"(?:^|::)UnityEngine\.UI\.(?:Graphic|MaskableGraphic|Image|RawImage|Text)$");

        foreach (var path in files.Where(p => Ends(p, ".unity") || Ends(p, ".prefab")))
        {
            string text = File.ReadAllText(path);
            if (!text.Contains("m_Material") && !text.Contains("m_Sprite:") && !text.Contains("m_Texture:")) continue;
            var components = Objects(text).Values;
            var owners = components.Where(c => c.Kind == "222").Select(c => ReferenceId(Field(c.Body, "m_GameObject")))
                .Where(id => id is not ("" or "0")).ToHashSet();
            foreach (var component in components.Where(c => c.Kind is "222" or "114"))
            {
                string body = component.Body;
                if (component.Kind == "114" && !owners.Contains(ReferenceId(Field(body, "m_GameObject"))) && !Graphic(body)) continue;
                Add(materials, Field(body, "m_Material"));
                if (component.Kind == "222")
                    foreach (var entry in Blocks(body, "m_Materials").SelectMany(ListItems)) Add(materials, entry);
                Add(textures, Field(body, "m_Texture"));
                Add(textures, Field(body, "m_Sprite"));
            }
        }
        if (materials.Count == 0) return (shaders, textures);
        var paths = files.ToHashSet(StringComparer.Ordinal);
        var bound = files.Where(p => Ends(p, ".mat") && paths.Contains(p + ".meta"))
            .GroupBy(p => ShaderYaml.Guid(File.ReadAllText(p + ".meta")), StringComparer.OrdinalIgnoreCase);
        foreach (var group in bound.Where(g => materials.Contains(g.Key) && g.Count() == 1))
        {
            string text = File.ReadAllText(group.Single());
            Add(shaders, Field(text, "m_Shader"));
            foreach (Match match in Regex.Matches(text, @"(?m)^\s*m_Texture: *(\{[^\r\n}]*\})"))
                Add(textures, match.Groups[1].Value);
        }
        return (shaders, textures);
    }

    static IEnumerable<string> ComponentIds(string owner) =>
        Blocks(owner, "m_Component").SelectMany(ListItems).Select(ReferenceId);

    void CheckEventAssemblies(string text, Action<string, string> add)
    {
        const string pattern = @"(?m)^([ \t]*)(?:- )?m_TargetAssemblyTypeName:[ \t]*(?<part>[^\r\n]*)(?:\r?\n\1[ \t]+(?<part>[^:\r\n]+)\r?$)*";
        foreach (Match match in Regex.Matches(text, pattern))
        {
            string target = Scalar(string.Join(' ', match.Groups["part"].Captures.Select(part => part.Value.Trim())));
            int comma = target.IndexOf(',', target.LastIndexOf(']') + 1);
            if (comma <= 0) continue;
            string assembly = target[(comma + 1)..].Split(',', 2)[0].Trim();
            if (assembly.Length == 0 || eventAssemblies.Contains(assembly) ||
                assembly.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase) ||
                assembly.StartsWith("Unity.", StringComparison.OrdinalIgnoreCase) ||
                assembly.StartsWith("System", StringComparison.OrdinalIgnoreCase)) continue;
            add("UNITY_EVENT_MISSING_ASSEMBLY", $"UnityEvent target {target[..comma]} references missing assembly {assembly}.");
        }
    }

    internal static IEnumerable<(string Script, string Type, string Method, string Mode, bool Static)> EventTargets(string text)
    {
        var local = Objects(text);
        foreach (var persistent in Sections(text, "m_PersistentCalls"))
            foreach (string calls in Blocks(persistent.Body, "m_Calls"))
                foreach (string entry in ListItems(calls))
                {
                    string method = Scalar(Field(entry, "m_MethodName"));
                    if (method.Length == 0) continue;
                    string target = Field(entry, "m_Target"), id = ReferenceId(target);
                    string script = EmptyGuid(ReferenceGuid(target)) && local.TryGetValue(id, out var obj)
                        ? Field(obj.Body, "m_Script") : "";
                    yield return (script, Scalar(Field(entry, "m_TargetAssemblyTypeName")), method, Scalar(Field(entry, "m_Mode")), id == "0");
                }
    }

    void CheckEvents(string text, Action<string, string> add)
    {
        var local = Objects(text);
        var owners = local.Count == 0 ? new[] { new SceneObject("", text) } : local.Values.ToArray();
        foreach (var owner in owners)
            foreach (var persistent in Sections(owner.Body, "m_PersistentCalls"))
                foreach (string calls in Blocks(persistent.Body, "m_Calls"))
                    foreach (string entry in ListItems(calls))
                    {
                        string method = Scalar(Field(entry, "m_MethodName"));
                        if (method.Length == 0) continue;
                        string target = Field(entry, "m_Target"), id = ReferenceId(target), guid = ReferenceGuid(target);
                        if (id.Length == 0) continue;
                        bool staticOnly = id == "0";
                        INamedTypeSymbol? type = null;
                        if (staticOnly)
                        {
                            string serializedType = Scalar(Field(entry, "m_TargetAssemblyTypeName"));
                            if (serializedType.Length == 0) { add("UNITY_EVENT_BROKEN_BINDING", $"{method} has no target."); continue; }
                            type = NamedType(serializedType);
                        }
                        else if (EmptyGuid(guid))
                        {
                            if (!local.TryGetValue(id, out var obj))
                            {
                                add("UNITY_EVENT_BROKEN_BINDING", $"{method} targets missing local fileID {id}.");
                                continue;
                            }
                            type = ScriptType(obj);
                        }
                        else if (AssetPath(guid) is { } external)
                        {
                            type = scriptTypes.GetValueOrDefault(external);
                            if (type == null && MountedScripts.IsScriptAsset(Path.GetExtension(external).ToLowerInvariant()) &&
                                Objects(File.ReadAllText(external)).TryGetValue(id, out var obj)) type = ScriptType(obj);
                        }
                        if (type == null) continue;
                        string mode = Scalar(Field(entry, "m_Mode"));
                        string[]? arguments = mode switch
                        {
                            "0" => EventArguments(ScriptType(owner), ParentKey(owner.Body, persistent.Start)),
                            "1" => [],
                            "2" => [ObjectArgument(Field(entry, "m_ObjectArgumentAssemblyTypeName"))],
                            "3" => ["System.Int32"],
                            "4" => ["System.Single"],
                            "5" => ["System.String"],
                            "6" => ["System.Boolean"],
                            _ => null
                        };
                        if (HasMethod(type, method, candidate => Listener(candidate, staticOnly, mode, arguments)) == false)
                            add("UNITY_EVENT_BROKEN_BINDING", $"The target script does not declare a compatible {method} method.");
                    }
    }

    string ObjectArgument(string value)
    {
        string type = Scalar(value);
        if (NamedType(type) is { } declared) return TypeName(declared);
        return type.Length == 0 ? "UnityEngine.Object" : type.Split(',', 2)[0].Trim();
    }

    INamedTypeSymbol? NamedType(string serialized)
    {
        string[] parts = serialized.Split(',', 3, StringSplitOptions.TrimEntries);
        var matches = namedTypes[parts[0].Replace('+', '.')].Where(entry => parts.Length < 2 || entry.Assembly == parts[1])
            .Select(entry => entry.Type).Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default).Take(2).ToArray();
        return matches is [var type] ? type : null;
    }

    static string[]? EventArguments(INamedTypeSymbol? owner, string field)
    {
        for (var current = owner; current != null; current = current.BaseType)
            foreach (var member in current.GetMembers(field).OfType<IFieldSymbol>())
                for (var type = member.Type as INamedTypeSymbol; type != null; type = type.BaseType)
                    if (type.Name == "UnityEvent" && type.ContainingNamespace?.ToDisplayString() is "UnityEngine.Events" or "" or "<global namespace>")
                        return type.TypeArguments.Select(TypeName).ToArray();
        return null;
    }

    static string ParentKey(string text, int start)
    {
        int indent = 0;
        while (start + indent < text.Length && text[start + indent] == ' ') indent++;
        return Regex.Matches(text[..start], @"(?m)^( *)-?[ \t]*([A-Za-z_]\w*):[ \t]*(?:#[^\r\n]*)?\r?$")
            .LastOrDefault(match => match.Groups[1].Length < indent)?.Groups[2].Value ?? "";
    }

    static bool IsCallable(IMethodSymbol method) => !method.IsGenericMethod && method.ReturnsVoid &&
        method.Parameters.All(parameter => parameter.RefKind == RefKind.None);

    void CollectDynamicComponents(SyntaxTree[] trees, ILookup<string, INamedTypeSymbol> simpleTypes)
    {
        static SimpleNameSyntax? CalleeName(ExpressionSyntax expression) => expression switch
        {
            MemberAccessExpressionSyntax member => member.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            SimpleNameSyntax simple => simple,
            _ => null
        };

        static IMethodSymbol OriginalDef(IMethodSymbol symbol) => (symbol.ReducedFrom ?? symbol).OriginalDefinition;

        static bool IsComponentCandidate(INamedTypeSymbol type)
        {
            if (type.TypeKind != TypeKind.Class) return false;
            for (var current = type.BaseType; current != null; current = current.BaseType)
            {
                if (TypeName(current) is "UnityEngine.MonoBehaviour" or "UnityEngine.Component" or "MonoBehaviour" or "Component")
                    return true;
            }
            return false;
        }

        static bool IsUnityGameObjectReceiver(ExpressionSyntax receiver, SemanticModel model)
        {
            var type = model.GetTypeInfo(receiver).Type;
            if (type != null && TypeName(type) is "UnityEngine.GameObject" or "GameObject")
                return true;
            if (receiver is ObjectCreationExpressionSyntax creation &&
                creation.Type.ToString().Split('.').Last() == "GameObject")
                return true;
            if (receiver is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax factory } &&
                factory.Name.Identifier.ValueText is "Find" or "FindWithTag" or "FindGameObjectWithTag" or "CreatePrimitive" &&
                factory.Expression.ToString().Replace("global::", "", StringComparison.Ordinal) is "GameObject" or "UnityEngine.GameObject")
                return true;
            string? memberName = receiver switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                _ => null
            };
            return memberName == "gameObject";
        }

        static bool IsExternalUnityAddComponent(InvocationExpressionSyntax call, SemanticModel model)
        {
            ExpressionSyntax? receiver = call.Expression switch
            {
                MemberAccessExpressionSyntax access => access.Expression,
                MemberBindingExpressionSyntax when call.Parent is ConditionalAccessExpressionSyntax cond => cond.Expression,
                _ => null
            };
            if (receiver == null || !IsUnityGameObjectReceiver(receiver, model))
                return false;
            var info = model.GetSymbolInfo(call);
            if (info.Symbol is IMethodSymbol resolved)
                return !resolved.Locations.Any(loc => loc.IsInSource);
            if (info.CandidateSymbols.OfType<IMethodSymbol>().Any(m => m.Locations.Any(loc => loc.IsInSource)))
                return false;
            return true;
        }

        var wrappers = new HashSet<(IMethodSymbol Method, int Index)>();
        var genericCalls = new List<(InvocationExpressionSyntax Call, GenericNameSyntax Name, SemanticModel Model, IMethodSymbol? Enclosing)>();

        void RecordType(ITypeSymbol? resolved, IMethodSymbol? enclosing)
        {
            if (resolved is INamedTypeSymbol namedType && namedType.TypeKind != TypeKind.Error && IsComponentCandidate(namedType))
                dynamicComponents.Add(namedType);
            else if (resolved is ITypeParameterSymbol param && enclosing != null)
            {
                int index = enclosing.TypeParameters.IndexOf(param);
                if (index >= 0) wrappers.Add((enclosing.OriginalDefinition, index));
            }
        }

        foreach (var tree in trees)
        {
            var model = Sources.GetSemanticModel(tree);
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var callee = CalleeName(call.Expression);
                if (callee == null) continue;
                var enclosingSyntax = call.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
                var enclosing = enclosingSyntax == null ? null : model.GetDeclaredSymbol(enclosingSyntax);
                if (callee is GenericNameSyntax generic && generic.TypeArgumentList.Arguments.Count > 0)
                    genericCalls.Add((call, generic, model, enclosing));
                if (callee.Identifier.ValueText != "AddComponent" || !IsExternalUnityAddComponent(call, model)) continue;
                if (callee is GenericNameSyntax addGeneric && addGeneric.TypeArgumentList.Arguments.Count == 1)
                {
                    RecordType(model.GetTypeInfo(addGeneric.TypeArgumentList.Arguments[0]).Type, enclosing);
                    continue;
                }
                foreach (var arg in call.ArgumentList.Arguments)
                {
                    if (arg.Expression is TypeOfExpressionSyntax typeOf)
                        RecordType(model.GetTypeInfo(typeOf.Type).Type, enclosing);
                    else if (arg.Expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
                    {
                        string typeName = literal.Token.ValueText;
                        foreach (var match in namedTypes[typeName].Select(e => e.Type).Concat(simpleTypes[typeName]))
                            if (IsComponentCandidate(match)) dynamicComponents.Add(match);
                    }
                }
            }
        }

        bool changed = wrappers.Count > 0;
        while (changed)
        {
            changed = false;
            foreach (var (call, name, model, enclosing) in genericCalls)
            {
                var info = model.GetSymbolInfo(call);
                var targets = info.Symbol is IMethodSymbol sym
                    ? [OriginalDef(sym)]
                    : info.CandidateSymbols.OfType<IMethodSymbol>().Select(OriginalDef).ToArray();
                if (targets.Length == 0) continue;
                int arity = name.TypeArgumentList.Arguments.Count;
                var indices = targets.SelectMany(t => Enumerable.Range(0, arity).Where(i => wrappers.Contains((t, i)))).Distinct();
                foreach (int i in indices)
                {
                    var resolved = model.GetTypeInfo(name.TypeArgumentList.Arguments[i]).Type;
                    if (resolved is INamedTypeSymbol namedType && namedType.TypeKind != TypeKind.Error && IsComponentCandidate(namedType))
                        dynamicComponents.Add(namedType);
                    else if (resolved is ITypeParameterSymbol param && enclosing != null)
                    {
                        int index = enclosing.TypeParameters.IndexOf(param);
                        if (index >= 0 && wrappers.Add((enclosing.OriginalDefinition, index)))
                            changed = true;
                    }
                }
            }
        }
    }

    bool HasDynamicReceiver(string method) =>
        dynamicComponents.Any(type => HasMethod(type, method, AnimationReceiver) == true);

    static bool? AnimationReceiver(IMethodSymbol method)
    {
        if (method.MethodKind != MethodKind.Ordinary || !IsCallable(method) || method.IsStatic || method.Parameters.Length > 1) return false;
        if (method.Parameters.Length == 0) return true;
        var type = method.Parameters[0].Type;
        if (type.TypeKind == TypeKind.Enum || TypeName(type) is "System.Single" or "System.Int32" or "System.String" or "UnityEngine.AnimationEvent")
            return true;
        for (var current = type as INamedTypeSymbol; current != null; current = current.BaseType)
        {
            if (TypeName(current) == "UnityEngine.Object") return true;
            if (MissingBase(current)) return null;
        }
        return false;
    }

    bool? Listener(IMethodSymbol method, bool staticOnly, string mode, string[]? arguments)
    {
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertySet) || !IsCallable(method) || staticOnly && !method.IsStatic) return false;
        if (arguments == null) return mode.Length == 0 || mode == "0";
        if (method.Parameters.Length != arguments.Length) return false;
        bool unknown = false;
        for (int i = 0; i < arguments.Length; i++)
        {
            string expected = arguments[i];
            var actual = method.Parameters[i].Type;
            if (TypeName(actual) == expected) continue;
            if (mode == "2" && (actual.IsValueType || actual.SpecialType == SpecialType.System_String)) return false;
            var source = NamedType(expected);
            if (source != null && !source.IsValueType && !actual.IsValueType &&
                Sources.ClassifyConversion(source, actual) is { IsImplicit: true, IsReference: true }) continue;
            if (TypeName(actual) == "System.Object" && mode is "2" or "5") continue;
            if (MissingBase(actual) || mode == "2" && source == null && expected != "UnityEngine.Object")
                unknown = true;
            else return false;
        }
        return unknown ? null : true;
    }

    static bool? HasMethod(INamedTypeSymbol type, string name, Func<IMethodSymbol, bool?> accepts)
    {
        bool unknown = false;
        for (INamedTypeSymbol? current = type; current != null; current = current.BaseType)
        {
            if (MissingBase(current)) return null;
            foreach (var method in current.GetMembers(name).OfType<IMethodSymbol>())
            {
                var matches = accepts(method);
                if (matches == true) return true;
                unknown |= matches == null;
            }
        }
        return unknown ? null : false;
    }

    static bool MissingBase(ITypeSymbol? type) => type?.TypeKind == TypeKind.Error && type.SpecialType == SpecialType.None;
    static string TypeName(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Int32 => "System.Int32",
        SpecialType.System_Single => "System.Single",
        SpecialType.System_String => "System.String",
        SpecialType.System_Boolean => "System.Boolean",
        SpecialType.System_Object => "System.Object",
        _ => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "", StringComparison.Ordinal)
    };

    string? AssetPath(string guid) => assets[guid].Take(2).ToArray() is [var path] ? path : null;
    INamedTypeSymbol? ScriptType(SceneObject obj) =>
        AssetPath(ReferenceGuid(Field(obj.Body, "m_Script"))) is { } path ? scriptTypes.GetValueOrDefault(path) : null;

    static Dictionary<string, SceneObject> Objects(string text)
    {
        Dictionary<string, SceneObject> objects = new(StringComparer.Ordinal);
        var documents = Document.Matches(text);
        for (int i = 0; i < documents.Count; i++)
        {
            var header = documents[i];
            int end = i + 1 < documents.Count ? documents[i + 1].Index : text.Length;
            objects.TryAdd(header.Groups[2].Value, new(header.Groups[1].Value, text[(header.Index + header.Length)..end]));
        }
        return objects;
    }

    static void CheckQuality(string text, Action<string, string> add)
    {
        var levels = ListItems(Blocks(text, "m_QualitySettings").FirstOrDefault() ?? "").ToArray();
        var defaults = Blocks(text, "m_PerPlatformDefaultQuality").FirstOrDefault() ?? "";
        bool ValidIndex(string value, out int index) => int.TryParse(Scalar(value), out index) && index >= 0 && index < levels.Length;
        if (!ValidIndex(Field(text, "m_CurrentQuality"), out _))
            add("QUALITY_STANDALONE_MISMATCH", "The current quality index is outside the quality levels.");
        string standalone = Field(defaults, "Standalone");
        if (standalone.Length == 0) add("QUALITY_STANDALONE_MISMATCH", "The Standalone default quality is missing.");
        else if (!ValidIndex(standalone, out int index)) add("QUALITY_STANDALONE_MISMATCH", "The Standalone default quality index is outside the quality levels.");
        else if (BlockAndField(levels[index], "excludedTargetPlatforms").Any(value =>
            Regex.IsMatch(WithoutComments(value), """(?:^|[-,\[])\s*['"]?Standalone['"]?\s*(?:$|[,\]])""", RegexOptions.Multiline)))
            add("QUALITY_STANDALONE_MISMATCH", "The Standalone default quality level excludes Standalone.");
    }

    static IEnumerable<string> BlockAndField(string text, string key) => Blocks(text, key).Append(Field(text, key));

    static IEnumerable<string> ListItems(string text)
    {
        var entries = Regex.Matches(text, @"(?m)^( *)- ");
        if (entries.Count == 0) yield break;
        int indent = entries[0].Groups[1].Length;
        var starts = entries.Where(entry => entry.Groups[1].Length == indent).Select(entry => entry.Index).Append(text.Length).ToArray();
        foreach (var (start, end) in starts.Zip(starts.Skip(1))) yield return text[start..end];
    }

    static IEnumerable<string> Blocks(string text, string key) => Sections(text, key).Select(section => section.Body);

    static IEnumerable<(int Start, string Body)> Sections(string text, string key)
    {
        foreach (Match header in Regex.Matches(text, $@"(?m)^( *){key}:[ \t]*(?:#[^\r\n]*)?\r?\n"))
        {
            int indent = header.Groups[1].Length;
            int start = header.Index + header.Length, end = start;
            while (end < text.Length)
            {
                int newline = text.IndexOf('\n', end);
                if (newline < 0) newline = text.Length;
                var line = text.AsSpan(end, newline - end).TrimEnd();
                var content = line.TrimStart(' ');
                int depth = line.Length - content.Length;
                if (!content.IsEmpty && content[0] != '#' &&
                    (depth < indent || depth == indent && !content.StartsWith("- "))) break;
                end = Math.Min(newline + 1, text.Length);
            }
            yield return (header.Index, text[start..end]);
        }
    }

    internal static string WithoutComments(string value) =>
        Regex.Replace(value, """(?:"(?:\\.|[^"\r\n])*"|'(?:''|[^'\r\n])*')|(?<!\S)#[^\r\n]*""",
            match => match.Value[0] == '#' ? "" : match.Value);
    static string Field(string text, string key) => Regex.Match(text, $@"(?m)^[ \t]*(?:- )?{key}:[ \t]*([^\r\n]*)").Groups[1].Value.Trim();
    static string Scalar(string value) => WithoutComments(value).Trim().Trim('\'', '"');
    static string ReferenceGuid(string value) => Regex.Match(WithoutComments(value), $@"\bguid:[ \t]*({GuidPattern})\b").Groups[1].Value;
    static string ReferenceId(string value) => Regex.Match(WithoutComments(value), @"\bfileID:[ \t]*(-?\d+)\b").Groups[1].Value;
    static bool EmptyGuid(string value) => value.All(c => c == '0');
    static bool Ends(string path, string suffix) => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    static void LoadSpec(string path, HashSet<string> guids)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        static InvalidDataException Invalid(string field) => new($"Invalid Addressables specification field {field}.");
        void Guid(JsonElement value, string field)
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: 32 } guid || !guid.All(char.IsAsciiHexDigit))
                throw Invalid(field);
            guids.Add(guid);
        }
        static IEnumerable<JsonElement> Items(JsonElement value, string field) =>
            value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : throw Invalid(field);
        static IEnumerable<JsonElement> ArrayField(JsonElement value, string name) =>
            value.TryGetProperty(name, out var property) ? Items(property, name) : [];
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in Items(root, "root")) Guid(value, "root");
            return;
        }
        if (root.ValueKind != JsonValueKind.Object) throw Invalid("root");
        foreach (var value in ArrayField(root, "guids")) Guid(value, "guids");
        foreach (var group in ArrayField(root, "groups"))
        {
            if (group.ValueKind != JsonValueKind.Object) throw Invalid("groups");
            foreach (var entry in ArrayField(group, "entries"))
            {
                if (entry.ValueKind != JsonValueKind.Object) throw Invalid("entries");
                if (entry.TryGetProperty("guid", out var guid)) Guid(guid, "guid");
                if (entry.TryGetProperty("disk_guid", out var diskGuid)) Guid(diskGuid, "disk_guid");
                foreach (var value in ArrayField(entry, "orig_guids")) Guid(value, "orig_guids");
            }
        }
    }
}

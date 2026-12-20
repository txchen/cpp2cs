using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using static Cpp2Cs.DeclarationJoin;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs;

static class AssemblyRecovery
{
    const string AssemblyObligation = "Check the complete assembly declaration set before publication.";

    static bool DeclarationOnly(Review review) =>
        review.Reason == "unknown" && review.Findings.Length == 0 && review.Diagnostics.Length == 0 &&
        review.Unresolved is [BodyParity.DeclarationObligation or AssemblyObligation];

    public static int Run(string verb, string dir, string? scope, string? supplied, bool scripts, ParityOptions parityOptions, string? baselinePath, string? baselineOutput, Input input, List<string> references, List<string> dummies, IBinaryImage pe, Metadata catalog, Registration reg, RuntimeTypes runtime, RepairSession? repair = null, Dictionary<string, string>? submission = null, SortedSet<string>? assemblies = null, IReadOnlyList<string>? typeFilters = null, IReadOnlyList<string>? typePrefixFilters = null, bool fillStubs = false, int deterministicTier = 0)
    {
        bool hasTypeFilter = typeFilters is { Count: > 0 } || typePrefixFilters is { Count: > 0 };
        bool isScoped = scope != null || hasTypeFilter;
        string policy = parityOptions.Hash;
        string report = Path.Combine(dir, "needs-review.json"), verified = Path.Combine(dir, "verified");
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true, optimizationLevel: OptimizationLevel.Release, metadataImportOptions: MetadataImportOptions.All, allowUnsafe: true);
        bool Target(string name) => assemblies is not { Count: > 0 } || assemblies.Contains(name);
        string assemblyScope = Reports.Scope(assemblies ?? [], null);
        string reportScope = Reports.Scope(assemblies ?? [], scope, typeFilters, typePrefixFilters);
        var targets = catalog.Images.Where(i => Target(i.Name)).ToDictionary(i => Path.GetFileNameWithoutExtension(i.Name), StringComparer.OrdinalIgnoreCase);
        static Dictionary<string, PortableExecutableReference> Files(IEnumerable<string> paths) => paths.Distinct().GroupBy(f => AssemblyName.GetAssemblyName(f).Name!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => MetadataReference.CreateFromFile(g.Last()), StringComparer.OrdinalIgnoreCase);
        var compilerReferences = Files(references);
        var files = compilerReferences.Where(p => !targets.ContainsKey(p.Key)).Concat(Files(dummies).Where(p => targets.ContainsKey(p.Key) || !compilerReferences.ContainsKey(p.Key))).ToDictionary(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, byte[]> nativeDeclarations = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<MetadataReference, MetadataReference> compilerContracts = [];
        var images = catalog.Images.ToDictionary(i => Path.GetFileNameWithoutExtension(i.Name), StringComparer.OrdinalIgnoreCase);
        string? core = images.Keys.FirstOrDefault(n => n is "mscorlib" or "System.Private.CoreLib");
        Dictionary<string, string[]> edges = new(StringComparer.OrdinalIgnoreCase);
        string[] Dependencies(string name)
        {
            if (edges.TryGetValue(name, out var known)) return known;
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            if (images.TryGetValue(name, out var image))
            {
                var rows = catalog.Assemblies[image.Assembly].References;
                foreach (int i in Enumerable.Range(Math.Max(0, rows.Start), rows.Count))
                    names.Add(catalog.Assemblies[catalog.ReferencedAssemblies[i]].Name);
                if (!files.ContainsKey(name))
                {
                    bool omitAttributes = verb == "verify" && supplied != null;
                    byte[] bytes = NativeAssembly.EmitDeclarationView(image, catalog, runtime, allowOmittedAttributes: omitAttributes);
                    if (targets.ContainsKey(name)) nativeDeclarations.Add(name, bytes);
                    files.Add(name, MetadataReference.CreateFromImage(bytes));
                    if (!targets.ContainsKey(name) && (NativeAssembly.IsCoreLibrary(image, catalog) || NativeAssembly.NeedsAttributeGetters(image, catalog, runtime)))
                        compilerContracts[files[name]] = MetadataReference.CreateFromImage(NativeAssembly.EmitCompilerReference(image, catalog, runtime, allowOmittedAttributes: omitAttributes));
                }
            }
            if (files.TryGetValue(name, out var file))
            {
                using var metadata = (AssemblyMetadata)file.GetMetadata();
                foreach (var module in metadata.GetModules())
                {
                    var reader = module.GetMetadataReader();
                    foreach (var h in reader.AssemblyReferences)
                        names.Add(reader.GetString(reader.GetAssemblyReference(h).Name));
                }
            }
            if (targets.ContainsKey(name) && names.Contains(name)) throw new InvalidDataException("Target assembly references itself.");
            return edges[name] = [.. names.Order(StringComparer.Ordinal)];
        }
        HashSet<string> Closure(string name)
        {
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase) { name };
            Queue<string> pending = new();
            pending.Enqueue(name);
            if (core != null && seen.Add(core)) pending.Enqueue(core);
            while (pending.TryDequeue(out var next))
                foreach (string dependency in Dependencies(next))
                    if (seen.Add(dependency)) pending.Enqueue(dependency);
            seen.Remove(name);
            return seen;
        }
        var closures = targets.Keys.ToDictionary(n => n, Closure, StringComparer.OrdinalIgnoreCase);
        var context = CSharpCompilation.Create("DeclarationReader", references: files.Values, options: options);
        string ownershipPath = Path.Combine(dir, "accepted-bodies.json");
        bool editSource = verb == "apply" || (verb == "lift" && !fillStubs);
        var recorded = editSource && File.Exists(ownershipPath) ? Reports.Load<Dictionary<string, string[]>>(ownershipPath) : [];
        Dictionary<string, string[]> acceptedBodies = [];
        Dictionary<string, string?> startingSource = [];
        int acceptedBodyCount = 0, revertedBodyCount = 0;
        Dictionary<string, byte[]> outputs = new(StringComparer.OrdinalIgnoreCase);
        void Stage(string path, byte[] bytes)
        {
            if (!outputs.TryAdd(path, bytes)) throw new InvalidDataException("Duplicate output path.");
        }
        Dictionary<string, CSharpCompilation> compiled = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, MetadataReference> builtReferences = new(StringComparer.OrdinalIgnoreCase), previous = new(StringComparer.OrdinalIgnoreCase);
        bool cycle = false, applyModel = targets.Count == 1;
        Dictionary<string, byte[]> peerImages = [];
        HashSet<string> visiting = new(StringComparer.OrdinalIgnoreCase);
        List<Review> items = [];
        Dictionary<string, string> tiers = new(StringComparer.Ordinal);
        Dictionary<string, byte[]> snapshot = new(StringComparer.OrdinalIgnoreCase);
        int count = 0, passed = 0;
        string[]? compileErrors = null;
        string? failedImage = null;
        var entries = reg.Entries.Concat(reg.SpecEntries).Where(e => e != 0).Distinct().Order().ToArray();
        var methodsAt = reg.Entries.Select((e, i) => (e, i)).Where(p => p.e != 0).ToLookup(p => p.e, p => p.i);
        var genericEntries = reg.SpecEntries.ToHashSet();
        var slices = new Slice(pe, catalog, reg, runtime, parityOptions.VectorConsumers.ToHashSet(StringComparer.Ordinal), assemblies);
        var defaults = catalog.FieldDefaults.ToDictionary(d => d.Member);
        var owners = Enumerable.Range(0, catalog.Types.Length).ToLookup(runtime.Name);
        var allocation = new Lazy<ulong?>(() => RuntimeExports.Entry(pe, "il2cpp_object_new"));
        var storageOffset = new Lazy<ulong?>(() => RuntimeExports.StaticFieldsOffset(pe, entries));
        var barrier = new Lazy<ulong?>(() => RuntimeExports.Entry(pe, "il2cpp_gc_wbarrier_set_field"));
        var mark = new Lazy<ulong?>(() => barrier.Value is ulong export ? RuntimeExports.BarrierMark(pe, export, entries) : null);
        var signatures = new Lazy<ILookup<string, int>>(() => Enumerable.Range(0, catalog.Methods.Length).ToLookup(i => runtime.Method(i)));
        IMethodSymbol? ResolveMethod(string signature) => signatures.Value[signature].Take(2).ToArray() is [var index] ? MethodAt(index) : null;
        IMethodSymbol? MethodAt(int index)
        {
            var row = catalog.Methods[index];
            var image = catalog.Images[catalog.TypeImages[row.Owner]];
            if (!files.TryGetValue(Path.GetFileNameWithoutExtension(image.Name), out var declaration)) return null;
            return DeclarationJoin.Method(context, declaration, runtime.Name(row.Owner), row.Token, row.Name, runtime.Signature(index), row.Container < 0 ? 0 : catalog.Containers[row.Container].Parameters.Count, m => m.IsStatic == ((row.Flags & 16) != 0) && DeclarationJoin.RefModes(m, row, catalog, runtime));
        }
        bool DiagnosticSlot(string signature, int position)
        {
            if (signatures.Value[signature].Take(2).ToArray() is not [int index] || MethodAt(index) is not { } target || position < 0 || position >= target.Parameters.Length || target.Parameters[position].Type.SpecialType != SpecialType.System_String) return false;
            if (target.Parameters[position].GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CallerFilePathAttribute")) return true;
            if (target.MethodKind != MethodKind.Constructor || target.Parameters[position].Name != "message") return false;
            for (var type = target.ContainingType; type != null; type = type.BaseType)
                if (type.ToDisplayString() == "System.Exception" && type.ContainingAssembly.Name is "System.Runtime" or "System.Private.CoreLib" or "mscorlib") return true;
            return false;
        }
        static IEnumerable<IMethodSymbol> StateMethods(IMethodSymbol method) =>
            method.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() is "System.Runtime.CompilerServices.AsyncStateMachineAttribute" or "System.Runtime.CompilerServices.IteratorStateMachineAttribute" or "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute")
                .Where(a => a.ConstructorArguments is [{ Value: INamedTypeSymbol }])
                .Select(a => (INamedTypeSymbol)a.ConstructorArguments[0].Value!)
                .Where(t => SymbolEqualityComparer.Default.Equals(t.ContainingAssembly, method.ContainingAssembly))
                .SelectMany(t => t.GetMembers().OfType<IMethodSymbol>());
        var indices = catalog.Methods.Select((m, i) => (Key: $"{catalog.Images[catalog.TypeImages[m.Owner]].Name}!0x{m.Token:X8}", Index: i)).Where(p => Target(catalog.Images[catalog.TypeImages[catalog.Methods[p.Index].Owner]].Name)).ToDictionary(p => p.Key, p => p.Index);
        Dictionary<string, MethodContract[]> contracts = [];
        MethodContract[] Group(string key)
        {
            if (!contracts.TryGetValue(key, out var group)) contracts.Add(key, group = slices.Extract(key));
            return group;
        }
        var nativeTargets = new Lazy<HashSet<string>>(() => indices.Where(p => reg.Entries[p.Value] != 0).SelectMany(p => Group(p.Key)).SelectMany(b => b.Calls).Where(c => c.Candidates.Length == 1 && c.Result != null).Select(c => c.Candidates[0].Split(" slot ", 2)[0]).ToHashSet(StringComparer.Ordinal));
        HashSet<string>? Family(string? key)
        {
            if (key == null) return null;
            if (!indices.TryGetValue(key, out int index)) throw new InvalidDataException("Unknown method key.");
            HashSet<string> family = [key];
            if (slices.HasGeneratedChildren(index))
                family.UnionWith(Group(key).Select(c => c.Key));
            if (MethodAt(index) is { } parent)
                foreach (var child in StateMethods(parent))
                {
                    var image = catalog.Images[catalog.TypeImages[catalog.Methods[index].Owner]];
                    int start = image.Types.Start;
                    foreach (int owner in Enumerable.Range(start, image.Types.Count).Where(n => runtime.Name(n) == NativeName(child.ContainingType)))
                        foreach (int n in Enumerable.Range(Math.Max(0, catalog.Types[owner].Methods.Start), catalog.Types[owner].Methods.Count))
                            if (SymbolEqualityComparer.Default.Equals(MethodAt(n), child)) family.Add($"{image.Name}!0x{catalog.Methods[n].Token:X8}");
                }
            return family;
        }
        HashSet<string>? DeclaringTypes(HashSet<string>? family) => family?.Select(key =>
        {
            int owner = catalog.Methods[indices[key]].Owner;
            return $"{catalog.Images[catalog.TypeImages[owner]].Name}!0x{catalog.Types[owner].Token:X8}";
        }).ToHashSet(StringComparer.Ordinal);
        (HashSet<string> Methods, HashSet<string> Types) ResolveTypeScope(IReadOnlyList<string> exactTypes, IReadOnlyList<string> prefixes)
        {
            HashSet<string> matchedMethods = new(StringComparer.Ordinal);
            HashSet<string> matchedTypes = new(StringComparer.Ordinal);
            HashSet<string> matchedExact = new(StringComparer.Ordinal);
            HashSet<string> matchedPrefix = new(StringComparer.Ordinal);
            for (int t = 0; t < catalog.Types.Length; t++)
            {
                string imgName = catalog.Images[catalog.TypeImages[t]].Name;
                if (!Target(imgName)) continue;
                string typeName = runtime.Name(t);
                bool hit = false;
                foreach (string filter in exactTypes)
                {
                    if (typeName == filter || typeName.StartsWith(filter + "+", StringComparison.Ordinal))
                    {
                        matchedExact.Add(filter);
                        hit = true;
                    }
                }
                foreach (string prefix in prefixes)
                {
                    if (typeName.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        matchedPrefix.Add(prefix);
                        hit = true;
                    }
                }
                if (!hit) continue;
                matchedTypes.Add($"{imgName}!0x{catalog.Types[t].Token:X8}");
                var row = catalog.Types[t];
                for (int m = row.Methods.Start; m < row.Methods.Start + row.Methods.Count; m++)
                    matchedMethods.Add($"{imgName}!0x{catalog.Methods[m].Token:X8}");
            }
            foreach (string filter in exactTypes)
                if (!matchedExact.Contains(filter))
                    throw new InvalidDataException($"Unknown type: {filter}.");
            foreach (string prefix in prefixes)
                if (!matchedPrefix.Contains(prefix))
                    throw new InvalidDataException($"No types matched prefix: {prefix}.");
            return (matchedMethods, matchedTypes);
        }
        var candidateMethods = submission?.Keys.Where(indices.ContainsKey).SelectMany(key => Family(key)!).ToHashSet(StringComparer.Ordinal);
        HashSet<string>? selectedMethods;
        HashSet<string>? selectedTypes;
        if (hasTypeFilter)
        {
            (selectedMethods, selectedTypes) = ResolveTypeScope(typeFilters ?? [], typePrefixFilters ?? []);
        }
        else
        {
            selectedMethods = scope == null ? null : candidateMethods ?? Family(scope);
            selectedTypes = DeclaringTypes(selectedMethods);
        }
        HashSet<string> acceptedCandidates = [];
        bool Selected(string key) => indices.ContainsKey(key) && (selectedMethods == null || selectedMethods.Contains(key));
        var typeKeys = Enumerable.Range(0, catalog.Types.Length).Where(i => Target(catalog.Images[catalog.TypeImages[i]].Name)).Select(i => $"{catalog.Images[catalog.TypeImages[i]].Name}!0x{catalog.Types[i].Token:X8}").ToHashSet(StringComparer.Ordinal);
        var baselineKeys = new Lazy<HashSet<string>>(() => catalog.Methods.Select(m => $"{catalog.Images[catalog.TypeImages[m.Owner]].Name}!0x{m.Token:X8}")
            .Concat(catalog.Types.Select((t, i) => $"{catalog.Images[catalog.TypeImages[i]].Name}!0x{t.Token:X8}")).ToHashSet(StringComparer.Ordinal));
        var baseline = Reports.BaselineFor(baselinePath, input, policy, key => baselineKeys.Value.Contains(key));
        HashSet<(string Method, string Code)> completedChecks = [];
        var known = baseline.Findings.Where(e => (indices.ContainsKey(e.Method) || typeKeys.Contains(e.Method)) && (selectedMethods == null || selectedMethods.Contains(e.Method) || selectedTypes!.Contains(e.Method))).ToHashSet();
        if (File.Exists(report))
        {
            var stored = Reports.Load<Report>(report);
            var prior = Reports.MethodScope(stored, assemblyScope);
            HashSet<string>? family;
            HashSet<string>? priorTypes;
            if (prior.Scope == "all")
            {
                family = null;
                priorTypes = null;
            }
            else if (Reports.TryParseTypeScope(prior.Scope, out var pTypes, out var pPrefixes))
            {
                (family, priorTypes) = ResolveTypeScope(pTypes, pPrefixes);
            }
            else if (prior.Scope == scope)
            {
                family = selectedMethods;
                priorTypes = selectedTypes;
            }
            else
            {
                family = Family(prior.Scope);
                priorTypes = DeclaringTypes(family);
            }
            Reports.Validate(prior, input, indices.Keys.ToHashSet(), typeKeys, family, priorTypes);
            if (supplied == null) Reports.Invalidate(report, stored, family?.AsEnumerable() ?? indices.Keys);
        }
        else if (!fillStubs && Directory.Exists(dir))
        {
            string? cache = repair == null ? null : Path.GetFullPath(repair.Cache);
            var cacheFiles = cache != null && File.Exists(cache) ? new[] { cache, cache + "-journal", cache + "-wal", cache + "-shm" } : [];
            if (Directory.EnumerateFileSystemEntries(dir).Any(p => !cacheFiles.Contains(Path.GetFullPath(p), StringComparer.Ordinal))) throw new InvalidDataException("Select an empty recovery directory.");
        }
        var suppliedBytes = supplied == null ? null : targets.Values.ToDictionary(i => SourcePaths.Escape(i.Name), i => File.ReadAllBytes(Path.Combine(supplied, SourcePaths.Escape(parityOptions.CandidateImage(i.Name)))));
        if (Directory.Exists(verified)) Directory.Delete(verified, true);
        if (candidateMethods is { Count: 0 })
        {
            foreach (var key in submission!.Keys) Console.Error.WriteLine($"Unknown candidate method: {key}");
            return 2;
        }
        TableMethod? TableMethodAt(ulong address)
        {
            if (genericEntries.Contains(address) || methodsAt[address].ToArray() is not [int index] || MethodAt(index) is not { } method) return null;
            return new(method, runtime.Method(index));
        }
        var cardTable = new Lazy<ulong?>(() => mark.Value is ulong entry ? RuntimeExports.CardTable(pe, entry, entries) : null);
        IFieldSymbol? CaptureField(INamedTypeSymbol type, ulong offset) => FieldAt(type, offset, false);
        IFieldSymbol? FieldAt(INamedTypeSymbol type, ulong offset, bool isStatic)
        {
            string name = NativeName(type);
            if (owners[name].ToArray() is not [int index] || catalog.Types[index].Container >= 0) return null;
            if (runtime.FieldAt(index, offset, isStatic) is not { } field) return null;
            return type.GetMembers(field.Name).OfType<IFieldSymbol>().SingleOrDefault(f => f.IsStatic == isStatic && NativeFieldType(f) == runtime.Type(field.Type));
        }
        void Build(string name)
        {
            if (compiled.ContainsKey(name) || compileErrors != null) return;
            if (!visiting.Add(name)) throw new InvalidDataException("Assembly dependency cycle.");
            var image = targets[name];
            if (!files.TryGetValue(name, out var file) || context.GetAssemblyOrModuleSymbol(file) is not IAssemblySymbol original) throw new InvalidDataException($"Supply declaration metadata for {image.Name}.");
            var identity = catalog.Assemblies[image.Assembly];
            using var originalPe = new PEReader(nativeDeclarations.TryGetValue(name, out var declarationBytes) ? new MemoryStream(declarationBytes) : File.OpenRead(file.FilePath!));
            var originalMetadata = originalPe.GetMetadataReader();
            var declarationNames = new CallNames(originalMetadata);
            var declared = new Lazy<HashSet<string>>(() => originalMetadata.MethodDefinitions.Select(h => declarationNames.Method(h)!).ToHashSet());
            using var referencePe = compilerReferences.TryGetValue(name, out var reference) ? new PEReader(File.OpenRead(reference.FilePath!)) : null;
            bool OriginalMethod(string signature) => signatures.Value.Contains(signature) || declared.Value.Contains(signature);
            var definition = originalMetadata.GetAssemblyDefinition();
            var token = original.Identity.PublicKeyToken;
            if (original.Name != identity.Name || original.Identity.Version != identity.Version || original.Identity.CultureName != identity.Culture
                || (uint)definition.Flags != identity.Flags || (token.IsEmpty ? 0UL : System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(token.AsSpan())) != identity.PublicKeyToken)
                throw new InvalidDataException($"Assembly identity differs for {image.Name}.");
            var closure = closures[name];
            List<MetadataReference> deps = [.. files.Where(p => !targets.ContainsKey(p.Key) && (compilerReferences.ContainsKey(p.Key) || closure.Contains(p.Key))).Select(p => p.Value)];
            foreach (string dependency in closure.Order(StringComparer.Ordinal))
                if (targets.ContainsKey(dependency))
                {
                    if (visiting.Contains(dependency))
                    {
                        cycle = true;
                        if (!previous.TryGetValue(dependency, out var peer)) peer = compilerReferences.GetValueOrDefault(dependency) ?? files[dependency];
                        deps.Add(peer);
                    }
                    else { Build(dependency); if (compileErrors != null) return; deps.Add(builtReferences[dependency]); }
                }
            var assemblyAliases = parityOptions.AssemblyAliases;
            string candidateName = assemblyAliases.GetValueOrDefault(name, name);
            if (assemblyAliases.Count != 0)
            {
                deps.RemoveAll(r => context.GetAssemblyOrModuleSymbol(r) is IAssemblySymbol a &&
                    (assemblyAliases.ContainsKey(a.Name) || a.Name == candidateName));
                if (supplied != null)
                    foreach (string alias in assemblyAliases.Values.Distinct(StringComparer.Ordinal))
                    {
                        string path = Path.Combine(supplied, alias + ".dll");
                        if (alias != candidateName && !compilerReferences.ContainsKey(alias) && !targets.ContainsKey(alias) && File.Exists(path))
                            deps.Add(MetadataReference.CreateFromFile(path));
                    }
            }
            string folder = SourcePaths.Escape(image.Name);
            HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
            List<SyntaxTree> trees = [], originals = [], generatedTrees = [];
            List<string> paths = [];
            List<(int Index, IMethodSymbol Method)> methods = [];
            Dictionary<int, string> bodies = [], initializers = [];
            Dictionary<int, PInvokeInfo?> imports = [];
            Dictionary<int, string> importObligations = [];
            Dictionary<int, string> proofs = [];
            Dictionary<string, Review> failures = [];
            Dictionary<int, double> scalars = [];
            Dictionary<int, RegistrationTable> tables = [];
            HashSet<int> empty = [], expressions = [], integerBodies = [], fieldLeaves = [], fieldLikeEvents = [];
            List<FieldLikeEventStub> fieldLikeEventStubs = [];
            Dictionary<string, int> fieldLikeEventTokens = new(StringComparer.Ordinal);
            List<(uint Token, INamedTypeSymbol Symbol)> top = [];
            Dictionary<string, HashSet<string>> linked = [];
            HashSet<string> plumbing = [];
            void Link(string parent, string child)
            {
                if (!linked.TryGetValue(parent, out var children)) linked.Add(parent, children = []);
                if (!linked.TryGetValue(child, out var parents)) linked.Add(child, parents = []);
                children.Add(child); parents.Add(parent);
                plumbing.Add(child);
            }
            MethodContract Contract(string key)
            {
                var group = Group(key);
                foreach (var child in group.Skip(1)) Link(key, child.Key);
                return group[0];
            }
            MethodContract? OriginalHelper(string signature) => signatures.Value[signature].Take(2).ToArray() is [int index] && catalog.Images[catalog.TypeImages[catalog.Methods[index].Owner]].Name == image.Name && reg.Entries[index] != 0 ? Contract($"{image.Name}!0x{catalog.Methods[index].Token:X8}") : null;
            HashSet<int> usedDeclarations = [];
            Dictionary<int, List<string>> propertyIssues = [];
            var abi = Abi.For(pe.Format);
            bool hasModuleType = false;
            for (int i = image.Types.Start; i < image.Types.Start + image.Types.Count; i++)
            {
                var (symbol, paired) = DeclarationJoin.Pair(catalog, image, i, runtime, original, originalMetadata, defaults, usedDeclarations,
                    nativeDeclarations.ContainsKey(name), verb != "verify" ? null : detail =>
                    {
                        if (!propertyIssues.TryGetValue(i, out var issues)) propertyIssues[i] = issues = [];
                        issues.Add(detail);
                    });
                Dictionary<int, (string? AddField, int AddIdx, string? AddKey, string? RemField, int RemIdx, string? RemKey, IEventSymbol Event)> eventProofs = [];
                foreach (var (j, member) in paired)
                {
                    var method = catalog.Methods[j];
                    methods.Add((j, member));
                    if (((MethodAttributes)method.Flags & MethodAttributes.PinvokeImpl) != 0)
                    {
                        var nativeImport = runtime.PInvoke(j);
                        var declaredImport = PInvokeInfo.From(member);
                        if (nativeImport != null && declaredImport != null && !nativeImport.Matches(declaredImport))
                        {
                            imports.Add(member.MetadataToken, nativeImport.SetLastError.HasValue ? nativeImport : null);
                            importObligations.Add(j, $"Supplied import conflicts with native evidence. Native: {nativeImport.Describe()}. Supplied: {declaredImport.Describe()}.");
                        }
                        else if (declaredImport == null)
                        {
                            imports.Add(member.MetadataToken, nativeImport?.SetLastError != null ? nativeImport : null);
                            if (nativeImport?.SetLastError == null) importObligations.Add(j, "Recover the P/Invoke import metadata.");
                        }
                    }
                    string key = $"{image.Name}!0x{method.Token:X8}";
                    if (verb == "verify" && selectedMethods != null && !Selected(key)) continue;
                    if (slices.HasGeneratedChildren(j)) Contract(key);
                    tiers.TryAdd(key, member.IsAbstract || member.IsExtern ? "T0a declaration" : "unclassified");
                    if (((MethodAttributes)method.Flags & MethodAttributes.PinvokeImpl) != 0 ||
                        member.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.ExplicitInterfaceImplementation or MethodKind.Constructor or MethodKind.StaticConstructor) || member.IsAbstract || member.IsExtern || reg.Entries[j] == 0) continue;
                    var trace = slices.Trace(j);
                    string result = runtime.Type(method.Result);
                    bool canBeEmptyVoid = member.MethodKind is MethodKind.Ordinary or MethodKind.PropertySet or MethodKind.ExplicitInterfaceImplementation &&
                        member.ReturnsVoid && !member.Parameters.Any(p => p.RefKind == RefKind.Out);
                    if (ScalarReturn.Prove(pe, trace, result) is double value)
                    {
                        tiers[key] = value == 0 ? "T0d" : "T0c";
                        scalars.Add(j, value);
                        bodies.Add(member.MetadataToken, " { return " + ScalarReturn.Expression(result, value) + "; }");
                    }
                    else if (canBeEmptyVoid && !trace.Handler && trace.Complete && trace.Instructions is [var singleRet] && TypedReturn.IsReturn(singleRet))
                    {
                        tiers[key] = "T0d";
                        empty.Add(j);
                        bodies.Add(member.MetadataToken, " { }");
                    }
                    else if (abi is Win64 && (FieldBarrier.TailSetter(trace, reg.Entries[j], a => RuntimeExports.ForwardsTo(pe, a, mark.Value, entries), member, CaptureField) ?? FieldBarrier.InlineSetter(trace, cardTable.Value, member, CaptureField)) is string assignment)
                    {
                        tiers[key] = "T0e";
                        fieldLeaves.Add(j);
                        expressions.Add(j);
                        bodies.Add(member.MetadataToken, assignment);
                    }
                    else if (IntegerBody.Prove(trace, reg.Entries[j], member, abi) is string expression)
                    {
                        integerBodies.Add(j);
                        tiers[key] = trace.Instructions.Any(op => op.FlowControl == Iced.Intel.FlowControl.ConditionalBranch) ? "T0h" : "T0g";
                        expressions.Add(j);
                        bodies.Add(member.MetadataToken, expression);
                    }
                    else if (trace.Complete && !trace.Handler)
                    {
                        var contract = Contract($"{image.Name}!0x{method.Token:X8}");
                        var sequence = TypedReturn.Sequence(contract);
                        if (sequence != null && TypedReturn.Expression(sequence, member.ReturnType, runtime) is string literal)
                        {
                            expressions.Add(j);
                            if (member.ReturnType.SpecialType != SpecialType.System_String) integerBodies.Add(j);
                            tiers[key] = literal is "null" or "0" or "false" or "0f" or "0d" ? "T0d" : "T0c";
                            bodies.Add(member.MetadataToken, " { return " + literal + "; }");
                        }
                        else if (canBeEmptyVoid && sequence is [var seqRet] && TypedReturn.IsReturn(seqRet) && contract.Calls.Length == 0 && contract.Fields.Length == 0 && contract.Unknowns.Length == 0)
                        {
                            tiers[key] = "T0d"; empty.Add(j); bodies.Add(member.MetadataToken, " { }");
                        }
                        else if (member.MethodKind == MethodKind.StaticConstructor && sequence != null && RegistrationTable.Prove(sequence, allocation.Value ?? 0, TableMethodAt, runtime.Slot, context.GetTypeByMetadataName, CaptureField, member.ContainingType, storageOffset.Value, (t, offset) => FieldAt(t, offset, true)) is { } table)
                        {
                            tiers[key] = "T0f";
                            bodies.Add(member.MetadataToken, table.Body);
                            expressions.Add(j);
                            if (table.Entries.Length != 0) tables.Add(j, table);
                        }
                        else if (EventBody.Prove(contract, member, pe, mark.Value, entries, runtime, storageOffset.Value, CaptureField, (t, offset) => FieldAt(t, offset, true)) is { } eventProof && member.AssociatedSymbol is IEventSymbol evSym)
                        {
                            if (eventProof.IsFieldLike)
                            {
                                var curEv = eventProofs.GetValueOrDefault(evSym.MetadataToken, (null, -1, null, null, -1, null, evSym));
                                eventProofs[evSym.MetadataToken] = member.MethodKind == MethodKind.EventAdd
                                    ? (eventProof.BackingField, j, key, curEv.RemField, curEv.RemIdx, curEv.RemKey, evSym)
                                    : (curEv.AddField, curEv.AddIdx, curEv.AddKey, eventProof.BackingField, j, key, evSym);
                            }
                            else if (eventProof.ExplicitBody != null)
                            {
                                tiers[key] = "T0f";
                                expressions.Add(j);
                                bodies.Add(member.MetadataToken, eventProof.ExplicitBody);
                            }
                        }
                        else if (abi is Win64 && member.MethodKind == MethodKind.Constructor && ConstructorBody.Prove(contract, member, catalog, runtime, fillStubs ? null : initializers, signatures.Value) is { } constructor)
                        {
                            tiers[key] = "T0f";
                            bodies.Add(member.MetadataToken, constructor.Body);
                            expressions.Add(j);
                            if (constructor.Initializer.Length != 0) initializers.Add(member.MetadataToken, constructor.Initializer);
                        }
                        else if (abi is Win64 && sequence != null && !member.IsStatic && member.ReturnsVoid && barrier.Value is ulong helper && FieldBarrier.Setter(sequence, helper, member, CaptureField) is string setter) { expressions.Add(j); tiers[key] = "T0e"; bodies.Add(member.MetadataToken, setter); }
                        else if (FieldBody.Prove(contract, member, storageOffset.Value, (t, offset) => FieldAt(t, offset, true), runtime, abi) is string access)
                        {
                            if (!member.IsStatic && contract.Fields.Length == 1 && member.MethodKind != MethodKind.Constructor && !access.Contains("==", StringComparison.Ordinal) && !access.Contains("!=", StringComparison.Ordinal) && !access.Contains('!') && !access.Contains('<') && !access.Contains('>') && !access.Contains(" is ", StringComparison.Ordinal))
                                fieldLeaves.Add(j);
                            expressions.Add(j);
                            tiers[key] = member.MethodKind == MethodKind.Constructor ? "T0f" : contract.Fields.Length == 1 ? "T0e" : "T0g";
                            bodies.Add(member.MetadataToken, access);
                        }
                        else if (abi is Win64 && StraightCalls.Prove(contract, member, ResolveMethod, context.GetTypeByMetadataName,
                            deterministicTier >= 1 || verb == "verify", storageOffset.Value, (t, offset) => FieldAt(t, offset, true)) is string calls)
                        {
                            expressions.Add(j);
                            tiers[key] = "T0g";
                            bodies.Add(member.MetadataToken, calls);
                        }
                        else if (abi is Win64 && (deterministicTier >= 1 || verb == "verify") &&
                            StructuredBody.Prove(contract, member, ResolveMethod, context.GetTypeByMetadataName,
                                storageOffset.Value, (t, offset) => FieldAt(t, offset, true)) is { } structured)
                        {
                            expressions.Add(j);
                            tiers[key] = structured.TierTag;
                            bodies.Add(member.MetadataToken, structured.Body);
                        }
                        else if ((repair != null || verb is "verify" or "apply") && (IntegerBody.Prove(trace, reg.Entries[j], member, abi, comparison: true) ?? SwitchBody.Proof(trace, reg.Entries[j], member, abi) ?? (ControlFlow.HasCycle(contract.Flow) ? IntegerGraph.Proof(trace, reg.Entries[j], member, abi) : null)) is string proof)
                        {
                            proofs[member.MetadataToken] = proof;
                            expressions.Add(j);
                        }
                    }
                }
                foreach (var (evToken, evInfo) in eventProofs)
                {
                    if (evInfo.AddField != null && evInfo.RemField != null && evInfo.AddField == evInfo.RemField &&
                        evInfo.AddKey != null && evInfo.RemKey != null && evInfo.Event.ExplicitInterfaceImplementations.IsEmpty)
                    {
                        if (verb == "lift" && (!Selected(evInfo.AddKey) || !Selected(evInfo.RemKey))) continue;
                        fieldLikeEvents.Add(evToken);
                        expressions.Add(evInfo.AddIdx);
                        expressions.Add(evInfo.RemIdx);
                        tiers[evInfo.AddKey] = "T0f";
                        tiers[evInfo.RemKey] = "T0f";
                        fieldLikeEventTokens[evInfo.AddKey] = evToken;
                        fieldLikeEventTokens[evInfo.RemKey] = evToken;
                        fieldLikeEventStubs.Add(new(runtime.Name(catalog.Methods[evInfo.AddIdx].Owner), evInfo.Event.Name, evInfo.Event.IsStatic, NativeName(evInfo.Event.Type), evInfo.AddKey, evInfo.RemKey, "T0f"));
                    }
                }
                if (symbol.MetadataToken == 0x02000001 && symbol.MetadataName == "<Module>" && symbol.ContainingNamespace.IsGlobalNamespace && symbol.GetMembers().Length == 0) hasModuleType = true;
                else if (catalog.Types[i].Declaring < 0) top.Add((catalog.Types[i].Token, symbol));
            }
            foreach (var handle in originalMetadata.TypeDefinitions)
                if (!usedDeclarations.Contains(MetadataTokens.GetToken(handle)) &&
                    !(MetadataTokens.GetRowNumber(handle) == 1 && originalMetadata.StringComparer.Equals(originalMetadata.GetTypeDefinition(handle).Name, "<Module>")))
                    throw new InvalidDataException($"Unexpected declaration type in {image.Name}.");
            var nativeMethods = methods.ToDictionary(p => p.Method.MetadataToken, p => catalog.Methods[p.Index].Token);
            var declarationMethods = methods.ToDictionary(p => catalog.Methods[p.Index].Token, p => p.Method.MetadataToken);
            foreach (var (_, method) in methods)
                foreach (var child in StateMethods(method).Where(m => nativeMethods.ContainsKey(m.MetadataToken)))
                    Link($"{image.Name}!0x{nativeMethods[method.MetadataToken]:X8}", $"{image.Name}!0x{nativeMethods[child.MetadataToken]:X8}");
            var localNames = methods.Select(m => m.Method.Name).Where(n => n.Contains(">g__", StringComparison.Ordinal)).ToArray();
            Dictionary<string, BodyScope> bodyScopes = [];
            var markers = (scope == null && submission == null) || !editSource ? null : methods.Where(m => candidateMethods?.Contains($"{image.Name}!0x{catalog.Methods[m.Index].Token:X8}") ?? Selected($"{image.Name}!0x{catalog.Methods[m.Index].Token:X8}")).ToDictionary(m => m.Method.MetadataToken, _ => BodyEdits.ScopeMarker);
            var replacement = submission == null ? null : methods.Where(m => submission.ContainsKey($"{image.Name}!0x{catalog.Methods[m.Index].Token:X8}")).ToDictionary(m => m.Method.MetadataToken, _ => BodyEdits.ScopeMarker);
            var compilerContext = CSharpCompilation.Create(candidateName, references: deps.Select(r => compilerContracts.GetValueOrDefault(r, r)), options: options);
            if ((verb == "verify" || (verb == "lift" && fillStubs)) && supplied == null)
            {
                RejectSymlinkChain(dir, Path.Combine(dir, "src"), isFile: false);
                RejectSymlinkChain(dir, Path.Combine(dir, "src", folder), isFile: false);
            }
            HashSet<string> omissions = [];
            bool useSourceProofs = fillStubs || verb == "verify" && supplied == null && selectedMethods != null;
            List<StubEdit>? activeStubEdits = null;
            bool offlineLift = verb == "lift" && repair == null && supplied == null;
            Func<int, SyntaxTree>? regenerateFreshTree = null;
            Dictionary<int, Func<SyntaxTree>> proofSources = [];
            var proofBodies = proofs.Count == 0 ? bodies : bodies.Concat(proofs).ToDictionary();
            if (verb == "lift" && fillStubs)
            {
                string assemblySourceDir = Path.Combine(dir, "src", folder);
                if (!Directory.Exists(assemblySourceDir))
                    throw new InvalidDataException($"Missing recovery source directory for {image.Name}.");
                var seenCaseInsensitive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string srcPath in EnumerateVerifiedSourceFiles(dir, assemblySourceDir))
                {
                    string rel = Path.GetRelativePath(dir, srcPath);
                    if (!seenCaseInsensitive.Add(rel))
                        throw new InvalidDataException($"Ambiguous case-insensitive source file collision: {rel}.");
                    string text = File.ReadAllText(srcPath);
                    startingSource[srcPath] = text;
                    var tree = CSharpSyntaxTree.ParseText(text);
                    originals.Add(tree);
                    trees.Add(tree);
                    paths.Add(srcPath);
                }
                if (paths.Count == 0)
                    throw new InvalidDataException($"No source files found in {assemblySourceDir}.");
            }
            else if (verb == "verify" && supplied == null && selectedMethods != null)
            {
                foreach (var (nativeToken, symbol) in top)
                {
                    string leaf = SourcePaths.TypeStem(used, symbol.MetadataName, nativeToken);
                    string path = Path.Combine(dir, "src", folder, leaf + ".cs");
                    RejectSymlinkChain(dir, path, isFile: true);
                    if (!File.Exists(path)) throw new InvalidDataException("Missing candidate source.");
                    var content = File.ReadAllBytes(path);
                    snapshot.Add(Path.GetRelativePath(dir, path), content);
                    using var stream = new MemoryStream(content);
                    var tree = CSharpSyntaxTree.ParseText(Microsoft.CodeAnalysis.Text.SourceText.From(stream, Encoding.UTF8));
                    originals.Add(tree);
                    trees.Add(tree);
                    paths.Add(path);
                }
            }
            else
            {
                var activeEvents = verb == "lift" ? fieldLikeEvents : null;
                var scaffoldTrees = top.Select(t => Declarations.Source(t.Symbol, initializers: initializers, imports: imports, fieldLikeEvents: activeEvents)).ToArray();
                var attributeContext = compilerContext.AddSyntaxTrees(scaffoldTrees);
                string AssemblyHeader()
                {
                    string attributes = original.Identity.Version == new Version(0, 0, 0, 0) ? "" : $"[assembly: global::System.Reflection.AssemblyVersion(\"{original.Identity.Version}\")]\n";
                    if (declarationBytes != null && originalMetadata.GetAssemblyDefinition().HashAlgorithm != System.Reflection.AssemblyHashAlgorithm.Sha1)
                        attributes += $"[assembly: global::System.Reflection.AssemblyAlgorithmId((global::System.Configuration.Assemblies.AssemblyHashAlgorithm){(int)originalMetadata.GetAssemblyDefinition().HashAlgorithm})]\n";
                    if (original.Identity.CultureName.Length != 0) attributes += "[assembly: global::System.Reflection.AssemblyCulture(" + SymbolDisplay.FormatLiteral(original.Identity.CultureName, true) + ")]\n";
                    return attributes;
                }
                string headerAttributes = AssemblyHeader();
                SyntaxTree BuildTopTree(int topIndex, IReadOnlyDictionary<int, string>? bodySet)
                {
                    var (_, symbol) = top[topIndex];
                    var source = Declarations.Source(symbol, bodySet, initializers, imports, fieldLikeEvents: activeEvents);
                    var bound = Declarations.BindGeneratedCode(attributeContext, scaffoldTrees[topIndex], source, symbol, detail =>
                    {
                        if (omissions.Add(detail)) Console.Error.WriteLine(detail);
                    });
                    return topIndex == 0 && headerAttributes.Length != 0 ? CSharpSyntaxTree.ParseText(headerAttributes + bound.ToString()) : bound;
                }
                regenerateFreshTree = topIndex =>
                {
                    var selectedBodies = scope == null ? bodies : bodies.Where(p => Selected($"{image.Name}!0x{nativeMethods[p.Key]:X8}")).ToDictionary();
                    var scaffold = BuildTopTree(topIndex, null);
                    var generated = BuildTopTree(topIndex, bodies);
                    var selected = scope == null ? generated : BuildTopTree(topIndex, selectedBodies);
                    string path = paths[topIndex];
                    if (editSource && startingSource.TryGetValue(path, out var priorText) && priorText != null)
                        return BodyEdits.Merge(CSharpSyntaxTree.ParseText(priorText), scaffold, generated, selected, localNames, recorded.GetValueOrDefault(Path.GetRelativePath(dir, path).Replace(Path.DirectorySeparatorChar, '/')), bodyScopes.GetValueOrDefault(path), replacement == null ? null : BodyEdits.Scope(BuildTopTree(topIndex, replacement)));
                    return selected;
                };
                for (int topIndex = 0; topIndex < top.Count; topIndex++)
                {
                    var (nativeToken, symbol) = top[topIndex];

                    string leaf = SourcePaths.TypeStem(used, symbol.MetadataName, nativeToken);
                    string path = Path.Combine(dir, "src", folder, leaf + ".cs");
                    if (supplied == null) RejectSymlinkChain(dir, path, isFile: true);
                    SyntaxTree Source(IReadOnlyDictionary<int, string>? bodySet) => BuildTopTree(topIndex, bodySet);
                    var scaffold = Source(null);
                    var generated = Source(bodies);
                    var selected = scope == null ? generated : Source(bodies.Where(p => Selected($"{image.Name}!0x{nativeMethods[p.Key]:X8}")).ToDictionary());
                    var tree = verb == "lift" ? selected : scaffold;
                    var initial = scaffold;
                    if (editSource && !startingSource.ContainsKey(path)) startingSource.Add(path, File.Exists(path) ? File.ReadAllText(path) : null);
                    if (supplied == null && (editSource ? startingSource[path] != null : File.Exists(path)))
                    {
                        if (verb == "verify")
                        {
                            var content = File.ReadAllBytes(path);
                            snapshot.Add(Path.GetRelativePath(dir, path), content);
                            using var stream = new MemoryStream(content);
                            initial = tree = CSharpSyntaxTree.ParseText(Microsoft.CodeAnalysis.Text.SourceText.From(stream, Encoding.UTF8));
                        }
                        else initial = tree = CSharpSyntaxTree.ParseText(editSource ? startingSource[path]! : File.ReadAllText(path));
                        if (editSource)
                        {
                            if (markers != null) bodyScopes.Add(path, BodyEdits.Scope(Source(markers)));
                            tree = BodyEdits.Merge(tree, scaffold, generated, selected, localNames, recorded.GetValueOrDefault(Path.GetRelativePath(dir, path).Replace(Path.DirectorySeparatorChar, '/')), bodyScopes.GetValueOrDefault(path), replacement == null ? null : BodyEdits.Scope(Source(replacement)));
                        }
                    }
                    else if (verb == "verify" && supplied == null) throw new InvalidDataException("Missing candidate source.");
                    int treeIndex = topIndex;
                    proofSources[treeIndex] = () => BuildTopTree(treeIndex, proofBodies);
                    generatedTrees.Add(proofs.Count == 0 ? generated : Source(proofBodies));
                    originals.Add(verb == "lift" ? initial : tree);
                    trees.Add(tree);
                    paths.Add(path);
                }
            }
            if (verb == "verify" && supplied == null)
            {
                string assemblySourceDir = Path.Combine(dir, "src", folder);
                RejectSymlinkChain(dir, assemblySourceDir, isFile: false);
                if (Directory.Exists(assemblySourceDir))
                {
                    var loadedExact = paths.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
                    var seenCaseInsensitive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string primary in paths)
                    {
                        string rel = Path.GetRelativePath(dir, primary);
                        if (!seenCaseInsensitive.Add(rel))
                            throw new InvalidDataException($"Ambiguous case-insensitive source file collision: {rel}.");
                    }

                    foreach (string extraPath in EnumerateVerifiedSourceFiles(dir, assemblySourceDir))
                    {
                        string full = Path.GetFullPath(extraPath);
                        if (loadedExact.Contains(full)) continue;
                        string rel = Path.GetRelativePath(dir, extraPath);
                        if (!seenCaseInsensitive.Add(rel))
                            throw new InvalidDataException($"Ambiguous case-insensitive source file collision: {rel}.");
                        loadedExact.Add(full);
                        var content = File.ReadAllBytes(extraPath);
                        snapshot.Add(rel, content);
                        using var stream = new MemoryStream(content);
                        var extraTree = CSharpSyntaxTree.ParseText(Microsoft.CodeAnalysis.Text.SourceText.From(stream, Encoding.UTF8));
                        originals.Add(extraTree);
                        trees.Add(extraTree);
                        paths.Add(extraPath);
                    }
                }
            }
            var baselineCompilation = compilerContext.AddSyntaxTrees(originals).WithOptions(options.WithAllowUnsafe(original.Modules.Any(m => m.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Security.UnverifiableCodeAttribute")) || trees.Any(t => t.GetRoot().DescendantTokens().Any(n => n.IsKind(SyntaxKind.UnsafeKeyword)))));
            if (useSourceProofs && expressions.Count != 0)
            {
                HashSet<INamedTypeSymbol> roots = new(SymbolEqualityComparer.Default);
                foreach (var (j, member) in methods)
                {
                    if (!expressions.Contains(j)) continue;
                    var root = member.ContainingType;
                    while (root.ContainingType != null) root = root.ContainingType;
                    roots.Add(root);
                }
                var names = roots.Select(NativeName).ToHashSet(StringComparer.Ordinal);
                foreach (var tree in originals)
                    generatedTrees.Add(WithoutProofTypes(baselineCompilation, tree, names));
                var templates = roots.Select(symbol => (symbol, tree: Declarations.Source(symbol,
                    initializers: initializers, imports: imports, fieldLikeEvents: fieldLikeEvents))).ToArray();
                var attributes = compilerContext.AddSyntaxTrees(generatedTrees).AddSyntaxTrees(templates.Select(t => t.tree));
                foreach (var (symbol, template) in templates)
                {
                    SyntaxTree ProofSource() => Declarations.BindGeneratedCode(attributes, template,
                        Declarations.Source(symbol, proofBodies, initializers, imports, fieldLikeEvents: fieldLikeEvents), symbol, detail =>
                        {
                            if (omissions.Add(detail)) Console.Error.WriteLine(detail);
                        });
                    proofSources[generatedTrees.Count] = ProofSource;
                    generatedTrees.Add(ProofSource());
                }
            }
            bool RemoveErrors(CSharpCompilation compilation, IEnumerable<Diagnostic> diagnostics, bool proof)
            {
                var sources = proof ? generatedTrees : trees;
                HashSet<int> changed = [];
                foreach (var error in diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                {
                    if (error.Location.SourceTree is not { } tree) continue;
                    int ti = sources.IndexOf(tree);
                    if (!proofSources.ContainsKey(ti)) continue;
                    var node = tree.GetRoot().FindToken(error.Location.SourceSpan.Start).Parent?.AncestorsAndSelf()
                        .FirstOrDefault(n => n is MethodDeclarationSyntax or AccessorDeclarationSyntax or ConstructorDeclarationSyntax);
                    if (node == null || compilation.GetSemanticModel(tree).GetDeclaredSymbol(node) is not IMethodSymbol declared) continue;
                    string owner = NativeName(declared.ContainingType);
                    if (methods.Where(m => m.Method.MetadataName == declared.MetadataName && m.Method.IsStatic == declared.IsStatic &&
                        runtime.Name(catalog.Methods[m.Index].Owner) == owner && Matches(declared, m.Method, runtime.Signature(m.Index))).Take(2).ToArray() is not [var bad]) continue;
                    int token = bad.Method.MetadataToken;
                    string key = $"{image.Name}!0x{catalog.Methods[bad.Index].Token:X8}";
                    if (!bodies.Remove(token)) continue;
                    if (proofs.Count != 0) proofBodies.Remove(token);
                    initializers.Remove(token);
                    expressions.Remove(bad.Index);
                    tiers[key] = "unclassified";
                    if (offlineLift && Selected(key)) revertedBodyCount++;
                    changed.Add(ti);
                }
                foreach (int ti in changed)
                {
                    generatedTrees[ti] = proofSources[ti]();
                    if (offlineLift && regenerateFreshTree != null) trees[ti] = regenerateFreshTree(ti);
                }
                return changed.Count != 0;
            }

            using var expressionBytes = new MemoryStream();
            while (expressions.Count != 0)
            {
                var proofCompilation = baselineCompilation.RemoveAllSyntaxTrees().AddSyntaxTrees(generatedTrees);
                var emission = proofCompilation.Emit(expressionBytes);
                if (emission.Success) break;
                if ((offlineLift || verb == "verify") && RemoveErrors(proofCompilation, emission.Diagnostics, proof: true))
                {
                    expressionBytes.SetLength(0);
                    continue;
                }
                compileErrors = [.. emission.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => "Expression proof: " + d)];
                failedImage = image.Name;
                return;
            }
            if (verb == "lift" && fillStubs)
            {
                var liftedStubs = new List<LiftedStub>();
                foreach (var (j, member) in methods)
                {
                    string key = $"{image.Name}!0x{catalog.Methods[j].Token:X8}";
                    if (!bodies.TryGetValue(member.MetadataToken, out var body)) continue;
                    liftedStubs.Add(new(j, key, runtime.Name(catalog.Methods[j].Owner), member, runtime.Signature(j), body, initializers.GetValueOrDefault(member.MetadataToken), tiers[key]));
                }
                activeStubEdits = StubFiller.Plan(baselineCompilation, originals, liftedStubs, fieldLikeEventStubs, catalog, Selected);
                foreach (var group in activeStubEdits.GroupBy(e => e.TreeIndex))
                    trees[group.Key] = StubFiller.Apply(originals[group.Key], [.. group]);
            }
            var edits = supplied == null ? AssemblyEdits.Emit(baselineCompilation, trees,
                offlineLift && !fillStubs ? (batch, errors) => RemoveErrors(batch, errors, proof: false) : null) : new AssemblyEditResult(baselineCompilation, [], []);
            if (edits.Diagnostics != null) { compileErrors = edits.Diagnostics; failedImage = image.Name; return; }
            if (verb == "lift" && fillStubs && activeStubEdits != null && edits.Rejected.Count != 0)
            {
                foreach (int rejectedTree in edits.Rejected.Keys.ToArray())
                {
                    var treeEdits = activeStubEdits.Where(e => e.TreeIndex == rejectedTree).ToList();
                    List<StubEdit> surviving = [];
                    foreach (var edit in treeEdits)
                    {
                        var singleTree = StubFiller.Apply(originals[rejectedTree], [.. surviving, edit]);
                        var probeList = originals.ToList();
                        probeList[rejectedTree] = singleTree;
                        var singleAttempt = AssemblyEdits.Emit(baselineCompilation, probeList);
                        if (singleAttempt.Diagnostics == null && singleAttempt.Rejected.Count == 0)
                            surviving.Add(edit);
                        else
                        {
                            revertedBodyCount += edit.Keys.Length;
                            foreach (string rk in edit.Keys) tiers[rk] = "unclassified";
                        }
                    }
                    activeStubEdits.RemoveAll(e => e.TreeIndex == rejectedTree);
                    activeStubEdits.AddRange(surviving);
                    trees[rejectedTree] = StubFiller.Apply(originals[rejectedTree], surviving);
                }
                edits = AssemblyEdits.Emit(baselineCompilation, trees);
                if (edits.Diagnostics != null) { compileErrors = edits.Diagnostics; failedImage = image.Name; return; }
            }
            using var expressionPe = expressions.Count != 0 ? new System.Reflection.PortableExecutable.PEReader(new MemoryStream(expressionBytes.ToArray())) : null;
            var expressionRef = expressionPe == null ? null : MetadataReference.CreateFromImage(expressionBytes.ToArray());
            var expressionReader = expressionRef == null ? null : CSharpCompilation.Create("ExpressionReader", references: deps.Append(expressionRef), options: options);
            var expressionAssembly = expressionReader?.GetAssemblyOrModuleSymbol(expressionRef!) as IAssemblySymbol;
            var families = methods.Where(m => (verb != "verify" || Selected($"{image.Name}!0x{catalog.Methods[m.Index].Token:X8}")) && slices.HasGeneratedChildren(m.Index)).Select(m => Group($"{image.Name}!0x{catalog.Methods[m.Index].Token:X8}")).Where(g => g.Length > 1).ToArray();
            var simpleOriginal = new Lazy<bool>(() => SimpleScope.Matches(originalPe, catalog, image, runtime));
            var candidateReader = CSharpCompilation.Create("CandidateReader", references: deps, options: options);
            if ((repair != null || submission != null) && applyModel)
            {
                Directory.CreateDirectory(dir);
                string referenceContext = repair == null ? "" : Reports.Digest(targets.Values.Select(t => SourcePaths.Escape(t.Name)).Where(f => f != folder).Order(StringComparer.Ordinal).Select(f => new[] { f, Reports.Hash(snapshot.GetValueOrDefault(f) ?? peerImages[f]) }));
                List<(Action Fetch, Func<bool> Check)> requests = [];
                foreach (var (index, method) in methods)
                {
                    string key = $"{image.Name}!0x{catalog.Methods[index].Token:X8}";
                    if (submission != null && !submission.ContainsKey(key)) continue;
                    bool family = (submission != null || repair!.Tier == 2) && slices.HasGeneratedChildren(index);
                    if (submission != null)
                    {
                        if (method.IsAbstract || method.IsExtern || reg.Entries[index] == 0)
                        {
                            failures.Add(key, new(key, "unknown", 0, null, [], [], ["Select a method with a native body."]));
                            continue;
                        }
                    }
                    else if (!Selected(key) || !family && bodies.ContainsKey(method.MetadataToken) || method.IsAbstract || method.IsExtern || reg.Entries[index] == 0) continue;
                    var contract = Contract(key);
                    if (submission == null && (!contract.CompleteExtent || contract.OpaqueHandler || contract.Unknowns.Length != 0 && !proofs.ContainsKey(method.MetadataToken) && !(family && bodies.ContainsKey(method.MetadataToken)))) continue;
                    if (repair?.Tier == 1 && (Group(key).Length > 1 || method.Name == "MoveNext" || method.ContainingType.Name.Contains("<>c") || ControlFlow.HasCycle(contract.Flow))) continue;
                    Review? CompareScope(byte[] candidate)
                    {
                        var familyMethods = Family(key)!;
                        var comparison = CheckImage(candidate, MetadataReference.CreateFromImage(candidate), key, familyMethods, DeclaringTypes(familyMethods), [], baselineCompilation, probe: true);
                        var reviews = comparison.Items;
                        if (comparison.Checked != familyMethods.Count)
                            reviews.Add(new(key, "unpaired", 0, null, [], [], ["Check every method in the selected family."]));
                        if (reviews.Count == 0) return null;
                        return new(key, "parity", 0, null, [.. reviews.SelectMany(r => r.Diagnostics)], [.. reviews.SelectMany(r => r.Findings)], [.. reviews.SelectMany(r => r.Unresolved.Select(u => r.Method + ": " + u))]);
                    }
                    if (submission == null && (family || File.Exists(report)) && CompareScope(edits.Bytes) == null) continue;
                    string owner = runtime.Name(catalog.Methods[index].Owner);
                    var signature = runtime.Signature(index);
                    var selection = ModelBody.Select(edits.Compilation, owner, method, signature);
                    int treeIndex = submission == null || selection.Node == null ? -1 : edits.Compilation.SyntaxTrees.ToList().IndexOf(selection.Node.SyntaxTree);
                    if (submission == null && selection.Body == null) continue;
                    var children = family ? Group(key).Skip(1).Where(c => c.Identity.DeclaringType == owner).Select(c => indices[c.Key]).ToHashSet() : [];
                    var locals = methods.Where(m => children.Contains(m.Index) && m.Method.Name.Contains(">g__", StringComparison.Ordinal)).Select(m => (m.Method, runtime.Signature(m.Index))).ToArray();
                    (Review? Review, object? Sites) Check(string response)
                    {
                        var proposed = ModelBody.Edit(response, edits, contract, owner, method, signature, proofs.GetValueOrDefault(method.MetadataToken), (candidate, member) => MethodParity.Compare(contract, pe.Base, candidate, member, null, parityOptions, null, DiagnosticSlot, null, OriginalMethod, referencePe, runtime.SameVirtualSlot, OriginalHelper, slices.StaticRootedFields), CompareScope, family || submission != null, locals);
                        edits = proposed.Result;
                        return (proposed.Review, proposed.Sites);
                    }
                    if (submission == null)
                        requests.Add(repair!.Request(input, policy, key, ModelBody.Evidence(pe.Base, key, Group(key)), selection.Header, referenceContext, Check, review => failures.Add(key, review)));
                    else if (Check(submission[key]).Review is { } rejected)
                        failures.Add(key, rejected);
                    else
                    {
                        acceptedCandidates.Add(key);
                        if (treeIndex >= 0) bodyScopes.GetValueOrDefault(paths[treeIndex])?.Retained.Remove(BodyEdits.Key(selection.Node!));
                    }
                }
                while (requests.Count != 0)
                {
                    Parallel.ForEach(requests, new ParallelOptions { MaxDegreeOfParallelism = 4 }, request => request.Fetch());
                    List<(Action Fetch, Func<bool> Check)> pending = [];
                    foreach (var request in requests)
                        if (!request.Check()) pending.Add(request);
                    requests = pending;
                }
            }
            var compilation = edits.Compilation;
            byte[] bytes = suppliedBytes == null ? edits.Bytes : suppliedBytes[folder];
            var candidateRef = MetadataReference.CreateFromImage(bytes);
            HashSet<(string Method, string Code)> imageChecks = [];

            var imageCheck = CheckImage(bytes, candidateRef, scope, selectedMethods, selectedTypes, imageChecks, compilation, probe: false, stageDrafts: !offlineLift);

            if (offlineLift)
            {
                int ProposedCount() => methods.Count(m => bodies.ContainsKey(m.Method.MetadataToken) &&
                    Selected($"{image.Name}!0x{catalog.Methods[m.Index].Token:X8}")) + fieldLikeEventTokens.Count;
                int proposed = fillStubs ? 0 : ProposedCount();
                while (true)
                {
                    HashSet<int> affected = [];
                    if (activeStubEdits != null)
                    {
                        foreach (var bad in activeStubEdits.Where(e => e.Keys.Any(key => !imageCheck.ProvenBodies.Contains(key)) ||
                            edits.Rejected.ContainsKey(e.TreeIndex)).ToArray())
                        {
                            activeStubEdits.Remove(bad);
                            affected.Add(bad.TreeIndex);
                            revertedBodyCount += bad.Keys.Length;
                            foreach (string key in bad.Keys) tiers[key] = "unclassified";
                        }
                        foreach (int ti in affected)
                            trees[ti] = StubFiller.Apply(originals[ti], activeStubEdits.Where(e => e.TreeIndex == ti).ToList());
                    }
                    else if (regenerateFreshTree != null)
                    {
                        foreach (var (j, member) in methods)
                        {
                            string key = $"{image.Name}!0x{catalog.Methods[j].Token:X8}";
                            if (!Selected(key) || !bodies.ContainsKey(member.MetadataToken) && !fieldLikeEventTokens.ContainsKey(key)) continue;
                            var root = member.ContainingType;
                            while (root.ContainingType != null) root = root.ContainingType;
                            int ti = top.FindIndex(t => SymbolEqualityComparer.Default.Equals(t.Symbol, root));
                            if (imageCheck.ProvenBodies.Contains(key) && !edits.Rejected.ContainsKey(ti)) continue;
                            bodies.Remove(member.MetadataToken);
                            initializers.Remove(member.MetadataToken);
                            tiers[key] = "unclassified";
                            if (fieldLikeEventTokens.TryGetValue(key, out int evTok))
                            {
                                fieldLikeEvents.Remove(evTok);
                                foreach (var paired in fieldLikeEventTokens.Where(p => p.Value == evTok).Select(p => p.Key).ToArray())
                                {
                                    fieldLikeEventTokens.Remove(paired);
                                    tiers[paired] = "unclassified";
                                }
                            }
                            if (ti >= 0) affected.Add(ti);
                        }
                        foreach (int ti in affected)
                            trees[ti] = generatedTrees[ti] = regenerateFreshTree(ti);
                    }
                    if (affected.Count == 0) break;
                    edits = AssemblyEdits.Emit(baselineCompilation, trees);
                    if (edits.Diagnostics != null) { compileErrors = edits.Diagnostics; failedImage = image.Name; return; }
                    compilation = edits.Compilation;
                    bytes = edits.Bytes;
                    candidateRef = MetadataReference.CreateFromImage(bytes);
                    imageChecks.Clear();
                    imageCheck = CheckImage(bytes, candidateRef, scope, selectedMethods, selectedTypes, imageChecks, compilation, probe: false, stageDrafts: false);
                }
                if (activeStubEdits != null)
                    acceptedBodyCount += activeStubEdits.Sum(e => e.Keys.Length);
                else
                {
                    int accepted = ProposedCount();
                    acceptedBodyCount += accepted;
                    revertedBodyCount += proposed - accepted;
                    foreach (var (j, member) in methods)
                    {
                        string key = $"{image.Name}!0x{catalog.Methods[j].Token:X8}";
                        if (!Selected(key) || member.IsAbstract || member.IsExtern || bodies.ContainsKey(member.MetadataToken) || fieldLikeEventTokens.ContainsKey(key)) continue;
                        if (contracts.TryGetValue(key, out var group))
                        {
                            string draftPath = $"drafts/{folder}/0x{catalog.Methods[j].Token:X8}.txt";
                            Stage(Path.Combine(dir, draftPath), Encoding.UTF8.GetBytes(Slice.Render(pe.Base, key, group)));
                            int idx = imageCheck.Items.FindIndex(r => r.Method == key);
                            if (idx >= 0 && imageCheck.Items[idx].Draft == null)
                                imageCheck.Items[idx] = imageCheck.Items[idx] with { Draft = draftPath };
                        }
                    }
                }
            }

            completedChecks.UnionWith(imageChecks);
            compiled.Add(name, compilation);
            int fileIndex = 0;
            foreach (var tree in compilation.SyntaxTrees)
            {
                string path = paths[fileIndex++];
                if (verb == "verify") continue;
                if (editSource) acceptedBodies[Path.GetRelativePath(dir, path).Replace(Path.DirectorySeparatorChar, '/')] = BodyEdits.Hashes(tree, generatedTrees[fileIndex - 1], bodyScopes.GetValueOrDefault(path), localNames);
                byte[] content = Encoding.UTF8.GetBytes(tree.ToString());
                snapshot.Add(Path.GetRelativePath(dir, path), content);
                if (!File.Exists(path) || File.ReadAllText(path) != tree.ToString()) Stage(path, content);
            }
            if (supplied == null) Stage(Path.Combine(dir, "build", folder), bytes);
            snapshot.Add(folder, bytes);
            builtReferences.Add(name, candidateRef);
            count += imageCheck.Checked;
            passed += imageCheck.Passed.Count;
            items.AddRange(imageCheck.Items);

            (int Checked, HashSet<string> Passed, HashSet<string> ProvenBodies, List<Review> Items) CheckImage(byte[] bytes, MetadataReference candidateRef, string? scope, HashSet<string>? selectedMethods, HashSet<string>? selectedTypes, HashSet<(string Method, string Code)> completedChecks, CSharpCompilation compilation, bool probe, bool stageDrafts = true)
            {
                bool Selected(string key) => selectedMethods == null || selectedMethods.Contains(key);
                int count = 0;
                HashSet<string> passed = new(StringComparer.Ordinal);
                HashSet<string> provenBodies = new(StringComparer.Ordinal);
                List<Review> items = [];
                var reader = candidateReader.AddReferences(candidateRef);
                var candidate = (IAssemblySymbol)reader.GetAssemblyOrModuleSymbol(candidateRef)!;
                if (candidate.Identity.Name != candidateName) throw new InvalidDataException("Candidate assembly identity changed.");
                using var managedPe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(bytes));
                var shimReader = managedPe.GetMetadataReader();
                var shimNames = new CallNames(shimReader);
                var shimMethods = parityOptions.ShimAssemblies.Contains(image.Name) ? shimReader.MethodDefinitions.GroupBy(h => shimNames.Method(h)!).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single()) : null;
                Dictionary<int, StorageDefinition?> storageDefinitions = [];
                StorageDefinition? ResolveStorage(int index)
                {
                    if (storageDefinitions.TryGetValue(index, out var known)) return known;
                    string dependency = catalog.Assemblies[catalog.Images[catalog.TypeImages[index]].Assembly].Name;
                    dependency = parityOptions.AssemblyAliases.GetValueOrDefault(dependency, dependency);
                    var assemblies = reader.SourceModule.ReferencedAssemblySymbols.Where(a => a.Name == dependency).Take(2).ToArray();
                    var type = assemblies is [var assembly] ? assembly.GetTypeByMetadataName(runtime.Name(index)) : null;
                    var module = type?.ContainingModule.GetMetadata();
                    return storageDefinitions[index] = type == null || module == null ? null : new(module.GetMetadataReader(), MetadataTokens.TypeDefinitionHandle(type.MetadataToken & 0xffffff), !compilerReferences.ContainsKey(dependency) && reader.GetMetadataReference(type.ContainingAssembly) == files.GetValueOrDefault(dependency));
                }
                bool omittedAttributes = declarationBytes != null && catalog.Version < 29 && image.AttributeCount > 0;
                bool implementation = candidate.Identity.Equals(original.Identity) && !candidate.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.ReferenceAssemblyAttribute");
                bool globals = !omittedAttributes && implementation && (declarationBytes == null ? DeclarationMetadata.Matches(originalPe, managedPe, globalsOnly: true) : DeclarationMetadata.NativeGlobalsMatch(originalPe, managedPe, compilation));
                Dictionary<string, MethodContract?> generatedMatches = [];
                Dictionary<string, List<Finding>> familyFindings = [];
                HashSet<(string Parent, string Child)> pairedEdges = [];
                Dictionary<string, string[]> familyObligations = [];
                Dictionary<string, FamilyComparison> comparisons = [];
                if (families.Length != 0)
                {
                    int? Slot(string member) => signatures.Value[member].ToArray() is [int id] && catalog.Methods[id].Slot != ushort.MaxValue ? catalog.Methods[id].Slot : null;
                    string OwnerKey(MethodContract c) => CilFamilies.OwnerKey(originalMetadata, System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle(declarationMethods[c.Identity.Token] & 0xffffff));
                    var managed = CilFamilies.Read(managedPe, families.Select(g => OwnerKey(g[0])).ToHashSet(), Slot).ToDictionary(f => f.Owner);
                    foreach (var group in families)
                    {
                        var parent = group[0];
                        foreach (var body in group.Skip(1)) generatedMatches[body.Key] = null;
                        if (!managed.TryGetValue(OwnerKey(parent), out var family)) continue;
                        var expected = group.Skip(1).Select(body =>
                        {
                            var row = catalog.Methods[indices[body.Key]];
                            string kind = row.Name == "MoveNext" ? "state" : row.Name.Contains(">g__", StringComparison.Ordinal) ? "local" : "lambda";
                            return CilFamilies.Describe(body, family.Owner, kind, row.Name, row.Parameters.Count);
                        }).ToArray();
                        var comparison = FamilyParity.Compare(parent, group[1..], expected, family);
                        comparisons[parent.Key] = comparison;
                        foreach (var (key, body) in comparison.Pairs)
                        {
                            generatedMatches[key] = body;
                            comparisons[key] = comparison;
                            pairedEdges.Add((parent.Key, key));
                        }
                        foreach (var findings in comparison.Findings) familyFindings[findings.Key] = [.. findings];
                        foreach (var obligations in comparison.Obligations) familyObligations[obligations.Key] = [.. obligations];
                    }
                }
                var localTokens = generatedMatches.Where(p => p.Value != null && catalog.Methods[indices[p.Key]].Name.Contains(">g__", StringComparison.Ordinal)).ToDictionary(p => catalog.Methods[indices[p.Key]].Token, p => p.Value!.Identity.Token);
                bool exactDeclarations = !omittedAttributes && implementation && originalMetadata.TypeDefinitions.Count == image.Types.Count + (hasModuleType ? 0 : 1) && DeclarationMetadata.Matches(originalPe, managedPe, localTokens: localTokens.ToDictionary(p => (uint)declarationMethods[p.Key], p => p.Value));
                bool declarations = !omittedAttributes && (exactDeclarations || globals && declarationMethods.All(p => p.Key == (uint)p.Value) && DeclarationOnlyScope.Matches(originalPe, managedPe, catalog, image));
                var unselectedLocals = !isScoped ? null : generatedMatches.Where(p => p.Value == null && !Selected(p.Key)).Select(p => catalog.Methods[indices[p.Key]].Token).ToHashSet();
                bool simple = !omittedAttributes && globals && simpleOriginal.Value && SimpleScope.Matches(managedPe, catalog, image, runtime, localTokens, unselectedLocals);
                var aliases = comparisons.Values.Distinct().SelectMany(c => c.Types).Distinct().GroupBy(p => p.Key).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Value);
                var stateMachineAliases = ResolveStateMachineAliases(Enumerable.Range(image.Types.Start, image.Types.Count).Select(runtime.Name), candidate, aliases);
                var displayClassAliases = ResolveDisplayClassAliases(
                    Enumerable.Range(image.Types.Start, image.Types.Count).Select(i => (
                        runtime.Name(i),
                        Enumerable.Range(catalog.Types[i].Methods.Start, catalog.Types[i].Methods.Count).Select(m => catalog.Methods[m].Name))),
                    candidate,
                    aliases);
                HashSet<string> resolvedTypeAliases = new(stateMachineAliases, StringComparer.Ordinal);
                resolvedTypeAliases.UnionWith(displayClassAliases);
                var resolvedTypeMap = resolvedTypeAliases.Count == 0 ? null : resolvedTypeAliases.ToDictionary(n => n, n => aliases[n], StringComparer.Ordinal);
                var resolvedTypeRegex = resolvedTypeMap == null ? null : FamilyComparison.CompileTypePattern(resolvedTypeMap);
                var lambdaMethodAliases = ResolveLambdaMethodAliases(
                    methods.Select(m => (m.Index, runtime.Name(catalog.Methods[m.Index].Owner), m.Method, runtime.Signature(m.Index))),
                    candidate,
                    aliases);
                Dictionary<(string Owner, string Method), (string Owner, string Method)>? lambdaMemberMap = null;
                if (lambdaMethodAliases.Count != 0)
                {
                    lambdaMemberMap = [];
                    foreach (var (methodIndex, candMethod) in lambdaMethodAliases)
                    {
                        string nativeOwner = runtime.Name(catalog.Methods[methodIndex].Owner);
                        string candidateOwner = aliases.GetValueOrDefault(nativeOwner, nativeOwner);
                        lambdaMemberMap[($"{image.Name}!{nativeOwner}", catalog.Methods[methodIndex].Name)] =
                            ($"{image.Name}!{candidateOwner}", candMethod.MetadataName);
                    }
                }
                for (int i = image.Types.Start; i < image.Types.Start + image.Types.Count; i++)
                {
                    string typeName = runtime.Name(i), key = $"{image.Name}!0x{catalog.Types[i].Token:X8}";
                    if (selectedTypes != null && !selectedTypes.Contains(key)) continue;
                    var actualType = candidate.GetTypeByMetadataName(aliases.GetValueOrDefault(typeName, typeName));
                    if (actualType == null) items.Add(new(key, "unpaired", 0, null, [], [], ["Pair the candidate type."]));
                    else
                    {
                        var originalType = original.GetTypeByMetadataName(typeName)!;
                        string? PairedLambda(IMethodSymbol method)
                        {
                            if (!nativeMethods.TryGetValue(method.MetadataToken, out uint nativeToken)) return null;
                            string methodKey = $"{image.Name}!0x{nativeToken:X8}";
                            if (generatedMatches.TryGetValue(methodKey, out var match) && match != null)
                                return actualType.GetMembers().OfType<IMethodSymbol>().SingleOrDefault(m => m.MetadataToken == match.Identity.Token)?.MetadataName;
                            if (indices.TryGetValue(methodKey, out int index) && lambdaMethodAliases.TryGetValue(index, out var alias))
                                return alias.MetadataName;
                            return !generatedMatches.ContainsKey(methodKey) && actualType.GetMembers(method.MetadataName).Length == 1 ? method.MetadataName : null;
                        }
                        var findings = TypeParity.Compare(key, originalType, actualType, code => completedChecks.Add((key, code)), aliases, PairedLambda, parityOptions.AssemblyAliases);
                        List<string> issues = [.. propertyIssues.GetValueOrDefault(i) ?? []];
                        if (verb == "verify" || shimMethods != null)
                        {
                            bool Accessor(IMethodSymbol? member, int offset)
                            {
                                if (offset < 0 || member == null) return offset < 0 && member == null;
                                int j = catalog.Types[i].Methods.Start + offset;
                                var method = catalog.Methods[j];
                                return member.MetadataName == method.Name && member.IsStatic == ((method.Flags & 16) != 0) &&
                                    DeclarationJoin.Matches(member, runtime.Signature(j)) && DeclarationJoin.RefModes(member, method, catalog, runtime);
                            }
                            issues.AddRange(DeclarationJoin.PropertyIssues(catalog, i, actualType, "candidate", Accessor));
                        }
                        if (findings.Length != 0 || issues.Count != 0) items.Add(new(key, findings.Length == 0 ? "unpaired" : "parity", 0, null, [], findings, [.. issues]));
                        else if (!isScoped && !simple && !declarations && catalog.Types[i].Methods.Count == 0) items.Add(new(key, "unknown", 0, null, [], [], ["Check the complete declaration and layout of this type."]));
                    }
                }
                string? declarationObligation = null;
                foreach (var (j, method) in methods)
                {
                    string key = $"{image.Name}!0x{catalog.Methods[j].Token:X8}";
                    if (!Selected(key)) continue;
                    count++;
                    if (importObligations.TryGetValue(j, out string? importObligation))
                    {
                        items.Add(new(key, "unknown", 0, null, [], [], [importObligation]));
                        continue;
                    }
                    string ownerName = runtime.Name(catalog.Methods[j].Owner);
                    var owner = candidate.GetTypeByMetadataName(aliases.GetValueOrDefault(ownerName, ownerName));
                    var actual = owner?.GetMembers(method.Name).OfType<IMethodSymbol>().SingleOrDefault(m => Matches(m, method, runtime.Signature(j)));
                    bool lambdaAliasMatched = false;
                    if (actual == null && lambdaMethodAliases.TryGetValue(j, out var aliasedLambda))
                    {
                        actual = aliasedLambda;
                        lambdaAliasMatched = true;
                    }
                    bool preserveAliasMatch = stateMachineAliases.Contains(ownerName) || displayClassAliases.Contains(ownerName) || lambdaAliasMatched;
                    if (runtime.PInvoke(j) is { } nativeImport &&
                        (PInvokeInfo.From(actual) is not { } actualImport || !nativeImport.Matches(actualImport)))
                    {
                        items.Add(new(key, "unknown", 0, null, [], [], [$"Candidate import differs from native evidence. Native: {nativeImport.Describe()}."]));
                        continue;
                    }
                    if (generatedMatches.TryGetValue(key, out var match))
                    {
                        if (match != null)
                            actual = candidate.GetTypeByMetadataName(match.Identity.DeclaringType)?.GetMembers().OfType<IMethodSymbol>().SingleOrDefault(m => m.MetadataToken == (int)match.Identity.Token);
                        else if (!preserveAliasMatch)
                            actual = null;
                    }
                    if (actual != null && plumbing.Contains(key))
                    {
                        if (!generatedMatches.ContainsKey(key))
                            foreach (var parent in linked[key].Where(p => comparisons.TryGetValue(p, out var family) && family.Pairs.Values.Any(b => b.Identity.DeclaringType == NativeName(actual.ContainingType))))
                                pairedEdges.Add((parent, key));
                        if (preserveAliasMatch)
                            foreach (var parent in linked[key])
                                pairedEdges.Add((parent, key));
                    }
                    var rootType = method.ContainingType;
                    while (rootType.ContainingType != null) rootType = rootType.ContainingType;
                    int group = top.FindIndex(t => SymbolEqualityComparer.Default.Equals(t.Symbol, rootType));
                    if (!probe && stageDrafts && edits.Rejected.TryGetValue(group, out var errors))
                    {
                        string rejected = $"drafts/{folder}/0x{catalog.Methods[j].Token:X8}.txt";
                        Contract(key);
                        Stage(Path.Combine(dir, rejected), Encoding.UTF8.GetBytes(Slice.Render(pe.Base, key, contracts[key])));
                        items.Add(new(key, "compile", 0, rejected, errors, [], ["Compile the proposed body group."]));
                        continue;
                    }
                    if (actual != null) completedChecks.Add((key, "META_METHOD_OVERRIDE_MISMATCH"));
                    Finding[] findings = [.. SlotParity.Compare(key, method, actual), .. familyFindings.GetValueOrDefault(key) ?? []];
                    if (actual is { Name: "op_Equality" or "op_Inequality", ContainingType.IsReferenceType: true }) findings = [.. findings, .. OperatorParity.Compare(key, managedPe, actual.MetadataToken)];
                    if (shimMethods != null)
                    {
                        bool lifecycle = !method.IsStatic && method.ReturnsVoid && method.Parameters.Length == 0 && method.Name is "Awake" or "Start" or "Update" or "LateUpdate" or "FixedUpdate" or "OnEnable" or "OnDisable" or "OnDestroy";
                        bool component = false;
                        for (var parent = method.ContainingType.BaseType; lifecycle && parent != null; parent = parent.BaseType)
                            if (parent.ToDisplayString() == "UnityEngine.MonoBehaviour" && parent.ContainingAssembly.Name is "UnityEngine.CoreModule" or "UnityEngine") { component = true; break; }
                        bool reached = component || nativeTargets.Value.Contains(runtime.Method(j));
                        if (reached) findings = [.. findings, .. ShimParity.Compare(Contract(key), true, managedPe, actual == null ? null : MetadataTokens.MethodDefinitionHandle(actual.MetadataToken & 0xffffff), shimMethods, parityOptions, OriginalHelper)];
                    }
                    MethodContract? contract = null;
                    bool simpleBody = scalars.ContainsKey(j) || empty.Contains(j);
                    if (simpleBody && actual != null)
                    {
                        var emitted = managedPe.GetMetadataReader().GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(actual.MetadataToken & 0xffffff));
                        simpleBody = emitted.RelativeVirtualAddress != 0;
                        if (simpleBody)
                        {
                            var il = managedPe.GetMethodBody(emitted.RelativeVirtualAddress).GetILReader();
                            simpleBody = empty.Contains(j) ? il.Length == 1 && il.ReadByte() == (byte)ILOpCode.Ret : ScalarParity.Read(il, runtime.Type(catalog.Methods[j].Result)) != null;
                        }
                    }
                    if ((!simpleBody || offlineLift) && !method.IsAbstract && !method.IsExtern)
                    {
                        contract = Contract(key);
                        var comparison = comparisons.GetValueOrDefault(key);
                        if (comparison != null) contract = comparison.AlignCalls(contract);
                        if (lambdaMemberMap != null) contract = FamilyComparison.AlignMembers(contract, lambdaMemberMap);
                        if (resolvedTypeMap != null) contract = FamilyComparison.AlignTypes(contract, resolvedTypeMap, resolvedTypeRegex);
                        if (actual == null && owner != null && method.Name is ".ctor" or ".cctor")
                            findings = [.. findings, .. FieldParity.MissingConstructor(contract, pe.Base, method.IsStatic)];
                        if (actual != null) findings = [.. findings, .. MethodParity.Compare(contract, pe.Base, managedPe, actual, tables.GetValueOrDefault(j), parityOptions, comparison, DiagnosticSlot, code => completedChecks.Add((key, code)), OriginalMethod, referencePe, runtime.SameVirtualSlot, OriginalHelper, slices.StaticRootedFields)];
                    }
                    if ((probe || !failures.ContainsKey(key)) && declarations && actual != null && findings.Length == 0 && (method.IsAbstract || method.IsExtern)) { passed.Add(key); continue; }
                    string? draft = null;
                    if (!probe && verb == "lift" && !fillStubs && !method.IsAbstract && !method.IsExtern && !bodies.ContainsKey(method.MetadataToken) && !fieldLikeEventTokens.ContainsKey(key))
                    {
                        draft = $"drafts/{folder}/0x{catalog.Methods[j].Token:X8}.txt";
                        if (stageDrafts)
                            Stage(Path.Combine(dir, draft), Encoding.UTF8.GetBytes(Slice.Render(pe.Base, key, contracts[key])));
                    }
                    string existingDraft = $"drafts/{folder}/0x{catalog.Methods[j].Token:X8}.txt";
                    if (draft == null && !bodies.ContainsKey(method.MetadataToken) && File.Exists(Path.Combine(dir, existingDraft))) draft = existingDraft;
                    var proof = expressions.Contains(j) ? expressionAssembly?.GetTypeByMetadataName(runtime.Name(catalog.Methods[j].Owner))?.GetMembers(method.Name).OfType<IMethodSymbol>().SingleOrDefault(m => Matches(m, method, runtime.Signature(j))) : null;
                    Dictionary<int, int>? pairedCalls = null;
                    if (proof != null && comparisons.TryGetValue(key, out var pairedFamily))
                        foreach (var (child, paired) in pairedFamily.Pairs)
                        {
                            int childIndex = indices[child];
                            var row = catalog.Methods[childIndex];
                            if (row.Owner != catalog.Methods[j].Owner || !row.Name.Contains(">g__", StringComparison.Ordinal)) continue;
                            var encoded = proof.ContainingType.GetMembers(Declarations.Id(row.Name)[1..]).OfType<IMethodSymbol>().SingleOrDefault(m => Matches(m, runtime.Signature(childIndex)));
                            var target = candidate.GetTypeByMetadataName(paired.Identity.DeclaringType)?.GetMembers().OfType<IMethodSymbol>().SingleOrDefault(m => m.MetadataToken == paired.Identity.Token);
                            if (encoded != null && target != null && Matches(target, encoded, runtime.Signature(childIndex))) (pairedCalls ??= [])[encoded.MetadataToken] = target.MetadataToken;
                        }
                    bool equalExpression = proof != null && actual != null && IntegerParity.Matches(expressionPe!, proof.MetadataToken, managedPe, actual.MetadataToken, pairedCalls, allowTypedLocals: tables.ContainsKey(j) || bodies.ContainsKey(method.MetadataToken) || deterministicTier >= 1);
                    if (!equalExpression && fieldLeaves.Contains(j) && proof != null && actual != null && FieldParity.MissingSetterStore(key, reg.Entries[j] - pe.Base, expressionPe!, proof.MetadataToken, managedPe, actual.MetadataToken) is { } storeFinding)
                        findings = [.. findings, storeFinding];
                    if (!equalExpression && proof != null && actual != null) findings = [.. findings, .. ComparisonParity.Compare(key, expressionPe!, proof.MetadataToken, managedPe, actual.MetadataToken, actual.ContainingType.GetMembers(method.Name).OfType<IMethodSymbol>().Skip(1).Any())];
                    if (simpleBody && actual != null)
                    {
                        completedChecks.Add((key, "EXTRA_CRITICAL_CALL"));
                        if (scalars.ContainsKey(j)) completedChecks.Add((key, ScalarParity.Code(runtime.Type(catalog.Methods[j].Result))));
                    }
                    bool independent = !omittedAttributes && implementation && actual != null && (simpleBody || equalExpression && (integerBodies.Contains(j) || fieldLeaves.Contains(j)) || method.IsAbstract && actual.IsAbstract && reg.Entries[j] == 0)
                        && SimpleScope.IndependentMethod(originalPe, method.MetadataToken, managedPe, actual.MetadataToken, catalog, runtime, image, j, fieldLeaves.Contains(j), ResolveStorage);
                    var review = BodyParity.Compare(key, method, actual, managedPe, runtime.Type(catalog.Methods[j].Result), scalars.TryGetValue(j, out double value) ? value : null, empty.Contains(j), equalExpression, draft, findings, independent || exactDeclarations || simple && generatedMatches.GetValueOrDefault(key) != null);

                    if (!probe && failures.TryGetValue(key, out var rejectedBody)) review = rejectedBody with { Draft = draft };
                    bool matchedBody = actual != null && (simpleBody || equalExpression) && findings.Length == 0 &&
                        (review == null || DeclarationOnly(review));
                    string[] pending = contract == null ? [] : [.. OpenEvidence.For(contract, tables.ContainsKey(j), matchedBody)];
                    if (offlineLift && matchedBody && contract != null && pending.Length == 0 && !familyObligations.ContainsKey(key))
                        provenBodies.Add(key);
                    if (review == null && (familyObligations.ContainsKey(key) || offlineLift && pending.Length != 0))
                        review = new(key, "unknown", 0, draft, [], [], []);
                    if (review != null)
                    {
                        bool debug = parityOptions.Downgrade(runtime.Method(j), method.Name, !method.IsStatic && method.Parameters.Length == 0 && method.ReturnsVoid);
                        items.Add(review with { Findings = debug ? [.. review.Findings.Select(f => f with { Severity = "LOW" })] : review.Findings, Unresolved = [.. review.Unresolved, .. pending, .. familyObligations.GetValueOrDefault(key) ?? []] });
                    }
                    else if (independent || simple || exactDeclarations)
                    {
                        passed.Add(key);
                        if (!isScoped && !simple && !declarations)
                            declarationObligation ??= $"{image.Name}!0x{catalog.Types[catalog.Methods[j].Owner].Token:X8}";
                    }
                    else items.Add(new(key, "unknown", 0, null, [], [], [AssemblyObligation]));
                }
                if (declarationObligation != null)
                {
                    int item = items.FindIndex(r => r.Method == declarationObligation);
                    if (item < 0) items.Add(new(declarationObligation, "unknown", 0, null, [], [], [AssemblyObligation]));
                    else items[item] = items[item] with { Unresolved = [.. items[item].Unresolved, AssemblyObligation] };
                }
                string? attributeTarget = selectedTypes != null
                    ? Enumerable.Range(image.Types.Start, image.Types.Count)
                        .Select(i => $"{image.Name}!0x{catalog.Types[i].Token:X8}")
                        .FirstOrDefault(selectedTypes.Contains)
                    : image.Types.Count > 0 ? $"{image.Name}!0x{catalog.Types[image.Types.Start].Token:X8}" : null;
                if (omittedAttributes && attributeTarget != null)
                {
                    const string attributeObligation = "Supply --dummy declaration metadata to verify pre-v29 custom attributes.";
                    int item = items.FindIndex(r => r.Method == attributeTarget);
                    if (item < 0) items.Add(new(attributeTarget, "unknown", 0, null, [], [], [attributeObligation]));
                    else items[item] = items[item] with { Unresolved = [.. items[item].Unresolved, attributeObligation] };
                }
                if (!probe) foreach (string child in plumbing) tiers[child] = pairedEdges.Any(e => e.Child == child) ? "T0b paired" : "T0b pending";
                foreach (var (key, related) in linked)
                {
                    if (!Selected(key)) continue;
                    int item = items.FindIndex(r => r.Method == key);
                    string[] obligations = related.Where(k => !pairedEdges.Contains((key, k)) && !pairedEdges.Contains((k, key))).Order(StringComparer.Ordinal).Select(k => "Pair the regenerated body with " + k + ".").ToArray();
                    if (obligations.Length == 0) continue;
                    if (item >= 0) items[item] = items[item] with { Unresolved = [.. items[item].Unresolved, .. obligations] };
                    else items.Add(new(key, "unknown", 0, null, [], [], obligations));
                }
                passed.ExceptWith(items.Select(item => item.Method));
                provenBodies.ExceptWith(items.Where(item => !DeclarationOnly(item)).Select(item => item.Method));
                return (count, passed, provenBodies, items);
            }
            visiting.Remove(name);
        }
        foreach (var name in targets.Keys.Order(StringComparer.Ordinal)) Build(name);
        if ((cycle || (repair != null || submission != null) && !applyModel) && compileErrors == null)
        {
            if (repair != null || submission != null)
                peerImages = targets.Values.ToDictionary(i => SourcePaths.Escape(i.Name), i => snapshot[SourcePaths.Escape(i.Name)]);
            applyModel = true;
            previous = new(builtReferences, StringComparer.OrdinalIgnoreCase);
            builtReferences.Clear(); compiled.Clear(); items.Clear(); outputs.Clear(); snapshot.Clear(); tiers.Clear();
            count = 0; passed = 0; acceptedBodyCount = 0; revertedBodyCount = 0; completedChecks.Clear();
            foreach (var name in targets.Keys.Order(StringComparer.Ordinal)) Build(name);
            if (supplied == null && compileErrors == null)
                foreach (var (name, compilation) in compiled)
                {
                    var linked = compilation;
                    foreach (var reference in compilation.References)
                        if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol dependency && builtReferences.TryGetValue(dependency.Identity.Name, out var peer) && reference != peer) linked = linked.ReplaceReference(reference, peer);
                    if (linked == compilation) continue;
                    using var check = new MemoryStream();
                    var emit = linked.Emit(check);
                    if (!emit.Success) { failedImage = targets[name].Name; compileErrors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToArray(); break; }
                    if (!check.ToArray().AsSpan().SequenceEqual(snapshot[SourcePaths.Escape(targets[name].Name)]))
                        foreach (var method in catalog.Methods.Where(m => catalog.Images[catalog.TypeImages[m.Owner]].Name == targets[name].Name))
                        {
                            string key = $"{targets[name].Name}!0x{method.Token:X8}";
                            if (!Selected(key) || items.Any(r => r.Method == key)) continue;
                            items.Add(new(key, "unknown", 0, null, [], [], ["Compare the final peer-linked assembly with the candidate."])); passed--;
                        }
                }
        }
        if (compileErrors != null)
        {
            Console.Error.WriteLine(string.Join('\n', compileErrors));
            items.Clear();
            foreach (var method in catalog.Methods)
            {
                string image = catalog.Images[catalog.TypeImages[method.Owner]].Name;
                string key = $"{image}!0x{method.Token:X8}";
                if (Selected(key)) items.Add(new(key, "compile", 0, null, image == failedImage ? compileErrors : [], [], [$"Compile {failedImage} before checking the assembly set."]));
            }
            if (items.Count == 0) throw new InvalidDataException("Unknown method key.");
            Directory.CreateDirectory(dir);
            Reports.Save(report, new Report(1, input, policy, reportScope, items.Count, 0, items.OrderBy(i => i.Method, StringComparer.Ordinal).ToArray()));
            return 2;
        }
        if (scope != null && count == 0) throw new InvalidDataException("Unknown method key.");
        string sourceRoot = Path.Combine(dir, "src");
        if (supplied == null && Directory.Exists(sourceRoot) && EnumerateVerifiedSourceFiles(dir, sourceRoot).Any(p => !snapshot.ContainsKey(Path.GetRelativePath(dir, p)))) throw new InvalidDataException("Unexpected source file.");
        Directory.CreateDirectory(dir);
        repair?.Cancellation.ThrowIfCancellationRequested();
        repair?.Provider.Dispose();
        foreach (var (path, before) in startingSource)
            if (before != (File.Exists(path) ? File.ReadAllText(path) : null)) throw new InvalidDataException("Source edit conflict.");
        bool keepEdits = submission == null || (scope == null ? acceptedCandidates.Count != 0 : items.Count == 0);
        if (submission != null)
        {
            var rejected = items.Where(r => scope != null || candidateMethods!.Contains(r.Method)).ToArray();
            if (rejected.Length != 0) Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(rejected));
        }
        if (!keepEdits) outputs.Clear();
        foreach (var (path, bytes) in outputs)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Workspace.WriteFile(path, bytes);
        }
        if (editSource && keepEdits) Reports.Save(ownershipPath, acceptedBodies);
        Reports.Triage(items, known, baselinePath != null, baselineOutput, input, policy, count == indices.Count, e => completedChecks.Contains((e.Method, e.Code)));
        if (scripts) Reports.Save(Path.Combine(dir, "script-identity-map.json"), ScriptIdentityMap.Create(compiled.Select(p => (targets[p.Key].Name, p.Value))));
        repair?.Cancellation.ThrowIfCancellationRequested();
        Reports.Save(report, new Report(1, input, policy, reportScope, count, passed, items.OrderBy(i => i.Method, StringComparer.Ordinal).ToArray()));
        if ((verb == "verify" || repair != null) && supplied == null && !isScoped && count == indices.Count && passed == count && items.Count == 0) Workspace.Publish(dir, snapshot);
        if (hasTypeFilter)
            Console.WriteLine($"scoped verify: {selectedTypes!.Count} types ({count}/{indices.Count} methods); verified/ publication disabled");
        if (verb == "lift" && repair == null)
            Console.WriteLine($"{(fillStubs ? "filled stubs" : "lifted bodies")}: {acceptedBodyCount} (reverted {revertedBodyCount})");
        Console.WriteLine(string.Join("; ", tiers.Where(p => Selected(p.Key)).GroupBy(p => p.Value).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}/{count}")));
        Console.WriteLine($"checked {count}; passed {passed}; findings {items.Sum(r => r.Findings.Length)}");
        if (submission != null)
        {
            foreach (var key in submission.Keys.Except(acceptedCandidates))
                Console.Error.WriteLine($"Candidate not accepted: {key}");
            return keepEdits && acceptedCandidates.Count == submission.Count && !items.Any(r => candidateMethods!.Contains(r.Method)) ? 0 : 2;
        }
        return verb == "scaffold" || items.Count == 0 ? 0 : 2;
    }

    internal static SyntaxTree WithoutProofTypes(CSharpCompilation compilation, SyntaxTree tree, HashSet<string> names)
    {
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot();
        var declarations = root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .Where(n => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax &&
                model.GetDeclaredSymbol(n) is INamedTypeSymbol type && names.Contains(NativeName(type)))
            .ToArray();
        if (declarations.Length == 0) return tree;
        return tree.WithRootAndOptions(root.RemoveNodes(declarations, SyntaxRemoveOptions.KeepUnbalancedDirectives)!, tree.Options);
    }

    static bool IsSymlink(FileSystemInfo info) =>
        (info.Attributes != (FileAttributes)(-1) && (info.Attributes & FileAttributes.ReparsePoint) != 0) ||
        info.LinkTarget != null;

    internal static void RejectSymlinkChain(string workspaceRoot, string targetPath, bool isFile)
    {
        string fullRoot = Path.GetFullPath(workspaceRoot);
        if (IsSymlink(new DirectoryInfo(fullRoot)))
            throw new InvalidDataException($"Symlinked workspace directory is not allowed: {workspaceRoot}.");

        string fullTarget = Path.GetFullPath(targetPath);
        string rel = Path.GetRelativePath(fullRoot, fullTarget);
        if (rel == "." || rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(rel))
            throw new InvalidDataException($"Source path escapes workspace root: {rel}.");

        string[] parts = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        string cur = fullRoot;
        for (int i = 0; i < parts.Length; i++)
        {
            cur = Path.Combine(cur, parts[i]);
            bool last = i == parts.Length - 1;
            if (last && isFile)
            {
                if (IsSymlink(new FileInfo(cur)))
                    throw new InvalidDataException($"Symlinked source file is not allowed: {Path.GetRelativePath(fullRoot, cur)}.");
            }
            else
            {
                if (IsSymlink(new DirectoryInfo(cur)))
                    throw new InvalidDataException($"Symlinked source directory is not allowed: {Path.GetRelativePath(fullRoot, cur)}.");
            }
        }
    }

    internal static List<string> EnumerateVerifiedSourceFiles(string workspaceRoot, string startDir)
    {
        RejectSymlinkChain(workspaceRoot, startDir, isFile: false);
        List<string> files = [];
        if (!Directory.Exists(startDir)) return files;
        Stack<string> pendingDirs = new();
        pendingDirs.Push(startDir);
        while (pendingDirs.TryPop(out string? currentDir))
        {
            foreach (string subDir in Directory.EnumerateDirectories(currentDir).OrderBy(p => p, StringComparer.Ordinal))
            {
                if (IsSymlink(new DirectoryInfo(subDir)))
                    throw new InvalidDataException($"Symlinked source directory is not allowed: {Path.GetRelativePath(workspaceRoot, subDir)}.");
                pendingDirs.Push(subDir);
            }
            foreach (string sourceFile in Directory.EnumerateFiles(currentDir, "*.cs").OrderBy(p => p, StringComparer.Ordinal))
            {
                if (IsSymlink(new FileInfo(sourceFile)))
                    throw new InvalidDataException($"Symlinked source file is not allowed: {Path.GetRelativePath(workspaceRoot, sourceFile)}.");
                files.Add(sourceFile);
            }
        }
        return [.. files.OrderBy(p => Path.ChangeExtension(p, null), StringComparer.Ordinal)];
    }

    internal static bool TryParseStateMachineTypeName(string fullMetadataName, out string enclosing, out string prefix, out string aritySuffix)
    {
        enclosing = "";
        prefix = "";
        aritySuffix = "";
        int plus = fullMetadataName.LastIndexOf('+');
        if (plus <= 0 || plus + 1 >= fullMetadataName.Length) return false;
        if (!TryParseStateMachineNestedName(fullMetadataName[(plus + 1)..], out prefix, out aritySuffix)) return false;
        enclosing = fullMetadataName[..plus];
        return true;
    }

    internal static bool TryParseStateMachineNestedName(string nestedMetadataName, out string prefix, out string aritySuffix)
    {
        prefix = "";
        aritySuffix = "";
        if (!nestedMetadataName.StartsWith('<')) return false;
        int marker = nestedMetadataName.IndexOf(">d__", StringComparison.Ordinal);
        if (marker <= 1) return false;
        int pos = marker + 4;
        int digitsStart = pos;
        while (pos < nestedMetadataName.Length && char.IsAsciiDigit(nestedMetadataName[pos])) pos++;
        if (pos == digitsStart) return false;
        if (pos < nestedMetadataName.Length)
        {
            if (nestedMetadataName[pos] != '`') return false;
            int arityStart = pos + 1;
            int arityPos = arityStart;
            while (arityPos < nestedMetadataName.Length && char.IsAsciiDigit(nestedMetadataName[arityPos])) arityPos++;
            if (arityPos == arityStart || arityPos != nestedMetadataName.Length) return false;
        }
        prefix = nestedMetadataName[..(marker + 4)];
        aritySuffix = nestedMetadataName[pos..];
        return true;
    }

    internal static HashSet<string> ResolveStateMachineAliases(IEnumerable<string> nativeTypeNames, IAssemblySymbol candidate, Dictionary<string, string> aliases)
    {
        HashSet<string> resolved = new(StringComparer.Ordinal);
        string[] allNative = [.. nativeTypeNames];
        HashSet<string> nativeSet = new(allNative, StringComparer.Ordinal);
        HashSet<string> claimedTargets = new(aliases.Values, StringComparer.Ordinal);
        var nativeGroups = allNative
            .Select(name => TryParseStateMachineTypeName(name, out string enclosing, out string prefix, out string arity)
                ? (Valid: true, Name: name, Enclosing: enclosing, Prefix: prefix, Arity: arity)
                : default)
            .Where(x => x.Valid)
            .GroupBy(x => (x.Enclosing, x.Prefix, x.Arity));

        foreach (var group in nativeGroups.OrderBy(g => g.Key.Enclosing.Length))
        {
            if (group.Count() != 1) continue;
            var entry = group.Single();
            if (aliases.ContainsKey(entry.Name)) continue;
            if (candidate.GetTypeByMetadataName(entry.Name) != null) continue;
            string enclosingName = aliases.GetValueOrDefault(entry.Enclosing, entry.Enclosing);
            var enclosingType = candidate.GetTypeByMetadataName(enclosingName);
            if (enclosingType == null) continue;
            var candidateMatches = enclosingType.GetTypeMembers()
                .Where(nt => TryParseStateMachineNestedName(nt.MetadataName, out string p, out string a) && p == entry.Prefix && a == entry.Arity)
                .ToArray();
            if (candidateMatches.Length != 1) continue;
            string candidateName = enclosingName + "+" + candidateMatches[0].MetadataName;
            if (nativeSet.Contains(candidateName) || !claimedTargets.Add(candidateName)) continue;
            aliases[entry.Name] = candidateName;
            resolved.Add(entry.Name);
        }

        return resolved;
    }

    internal static bool TryParseDisplayClassTypeName(string fullMetadataName, out string enclosing, out string aritySuffix)
    {
        enclosing = "";
        aritySuffix = "";
        int plus = fullMetadataName.LastIndexOf('+');
        if (plus <= 0 || plus + 1 >= fullMetadataName.Length) return false;
        if (!TryParseDisplayClassNestedName(fullMetadataName[(plus + 1)..], out aritySuffix)) return false;
        enclosing = fullMetadataName[..plus];
        return true;
    }

    internal static bool TryParseDisplayClassNestedName(string nestedMetadataName, out string aritySuffix)
    {
        aritySuffix = "";
        const string prefix = "<>c__DisplayClass";
        if (!nestedMetadataName.StartsWith(prefix, StringComparison.Ordinal)) return false;
        int pos = prefix.Length;
        int firstDigits = pos;
        while (pos < nestedMetadataName.Length && char.IsAsciiDigit(nestedMetadataName[pos])) pos++;
        if (pos == firstDigits || pos >= nestedMetadataName.Length || nestedMetadataName[pos] != '_') return false;
        pos++;
        int secondDigits = pos;
        while (pos < nestedMetadataName.Length && char.IsAsciiDigit(nestedMetadataName[pos])) pos++;
        if (pos == secondDigits) return false;
        if (pos < nestedMetadataName.Length)
        {
            if (nestedMetadataName[pos] != '`') return false;
            int arityStart = pos + 1;
            int arityPos = arityStart;
            while (arityPos < nestedMetadataName.Length && char.IsAsciiDigit(nestedMetadataName[arityPos])) arityPos++;
            if (arityPos == arityStart || arityPos != nestedMetadataName.Length) return false;
        }
        aritySuffix = nestedMetadataName[pos..];
        return true;
    }

    internal static bool TryParseLambdaMethodName(string methodName, out string prefix)
    {
        prefix = "";
        if (!methodName.StartsWith('<')) return false;
        int marker = methodName.IndexOf(">b__", StringComparison.Ordinal);
        if (marker <= 1) return false;
        int pos = marker + 4;
        int firstDigits = pos;
        while (pos < methodName.Length && char.IsAsciiDigit(methodName[pos])) pos++;
        if (pos == firstDigits) return false;
        if (pos < methodName.Length)
        {
            if (methodName[pos] != '_') return false;
            pos++;
            int secondDigits = pos;
            while (pos < methodName.Length && char.IsAsciiDigit(methodName[pos])) pos++;
            if (pos == secondDigits || pos != methodName.Length) return false;
        }
        prefix = methodName[..(marker + 4)];
        return true;
    }

    internal static bool IsLambdaContainerName(string fullMetadataName)
    {
        int plus = fullMetadataName.LastIndexOf('+');
        if (plus <= 0 || plus + 1 >= fullMetadataName.Length) return false;
        string nested = fullMetadataName[(plus + 1)..];
        if (nested == "<>c") return true;
        if (nested.StartsWith("<>c`", StringComparison.Ordinal))
        {
            int pos = 4;
            while (pos < nested.Length && char.IsAsciiDigit(nested[pos])) pos++;
            return pos > 4 && pos == nested.Length;
        }
        return TryParseDisplayClassNestedName(nested, out _);
    }

    internal static bool TryGetSoleLambdaPrefix(IEnumerable<string> methodNames, out string prefix)
    {
        prefix = "";
        string? found = null;
        foreach (string name in methodNames)
        {
            if (!TryParseLambdaMethodName(name, out string p)) continue;
            if (found == null) found = p;
            else return false;
        }
        if (found == null) return false;
        prefix = found;
        return true;
    }

    internal static HashSet<string> ResolveDisplayClassAliases(
        IEnumerable<(string TypeName, IEnumerable<string> MethodNames)> nativeTypes,
        IAssemblySymbol candidate,
        Dictionary<string, string> aliases)
    {
        HashSet<string> resolved = new(StringComparer.Ordinal);
        var allNative = nativeTypes.ToArray();
        HashSet<string> nativeSet = new(allNative.Select(t => t.TypeName), StringComparer.Ordinal);
        HashSet<string> claimedTargets = new(aliases.Values, StringComparer.Ordinal);
        var nativeGroups = allNative
            .Select(t => TryParseDisplayClassTypeName(t.TypeName, out string enclosing, out string arity) &&
                         TryGetSoleLambdaPrefix(t.MethodNames, out string prefix)
                ? (Valid: true, Name: t.TypeName, Enclosing: enclosing, Prefix: prefix, Arity: arity)
                : default)
            .Where(x => x.Valid)
            .GroupBy(x => (x.Enclosing, x.Prefix, x.Arity));

        foreach (var group in nativeGroups.OrderBy(g => g.Key.Enclosing.Length))
        {
            if (group.Count() != 1) continue;
            var entry = group.Single();
            if (aliases.ContainsKey(entry.Name)) continue;
            if (candidate.GetTypeByMetadataName(entry.Name) != null) continue;
            string enclosingName = aliases.GetValueOrDefault(entry.Enclosing, entry.Enclosing);
            var enclosingType = candidate.GetTypeByMetadataName(enclosingName);
            if (enclosingType == null) continue;
            var candidateMatches = enclosingType.GetTypeMembers()
                .Where(nt => TryParseDisplayClassNestedName(nt.MetadataName, out string a) && a == entry.Arity &&
                             TryGetSoleLambdaPrefix(nt.GetMembers().OfType<IMethodSymbol>().Select(m => m.MetadataName), out string cp) &&
                             cp == entry.Prefix)
                .ToArray();
            if (candidateMatches.Length != 1) continue;
            string candidateName = enclosingName + "+" + candidateMatches[0].MetadataName;
            if (nativeSet.Contains(candidateName) || !claimedTargets.Add(candidateName)) continue;
            aliases[entry.Name] = candidateName;
            resolved.Add(entry.Name);
        }

        return resolved;
    }

    internal static Dictionary<int, IMethodSymbol> ResolveLambdaMethodAliases(
        IEnumerable<(int MethodIndex, string OwnerName, IMethodSymbol Original, MethodSignature Signature)> nativeMethods,
        IAssemblySymbol candidate,
        IReadOnlyDictionary<string, string> aliases)
    {
        Dictionary<int, IMethodSymbol> resolved = [];
        foreach (var ownerGroup in nativeMethods.Where(m => IsLambdaContainerName(m.OwnerName)).GroupBy(m => m.OwnerName, StringComparer.Ordinal))
        {
            string candidateOwnerName = aliases.GetValueOrDefault(ownerGroup.Key, ownerGroup.Key);
            var owner = candidate.GetTypeByMetadataName(candidateOwnerName);
            if (owner == null) continue;
            var ownerList = ownerGroup.ToArray();
            HashSet<string> nativeNames = new(ownerList.Select(m => m.Original.Name), StringComparer.Ordinal);
            HashSet<int> claimed = [];
            var candidateLambdas = owner.GetMembers().OfType<IMethodSymbol>()
                .Select(cm => TryParseLambdaMethodName(cm.MetadataName, out string cp) ? (Valid: true, Prefix: cp, Method: cm) : default)
                .Where(x => x.Valid)
                .ToLookup(x => x.Prefix, x => x.Method, StringComparer.Ordinal);

            var nativeLambdaGroups = ownerList
                .Select(m => TryParseLambdaMethodName(m.Original.Name, out string np) ? (Valid: true, Prefix: np, Item: m) : default)
                .Where(x => x.Valid)
                .GroupBy(x => x.Prefix, StringComparer.Ordinal);

            foreach (var prefixGroup in nativeLambdaGroups)
            {
                if (prefixGroup.Count() != 1) continue;
                var item = prefixGroup.Single().Item;
                if (owner.GetMembers(item.Original.Name).OfType<IMethodSymbol>().Any(m => Matches(m, item.Original, item.Signature)))
                    continue;
                var matches = candidateLambdas[prefixGroup.Key].ToArray();
                if (matches.Length != 1) continue;
                var candidateMethod = matches[0];
                if (nativeNames.Contains(candidateMethod.MetadataName)) continue;
                if (!Matches(candidateMethod, item.Original, item.Signature)) continue;
                if (!claimed.Add(candidateMethod.MetadataToken)) continue;
                resolved[item.MethodIndex] = candidateMethod;
            }
        }
        return resolved;
    }
}

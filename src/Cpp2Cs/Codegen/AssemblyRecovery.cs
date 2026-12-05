using System.Reflection;
using System.Reflection.Metadata;
using static Cpp2Cs.DeclarationJoin;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class AssemblyRecovery
{
    public static int Run(string verb, string dir, string? scope, string? supplied, bool scripts, string policy, Input input, List<string> references, List<string> dummies, PeImage pe, Metadata catalog, Registration reg, RuntimeTypes runtime)
    {
        string report = Path.Combine(dir, "needs-review.json"), verified = Path.Combine(dir, "verified");
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true, optimizationLevel: OptimizationLevel.Release, metadataImportOptions: MetadataImportOptions.All, allowUnsafe: true);
        var targets = catalog.Images.ToDictionary(i => Path.GetFileNameWithoutExtension(i.Name), StringComparer.OrdinalIgnoreCase);
        static Dictionary<string, PortableExecutableReference> Files(IEnumerable<string> paths) => paths.Distinct().GroupBy(f => AssemblyName.GetAssemblyName(f).Name!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => MetadataReference.CreateFromFile(g.Last()), StringComparer.OrdinalIgnoreCase);
        var compilerReferences = Files(references);
        var files = compilerReferences.Where(p => !targets.ContainsKey(p.Key)).Concat(Files(dummies).Where(p => targets.ContainsKey(p.Key))).ToDictionary(StringComparer.OrdinalIgnoreCase);
        var dependencies = files.Where(p => !targets.ContainsKey(p.Key)).Select(p => p.Value).ToArray();
        Dictionary<string, byte[]> nativeDeclarations = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> reading = new(StringComparer.OrdinalIgnoreCase);
        void ReadDeclarations(string name)
        {
            if (files.ContainsKey(name)) return;
            if (!reading.Add(name)) throw new InvalidDataException("Supply declaration metadata for the assembly cycle.");
            var image = targets[name];
            var range = catalog.Assemblies[image.Assembly].References;
            List<MetadataReference> peers = [];
            foreach (int index in catalog.ReferencedAssemblies.AsSpan(Math.Max(0,range.Start),range.Count))
            {
                string peer = Path.GetFileNameWithoutExtension(catalog.Images[catalog.Assemblies[index].Image].Name);
                ReadDeclarations(peer);
                peers.Add(files[peer]);
            }
            var bytes = NativeDeclarations.Emit(image, catalog, runtime, dependencies.Concat(peers), options);
            nativeDeclarations.Add(name, bytes);
            files.Add(name, MetadataReference.CreateFromImage(bytes));
            reading.Remove(name);
        }
        foreach (string name in targets.Keys) ReadDeclarations(name);
        var context = CSharpCompilation.Create("DeclarationReader", references: files.Values, options: options);
        Dictionary<string, byte[]> outputs = new(StringComparer.OrdinalIgnoreCase);
        void Stage(string path, byte[] bytes)
        {
            if (!outputs.TryAdd(path, bytes)) throw new InvalidDataException("Duplicate output path.");
        }
        Dictionary<string, CSharpCompilation> compiled = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, MetadataReference> builtReferences = new(StringComparer.OrdinalIgnoreCase), previous = new(StringComparer.OrdinalIgnoreCase);
        bool cycle = false;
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
        var slices = new Slice(pe, catalog, reg, runtime);
        var defaults = catalog.FieldDefaults.ToDictionary(d => d.Member);
        var owners = Enumerable.Range(0, catalog.Types.Length).ToLookup(runtime.Name);
        var allocation = new Lazy<ulong?>(() => RuntimeExports.Entry(pe, "il2cpp_object_new"));
        var storageOffset = new Lazy<ulong?>(() => RuntimeExports.StaticFieldsOffset(pe, entries));
        var barrier = new Lazy<ulong?>(() => RuntimeExports.Entry(pe, "il2cpp_gc_wbarrier_set_field"));
        var signatures = new Lazy<ILookup<string, int>>(() => Enumerable.Range(0, catalog.Methods.Length).ToLookup(i => runtime.Method(i)));
        IMethodSymbol? MethodAt(int index)
        {
            var row = catalog.Methods[index];
            var image = catalog.Images[catalog.TypeImages[row.Owner]];
            return DeclarationJoin.Method(context, files[Path.GetFileNameWithoutExtension(image.Name)], runtime.Name(row.Owner), row.Token, row.Name, runtime.Signature(index));
        }
        static IEnumerable<IMethodSymbol> StateMethods(IMethodSymbol method) =>
            method.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() is "System.Runtime.CompilerServices.AsyncStateMachineAttribute" or "System.Runtime.CompilerServices.IteratorStateMachineAttribute" or "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute")
                .Where(a => a.ConstructorArguments is [{ Value: INamedTypeSymbol }])
                .Select(a => (INamedTypeSymbol)a.ConstructorArguments[0].Value!)
                .Where(t => SymbolEqualityComparer.Default.Equals(t.ContainingAssembly, method.ContainingAssembly))
                .SelectMany(t => t.GetMembers().OfType<IMethodSymbol>());
        var indices = catalog.Methods.Select((m, i) => (Key: $"{catalog.Images[catalog.TypeImages[m.Owner]].Name}!0x{m.Token:X8}", Index: i)).ToDictionary(p => p.Key, p => p.Index);
        Dictionary<string, MethodContract[]> contracts = [];
        MethodContract[] Group(string key)
        {
            if (!contracts.TryGetValue(key, out var group)) contracts.Add(key, group = slices.Extract(key));
            return group;
        }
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
                    string member = $"{catalog.Images[catalog.TypeImages[catalog.Methods[index].Owner]].Name}!0x{child.MetadataToken:X8}";
                    if (indices.ContainsKey(member)) family.Add(member);
                }
            return family;
        }
        var selectedMethods = Family(scope);
        bool Selected(string key) => selectedMethods == null || selectedMethods.Contains(key);
        if (File.Exists(report))
        {
            var prior = Reports.Load<Report>(report);
            var typeKeys = catalog.Types.Select((t, i) => $"{catalog.Images[catalog.TypeImages[i]].Name}!0x{t.Token:X8}").ToHashSet(StringComparer.Ordinal);
            var family = prior.Scope == "all" ? null : prior.Scope == scope ? selectedMethods : Family(prior.Scope);
            Reports.Validate(prior, input, indices.Keys.ToHashSet(), typeKeys, family);
            if (supplied == null) Reports.Invalidate(report, prior, family?.AsEnumerable() ?? indices.Keys);
        }
        else if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any()) throw new InvalidDataException("Select an empty recovery directory.");
        if (Directory.Exists(verified)) Directory.Delete(verified, true);
        TableMethod? TableMethodAt(ulong address)
        {
            if (genericEntries.Contains(address) || methodsAt[address].ToArray() is not [int index] || MethodAt(index) is not { } method) return null;
            return new(method, runtime.Method(index));
        }
        IFieldSymbol? CaptureField(INamedTypeSymbol type, ulong offset) => FieldAt(type, offset, false);
        IFieldSymbol? FieldAt(INamedTypeSymbol type, ulong offset, bool isStatic)
        {
            string name = NativeName(type);
            if (owners[name].ToArray() is not [int index] || catalog.Types[index].Container >= 0) return null;
            var fields = catalog.Types[index].Fields;
            var matches = Enumerable.Range(0, fields.Count).Where(n => (ulong)reg.FieldOffsets[index][n] == offset && isStatic == runtime.IsStaticField(catalog.Fields[fields.Start + n].Type)).ToArray();
            if (matches is not [int n]) return null;
            var field = catalog.Fields[fields.Start + n];
            return type.GetMembers(field.Name).OfType<IFieldSymbol>().SingleOrDefault(f => f.MetadataToken == field.Token && NativeName(f.Type) == runtime.Type(field.Type));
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
            var definition = originalMetadata.GetAssemblyDefinition();
            var token = original.Identity.PublicKeyToken;
            if (original.Name != identity.Name || original.Identity.Version != identity.Version || original.Identity.CultureName != identity.Culture
                || (uint)definition.Flags != identity.Flags || (token.IsEmpty ? 0UL : System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(token.AsSpan())) != identity.PublicKeyToken)
                throw new InvalidDataException($"Assembly identity differs for {image.Name}.");
            List<MetadataReference> deps = [.. dependencies];
            foreach (var dependency in original.Modules.SelectMany(m => m.ReferencedAssemblies).Distinct())
                if (targets.ContainsKey(dependency.Name))
                {
                    if (string.Equals(name, dependency.Name, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Target assembly references itself.");
                    if (visiting.Contains(dependency.Name))
                    {
                        cycle = true;
                        if (!previous.TryGetValue(dependency.Name, out var peer)) peer = compilerReferences.GetValueOrDefault(dependency.Name) ?? files[dependency.Name];
                        deps.Add(peer);
                    }
                    else { Build(dependency.Name); if (compileErrors != null) return; deps.Add(builtReferences[dependency.Name]); }
                }
            string folder = SourcePaths.Escape(image.Name);
            HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
            List<SyntaxTree> trees = [], originals = [], generatedTrees = [];
            List<string> paths = [];
            List<(int Index, IMethodSymbol Method)> methods = [];
            Dictionary<int, string> bodies = [], initializers = [];
            Dictionary<int, double> scalars = [];
            Dictionary<int, RegistrationTable> tables = [];
            HashSet<int> empty = [], expressions = [];
            List<INamedTypeSymbol> top = [];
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
            for (int i = image.Types.Start; i < image.Types.Start + image.Types.Count; i++)
            {
                var (symbol, paired) = DeclarationJoin.Pair(catalog, image, i, runtime, original, originalMetadata, defaults);
                foreach (var (j, member) in paired)
                {
                    var method = catalog.Methods[j];
                    methods.Add((j, member));
                    string key = $"{image.Name}!0x{method.Token:X8}";
                    if (slices.HasGeneratedChildren(j)) Contract(key);
                    tiers.TryAdd(key, member.IsAbstract || member.IsExtern ? "T0a declaration" : "unclassified");
                    if (member.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.Constructor or MethodKind.StaticConstructor) || member.IsAbstract || member.IsExtern || reg.Entries[j] == 0) continue;
                    var trace = PhysicalMethods.Trace(pe, reg.Entries[j], entries);
                    string result = runtime.Type(method.Result);
                    if (ScalarReturn.Prove(pe, trace, result) is double value)
                    {
                        tiers[key] = value == 0 ? "T0d" : "T0c";
                        scalars.Add(j, value);
                        bodies.Add(member.MetadataToken, " { return " + ScalarReturn.Expression(result, value) + "; }");
                    }
                    else if (member.MethodKind != MethodKind.Constructor && member.ReturnsVoid && !trace.Handler && trace.Complete && trace.Instructions is [{ Code: Iced.Intel.Code.Retnq }])
                    {
                        tiers[key] = "T0d";
                        empty.Add(j);
                        bodies.Add(member.MetadataToken, " { }");
                    }
                    else if (IntegerBody.Prove(trace, reg.Entries[j], member) is string expression)
                    {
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
                            tiers[key] = literal is "null" or "0" or "false" ? "T0d" : "T0c";
                            bodies.Add(member.MetadataToken, " { return " + literal + "; }");
                        }
                        else if (member.MethodKind != MethodKind.Constructor && member.ReturnsVoid && sequence is [{ Code: Iced.Intel.Code.Retnq }])
                        {
                            tiers[key] = "T0d"; empty.Add(j); bodies.Add(member.MetadataToken, " { }");
                        }
                        else if (member.MethodKind == MethodKind.StaticConstructor && sequence != null && RegistrationTable.Prove(sequence, allocation.Value ?? 0, TableMethodAt, runtime.Slot, context.GetTypeByMetadataName, CaptureField, member.ContainingType, storageOffset.Value, (t, offset) => FieldAt(t, offset, true)) is { } table)
                        {
                            tiers[key] = "T0f";
                            bodies.Add(member.MetadataToken, table.Body);
                            if (table.Entries.Length != 0) tables.Add(j, table);
                        }
                        else if (ConstructorBody.Prove(contract, member, catalog, runtime) is { } constructor)
                        {
                            tiers[key] = "T0f";
                            bodies.Add(member.MetadataToken, constructor.Body);
                            initializers.Add(member.MetadataToken, constructor.Initializer);
                        }
                        else if (sequence != null && !member.IsStatic && member.ReturnsVoid && barrier.Value is ulong helper && FieldBarrier.Setter(sequence, helper, member, CaptureField) is string setter) { tiers[key] = "T0e"; bodies.Add(member.MetadataToken, setter); }
                        else if (FieldBody.Prove(contract, member) is string access) { tiers[key] = member.MethodKind == MethodKind.Constructor ? "T0f" : contract.Fields.Length == 1 ? "T0e" : "T0g"; bodies.Add(member.MetadataToken, access); }
                        else if (StraightCalls.Prove(contract, member, signature => signatures.Value[signature].ToArray() is [int index] ? MethodAt(index) : null) is string calls) { tiers[key] = "T0g"; bodies.Add(member.MetadataToken, calls); }
                    }
                }
                if (catalog.Types[i].Declaring < 0) top.Add(symbol);
            }
            var nativeMethods = methods.Select(p => p.Method.MetadataToken).ToHashSet();
            foreach (var (_, method) in methods)
                foreach (var child in StateMethods(method).Where(m => nativeMethods.Contains(m.MetadataToken)))
                    Link($"{image.Name}!0x{method.MetadataToken:X8}", $"{image.Name}!0x{child.MetadataToken:X8}");
            foreach (var symbol in top)
            {
                string stem = SourcePaths.Escape(symbol.MetadataName);
                string leaf = used.Add(stem) ? stem : stem + $"~0x{symbol.MetadataToken:X8}";
                string path = Path.Combine(dir, "src", folder, leaf + ".cs");
                SyntaxTree Source(IReadOnlyDictionary<int, string>? bodySet)
                {
                    var tree = Declarations.Source(symbol, bodySet, initializers);
                    if (trees.Count != 0) return tree;
                    string attributes = original.Identity.Version == new Version(0, 0, 0, 0) ? "" : $"[assembly: global::System.Reflection.AssemblyVersion(\"{original.Identity.Version}\")]\n";
                    if (original.Identity.CultureName.Length != 0) attributes += "[assembly: global::System.Reflection.AssemblyCulture(" + SymbolDisplay.FormatLiteral(original.Identity.CultureName, true) + ")]\n";
                    return attributes.Length == 0 ? tree : CSharpSyntaxTree.ParseText(attributes + tree.ToString());
                }
                var scaffold = Source(null);
                var generated = Source(bodies);
                var selected = scope == null ? generated : Source(bodies.Where(p => Selected($"{image.Name}!0x{p.Key:X8}")).ToDictionary());
                var tree = verb == "lift" ? selected : scaffold;
                var initial = scaffold;
                if (supplied == null && File.Exists(path))
                {
                    var current = File.ReadAllText(path);
                    initial = tree = CSharpSyntaxTree.ParseText(current);
                    if (verb == "lift")
                    {
                        tree = BodyEdits.Merge(tree, scaffold, generated, selected);
                    }
                }
                else if (verb == "verify" && supplied == null) throw new InvalidDataException("Missing candidate source.");
                generatedTrees.Add(generated);
                originals.Add(verb == "lift" ? initial : tree);
                trees.Add(tree);
                paths.Add(path);
            }
            var baselineCompilation = CSharpCompilation.Create(name, originals, deps, options.WithAllowUnsafe(original.Modules.Any(m => m.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Security.UnverifiableCodeAttribute"))));
            var edits = supplied == null ? AssemblyEdits.Emit(baselineCompilation, trees) : new AssemblyEditResult(baselineCompilation, [], []);
            if (edits.Diagnostics != null) { compileErrors = edits.Diagnostics; failedImage = image.Name; return; }
            var compilation = edits.Compilation;
            compiled.Add(name, compilation);
            int fileIndex = 0;
            foreach (var tree in compilation.SyntaxTrees)
            {
                string path = paths[fileIndex++];
                byte[] content = Encoding.UTF8.GetBytes(tree.ToString());
                snapshot.Add(Path.GetRelativePath(dir, path), content);
                if (verb != "verify" && (!File.Exists(path) || File.ReadAllText(path) != tree.ToString())) Stage(path, content);
            }
            byte[] bytes = supplied == null ? edits.Bytes : File.ReadAllBytes(Path.Combine(supplied, folder));
            if (supplied == null) Stage(Path.Combine(dir, "build", folder), bytes);
            snapshot.Add(folder, bytes);
            var candidateRef = MetadataReference.CreateFromImage(bytes);
            builtReferences.Add(name, candidateRef);
            var reader = CSharpCompilation.Create("CandidateReader", references: deps.Append(candidateRef), options: options);
            var candidate = (IAssemblySymbol)reader.GetAssemblyOrModuleSymbol(candidateRef)!;
            if (candidate.Identity.Name != original.Identity.Name) throw new InvalidDataException("Candidate assembly identity changed.");
            if (scope == null)
                for (int i = image.Types.Start; i < image.Types.Start + image.Types.Count; i++)
                {
                    string typeName = runtime.Name(i), key = $"{image.Name}!0x{catalog.Types[i].Token:X8}";
                    var actualType = candidate.GetTypeByMetadataName(typeName);
                    if (actualType == null) items.Add(new(key, "unpaired", 0, null, [], [], ["Pair the candidate type."]));
                    else
                    {
                        var findings = TypeParity.Compare(key, original.GetTypeByMetadataName(typeName)!, actualType);
                        if (findings.Length != 0) items.Add(new(key, "parity", 0, null, [], findings, []));
                    }
                }
            using var managedPe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(bytes));
            using var expressionBytes = new MemoryStream();
            var expressionCompilation = compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(generatedTrees);
            using var expressionPe = expressions.Count != 0 && expressionCompilation.Emit(expressionBytes).Success ? new System.Reflection.PortableExecutable.PEReader(new MemoryStream(expressionBytes.ToArray())) : null;
            var expressionRef = expressionPe == null ? null : MetadataReference.CreateFromImage(expressionBytes.ToArray());
            var expressionReader = expressionRef == null ? null : CSharpCompilation.Create("ExpressionReader", references: deps.Append(expressionRef), options: options);
            var expressionAssembly = expressionReader?.GetAssemblyOrModuleSymbol(expressionRef!) as IAssemblySymbol;
            bool implementation = candidate.Identity.Equals(original.Identity) && !candidate.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.ReferenceAssemblyAttribute");
            bool globals = implementation && DeclarationMetadata.Matches(originalPe, managedPe, globalsOnly: true);
            bool simple = globals && SimpleScope.Matches(managedPe, catalog, image, runtime) && SimpleScope.Matches(originalPe, catalog, image, runtime);
            bool exactDeclarations = implementation && originalMetadata.TypeDefinitions.Count == image.Types.Count + 1 && DeclarationMetadata.Matches(originalPe, managedPe);
            bool declarations = exactDeclarations || globals && DeclarationOnlyScope.Matches(originalPe, managedPe, catalog, image);
            if (scope == null && !simple && !declarations)
                for (int i = image.Types.Start; i < image.Types.Start + image.Types.Count; i++)
                {
                    string key = $"{image.Name}!0x{catalog.Types[i].Token:X8}";
                    if (catalog.Types[i].Methods.Count == 0 && !items.Any(r => r.Method == key)) items.Add(new(key, "unknown", 0, null, [], [], ["Check the complete declaration and layout of this type."]));
                }
            foreach (var (j, method) in methods)
            {
                string key = $"{image.Name}!0x{catalog.Methods[j].Token:X8}";
                if (!Selected(key)) continue;
                count++;
                var owner = candidate.GetTypeByMetadataName(runtime.Name(catalog.Methods[j].Owner));
                var actual = owner?.GetMembers(method.Name).OfType<IMethodSymbol>().SingleOrDefault(m => m.Arity == method.Arity && Matches(m, runtime.Signature(j)));
                var rootType = method.ContainingType;
                while (rootType.ContainingType != null) rootType = rootType.ContainingType;
                int group = top.FindIndex(t => SymbolEqualityComparer.Default.Equals(t, rootType));
                if (edits.Rejected.TryGetValue(group, out var errors))
                {
                    string rejected = $"drafts/{folder}/0x{catalog.Methods[j].Token:X8}.txt";
                    Contract(key);
                    Stage(Path.Combine(dir, rejected), Encoding.UTF8.GetBytes(Slice.Render(pe.Base, key, contracts[key])));
                    items.Add(new(key, "compile", 0, rejected, errors, [], ["Compile the proposed body group."]));
                    continue;
                }
                var findings = SlotParity.Compare(key, method, actual);
                MethodContract? contract = null;
                if (!scalars.ContainsKey(j) && !empty.Contains(j) && !method.IsAbstract && !method.IsExtern)
                {
                    contract = Contract(key);
                    if (actual != null && contract.Calls.Length != 0) findings = [.. findings, .. IlCalls.Compare(contract, pe.Base, managedPe, actual.MetadataToken, tables.GetValueOrDefault(j))];
                    if (actual != null && contract.Fields.Length != 0) findings = [.. findings, .. FieldParity.Compare(contract, pe.Base, managedPe, actual.MetadataToken)];
                }
                if (declarations && actual != null && findings.Length == 0 && (method.IsAbstract || method.IsExtern)) { passed++; continue; }
                string? draft = null;
                if (verb == "lift" && !method.IsAbstract && !method.IsExtern && !bodies.ContainsKey(method.MetadataToken))
                {
                    draft = $"drafts/{folder}/0x{catalog.Methods[j].Token:X8}.txt";
                    Stage(Path.Combine(dir, draft), Encoding.UTF8.GetBytes(Slice.Render(pe.Base, key, contracts[key])));
                }
                string existingDraft = $"drafts/{folder}/0x{catalog.Methods[j].Token:X8}.txt";
                if (draft == null && !bodies.ContainsKey(method.MetadataToken) && File.Exists(Path.Combine(dir, existingDraft))) draft = existingDraft;
                var proof = expressions.Contains(j) ? expressionAssembly?.GetTypeByMetadataName(runtime.Name(catalog.Methods[j].Owner))?.GetMembers(method.Name).OfType<IMethodSymbol>().SingleOrDefault(m => Matches(m, runtime.Signature(j))) : null;
                bool equalExpression = proof != null && actual != null && IntegerParity.Matches(expressionPe!, proof.MetadataToken, managedPe, actual.MetadataToken);
                var review = BodyParity.Compare(key, method, actual, managedPe, runtime.Type(catalog.Methods[j].Result), scalars.TryGetValue(j, out double value) ? value : null, empty.Contains(j), equalExpression, draft, findings, exactDeclarations);
                if (review != null)
                {
                    var pending = contract == null ? [] : OpenEvidence.For(contract, tables.ContainsKey(j));
                    items.Add(review with { Unresolved = [.. review.Unresolved, .. pending] });
                }
                else if (simple || exactDeclarations) passed++;
                else items.Add(new(key, "unknown", 0, null, [], [], ["Check the complete assembly declaration set before publication."]));
            }
            foreach (string child in plumbing) tiers[child] = "T0b pending";
            foreach (var (key, related) in linked)
            {
                if (!Selected(key)) continue;
                int item = items.FindIndex(r => r.Method == key);
                string[] obligations = related.Order(StringComparer.Ordinal).Select(k => "Pair the regenerated body with " + k + ".").ToArray();
                if (item >= 0) items[item] = items[item] with { Unresolved = [.. items[item].Unresolved, .. obligations] };
                else { items.Add(new(key, "unknown", 0, null, [], [], obligations)); passed--; }
            }
            visiting.Remove(name);
        }
        foreach (var name in targets.Keys.Order(StringComparer.Ordinal)) Build(name);
        if (cycle && compileErrors == null)
        {
            previous = new(builtReferences, StringComparer.OrdinalIgnoreCase);
            builtReferences.Clear(); compiled.Clear(); items.Clear(); outputs.Clear(); snapshot.Clear(); tiers.Clear();
            count = 0; passed = 0;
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
            items.Clear();
            foreach (var method in catalog.Methods)
            {
                string image = catalog.Images[catalog.TypeImages[method.Owner]].Name;
                string key = $"{image}!0x{method.Token:X8}";
                if (Selected(key)) items.Add(new(key, "compile", 0, null, image == failedImage ? compileErrors : [], [], [$"Compile {failedImage} before checking the assembly set."]));
            }
            if (items.Count == 0) throw new InvalidDataException("Unknown method key.");
            Directory.CreateDirectory(dir);
            Reports.Save(report, new Report(1, input, policy, scope ?? "all", items.Count, 0, items.OrderBy(i => i.Method, StringComparer.Ordinal).ToArray()));
            return 2;
        }
        if (scope != null && count == 0) throw new InvalidDataException("Unknown method key.");
        string sourceRoot = Path.Combine(dir, "src");
        if (supplied == null && Directory.Exists(sourceRoot) && Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories).Any(p => !snapshot.ContainsKey(Path.GetRelativePath(dir, p)))) throw new InvalidDataException("Unexpected source file.");
        Directory.CreateDirectory(dir);
        foreach (var (path, bytes) in outputs)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Workspace.WriteFile(path, bytes);
        }
        if (scripts) Reports.Save(Path.Combine(dir, "script-identity-map.json"), ScriptIdentityMap.Create(compiled.Select(p => (targets[p.Key].Name, p.Value))));
        Reports.Save(report, new Report(1, input, policy, scope ?? "all", count, passed, items.OrderBy(i => i.Method, StringComparer.Ordinal).ToArray()));
        Console.WriteLine(string.Join("; ", tiers.Where(p => Selected(p.Key)).GroupBy(p => p.Value).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}/{count}")));
        Console.WriteLine($"checked {count}; passed {passed}; findings {items.Sum(r => r.Findings.Length)}");
        if (verb == "verify" && supplied == null && scope == null && items.Count == 0) Workspace.Publish(dir, snapshot);
        return verb == "scaffold" || items.Count == 0 ? 0 : 2;
    }


}

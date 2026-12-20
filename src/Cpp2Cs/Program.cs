using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

sealed record CandidateList(int SchemaVersion, CandidateItem[] Items);
sealed record CandidateItem(string Method, string Code);

public static class Program
{
    static readonly Dictionary<string, string> Options = new()
    {
        ["inspect-shaders"] = "--in --shader --disasm --out",
        ["repair-assets"] = "--raw --out --dry-run --original --identity-map --code --guid-remap --restore-compression --report",
        ["audit-assets"] = "--project --original --built-data --package-cache --shim-dir --addressables-spec --write-manifest --verify-manifest --portability --report --json",
        ["inspect"] = "--assembly --project --out --coupling",
        ["dummy"] = "--assembly --out",
        ["scaffold"] = "--assembly --out --script-identity-map",
        ["slice"] = "--method --methods-file --out",
        ["lift"] = "--assembly --out --method --tier --fill-stubs --chat-client --model --cache --attempts --config --script-identity-map --include-debug --check-float-multiplicity --check-extra-game-calls",
        ["apply"] = "--assembly --out --method --candidate --candidates --config --include-debug --check-float-multiplicity --check-extra-game-calls",
        ["check-reachability"] = "--dll-dir --game-assemblies --binary --metadata --json --tsv --strict-third-party",
        ["verify"] = "--assembly-alias --assembly --out --method --type --type-prefix --assemblies --config --baseline --write-baseline --include-debug --check-float-multiplicity --check-extra-game-calls",
    };

    public static int Main(string[] args)
    {
        if (args is [CliProcess.SessionChild, _, ..]) return CliProcess.RunSessionChild(args);
        if (args is not ["lift", ..] || !args.Contains("--chat-client")) return Execute(args, ChatProvider.Load);
        using var stop = new CancellationTokenSource();
        void CancelSignal(PosixSignalContext signal) { signal.Cancel = true; stop.Cancel(); }
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, CancelSignal);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, CancelSignal);
        return Execute(args, ChatProvider.Load, stop.Token);
    }

    internal static int Execute(string[] args, Func<string, ChatProvider> loadProvider, CancellationToken cancellation = default)
    {
        try
        {
            return Run(args, loadProvider, cancellation);
        }
        catch (Exception ex)
            when (ex
                    is InvalidDataException
                        or ArgumentException
                        or BadImageFormatException
                        or JsonException
                        or FileNotFoundException
                        or DirectoryNotFoundException
                        or OverflowException
                        or InvalidOperationException
            )
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 3;
        }
    }

    static bool ScalarDeclaration(SyntaxTree candidate, SyntaxTree declaration)
    {
        var root = candidate.GetRoot();
        return root.DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray() is [{ Body: { } body }] &&
            SyntaxFactory.AreEquivalent(root.ReplaceNode(body, declaration.GetRoot().DescendantNodes().OfType<BlockSyntax>().Single()), declaration.GetRoot());
    }

    static int Run(string[] args, Func<string, ChatProvider> loadProvider, CancellationToken cancellation)
    {
        if (args is ["--version"])
        {
            Console.WriteLine(typeof(Program).Assembly.GetName().Version!.ToString(3));
            return 0;
        }
        if (args is ["--help"])
        {
            Console.WriteLine(
                "cpp2cs inspect | dummy | scaffold | slice | lift | apply | verify | check-reachability | inspect-shaders | repair-assets | audit-assets\nUse VERB --help for options."
            );
            return 0;
        }
        if (args.Length == 0 || !Options.TryGetValue(args[0], out var options))
            throw new InvalidDataException("Select a supported verb. Use --help.");
        string verb = args[0],
            grammar = verb is "repair-assets" or "audit-assets" or "inspect-shaders" or "check-reachability" ? options : (verb == "dummy" ? "--binary --metadata " : "--binary --metadata --reference --dummy ") + options;
        if (args is [_, "--help"])
        {
            if (verb == "check-reachability")
            {
                Console.WriteLine("cpp2cs check-reachability --dll-dir DIR [--game-assemblies NAME[,NAME]...]... [--binary FILE --metadata FILE] [--strict-third-party] [--json FILE] [--tsv FILE]\nTrace NotImplementedException sites from all game methods (default Assembly-CSharp). Exit 2 for reachable stubs.");
                return 0;
            }
            if (verb == "inspect-shaders")
            {
                Console.WriteLine("cpp2cs inspect-shaders --in PATH [--shader NAME] [--disasm] [--out FILE]\nRead serialized Shader or ComputeShader YAML. Scan .shader, .compute and shader .asset files. Filter by name substring. Use --disasm for DXBC instructions and .json for JSON output.");
                return 0;
            }
            if (verb is "repair-assets" or "audit-assets")
            {
                Console.WriteLine(verb == "repair-assets"
                    ? "cpp2cs repair-assets --raw DIR (--out DIR | --dry-run) [--original DIR] [--identity-map FILE] [--code DIR] [--guid-remap FILE] [--restore-compression] [--report FILE]\nUse --restore-compression with --original to restore proven block compression. Preview with --dry-run."
                    : "cpp2cs audit-assets --project DIR [--original DIR] [--built-data DIR] [--package-cache DIR] [--shim-dir DIR]... [--addressables-spec FILE] [--write-manifest FILE | --verify-manifest FILE] [--portability] [--report FILE | --report - | --json]\nUse --report - or --json for read-only JSON on stdout. Add --portability for WebGL and mobile scripts.\nCheck texture expansion and block alignment, Unity object construction, finalizer APIs, localization GUIDs, WAV sample loops and shader textures (--original).");
                return 0;
            }
            string usage = verb switch
            {
                "inspect" => "[--project DIR [--out DIR]] [--coupling PREFIX]...",
                "dummy" => "--out DIR",
                "scaffold" => "--out DIR [--script-identity-map]",
                "slice" => "[--method KEY]... [--methods-file FILE] [--out DIR]",
                "apply" => "--out DIR (--method KEY [--candidate FILE] | --candidates FILE) [--config FILE] [--include-debug] [--check-float-multiplicity] [--check-extra-game-calls]",
                "lift" => "--out DIR [--method KEY] [--tier 0|1|2] [--fill-stubs] [--chat-client auto|codex|pi|claude|ollama|openai|ASSEMBLY_PATH#FULL_TYPE] [--model ID] [--cache FILE] [--attempts 2|3] [--config FILE] [--script-identity-map] [--include-debug] [--check-float-multiplicity] [--check-extra-game-calls]",
                _ =>
                    "--out DIR [--method KEY | --type NAME... | --type-prefix PREFIX...] [--assemblies DIR] [--assembly-alias OldName=NewName]... [--config FILE] [--baseline FILE] [--write-baseline FILE] [--include-debug] [--check-float-multiplicity] [--check-extra-game-calls]",
            };
            Console.WriteLine(
                $"cpp2cs {verb} --binary FILE --metadata FILE {(verb == "dummy" ? "" : "[--reference DIR] [--dummy DIR] ")}{(verb == "slice" ? "" : "[--assembly NAME]... ")}{usage}"
            );
            if (verb == "lift")
                Console.WriteLine("Use --tier 0 for offline leaves or --tier 1 for offline structured bodies. Use --tier 0 --fill-stubs or --tier 1 --fill-stubs to replace only existing placeholders. Chat repair requires --tier 1 or 2 and --chat-client.");
            if (verb == "verify")
                Console.WriteLine("Compare integer offsets at calls. Check up to two levels of small same-assembly helpers for missing calls and optional extra game calls.");
            return 0;
        }
        Dictionary<string, string> values = [];
        SortedSet<string> assemblies = new(StringComparer.Ordinal);
        List<string> gameAssemblies = [], assemblyAliases = [];
        List<string> couplings = [], shimDirs = [], sliceMethods = [], verifyTypes = [], verifyTypePrefixes = [];
        List<string> references = [],
            dummies = [];
        for (int n = 1; n < args.Length; n++)
        {
            string key = args[n];
            if (!grammar.Split(' ').Contains(key))
                throw new InvalidDataException($"Unsupported option: {key}.");
            string value = "true";
            if (key == "--json" && verb == "check-reachability" || key is not ("--strict-third-party" or "--script-identity-map" or "--include-debug" or "--check-float-multiplicity" or "--check-extra-game-calls" or "--dry-run" or "--fill-stubs" or "--disasm" or "--json" or "--portability" or "--restore-compression"))
            {
                if (++n == args.Length || args[n].StartsWith("--"))
                    throw new InvalidDataException($"Missing value for {key}.");
                value = args[n];
            }
            if (key is "--reference" or "--dummy")
                (key == "--dummy" ? dummies : references).AddRange(
                    Directory.GetFiles(value, "*.dll")
                );
            else if (key == "--shim-dir") shimDirs.Add(value);
            else if (key == "--assembly") assemblies.Add(value);
            else if (key == "--assembly-alias") assemblyAliases.Add(value);
            else if (key == "--game-assemblies") gameAssemblies.AddRange(value.Split(',', StringSplitOptions.TrimEntries));
            else if (verb == "slice" && key == "--method")
            {
                if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Supply a non-empty --method key.");
                sliceMethods.Add(value);
            }
            else if (key == "--coupling")
            {
                if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Supply a non-empty --coupling prefix.");
                couplings.Add(value);
            }
            else if (key == "--type")
            {
                if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Supply a non-empty --type name.");
                verifyTypes.Add(value);
            }
            else if (key == "--type-prefix")
            {
                if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Supply a non-empty --type-prefix value.");
                verifyTypePrefixes.Add(value);
            }
            else if (!values.TryAdd(key, value))
                throw new InvalidDataException($"Duplicate option {key}.");
        }
        string? Arg(string key) => values.GetValueOrDefault(key);
        string Need(string key) => Arg(key) ?? throw new InvalidDataException($"Missing {key}.");
        if (verb == "check-reachability")
            return Reachability.Run(Need("--dll-dir"), gameAssemblies, Arg("--binary"), Arg("--metadata"), Arg("--strict-third-party") != null, Arg("--json"), Arg("--tsv"));
        if (verb == "inspect-shaders")
            return Assets.ShaderInspection.Run(Need("--in"), Arg("--shader"), values.ContainsKey("--disasm"), Arg("--out"));
        if (verb == "repair-assets")
        {
            bool dryRun = values.ContainsKey("--dry-run");
            if (dryRun && Arg("--out") != null)
                throw new InvalidDataException("Use either --out or --dry-run, not both.");
            string? outDir = dryRun ? null : Need("--out");
            return Assets.AssetCommands.Run(Need("--raw"), outDir, Arg("--original"), Arg("--identity-map"), Arg("--code"), Arg("--report"), guidRemapPath: Arg("--guid-remap"), repairMode: true, dryRun: dryRun, restoreCompression: values.ContainsKey("--restore-compression"));
        }
        if (verb == "audit-assets")
        {
            if (values.ContainsKey("--json") && Arg("--report") != null)
                throw new InvalidDataException("Use either --json or --report, not both.");
            string? assetReport = values.ContainsKey("--json") ? "-" : Arg("--report");
            return Assets.AssetCommands.Run(Need("--project"), null, Arg("--original"), null, null, assetReport, Arg("--addressables-spec"), Arg("--built-data"), shimDirs.ToArray(), writeManifest: Arg("--write-manifest"), verifyManifest: Arg("--verify-manifest"), packageCache: Arg("--package-cache"), portability: values.ContainsKey("--portability"));
        }
        if (verb == "inspect" && Arg("--out") != null && Arg("--project") == null)
            throw new InvalidDataException("Use --out with --project on inspect.");
        string tier = Arg("--tier") ?? "0";
        bool fillStubs = values.ContainsKey("--fill-stubs");
        if (tier is not ("0" or "1" or "2") || Arg("--attempts") is not (null or "2" or "3")) throw new InvalidDataException("Select tier 0, 1 or 2 and two or three attempts.");
        bool hasChatOptions = new[] { "--attempts", "--chat-client", "--model", "--cache" }.Any(values.ContainsKey);
        if (tier == "0" && hasChatOptions) throw new InvalidDataException("Chat options require tier 1 or 2.");
        bool offlineTier1 = tier == "1" && !hasChatOptions;
        if (fillStubs && tier != "0" && !offlineTier1) throw new InvalidDataException("Use --fill-stubs with offline tier 0 or tier 1.");
        if (verb is "scaffold" or "lift" or "apply" || verb == "verify" && Arg("--assemblies") == null)
        {
            string workspace = Need("--out");
            string src = Path.Combine(workspace, "src");
            AssemblyRecovery.RejectSymlinkChain(workspace, src, isFile: false);
            if (fillStubs && !Directory.Exists(src))
                throw new InvalidDataException("Use --fill-stubs on an existing recovery workspace with a src directory.");
        }
        if (!offlineTier1 && tier != "0" && (Arg("--model") != null || Need("--chat-client") is not ("auto" or "codex" or "pi" or "claude")) && string.IsNullOrWhiteSpace(Need("--model"))) throw new InvalidDataException("Select a model.");
        using var provider = tier == "0" || offlineTier1 ? null : loadProvider(Need("--chat-client"));
        var repair = provider == null ? null : new RepairSession(provider, Arg("--model"), Arg("--cache") ?? Path.Combine(Need("--out"), "cache.sqlite"), int.Parse(Arg("--attempts") ?? "2"), int.Parse(tier), cancellation);
        string? submission = null;
        Dictionary<string, string>? submissions = null;
        if (Arg("--candidates") is string manifest)
        {
            if (Arg("--method") != null || Arg("--candidate") != null) throw new InvalidDataException("Use --candidates without --method or --candidate.");
            var list = Reports.Load<CandidateList>(manifest);
            if (list.SchemaVersion != 1 || list.Items is not { Length: > 0 }) throw new InvalidDataException("Supply a version 1 candidate file with items.");
            submissions = new(StringComparer.Ordinal);
            foreach (var item in list.Items)
                if (item == null || string.IsNullOrWhiteSpace(item.Method) || string.IsNullOrWhiteSpace(item.Code) || !submissions.TryAdd(item.Method, item.Code))
                    throw new InvalidDataException("Supply one method and code string per candidate. Use each method once.");
        }
        else if (verb == "apply")
        {
            Need("--method");
            submission = Arg("--candidate") is string file ? File.ReadAllText(file) : Console.In.ReadToEnd();
            if (string.IsNullOrWhiteSpace(submission)) throw new InvalidDataException("Supply a candidate body.");
        }
        if (submission != null) submissions = new() { [Need("--method")] = submission };
        if (verb == "slice")
        {
            if (Arg("--out") is string sliceOutArg && (string.IsNullOrWhiteSpace(sliceOutArg) || File.Exists(sliceOutArg)))
                throw new InvalidDataException("Select an output directory for --out.");
            if (Arg("--methods-file") is string methodsFile)
            {
                foreach (string raw in File.ReadLines(methodsFile))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    int comment = line.IndexOf('#');
                    if (comment >= 0) line = line[..comment].TrimEnd();
                    if (line.Length != 0) sliceMethods.Add(line);
                }
            }
            sliceMethods = [.. sliceMethods.Distinct(StringComparer.Ordinal)];
            if (sliceMethods.Count == 0)
                throw new InvalidDataException("Missing --method or --methods-file.");
        }
        using var binary = new MappedFile(Need("--binary"));
        using var metadata = new MappedFile(Need("--metadata"));
        var imageFile = BinaryImages.Open(binary);
        var catalog = new Metadata(metadata);
        if (assemblies.Except(catalog.Images.Select(i => i.Name), StringComparer.Ordinal).Any()) throw new InvalidDataException("Unknown metadata image.");
        bool OutsideSelection(string key) => !assemblies.Any(name => key.LastIndexOf('!') == name.Length && key.StartsWith(name, StringComparison.Ordinal));
        if (assemblies.Count != 0 && (submissions?.Keys.Any(OutsideSelection) == true || Arg("--method") is string selectedKey && OutsideSelection(selectedKey)))
            throw new InvalidDataException("Select a method in the assembly set.");
        var registration = Registrations.Find(imageFile, catalog);
        var runtime = new RuntimeTypes(imageFile, catalog, registration);
        if (verb == "dummy")
        {
            string directory = Need("--out");
            var images = catalog.Images.Where(i => assemblies.Count == 0 || assemblies.Contains(i.Name)).ToArray();
            static string FileName(ImageRow i) => Path.HasExtension(i.Name) ? i.Name : i.Name + ".dll";
            if (images.Select(FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != images.Length || images.Any(i => SourcePaths.Escape(i.Name) != i.Name))
                throw new InvalidDataException("Unsafe or conflicting image file names.");
            if (images.Any(i => File.Exists(Path.Combine(directory, FileName(i))))) throw new InvalidDataException("Select an output directory without matching assembly files.");
            List<(string Path, byte[] Bytes)> outputs = new(images.Length);
            List<string> unresolvedImports = [];
            foreach (var i in images)
            {
                byte[] emitted = NativeAssembly.Emit(i, catalog, runtime, out string[] unresolved);
                outputs.Add((Path.Combine(directory, FileName(i)), emitted));
                unresolvedImports.AddRange(unresolved);
            }
            string unresolvedReportPath = Path.Combine(directory, "unresolved-pinvokes.json");
            if (unresolvedImports.Count != 0 && File.Exists(unresolvedReportPath))
                throw new InvalidDataException("Select an output directory without matching assembly files.");
            Directory.CreateDirectory(directory);
            List<string> created = [];
            try
            {
                foreach (var (path, bytes) in outputs)
                {
                    using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                    created.Add(path);
                    file.Write(bytes);
                }
                if (unresolvedImports.Count != 0)
                {
                    string[] sortedUnresolved = [.. unresolvedImports.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                    byte[] reportBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                        new { schemaVersion = 1, status = "unresolved-pinvoke", count = sortedUnresolved.Length, methods = sortedUnresolved },
                        new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                    using var reportFile = new FileStream(unresolvedReportPath, FileMode.CreateNew, FileAccess.Write);
                    created.Add(unresolvedReportPath);
                    reportFile.Write(reportBytes);
                }
            }
            catch
            {
                foreach (string path in created) File.Delete(path);
                throw;
            }
            Console.WriteLine($"Emitted {images.Length} declaration assemblies.");
            if (unresolvedImports.Count != 0)
            {
                string[] sortedUnresolved = [.. unresolvedImports.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                Console.WriteLine($"Unresolved P/Invoke imports ({sortedUnresolved.Length}; emitted as declaration stubs, recorded in unresolved-pinvokes.json):");
                foreach (string methodKey in sortedUnresolved)
                    Console.WriteLine($"  {methodKey}");
            }
            return 0;
        }
        var g = verb is "inspect" or "slice" || assemblyAliases.Count != 0 ? null : Native.ProvenScalar(imageFile, catalog, registration, runtime);
        bool batch = verb is not ("inspect" or "slice") && g == null;
        if (
            !batch && verb is not ("slice" or "apply") && Arg("--method") is string method && method != g?.Key
        )
            throw new InvalidDataException("Unsupported tier or scope.");
        var referenceSet = new SortedDictionary<string, string>(StringComparer.Ordinal);
        List<string[]> dependencies = [];
        foreach (var (role, files) in new[] { ("dummy", dummies), ("reference", references) })
        {
            var identities = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var file in files)
            {
                var name = AssemblyName.GetAssemblyName(file);
                string hash = Reports.Hash(File.ReadAllBytes(file));
                if (identities.TryGetValue(name.FullName, out var priorHash) && priorHash != hash)
                    throw new InvalidDataException($"Conflicting {role} {name.Name}.");
                identities[name.FullName] = hash;
                if (g != null && name.Name != g.Image[..^4] && role == "reference")
                    referenceSet[name.FullName] = file;
                if (g != null && name.Name == g.Image[..^4] && role == "dummy")
                {
                    using var pe = new PEReader(File.OpenRead(file));
                    if (
                        System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(
                            Managed.Method(pe, g)
                        ) != g.Token
                    )
                        throw new InvalidDataException(
                            "Dummy declaration does not match the supported M1 shape."
                        );
                }
            }
            dependencies.AddRange(identities.Select(p => new[] { role, p.Key, p.Value }));
        }
        if (verb == "slice")
        {
            var slicer = new Slice(imageFile, catalog, registration, runtime);
            string[] missing = sliceMethods.Where(k => !slicer.Contains(k)).ToArray();
            if (missing.Length == 1) throw new InvalidDataException($"Unknown method key: {missing[0]}.");
            if (missing.Length > 1) throw new InvalidDataException($"Unknown method keys: {string.Join(", ", missing)}.");
            var rendered = sliceMethods.Select(key => (Key: key, Text: Slice.Render(imageFile.Base, key, slicer.Extract(key, resolveGenericSpecialization: true)))).ToArray();
            if (Arg("--out") is string sliceOut)
            {
                var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, sliceText) in rendered)
                {
                    int split = key.LastIndexOf('!');
                    string file = Path.Combine(sliceOut, SourcePaths.Escape(key[..split]), key[(split + 1)..] + ".txt");
                    if (!outputs.TryAdd(file, sliceText))
                        throw new InvalidDataException($"Conflicting output path: {file}.");
                }
                foreach (var (file, sliceText) in outputs)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, sliceText);
                }
                Console.WriteLine(outputs.Count == 1 ? "Wrote 1 slice." : $"Wrote {outputs.Count} slices.");
                return 0;
            }
            if (rendered.Length == 1)
            {
                Console.Write(rendered[0].Text);
                return 0;
            }
            for (int i = 0; i < rendered.Length; i++)
            {
                if (i > 0) Console.WriteLine();
                Console.WriteLine($"=== METHOD: {rendered[i].Key} ===");
                Console.Write(rendered[i].Text);
            }
            return 0;
        }
        var parityOptions = Reports.Policy(Arg("--config"), Arg("--include-debug") != null, Arg("--check-float-multiplicity") != null, Arg("--check-extra-game-calls") != null) with { AssemblyAliases = AssemblyAliases.Parse(assemblyAliases) };
        if (parityOptions.ShimAssemblies.Except(catalog.Images.Select(i => i.Name), StringComparer.Ordinal).Any())
            throw new InvalidDataException("Select an exact target image name in shimAssemblies.");
        bool hasTypeFilter = verifyTypes.Count != 0 || verifyTypePrefixes.Count != 0;
        if (hasTypeFilter && Arg("--method") != null)
            throw new InvalidDataException("Use either --method or --type/--type-prefix, not both.");
        if (Arg("--write-baseline") is string destination)
            Reports.CheckBaselineDestination(destination, Need("--out"), Arg("--method"), hasTypeFilter);
        if (batch)
        {
            var batchInput = new Input(Reports.Hash(binary.Bytes), Reports.Hash(metadata.Bytes), Reports.Digest(dependencies));
            return AssemblyRecovery.Run(verb, Need("--out"), Arg("--method"), Arg("--assemblies"), Arg("--script-identity-map") != null, parityOptions, Arg("--baseline"), Arg("--write-baseline"), batchInput, references, dummies, imageFile, catalog, registration, runtime, repair, submissions, assemblies, verifyTypes, verifyTypePrefixes, fillStubs, deterministicTier: offlineTier1 ? 1 : 0);
        }
        if (g == null)
        {
            Native.WriteInspection(Console.Out, imageFile, catalog, registration, runtime, assemblies);
            if (Arg("--project") is string inspectProject)
            {
                var frontier = SceneFrontier.Compute(imageFile, catalog, registration, runtime, assemblies, inspectProject, Arg("--out"),
                    Reports.Hash(binary.Bytes), Reports.Hash(metadata.Bytes));
                SceneFrontier.Write(Console.Out, frontier);
            }
            if (couplings.Count != 0)
            {
                var coupling = CouplingQuery.Compute(imageFile, catalog, registration, runtime, assemblies, couplings);
                CouplingQuery.Write(Console.Out, coupling);
            }
            return 0;
        }
        string scalarTypeName = runtime.Name(0);
        if (hasTypeFilter)
        {
            foreach (string filter in verifyTypes)
                if (scalarTypeName != filter && !scalarTypeName.StartsWith(filter + "+", StringComparison.Ordinal))
                    throw new InvalidDataException($"Unknown type: {filter}.");
            foreach (string prefix in verifyTypePrefixes)
                if (!scalarTypeName.StartsWith(prefix, StringComparison.Ordinal))
                    throw new InvalidDataException($"No types matched prefix: {prefix}.");
        }
        bool unknownCandidate = false;
        var tree = Managed.Declaration(g);
        string site = $"0x{g.Rva:X8}";
        Console.WriteLine(
            $"PE32+ AMD64 v{catalog.Version} {g.Key} RVA {site} registration unique; aliases 1"
        );
        string dir = Need("--out"),
            scope = Reports.Scope(assemblies, Arg("--method"), verifyTypes, verifyTypePrefixes),
            policy = parityOptions.Hash;
        var input = new Input(
            Reports.Hash(binary.Bytes),
            Reports.Hash(metadata.Bytes),
            Reports.Digest(dependencies)
        );
        string report = Path.Combine(dir, "needs-review.json"),
            verified = Path.Combine(dir, "verified"),
            relative = Path.Combine("src", SourcePaths.Escape(g.Image), SourcePaths.Escape(g.Type) + ".cs"),
            source = Path.Combine(dir, relative),
            build = Path.Combine(dir, "build", g.Image);
        AssemblyRecovery.RejectSymlinkChain(dir, source, isFile: true);
        Report? prior = File.Exists(report) ? Reports.Load<Report>(report) : null;
        if (prior != null)
        {
            var priorScoped = Reports.MethodScope(prior, Reports.Scope(assemblies, null));
            HashSet<string>? priorFamily = Reports.TryParseTypeScope(priorScoped.Scope, out _, out _) ? [g.Key] : null;
            Reports.Validate(priorScoped, input, new HashSet<string> { g.Key }, new HashSet<string>(), priorFamily);
        }
        if (
            !File.Exists(report)
            && Directory.Exists(dir)
            && Directory.EnumerateFileSystemEntries(dir).Any()
        )
            throw new InvalidDataException("Select an empty recovery directory.");
        void ClearApproval()
        {
            if (Directory.Exists(verified))
                Directory.Delete(verified, true);
        }
        var baseline = Reports.BaselineFor(Arg("--baseline"), input, policy, key => key == g.Key);
        bool supplied = Arg("--assemblies") != null;
        if (!supplied && referenceSet.Count == 0)
            throw new InvalidDataException("Supply compiler references with --reference.");
        Directory.CreateDirectory(dir);
        Finding[] bodyFindings = [];
        HashSet<string> compared = [];
        int Finish(Review? review, Action? publish = null)
        {
            if (bodyFindings.Length != 0)
            {
                review ??= new(g.Key, "parity", 0, null, [], [], []);
                review = review with { Reason = "parity", Findings = [.. review.Findings.Concat(bodyFindings).DistinctBy(f => f.Fingerprint)] };
            }
            if (submission != null && review != null) Console.Error.WriteLine(JsonSerializer.Serialize(review));
            List<Review> items = review == null ? [] : [review];
            if (review?.Reason != "compile")
                Reports.Triage(items, baseline.Findings.ToHashSet(), Arg("--baseline") != null, Arg("--write-baseline"), input, policy, Arg("--method") == null, e => e.Method == g.Key && compared.Contains(e.Code));
            cancellation.ThrowIfCancellationRequested();
            Reports.Save(
                report,
                new Report(
                    1,
                    input,
                    policy,
                    scope,
                    1,
                    review == null ? 1 : 0,
                    [.. items]
                )
            );
            if (review == null) publish?.Invoke();
            Console.WriteLine(
                $"checked 1; passed {(review == null ? 1 : 0)}; findings {review?.Findings.Length ?? 0}"
            );
            return review == null ? 0 : 2;
        }
        CSharpCompilation? expectedDeclaration = null;
        byte[] assembly;
        byte[]? verifiedSource = null;
        string text = "";
        if (supplied)
        {
            assembly = File.ReadAllBytes(Path.Combine(Need("--assemblies"), g.Image));
            if (referenceSet.Count != 0) expectedDeclaration = Managed.Compile(g, tree, referenceSet.Values);
        }
        else
        {
            ClearApproval();
            if (prior != null) Reports.Invalidate(report, prior, [g.Key]);
            if (submissions != null)
            {
                foreach (string key in submissions.Keys.Where(key => key != g.Key))
                {
                    Console.Error.WriteLine($"Unknown candidate method: {key}");
                    unknownCandidate = true;
                }
                if (!submissions.TryGetValue(g.Key, out submission)) return 2;
            }
            var compilation = Managed.Compile(g, tree, referenceSet.Values);
            var lifted = Managed.Replace(tree, g.Result, g.Value);
            var candidate = verb == "lift" ? lifted : tree;
            if (File.Exists(source))
            {
                if (verb is "verify" or "apply")
                {
                    verifiedSource = File.ReadAllBytes(source);
                    using var sourceStream = new MemoryStream(verifiedSource);
                    candidate = CSharpSyntaxTree.ParseText(Microsoft.CodeAnalysis.Text.SourceText.From(sourceStream, System.Text.Encoding.UTF8));
                }
                else
                {
                    string current = File.ReadAllText(source);
                    if (verb == "scaffold") candidate = CSharpSyntaxTree.ParseText(current);
                    else if (current != tree.ToString() && current != lifted.ToString())
                    {
                        var saved = CSharpSyntaxTree.ParseText(current);
                        string ownership = Path.Combine(dir, "accepted-bodies.json");
                        string path = relative.Replace(Path.DirectorySeparatorChar, '/');
                        if (!File.Exists(ownership) || !ScalarDeclaration(saved, tree) ||
                            Reports.Load<Dictionary<string, string[]>>(ownership).GetValueOrDefault(path) is not [string hash] ||
                            BodyEdits.Hashes(saved, tree, null, []) is not [string body] || hash != body)
                            throw new InvalidDataException("Source edit conflict.");
                        candidate = saved;
                    }
                }
            }
            else if (verb == "verify")
                throw new InvalidDataException("Missing candidate source.");
            if (submission != null)
            {
                var root = candidate.GetRoot();
                if (!ScalarDeclaration(candidate, tree))
                    throw new InvalidDataException("Restore the selected declaration.");
                var methodNode = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
                var (block, asyncBody, errors) = ModelBody.Parse(submission, methodNode);
                if (block == null)
                {
                    Console.Error.WriteLine(string.Join('\n', errors));
                    return Finish(new(g.Key, "compile", 0, null, errors, [], []));
                }
                var changed = methodNode.WithBody(block.WithTriviaFrom(methodNode.Body!));
                if (asyncBody) changed = changed.AddModifiers(SyntaxFactory.Token(SyntaxKind.AsyncKeyword).WithTrailingTrivia(SyntaxFactory.Space));
                candidate = candidate.WithRootAndOptions(root.ReplaceNode(methodNode, changed), candidate.Options);
            }
            if (
                Directory.Exists(Path.Combine(dir, "src"))
                && AssemblyRecovery.EnumerateVerifiedSourceFiles(dir, Path.Combine(dir, "src"))
                    .Any(f => f != source)
            )
                throw new InvalidDataException("Unsupported additional source file.");
            if (
                compilation
                    .GetSpecialType(Microsoft.CodeAnalysis.SpecialType.System_Object)
                    .TypeKind == Microsoft.CodeAnalysis.TypeKind.Error
            )
                throw new InvalidDataException("Supply a core library reference.");
            expectedDeclaration = compilation;
            compilation = compilation.ReplaceSyntaxTree(tree, candidate);
            text = candidate.ToString();
            using var stream = new MemoryStream();
            var emit = compilation.Emit(stream);
            if (!emit.Success)
            {
                var messages = emit.Diagnostics.Select(d => d.ToString()).ToArray();
                Console.Error.WriteLine(string.Join('\n', messages));
                return Finish(
                    new(g.Key, "compile", 0, null, messages, [], ["Compile the candidate."])
                );
            }
            assembly = stream.ToArray();
            if (Arg("--script-identity-map") != null)
                Reports.Save(Path.Combine(dir, "script-identity-map.json"), ScriptIdentityMap.Create([(g.Image, compilation)]));
            if (submission == null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(build)!);
                Workspace.WriteFile(build, assembly);
            }
            if (submission == null && verb != "verify" && (!File.Exists(source) || File.ReadAllText(source) != text))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                AssemblyRecovery.RejectSymlinkChain(dir, source, isFile: true);
                Workspace.WriteFile(source, System.Text.Encoding.UTF8.GetBytes(text));
            }
        }
        double? actual = Managed.Constant(assembly, g, out var obligation, out var declarationObligation);
        if (supplied)
            ClearApproval();
        if (verb is "lift" or "verify" or "apply" && actual == null)
        {
            using var candidatePe = new PEReader(new MemoryStream(assembly));
            var candidateRef = Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(assembly);
            var reader = CSharpCompilation.Create("CandidateReader", references: (expectedDeclaration?.References ?? []).Append(candidateRef));
            var symbol = (Microsoft.CodeAnalysis.IAssemblySymbol)reader.GetAssemblyOrModuleSymbol(candidateRef)!;
            var member = symbol.GetTypeByMetadataName(runtime.Name(0))?.GetMembers(g.Name).OfType<Microsoft.CodeAnalysis.IMethodSymbol>().SingleOrDefault(m => m.IsStatic && m.Arity == 0 && DeclarationJoin.Matches(m, runtime.Signature(0)));
            if (member != null)
            {
                var contract = new Slice(imageFile, catalog, registration, runtime, parityOptions.VectorConsumers.ToHashSet(StringComparer.Ordinal)).Extract(g.Key)[0];
                bodyFindings = MethodParity.Compare(contract, imageFile.Base, candidatePe, member, null, parityOptions, null, (_, _) => false, code => compared.Add(code), signature => signature == runtime.Method(0), sameVirtualSlot: runtime.SameVirtualSlot);
                if (parityOptions.Downgrade(runtime.Method(0), g.Name, false))
                    bodyFindings = [.. bodyFindings.Select(f => f with { Severity = "LOW" })];
            }
        }
        double expectedValue = g.Value;
        if (declarationObligation == null && actual != null && (expectedDeclaration == null || !Managed.SameGlobals(expectedDeclaration, assembly)))
        {
            declarationObligation = expectedDeclaration == null
                ? "Supply compiler references to check the assembly and module declarations."
                : "Match the original assembly and module declarations.";
        }
        if (actual == null)
        {
            int result = Finish(new(g.Key, "unknown", 0, null, [], [], declarationObligation == null ? [obligation] : [obligation, declarationObligation]));
            return verb == "scaffold" ? 0 : result;
        }
        compared.Add("EXTRA_CRITICAL_CALL");
        compared.Add(ScalarParity.Code(g.Result));
        Review? open = null;
        if (BitConverter.DoubleToInt64Bits(actual.Value) != BitConverter.DoubleToInt64Bits(expectedValue))
        {
            string code = ScalarParity.Code(g.Result),
                expected = Managed.Number(expectedValue),
                found = Managed.Number(actual.Value),
                fingerprint = Reports.Fingerprint(
                    new[] { g.Key, code, g.Result, expected, found }
                );
            Console.Error.WriteLine($"{code}: expected {expected}; actual {found}");
            open = new(
                g.Key,
                "parity",
                0,
                null,
                [],
                [
                    new(
                        code,
                        parityOptions.Downgrade(runtime.Method(0), g.Name, false) ? "LOW" : "HIGH",
                        site,
                        expected,
                        found,
                        fingerprint,
                        false
                    ),
                ],
                []
            );
        }
        if (declarationObligation != null)
            open = open == null ? new(g.Key, "unknown", 0, null, [], [], [declarationObligation]) : open with { Unresolved = [declarationObligation] };
        provider?.Dispose();
        if (submission != null && open == null && bodyFindings.Length == 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(build)!);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            Workspace.WriteFile(build, assembly);
            AssemblyRecovery.RejectSymlinkChain(dir, source, isFile: true);
            Workspace.WriteFile(source, System.Text.Encoding.UTF8.GetBytes(text));
            Reports.Save(Path.Combine(dir, "accepted-bodies.json"), new Dictionary<string, string[]> { [relative.Replace(Path.DirectorySeparatorChar, '/')] = BodyEdits.Hashes(CSharpSyntaxTree.ParseText(text), tree, null, []) });
        }
        int status = Finish(open, (verb == "verify" || repair != null) && Arg("--method") == null && !hasTypeFilter && !supplied
            ? () => Workspace.Publish(dir, new Dictionary<string, byte[]> { [relative] = verifiedSource ?? System.Text.Encoding.UTF8.GetBytes(text), [g.Image] = assembly }) : null);
        return verb == "scaffold" ? 0 : unknownCandidate ? 2 : status;
    }
}

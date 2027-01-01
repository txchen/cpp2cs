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
        ["provenance"] = "--in --out --json --methods-out --fail-on-missing --fail-on-hand",
        ["verify-shaders"] = "--project --dxbc --json --tsv --strict --check-constants --require-coverage",
        ["lift-shader"] = "--dxbc --shader --all --stage --program --all-programs --out --json --require-coverage",
        ["inspect-shaders"] = "--in --shader --disasm --out",
        ["repair-assets"] = "--raw --out --dry-run --original --identity-map --code --guid-remap --restore-compression --report",
        ["audit-assets"] = "--project --original --built-data --package-cache --shim-dir --addressables-spec --write-manifest --verify-manifest --portability --report --json --require-original-coverage",
        ["inspect"] = "--timings --assembly --project --out --coupling --summary --json",
        ["dummy"] = "--assembly --out",
        ["scaffold"] = "--assembly --out --script-identity-map",
        ["slice"] = "--method --methods-file --out --compact --context --pseudo --timings",
        ["lift"] = "--timings --assembly --out --method --tier --fill-stubs --stats --chat-client --model --cache --attempts --config --script-identity-map --include-debug --check-float-multiplicity --check-extra-game-calls",
        ["apply"] = "--timings --assembly --out --method --candidate --candidates --config --include-debug --check-float-multiplicity --check-extra-game-calls",
        ["check-reachability"] = "--dll-dir --project --game-assemblies --binary --metadata --json --tsv --strict-third-party --roots-file --scope-trims --zero-nie",
        ["ledger"] = "--ledger",
        ["check-method"] = "--ledger --fail-on-expired --stdio --method --in --assemblies --assembly --assembly-alias --references --config --include-debug --check-float-multiplicity --check-extra-game-calls --timings",
        ["verify-dynamic"] = "--assembly --method --assemblies --in --cases --seed --max-instructions --float-ulp --float-epsilon --unicorn --json --classify-only --require-coverage",
        ["verify"] = "--ledger --fail-on-expired --timings --scope-trims --only-assemblies --assembly-alias --assembly --out --method --type --type-prefix --assemblies --config --baseline --write-baseline --include-debug --check-float-multiplicity --check-extra-game-calls",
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
        if (args is ["--version"]) return CliHelp.Version();
        if (args is ["--help"]) return CliHelp.Overview();
        if (args.Length == 0 || !Options.TryGetValue(args[0], out var options))
            throw new InvalidDataException("Select a supported verb. Use --help.");
        string verb = args[0],
            grammar = verb is "provenance" or "repair-assets" or "audit-assets" or "inspect-shaders" or "lift-shader" or "verify-shaders" or "check-reachability" ? options : (verb == "dummy" ? "--binary --metadata " : "--binary --metadata --reference --dummy ") + options;
        if (args is [_, "--help"] or ["ledger", _, "--help"]) return CliHelp.Usage(verb);
        if (verb == "ledger")
            grammar = args.ElementAtOrDefault(1) switch
            {
                "validate" => "--ledger",
                "prune" => "--ledger --from",
                "record" when args.Contains("--from-tsv") => "--ledger --from --from-tsv",
                "record" => "--ledger --from --token --fingerprint --status --reason --category",
                _ => throw new InvalidDataException("Use ledger validate, record or prune.")
            };
        if (verb == "check-method" && args.Contains("--ledger")) grammar += " --out";
        Dictionary<string, string> values = [];
        SortedSet<string> assemblies = new(StringComparer.Ordinal);
        List<string> gameAssemblies = [], assemblyAliases = [];
        List<string> inputs = [], couplings = [], shimDirs = [], sliceMethods = [], verifyTypes = [], verifyTypePrefixes = [];
        List<string> references = [],
            dummies = [];
        for (int n = verb == "ledger" ? 2 : 1; n < args.Length; n++)
        {
            string key = args[n];
            if (!grammar.Split(' ').Contains(key))
                throw new InvalidDataException($"Unsupported option: {key}.");
            string value = "true";
            if (key == "--json" && verb is not ("audit-assets" or "inspect") || key is not ("--fail-on-expired" or "--classify-only" or "--stdio" or "--summary" or "--compact" or "--context" or "--pseudo" or "--timings" or "--stats" or "--require-coverage" or "--require-original-coverage" or "--fail-on-missing" or "--fail-on-hand" or "--check-constants" or "--strict" or "--strict-third-party" or "--zero-nie" or "--script-identity-map" or "--include-debug" or "--check-float-multiplicity" or "--check-extra-game-calls" or "--dry-run" or "--fill-stubs" or "--disasm" or "--all" or "--all-programs" or "--json" or "--portability" or "--restore-compression"))
            {
                if (++n == args.Length || args[n].StartsWith("--"))
                    throw new InvalidDataException($"Missing value for {key}.");
                value = args[n];
            }
            if (key is "--reference" or "--references" or "--dummy")
                (key == "--dummy" ? dummies : references).AddRange(
                    Directory.GetFiles(value, "*.dll")
                );
            else if (verb == "provenance" && key == "--in") inputs.Add(value);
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
        if (verb == "ledger") return LedgerCommand.Run(args[1], values);
        LedgerAudit? ledger = null;
        if (Arg("--ledger") is string ledgerPath)
        {
            string output = verb == "verify" ? Need("--out") : Arg("--out") ?? ".";
            string path = Reports.CheckDestination(ledgerPath, output, "ledger");
            if (Arg("--write-baseline") is string target &&
                path.Equals(Reports.CheckDestination(target, output, "baseline"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Use separate ledger and baseline paths.");
            ledger = new(Ledger.Load(path), output, Arg("--fail-on-expired") != null);
        }
        else if (Arg("--fail-on-expired") != null) throw new InvalidDataException("--fail-on-expired requires --ledger.");
        if (verb == "provenance")
            return Provenance.Run(inputs, Arg("--out"), Arg("--json"), values.ContainsKey("--fail-on-missing"), values.ContainsKey("--fail-on-hand"), Arg("--methods-out"));
        if (verb == "check-reachability")
            return Reachability.Run(Need("--dll-dir"), gameAssemblies, Arg("--binary"), Arg("--metadata"), Arg("--strict-third-party") != null, Arg("--json"), Arg("--tsv"), Arg("--project"), Arg("--roots-file"), Arg("--scope-trims"), values.ContainsKey("--zero-nie"));
        if (verb == "verify-shaders")
            return Assets.ShaderVerification.Run(Need("--project"), Arg("--dxbc"), Arg("--json"), Arg("--tsv"), values.ContainsKey("--strict"), values.ContainsKey("--check-constants"), values.ContainsKey("--require-coverage"));
        if (verb == "lift-shader")
            return Assets.ShaderLift.Run(Need("--dxbc"), Arg("--shader"), values.ContainsKey("--all"), Arg("--stage"),
                Arg("--program"), values.ContainsKey("--all-programs"), Arg("--out"), Arg("--json"), values.ContainsKey("--require-coverage"));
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
            return Assets.AssetCommands.Run(Need("--project"), null, Arg("--original"), null, null, assetReport, Arg("--addressables-spec"), Arg("--built-data"), shimDirs.ToArray(), writeManifest: Arg("--write-manifest"), verifyManifest: Arg("--verify-manifest"), packageCache: Arg("--package-cache"), portability: values.ContainsKey("--portability"), requireOriginalCoverage: values.ContainsKey("--require-original-coverage"));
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
        CheckMethodCommand? session = null;
        if (verb == "check-method")
        {
            if (values.ContainsKey("--stdio") == values.ContainsKey("--method")) throw new InvalidDataException("Use --stdio or --method KEY.");
            if (values.ContainsKey("--in") == values.ContainsKey("--assemblies")) throw new InvalidDataException("Use --in SRC or --assemblies DIR.");
            session = new(Arg("--in") is string root ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) : null, Arg("--method"), [], ledger);
        }
        using var timings = values.ContainsKey("--timings") ? new StageTimings() : null;
        timings?.Start(TimingStage.Load);
        using var binary = new MappedFile(Need("--binary"), snapshot: session != null);
        using var metadata = new MappedFile(Need("--metadata"), snapshot: session != null);
        var imageFile = verb == "verify-dynamic" ? BinaryImages.Open(binary) : BinaryImages.OpenAmd64(binary);
        var catalog = new Metadata(metadata);
        if (Arg("--only-assemblies") is string selection)
        {
            if (assemblies.Count != 0) throw new InvalidDataException("Use either --assembly or --only-assemblies.");
            foreach (string name in selection.Split(',', StringSplitOptions.TrimEntries))
            {
                if (name.Length == 0) throw new InvalidDataException("Supply non-empty assembly names.");
                assemblies.Add(name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name : name + ".dll");
            }
        }
        if (assemblies.Except(catalog.Images.Select(i => i.Name), StringComparer.Ordinal).Any()) throw new InvalidDataException("Unknown metadata image.");
        bool OutsideSelection(string key) => !assemblies.Any(name => key.LastIndexOf('!') == name.Length && key.StartsWith(name, StringComparison.Ordinal));
        if (assemblies.Count != 0 && (submissions?.Keys.Any(OutsideSelection) == true || Arg("--method") is string selectedKey && OutsideSelection(selectedKey)))
            throw new InvalidDataException("Select a method in the assembly set.");
        var registration = Registrations.Find(imageFile, catalog);
        if (verb == "inspect" && values.ContainsKey("--summary"))
        {
            if (couplings.Count != 0 || Arg("--project") != null) throw new InvalidDataException("Use --summary without --coupling or --project.");
            timings?.Start(TimingStage.Native);
            return Native.Summary(imageFile, catalog, registration, assemblies, values.ContainsKey("--json"));
        }
        if (verb == "inspect" && values.ContainsKey("--json")) throw new InvalidDataException("Use --json with --summary.");
        var runtime = new RuntimeTypes(imageFile, catalog, registration);
        if (verb == "verify-dynamic")
            return DynamicCommand.Run(values, assemblies, references, dummies, imageFile, catalog, registration, runtime);
        if (verb == "dummy")
            return DummyCommand.Run(Need("--out"), assemblies, catalog, runtime);
        timings?.Start(TimingStage.Native);
        var g = verb is "inspect" or "slice" || assemblyAliases.Count != 0 ? null : Native.ProvenScalar(imageFile, catalog, registration, runtime);
        timings?.Start(TimingStage.Other);
        bool batch = verb is not ("inspect" or "slice") && g == null;
        if (
            !batch && verb is not ("slice" or "apply" or "check-method") && Arg("--method") is string method && method != g?.Key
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
                var bytes = File.ReadAllBytes(file);
                session?.References.TryAdd(file, bytes);
                string hash = Reports.Hash(bytes);
                if (identities.TryGetValue(name.FullName, out var priorHash) && priorHash != hash)
                    throw new InvalidDataException($"Conflicting {role} {name.Name}.");
                identities[name.FullName] = hash;
                if (g != null && name.Name != g.Image[..^4] && role == "reference")
                    referenceSet[name.FullName] = file;
                if (g != null && name.Name == g.Image[..^4] && role == "dummy")
                {
                    using var pe = new PEReader(new MemoryStream(bytes));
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
            Slice slicer;
            using (timings?.Measure(TimingStage.Native)) slicer = new Slice(imageFile, catalog, registration, runtime);
            return SliceCommand.Run(slicer, imageFile.Base, sliceMethods, Arg("--out"), values.ContainsKey("--compact"),
                values.ContainsKey("--pseudo"), values.ContainsKey("--context"), timings);
        }
        var parityOptions = Reports.Policy(Arg("--config"), Arg("--include-debug") != null, Arg("--check-float-multiplicity") != null, Arg("--check-extra-game-calls") != null) with { AssemblyAliases = AssemblyAliases.Parse(assemblyAliases) };
        if (parityOptions.ShimAssemblies.Except(catalog.Images.Select(i => i.Name), StringComparer.Ordinal).Any())
            throw new InvalidDataException("Select an exact target image name in shimAssemblies.");
        bool hasTypeFilter = verifyTypes.Count != 0 || verifyTypePrefixes.Count != 0;
        if (hasTypeFilter && Arg("--method") != null)
            throw new InvalidDataException("Use either --method or --type/--type-prefix, not both.");
        var verifyScope = VerifyScope.Create(catalog, runtime, assemblies, values.ContainsKey("--only-assemblies"), Arg("--scope-trims"));
        if (verifyScope?.Rules != null && Arg("--write-baseline") != null)
            throw new InvalidDataException("Write a baseline without --scope-trims.");
        if (Arg("--write-baseline") is string destination)
            Reports.CheckBaselineDestination(destination, Need("--out"), Arg("--method"), hasTypeFilter);
        if (batch)
        {
            var batchInput = new Input(Reports.Hash(binary.Bytes), Reports.Hash(metadata.Bytes), Reports.Digest(dependencies));
            if (session != null)
                return AssemblyRecovery.Run("verify", session.Root ?? Need("--assemblies"), null, Arg("--assemblies"), false, parityOptions,
                    null, null, batchInput, references, dummies, imageFile, catalog, registration, runtime,
                    assemblies: assemblies, timings: timings, session: session);
            return AssemblyRecovery.Run(verb, Need("--out"), Arg("--method"), Arg("--assemblies"), Arg("--script-identity-map") != null, parityOptions, Arg("--baseline"), Arg("--write-baseline"), batchInput, references, dummies, imageFile, catalog, registration, runtime, repair, submissions, assemblies, verifyTypes, verifyTypePrefixes, fillStubs, deterministicTier: offlineTier1 ? 1 : 0, stats: values.ContainsKey("--stats"), timings: timings, verifyScope: verifyScope, ledger: ledger);
        }
        if (g == null)
        {
            timings?.Start(TimingStage.Native);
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
        if (session != null)
            return ScalarCheck.Run(session, g, Arg("--assemblies"), referenceSet.Values, imageFile, catalog, registration, runtime, parityOptions, timings ?? new StageTimings());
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
        HashSet<string> compared = [];
        Dictionary<string, string> candidates = [];
        bool paired = false, filled = false;
        int Finish(Review? review, Action? publish = null)
        {
            if (submission != null && review != null) Console.Error.WriteLine(JsonSerializer.Serialize(review));
            List<Review> items = review == null ? [] : [review];
            if (review?.Reason != "compile")
                Reports.Triage(items, baseline.Findings.ToHashSet(), Arg("--baseline") != null, Arg("--write-baseline"), input, policy, Arg("--method") == null, e => e.Method == g.Key && compared.Contains(e.Code), verifyScope);
            cancellation.ThrowIfCancellationRequested();
            Dictionary<string, int>? rejections = values.ContainsKey("--stats") ? [] : null;
            if (rejections != null)
            {
                if (review != null) rejections[review.Reason == "compile" ? "compile_failed" : "open_obligation"] = 1;
                else if (fillStubs && !filled) rejections["not_filled"] = 1;
            }
            int? gate = Reports.SaveRecovery(report, new(1, input, policy, scope, 1, review == null ? 1 : 0, [.. items]),
                candidates, 0, 1, 1, 0, paired ? 1 : 0, paired && review != null ? 1 : 0, 0, compared, rejections, verifyScope, ledger);
            if (rejections != null)
                Console.WriteLine($"{(fillStubs ? "filled stubs" : "lifted bodies")}: {(rejections.Count == 0 ? 1 : 0)} (reverted 0)");
            if (review == null && gate is null or 0) publish?.Invoke();
            Console.WriteLine(
                $"checked 1; passed {(review == null ? 1 : 0)}; findings {items.Sum(i => i.Findings.Length)}"
            );
            if (gate != null && review?.Reason != "compile") return gate.Value;
            return items.All(i => i.Reason == "scope_trimmed") ? 0 : 2;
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
            bool stamp = verb is "lift" or "scaffold";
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
                    var saved = CSharpSyntaxTree.ParseText(current);
                    string bodyText = SourceHeader.WithoutHeader(current);
                    bool safeFill = fillStubs && !saved.GetRoot().ContainsDirectives && !saved.GetRoot().ContainsDiagnostics;
                    bool placeholder = bodyText == tree.ToString() || safeFill && SyntaxFactory.AreEquivalent(saved.GetRoot(), tree.GetRoot()) &&
                        saved.GetRoot().DescendantNodes().OfType<ThrowStatementSyntax>().Single() is { } statement &&
                        !statement.DescendantTrivia(statement.Span).Any(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia));
                    stamp = verb == "lift" && (!fillStubs || placeholder);
                    candidate = verb == "lift" && placeholder ? Managed.Replace(saved, g.Result, g.Value) : saved;
                    if (verb == "lift" && !placeholder && bodyText != lifted.ToString() && !(safeFill && SyntaxFactory.AreEquivalent(saved.GetRoot(), lifted.GetRoot())))
                    {
                        string ownership = Path.Combine(dir, "accepted-bodies.json");
                        string path = relative.Replace(Path.DirectorySeparatorChar, '/');
                        if (!File.Exists(ownership) || !ScalarDeclaration(saved, tree) ||
                            Reports.Load<Dictionary<string, string[]>>(ownership).GetValueOrDefault(path) is not [string hash] ||
                            BodyEdits.Hashes(saved, tree, null, []) is not [string body] || hash != body)
                            throw new InvalidDataException("Source edit conflict.");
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
            filled = fillStubs && stamp;
            if (stamp)
                candidate = SourceHeader.Stamp(candidate, g.Image, catalog.Types[0].Token, verb == "scaffold" ? "scaffold" : offlineTier1 ? "lift-t1" : "lift-t0");
            expectedDeclaration = compilation;
            compilation = compilation.ReplaceSyntaxTree(tree, candidate);
            text = candidate.ToString();
            using var stream = new MemoryStream();
            var emit = StageTimings.Emit(compilation, stream, timings);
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
        candidates[g.Image] = Reports.Hash(assembly);
        var (open, matched) = ScalarCheck.Compare(g, assembly, expectedDeclaration, imageFile, runtime, parityOptions,
            () => new Slice(imageFile, catalog, registration, runtime, parityOptions.VectorConsumers.ToHashSet(StringComparer.Ordinal)).Extract(g.Key)[0],
            compared, timings, verb is "lift" or "verify" or "apply", log: true, ledger: ledger);
        if (supplied) ClearApproval();
        paired = matched;
        provider?.Dispose();
        if (submission != null && open == null)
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

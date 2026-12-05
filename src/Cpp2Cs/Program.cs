using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

public static class Program
{
    static readonly Dictionary<string, string> Options = new()
    {
        ["inspect"] = "--assembly",
        ["scaffold"] = "--out --script-identity-map",
        ["slice"] = "--method",
        ["lift"] = "--out --method --tier --chat-client --model --cache --attempts --config --script-identity-map --include-debug --check-float-multiplicity",
        ["verify"] = "--out --method --assemblies --config --baseline --write-baseline --include-debug --check-float-multiplicity",
    };

    public static int Main(string[] args) => Execute(args, ChatProvider.Load);

    internal static int Execute(string[] args, Func<string, ChatProvider> loadProvider)
    {
        try
        {
            return Run(args, loadProvider);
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

    static int Run(string[] args, Func<string, ChatProvider> loadProvider)
    {
        if (args is ["--version"])
        {
            Console.WriteLine(typeof(Program).Assembly.GetName().Version!.ToString(3));
            return 0;
        }
        if (args is ["--help"])
        {
            Console.WriteLine(
                "cpp2cs inspect | scaffold | slice | lift | verify\nUse VERB --help for options."
            );
            return 0;
        }
        if (args.Length == 0 || !Options.TryGetValue(args[0], out var options))
            throw new InvalidDataException("Select a supported verb. Use --help.");
        string verb = args[0],
            grammar = "--binary --metadata --reference --dummy " + options;
        if (args is [_, "--help"])
        {
            string usage = verb switch
            {
                "inspect" => "[--assembly NAME]",
                "scaffold" => "--out DIR [--script-identity-map]",
                "slice" => "--method KEY",
                "lift" => "--out DIR [--method KEY] [--tier 0|1|2] [--chat-client openai|ASSEMBLY_PATH#FULL_TYPE] [--model ID] [--cache FILE] [--attempts 2|3] [--config FILE] [--script-identity-map] [--include-debug] [--check-float-multiplicity]",
                _ =>
                    "--out DIR [--method KEY] [--assemblies DIR] [--config FILE] [--baseline FILE] [--write-baseline FILE] [--include-debug] [--check-float-multiplicity]",
            };
            Console.WriteLine(
                $"cpp2cs {verb} --binary FILE --metadata FILE [--reference DIR] [--dummy DIR] {usage}"
            );
            return 0;
        }
        Dictionary<string, string> values = [];
        List<string> references = [],
            dummies = [];
        for (int n = 1; n < args.Length; n++)
        {
            string key = args[n];
            if (!grammar.Split(' ').Contains(key))
                throw new InvalidDataException($"Unsupported option: {key}.");
            string value = "true";
            if (key is not ("--script-identity-map" or "--include-debug" or "--check-float-multiplicity"))
            {
                if (++n == args.Length || args[n].StartsWith("--"))
                    throw new InvalidDataException($"Missing value for {key}.");
                value = args[n];
            }
            if (key is "--reference" or "--dummy")
                (key == "--dummy" ? dummies : references).AddRange(
                    Directory.GetFiles(value, "*.dll")
                );
            else if (!values.TryAdd(key, value))
                throw new InvalidDataException($"Duplicate option {key}.");
        }
        string? Arg(string key) => values.GetValueOrDefault(key);
        string Need(string key) => Arg(key) ?? throw new InvalidDataException($"Missing {key}.");
        string tier = Arg("--tier") ?? "0";
        if (tier is not ("0" or "1" or "2") || Arg("--attempts") is not (null or "2" or "3")) throw new InvalidDataException("Select tier 0, 1 or 2 and two or three attempts.");
        if (tier == "0" && new[] { "--attempts", "--chat-client", "--model", "--cache" }.Any(values.ContainsKey)) throw new InvalidDataException("Chat options require tier 1 or 2.");
        if (tier != "0" && string.IsNullOrWhiteSpace(Need("--model"))) throw new InvalidDataException("Select a model.");
        using var provider = tier == "0" ? null : loadProvider(Need("--chat-client"));
        var repair = provider == null ? null : new RepairSession(provider, Need("--model"), Arg("--cache") ?? Path.Combine(Need("--out"), "cache.sqlite"), int.Parse(Arg("--attempts") ?? "2"), int.Parse(tier));
        using var binary = new MappedFile(Need("--binary"));
        using var metadata = new MappedFile(Need("--metadata"));
        var imageFile = new PeImage(binary);
        var catalog = new Metadata(metadata);
        var registration = Registrations.Find(imageFile, catalog);
        var runtime = new RuntimeTypes(imageFile, catalog, registration);
        var g = verb is "inspect" or "slice" ? null : Native.ProvenScalar(imageFile, catalog, registration, runtime);
        bool batch = verb is not ("inspect" or "slice") && g == null;
        if (
            !batch && verb != "slice" && Arg("--method") is string method && method != g?.Key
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
            Console.Write(Slice.Render(imageFile, catalog, registration, runtime, Need("--method")));
            return 0;
        }
        var parityOptions = Reports.Policy(Arg("--config"), Arg("--include-debug") != null, Arg("--check-float-multiplicity") != null);
        if (parityOptions.ShimAssemblies.Except(catalog.Images.Select(i => i.Name), StringComparer.Ordinal).Any())
            throw new InvalidDataException("Select an exact target image name in shimAssemblies.");
        if (Arg("--write-baseline") is string destination)
            Reports.CheckBaselineDestination(destination, Need("--out"), Arg("--method"));
        if (batch)
        {
            var batchInput = new Input(Reports.Hash(binary.Bytes), Reports.Hash(metadata.Bytes), Reports.Digest(dependencies));
            return AssemblyRecovery.Run(verb, Need("--out"), Arg("--method"), Arg("--assemblies"), Arg("--script-identity-map") != null, parityOptions, Arg("--baseline"), Arg("--write-baseline"), batchInput, references, dummies, imageFile, catalog, registration, runtime, repair);
        }
        if (g == null)
        {
            Console.Write(Native.Inspect(imageFile, catalog, registration, runtime, Arg("--assembly")));
            return 0;
        }
        var tree = Managed.Declaration(g);
        string site = $"0x{g.Rva:X8}";
        Console.WriteLine(
            $"PE32+ AMD64 v{catalog.Version} {g.Key} RVA {site} registration unique; aliases 1"
        );
        string dir = Need("--out"),
            scope = Arg("--method") ?? "all",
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
        Report? prior = File.Exists(report) ? Reports.Load<Report>(report) : null;
        if (prior != null)
        {
            Reports.Validate(prior, input, g);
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
        int Finish(Review? review)
        {
            if (bodyFindings.Length != 0)
            {
                review ??= new(g.Key, "parity", 0, null, [], [], []);
                review = review with { Reason = "parity", Findings = [.. review.Findings.Concat(bodyFindings).DistinctBy(f => f.Fingerprint)] };
            }
            List<Review> items = review == null ? [] : [review];
            if (review?.Reason != "compile")
                Reports.Triage(items, baseline.Findings.ToHashSet(), Arg("--baseline") != null, Arg("--write-baseline"), input, policy, scope == "all", e => e.Method == g.Key && compared.Contains(e.Code));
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
            var compilation = Managed.Compile(g, tree, referenceSet.Values);
            var lifted = Managed.Replace(tree, g.Result, g.Value);
            var candidate = verb == "lift" ? lifted : tree;
            if (File.Exists(source))
            {
                if (verb == "verify")
                {
                    verifiedSource = File.ReadAllBytes(source);
                    using var sourceStream = new MemoryStream(verifiedSource);
                    candidate = CSharpSyntaxTree.ParseText(Microsoft.CodeAnalysis.Text.SourceText.From(sourceStream, System.Text.Encoding.UTF8));
                }
                else
                {
                    string current = File.ReadAllText(source);
                    if (verb == "scaffold") candidate = CSharpSyntaxTree.ParseText(current);
                    else if (current != tree.ToString() && current != lifted.ToString()) throw new InvalidDataException("Source edit conflict.");
                }
            }
            else if (verb == "verify")
                throw new InvalidDataException("Missing candidate source.");
            if (
                Directory.Exists(Path.Combine(dir, "src"))
                && Directory
                    .EnumerateFiles(Path.Combine(dir, "src"), "*.cs", SearchOption.AllDirectories)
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
            Directory.CreateDirectory(Path.GetDirectoryName(build)!);
            Workspace.WriteFile(build, assembly);
            if (verb != "verify" && (!File.Exists(source) || File.ReadAllText(source) != text))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                Workspace.WriteFile(source, System.Text.Encoding.UTF8.GetBytes(text));
            }
        }
        double? actual = Managed.Constant(assembly, g, out var obligation, out var declarationObligation);
        if (supplied)
            ClearApproval();
        if (verb is "lift" or "verify" && actual == null)
        {
            using var candidatePe = new PEReader(new MemoryStream(assembly));
            var candidateRef = Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(assembly);
            var reader = CSharpCompilation.Create("CandidateReader", references: (expectedDeclaration?.References ?? []).Append(candidateRef));
            var symbol = (Microsoft.CodeAnalysis.IAssemblySymbol)reader.GetAssemblyOrModuleSymbol(candidateRef)!;
            var member = symbol.GetTypeByMetadataName(runtime.Name(0))?.GetMembers(g.Name).OfType<Microsoft.CodeAnalysis.IMethodSymbol>().SingleOrDefault(m => m.IsStatic && m.Arity == 0 && DeclarationJoin.Matches(m, runtime.Signature(0)));
            if (member != null)
            {
                var contract = new Slice(imageFile, catalog, registration, runtime, parityOptions.VectorConsumers.ToHashSet(StringComparer.Ordinal)).Extract(g.Key)[0];
                bodyFindings = MethodParity.Compare(contract, imageFile.Base, candidatePe, member, null, parityOptions, null, (_, _) => false, code => compared.Add(code), signature => signature == runtime.Method(0));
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
        int status = Finish(open);
        if (status == 0 && (verb == "verify" || repair != null) && scope == "all" && !supplied)
            Workspace.Publish(dir, new Dictionary<string, byte[]> { [relative] = verifiedSource ?? System.Text.Encoding.UTF8.GetBytes(text), [g.Image] = assembly });
        return verb == "scaffold" ? 0 : status;
    }
}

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
        ["lift"] = "--out --method --tier --config",
        ["verify"] = "--out --method --assemblies --config --baseline --write-baseline",
    };

    public static int Main(string[] args)
    {
        try
        {
            return Run(args);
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

    static int Run(string[] args)
    {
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
                "lift" => "--out DIR [--method KEY] [--tier 0] [--config FILE]",
                _ =>
                    "--out DIR [--method KEY] [--assemblies DIR] [--config FILE] [--baseline FILE] [--write-baseline FILE]",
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
                throw new InvalidDataException($"Unsupported M1 option: {key}.");
            string value = "true";
            if (key != "--script-identity-map")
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
        using var binary = new MappedFile(Need("--binary"));
        using var metadata = new MappedFile(Need("--metadata"));
        var g = Native.Read(binary, metadata, new Amd64(), new Win64());
        if (
            Arg("--tier") is not (null or "0")
            || Arg("--method") is string method && method != g.Key
            || Arg("--assembly") is string image && image != g.Image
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
                if (identities.TryGetValue(name.FullName, out var prior) && prior != hash)
                    throw new InvalidDataException($"Conflicting {role} {name.Name}.");
                identities[name.FullName] = hash;
                if (name.Name != g.Image[..^4] && role == "reference")
                    referenceSet[name.FullName] = file;
                if (name.Name == g.Image[..^4] && role == "dummy")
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
        var tree = Managed.Declaration(g);
        string site = $"0x{g.Rva:X8}";
        Console.WriteLine(
            $"PE32+ AMD64 v27 {g.Key} RVA {site} registration unique; leaf extent 9; aliases 1"
        );
        string signature =
            $"{g.Image}!{(g.Namespace.Length == 0 ? "" : g.Namespace + ".")}{g.Type}::{g.Name}()->System.Double";
        if (verb == "inspect")
        {
            Console.WriteLine(signature);
            return 0;
        }
        string draft =
            $"{signature}\nblock {site}: return {Managed.Number(g.Value)}d;\nedges: return; calls: none; unknowns: none\n";
        if (verb == "slice")
        {
            if (Arg("--method") == null)
                throw new InvalidDataException("Missing --method.");
            Console.Write(draft);
            return 0;
        }
        string dir = Need("--out"),
            scope = Arg("--method") ?? "all",
            policy = Reports.Policy(Arg("--config"));
        var input = new Input(
            Reports.Hash(binary.Bytes),
            Reports.Hash(metadata.Bytes),
            Reports.Digest(dependencies)
        );
        string report = Path.Combine(dir, "needs-review.json"),
            verified = Path.Combine(dir, "verified"),
            relative = Path.Combine("src", g.Image, g.Type + ".cs"),
            source = Path.Combine(dir, relative),
            build = Path.Combine(dir, "build", g.Image);
        if (File.Exists(report))
        {
            var prior = Reports.Load<Report>(report);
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
        var baseline = Arg("--baseline") is string baselinePath
            ? Reports.Load<Baseline>(baselinePath)
            : new Baseline(1, input, policy, []);
        if (
            baseline.SchemaVersion != 1
            || baseline.Input != input
            || baseline.PolicyHash != policy
            || baseline.Findings.Any(e =>
                e == null
                || e.Method != g.Key
                || e.Code != "CONST_FLOAT_RETURN_MISMATCH"
                || !System.Text.RegularExpressions.Regex.IsMatch(e.Fingerprint, @"\A[a-f0-9]{64}\z")
            )
            || baseline.Findings.Distinct().Count() != baseline.Findings.Length
        )
            throw new InvalidDataException("Invalid baseline or input mismatch.");
        if (Arg("--write-baseline") != null && scope != "all")
            throw new InvalidDataException("Baseline creation requires all methods.");
        bool supplied = Arg("--assemblies") != null;
        if (!supplied && referenceSet.Count == 0)
            throw new InvalidDataException("Supply compiler references with --reference.");
        Directory.CreateDirectory(dir);
        if (Arg("--write-baseline") is string destination)
        {
            string path = Path.GetFullPath(destination);
            if (
                !Directory.Exists(Path.GetDirectoryName(path))
                || Directory.Exists(path)
                || Path.EndsInDirectorySeparator(path)
            )
                throw new InvalidDataException("Select a baseline file in an existing directory.");
            string relativePath = Path.GetRelativePath(verified, path);
            if (
                !Path.IsPathRooted(relativePath)
                && relativePath != ".."
                && !relativePath.StartsWith(
                    ".." + Path.DirectorySeparatorChar,
                    StringComparison.Ordinal
                )
            )
                throw new InvalidDataException(
                    "Select a baseline file outside the verified directory."
                );
        }
        int Finish(Review? review)
        {
            Reports.Save(
                report,
                new Report(
                    1,
                    input,
                    policy,
                    scope,
                    1,
                    review == null ? 1 : 0,
                    review == null ? [] : [review]
                )
            );
            Console.WriteLine(
                $"checked 1; passed {(review == null ? 1 : 0)}; findings {review?.Findings.Length ?? 0}"
            );
            return review == null ? 0 : 2;
        }
        byte[] assembly;
        string text = "";
        if (supplied)
        {
            assembly = File.ReadAllBytes(Path.Combine(Need("--assemblies"), g.Image));
        }
        else
        {
            var compilation = Managed.Compile(g, tree, referenceSet.Values);
            var lifted = Managed.Replace(tree, g.Value);
            var candidate = verb == "lift" ? lifted : tree;
            if (File.Exists(source))
            {
                string current = File.ReadAllText(source);
                if (verb == "verify" || verb == "scaffold")
                    candidate = CSharpSyntaxTree.ParseText(current);
                else if (current != tree.ToString() && current != lifted.ToString())
                    throw new InvalidDataException("Source edit conflict.");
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
            ClearApproval();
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
            Directory.CreateDirectory(Path.GetDirectoryName(build)!);
            Workspace.WriteFile(build, assembly);
            if (verb != "verify" && (!File.Exists(source) || File.ReadAllText(source) != text))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                Workspace.WriteFile(source, System.Text.Encoding.UTF8.GetBytes(text));
            }
        }
        if (Arg("--script-identity-map") != null)
            Reports.Save(
                Path.Combine(dir, "script-identity-map.json"),
                new { schemaVersion = 1, scripts = Array.Empty<object>() }
            );
        double? actual = Managed.Constant(assembly, g, out var obligation);
        if (supplied)
            ClearApproval();
        if (actual == null)
        {
            int result = Finish(new(g.Key, "unknown", 0, null, [], [], [obligation]));
            return verb == "scaffold" ? 0 : result;
        }
        Review? open = null;
        List<Entry> entries = [];
        if (BitConverter.DoubleToInt64Bits(actual.Value) != BitConverter.DoubleToInt64Bits(g.Value))
        {
            string code = "CONST_FLOAT_RETURN_MISMATCH",
                expected = Managed.Number(g.Value),
                found = Managed.Number(actual.Value),
                fingerprint = Reports.Digest(
                    new[] { g.Key, code, "return:System.Double", expected, found }
                );
            var entry = new Entry(g.Key, code, fingerprint);
            entries.Add(entry);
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
                        "HIGH",
                        site,
                        expected,
                        found,
                        fingerprint,
                        baseline.Findings.Contains(entry)
                    ),
                ],
                []
            );
        }
        if (Arg("--write-baseline") is string output)
            Reports.Save(output, new Baseline(1, input, policy, entries.ToArray()));
        if (Arg("--baseline") != null)
            Console.WriteLine(
                $"known {entries.Intersect(baseline.Findings).Count()}; new {entries.Except(baseline.Findings).Count()}; resolved {baseline.Findings.Except(entries).Count()}"
            );
        int status = Finish(open);
        if (status == 0 && verb == "verify" && scope == "all" && !supplied)
            Workspace.Publish(dir, relative, text, g.Image, assembly);
        return verb == "scaffold" ? 0 : status;
    }
}

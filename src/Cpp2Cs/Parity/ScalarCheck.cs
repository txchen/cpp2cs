using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class ScalarCheck
{
    public static int Run(CheckMethodCommand session, Getter g, string? supplied, IEnumerable<string> references,
        IBinaryImage imageFile, Metadata catalog, Registration registration, RuntimeTypes runtime, ParityOptions parityOptions, StageTimings timings)
    {
        var slices = new Slice(imageFile, catalog, registration, runtime, parityOptions.VectorConsumers.ToHashSet(StringComparer.Ordinal));
        var contract = new Lazy<MethodContract>(() => slices.Extract(g.Key)[0]);
        var tree = Managed.Declaration(g);
        var declaration = Managed.Compile(g, tree, references, session.References);
        var expected = new Lazy<byte[]?>(() => Managed.EmitDeclaration(declaration, timings));
        string folder = SourcePaths.Escape(g.Image);
        var projects = new Dictionary<string, CheckProject>();
        byte[]? suppliedBytes = supplied == null ? null : File.ReadAllBytes(Path.Combine(supplied, g.Image));
        if (supplied == null)
        {
            if (!declaration.References.Any()) throw new InvalidDataException("Supply compiler references with --reference.");
            projects.Add(folder, CheckProject.Create(declaration.RemoveAllSyntaxTrees(), [folder + "/" + SourcePaths.Escape(g.Type) + ".cs"], singleFile: true));
        }
        return session.Run(projects, slices, imageFile.Base, timings, (keys, sources) =>
        {
            if (keys.Length != 1 || keys[0] != g.Key) throw new InvalidDataException("Unknown method key.");
            var coverage = new MethodCoverage(g.Key, false, true, false, false, false);
            var bytes = suppliedBytes;
            if (bytes == null)
            {
                var candidate = sources.Projects[folder].Compilation;
                var edit = AssemblyEdits.Emit(candidate, candidate.SyntaxTrees, timings: timings);
                if (edit.Diagnostics != null) return new([coverage], 0, [], edit.Diagnostics);
                bytes = edit.Bytes;
            }
            var (open, paired) = Compare(g, bytes, declaration.References.Any() ? declaration : null, imageFile, runtime, parityOptions,
                () => contract.Value, [], timings, checkBody: true, log: false, expected, session.Ledger);
            return new([coverage with { Paired = paired }], open == null ? 1 : 0, open == null ? [] : [open], []);
        });
    }

    public static (Review? Open, bool Paired) Compare(Getter g, byte[] assembly, CSharpCompilation? expectedDeclaration,
        IBinaryImage imageFile, RuntimeTypes runtime, ParityOptions parityOptions, Func<MethodContract> extract,
        HashSet<string> compared, StageTimings? timings, bool checkBody, bool log, Lazy<byte[]?>? expectedImage = null, LedgerAudit? ledger = null)
    {
        using var timing = timings?.Measure(TimingStage.Parity);
        double? actual = Managed.Constant(assembly, g, out var obligation, out var declarationObligation, out var handle);
        bool paired = actual != null;
        Finding[] bodyFindings = [];
        if (checkBody && actual == null)
        {
            using var candidatePe = new PEReader(new MemoryStream(assembly));
            var candidateRef = Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(assembly);
            var reader = CSharpCompilation.Create("CandidateReader", references: (expectedDeclaration?.References ?? []).Append(candidateRef));
            var symbol = (Microsoft.CodeAnalysis.IAssemblySymbol)reader.GetAssemblyOrModuleSymbol(candidateRef)!;
            var member = symbol.GetTypeByMetadataName(runtime.Name(0))?.GetMembers(g.Name).OfType<Microsoft.CodeAnalysis.IMethodSymbol>().SingleOrDefault(m => m.IsStatic && m.Arity == 0 && DeclarationJoin.Matches(m, runtime.OpenSignature(0)));
            if (member != null)
            {
                paired = true;
                if (ledger != null) handle = MetadataTokens.MethodDefinitionHandle(member.MetadataToken & 0xffffff);
                MethodContract contract;
                using (timings?.Measure(TimingStage.Native)) contract = extract();
                bodyFindings = MethodParity.Compare(contract, imageFile.Base, candidatePe, member, null, parityOptions, null, (_, _) => false, code => compared.Add(code), signature => signature == runtime.Method(0), sameVirtualSlot: runtime.SameVirtualSlot, isDevirtualized: runtime.IsDevirtualizedCall, abi: Abi.For(imageFile.Format));
                if (parityOptions.Downgrade(runtime.Method(0), g.Name, false))
                    bodyFindings = [.. bodyFindings.Select(f => f with { Severity = "LOW" })];
            }
        }
        double expectedValue = g.Value;
        bool mismatch = actual.HasValue && BitConverter.DoubleToInt64Bits(actual.Value) != BitConverter.DoubleToInt64Bits(expectedValue);
        if (ledger != null && paired)
        {
            ledger.Scanned(g.Key, runtime.Name(0), g.Name);
            if (bodyFindings.Length != 0 || mismatch)
            {
                using var pe = new PEReader(new MemoryStream(assembly));
                ledger.Subject(g.Key, runtime.OpenMethod(0), CandidateIlHash.Compute(pe, MetadataTokens.GetToken(handle)));
            }
        }
        if (declarationObligation == null && actual != null && (expectedDeclaration == null || !Managed.SameGlobals(expectedImage == null ? Managed.EmitDeclaration(expectedDeclaration, timings) : expectedImage.Value, assembly)))
        {
            declarationObligation = expectedDeclaration == null
                ? "Supply compiler references to check the assembly and module declarations."
                : "Match the original assembly and module declarations.";
        }
        if (actual == null)
        {
            var review = new Review(g.Key, bodyFindings.Length == 0 ? "unknown" : "parity", 0, null, [],
                [.. bodyFindings.DistinctBy(f => f.Fingerprint)], declarationObligation == null ? [obligation] : [obligation, declarationObligation]);
            return (review, paired);
        }
        compared.Add("EXTRA_CRITICAL_CALL");
        compared.Add(ScalarParity.Code(g.Result));
        Review? open = null;
        if (mismatch)
        {
            string code = ScalarParity.Code(g.Result),
                expected = Managed.Number(expectedValue),
                found = Managed.Number(actual.Value),
                fingerprint = Reports.Fingerprint(
                    new[] { g.Key, code, g.Result, expected, found }
                );
            if (log) Console.Error.WriteLine($"{code}: expected {expected}; actual {found}");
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
                        $"0x{g.Rva:X8}",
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
        return (open, paired);
    }
}

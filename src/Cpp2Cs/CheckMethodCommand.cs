using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cpp2Cs;

readonly record struct MethodCoverage(string Method, bool Paired,
    [property: JsonPropertyName("direct_entry")] bool DirectEntry,
    [property: JsonPropertyName("generic_only_or_shared")] bool GenericOnlyOrShared,
    [property: JsonPropertyName("opaque_or_incomplete")] bool OpaqueOrIncomplete,
    [property: JsonPropertyName("declaration_only")] bool DeclarationOnly);

sealed record CheckOutcome(MethodCoverage[] Coverage, int Passed, Review[] Items, string[] Diagnostics);

sealed record CheckMethodCommand(string? Root, string? Method, Dictionary<string, byte[]> References, LedgerAudit? Ledger = null)
{
    sealed record CheckFinding(string Method, string Code, string Severity, string Message, string? Site, string Fingerprint,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LedgerStatus,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CandidateIlHash);

    sealed record CheckReply(JsonElement? Id, bool Ok, string Snapshot, string Policy, bool Compiled, IEnumerable<string> Diagnostics,
        bool ParityClean, bool Verified, MethodCoverage[] Coverage, IEnumerable<CheckFinding> Findings, object Obligations, object Timings,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Ledger);

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public int Run(Dictionary<string, CheckProject> projects, Slice slices, ulong imageBase, StageTimings timings,
        Func<string[], CheckSources, CheckOutcome> check)
    {
        var sources = new CheckSources(Root ?? "", projects.ToImmutableDictionary());
        if (Root != null) sources = sources.Update(null, null, reload: true);
        string snapshot = Guid.NewGuid().ToString("N");
        int Process(string line)
        {
            long start = Stopwatch.GetTimestamp();
            var before = timings.Elapsed();
            object Times()
            {
                var after = timings.Elapsed();
                return new { compileMs = Math.Round(after.Compile - before.Compile, 3), parityMs = Math.Round(after.Parity - before.Parity, 3),
                    totalMs = Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 3) };
            }
            JsonElement? id = null;
            string? op = null;
            string response;
            int status = 0;
            try
            {
                var request = JsonElement.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (request.TryGetProperty("id", out var value))
                {
                    if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
                        throw new InvalidDataException("Use a string or number for id.");
                    if (value.ValueKind == JsonValueKind.String) _ = value.GetString();
                    id = value;
                }
                string? Field(string name) => request.TryGetProperty(name, out var field)
                    ? field.GetString() ?? throw new InvalidDataException($"Supply a string for {name}.") : null;
                string[]? List(string name)
                {
                    if (!request.TryGetProperty(name, out var field)) return null;
                    var list = field.EnumerateArray().Select(e => e.GetString()).OfType<string>().ToArray();
                    if (list.Length == 0 || list.Length != field.GetArrayLength() || list.Any(string.IsNullOrWhiteSpace))
                        throw new InvalidDataException($"Supply a nonempty list of strings for {name}.");
                    return list;
                }
                op = Field("op");
                string[] allowed = op switch
                {
                    "check" => ["method", "methods", "files", "paths"],
                    "slice" => ["method"],
                    "reload" => ["paths"],
                    "quit" => [],
                    _ => throw new InvalidDataException("Use check, reload, slice or quit.")
                };
                foreach (var property in request.EnumerateObject())
                    if (property.Name is not ("op" or "id" or "snapshot") && !allowed.Contains(property.Name))
                        throw new InvalidDataException($"Unknown field: {property.Name}.");
                if (Field("snapshot") is string expected && expected != snapshot) throw new InvalidDataException("Stale snapshot.");
                if (op == "quit")
                {
                    response = JsonSerializer.Serialize(new { id, ok = true, snapshot });
                    status = -1;
                }
                else if (op == "reload")
                {
                    sources = sources.Update(null, List("paths"), reload: true);
                    snapshot = Guid.NewGuid().ToString("N");
                    response = JsonSerializer.Serialize(new { id, ok = true, snapshot });
                }
                else if (op == "slice")
                {
                    string key = Field("method") ?? throw new InvalidDataException("Supply method.");
                    var slice = SliceCommand.Render(slices, imageBase, key, true, true, true, timings);
                    response = JsonSerializer.Serialize(new { id, ok = true, snapshot, slice });
                }
                else
                {
                    string[] keys = (Field("method"), List("methods")) switch
                    {
                        (string key, null) => [key],
                        (null, string[] many) => many.Distinct(StringComparer.Ordinal).ToArray(),
                        _ => throw new InvalidDataException("Supply method or methods.")
                    };
                    Dictionary<string, string>? files = null;
                    if (request.TryGetProperty("files", out var map))
                        files = map.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? throw new InvalidDataException("Supply full source text."));
                    Ledger?.Reset();
                    var result = check(keys, sources.Update(files, List("paths"), reload: false));
                    if (result.Diagnostics.Length != 0 && result.Items.Length == 0) Ledger?.Reset();
                    var audit = Ledger?.Reconcile(result.Items);
                    var obligations = result.Items.SelectMany(i => i.Unresolved.Select(message => new { i.Method, message }));
                    bool compiled = result.Diagnostics.Length == 0;
                    bool parityClean = compiled && result.Items.All(i => i.Findings.All(f => f.Severity != "HIGH"));
                    bool verified = compiled && result.Items.Length == 0 && result.Passed == result.Coverage.Length && result.Passed != 0;
                    status = verified ? 0 : 2;
                    var findings = result.Items.SelectMany(i => i.Findings.Select(f => new CheckFinding(i.Method, f.Code, f.Severity,
                        $"Expected {f.Expected}; actual {f.Actual}.", f.Site, f.Fingerprint, f.LedgerStatus, f.CandidateIlHash)));
                    object? summary = null;
                    if (audit != null)
                    {
                        int gate = Ledger!.Save(audit);
                        status = compiled ? gate : 2;
                        summary = new { audit.Counts, exitCode = status };
                    }
                    response = JsonSerializer.Serialize(new CheckReply(id, true, snapshot, ParityOptions.PolicyVersion, compiled,
                        result.Diagnostics.Take(20), parityClean, verified, result.Coverage, findings, obligations, Times(), summary), Json);
                }
            }
            catch (Exception ex)
            {
                response = op == "check"
                    ? JsonSerializer.Serialize(new { id, ok = false, snapshot, error = ex.Message, compiled = false, diagnostics = Array.Empty<string>(),
                        parityClean = false, verified = false, coverage = Array.Empty<string>(), findings = Array.Empty<string>(), obligations = Array.Empty<string>(), timings = Times() })
                    : JsonSerializer.Serialize(new { id, ok = false, snapshot, error = ex.Message });
                status = 1;
            }
            Console.WriteLine(response);
            Console.Out.Flush();
            return status;
        }
        if (Method != null) return Process(JsonSerializer.Serialize(new { op = "check", method = Method }));
        int exit = 0;
        while (Console.ReadLine() is string line)
        {
            int status = Process(line);
            if (status == -1) break;
            if (Ledger != null && status != 0) exit = status;
        }
        return exit;
    }
}

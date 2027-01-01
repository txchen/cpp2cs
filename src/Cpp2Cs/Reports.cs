using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace Cpp2Cs;

record Input(string BinarySha256, string MetadataSha256, string ReferencesSha256);

record Finding(
    string Code,
    string Severity,
    string? Site,
    string Expected,
    string Actual,
    string Fingerprint,
    bool Baselined
)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LedgerStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CandidateIlHash { get; init; }
}

record TrimmedFindings(ScopeTrim Rule, Finding[] Findings);

record Review(
    string Method,
    string Reason,
    int Attempts,
    string? Draft,
    string[] Diagnostics,
    Finding[] Findings,
    string[] Unresolved
)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrimmedFindings? ScopeTrimmed { get; init; }
}

record Report(
    int SchemaVersion,
    Input Input,
    string PolicyHash,
    string Scope,
    int Checked,
    int Passed,
    Review[] Items
)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? MetadataImages { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScopeTrimsSha256 { get; init; }
    public Dictionary<string, string>? CandidateAssemblies { get; init; }
    public Dictionary<string, int>? Coverage { get; init; }
    public Dictionary<string, int>? RuleComparisons { get; init; }
    public Dictionary<string, int>? LiftRejections { get; init; }
}

record Entry(string Method, string Code, string Fingerprint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

record Baseline(int SchemaVersion, Input Input, string PolicyHash, Entry[] Findings);

static class Reports
{
    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
    };

    public static string Hash(ReadOnlySpan<byte> data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    public static string Digest(object value) =>
        Hash(JsonSerializer.SerializeToUtf8Bytes(value, Options));

    public static string Fingerprint(string[] facts)
    {
        string Normalize(string value)
        {
            value = Regex.Replace(value, @"(?<=>b__)\d+(?:_\d+)?|(?<=DisplayClass)\d+_\d+|(?<=>d__)\d+|(?<=\|)\d+_\d+(?=\()", "#");
            value = Regex.Replace(value, @"\b(IL_)[0-9a-fA-F]{4,8}\b|\b(RVA\s+0x|result:)[a-fA-F0-9]+\b|\b(call:)\d+\b", "$1$2$3#");
            string temp = Regex.Escape(Path.GetTempPath());
            return Regex.Replace(value, "(?:" + temp + """|(?:/private)?/tmp/|/var/tmp/|[A-Za-z]:\\[^\s"<>]*?\\Temp\\)[^\s"<>]+""", "<temp>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        return Digest(facts.Select(Normalize).ToArray());
    }

    public static string Scope(IEnumerable<string> images, string? method, IEnumerable<string>? types = null, IEnumerable<string>? typePrefixes = null)
    {
        string names = string.Join(",", images.Order(StringComparer.Ordinal).Select(Uri.EscapeDataString));
        List<string> typeParts = [];
        if (types != null)
        {
            string escaped = string.Join(",", types.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(Uri.EscapeDataString));
            if (escaped.Length != 0) typeParts.Add("types:" + escaped);
        }
        if (typePrefixes != null)
        {
            string escaped = string.Join(",", typePrefixes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(Uri.EscapeDataString));
            if (escaped.Length != 0) typeParts.Add("type-prefixes:" + escaped);
        }
        string typeSuffix = string.Join(";", typeParts);
        if (names.Length == 0) return method ?? (typeSuffix.Length != 0 ? typeSuffix : "all");
        if (method != null) return "assemblies:" + names + ";method:" + method;
        return typeSuffix.Length != 0 ? "assemblies:" + names + ";" + typeSuffix : "assemblies:" + names;
    }

    public static bool TryParseTypeScope(string scope, out string[] types, out string[] typePrefixes)
    {
        types = [];
        typePrefixes = [];
        if (string.IsNullOrEmpty(scope)) return false;
        List<string> exact = [];
        List<string> prefixes = [];
        bool any = false;
        foreach (string part in scope.Split(';'))
        {
            if (part.StartsWith("types:", StringComparison.Ordinal))
            {
                string rest = part[6..];
                if (rest.Length == 0) return false;
                foreach (string item in rest.Split(','))
                {
                    if (item.Length == 0) return false;
                    exact.Add(Uri.UnescapeDataString(item));
                }
                any = true;
            }
            else if (part.StartsWith("type-prefixes:", StringComparison.Ordinal))
            {
                string rest = part[14..];
                if (rest.Length == 0) return false;
                foreach (string item in rest.Split(','))
                {
                    if (item.Length == 0) return false;
                    prefixes.Add(Uri.UnescapeDataString(item));
                }
                any = true;
            }
            else return false;
        }
        if (!any) return false;
        types = [.. exact];
        typePrefixes = [.. prefixes];
        return true;
    }

    public static Report MethodScope(Report report, string assemblyScope)
    {
        if (assemblyScope == "all" && !report.Scope.StartsWith("assemblies:", StringComparison.Ordinal)) return report;
        if (report.Scope == assemblyScope) return report with { Scope = "all" };
        string prefix = assemblyScope + ";method:";
        if (report.Scope.StartsWith(prefix, StringComparison.Ordinal)) return report with { Scope = report.Scope[prefix.Length..] };
        string typePrefix = assemblyScope + ";";
        if (report.Scope.StartsWith(typePrefix, StringComparison.Ordinal) && TryParseTypeScope(report.Scope[typePrefix.Length..], out _, out _))
            return report with { Scope = report.Scope[typePrefix.Length..] };
        throw new InvalidDataException("Use the same assembly set for this workspace.");
    }

    public static T Load<T>(string path) => Load<T>(File.ReadAllBytes(path));

    public static T Load<T>(ReadOnlySpan<byte> data) =>
        JsonSerializer.Deserialize<T>(data, Options)
        ?? throw new InvalidDataException("Expected a JSON object.");

    public static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, Options));

    public static void Save(string path, object value) =>
        Workspace.WriteFile(path, JsonSerializer.SerializeToUtf8Bytes(value, Options));

    public static int? SaveRecovery(string path, Report report, Dictionary<string, string> candidates,
        int declarations, int available, int direct, int generic, int paired, int partial, int incomplete,
        IEnumerable<string> checks, Dictionary<string, int>? rejections, VerifyScope? scope = null, LedgerAudit? ledger = null)
    {
        var audit = ledger?.Reconcile(report.Items, scope);
        var coverage = new Dictionary<string, int>
        {
            ["selected"] = report.Checked, ["declaration_only"] = declarations,
            ["native_body_available"] = available, ["direct_entry"] = direct,
            ["generic_only_or_shared"] = generic, ["paired"] = paired, ["partially_compared"] = partial,
            ["proven"] = report.Passed, ["unpaired"] = report.Checked - paired,
            ["opaque_or_incomplete"] = incomplete, ["unresolved"] = report.Checked - report.Passed
        };
        if (scope?.Rules != null)
            coverage["scope_trimmed"] = report.Items.Sum(i => i.ScopeTrimmed?.Findings.Length ?? 0);
        var rules = checks.CountBy(code => code).ToDictionary();
        foreach (string code in ParityCatalog.Rules.Keys) rules.TryAdd(code, 0);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(report with
        {
            MetadataImages = scope?.MetadataImages, ScopeTrimsSha256 = scope?.ScopeTrimsSha256,
            CandidateAssemblies = candidates, Coverage = coverage,
            RuleComparisons = rules.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(), LiftRejections = rejections
        }, Options);
        Workspace.WriteFile(path, bytes);
        Console.WriteLine("coverage: " + string.Join("; ", coverage.Select(p => $"{p.Key} {p.Value}")) +
            $"; rules without recorded comparisons {rules.Count(p => p.Value == 0)}");
        if (rejections != null) Console.WriteLine("lift rejections: " + (rejections.Count == 0 ? "none" :
            string.Join("; ", rejections.Select(p => $"{p.Key} {p.Value}"))));
        return audit == null ? null : ledger!.Save(audit, Hash(bytes));
    }

    public static void Invalidate(string path, Report prior, IEnumerable<string> methods)
    {
        if (prior.Passed == 0) return;
        var pending = methods.Except(prior.Items.Select(i => i.Method))
            .Select(key => new Review(key, "unknown", 0, null, [], [], ["Check the current source."]));
        Save(path, prior with { Passed = 0, Coverage = null, CandidateAssemblies = null, RuleComparisons = null, LiftRejections = null, Items = prior.Items.Concat(pending).OrderBy(i => i.Method, StringComparer.Ordinal).ToArray() });
    }

    public static void Validate(Report prior, Input input, Getter getter) => Validate(prior, input, new HashSet<string> { getter.Key }, new HashSet<string>());

    public static void Validate(Report prior, Input input, IReadOnlySet<string> methods, IReadOnlySet<string> types, IReadOnlySet<string>? family = null, IReadOnlySet<string>? declaringTypes = null)
    {
        bool HashText(string? value) =>
            value is { Length: 64 }
            && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
        bool isTypeScope = TryParseTypeScope(prior.Scope, out _, out _) && family != null;
        if (
            prior.SchemaVersion != 1
            || prior.Input.BinarySha256 != input.BinarySha256
            || prior.Input.MetadataSha256 != input.MetadataSha256
            || !HashText(prior.Input.ReferencesSha256)
            || !HashText(prior.PolicyHash)
            || prior.ScopeTrimsSha256 != null && !HashText(prior.ScopeTrimsSha256)
            || prior.Scope != "all" && !methods.Contains(prior.Scope) && !isTypeScope
            || prior.Checked != (prior.Scope == "all" ? methods.Count : family?.Count ?? 1)
            || prior.Passed < 0 || prior.Passed > prior.Checked
            || prior.Items.DistinctBy(i => i?.Method).Count() != prior.Items.Length
            || prior.Items.Count(i => i != null && methods.Contains(i.Method)) != prior.Checked - prior.Passed
        )
            throw new InvalidDataException("Invalid workspace report or changed input.");
        foreach (var item in prior.Items)
        {
            if (
                item == null
                || !methods.Contains(item.Method) && !types.Contains(item.Method)
                || prior.Scope != "all" && !(family?.Contains(item.Method) ?? (item.Method == prior.Scope)) && declaringTypes?.Contains(item.Method) != true
                || item.Reason is not ("draft" or "unknown" or "unpaired" or "compile" or "parity" or "scope_trimmed")
                || item.ScopeTrimmed != null && (prior.ScopeTrimsSha256 == null || item.ScopeTrimmed.Findings.Length == 0 || item.Findings.Length != 0)
                || item.Reason == "scope_trimmed" && (item.ScopeTrimmed == null || item.Diagnostics.Length != 0 || item.Unresolved.Length != 0)
                || item.Attempts is < 0 or > 3
                || item.Diagnostics.Any(v => v == null)
                || item.Unresolved.Any(v => v == null)
                || item.Draft != null
                    && (Path.IsPathRooted(item.Draft) || item.Draft.Split('/', '\\').Contains(".."))
            )
                throw new InvalidDataException("Invalid review entry.");
            foreach (var finding in item.Findings.Concat(item.ScopeTrimmed?.Findings ?? []))
                if (
                    finding == null
                    || finding.Code == null || !ParityCatalog.Rules.TryGetValue(finding.Code, out var rule) || !rule.Allows(finding.Severity)
                    || !HashText(finding.Fingerprint)
                    || finding.Site != null
                        && !System.Text.RegularExpressions.Regex.IsMatch(
                            finding.Site,
                            "\\A0x[0-9A-F]{8}\\z"
                        )
                )
                    throw new InvalidDataException("Invalid finding.");
        }
    }

    public static void Triage(List<Review> items, HashSet<Entry> known, bool showCounts, string? baselineOutput, Input input, string policy, bool complete, Func<Entry, bool> compared, VerifyScope? scope = null)
    {
        var reasons = known.ToDictionary(e => e with { Reason = null }, e => e.Reason);
        HashSet<Entry> current = [];
        for (int i = 0; i < items.Count; i++)
        {
            var review = items[i];
            Finding[] findings = [.. review.Findings.Select(f =>
            {
                var entry = new Entry(review.Method, f.Code, f.Fingerprint);
                current.Add(entry);
                return f with { Baselined = reasons.ContainsKey(entry) };
            })];
            if (findings.Length != 0 && scope?.Rules?.GetValueOrDefault(review.Method) is { } rule)
                items[i] = review with
                {
                    Reason = review is { Reason: "parity", Diagnostics.Length: 0, Unresolved.Length: 0 } ? "scope_trimmed" : review.Reason,
                    Findings = [], ScopeTrimmed = new(rule, findings)
                };
            else items[i] = review with { Findings = findings };
        }
        if (scope?.Rules is { } rules)
        {
            current.RemoveWhere(e => rules.ContainsKey(e.Method));
            foreach (var entry in reasons.Keys.Where(e => rules.ContainsKey(e.Method))) reasons.Remove(entry);
        }
        if (showCounts)
            Console.WriteLine($"known {current.Intersect(reasons.Keys).Count()}; new {current.Except(reasons.Keys).Count()}; resolved {reasons.Keys.Except(current).Count(compared)}");
        if (baselineOutput != null && complete && items.All(r => r.Reason == "parity" && r.Unresolved.Length == 0))
            Reports.Save(baselineOutput, new Baseline(1, input, policy, [.. current.OrderBy(e => e.Method, StringComparer.Ordinal)
                .ThenBy(e => e.Code, StringComparer.Ordinal).ThenBy(e => e.Fingerprint, StringComparer.Ordinal)
                .Select(e => e with { Reason = reasons.GetValueOrDefault(e) })]));
    }

    public static Baseline BaselineFor(string? path, Input input, string policy, Func<string, bool> subject)
    {
        if (path == null) return new(1, input, policy, []);
        var baseline = Load<Baseline>(path);
        if (baseline.SchemaVersion != 1 || baseline.Input != input || baseline.PolicyHash != policy ||
            baseline.Findings.Any(e => e == null || !subject(e.Method) || !ParityCatalog.Rules.ContainsKey(e.Code) ||
                !System.Text.RegularExpressions.Regex.IsMatch(e.Fingerprint, @"\A[a-f0-9]{64}\z") || e.Reason != null && string.IsNullOrWhiteSpace(e.Reason)) ||
            baseline.Findings.DistinctBy(e => e.Fingerprint).Count() != baseline.Findings.Length)
            throw new InvalidDataException("Invalid baseline or input mismatch.");
        return baseline;
    }

    public static void CheckBaselineDestination(string destination, string dir, string? method, bool scopedTypes = false)
    {
        if (method != null || scopedTypes) throw new InvalidDataException("Baseline creation requires all methods.");
        CheckDestination(destination, dir, "baseline");
    }

    public static string CheckDestination(string destination, string dir, string kind)
    {
        string path = Path.GetFullPath(destination);
        if (
            !Directory.Exists(Path.GetDirectoryName(path))
            || Directory.Exists(path)
            || Path.EndsInDirectorySeparator(path)
        )
            throw new InvalidDataException($"Select a {kind} file in an existing directory.");
        static bool Reserved(string workspace, string file)
        {
            string first = Path.GetRelativePath(workspace, file).Split(Path.DirectorySeparatorChar)[0];
            return new[] { "verified", "build", "src", "drafts", "needs-review.json", LedgerReport.FileName, "script-identity-map.json", "accepted-bodies.json", "cache.sqlite" }.Contains(first, StringComparer.OrdinalIgnoreCase);
        }
        string workspace = CanonicalPath(dir);
        string file = Path.Combine(CanonicalPath(Path.GetDirectoryName(path)!), Path.GetFileName(path));
        string target = CanonicalPath(file);
        if (Reserved(dir, path) || Reserved(workspace, file) || Reserved(workspace, target) ||
            target.Equals(CanonicalPath(Path.Combine(workspace, LedgerReport.FileName)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Select a {kind} file outside workspace outputs.");
        return target;
    }

    static string CanonicalPath(string path, int links = 0)
    {
        string full = Path.GetFullPath(path), resolved = Path.GetPathRoot(full)!;
        foreach (string part in full[resolved.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            string next = Path.Combine(resolved, part);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (info.LinkTarget is not string link)
            {
                resolved = next;
                continue;
            }
            if (links >= 40) throw new InvalidDataException("Too many links in the file path.");
            resolved = CanonicalPath(Path.GetFullPath(link, resolved), links + 1);
        }
        return resolved;
    }

    public static ParityOptions Policy(string? path, bool includeDebug = false, bool checkFloatMultiplicity = false, bool extraGameCalls = false)
    {
        var config = path == null ? new JsonObject { ["schemaVersion"] = 1 } : Load<JsonObject>(path);
        if (config["schemaVersion"]?.GetValue<int>() != 1) throw new InvalidDataException("Unsupported parity config version.");
        foreach (var (key, value) in config)
        {
            bool supported = key switch
            {
                "schemaVersion" => true,
                "includeDebug" or "checkFloatMultiplicity" or "extraGameCalls" => value is JsonValue flag && flag.TryGetValue<bool>(out _),
                "criticalCalls" or "debugMethods" or "logCalls" or "shimAssemblies" or "stringCalls" or "vectorConsumers" => value is JsonArray items && items.All(item => item is JsonValue text && text.TryGetValue<string>(out var name) && (key == "shimAssemblies" ? ManagedSelector.Image(name) : ManagedSelector.Method(name))),
                _ => false
            };
            if (!supported) throw new InvalidDataException($"Unsupported parity option: {key}.");
        }
        string[] Names(string key) => config[key] is JsonArray items ? [.. items.Select(item => item!.GetValue<string>()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)] : [];
        return new(includeDebug || config["includeDebug"]?.GetValue<bool>() == true, checkFloatMultiplicity || config["checkFloatMultiplicity"]?.GetValue<bool>() == true, Names("debugMethods"), Names("criticalCalls"), Names("logCalls"), Names("stringCalls"), Names("shimAssemblies"), Names("vectorConsumers"), extraGameCalls || config["extraGameCalls"]?.GetValue<bool>() == true);
    }
}

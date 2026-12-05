using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
);

record Review(
    string Method,
    string Reason,
    int Attempts,
    string? Draft,
    string[] Diagnostics,
    Finding[] Findings,
    string[] Unresolved
);

record Report(
    int SchemaVersion,
    Input Input,
    string PolicyHash,
    string Scope,
    int Checked,
    int Passed,
    Review[] Items
);

record Entry(string Method, string Code, string Fingerprint);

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

    public static T Load<T>(string path) =>
        JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Options)
        ?? throw new InvalidDataException("Expected a JSON object.");

    public static void Save(string path, object value) =>
        Workspace.WriteFile(path, JsonSerializer.SerializeToUtf8Bytes(value, Options));

    public static void Validate(Report prior, Input input, Getter getter)
    {
        bool HashText(string? value) =>
            value is { Length: 64 }
            && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
        if (
            prior.SchemaVersion != 1
            || prior.Input.BinarySha256 != input.BinarySha256
            || prior.Input.MetadataSha256 != input.MetadataSha256
            || !HashText(prior.Input.ReferencesSha256)
            || !HashText(prior.PolicyHash)
            || prior.Scope != "all" && prior.Scope != getter.Key
            || prior.Checked != 1
            || prior.Passed is not (0 or 1)
            || prior.Items.Length != 1 - prior.Passed
        )
            throw new InvalidDataException("Invalid workspace report or changed input.");
        foreach (var item in prior.Items)
        {
            if (
                item == null
                || item.Method != getter.Key
                || item.Reason is not ("draft" or "unknown" or "unpaired" or "compile" or "parity")
                || item.Attempts is < 0 or > 3
                || item.Diagnostics.Any(v => v == null)
                || item.Unresolved.Any(v => v == null)
                || item.Draft != null
                    && (Path.IsPathRooted(item.Draft) || item.Draft.Split('/', '\\').Contains(".."))
            )
                throw new InvalidDataException("Invalid review entry.");
            foreach (var finding in item.Findings)
                if (
                    finding == null
                    || finding.Code != "CONST_FLOAT_RETURN_MISMATCH"
                    || finding.Severity is not ("HIGH" or "MEDIUM" or "LOW")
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

    public static string Policy(string? path)
    {
        if (path != null)
        {
            var config = Load<JsonObject>(path);
            if (config["schemaVersion"]?.GetValue<int>() != 1)
                throw new InvalidDataException("Unsupported parity config version.");
            foreach (var (key, value) in config)
            {
                bool supported = key switch
                {
                    "schemaVersion" => true,
                    "includeDebug" or "checkFloatMultiplicity" => value is JsonValue flag
                        && flag.TryGetValue<bool>(out var enabled)
                        && !enabled,
                    "criticalCalls"
                    or "debugMethods"
                    or "logCalls"
                    or "shimAssemblies"
                    or "stringCalls"
                    or "vectorConsumers" => value is JsonArray { Count: 0 },
                    _ => false,
                };
                if (!supported)
                    throw new InvalidDataException($"Unsupported M1 parity option: {key}.");
            }
        }
        return Digest(new[] { "cpp2cs.m1.2" });
    }
}

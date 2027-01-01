using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Cpp2Cs;

sealed record LedgerEntry(string Token, string Method, string Severity, string Rule, string Fingerprint,
    string CandidateIlHash, string Status, string Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? ReviewedAt = null)
{
    internal (string, string) Key => (Token, Fingerprint);

    internal string Bucket => Status switch
    {
        "intentional-port" => "INTENTIONAL_PORT",
        "verified-equivalent" => "VERIFIED_EQUIVALENT",
        "detector-edge" => "DETECTOR_EDGE",
        _ => throw new InvalidDataException($"Invalid ledger status for {Token}: {Status}.")
    };

    public void Validate()
    {
        bool type = Rule.StartsWith("META_", StringComparison.Ordinal) && Method.EndsWith("::<type>", StringComparison.Ordinal);
        if (!Regex.IsMatch(Token, type ? @"\A0x02[0-9A-F]{6}\z" : @"\A0x06[0-9A-F]{6}\z") || Token.EndsWith("000000", StringComparison.Ordinal))
            throw new InvalidDataException($"Invalid ledger token: {Token}.");
        if (string.IsNullOrWhiteSpace(Method) || string.IsNullOrWhiteSpace(Rule) || Severity is not ("HIGH" or "MEDIUM" or "LOW"))
            throw new InvalidDataException($"Invalid method, rule or severity for {Token}.");
        if (!Regex.IsMatch(Fingerprint, @"\A[a-f0-9]{64}\z") || !Regex.IsMatch(CandidateIlHash, @"\A[a-f0-9]{64}\z"))
            throw new InvalidDataException($"Invalid fingerprint or candidateIlHash for {Token}.");
        _ = Bucket;
        if (string.IsNullOrWhiteSpace(Reason)) throw new InvalidDataException($"Supply a nonempty reason for {Token}.");
        if (Category != null && string.IsNullOrWhiteSpace(Category)) throw new InvalidDataException($"Empty category for {Token}.");
    }
}

sealed record Ledger(int Version, LedgerEntry[] Entries)
{
    public static Ledger Load(string path)
    {
        var ledger = Reports.Load<Ledger>(path);
        if (ledger.Version != 1) throw new InvalidDataException("Use ledger version 1.");
        LedgerEntry? prior = null;
        foreach (var entry in ledger.Entries)
        {
            if (entry == null) throw new InvalidDataException("Null ledger entry.");
            entry.Validate();
            if (prior?.Key == entry.Key) throw new InvalidDataException($"Duplicate ledger entry: {entry.Token} {entry.Fingerprint}.");
            if (prior != null && (string.CompareOrdinal(prior.Token, entry.Token) > 0 ||
                prior.Token == entry.Token && string.CompareOrdinal(prior.Fingerprint, entry.Fingerprint) > 0))
                throw new InvalidDataException("Sort ledger entries by token and fingerprint.");
            prior = entry;
        }
        return ledger;
    }
}

sealed record LedgerFinding(string Token, string Method, string Severity, string Rule, string Fingerprint,
    string CandidateIlHash, string LedgerStatus);

sealed record LedgerReport(int Version, Dictionary<string, int> Counts, LedgerFinding[] Findings, string? ReviewSha256)
{
    public const string FileName = "ledger-report.json";

    public int ExitCode(bool strict) => Counts["UNREVIEWED"] > 0 || Counts["STALE"] > 0 || strict && Counts["EXPIRED"] > 0 ? 2 : 0;
}

sealed class LedgerAudit(Ledger ledger, string directory, bool failOnExpired)
{
    readonly Dictionary<(string, string), LedgerEntry> entries = ledger.Entries.ToDictionary(e => e.Key);
    readonly Dictionary<string, (string Name, string Hash)> subjects = [];
    readonly HashSet<string> scanned = [];
    readonly Dictionary<string, string> unqualified = [];
    readonly HashSet<string> shortTokens = ledger.Entries.Where(e => ImageSeparator(e.Method) < 0).Select(e => e.Token).ToHashSet();

    static int ImageSeparator(string method)
    {
        int ownerEnd = method.IndexOf("::", StringComparison.Ordinal);
        return ownerEnd < 0 ? -1 : method.AsSpan(0, ownerEnd).IndexOf('!');
    }

    public void Reset()
    {
        subjects.Clear();
        scanned.Clear();
        unqualified.Clear();
    }

    public void Scanned(string key, string owner, string name)
    {
        scanned.Add(key);
        if (shortTokens.Count == 0 || !shortTokens.Contains(key[^10..])) return;
        string shortKey = $"{owner}::{name}!{key[^10..]}";
        if (!unqualified.TryAdd(shortKey, key) && unqualified[shortKey] != key) unqualified[shortKey] = "";
    }

    public void Subject(string key, string name, string hash) => subjects[key] = (name, hash);

    public LedgerReport Reconcile(IList<Review> items, VerifyScope? scope = null)
    {
        Dictionary<(string, string), LedgerFinding> rows = [];
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Findings.Length == 0) continue;
            string token = item.Method[^10..];
            var (method, hash) = subjects[item.Method];
            Finding Annotate(Finding finding)
            {
                var key = (token, finding.Fingerprint);
                string status = !entries.TryGetValue(key, out var entry) ? "UNREVIEWED" :
                    entry.CandidateIlHash != hash ? "STALE" : entry.Bucket;
                rows.TryAdd(key, new(token, method, finding.Severity, finding.Code, finding.Fingerprint, hash, status));
                return finding with { LedgerStatus = status, CandidateIlHash = hash };
            }
            items[i] = item with { Findings = [.. item.Findings.Select(Annotate)] };
        }
        foreach (var entry in entries.Values)
        {
            if (rows.ContainsKey(entry.Key)) continue;
            int separator = ImageSeparator(entry.Method);
            string key = separator >= 0 ? entry.Method[..(separator + 1)] + entry.Token :
                unqualified.GetValueOrDefault(entry.Method.Split('(', 2)[0] + "!" + entry.Token, "");
            bool compared = scanned.Contains(key) && scope?.Rules?.ContainsKey(key) != true;
            rows.Add(entry.Key, new(entry.Token, entry.Method, entry.Severity, entry.Rule, entry.Fingerprint,
                entry.CandidateIlHash, compared ? "EXPIRED" : "OUT_OF_SCOPE"));
        }
        string[] buckets = ["UNREVIEWED", "STALE", "INTENTIONAL_PORT", "VERIFIED_EQUIVALENT", "DETECTOR_EDGE", "EXPIRED", "OUT_OF_SCOPE"];
        var counts = buckets.ToDictionary(b => b, _ => 0);
        foreach (var row in rows.Values) counts[row.LedgerStatus]++;
        return new(1, counts, [.. rows.Values.OrderBy(r => r.Token, StringComparer.Ordinal).ThenBy(r => r.Fingerprint, StringComparer.Ordinal)], null);
    }

    public int Save(LedgerReport report, string? reviewHash = null)
    {
        if (reviewHash != null)
        {
            report = report with { ReviewSha256 = reviewHash };
            Console.WriteLine("ledger: " + string.Join("; ", report.Counts.Select(p => $"{p.Key} {p.Value}")));
        }
        Directory.CreateDirectory(directory);
        Reports.Save(Path.Combine(directory, LedgerReport.FileName), report);
        return report.ExitCode(failOnExpired);
    }
}

namespace Cpp2Cs;

static class LedgerCommand
{
    sealed record Decision(string Token, string Fingerprint, string Status, string Reason, string? Category);

    static IEnumerable<Decision> ReadTsv(string path)
    {
        int number = 0;
        foreach (string line in File.ReadLines(path))
        {
            number++;
            if (number == 1 && line is "token\tfingerprint\tstatus\treason" or "token\tfingerprint\tstatus\treason\tcategory") continue;
            var fields = line.Split('\t');
            if (fields.Length is not (4 or 5)) throw new InvalidDataException($"Expected token, fingerprint, status, reason and optional category on line {number}.");
            yield return new(fields[0], fields[1], fields[2], fields[3], fields.Length == 5 && fields[4].Length != 0 ? fields[4] : null);
        }
    }

    public static int Run(string action, Dictionary<string, string> args)
    {
        string Need(string key) => args.GetValueOrDefault(key) ?? throw new InvalidDataException($"Missing {key}.");
        string path = Need("--ledger");
        if (action != "validate") Reports.CheckDestination(path, Need("--from"), "ledger");
        var ledger = action == "record" && !File.Exists(path) ? new Ledger(1, []) : Ledger.Load(path);
        if (action == "validate")
        {
            Console.WriteLine($"Valid ledger: {ledger.Entries.Length} entries.");
            return 0;
        }
        string dir = Need("--from");
        var report = Reports.Load<LedgerReport>(Path.Combine(dir, LedgerReport.FileName));
        if (report.Version != 1 || report.ReviewSha256 == null || report.ReviewSha256 != Reports.Hash(File.ReadAllBytes(Path.Combine(dir, "needs-review.json"))))
            throw new InvalidDataException("Run verify with --ledger to refresh the ledger report.");
        var rows = report.Findings.ToDictionary(f => (f.Token, f.Fingerprint));
        if (action == "prune")
        {
            bool Expired(LedgerEntry e) => rows.TryGetValue(e.Key, out var row) && row.LedgerStatus == "EXPIRED" &&
                row.Method == e.Method && row.CandidateIlHash == e.CandidateIlHash;
            LedgerEntry[] kept = [.. ledger.Entries.Where(e => !Expired(e))];
            Reports.Save(path, ledger with { Entries = kept });
            Console.WriteLine($"Pruned {ledger.Entries.Length - kept.Length} expired entries.");
            return 0;
        }
        var entries = ledger.Entries.ToDictionary(e => e.Key);
        HashSet<(string, string)> updated = [];
        IEnumerable<Decision> decisions = args.TryGetValue("--from-tsv", out string? tsv) ? ReadTsv(tsv) :
            [new(Need("--token"), Need("--fingerprint"), Need("--status"), Need("--reason"), args.GetValueOrDefault("--category"))];
        foreach (var decision in decisions)
        {
            string digits = decision.Token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? decision.Token[2..] : decision.Token;
            string token = "0x" + digits.ToUpperInvariant();
            var key = (token, decision.Fingerprint);
            if (!updated.Add(key)) throw new InvalidDataException($"Duplicate decision: {token} {decision.Fingerprint}.");
            if (!rows.TryGetValue(key, out var row) || row.LedgerStatus is "EXPIRED" or "OUT_OF_SCOPE")
                throw new InvalidDataException($"No live finding: {token} {decision.Fingerprint}.");
            var entry = new LedgerEntry(token, row.Method, row.Severity, row.Rule, row.Fingerprint,
                row.CandidateIlHash, decision.Status, decision.Reason, decision.Category);
            entry.Validate();
            entries[key] = entry;
        }
        if (updated.Count == 0) throw new InvalidDataException("Supply at least one reviewed finding.");
        Reports.Save(path, ledger with { Entries = [.. entries.Values.OrderBy(e => e.Token, StringComparer.Ordinal).ThenBy(e => e.Fingerprint, StringComparer.Ordinal)] });
        Console.WriteLine($"Recorded {updated.Count} reviewed findings.");
        return 0;
    }
}

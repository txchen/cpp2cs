namespace Cpp2Cs;

record Counterexample(string MethodKey, string Signature, ulong Rva, int CaseIndex,
    string[] Inputs, string NativeOutput, string ManagedOutput, string Path);
record DynamicResult(string MethodKey, string Status, int Cases = 0, string? Error = null, Counterexample? Counterexample = null);

sealed class DynamicReport
{
    public int SchemaVersion => 1;
    public required int Seed { get; init; }
    public required bool ClassifyOnly { get; init; }
    public List<DynamicResult> Methods { get; } = [];
    public int Eligible => Methods.Count - Skipped;
    public int Tested => Passed + Mismatched + Failed;
    public int Passed => Methods.Count(m => m.Status == "passed");
    public int Mismatched => Methods.Count(m => m.Status == "mismatched");
    public int Failed => Methods.Count(m => m.Status == "failed");
    public int Skipped => Methods.Count(m => m.Status.StartsWith("skipped:", StringComparison.Ordinal));
    public Dictionary<string, int> SkippedByReason => Methods.Where(m => m.Status.StartsWith("skipped:", StringComparison.Ordinal))
        .CountBy(m => m.Status[8..]).OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary();

    public int Finish(string? path, bool requireCoverage)
    {
        if (path != null) Reports.Save(path, this);
        Console.WriteLine($"Eligible: {Eligible}, tested: {Tested}, passed: {Passed}, mismatched: {Mismatched}, failed: {Failed}, skipped: {Skipped}");
        foreach (var (reason, count) in SkippedByReason) Console.WriteLine($"  skipped:{reason}: {count}");
        foreach (var method in Methods)
        {
            if (method.Error != null) Console.WriteLine($"{method.MethodKey}: {method.Error}");
            if (method.Counterexample is { } c)
                Console.WriteLine($"{method.MethodKey} case {c.CaseIndex} ({string.Join(", ", c.Inputs)}): {c.Path}: native {c.NativeOutput}, managed {c.ManagedOutput}");
        }
        bool gap = requireCoverage && (Skipped != 0 || (ClassifyOnly ? Eligible : Tested) == 0);
        return gap || Mismatched + Failed != 0 ? 2 : 0;
    }
}

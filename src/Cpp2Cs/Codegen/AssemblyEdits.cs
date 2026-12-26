using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

record AssemblyEditResult(CSharpCompilation Compilation, byte[] Bytes, Dictionary<int, string[]> Rejected, string[]? Diagnostics = null);

static class AssemblyEdits
{
    public static AssemblyEditResult Emit(CSharpCompilation baseline, IReadOnlyList<SyntaxTree> proposed,
        Func<CSharpCompilation, IEnumerable<Diagnostic>, bool>? isolate = null, StageTimings? timings = null)
    {
        var original = baseline.SyntaxTrees.ToArray();
        var batch = baseline;
        List<int> changed = [];
        for (int i = 0; i < original.Length; i++)
            if (!ReferenceEquals(original[i], proposed[i])) { batch = batch.ReplaceSyntaxTree(original[i], proposed[i]); changed.Add(i); }
        (byte[] Bytes, Diagnostic[] Errors) Try(CSharpCompilation compilation)
        {
            using var buffer = new MemoryStream();
            var emit = StageTimings.Emit(compilation, buffer, timings);
            return emit.Success ? (buffer.ToArray(), []) : ([], emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray());
        }
        static string[] Messages(Diagnostic[] errors) => [.. errors.Select(d => d.ToString())];
        var all = Try(batch);
        if (all.Errors.Length == 0) return new(batch, all.Bytes, []);
        while (isolate != null && isolate(batch, all.Errors))
        {
            batch = baseline;
            foreach (int i in changed) batch = batch.ReplaceSyntaxTree(original[i], proposed[i]);
            all = Try(batch);
            if (all.Errors.Length == 0) return new(batch, all.Bytes, []);
        }
        if (changed.Count == 0) return new(baseline, [], [], Messages(all.Errors));
        var initial = Try(baseline);
        if (initial.Errors.Length != 0) return new(baseline, [], [], Messages(initial.Errors));
        Dictionary<int, string[]> rejected = [];
        byte[] accepted = initial.Bytes;
        foreach (int i in changed)
        {
            var candidate = baseline.ReplaceSyntaxTree(original[i], proposed[i]);
            var attempt = Try(candidate);
            if (attempt.Errors.Length == 0) { baseline = candidate; accepted = attempt.Bytes; }
            else rejected.Add(i, Messages(attempt.Errors));
        }
        return new(baseline, accepted, rejected);
    }
}

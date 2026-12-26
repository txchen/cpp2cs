using System.Text;
using Cpp2Cs.Assets;

namespace Cpp2Cs;

static class Provenance
{
    sealed record Row(string TargetPath, string Kind, string SourceOrigin, string Method, string ToolVersion, int Mods, int MethodAnnotations, int Fallbacks, int Unverified);
    sealed record Annotation(string TargetPath, int Line, string Kind, string Symbol, string Method, string Evidence, string Reference, string Reason);
    static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", ".git", "Library", "Temp" };
    static bool Source(string extension) => extension is ".cs" or ".hlsl" or ".cginc" or ".shader" or ".compute";

    static Row Read(string file, string path, string kind, List<Annotation> annotations)
    {
        using var reader = File.OpenText(file);
        string? line = reader.ReadLine();
        var header = SourceHeader.Parse(line ?? "");
        int mods = 0, methods = 0, fallbacks = 0, unverified = 0;
        for (int number = 1; line != null; number++, line = reader.ReadLine())
        {
            string comment = line.TrimStart();
            if (!comment.StartsWith("// ", StringComparison.Ordinal)) continue;
            int separator = comment.IndexOf(':');
            if (separator < 3) continue;
            string marker = comment[3..separator], detail = comment[(separator + 1)..].Trim().Replace('\t', ' ');
            switch (marker)
            {
                case "cpp2cs-method":
                    if (SourceHeader.ParseMethod(detail) is { } parsed)
                    {
                        methods++;
                        annotations.Add(new(path, number, marker, parsed.Symbol, parsed.Method, parsed.Evidence, parsed.Reference, ""));
                        continue;
                    }
                    marker = "invalid-method";
                    break;
                case "mod": mods++; break;
                case "fallback": fallbacks++; break;
                case "unverified": unverified++; break;
                default: continue;
            }
            annotations.Add(new(path, number, marker, "", "", "", "", detail));
        }
        return new(path, kind, header?.Origin ?? "", header?.Method ?? "missing", header?.Version ?? "", mods, methods, fallbacks, unverified);
    }

    static SortedDictionary<string, Row> Scan(List<string> inputs, List<Annotation> annotations)
    {
        if (inputs.Count == 0) throw new InvalidDataException("Missing --in.");
        var roots = inputs.Select(AssetPaths.DirectoryInput).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var rows = new SortedDictionary<string, Row>(StringComparer.Ordinal);
        HashSet<string> visited = new(StringComparer.Ordinal);
        foreach (string root in roots)
        {
            string prefix = roots.Length == 1 ? "" : Path.GetFileName(root) + "/";
            Stack<string> pending = new();
            pending.Push(root);
            while (pending.TryPop(out string? dir))
            {
                if (!visited.Add(dir)) continue;
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (entry is DirectoryInfo)
                    {
                        if (!Skip.Contains(entry.Name)) pending.Push(entry.FullName);
                        continue;
                    }
                    string extension = entry.Extension.ToLowerInvariant();
                    if (!Source(extension)) continue;
                    string path = prefix + Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                    if (path.AsSpan().IndexOfAny('\t', '\r', '\n') >= 0 || rows.ContainsKey(path))
                        throw new InvalidDataException("Select input directories with distinct, single-line target paths.");
                    rows.Add(path, Read(entry.FullName, path, extension[1..], annotations));
                }
            }
        }
        return rows;
    }

    public static int Run(List<string> inputs, string? output, string? json, bool failMissing, bool failHand, string? methodsOut = null)
    {
        List<Annotation> annotations = [];
        var rows = Scan(inputs, annotations);
        var methods = rows.Values.CountBy(r => r.Method).OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary();
        var versions = rows.Values.CountBy(r => r.ToolVersion == "" ? "missing" : r.ToolVersion).OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary();
        var current = Version.Parse(SourceHeader.ToolVersion);
        var stale = versions.Keys.Where(v => Version.TryParse(v, out var version) && version < current).ToArray();
        int missing = methods.GetValueOrDefault("missing");
        int hand = methods.Where(p => p.Key.StartsWith("hand-", StringComparison.Ordinal)).Sum(p => p.Value);
        int modsTotal = rows.Values.Sum(r => r.Mods);
        int methodAnnotations = rows.Values.Sum(r => r.MethodAnnotations), fallbacks = rows.Values.Sum(r => r.Fallbacks),
            unverified = rows.Values.Sum(r => r.Unverified), invalidMethods = annotations.Count(a => a.Kind == "invalid-method"),
            handMethods = annotations.Count(a => a.Method.StartsWith("hand-", StringComparison.Ordinal));
        var summary = new { total = rows.Count, missing, hand, mods = modsTotal, methodAnnotations, handMethods, invalidMethods, fallbacks, unverified, byMethod = methods, byToolVersion = versions, staleVersions = stale };
        if (output != null) output = AssetPaths.Resolve(output);
        if (json != null) json = AssetPaths.Resolve(json);
        if (methodsOut != null) methodsOut = AssetPaths.Resolve(methodsOut);
        var paths = new[] { output, json, methodsOut }.OfType<string>().ToArray();
        if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length || paths.Any(p => Source(Path.GetExtension(p).ToLowerInvariant())))
            throw new InvalidDataException("Write distinct reports. Do not overwrite source files.");
        if (methodsOut != null)
        {
            string extension = Path.GetExtension(methodsOut).ToLowerInvariant();
            if (extension is not (".json" or ".tsv")) throw new InvalidDataException("Use .json or .tsv for --methods-out.");
            Directory.CreateDirectory(Path.GetDirectoryName(methodsOut)!);
            var ordered = annotations.OrderBy(a => a.TargetPath, StringComparer.Ordinal).ThenBy(a => a.Line);
            if (extension == ".json") Reports.Save(methodsOut, new { schemaVersion = 1, rows = ordered });
            else
            {
                StringBuilder sidecar = new("target_path\tline\tkind\tsymbol\tmethod\tevidence\treference\treason\n");
                foreach (var a in ordered)
                    sidecar.Append($"{a.TargetPath}\t{a.Line}\t{a.Kind}\t{a.Symbol}\t{a.Method}\t{a.Evidence}\t{a.Reference}\t{a.Reason}\n");
                Workspace.WriteFile(methodsOut, Encoding.UTF8.GetBytes(sidecar.ToString()));
            }
        }
        if (output != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            StringBuilder tsv = new("target_path\tkind\tsource_origin\tmethod\ttool_version\tmods\n");
            foreach (var row in rows.Values)
                tsv.Append($"{row.TargetPath}\t{row.Kind}\t{row.SourceOrigin}\t{row.Method}\t{row.ToolVersion}\t{row.Mods}\n");
            Workspace.WriteFile(output, Encoding.UTF8.GetBytes(tsv.ToString()));
        }
        if (json != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(json)!);
            Reports.Save(json, new { schemaVersion = 1, summary, rows = rows.Values });
        }
        Console.WriteLine($"Risk Heatmap: {rows.Count} files | missing: {missing} | hand-*: {hand} | // mod: {modsTotal}");
        Console.WriteLine($"Method annotations: {methodAnnotations} | manual: {handMethods} | invalid: {invalidMethods} | fallbacks: {fallbacks} | unverified: {unverified}");
        foreach (var (method, count) in methods)
        {
            string risk = method.StartsWith("hand-", StringComparison.Ordinal) ? "manual" :
                method.StartsWith("lift-", StringComparison.Ordinal) || method.StartsWith("dxbc-", StringComparison.Ordinal) ? "mechanical" : "review";
            Console.WriteLine($"  method={method}: {count} ({risk})");
        }
        foreach (var (version, count) in versions)
            Console.WriteLine($"  tool_version={version}: {count}{(stale.Contains(version) ? " (stale)" : "")}");
        return failMissing && (missing > 0 || invalidMethods > 0) || failHand && (hand > 0 || handMethods > 0) ? 2 : 0;
    }
}

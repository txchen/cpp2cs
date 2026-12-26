namespace Cpp2Cs;

static class SliceCommand
{
    internal static string Render(Slice slicer, ulong imageBase, string key, bool compact, bool pseudo, bool context, StageTimings? timings)
    {
        MethodContract[] family;
        using (timings?.Measure(TimingStage.Native))
            family = slicer.Extract(key, resolveGenericSpecialization: true, evidence: pseudo || context);
        return slicer.View(imageBase, key, family, compact, pseudo, context);
    }

    public static int Run(Slice slicer, ulong imageBase, IReadOnlyList<string> sliceMethods, string? sliceOut, bool compact = false,
        bool pseudo = false, bool context = false, StageTimings? timings = null)
    {
        string[] missing = sliceMethods.Where(k => !slicer.Contains(k)).ToArray();
        if (missing.Length == 1) throw new InvalidDataException($"Unknown method key: {missing[0]}.");
        if (missing.Length > 1) throw new InvalidDataException($"Unknown method keys: {string.Join(", ", missing)}.");
        string Render(string key) => SliceCommand.Render(slicer, imageBase, key, compact, pseudo, context, timings);
        if (sliceOut != null)
        {
            var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in sliceMethods)
            {
                int split = key.LastIndexOf('!');
                string file = Path.Combine(sliceOut, SourcePaths.Escape(key[..split]), key[(split + 1)..] + ".txt");
                if (!outputs.TryAdd(file, key))
                    throw new InvalidDataException($"Conflicting output path: {file}.");
            }
            foreach (var (file, key) in outputs)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, Render(key));
            }
            Console.WriteLine(outputs.Count == 1 ? "Wrote 1 slice." : $"Wrote {outputs.Count} slices.");
            return 0;
        }
        foreach (string key in sliceMethods)
        {
            if (sliceMethods.Count > 1 && !compact)
            {
                if (key != sliceMethods[0]) Console.WriteLine();
                Console.WriteLine($"=== METHOD: {key} ===");
            }
            Console.Write(Render(key));
        }
        return 0;
    }
}

namespace Cpp2Cs;

static class SliceCommand
{
    public static int Run(Slice slicer, ulong imageBase, IReadOnlyList<string> sliceMethods, string? sliceOut)
    {
        string[] missing = sliceMethods.Where(k => !slicer.Contains(k)).ToArray();
        if (missing.Length == 1) throw new InvalidDataException($"Unknown method key: {missing[0]}.");
        if (missing.Length > 1) throw new InvalidDataException($"Unknown method keys: {string.Join(", ", missing)}.");
        var rendered = sliceMethods.Select(key => (Key: key, Text: Slice.Render(imageBase, key, slicer.Extract(key, resolveGenericSpecialization: true)))).ToArray();
        if (sliceOut != null)
        {
            var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, sliceText) in rendered)
            {
                int split = key.LastIndexOf('!');
                string file = Path.Combine(sliceOut, SourcePaths.Escape(key[..split]), key[(split + 1)..] + ".txt");
                if (!outputs.TryAdd(file, sliceText))
                    throw new InvalidDataException($"Conflicting output path: {file}.");
            }
            foreach (var (file, sliceText) in outputs)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, sliceText);
            }
            Console.WriteLine(outputs.Count == 1 ? "Wrote 1 slice." : $"Wrote {outputs.Count} slices.");
            return 0;
        }
        if (rendered.Length == 1)
        {
            Console.Write(rendered[0].Text);
            return 0;
        }
        for (int i = 0; i < rendered.Length; i++)
        {
            if (i > 0) Console.WriteLine();
            Console.WriteLine($"=== METHOD: {rendered[i].Key} ===");
            Console.Write(rendered[i].Text);
        }
        return 0;
    }
}

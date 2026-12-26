namespace Cpp2Cs;

static class DummyCommand
{
    public static int Run(string directory, IReadOnlySet<string> assemblies, Metadata catalog, RuntimeTypes runtime)
    {
        var images = catalog.Images.Where(i => assemblies.Count == 0 || assemblies.Contains(i.Name)).ToArray();
        static string FileName(ImageRow i) => Path.HasExtension(i.Name) ? i.Name : i.Name + ".dll";
        if (images.Select(FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != images.Length || images.Any(i => SourcePaths.Escape(i.Name) != i.Name))
            throw new InvalidDataException("Unsafe or conflicting image file names.");
        if (images.Any(i => File.Exists(Path.Combine(directory, FileName(i))))) throw new InvalidDataException("Select an output directory without matching assembly files.");
        List<(string Path, byte[] Bytes)> outputs = new(images.Length);
        List<string> unresolvedImports = [];
        foreach (var i in images)
        {
            byte[] emitted = NativeAssembly.Emit(i, catalog, runtime, out string[] unresolved);
            outputs.Add((Path.Combine(directory, FileName(i)), emitted));
            unresolvedImports.AddRange(unresolved);
        }
        string unresolvedReportPath = Path.Combine(directory, "unresolved-pinvokes.json");
        if (unresolvedImports.Count != 0 && File.Exists(unresolvedReportPath))
            throw new InvalidDataException("Select an output directory without matching assembly files.");
        Directory.CreateDirectory(directory);
        List<string> created = [];
        try
        {
            foreach (var (path, bytes) in outputs)
            {
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                created.Add(path);
                file.Write(bytes);
            }
            if (unresolvedImports.Count != 0)
            {
                string[] sortedUnresolved = [.. unresolvedImports.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                byte[] reportBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    new { schemaVersion = 1, status = "unresolved-pinvoke", count = sortedUnresolved.Length, methods = sortedUnresolved },
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                using var reportFile = new FileStream(unresolvedReportPath, FileMode.CreateNew, FileAccess.Write);
                created.Add(unresolvedReportPath);
                reportFile.Write(reportBytes);
            }
        }
        catch
        {
            foreach (string path in created) File.Delete(path);
            throw;
        }
        if (catalog.Version < 29 && images.Any(i => i.AttributeCount > 0))
            Console.Error.WriteLine("Omitted custom attributes. Metadata before version 29 does not encode their values.");
        Console.WriteLine($"Emitted {images.Length} declaration assemblies.");
        if (unresolvedImports.Count != 0)
        {
            string[] sortedUnresolved = [.. unresolvedImports.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            Console.WriteLine($"Unresolved P/Invoke imports ({sortedUnresolved.Length}; emitted as declaration stubs, recorded in unresolved-pinvokes.json):");
            foreach (string methodKey in sortedUnresolved)
                Console.WriteLine($"  {methodKey}");
        }
        return 0;
    }
}

using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

static class ShaderLift
{
    sealed record Candidate(string File, ShaderInspection.Shader Shader, int Index);

    static (string File, string Source) Best(List<Candidate> candidates)
    {
        (string File, string Source) best = default;
        (int Unlifted, int Unmapped) score = (int.MaxValue, int.MaxValue);
        foreach (var (file, shader, index) in candidates)
        {
            ShaderHlsl lift = new(shader.Programs[index]);
            string source = lift.Emit(shader.Name, shader.Guid, index);
            var current = (lift.Unlifted, lift.Unmapped);
            if (current.CompareTo(score) >= 0) continue;
            best = (file, source);
            score = current;
            if (score == (0, 0)) break;
        }
        return best;
    }

    public static int Run(string dxbc, string? filter, bool all, string? stage, string? program, bool allPrograms, string? output, string? json = null, bool requireCoverage = false)
    {
        if (!all && filter == null || filter != null && string.IsNullOrWhiteSpace(filter))
            throw new InvalidDataException("Supply --shader GUID-OR-NAME or --all.");
        if (stage is not (null or "vs" or "ps" or "cs")) throw new InvalidDataException("Use --stage vs, ps or cs.");
        int index = -1;
        if (program != null && (allPrograms || !int.TryParse(program, out index) || index < 0))
            throw new InvalidDataException("Use a zero-based --program index or --all-programs, not both.");
        dxbc = AssetPaths.Resolve(dxbc);
        var shaders = ShaderEvidence.Read(dxbc).Index().ToArray();
        if (filter != null)
        {
            const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
            var exact = shaders.Where(s => string.Equals(s.Item.Guid, filter, comparison) || string.Equals(s.Item.Name, filter, comparison)).ToArray();
            shaders = !all && exact.Length > 0 ? exact : [.. shaders.Where(s => s.Item.Name?.Contains(filter, comparison) == true ||
                s.Item.Guid?.Contains(filter, comparison) == true)];
        }
        if (shaders.Length == 0) throw new InvalidDataException("No matching shader.");
        if (!all && shaders.Length > 1) throw new InvalidDataException("Ambiguous shader. Supply a unique GUID or name, or add --all.");

        if (json != null)
        {
            json = AssetPaths.Resolve(json);
            if (AssetPaths.Contains(dxbc, json) || output != null && AssetPaths.Contains(AssetPaths.Resolve(output), json))
                throw new InvalidDataException("Write the coverage report outside the DXBC and HLSL outputs.");
        }
        int matched = 0, incomplete = 0, markers = 0;
        int compute = shaders.Count(s => s.Item.Programs.Any(p => p.Model.StartsWith("cs_", StringComparison.Ordinal)) ||
            s.Item.Path?.EndsWith(".compute", StringComparison.OrdinalIgnoreCase) == true);
        List<List<Candidate>> results = [];
        foreach (var (ordinal, shader) in shaders)
        {
            int before = results.Count;
            string name = Regex.Replace(shader.Name ?? "", "[^a-zA-Z0-9_-]", "_");
            if (name.Length > 96) name = name[..96];
            var candidates = shader.Programs.Index().Where(p => index < 0 || p.Index == index).GroupBy(p => p.Item.Model.Split('_')[0]);
            foreach (var group in candidates)
            {
                if (stage != null && group.Key != stage) continue;
                if (group.Key is not ("vs" or "ps" or "cs")) { incomplete += group.Count(); continue; }
                List<Candidate> variants = [];
                foreach (var (i, p) in group)
                {
                    if (p.Instructions is not { Count: > 0 })
                    {
                        incomplete++;
                        if (allPrograms || index >= 0) throw new InvalidDataException($"No instructions for program {i}. Run inspect-shaders --disasm.");
                        continue;
                    }
                    Candidate candidate = new($"{ordinal}_{name}_{group.Key}_{i}.hlsl", shader, i);
                    if (allPrograms) results.Add([candidate]);
                    else variants.Add(candidate);
                }
                if (variants.Count > 0)
                {
                    incomplete += variants.Count - 1;
                    results.Add(variants);
                }
            }
            if (results.Count > before) matched++;
        }
        if (results.Count == 0) throw new InvalidDataException("No matching vs, ps or cs program with instructions. Check the index and run inspect-shaders --disasm.");
        int Finish()
        {
            var coverage = new ShaderCoverage(shaders.Length, matched, incomplete, markers, compute);
            if (json != null) Reports.Save(json, new { schemaVersion = 1, coverage });
            Console.WriteLine((output == null ? "// " : "") + coverage);
            return requireCoverage && !coverage.Complete() ? 2 : 0;
        }
        if (output == null)
        {
            if (results.Count != 1) throw new InvalidDataException("Supply --out DIR for multiple programs.");
            string source = Best(results[0]).Source;
            markers = ShaderCoverage.CountMarkers(source);
            Console.Write(source);
            return Finish();
        }
        bool directory = results.Count > 1 || Directory.Exists(output) || Path.EndsInDirectorySeparator(output);
        output = AssetPaths.Resolve(output);
        if (AssetPaths.Contains(dxbc, output) || directory && File.Exists(output))
            throw new InvalidDataException("Write HLSL outside the inspection file. Use --out DIR for multiple programs.");
        if (directory) Directory.CreateDirectory(output);
        foreach (var result in results.Select(Best))
        {
            string path = directory ? Path.Combine(output, result.File) : output;
            if (new FileInfo(path).LinkTarget != null || AssetPaths.Contains(dxbc, path))
                throw new InvalidDataException("Use a distinct HLSL file without links.");
            string temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
            try
            {
                markers += ShaderCoverage.CountMarkers(result.Source);
                File.WriteAllText(temp, result.Source);
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        return Finish();
    }
}

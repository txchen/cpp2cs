using System.Collections.Concurrent;
using System.Text;

namespace Cpp2Cs.Assets;

sealed record AssetItem(string Path, string Code, string Detail);
sealed record AssetCount(string Code, int Count);
sealed record AssetReport(int SchemaVersion, string Command, AssetCount[] Counts, AssetItem[] Items);

static class AssetCommands
{
    public static int Run(string project, string? output, string? original, string? identityMap, string? code, string? report)
    {
        project = AssetPaths.DirectoryInput(project);
        if (!Directory.Exists(Path.Combine(project, "Assets"))) throw new InvalidDataException("Select a Unity project that contains Assets.");
        if (original != null) original = AssetPaths.DirectoryInput(original);
        if (code != null) code = AssetPaths.DirectoryInput(code);
        if (identityMap != null)
        {
            identityMap = AssetPaths.Resolve(identityMap);
            if (!File.Exists(identityMap)) throw new InvalidDataException("The script identity map does not exist.");
        }
        var inputs = new[] { project, original, code, identityMap }.OfType<string>().ToArray();
        if (output != null)
        {
            output = AssetPaths.Resolve(output);
            if (inputs.Any(p => AssetPaths.Contains(p, output) || AssetPaths.Contains(output, p)))
                throw new InvalidDataException("Keep the output directory separate from all inputs.");
            if (File.Exists(output) || Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
                throw new InvalidDataException("Use a new or empty output directory.");
        }
        if (report != null)
        {
            report = AssetPaths.Resolve(report);
            if (inputs.Any(p => AssetPaths.Contains(p, report) || AssetPaths.Contains(report, p)) || Directory.Exists(report) || output != null && AssetPaths.Contains(report, output))
                throw new InvalidDataException("Write the report outside the input trees.");
            if ((output == null || !AssetPaths.Contains(output, report)) && !Directory.Exists(Path.GetDirectoryName(report)))
                throw new InvalidDataException("Create the report directory first.");
        }

        string? stage = null;
        try
        {
            string[] rawFiles = AssetPaths.ProjectFiles(project);
            var sprites = original == null ? null : SpriteIndex.Load(AssetPaths.Entries(original).Where(p => (p.EndsWith(".assets", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase)) && File.Exists(p)).ToArray());
            if (output != null)
            {
                string parent = Directory.CreateDirectory(Path.GetDirectoryName(output)!).FullName;
                stage = Directory.CreateDirectory(Path.Combine(parent, $".asset-stage-{Guid.NewGuid():N}")).FullName;
                AssetPaths.CopyProject(project, stage);
            }
            var scripts = ScriptIndex.Load(project, rawFiles, identityMap, code, stage);
            string root = stage ?? project;
            var files = stage == null ? rawFiles : AssetPaths.ProjectFiles(stage);
            var importers = ImporterRules.Load(files);
            ConcurrentBag<AssetItem> items = [];
            void Add(string path, string id, string detail) => items.Add(new(Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), id, detail));
            bool repair = stage != null;
            if (!repair) ShaderAudit.Check(files, Add);
            Parallel.ForEach(files, path =>
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext == ".ogg")
                {
                    if (OggHeader.Check(path, repair)) Add(path, repair ? "OGG_HEADER_CRC" : "AUDIO_OGG_CHANNEL_OR_CRC", "Vorbis identification page");
                    return;
                }
                if (ext is not (".meta" or ".unity" or ".prefab" or ".controller" or ".asset" or ".anim")) return;
                using var reader = new StreamReader(path, new UTF8Encoding(false), true);
                if (reader.Peek() is < 0 or 0) return;
                string before = reader.ReadToEnd();
                var encoding = reader.CurrentEncoding;
                reader.Close();
                if (before.Contains('\0') || before.Contains('\uFFFD')) return;
                string after = importers.Repair(path, before, (fix, audit) => Add(path, repair ? fix : audit, ""));
                if (ext == ".asset" && sprites != null)
                {
                    string padded = sprites.Repair(after);
                    if (padded != after) Add(path, repair ? "SPRITE_PADDING" : "SPRITE_ATLAS_PADDING_LOST", "");
                    after = padded;
                }
                if (ext != ".meta" && (after.Contains("m_Script:", StringComparison.Ordinal) || after.Contains("script:", StringComparison.Ordinal)))
                {
                    if (!repair) foreach (var guid in scripts.Missing(after)) Add(path, "UNRESOLVED_SCRIPT_GUID", guid);
                    else
                    {
                        string remapped = scripts.Repair(after);
                        if (remapped != after) Add(path, "SCRIPT_REMAP", "");
                        after = remapped;
                    }
                }
                if (repair && before != after) File.WriteAllText(path, after, encoding);
            });
            var ordered = items.OrderBy(i => i.Code, StringComparer.Ordinal).ThenBy(i => i.Path, StringComparer.Ordinal).ThenBy(i => i.Detail, StringComparer.Ordinal).ToArray();
            var counts = ordered.GroupBy(i => i.Code).Select(g => new AssetCount(g.Key, g.Count())).ToArray();
            var result = new AssetReport(1, repair ? "repair-assets" : "audit-assets", counts, ordered);
            if (stage != null)
            {
                if (report != null && AssetPaths.Contains(output!, report))
                {
                    string stagedReport = Path.Combine(stage, Path.GetRelativePath(output!, report));
                    if (!AssetPaths.Contains(stage, Path.GetFullPath(stagedReport)) || File.Exists(stagedReport) || Directory.Exists(stagedReport))
                        throw new InvalidDataException("Do not replace a project asset with a report.");
                    Directory.CreateDirectory(Path.GetDirectoryName(stagedReport)!);
                    Reports.Save(stagedReport, result);
                    report = null;
                }
                if (Directory.Exists(output)) Directory.Delete(output);
                Directory.Move(stage, output!);
                stage = null;
            }
            if (report != null) Reports.Save(report, result);
            foreach (var item in ordered.Where(i => i.Code == "DUMMY_SHADER_PRESENT")) Console.WriteLine($"{item.Path}: {item.Detail}");
            foreach (var count in counts) Console.WriteLine($"{count.Code}: {count.Count}");
            Console.WriteLine($"{(repair ? "Repairs" : "Findings")}: {ordered.Length}");
            return !repair && ordered.Length != 0 ? 2 : 0;
        }
        catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(e => e is InvalidDataException or ArgumentException))
        {
            throw new InvalidDataException(ex.Flatten().InnerExceptions[0].Message, ex);
        }
        finally { if (stage != null) Directory.Delete(stage, true); }
    }
}

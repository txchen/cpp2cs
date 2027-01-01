using System.Collections.Concurrent;
using System.Text;

namespace Cpp2Cs.Assets;

sealed record AssetItem(string Path, string Code, string Detail);
sealed record AssetCount(string Code, int Count);
sealed record AssetReport(int SchemaVersion, string Command, AssetCount[] Counts, AssetItem[] Items)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OriginalCoverage? OriginalCoverage { get; init; }
}
sealed record OriginalCoverage(int Scanned, int Decoded, int Unsupported, int Failed, long TruncatedMonoBehaviourFields, int SkippedAmbiguousMatches);

static class AssetCommands
{
    public static int Run(string project, string? output, string? original, string? identityMap, string? code, string? report, string? addressablesSpec = null, string? builtData = null, string[]? shimDirs = null, string? guidRemapPath = null, string? writeManifest = null, string? verifyManifest = null, bool repairMode = false, bool dryRun = false, string? packageCache = null, bool portability = false, bool restoreCompression = false, bool requireOriginalCoverage = false)
    {
        if (writeManifest != null && verifyManifest != null)
            throw new InvalidDataException("Use either --write-manifest or --verify-manifest, not both.");
        if (dryRun && output != null)
            throw new InvalidDataException("Use either --out or --dry-run, not both.");
        bool repair = repairMode || output != null;
        bool stdout = !repair && report == "-";
        if (stdout && writeManifest != null)
            throw new InvalidDataException("Do not combine stdout reports with --write-manifest.");
        if (requireOriginalCoverage && original == null)
            throw new InvalidDataException("Use --require-original-coverage with --original.");
        if (restoreCompression && original == null)
            throw new InvalidDataException("Use --restore-compression with --original.");
        project = AssetPaths.DirectoryInput(project);
        if (!Directory.Exists(Path.Combine(project, "Assets"))) throw new InvalidDataException("Select a Unity project that contains Assets.");
        if (original != null) original = AssetPaths.DirectoryInput(original);
        if (builtData != null) builtData = AssetPaths.DirectoryInput(builtData);
        if (packageCache != null) packageCache = AssetPaths.DirectoryInput(packageCache);
        shimDirs = (shimDirs ?? []).Select(AssetPaths.DirectoryInput).Distinct().ToArray();
        if (code != null) code = AssetPaths.DirectoryInput(code);
        if (identityMap != null)
        {
            identityMap = AssetPaths.Resolve(identityMap);
            if (!File.Exists(identityMap)) throw new InvalidDataException("The script identity map does not exist.");
        }
        if (addressablesSpec != null)
        {
            addressablesSpec = AssetPaths.Resolve(addressablesSpec);
            if (!File.Exists(addressablesSpec)) throw new InvalidDataException("The Addressables specification does not exist.");
        }
        if (guidRemapPath != null)
        {
            guidRemapPath = AssetPaths.Resolve(guidRemapPath);
            if (!File.Exists(guidRemapPath)) throw new InvalidDataException("The GUID remap file does not exist.");
        }
        if (verifyManifest != null)
        {
            verifyManifest = AssetPaths.Resolve(verifyManifest);
            if (!File.Exists(verifyManifest)) throw new InvalidDataException("The asset manifest file does not exist.");
        }
        var inputs = new[] { project, original, builtData, packageCache, code, identityMap, addressablesSpec, guidRemapPath, verifyManifest }.OfType<string>().Concat(shimDirs).ToArray();
        if (output != null)
        {
            output = AssetPaths.Resolve(output);
            if (inputs.Any(p => AssetPaths.Contains(p, output) || AssetPaths.Contains(output, p)))
                throw new InvalidDataException("Keep the output directory separate from all inputs.");
            if (File.Exists(output) || Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
                throw new InvalidDataException("Use a new or empty output directory.");
        }
        if (writeManifest != null)
        {
            writeManifest = AssetPaths.Resolve(writeManifest);
            if (inputs.Any(p => AssetPaths.Contains(p, writeManifest) || AssetPaths.Contains(writeManifest, p)) || Directory.Exists(writeManifest))
                throw new InvalidDataException("Write the manifest outside the input trees.");
            if (!Directory.Exists(Path.GetDirectoryName(writeManifest)))
                throw new InvalidDataException("Create the manifest directory first.");
        }
        if (report != null && !stdout)
        {
            report = AssetPaths.Resolve(report);
            if (inputs.Any(p => AssetPaths.Contains(p, report) || AssetPaths.Contains(report, p)) || Directory.Exists(report) || output != null && AssetPaths.Contains(report, output))
                throw new InvalidDataException("Write the report outside the input trees.");
            if (writeManifest != null && (AssetPaths.Contains(writeManifest, report) || AssetPaths.Contains(report, writeManifest)))
                throw new InvalidDataException("Keep the manifest and report paths separate.");
            if ((output == null || !AssetPaths.Contains(output, report)) && !Directory.Exists(Path.GetDirectoryName(report)))
                throw new InvalidDataException("Create the report directory first.");
        }

        var guidRemap = guidRemapPath == null ? null : GuidRemap.Load(guidRemapPath);

        string? stage = null;
        try
        {
            string[] rawFiles = AssetPaths.ProjectFiles(project);
            var playerOriginal = original == null ? null : PlayerData.Load(original, repair ? null : PlayerAssetChecks.ExportedBehaviourIds(rawFiles));
            var sprites = original == null ? null : SpriteIndex.Load(AssetPaths.Entries(original).Where(p =>
                (p.EndsWith(".assets", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase)) &&
                File.Exists(p) && !playerOriginal!.FailedContainers.Contains(p)).ToArray());
            var playerBuilt = builtData == null ? null : PlayerData.Load(builtData, new HashSet<long>());
            if (output != null)
            {
                string parent = Directory.CreateDirectory(Path.GetDirectoryName(output)!).FullName;
                stage = Directory.CreateDirectory(Path.Combine(parent, $".asset-stage-{Guid.NewGuid():N}")).FullName;
                AssetPaths.CopyProject(project, stage);
            }
            var scripts = ScriptIndex.Load(project, rawFiles, identityMap, code, stage, dryRun, packageCache);
            string root = stage ?? project;
            var files = stage == null ? rawFiles : AssetPaths.ProjectFiles(stage);
            var ui = !repair || restoreCompression ? UnityAssetAudit.UiBindings(files) : (Shaders: [], Textures: []);
            var importers = ImporterRules.Load(files, playerOriginal, ui.Textures, root);
            ConcurrentBag<AssetItem> items = [];
            ConcurrentDictionary<string, string>? plannedText = repair && dryRun && playerOriginal != null ? new(StringComparer.Ordinal) : null;
            void Add(string path, string id, string detail)
            {
                items.Add(new(Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), id, detail));
            }
            var audit = repair ? null : new UnityAssetAudit(root, files, addressablesSpec, Add, packageCache, playerOriginal);
            if (audit != null)
            {
                ShaderAudit.Check(files, Add, audit.Sources, root, original, ui.Shaders, audit);
                if (portability) PortabilityAudit.Check(root, audit.Sources, Add);
            }
            var shaderSources = repair ? GuidRemap.ShaderSources(rawFiles) : null;
            var pmaTextures = repair ? null : ImporterRules.PremultipliedTextures(files);
            Parallel.ForEach(files, path =>
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext == ".ogg")
                {
                    if (repair && OggHeader.Check(path, true, write: !dryRun)) Add(path, "OGG_HEADER_CRC", "Vorbis identification page");
                    if (!repair && AudioAudit.Ogg(path) is { } issue) Add(path, "AUDIO_OGG_CHANNEL_OR_CRC", issue);
                    return;
                }
                if (!repair && ext == ".wav" && AudioAudit.Wav(path) is { } waveIssue) Add(path, "WAV_INVALID_HEADER", waveIssue);
                if (ext is not (".meta" or ".unity" or ".prefab" or ".controller" or ".asset" or ".anim" or ".mat" or ".vfx" or ".playable")) return;
                if (!repair && (ext == ".vfx" || ext == ".mat" && !audit!.LinearColorSpace)) return;
                using var reader = new StreamReader(path, new UTF8Encoding(false), true);
                if (reader.Peek() is < 0 or 0) return;
                string before = reader.ReadToEnd();
                var encoding = reader.CurrentEncoding;
                reader.Close();
                if (before.Contains('\0') || before.Contains('\uFFFD')) return;
                if (audit != null)
                {
                    if (ext == ".meta") ImporterRules.Audit(path, before, pmaTextures!, Add);
                    else audit.Check(path, ext, before, Add);
                    if (ext == ".mat") return;
                }
                string after = importers.Process(path, before, (fix, audit, detail) => Add(path, repair ? fix : audit, detail),
                    repair ? null : (code, detail) => Add(path, code, detail), restoreCompression);
                if (ext == ".asset" && sprites != null)
                {
                    string padded = sprites.Repair(after);
                    if (padded != after) Add(path, repair ? "SPRITE_PADDING" : "SPRITE_ATLAS_PADDING_LOST", "");
                    after = padded;
                }
                if (ext is not (".meta" or ".mat" or ".vfx") && (after.Contains("m_Script:", StringComparison.Ordinal) || after.Contains("script:", StringComparison.Ordinal)))
                {
                    if (!repair) foreach (var guid in scripts.Missing(after)) Add(path, "UNRESOLVED_SCRIPT_GUID", guid);
                    else
                    {
                        string remapped = scripts.Repair(after);
                        if (remapped != after) Add(path, "SCRIPT_REMAP", "");
                        after = remapped;
                    }
                }
                if (repair && guidRemap != null && ext != ".meta")
                {
                    string remapped = guidRemap.Apply(after, out int count);
                    if (count > 0)
                    {
                        Add(path, "GUID_REMAP", $"Remapped {count} reference(s).");
                        after = remapped;
                    }
                }
                if (shaderSources != null && ext is ".mat" or ".vfx" or ".prefab" or ".unity" or ".asset" &&
                    (after.Contains("4800000", StringComparison.Ordinal) || after.Contains("7200000", StringComparison.Ordinal)))
                {
                    after = shaderSources.Apply(after, out int count);
                    if (count > 0) Add(path, "SHADER_REFERENCE_TYPE", $"Changed {count} reference(s) from type 2 to type 3.");
                }
                if (repair && before != after)
                {
                    if (dryRun) { if (plannedText != null) plannedText[path] = after; }
                    else File.WriteAllText(path, after, encoding);
                }
            });
            if (!repair)
            {
                audit?.Complete(Add);
                if (playerOriginal != null)
                    PlayerAssetChecks.Audit(root, files, playerOriginal, playerBuilt, Add, packageCache);
                if (shimDirs.Length != 0)
                    ShimAudit.Check(root, files, shimDirs, Add);
                if (verifyManifest != null)
                    AssetManifest.Verify(verifyManifest, root, files, Add);
                if (writeManifest != null)
                    AssetManifest.Write(writeManifest, root, files);
            }
            else if (playerOriginal != null)
            {
                PlayerAssetChecks.Repair(root, files, playerOriginal, Add, dryRun, packageCache, plannedText, dryRun ? scripts.PlannedScripts : null);
            }
            var ordered = items.OrderBy(i => i.Code, StringComparer.Ordinal).ThenBy(i => i.Path, StringComparer.Ordinal).ThenBy(i => i.Detail, StringComparer.Ordinal).ToArray();
            var counts = ordered.GroupBy(i => i.Code).Select(g => new AssetCount(g.Key, g.Count())).ToArray();
            var result = new AssetReport(1, repair ? "repair-assets" : "audit-assets", counts, ordered);
            bool coverageFailure = false;
            if (!repair && playerOriginal is { } player)
            {
                int failed = player.FailedContainers.Count;
                var coverage = new OriginalCoverage(player.Decoded + player.Unsupported + failed, player.Decoded, player.Unsupported,
                    failed, player.TruncatedFields, player.AmbiguousMatches);
                result = result with { OriginalCoverage = coverage };
                if (!stdout) Console.WriteLine($"Original containers: scanned {coverage.Scanned}; decoded {coverage.Decoded}; unsupported {coverage.Unsupported}; failed {failed}; truncated MonoBehaviour fields {player.TruncatedFields}; skipped ambiguous matches {player.AmbiguousMatches}");
                coverageFailure = requireOriginalCoverage && (player.Decoded == 0 || failed != 0);
                if (coverageFailure) Console.Error.WriteLine("Original coverage failed. Require a decoded container and no fatal container errors.");
            }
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
            if (stdout)
            {
                Reports.Print(result);
                return ordered.Length == 0 && !coverageFailure ? 0 : 2;
            }
            if (report != null) Reports.Save(report, result);
            foreach (var item in ordered.Where(i => i.Code == "DUMMY_SHADER_PRESENT")) Console.WriteLine($"{item.Path}: {item.Detail}");
            foreach (var count in counts) Console.WriteLine($"{count.Code}: {count.Count}");
            Console.WriteLine($"{(repair ? "Repairs" : "Findings")}: {ordered.Length}");
            return coverageFailure || !repair && ordered.Length != 0 ? 2 : 0;
        }
        catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(e => e is InvalidDataException or ArgumentException))
        {
            throw new InvalidDataException(ex.Flatten().InnerExceptions[0].Message, ex);
        }
        finally { if (stage != null) Directory.Delete(stage, true); }
    }
}

using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace Cpp2Cs.Assets;

sealed class ScriptIndex
{
    const int SourceId = 11500000;
    static readonly Regex GuidLine = new(@"^guid:[ \t]*([a-fA-F0-9]{32})[ \t]*\r?$", RegexOptions.Multiline);
    static readonly Regex Reference = new(@"(?:(?<=^[ \t]*(?:-[ \t]+)?)|(?<=[{,][ \t]*))((?:m_Script|script):[ \t]*)\{[ \t]*fileID:[ \t]*(-?\d+),[ \t]*guid:[ \t]*([0-9a-fA-F]{32}),[ \t]*type:[ \t]*3[ \t]*\}", RegexOptions.Multiline);
    readonly HashSet<string> packageSources = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> libraries = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(string, int), string> targets = [];
    readonly HashSet<string> sources = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (string Assembly, string Namespace, string Class)> plannedScripts = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, (string Assembly, string Namespace, string Class)> PlannedScripts => plannedScripts;

    public static ScriptIndex Load(string raw, string[] projectFiles, string? identityMap, string? code, string? output, bool dryRun = false, string? packageCache = null)
    {
        ScriptIndex index = new();
        var map = identityMap == null ? new ScriptIdentityMap(1, []) : Reports.Load<ScriptIdentityMap>(identityMap);
        if (map.SchemaVersion != 1 || map.Scripts.Any(s => s == null || string.IsNullOrWhiteSpace(s.Assembly) ||
                string.IsNullOrWhiteSpace(s.TypeName) || !Regex.IsMatch(s.DeterministicGuid, @"\A[0-9a-f]{32}\z") || s.FileId11500000 != SourceId) ||
            map.Scripts.DistinctBy(s => s.DeterministicGuid).Count() != map.Scripts.Length ||
            map.Scripts.DistinctBy(s => (s.Assembly, s.Namespace, s.TypeName)).Count() != map.Scripts.Length)
            throw new InvalidDataException("Invalid script identity map.");
        var assemblies = projectFiles.Where(p => p.EndsWith(".dll.meta", StringComparison.OrdinalIgnoreCase)).ToLookup(p => Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(p)), StringComparer.OrdinalIgnoreCase);
        var dlls = assemblies.SelectMany(group => group.Select(path => (group.Key, Guid: ReadGuid(path)))).Where(d => d.Guid != null).ToLookup(d => d.Key, d => d.Guid!, StringComparer.OrdinalIgnoreCase);
        foreach (var group in dlls) index.libraries.UnionWith(group);
        foreach (string meta in AssetPaths.PackageScriptMetas(raw))
        {
            if (meta.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase) && File.Exists(meta[..^5]) && ReadGuid(meta) is string sourceGuid)
                index.packageSources.Add(sourceGuid);
            else if (meta.EndsWith(".dll.meta", StringComparison.OrdinalIgnoreCase) && ReadGuid(meta) is string dllGuid)
                index.libraries.Add(dllGuid);
        }
        if (packageCache != null)
        {
            var deps = BuiltInPackageGuids.TryReadDependencies(raw, out var declared) ? declared : null;
            foreach (string meta in BuiltInPackageGuids.SelectCacheFiles(packageCache, deps))
            {
                if (meta.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase) && File.Exists(meta[..^5]) && ReadGuid(meta) is string sourceGuid)
                    index.packageSources.Add(sourceGuid);
                else if (meta.EndsWith(".dll.meta", StringComparison.OrdinalIgnoreCase) && File.Exists(meta[..^5]) && ReadGuid(meta) is string dllGuid)
                    index.libraries.Add(dllGuid);
            }
        }
        BuiltInPackageGuids.AddDeclared(raw, index.packageSources);
        List<ScriptIdentity> identities = [.. map.Scripts];
        void Bind(string guid, int id, string target)
        {
            if (index.targets.TryGetValue((guid, id), out string? prior) && prior != target)
                throw new InvalidDataException("Ambiguous script reference.");
            index.targets[(guid, id)] = target;
        }
        foreach (string path in projectFiles.Where(p => p.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase)))
            if (File.Exists(path[..^5]) && ReadGuid(path) is string guid) index.sources.Add(guid);
        bool writeFiles = output != null && !dryRun;
        if (identities.Count == 0 && (code == null || (!writeFiles && !dryRun))) return index;
        Dictionary<string, string> rawNamespaces = [];
        string RawNamespace(string path) => rawNamespaces.TryGetValue(path, out string? value) ? value : rawNamespaces[path] = NamespaceOf(path);
        var originals = projectFiles.Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToLookup(Path.GetFileNameWithoutExtension, StringComparer.Ordinal);
        var projectAsmdefs = new Dictionary<string, (string Dir, string Name)>(StringComparer.OrdinalIgnoreCase);
        if (dryRun)
        {
            foreach (string def in projectFiles.Where(p => p.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) && File.Exists(p)))
            {
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllBytes(def));
                    if (json.RootElement.ValueKind == JsonValueKind.Object &&
                        json.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(n.GetString()))
                        projectAsmdefs[Path.GetFullPath(def)] = (Path.GetDirectoryName(Path.GetFullPath(def))!, AssemblyName(n.GetString()!));
                }
                catch (JsonException) { }
            }
        }
        string DestinationAssembly(string destPath) => projectAsmdefs.Values
            .Where(a => AssetPaths.Contains(a.Dir, destPath))
            .OrderByDescending(a => a.Dir.Length)
            .Select(a => a.Name)
            .FirstOrDefault() ?? "Assembly-CSharp";

        if (code != null && (writeFiles || dryRun))
        {
            string stageRoot = output ?? raw;
            string assets = Directory.Exists(Path.Combine(raw, "Assets")) ? Path.Combine(stageRoot, "Assets") : stageRoot;
            var files = AssetPaths.Entries(code).Where(File.Exists).ToHashSet(StringComparer.Ordinal);
            HashSet<string> copied = new(StringComparer.OrdinalIgnoreCase);
            var definitions = new Dictionary<string, string>();
            foreach (string definition in files.Where(p => p.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase)))
            {
                using var json = JsonDocument.Parse(File.ReadAllBytes(definition));
                if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || name.GetString() is not string assembly || string.IsNullOrWhiteSpace(assembly))
                    throw new InvalidDataException("Missing assembly name.");
                definitions.Add(Path.GetDirectoryName(definition)!, assembly);
                string destination = Path.GetFullPath(Path.Combine(assets, "Scripts", Path.GetRelativePath(code, definition)));
                if (writeFiles)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    AssetPaths.CopyWritable(definition, destination, true);
                    if (files.Contains(definition + ".meta")) AssetPaths.CopyWritable(definition + ".meta", destination + ".meta", true);
                    else File.WriteAllText(destination + ".meta", $"fileFormatVersion: 2\nguid: {Reports.Hash(Encoding.UTF8.GetBytes("asmdef:" + assembly))[..32]}\nAssemblyDefinitionImporter:\n  externalObjects: {{}}\n");
                }
                else
                {
                    projectAsmdefs[destination] = (Path.GetDirectoryName(destination)!, AssemblyName(assembly));
                }
            }
            var assemblyNames = map.Scripts.Select(s => AssemblyName(s.Assembly)).Concat(dlls.Select(g => g.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var byName = map.Scripts.ToLookup(s => SourcePaths.Escape(s.TypeName), StringComparer.Ordinal);
            HashSet<string> destinations = new(StringComparer.OrdinalIgnoreCase);
            foreach (string source in files.Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
            {
                string relative = Path.GetRelativePath(code, source);
                string destination = Path.Combine(assets, "Scripts", relative);
                string stem = Path.GetFileNameWithoutExtension(source);
                string type = Regex.Replace(stem, @"~0x[0-9A-F]{8}\z", "");
                if (type != stem) destination = Path.Combine(Path.GetDirectoryName(destination)!, stem, type + ".cs");
                var matches = byName[type].ToArray();
                string? owner = definitions.Where(p => AssetPaths.Contains(p.Key, source)).OrderByDescending(p => p.Key.Length).Select(p => p.Value).FirstOrDefault() ?? relative.Split(Path.DirectorySeparatorChar).SkipLast(1).Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || assemblyNames.Contains(p)).Select(AssemblyName).LastOrDefault();
                string space = NamespaceOf(source);
                matches = matches.Where(s => s.Namespace == space).ToArray();
                if (owner != null) matches = matches.Where(s => AssemblyName(s.Assembly).Equals(owner, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length > 1) throw new InvalidDataException("Ambiguous script source file.");
                string? priorGuid = files.Contains(source + ".meta") ? ReadGuid(source + ".meta") : null;
                string assembly = (owner ?? "Assembly-CSharp") + ".dll";
                string guid = matches.SingleOrDefault()?.DeterministicGuid ?? Reports.Hash(Encoding.UTF8.GetBytes(string.Join('\0', "cpp2cs.script.v1", assembly, space, type)))[..32];
                if (matches.Length == 0) identities.Add(new(assembly, space, type, guid, SourceId));
                if (priorGuid != null) Bind(priorGuid, SourceId, guid);
                var existing = originals[type].Where(p => RawNamespace(p) == space).ToArray();
                string simpleName = WithoutArity(type);
                if (existing.Length == 0 && type != simpleName)
                    existing = originals[simpleName].Where(p => RawNamespace(p) == space).ToArray();
                if (existing.Length > 1)
                {
                    existing = existing.Where(p => Path.GetRelativePath(raw, p).Split(Path.DirectorySeparatorChar).Any(part => AssemblyName(part) == AssemblyName(matches.SingleOrDefault()?.Assembly ?? assembly))).ToArray();
                    if (existing.Length != 1) throw new InvalidDataException("Ambiguous original source file.");
                }
                if (existing.Length == 1) destination = Path.Combine(stageRoot, Path.GetRelativePath(raw, existing[0]));
                if (!destinations.Add(destination)) throw new InvalidDataException("Conflicting script source destinations.");
                if (!copied.Add(guid)) throw new InvalidDataException("Duplicate source script GUID.");
                if (writeFiles)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    AssetPaths.CopyWritable(source, destination, true);
                    string? metadata = priorGuid != null ? source + ".meta" : existing.Length == 1 && File.Exists(existing[0] + ".meta") && ReadGuid(existing[0] + ".meta") != null ? existing[0] + ".meta" : null;
                    if (metadata != null)
                        File.WriteAllText(destination + ".meta", GuidLine.Replace(File.ReadAllText(metadata), m => m.Value.Replace(m.Groups[1].Value, guid, StringComparison.Ordinal)));
                    else File.WriteAllText(destination + ".meta", $"fileFormatVersion: 2\nguid: {guid}\nMonoImporter:\n  externalObjects: {{}}\n  serializedVersion: 2\n  defaultReferences: []\n  executionOrder: 0\n  icon: {{fileID: 0}}\n");
                }
                else
                {
                    if (existing.Length == 1 && File.Exists(existing[0] + ".meta") && ReadGuid(existing[0] + ".meta") is string oldGuid)
                        index.sources.Remove(oldGuid);
                    index.sources.Add(guid);
                    index.plannedScripts[guid] = (DestinationAssembly(destination), space, simpleName);
                }
            }
            if (writeFiles)
            {
                index.sources.Clear();
                if (Directory.Exists(assets))
                    foreach (string meta in AssetPaths.Entries(assets).Where(p => p.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase) && File.Exists(p[..^5])))
                        if (ReadGuid(meta) is string guid) index.sources.Add(guid);
            }
        }
        if (identities.Count == 0) return index;
        var names = identities.ToLookup(s => (s.Namespace, s.TypeName));
        var simpleNames = identities.ToLookup(s => (s.Namespace, WithoutArity(s.TypeName)));
        foreach (var script in identities)
            foreach (string guid in dlls[AssemblyName(script.Assembly)]) Bind(guid, ScriptFileId.For(script.Namespace, script.TypeName), script.DeterministicGuid);
        foreach (string meta in projectFiles.Where(p => p.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase)))
        {
            string source = meta[..^5];
            if (!File.Exists(source) || ReadGuid(meta) is not string guid) continue;
            var key = (RawNamespace(source), Path.GetFileNameWithoutExtension(source));
            var matches = names[key].ToArray();
            if (matches.Length == 0) matches = simpleNames[key].Where(s => !originals[s.TypeName].Any(p => RawNamespace(p) == s.Namespace)).ToArray();
            if (matches.Length > 1) matches = matches.Where(s => Path.GetRelativePath(raw, source).Split(Path.DirectorySeparatorChar).Any(p => AssemblyName(p) == AssemblyName(s.Assembly))).ToArray();
            if (matches.Length != 1) continue;
            string target = matches[0].DeterministicGuid;
            Bind(guid, SourceId, target);
            if ((writeFiles || dryRun) && !index.sources.Contains(target))
            {
                if (writeFiles)
                {
                    string staged = Path.Combine(output!, Path.GetRelativePath(raw, meta));
                    if (!File.Exists(staged[..^5]) || !File.Exists(staged)) continue;
                    File.WriteAllText(staged, GuidLine.Replace(File.ReadAllText(staged), m => m.Value.Replace(m.Groups[1].Value, target, StringComparison.Ordinal)));
                }
                else
                {
                    index.plannedScripts[target] = (DestinationAssembly(source), matches[0].Namespace, WithoutArity(matches[0].TypeName));
                }
                index.sources.Remove(guid);
                index.sources.Add(target);
            }
        }
        return index;
    }

    static string WithoutArity(string name) => Regex.Replace(name, @"`[0-9]+\z", "");
    static string NamespaceOf(string source)
    {
        var match = Regex.Match(File.ReadAllText(source), @"(?m)^\s*namespace\s+(@?\w+(?:\s*\.\s*@?\w+)*)\s*[;{]");
        return string.Join('.', match.Groups[1].Value.Split('.').Select(part => part.Trim().TrimStart('@')));
    }
    static string AssemblyName(string value) => value.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? value[..^4] : value;
    internal static string? ReadGuid(string meta) => GuidLine.Match(File.ReadAllText(meta)) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;

    public string Repair(string yaml) => Reference.Replace(yaml, m =>
        int.TryParse(m.Groups[2].Value, out int id) && id != 0 && targets.TryGetValue((m.Groups[3].Value.ToLowerInvariant(), id), out string? target) && sources.Contains(target) && (id != SourceId || !target.Equals(m.Groups[3].Value, StringComparison.OrdinalIgnoreCase))
            ? $"{m.Groups[1].Value}{{fileID: {SourceId}, guid: {target}, type: 3}}" : m.Value);

    public IEnumerable<string> Missing(string yaml) => Reference.Matches(yaml).Where(m => m.Groups[2].Value != "0" && !(m.Groups[2].Value == "11500000" ? sources.Contains(m.Groups[3].Value) || packageSources.Contains(m.Groups[3].Value) : libraries.Contains(m.Groups[3].Value))).Select(m => m.Groups[3].Value.ToLowerInvariant()).Distinct(StringComparer.Ordinal);
}

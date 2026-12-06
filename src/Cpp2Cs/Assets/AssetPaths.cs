using System.Runtime.InteropServices;

namespace Cpp2Cs.Assets;

static class AssetPaths
{
    [DllImport("libSystem.B.dylib", EntryPoint = "clonefile")]
    static extern int CloneFile(string source, string destination, uint flags);

    public static string Resolve(string path, int links = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (links > 40) throw new InvalidDataException("Too many links in an asset path.");
        if (!Path.IsPathFullyQualified(path))
        {
            string prefix = Path.GetPathRoot(path)!;
            string directory = prefix.Length == 0 ? Environment.CurrentDirectory : Path.GetFullPath(prefix);
            path = Path.Combine(directory, path[prefix.Length..]);
        }
        string root = Path.GetPathRoot(path)!;
        string current = root;
        foreach (var part in path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") { current = Path.GetDirectoryName(current) ?? root; continue; }
            string next = Path.Combine(current, part);
            var target = new FileInfo(next).LinkTarget;
            current = target == null ? next : Resolve(Path.Combine(current, target), links + 1);
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    public static bool Contains(string directory, string path)
    {
        directory = directory.Normalize();
        path = path.Normalize();
        return path.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static string DirectoryInput(string path)
    {
        string full = Resolve(path);
        if (!Directory.Exists(full)) throw new InvalidDataException("An input directory does not exist.");
        return full;
    }

    public static IEnumerable<string> PackageScriptMetas(string project)
    {
        string packages = Path.Combine(project, "Packages");
        string library = Path.Combine(project, "Library");
        string cache = Path.Combine(library, "PackageCache");
        foreach (string directory in new[] { packages, library, cache })
            if (new DirectoryInfo(directory).LinkTarget != null)
                throw new InvalidDataException("Use package directories without links.");

        foreach (string directory in new[] { packages, cache }.Where(Directory.Exists))
            foreach (string entry in Entries(directory, package: true))
                if (entry.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase) || entry.EndsWith(".dll.meta", StringComparison.OrdinalIgnoreCase))
                    yield return entry;
    }

    public static IEnumerable<string> Entries(string directory, bool package = false)
    {
        Stack<string> pending = new();
        pending.Push(directory);
        while (pending.TryPop(out var parent))
            foreach (var entry in new DirectoryInfo(parent).EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Remove links from the input tree before processing assets.");
                if (entry.Attributes.HasFlag(FileAttributes.Directory))
                {
                    if (package && (entry.Name.StartsWith('.') || entry.Name.EndsWith('~'))) continue;
                    pending.Push(entry.FullName);
                    if (package) continue;
                }
                yield return entry.FullName;
            }
    }

    public static string[] ProjectFiles(string project)
    {
        return new[] { "Assets", "ProjectSettings" }.Select(name => Path.Combine(project, name))
            .Where(Directory.Exists).SelectMany(dir =>
            {
                if (new DirectoryInfo(dir).LinkTarget != null) throw new InvalidDataException("Use project directories without links.");
                return Entries(dir).Where(File.Exists);
            }).ToArray();
    }

    public static void CopyProject(string raw, string stage)
    {
        Parallel.ForEach(Entries(raw), path =>
        {
            string destination = Path.Combine(stage, Path.GetRelativePath(raw, path));
            if (Directory.Exists(path)) { Directory.CreateDirectory(destination); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            CopyWritable(path, destination);
        });
    }

    public static void CopyWritable(string source, string destination, bool overwrite = false)
    {
        bool cloned = false;
        if (OperatingSystem.IsMacOS() && !overwrite)
        {
            try { cloned = CloneFile(source, destination, 1u) == 0; }
            catch (EntryPointNotFoundException) { }
        }
        if (!cloned) File.Copy(source, destination, overwrite);
        var attributes = File.GetAttributes(destination);
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Do not stage linked files.");
        if (attributes.HasFlag(FileAttributes.ReadOnly))
            File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
    }
}

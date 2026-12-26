using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Cpp2Cs;

sealed record CheckProject(CSharpCompilation Compilation, string[] Primary, ImmutableDictionary<string, SyntaxTree> Trees,
    ImmutableHashSet<string> UnsafeFiles, bool InferUnsafe, bool SingleFile)
{
    public static CheckProject Create(CSharpCompilation compilation, string[] primary, bool inferUnsafe = false, bool singleFile = false) =>
        new(compilation, primary, ImmutableDictionary<string, SyntaxTree>.Empty, [], inferUnsafe, singleFile);

    internal static bool UsesUnsafe(SyntaxTree tree) => tree.GetRoot().DescendantTokens().Any(t => t.IsKind(SyntaxKind.UnsafeKeyword));

    public CheckProject Update(Dictionary<string, string> changes, bool replaceAll)
    {
        var trees = Trees;
        var compilation = Compilation;
        var unsafeFiles = UnsafeFiles;
        foreach (var (path, text) in changes)
        {
            var source = SourceText.From(text);
            if (trees.TryGetValue(path, out var prior) && prior.GetText().ContentEquals(source)) continue;
            var tree = CSharpSyntaxTree.ParseText(source);
            if (InferUnsafe && UsesUnsafe(tree)) unsafeFiles = unsafeFiles.Add(path);
            else unsafeFiles = unsafeFiles.Remove(path);
            if (prior != null) compilation = compilation.ReplaceSyntaxTree(prior, tree);
            trees = trees.SetItem(path, tree);
        }
        if (replaceAll)
        {
            if (Primary.Except(changes.Keys).FirstOrDefault() is string missing)
                throw new InvalidDataException($"Missing candidate source: {missing}.");
            trees = trees.RemoveRange(trees.Keys.Except(changes.Keys));
            unsafeFiles = unsafeFiles.Intersect(trees.Keys);
        }
        if (trees.Count != Trees.Count || replaceAll && trees.Keys.Except(Trees.Keys).Any())
        {
            if (SingleFile && trees.Count != 1) throw new InvalidDataException("Unsupported additional source file.");
            if (trees.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != trees.Count)
                throw new InvalidDataException("Ambiguous case-insensitive source file collision.");
            var extra = trees.Keys.Except(Primary).OrderBy(p => Path.ChangeExtension(p, null), StringComparer.Ordinal);
            compilation = compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(Primary.Concat(extra).Select(p => trees[p]));
        }
        if (InferUnsafe) compilation = compilation.WithOptions(compilation.Options.WithAllowUnsafe(unsafeFiles.Count != 0));
        return new(compilation, Primary, trees, unsafeFiles, InferUnsafe, SingleFile);
    }
}

sealed record CheckSources(string Root, ImmutableDictionary<string, CheckProject> Projects)
{
    public CheckSources Update(Dictionary<string, string>? files, string[]? paths, bool reload)
    {
        if (!reload && files == null && paths == null) return this;
        if (Projects.Count == 0) throw new InvalidDataException("Source edits require --in.");
        bool all = reload && paths == null;
        var changes = new Dictionary<string, Dictionary<string, string>>();
        void Add(string path, string? text)
        {
            string[] parts = path.Split('/');
            if (parts.Length < 2 || parts.Any(p => p is "" or "." or "..") || path.Contains('\\') || path.Contains(':') ||
                Path.IsPathRooted(path) || !path.EndsWith(".cs", StringComparison.Ordinal) || !Projects.ContainsKey(parts[0]))
                throw new InvalidDataException("Use a relative .cs path under a selected image directory.");
            string full = Path.Combine(Root, path);
            AssemblyRecovery.RejectSymlinkChain(Root, full, isFile: true);
            if (!changes.TryGetValue(parts[0], out var edits)) changes.Add(parts[0], edits = []);
            if (!edits.TryAdd(path, text ?? File.ReadAllText(full))) throw new InvalidDataException("Duplicate source path.");
        }
        if (all)
        {
            foreach (string folder in Projects.Keys)
            {
                changes.Add(folder, []);
                foreach (string file in AssemblyRecovery.EnumerateVerifiedSourceFiles(Root, Path.Combine(Root, folder)))
                    Add(Path.GetRelativePath(Root, file).Replace(Path.DirectorySeparatorChar, '/'), null);
            }
        }
        if (paths != null) foreach (string path in paths) Add(path, null);
        if (files != null) foreach (var (path, text) in files) Add(path, text);
        var projects = Projects;
        foreach (var (folder, edits) in changes)
            projects = projects.SetItem(folder, projects[folder].Update(edits, all));
        return this with { Projects = projects };
    }
}

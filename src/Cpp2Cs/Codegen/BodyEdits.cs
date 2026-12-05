using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs;

sealed record BodyScope(HashSet<string> Selected)
{
    public Dictionary<string, string> Retained { get; } = new(StringComparer.Ordinal);
}

static class BodyEdits
{
    public const string ScopeMarker = " { ; }";
    const string RemovedLocal = "removed-local";

    static SyntaxNode? Body(SyntaxNode member) => member switch
    {
        BaseMethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody,
        AccessorDeclarationSyntax a => (SyntaxNode?)a.Body ?? a.ExpressionBody,
        _ => null
    };
    static SyntaxNode[] Members(SyntaxNode root) => root.DescendantNodes().Where(m => Body(m) != null).ToArray();
    static SyntaxNode WithBody(SyntaxNode member, BlockSyntax? body) => member switch
    {
        BaseMethodDeclarationSyntax m => m.WithBody(body).WithExpressionBody(null).WithSemicolonToken(default),
        AccessorDeclarationSyntax a => a.WithBody(body).WithExpressionBody(null).WithSemicolonToken(default),
        _ => throw new InvalidDataException("Missing body declaration.")
    };
    static string TypePath(SyntaxNode node) => string.Join("/", node.Ancestors().OfType<TypeDeclarationSyntax>().Select(t => t.Identifier.Text + t.TypeParameterList));
    static string Key(SyntaxNode member)
    {
        string property = member is AccessorDeclarationSyntax && member.Parent?.Parent is BasePropertyDeclarationSyntax p ? p.WithAccessorList(null).NormalizeWhitespace().ToString() : "";
        return TypePath(member) + ":" + property + ":" + WithBody(member, null).NormalizeWhitespace().ToString();
    }
    public static BodyScope Scope(SyntaxTree tree) => new(Members(tree.GetRoot()).Where(m => Body(m) is BlockSyntax { Statements: [EmptyStatementSyntax] }).Select(Key).ToHashSet(StringComparer.Ordinal));

    public static string[] Hashes(SyntaxTree tree, SyntaxTree declarations, BodyScope? scope, string[] localNames)
    {
        var current = Members(tree.GetRoot());
        var slots = Members(declarations.GetRoot());
        string Hash(SyntaxNode member) => scope?.Retained.GetValueOrDefault(Key(member)) ?? Reports.Digest(Body(member)!.ToString());
        if (current.Length == slots.Length) return current.Select(Hash).ToArray();
        var encoded = localNames.Select(n => Declarations.Id(n)[1..]).ToHashSet(StringComparer.Ordinal);
        var present = current.OfType<MethodDeclarationSyntax>().Where(m => encoded.Contains(m.Identifier.ValueText)).Select(Key).ToHashSet(StringComparer.Ordinal);
        var history = new string[slots.Length];
        int next = 0;
        for (int i = 0; i < slots.Length; i++)
            if (slots[i] is MethodDeclarationSyntax m && encoded.Contains(m.Identifier.ValueText) && !present.Contains(Key(m))) history[i] = RemovedLocal;
            else if (next < current.Length) history[i] = Hash(current[next++]);
            else throw new InvalidDataException("Declaration edit conflict.");
        if (next != current.Length) throw new InvalidDataException("Declaration edit conflict.");
        return history;
    }

    public static SyntaxTree Merge(SyntaxTree current, SyntaxTree scaffold, SyntaxTree generated, SyntaxTree selected, string[] localNames, string[]? recorded, BodyScope? scope)
    {
        var root = current.GetRoot();
        var members = root.DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();
        HashSet<SyntaxNode> regenerated = [];
        HashSet<string> omitted = [];
        var slots = Members(scaffold.GetRoot());
        var old = Members(root);
        bool indexed = recorded?.Length == slots.Length;
        if (indexed && recorded != null && recorded.Contains(RemovedLocal))
        {
            var names = localNames.Select(n => Declarations.Id(n)[1..]).ToHashSet(StringComparer.Ordinal);
            for (int i = 0; i < slots.Length; i++)
                if (recorded[i] == RemovedLocal)
                {
                    if (slots[i] is not MethodDeclarationSyntax m || !names.Contains(m.Identifier.ValueText)) throw new InvalidDataException("Invalid removed local-function slot.");
                    omitted.Add(Key(m));
                }
            recorded = recorded.Where(h => h != RemovedLocal).ToArray();
        }
        var declarations = slots.OfType<MethodDeclarationSyntax>().ToArray();
        foreach (string name in localNames)
        {
            int delimiter = name.IndexOf(">g__", StringComparison.Ordinal), end = name.LastIndexOf('|');
            if (delimiter < 2 || end <= delimiter + 4 || name[0] != '<') continue;
            string encoded = Declarations.Id(name)[1..];
            // Older ownership files omitted removed slots instead of marking them.
            if (!indexed && recorded?.Length == old.Length && scope != null)
                foreach (var stub in declarations.Where(m => m.Identifier.ValueText == encoded && !scope.Selected.Contains(Key(m))))
                {
                    string type = TypePath(stub);
                    if (!members.Any(m => m.Identifier.ValueText == encoded && TypePath(m) == type)) omitted.Add(Key(stub));
                }
            foreach (var owner in members.Where(m => m.Identifier.ValueText == name[1..delimiter] && m.Body != null && m.Body.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Any(f => f.Identifier.ValueText == name[(delimiter + 4)..end])))
            {
                string type = TypePath(owner);
                if (members.Any(m => m.Identifier.ValueText == encoded && TypePath(m) == type)) continue;
                if (!indexed) omitted.UnionWith(declarations.Where(m => m.Identifier.ValueText == encoded && TypePath(m) == type).Select(Key));
                regenerated.Add(owner);
            }
        }
        SyntaxNode Project(SyntaxTree tree)
        {
            var node = tree.GetRoot();
            return omitted.Count == 0 ? node : node.RemoveNodes(node.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => omitted.Contains(Key(m))), SyntaxRemoveOptions.KeepNoTrivia)!;
        }
        var shape = Project(scaffold);
        var placeholders = Members(shape);
        var accepted = Members(Project(generated));
        var proposed = Members(Project(selected));
        if (old.Length != placeholders.Length || old.Length != accepted.Length || old.Length != proposed.Length) throw new InvalidDataException("Source edit conflict.");
        var indexes = old.Select((node, index) => (node, index)).ToDictionary(p => p.node, p => p.index);
        var structure = root.ReplaceNodes(old, (node, _) => WithBody(node, (BlockSyntax)Body(placeholders[indexes[node]])!));
        if (structure.NormalizeWhitespace().ToString() != shape.NormalizeWhitespace().ToString()) throw new InvalidDataException("Declaration edit conflict.");
        Dictionary<SyntaxNode, SyntaxNode> changes = [];
        for (int i = 0; i < old.Length; i++)
        {
            string? prior = recorded?.Length == old.Length ? recorded[i] : null;
            if (scope != null && !scope.Selected.Contains(Key(placeholders[i])))
            {
                scope.Retained[Key(old[i])] = prior ?? "";
                continue;
            }
            string source = Body(old[i])!.ToString(), placeholder = Body(placeholders[i])!.ToString();
            if (source != placeholder && prior != Reports.Digest(source)) throw new InvalidDataException("Source edit conflict.");
            var replacement = (BlockSyntax)Body(proposed[i])!;
            if (regenerated.Contains(old[i]) || source == Body(accepted[i])!.ToString() || replacement.ToString() == placeholder) continue;
            changes.Add(old[i], WithBody(old[i], replacement.WithTriviaFrom(Body(old[i])!)));
        }
        return changes.Count == 0 ? current : current.WithRootAndOptions(root.ReplaceNodes(changes.Keys, (node, _) => changes[node]), current.Options);
    }
}

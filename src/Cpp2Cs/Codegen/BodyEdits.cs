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
    public static string Key(SyntaxNode member)
    {
        string property = member is AccessorDeclarationSyntax && member.Parent?.Parent is BasePropertyDeclarationSyntax p ? p.WithAccessorList(null).NormalizeWhitespace().ToString() : "";
        return TypePath(member) + ":" + property + ":" + WithBody(member, null).NormalizeWhitespace().ToString();
    }
    public static BodyScope Scope(SyntaxTree tree) => new(Members(tree.GetRoot()).Where(m => Body(m) is BlockSyntax { Statements: [EmptyStatementSyntax] }).Select(Key).ToHashSet(StringComparer.Ordinal));

    static bool Removed(string value) => value == RemovedLocal || value.StartsWith(RemovedLocal + ":", StringComparison.Ordinal);

    static string LocalRecord(MethodDeclarationSyntax slot, SyntaxNode[] members, string[] localNames, out MethodDeclarationSyntax[] owners)
    {
        string name = localNames.First(n => Declarations.Id(n)[1..] == slot.Identifier.ValueText);
        int delimiter = name.IndexOf(">g__", StringComparison.Ordinal), end = name.LastIndexOf('|');
        if (delimiter < 2 || end <= delimiter + 4 || name[0] != '<') throw new InvalidDataException("Invalid local-function name.");
        string parent = name[1..delimiter], local = name[(delimiter + 4)..end];
        owners = members.OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == parent && TypePath(m) == TypePath(slot)).ToArray();
        return RemovedLocal + ":" + Reports.Digest(owners.SelectMany(m => m.DescendantNodes().OfType<LocalFunctionStatementSyntax>()
            .Where(f => f.Identifier.ValueText == local).Select(f => new[] { Key(m), f.ToString() })));
    }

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
            if (slots[i] is MethodDeclarationSyntax m && encoded.Contains(m.Identifier.ValueText) && !present.Contains(Key(m))) history[i] = scope?.Retained.GetValueOrDefault(Key(m)) ?? LocalRecord(m, current, localNames, out _);
            else if (next < current.Length) history[i] = Hash(current[next++]);
            else throw new InvalidDataException("Declaration edit conflict.");
        if (next != current.Length) throw new InvalidDataException("Declaration edit conflict.");
        return history;
    }

    public static SyntaxTree Merge(SyntaxTree current, SyntaxTree scaffold, SyntaxTree generated, SyntaxTree selected, string[] localNames, string[]? recorded, BodyScope? scope, BodyScope? replacement = null)
    {
        static IEnumerable<VariableDeclaratorSyntax> Fields(SyntaxTree tree) => tree.GetRoot().DescendantNodes()
            .OfType<FieldDeclarationSyntax>().Where(f => !f.Modifiers.Any(SyntaxKind.StaticKeyword) && !f.Modifiers.Any(SyntaxKind.ConstKeyword))
            .SelectMany(f => f.Declaration.Variables);
        static string FieldKey(VariableDeclaratorSyntax field) => TypePath(field) + ":" + field.Identifier.Text;
        var defaults = Fields(generated).Where(f => f.Initializer != null).ToDictionary(FieldKey, f => f.Initializer!);
        if (defaults.Count != 0)
        {
            var present = Fields(current).Where(f => f.Initializer != null).Select(FieldKey).ToHashSet();
            var proposedDefaults = Fields(selected).Where(f => f.Initializer != null).Select(FieldKey).ToHashSet();
            var stubTypes = current.GetRoot().DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                .Where(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword) && IsScaffoldThrow(c.Body)).Select(TypePath).ToHashSet();
            SyntaxTree ApplyDefaults(SyntaxTree tree)
            {
                var targets = Fields(tree).Where(f => f.Initializer == null && defaults.ContainsKey(FieldKey(f)) &&
                    (present.Contains(FieldKey(f)) || replacement == null && proposedDefaults.Contains(FieldKey(f)) && stubTypes.Contains(TypePath(f))));
                var updated = tree.GetRoot().ReplaceNodes(targets, (f, _) => f.WithInitializer(defaults[FieldKey(f)].WithLeadingTrivia(SyntaxFactory.Space)));
                return tree.WithRootAndOptions(updated, tree.Options);
            }
            scaffold = ApplyDefaults(scaffold);
            current = ApplyDefaults(current);
        }
        var root = current.GetRoot();
        var members = root.DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();
        HashSet<SyntaxNode> regenerated = [];
        HashSet<string> omitted = [];
        HashSet<SyntaxNode> legacyOwners = [];
        var slots = Members(scaffold.GetRoot());
        var old = Members(root);
        bool indexed = recorded?.Length == slots.Length;
        if (indexed && recorded != null && recorded.Any(Removed))
        {
            var names = localNames.Select(n => Declarations.Id(n)[1..]).ToHashSet(StringComparer.Ordinal);
            for (int i = 0; i < slots.Length; i++)
                if (Removed(recorded[i]))
                {
                    if (slots[i] is not MethodDeclarationSyntax m || !names.Contains(m.Identifier.ValueText)) throw new InvalidDataException("Invalid removed local-function slot.");
                    string key = Key(m);
                    omitted.Add(key);
                    string local = LocalRecord(m, old, localNames, out var owners);
                    if (recorded[i] == RemovedLocal) legacyOwners.UnionWith(owners);
                    if (scope != null && !scope.Selected.Contains(key)) scope.Retained[key] = recorded[i];
                    if (replacement != null && owners.Any(o => replacement.Selected.Contains(Key(o))) && recorded[i] != RemovedLocal && recorded[i] != local)
                        throw new InvalidDataException("Source edit conflict.");
                }
            recorded = recorded.Where(h => !Removed(h)).ToArray();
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
        const string scaffoldThrow = "throw new global::System.NotImplementedException();";
        static bool IsScaffoldThrow(SyntaxNode? body) => body is BlockSyntax { Statements: [ThrowStatementSyntax t] } && t.NormalizeWhitespace().ToString() == scaffoldThrow;
        if (recorded == null || recorded.Length == 0)
        {
            var shapeEvents = shape.DescendantNodes().OfType<EventFieldDeclarationSyntax>()
                .Where(e => e.Declaration.Variables.Count == 1)
                .ToDictionary(e => TypePath(e) + ":" + e.Declaration.Variables[0].Identifier.Text, e => e, StringComparer.Ordinal);
            if (shapeEvents.Count != 0)
            {
                Dictionary<SyntaxNode, SyntaxNode> eventReplacements = [];
                foreach (var evDecl in root.DescendantNodes().OfType<EventDeclarationSyntax>())
                {
                    string evKey = TypePath(evDecl) + ":" + evDecl.Identifier.Text;
                    if (!shapeEvents.TryGetValue(evKey, out var targetEvent)) continue;
                    if (evDecl.AccessorList is not { Accessors: { Count: 2 } accs } || !accs.All(a => IsScaffoldThrow(a.Body))) continue;
                    if (scope != null && accs.Any(a => !scope.Selected.Contains(Key(a)))) continue;
                    eventReplacements.Add(evDecl, targetEvent.WithTriviaFrom(evDecl));
                }
                if (eventReplacements.Count != 0)
                {
                    root = root.ReplaceNodes(eventReplacements.Keys, (n, _) => eventReplacements[n]);
                    old = Members(root);
                }
            }
            var shapeCtors = shape.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                .ToDictionary(c => TypePath(c) + ":" + (c.Modifiers.Any(SyntaxKind.StaticKeyword) ? "static:" : "") + c.Identifier.Text + c.ParameterList.NormalizeWhitespace().ToString(), c => c, StringComparer.Ordinal);
            if (shapeCtors.Count != 0)
            {
                Dictionary<SyntaxNode, SyntaxNode> ctorReplacements = [];
                foreach (var ctorDecl in root.DescendantNodes().OfType<ConstructorDeclarationSyntax>())
                {
                    if (!IsScaffoldThrow(ctorDecl.Body)) continue;
                    string ctorKey = TypePath(ctorDecl) + ":" + (ctorDecl.Modifiers.Any(SyntaxKind.StaticKeyword) ? "static:" : "") + ctorDecl.Identifier.Text + ctorDecl.ParameterList.NormalizeWhitespace().ToString();
                    if (!shapeCtors.TryGetValue(ctorKey, out var targetCtor)) continue;
                    string curInit = ctorDecl.Initializer?.NormalizeWhitespace().ToString() ?? "";
                    string targetInit = targetCtor.Initializer?.NormalizeWhitespace().ToString() ?? "";
                    if (curInit != targetInit)
                        ctorReplacements.Add(ctorDecl, ctorDecl.WithInitializer(targetCtor.Initializer));
                }
                if (ctorReplacements.Count != 0)
                {
                    root = root.ReplaceNodes(ctorReplacements.Keys, (n, _) => ctorReplacements[n]);
                    old = Members(root);
                }
            }
        }
        var placeholders = Members(shape);
        var accepted = Members(Project(generated));
        var proposed = Members(Project(selected));
        if (old.Length != placeholders.Length || old.Length != accepted.Length || old.Length != proposed.Length) throw new InvalidDataException("Source edit conflict.");
        var indexes = old.Select((node, index) => (node, index)).ToDictionary(p => p.node, p => p.index);
        var structure = root.ReplaceNodes(old, (node, _) => WithBody(node, (BlockSyntax)Body(placeholders[indexes[node]])!));
        if (structure.ContainsDirectives || !SyntaxFactory.AreEquivalent(structure, shape))
            throw new InvalidDataException("Declaration edit conflict.");
        Dictionary<SyntaxNode, SyntaxNode> changes = [];
        for (int i = 0; i < old.Length; i++)
        {
            string? prior = recorded?.Length == old.Length ? recorded[i] : null;
            if (scope != null && !scope.Selected.Contains(Key(placeholders[i])))
            {
                scope.Retained[Key(old[i])] = prior ?? "";
                continue;
            }
            if (replacement?.Selected.Contains(Key(placeholders[i])) == true)
            {
                if (scope != null) scope.Retained[Key(old[i])] = prior ?? "";
                if ((legacyOwners.Contains(old[i]) || !indexed && regenerated.Contains(old[i])) && prior != Reports.Digest(Body(old[i])!.ToString()))
                    throw new InvalidDataException("Source edit conflict.");
                continue;
            }
            string source = Body(old[i])!.ToString(), placeholder = Body(placeholders[i])!.ToString();
            if (source != placeholder && prior != Reports.Digest(source)) throw new InvalidDataException("Source edit conflict.");
            if (replacement != null) continue;
            var proposedBody = (BlockSyntax)Body(proposed[i])!;
            if (regenerated.Contains(old[i]) || source == Body(accepted[i])!.ToString() || proposedBody.ToString() == placeholder) continue;
            changes.Add(old[i], WithBody(old[i], proposedBody.WithTriviaFrom(Body(old[i])!)));
        }
        return changes.Count == 0 ? current : current.WithRootAndOptions(root.ReplaceNodes(changes.Keys, (node, _) => changes[node]), current.Options);
    }
}

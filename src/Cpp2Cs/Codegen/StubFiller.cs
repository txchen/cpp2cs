using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Cpp2Cs;

sealed record StubEdit(int TreeIndex, SyntaxNode Original, SyntaxNode Replacement, string[] Keys, string Tier);

sealed record LiftedStub(
    int MethodIndex,
    string Key,
    string OwnerName,
    IMethodSymbol Declaration,
    MethodSignature Signature,
    string Body,
    string? Initializer,
    string Tier);

sealed record FieldLikeEventStub(
    string OwnerName,
    string EventName,
    bool IsStatic,
    string Type,
    string AddKey,
    string RemoveKey,
    string Tier);

static class StubFiller
{
    public static List<StubEdit> Plan(
        CSharpCompilation baseline,
        IReadOnlyList<SyntaxTree> trees,
        IReadOnlyList<LiftedStub> liftedMethods,
        IReadOnlyList<FieldLikeEventStub> fieldLikeEvents,
        Metadata catalog,

        Func<string, bool> isSelected)
    {
        var methodLookup = liftedMethods
            .Where(m => isSelected(m.Key))
            .ToLookup(m => (m.OwnerName, m.Declaration.MetadataName, m.Declaration.IsStatic));
        var eventLookup = fieldLikeEvents
            .Where(e => isSelected(e.AddKey) && isSelected(e.RemoveKey))
            .ToDictionary(e => (e.OwnerName, e.EventName));

        List<StubEdit> edits = [];
        for (int treeIndex = 0; treeIndex < trees.Count; treeIndex++)
        {
            var tree = trees[treeIndex];
            var model = baseline.GetSemanticModel(tree);
            var root = tree.GetRoot();
            string eol = DetectEol(tree.GetText().ToString());
            HashSet<SyntaxNode> collapsedEvents = [];

            foreach (var evDecl in root.DescendantNodes().OfType<EventDeclarationSyntax>())
            {
                if (evDecl.ExplicitInterfaceSpecifier != null || evDecl.AccessorList == null) continue;
                if (model.GetDeclaredSymbol(evDecl) is not IEventSymbol evSym) continue;
                string ownerName = DeclarationJoin.NativeName(evSym.ContainingType);
                if (!eventLookup.TryGetValue((ownerName, evSym.Name), out var evStub) ||
                    evSym.IsStatic != evStub.IsStatic || DeclarationJoin.NativeName(evSym.Type) != evStub.Type) continue;
                var accessors = evDecl.AccessorList.Accessors;
                if (accessors.Count != 2 || HasNotes(evDecl) || accessors.Any(a => a.AttributeLists.Count != 0)) continue;
                var addAcc = accessors.SingleOrDefault(a => a.IsKind(SyntaxKind.AddAccessorDeclaration));
                var remAcc = accessors.SingleOrDefault(a => a.IsKind(SyntaxKind.RemoveAccessorDeclaration));
                if (addAcc == null || remAcc == null || !IsExactStub(addAcc, model) || !IsExactStub(remAcc, model)) continue;
                if (evSym.ContainingType.GetMembers(evSym.Name).OfType<IFieldSymbol>().Any()) continue;

                var fieldDecl = SyntaxFactory.EventFieldDeclaration(
                    evDecl.AttributeLists,
                    evDecl.Modifiers,
                    SyntaxFactory.VariableDeclaration(
                        evDecl.Type.WithoutTrailingTrivia().WithTrailingTrivia(SyntaxFactory.Space),
                        SyntaxFactory.SingletonSeparatedList(SyntaxFactory.VariableDeclarator(evDecl.Identifier.WithoutTrivia()))))
                    .WithEventKeyword(evDecl.EventKeyword)
                    .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken))
                    .WithLeadingTrivia(evDecl.GetLeadingTrivia())
                    .WithTrailingTrivia(evDecl.GetTrailingTrivia());
                edits.Add(new(treeIndex, evDecl, fieldDecl, [evStub.AddKey, evStub.RemoveKey], evStub.Tier));
                collapsedEvents.Add(evDecl);
            }

            foreach (var node in root.DescendantNodes())
            {
                if (node is not (MethodDeclarationSyntax or ConstructorDeclarationSyntax or AccessorDeclarationSyntax))
                    continue;
                if (node is AccessorDeclarationSyntax acc && acc.Parent?.Parent is EventDeclarationSyntax parentEv && collapsedEvents.Contains(parentEv))
                    continue;
                if (!IsExactStub(node, model) || node.ContainsDirectives && node.DescendantTrivia().Any(t => t.IsDirective &&
                    (node.Span.Contains(t.Span) || t.Kind() is not (SyntaxKind.RegionDirectiveTrivia or SyntaxKind.EndRegionDirectiveTrivia)))) continue;
                if (model.GetDeclaredSymbol(node) is not IMethodSymbol declared) continue;
                string ownerName = DeclarationJoin.NativeName(declared.ContainingType);
                var matches = methodLookup[(ownerName, declared.MetadataName, declared.IsStatic)]
                    .Where(c => MatchesDeclaration(declared, c, catalog))
                    .Take(2)
                    .ToArray();
                if (matches is not [var candidate]) continue;

                string indent = LeadingIndent(node);
                var newBlock = ParseFormattedBlock(candidate.Body, indent, eol);
                if (newBlock == null) continue;

                SyntaxNode? replacement = node switch
                {
                    MethodDeclarationSyntax m => ReplaceMethodBody(m, newBlock),
                    AccessorDeclarationSyntax a => ReplaceAccessorBody(a, newBlock),
                    ConstructorDeclarationSyntax c => ReplaceConstructorBody(c, newBlock, candidate.Initializer, model),
                    _ => null
                };
                if (replacement == null) continue;
                edits.Add(new(treeIndex, node, replacement, [candidate.Key], candidate.Tier));
            }
        }
        return edits;
    }

    internal static bool MatchesDeclaration(IMethodSymbol declared, LiftedStub candidate, Metadata catalog)
    {
        var row = catalog.Methods[candidate.MethodIndex];
        int arity = row.Container < 0 ? 0 : catalog.Containers[row.Container].Parameters.Count;
        if (declared.Arity != arity || declared.Parameters.Length != row.Parameters.Count ||
            !DeclarationJoin.Matches(declared, candidate.Declaration, candidate.Signature)) return false;
        foreach (var p in declared.Parameters)
            if (p.Name != candidate.Declaration.Parameters[p.Ordinal].Name ||
                p.Name != catalog.Parameters[row.Parameters.Start + p.Ordinal].Name) return false;
        return true;
    }

    static bool HasNotes(SyntaxNode node) => node.DescendantTrivia(node.Span).Any(t =>
        !t.IsKind(SyntaxKind.WhitespaceTrivia) && !t.IsKind(SyntaxKind.EndOfLineTrivia));

    public static SyntaxTree Apply(SyntaxTree original, IReadOnlyList<StubEdit> treeEdits)
    {
        if (treeEdits.Count == 0) return original;
        var map = treeEdits.ToDictionary(e => e.Original, e => e.Replacement);
        var updated = original.GetRoot().ReplaceNodes(map.Keys, (node, _) => map[node]);
        return original.WithRootAndOptions(updated, original.Options);
    }

    public static bool IsExactStub(SyntaxNode member, SemanticModel model) => member switch
    {
        BaseMethodDeclarationSyntax m => m.Body != null ? IsExactStubBlock(m.Body, model) : IsExactStubArrow(m.ExpressionBody, model),
        AccessorDeclarationSyntax a => a.Body != null ? IsExactStubBlock(a.Body, model) : IsExactStubArrow(a.ExpressionBody, model),
        _ => false
    };

    static bool IsExactStubBlock(BlockSyntax block, SemanticModel model)
    {
        if (block.Statements is [ThrowStatementSyntax { Expression: { } expr }])
            return IsNotImplementedCreation(expr, model);
        return block.Parent is AccessorDeclarationSyntax accessor &&
            block.Statements is [
                ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment },
                ThrowStatementSyntax { Expression: { } exception }] &&
            assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
            assignment.Left is IdentifierNameSyntax { Identifier.Text: "_" } &&
            assignment.Right is FieldExpressionSyntax &&
            model.GetOperation(assignment) is ISimpleAssignmentOperation
            {
                Target: IDiscardOperation,
                Value: IFieldReferenceOperation { Field.AssociatedSymbol: IPropertySymbol property }
            } &&
            SymbolEqualityComparer.Default.Equals(property, model.GetDeclaredSymbol(accessor)?.AssociatedSymbol) &&
            IsNotImplementedCreation(exception, model);
    }

    static bool IsExactStubArrow(ArrowExpressionClauseSyntax? arrow, SemanticModel model) =>
        arrow?.Expression is ThrowExpressionSyntax { Expression: { } expr } && IsNotImplementedCreation(expr, model);

    static bool IsNotImplementedCreation(ExpressionSyntax expr, SemanticModel model)
    {
        bool validShape = expr is ObjectCreationExpressionSyntax { ArgumentList: null or { Arguments.Count: 0 }, Initializer: null }
            or ImplicitObjectCreationExpressionSyntax { ArgumentList.Arguments.Count: 0, Initializer: null };
        if (!validShape) return false;
        var type = model.GetTypeInfo(expr).Type;
        return type != null && type.ToDisplayString() == "System.NotImplementedException";
    }

    static bool IsStubInitializer(ConstructorInitializerSyntax init, SemanticModel model) =>
        init.DescendantNodes().OfType<ThrowExpressionSyntax>().Any(t => IsNotImplementedCreation(t.Expression, model));

    static MethodDeclarationSyntax ReplaceMethodBody(MethodDeclarationSyntax m, BlockSyntax newBlock)
    {
        var oldBody = (SyntaxNode?)m.Body ?? m.ExpressionBody!;
        var block = AlignBlockTrivia(newBlock, oldBody);
        return m.WithBody(block).WithExpressionBody(null).WithSemicolonToken(default);
    }

    static AccessorDeclarationSyntax ReplaceAccessorBody(AccessorDeclarationSyntax a, BlockSyntax newBlock)
    {
        var oldBody = (SyntaxNode?)a.Body ?? a.ExpressionBody!;
        var block = AlignBlockTrivia(newBlock, oldBody);
        return a.WithBody(block).WithExpressionBody(null).WithSemicolonToken(default);
    }

    static ConstructorDeclarationSyntax? ReplaceConstructorBody(ConstructorDeclarationSyntax c, BlockSyntax newBlock, string? initializerText, SemanticModel model)
    {
        bool isEmptyBase = string.IsNullOrEmpty(initializerText) || initializerText.Trim() == ": base()";
        var updated = c;
        if (c.Initializer != null)
        {
            if (IsStubInitializer(c.Initializer, model))
            {
                if (HasNotes(c.Initializer) || isEmptyBase && c.Initializer.GetTrailingTrivia().Any(t => !t.IsKind(SyntaxKind.WhitespaceTrivia))) return null;
                if (isEmptyBase)
                    updated = updated.WithInitializer(null);
                else if (ParseInitializer(initializerText!) is { } parsed)
                    updated = updated.WithInitializer(parsed.WithTriviaFrom(c.Initializer));
                else return null;
            }
            else if (!isEmptyBase)
            {
                return null;
            }
            else if (!c.Initializer.IsKind(SyntaxKind.BaseConstructorInitializer) || c.Initializer.ArgumentList.Arguments.Count != 0)
            {
                return null;
            }
        }
        else if (!isEmptyBase)
        {
            if (ParseInitializer(initializerText!) is not { } parsed) return null;
            var lastParam = updated.ParameterList.GetLastToken();
            var trailing = lastParam.TrailingTrivia;
            updated = updated.WithParameterList(updated.ParameterList.WithCloseParenToken(updated.ParameterList.CloseParenToken.WithTrailingTrivia(SyntaxFactory.Space)))
                .WithInitializer(parsed.WithTrailingTrivia(trailing));
        }
        var oldBody = (SyntaxNode?)updated.Body ?? updated.ExpressionBody!;
        var block = AlignBlockTrivia(newBlock, oldBody);
        return updated.WithBody(block).WithExpressionBody(null).WithSemicolonToken(default);
    }

    static ConstructorInitializerSyntax? ParseInitializer(string initializerText)
    {
        var parsed = CSharpSyntaxTree.ParseText("class C { C()" + initializerText + " {} }").GetRoot()
            .DescendantNodes().OfType<ConstructorDeclarationSyntax>().SingleOrDefault();
        return parsed?.Initializer?.NormalizeWhitespace();
    }

    static BlockSyntax? ParseFormattedBlock(string bodySource, string indent, string eol)
    {
        var parsed = CSharpSyntaxTree.ParseText("class C { void M()" + bodySource + " }").GetRoot()
            .DescendantNodes().OfType<MethodDeclarationSyntax>().SingleOrDefault()?.Body;
        if (parsed == null) return null;
        string normalized = parsed.NormalizeWhitespace(indentation: "    ", eol: eol).ToString();
        string[] lines = normalized.Split(eol);
        if (lines.Length == 1)
            return parsed.NormalizeWhitespace(indentation: "    ", eol: eol);
        string indented = string.Join(eol, lines.Select((line, i) => i == 0 ? indent + line : (line.Length == 0 ? "" : indent + line)));
        var reparsed = CSharpSyntaxTree.ParseText("class C { void M()" + eol + indented + eol + "}").GetRoot()
            .DescendantNodes().OfType<MethodDeclarationSyntax>().Single().Body!;
        return reparsed;
    }

    static BlockSyntax AlignBlockTrivia(BlockSyntax block, SyntaxNode oldBody)
    {
        if (oldBody is BlockSyntax oldBlock)
        {
            if (!HasNotes(oldBlock)) return block.WithTriviaFrom(oldBlock);
            var notes = oldBlock.Statements.SelectMany(s => s.DescendantTrivia()).ToList();
            var trailing = oldBlock.Statements.Last().GetTrailingTrivia();
            var statements = block.Statements;
            if (statements.Count == 0)
                return oldBlock.WithStatements(default).WithCloseBraceToken(oldBlock.CloseBraceToken
                    .WithLeadingTrivia(notes.Concat(oldBlock.CloseBraceToken.LeadingTrivia)));
            notes.RemoveRange(notes.Count - trailing.Count, trailing.Count);
            var first = statements[0];
            statements = statements.Replace(first, first.WithLeadingTrivia(notes));
            var last = statements.Last();
            statements = statements.Replace(last, last.WithTrailingTrivia(trailing));
            return oldBlock.WithStatements(statements);
        }
        var parent = oldBody.Parent!;
        var end = parent.GetLastToken();
        var leading = oldBody.DescendantTrivia().Concat(end.LeadingTrivia);
        return block.WithLeadingTrivia(leading).WithTrailingTrivia(end.TrailingTrivia);
    }

    static string LeadingIndent(SyntaxNode node)
    {
        var trivia = node.GetLeadingTrivia();
        for (int i = trivia.Count - 1; i >= 0; i--)
        {
            if (trivia[i].IsKind(SyntaxKind.WhitespaceTrivia))
                return trivia[i].ToString();
            if (trivia[i].IsKind(SyntaxKind.EndOfLineTrivia))
                return "";
        }
        return "";
    }

    static string DetectEol(string text) => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
}

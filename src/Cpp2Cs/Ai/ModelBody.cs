using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs;

static class ModelBody
{
    public const string MissingProof = "Prove every path and side effect before accepting this body.";
    public const string MissingPeer = "Compile all peer images before checking the generated family.";

    public static (BlockSyntax? Block, bool Async, string[] Errors) Parse(string response, MethodDeclarationSyntax? declaration)
    {
        string trimmed = response.Trim();
        int line = trimmed.IndexOf('\n');
        if (line >= 0 && trimmed[..line].TrimEnd() is "```" or "```cs" or "```csharp" && trimmed.EndsWith("\n```", StringComparison.Ordinal) && trimmed.Length > line + 4)
            response = trimmed[(line + 1)..^4];
        static (BlockSyntax?, bool, string[]) Error(params string[] messages) => (null, false, messages);
        MemberDeclarationSyntax? parsed = null;
        var statement = SyntaxFactory.ParseStatement(response, consumeFullText: true);
        if (statement is not BlockSyntax)
        {
            parsed = SyntaxFactory.ParseMemberDeclaration(response, consumeFullText: true);
            if (parsed is TypeDeclarationSyntax owner)
            {
                if (owner.ContainsDiagnostics || owner.ContainsDirectives || owner.ContainsSkippedText ||
                    owner.Members is not [MethodDeclarationSyntax method] || declaration?.Parent is not TypeDeclarationSyntax original ||
                    !SyntaxFactory.AreEquivalent(owner.WithMembers(default), original.WithMembers(default)))
                    return Error("Keep the selected type. Supply only the selected method.");
                parsed = method;
            }
        }
        bool addAsync = false;
        if (declaration != null && parsed is MethodDeclarationSyntax { Body: { } proposed } member)
        {
            static MethodDeclarationSyntax Header(MethodDeclarationSyntax m) => m.WithBody(null).WithModifiers(SyntaxFactory.TokenList(m.Modifiers.Where(t => !t.IsKind(SyntaxKind.AsyncKeyword))));
            if (member.ContainsDiagnostics || member.ContainsDirectives || member.ContainsSkippedText || !SyntaxFactory.AreEquivalent(Header(member), Header(declaration))) return Error("Keep the selected declaration. Do not add other members.");
            addAsync = member.Modifiers.Any(SyntaxKind.AsyncKeyword);
            statement = proposed;
        }
        if (statement is not BlockSyntax block || statement.ContainsDirectives) return Error("Return exactly one method body without directives.");
        if (block.ContainsDiagnostics) return Error(block.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => $"{d.Id} [{d.Location.SourceSpan.Start},{d.Location.SourceSpan.Length}]: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}").ToArray());
        if (block.ContainsSkippedText) return Error("Remove text outside the selected body.");
        return (block, addAsync, []);
    }

    public static string Evidence(ulong imageBase, string key, MethodContract[] family)
    {
        var facts = family.Select(c => new { c.Key, c.Identity, c.Signature, c.CompleteExtent, c.OpaqueHandler, c.Literals, c.Calls, c.Delegates, c.Fields, c.Usages, c.Switches, c.ValueSwitches, c.Guards, c.FieldTests, c.ScalarOperations, c.Operations, c.Returns, c.Transitions, c.Unknowns });
        return Slice.Render(imageBase, key, family) + System.Text.Json.JsonSerializer.Serialize(facts);
    }

    public static (SyntaxNode? Node, BlockSyntax? Body, string Header) Select(CSharpCompilation compilation, string owner, IMethodSymbol method, MethodSignature signature)
    {
        var selected = compilation.Assembly.GetTypeByMetadataName(owner)?.GetMembers(method.Name).OfType<IMethodSymbol>().SingleOrDefault(m => DeclarationJoin.Matches(m, method, signature))?.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax();
        var body = selected switch { BaseMethodDeclarationSyntax m => m.Body, AccessorDeclarationSyntax a => a.Body, _ => null };
        return (selected, body, (selected as MethodDeclarationSyntax)?.WithBody(null).ToString() ?? method.ToDisplayString());
    }

    public static (AssemblyEditResult Result, Review? Review, object? Sites) Edit(string response, AssemblyEditResult accepted, MethodContract contract, string owner, IMethodSymbol method, MethodSignature signature, string? proof, Func<PEReader, IMethodSymbol, Finding[]> compare, Func<byte[], Review?> compareScope, bool family, (IMethodSymbol Method, MethodSignature Signature)[] locals)
    {
        IMethodSymbol? Member(IAssemblySymbol assembly) => assembly.GetTypeByMetadataName(owner)?.GetMembers(method.Name).OfType<IMethodSymbol>().SingleOrDefault(m => DeclarationJoin.Matches(m, method, signature));
        var current = accepted.Compilation;
        var (selected, body, _) = Select(current, owner, method, signature);
        if (selected == null || body == null) return (accepted, new(contract.Key, "parity", 0, null, [], [], ["Pair the selected declaration on the current tree."]), null);
        var declaration = selected as MethodDeclarationSyntax;
        var tree = body.SyntaxTree;
        var marker = new SyntaxAnnotation();
        var root = tree.GetRoot();
        var type = current.Assembly.GetTypeByMetadataName(owner)!;
        var placeholders = locals.Select(local => type.GetMembers(Declarations.Id(local.Method.Name)[1..]).OfType<IMethodSymbol>().SingleOrDefault(m => DeclarationJoin.Matches(m, local.Method, local.Signature))?.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax()).OfType<MethodDeclarationSyntax>().Where(node => node.SyntaxTree == tree && node.Parent == selected.Parent).ToArray();
        CSharpCompilation Replace(BlockSyntax block, bool addAsync = false)
        {
            var replacement = selected.ReplaceNode(body, block.WithTriviaFrom(body).WithAdditionalAnnotations(marker));
            if (addAsync && replacement is MethodDeclarationSyntax m && !m.Modifiers.Any(SyntaxKind.AsyncKeyword)) replacement = m.AddModifiers(SyntaxFactory.Token(SyntaxKind.AsyncKeyword).WithTrailingTrivia(SyntaxFactory.Space));
            var tracked = root.TrackNodes(placeholders.Cast<SyntaxNode>().Append(selected));
            var changed = tracked.ReplaceNode(tracked.GetCurrentNode(selected)!, replacement);
            changed = changed.RemoveNodes(placeholders.Select(p => changed.GetCurrentNode(p)!), SyntaxRemoveOptions.KeepNoTrivia)!;
            return current.ReplaceSyntaxTree(tree, tree.WithRootAndOptions(changed, tree.Options));
        }
        IMethodSymbol Emitted(byte[] bytes)
        {
            var reference = MetadataReference.CreateFromImage(bytes);
            var reader = CSharpCompilation.Create("CandidateReader", references: current.References.Append(reference), options: current.Options);
            return Member((IAssemblySymbol)reader.GetAssemblyOrModuleSymbol(reference)!)!;
        }
        var result = accepted;
        object? sites = null;
        Review? Check()
        {
            sites = null;
            Review Error(params string[] diagnostics) => new(contract.Key, "compile", 0, null, diagnostics, [], []);
            var (block, addAsync, errors) = Parse(response, declaration);
            if (block == null) return Error(errors);
            var attempt = Replace(block, addAsync);
            using var buffer = new MemoryStream();
            var emit = attempt.Emit(buffer);
            if (!emit.Success)
            {
                var changed = attempt.SyntaxTrees.Single(t => !current.SyntaxTrees.Contains(t));
                int start = changed.GetRoot().GetAnnotatedNodes(marker).Single().SpanStart;
                return Error(emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => $"{d.Id} [{(d.Location.SourceTree == changed ? d.Location.SourceSpan.Start - start + block.SpanStart : 0)},{d.Location.SourceSpan.Length}]: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}").ToArray());
            }
            byte[] bytes = buffer.ToArray();
            using var pe = new PEReader(new MemoryStream(bytes));
            var symbol = Emitted(bytes);
            MethodBodyBlock Body(PEReader image, int id) => image.GetMethodBody(image.GetMetadataReader().GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(id & 0xffffff)).RelativeVirtualAddress);
            var il = CilBody.Read(Body(pe, symbol.MetadataToken), pe.GetMetadataReader());
            sites = new { nativeEntry = $"0x{contract.Entry:X}", nativeArms = contract.Predicates.Select(p => new { p.Site, p.Condition, p.Taken, p.Fallthrough }), nativeReturns = contract.Returns, cilSites = il.Instructions.Where(i => i.Targets.Length != 0 || i.Op.Name == "ret").Select(i => new { site = $"IL_{i.Offset:X4}", i.Op.Name, i.Targets }) };
            if (family)
            {
                var familyReview = compareScope(bytes);
                if (familyReview == null) result = accepted with { Compilation = attempt, Bytes = bytes };
                return familyReview;
            }
            var findings = compare(pe, symbol);
            if (findings.Length != 0) return new(contract.Key, "parity", 0, null, [], findings, []);
            using var expectedBytes = new MemoryStream();
            using var expected = proof != null && Replace((BlockSyntax)SyntaxFactory.ParseStatement(proof)).Emit(expectedBytes).Success ? new PEReader(new MemoryStream(expectedBytes.ToArray())) : null;
            int token = expected == null ? 0 : Emitted(expectedBytes.ToArray()).MetadataToken;
            if (expected == null) return new(contract.Key, "parity", 0, null, [], [], [MissingProof]);
            if (!IntegerParity.Matches(expected, token, pe, symbol.MetadataToken))
            {
                static byte[] Bytes(PEReader image, int id) => image.GetMethodBody(image.GetMetadataReader().GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(id & 0xffffff)).RelativeVirtualAddress).GetILBytes()!;
                var before = Bytes(expected, token);
                var after = Bytes(pe, symbol.MetadataToken);
                int site = 0;
                while (site < Math.Min(before.Length, after.Length) && before[site] == after[site]) site++;
                string arms = string.Join("; ", contract.Predicates.Select(p => $"{p.Site:X}: {p.Condition} -> {p.Taken:X}, else {p.Fallthrough:X}"));
                return new(contract.Key, "parity", 0, null, [$"INTEGER_BODY at IL_{site:X4}: expected CIL {Convert.ToHexString(before)}; actual CIL {Convert.ToHexString(after)}; native arms: {arms}"], [], []);
            }
            var checkedScope = compareScope(bytes);
            if (checkedScope == null) result = accepted with { Compilation = attempt, Bytes = bytes };
            return checkedScope;
        }
        var review = Check();
        return (result, review, sites);
    }
}

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs;

static class BodyEdits
{
    static BlockSyntax[] Bodies(SyntaxNode root) => root.DescendantNodes().OfType<BlockSyntax>().Where(b => b.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax).ToArray();

    public static SyntaxTree Merge(SyntaxTree current, SyntaxTree scaffold, SyntaxTree generated, SyntaxTree selected)
    {
        var root = current.GetRoot();
        var old = Bodies(root);
        var placeholders = Bodies(scaffold.GetRoot());
        var accepted = Bodies(generated.GetRoot());
        var proposed = Bodies(selected.GetRoot());
        if (old.Length != placeholders.Length || old.Length != accepted.Length || old.Length != proposed.Length) throw new InvalidDataException("Source edit conflict.");
        var indexes = old.Select((node, index) => (node, index)).ToDictionary(p => p.node, p => p.index);
        var structure = root.ReplaceNodes(old, (node, _) => placeholders[indexes[node]]);
        if (structure.NormalizeWhitespace().ToString() != scaffold.GetRoot().NormalizeWhitespace().ToString()) throw new InvalidDataException("Declaration edit conflict.");
        Dictionary<BlockSyntax, BlockSyntax> changes = [];
        for (int i = 0; i < old.Length; i++)
        {
            string source = old[i].ToString();
            if (source == accepted[i].ToString() || proposed[i].ToString() == placeholders[i].ToString()) continue;
            if (source != placeholders[i].ToString()) throw new InvalidDataException("Source edit conflict.");
            if (proposed[i].ToString() != source) changes.Add(old[i], proposed[i].WithTriviaFrom(old[i]));
        }
        return changes.Count == 0 ? current : current.WithRootAndOptions(root.ReplaceNodes(changes.Keys, (node, _) => changes[node]), current.Options);
    }
}

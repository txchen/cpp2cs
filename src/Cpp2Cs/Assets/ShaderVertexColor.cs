using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Cpp2Cs.Assets.ShaderSource;

namespace Cpp2Cs.Assets;

static class ShaderVertexColor
{
    static readonly Regex Struct = new(@"\bstruct\s+(\w+)\s*\{([^{}]*)\}");
    static readonly Regex Field = new(@"\b(\w+)\s*:\s*(\w+)\b");
    static readonly Regex Parameter = new(@"^\s*(?:(?:in|const|linear|nointerpolation|centroid)\s+)*(\w+)\s+(\w+)\s*(?::\s*(\w+))?\s*$");

    static Match[] Parameters(FunctionBody function) => function.Parameters.Split(',').Select(p => Parameter.Match(p)).ToArray();

    public static bool Consumed(PassSource vertex, PassSource pixel)
    {
        if (!vertex.Complete || !pixel.Complete || vertex.Entry("vertex") is not { } entry) return false;
        var fields = Struct.Matches(vertex.Text).ToLookup(m => m.Groups[1].Value, m => m.Groups[2].Value);
        IEnumerable<Match> Fields(string type) => fields[type].SelectMany(body => Field.Matches(body));
        static bool Color(string semantic) => semantic.ToUpperInvariant() is "COLOR" or "COLOR0";
        HashSet<string> sources = [];
        foreach (var parameter in Parameters(entry))
        {
            string name = parameter.Groups[2].Value;
            if (Color(parameter.Groups[3].Value)) sources.Add(name);
            foreach (var field in Fields(parameter.Groups[1].Value))
                if (Color(field.Groups[2].Value)) sources.Add(name + "." + field.Groups[1].Value);
        }
        if (sources.Count == 0) return false;

        int remaining = 64;
        bool Output(string field)
        {
            if (Fields(entry.Result).Any(f => f.Groups[1].Value == field &&
                f.Groups[2].Value.ToUpperInvariant() is "SV_POSITION" or "POSITION" or "POSITION0")) return true;
            if (pixel.Entry("fragment") is not { } fragment) return false;
            foreach (var parameter in Parameters(fragment))
                if (parameter.Groups[1].Value == entry.Result &&
                    Trace(pixel, fragment, [parameter.Groups[2].Value + "." + field], false)) return true;
            return false;
        }

        bool Trace(PassSource stage, FunctionBody function, HashSet<string> paths, bool vertexEntry)
        {
            if (--remaining < 0) return false;
            IEnumerable<string> Members(IdentifierNameSyntax input)
            {
                string prefix = input.Identifier.Text + ".";
                return paths.Where(path => path.StartsWith(prefix, StringComparison.Ordinal)).Select(path => path[prefix.Length..]);
            }

            bool Reads(ExpressionSyntax expression)
            {
                if (expression is IdentifierNameSyntax id) return paths.Contains(id.Identifier.Text);
                if (expression is MemberAccessExpressionSyntax member)
                    return member.Expression is IdentifierNameSyntax owner && paths.Contains(owner.Identifier.Text + "." + member.Name.Identifier.Text)
                        || Reads(member.Expression);
                if (expression is InvocationExpressionSyntax call)
                {
                    var arguments = call.ArgumentList.Arguments;
                    if (call.Expression is not IdentifierNameSyntax name || stage.SingleFunction(name.Identifier.Text) is not { } helper)
                        return arguments.Any(a => Reads(a.Expression));
                    var parameters = Parameters(helper);
                    if (parameters.Length != arguments.Count) return false;
                    HashSet<string> passed = [];
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        var argument = arguments[i].Expression;
                        string target = parameters[i].Groups[2].Value;
                        if (Reads(argument)) passed.Add(target);
                        if (argument is IdentifierNameSyntax input)
                            foreach (string field in Members(input)) passed.Add(target + "." + field);
                    }
                    return passed.Count > 0 && Trace(stage, helper, passed, false);
                }
                return expression.ChildNodes().OfType<ExpressionSyntax>().Any(Reads);
            }

            HashSet<string> vectors = [];
            var block = SyntaxFactory.ParseStatement("{" + function.Body + "}");
            foreach (var node in block.DescendantNodes())
            {
                switch (node)
                {
                    case VariableDeclaratorSyntax local:
                        if (local.Parent is VariableDeclarationSyntax declaration &&
                            Regex.IsMatch(declaration.Type.ToString(), @"^(?:half|fixed|float|u?int)[234]$")) vectors.Add(local.Identifier.Text);
                        if (local.Initializer != null && Reads(local.Initializer.Value)) paths.Add(local.Identifier.Text);
                        break;
                    case AssignmentExpressionSyntax assignment:
                        var left = assignment.Left;
                        string target = string.Concat(left.DescendantTokens().Select(token => token.Text));
                        if (Reads(assignment.Right))
                        {
                            if (left is MemberAccessExpressionSyntax component &&
                                (component.Expression is MemberAccessExpressionSyntax || vectors.Contains(component.Expression.ToString())))
                                target = string.Concat(component.Expression.DescendantTokens().Select(token => token.Text));
                            paths.Add(target);
                        }
                        else if (assignment.OperatorToken.Text == "=") paths.Remove(target);
                        break;
                    case ExpressionStatementSyntax { Expression: InvocationExpressionSyntax call }
                        when call.Expression.ToString() is "clip" or "AlphaDiscard" && Reads(call):
                        return true;
                    case ReturnStatementSyntax { Expression: { } result }:
                        if (Reads(result)) return true;
                        if (vertexEntry && result is IdentifierNameSyntax output && Members(output).Any(Output)) return true;
                        break;
                }
            }
            return false;
        }

        return Trace(vertex, entry, sources, true);
    }
}

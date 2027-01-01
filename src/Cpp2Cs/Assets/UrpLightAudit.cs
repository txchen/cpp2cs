using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

sealed partial class UnityAssetAudit
{
    internal const string TessellationDisabled = "URP_FREEFORM_TESSELLATION_DISABLED";
    internal const string OffsetIgnored = "URP_LIGHT2D_FALLOFF_OFFSET_IGNORED";
    internal const string CookieLoss = "URP_POINT_LIGHT_COOKIE_MIGRATION_LOSS";
    internal const string FeatureUnbound = "URP_RENDERER_FEATURE_UNBOUND";

    static string FoldFlow(string value) =>
        value.Contains('\n') ? Regex.Replace(WithoutComments(value), @"\r?\n[ \t]*", " ") : value;

    static string TopField(string body, string key)
    {
        const string value = @"(\{[^{}]*\}|\[[^\[\]]*\]|[^\r\n]*)";
        return Scalar(FoldFlow(Regex.Match(body, $@"(?m)^  {key}:[ \t]*" + value).Groups[1].Value));
    }

    static void CheckLight2D(string id, string body, UrpPackage package, Action<string, string> add)
    {
        switch (TopField(body, "m_LightType"))
        {
            case "1":
                if (package.TessellationFailure != null)
                    add(TessellationDisabled, $"HIGH: Freeform Light2D &{id}. {package.TessellationFailure}");
                if (!package.IgnoresOffset) break;
                string offset = TopField(body, "m_ShapeLightFalloffOffset");
                if (offset.Length == 0) offset = Sections(body, "m_ShapeLightFalloffOffset")
                    .Where(s => body.AsSpan(s.Start).StartsWith("  m_ShapeLightFalloffOffset:"))
                    .Select(s => WithoutComments(s.Body).Trim().ReplaceLineEndings(" ")).FirstOrDefault() ?? "";
                if (Regex.Matches(offset, @"\b[xy]:[ \t]*([^,}\s]+)").Any(m =>
                    float.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) &&
                    float.IsFinite(value) && value != 0))
                    add(OffsetIgnored, $"HIGH: Freeform Light2D &{id} sets m_ShapeLightFalloffOffset to {offset}. LightUtility and the light shader ignore it.");
                break;
            case "3":
                if (package.CookieWrites.Length == 0) break;
                string cookie = TopField(body, "m_LightCookieSprite");
                string version = TopField(body, "m_ComponentVersion");
                if (!long.TryParse(ReferenceId(cookie), out long fileId) || fileId == 0 ||
                    !int.TryParse(version.Length == 0 ? "0" : version, out int component) || component < 0) break;
                string legacy = TopField(body, "m_DeprecatedPointLightCookieSprite");
                bool assigned = ReferenceId(legacy) is not ("" or "0");
                bool same = ReferenceId(legacy) == ReferenceId(cookie) && ReferenceGuid(legacy).Equals(ReferenceGuid(cookie), StringComparison.OrdinalIgnoreCase);
                if (package.CookieWrites.Any(write => LosesCookie(write, component, assigned, same)))
                    add(CookieLoss, $"HIGH: Point Light2D &{id} version {component} loses m_LightCookieSprite fileID {fileId} in OnAfterDeserialize.");
                break;
        }
    }

    static AssignmentExpressionSyntax[] CookieWrites(string? path)
    {
        if (path == null) return [];
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        return root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.Text == "OnAfterDeserialize" && !m.ContainsDiagnostics && m.Parent is ClassDeclarationSyntax { Identifier.Text: "Light2D" })
            .SelectMany(m => m.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            .Where(a => a.Kind() == SyntaxKind.SimpleAssignmentExpression && Member(a.Left) == "m_LightCookieSprite").ToArray();
    }

    static string Member(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } access => access.Name.Identifier.Text,
        IdentifierNameSyntax name => name.Identifier.Text,
        _ => expression.ToString()
    };

    static bool LosesCookie(AssignmentExpressionSyntax write, int version, bool assigned, bool same)
    {
        const string old = "m_DeprecatedPointLightCookieSprite";
        if (Member(write.Right) is not ("null" or "default") && (Member(write.Right) != old || same)) return false;
        for (var node = write.Parent; node != null; node = node.Parent)
        {
            switch (node)
            {
                case IfStatementSyntax branch:
                    if (Guard(branch.Condition) != branch.Statement.Span.Contains(write.Span)) return false;
                    break;
                case BlockSyntax block:
                    foreach (var prior in block.Statements.TakeWhile(s => s.SpanStart < write.SpanStart))
                    {
                        if (prior is ReturnStatementSyntax || prior is IfStatementSyntax test &&
                            test.Statement is ReturnStatementSyntax or BlockSyntax { Statements: [ReturnStatementSyntax] } &&
                            Guard(test.Condition) != false) return false;
                    }
                    break;
                case MethodDeclarationSyntax: return true;
                case ExpressionStatementSyntax or ElseClauseSyntax or ArrowExpressionClauseSyntax: break;
                default: return false;
            }
        }
        return false;

        // Only take a migration branch when its guard is known for this serialized Point light.
        bool? Guard(ExpressionSyntax expression)
        {
            if (expression is ParenthesizedExpressionSyntax group) return Guard(group.Expression);
            if (expression is PrefixUnaryExpressionSyntax not && not.Kind() == SyntaxKind.LogicalNotExpression) return !Guard(not.Operand);
            if (expression is InvocationExpressionSyntax call && Member(call.Expression) == "IsAssigned" &&
                call.ArgumentList.Arguments is [var argument] && Member(argument.Expression) == old) return assigned;
            if (expression is LiteralExpressionSyntax { Token.Value: bool constant }) return constant;
            if (expression is not BinaryExpressionSyntax b) return null;
            if (b.Kind() == SyntaxKind.LogicalAndExpression) return Guard(b.Left) & Guard(b.Right);
            if (b.Kind() == SyntaxKind.LogicalOrExpression) return Guard(b.Left) | Guard(b.Right);
            string left = Member(b.Left), right = Member(b.Right);
            if (left == "m_ComponentVersion" && int.TryParse(right.Replace("ComponentVersions.Version_", ""), out int threshold))
                return b.OperatorToken.Text switch
                {
                    "<" => version < threshold, "<=" => version <= threshold, ">" => version > threshold,
                    ">=" => version >= threshold, "==" => version == threshold, "!=" => version != threshold, _ => null
                };
            bool? equal = (left, right) switch
            {
                ("m_LightType" or "lightType", "LightType.Point" or "3") => true,
                (old, "null") => !assigned,
                ("m_LightCookieSprite", "null") => false,
                _ => null
            };
            return b.OperatorToken.Text switch { "==" => equal, "!=" => !equal, _ => null };
        }
    }
}

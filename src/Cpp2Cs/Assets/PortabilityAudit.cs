using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

static class PortabilityAudit
{
    public static void Check(string root, CSharpCompilation sources, Action<string, string, string> finding)
    {
        var scripts = sources.SyntaxTrees.Where(t => !Path.GetRelativePath(root, t.FilePath)
            .Split(Path.DirectorySeparatorChar).Contains("Editor", StringComparer.OrdinalIgnoreCase)).ToArray();
        HashSet<(string Path, int Start, string Code)> seen = [];
        foreach (string target in new[] { "UNITY_WEBGL", "UNITY_ANDROID", "UNITY_IOS" })
        {
            bool web = target == "UNITY_WEBGL";
            var options = CSharpParseOptions.Default.WithPreprocessorSymbols(target, "ENABLE_IL2CPP", "ENABLE_INPUT_SYSTEM");
            var trees = scripts.Select(t => t.GetRoot().ContainsDirectives
                ? CSharpSyntaxTree.ParseText(t.GetText(), options, t.FilePath) : t).ToArray();
            var player = sources.RemoveAllSyntaxTrees().AddSyntaxTrees(trees);
            foreach (var tree in trees)
            {
                void Report(SyntaxNode site, string code, string detail)
                {
                    if (seen.Add((tree.FilePath, site.SpanStart, code)))
                        finding(tree.FilePath, code, $"Line {site.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {detail}");
                }
                Scan(player.GetSemanticModel(tree), web, Report);
            }
            LifecycleAudit.Check(player, trees, (tree, site, code, detail) =>
            {
                if (seen.Add((tree.FilePath, site.SpanStart, code)))
                    finding(tree.FilePath, code, $"Line {site.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {detail}");
            });
        }
    }

    static void Scan(SemanticModel model, bool web, Action<SyntaxNode, string, string> report)
    {
        bool Api(ExpressionSyntax receiver, string fullName)
        {
            string name = receiver.ToString().Replace("global::", "", StringComparison.Ordinal);
            if (name != fullName && !fullName.EndsWith("." + name, StringComparison.Ordinal)) return false;
            return model.GetSymbolInfo(receiver).Symbol switch
            {
                INamedTypeSymbol type => type.ToDisplayString() == fullName,
                null => true,
                _ => false
            };
        }

        bool ContainsPath(ExpressionSyntax expression, bool streaming, bool followLocal = true)
        {
            foreach (var node in expression.DescendantNodesAndSelf())
            {
                if (node is MemberAccessExpressionSyntax access && access.Name.Identifier.ValueText == (streaming ? "streamingAssetsPath" : "dataPath") &&
                    Api(access.Expression, "UnityEngine.Application")) return true;
                if (!streaming && node is LiteralExpressionSyntax or InterpolatedStringTextSyntax &&
                    node.GetFirstToken().ValueText.Split('/', '\\').Contains("Resources", StringComparer.OrdinalIgnoreCase)) return true;
                if (followLocal && node is IdentifierNameSyntax id && model.GetSymbolInfo(id).Symbol is ILocalSymbol local &&
                    local.DeclaringSyntaxReferences is [var declaration] && declaration.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: var value } &&
                    ContainsPath(value, streaming, false) && declaration.GetSyntax().FirstAncestorOrSelf<BlockSyntax>() is { } scope &&
                    !scope.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => a.SpanStart < id.SpanStart &&
                        SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(a.Left).Symbol, local))) return true;
            }
            return false;
        }

        Dictionary<(IMethodSymbol, string), bool> guarded = [];
        bool GuardedCallers(SemanticModel current, ExpressionSyntax site, ExpressionSyntax device, int depth = 0)
        {
            var method = current.GetEnclosingSymbol(site.SpanStart) as IMethodSymbol;
            if (depth > 8 || method is not { DeclaredAccessibility: Accessibility.Private, MethodKind: MethodKind.Ordinary } ||
                method.Name is "Update" or "Awake" or "Start" or "LateUpdate" or "FixedUpdate" or "OnGUI" ||
                method.Name.StartsWith("On", StringComparison.Ordinal) || method.IsAsync || method.IsGenericMethod) return false;
            if (method.DeclaringSyntaxReferences.Any(d => d.GetSyntax().DescendantNodes().Any(n => n is YieldStatementSyntax))) return false;
            var key = (method, device.ToString());
            if (guarded.TryGetValue(key, out bool known)) return known;
            guarded[key] = false;
            bool found = false;
            foreach (var part in method.ContainingType.DeclaringSyntaxReferences)
            {
                var caller = current.Compilation.GetSemanticModel(part.SyntaxTree);
                foreach (var id in part.GetSyntax().DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    if (id.Identifier.ValueText != method.Name) continue;
                    var info = caller.GetSymbolInfo(id);
                    if (info.CandidateSymbols.Contains(method, SymbolEqualityComparer.Default)) return false;
                    if (!SymbolEqualityComparer.Default.Equals(info.Symbol, method)) continue;
                    ExpressionSyntax use = id.Parent is MemberAccessExpressionSyntax member && member.Name == id ? member : id;
                    if (use.Parent is not InvocationExpressionSyntax call || call.Expression != use ||
                        !Guarded(call, device) && !GuardedCallers(caller, call, device, depth + 1)) return false;
                    found = true;
                }
            }
            return guarded[key] = found;
        }

        foreach (var node in model.SyntaxTree.GetRoot().DescendantNodes(n => n is not InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } }))
        {
            if (!web && node is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "current" } device &&
                (Api(device.Expression, "UnityEngine.InputSystem.Keyboard") || Api(device.Expression, "UnityEngine.InputSystem.Mouse") ||
                 Api(device.Expression, "UnityEngine.InputSystem.Touchscreen")) &&
                IsDereferenced(device) && !Guarded(device, device) && !GuardedCallers(model, device, device))
                report(device, "TOUCH_DEVICE_NULL", $"{device} can be null on a touch-only device.");

            if (web && node is ObjectCreationExpressionSyntax creation)
            {
                if (Api(creation.Type, "System.Threading.Thread"))
                    report(node, "WEBGL_THREADING", "Thread creation needs multiple threads.");
                if (Api(creation.Type, "System.IO.FileStream") && creation.ArgumentList?.Arguments.FirstOrDefault() is { } path && ContainsPath(path.Expression, true))
                    report(node, "WEBGL_STREAMING_ASSETS", "FileStream cannot open a StreamingAssets URL.");
            }
            if (node is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } invocation) continue;
            string name = call.Name.Identifier.ValueText;
            var owner = call.Expression;
            var first = invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression;
            if (web && (name is "Delay" or "Run" && Api(owner, "System.Threading.Tasks.Task") ||
                name == "Run" && Api(owner, "Cysharp.Threading.Tasks.UniTask") || name == "Sleep" && Api(owner, "System.Threading.Thread")))
                report(call, "WEBGL_THREADING", $"Check {call} on single-threaded WebGL.");
            if (web && name is "Exists" or "Open" or "OpenRead" or "OpenText" or "ReadAllBytes" or "ReadAllLines" or "ReadAllText" or "ReadLines" &&
                Api(owner, "System.IO.File") && first != null && ContainsPath(first, true))
                report(call, "WEBGL_STREAMING_ASSETS", $"{call} cannot read a StreamingAssets URL.");
            if (name == "SetResolution" && Api(owner, "UnityEngine.Screen"))
                report(call, "DESKTOP_RESOLUTION", "Check Screen.SetResolution on the target display.");
            if (name == "Exists" && Api(owner, "System.IO.Directory") && first != null && ContainsPath(first, false))
                report(call, "DESKTOP_ASSET_DIRECTORY", "Packaged assets need not exist as directories.");
            if (name is "Parse" or "TryParse" && IsCultureDependentFloatParse(model, invocation, owner, name, Api))
                report(call, "CULTURE_DEPENDENT_PARSE", $"Pass CultureInfo.InvariantCulture to {call} to avoid locale-dependent decimal parsing.");
        }
    }

    static bool IsCultureDependentFloatParse(
        SemanticModel model,
        InvocationExpressionSyntax invocation,
        ExpressionSyntax owner,
        string name,
        Func<ExpressionSyntax, string, bool> api)
    {
        static bool IsFloatSpecialType(SpecialType special) =>
            special is SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal;

        static bool IsNullOrDefault(ExpressionSyntax expr)
        {
            while (expr is ParenthesizedExpressionSyntax p) expr = p.Expression;
            return expr.IsKind(SyntaxKind.NullLiteralExpression) ||
                expr.IsKind(SyntaxKind.DefaultLiteralExpression) ||
                expr is DefaultExpressionSyntax;
        }

        static bool IsNumberStyles(SemanticModel semanticModel, ExpressionSyntax expr)
        {
            if (semanticModel.GetTypeInfo(expr).Type?.ToDisplayString() == "System.Globalization.NumberStyles")
                return true;
            return expr.ToString().Contains("NumberStyles", StringComparison.Ordinal);
        }

        bool IsFloatTypeReceiver(ExpressionSyntax receiver)
        {
            if (receiver is PredefinedTypeSyntax pre)
                return pre.Keyword.IsKind(SyntaxKind.FloatKeyword) || pre.Keyword.IsKind(SyntaxKind.DoubleKeyword) || pre.Keyword.IsKind(SyntaxKind.DecimalKeyword);
            string text = receiver.ToString().Replace("global::", "", StringComparison.Ordinal);
            if (text is not ("Single" or "System.Single" or "Double" or "System.Double" or "Decimal" or "System.Decimal"))
                return false;
            return model.GetSymbolInfo(receiver).Symbol switch
            {
                INamedTypeSymbol type => IsFloatSpecialType(type.SpecialType),
                null => true,
                _ => false
            };
        }

        if (!IsFloatTypeReceiver(owner)) return false;


        var args = invocation.ArgumentList.Arguments;
        if (args.Count == 0) return false;

        if (model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method)
        {
            if (!IsFloatSpecialType(method.ContainingType.SpecialType)) return false;
            int providerIndex = -1;
            string? providerName = null;
            for (int i = 0; i < method.Parameters.Length; i++)
            {
                var pt = method.Parameters[i].Type;
                if (pt.Name == "IFormatProvider" && pt.ContainingNamespace?.ToDisplayString() == "System")
                {
                    providerIndex = i;
                    providerName = method.Parameters[i].Name;
                    break;
                }
            }
            if (providerIndex < 0) return true;
            ArgumentSyntax? bound = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == providerName);
            if (bound == null && providerIndex < args.Count && args[providerIndex].NameColon == null)
                bound = args[providerIndex];
            return bound == null || IsNullOrDefault(bound.Expression);
        }

        // Fallback when an argument uses an unresolved external type (for example Unity UI text).
        if (model.GetSymbolInfo(owner).Symbol is INamedTypeSymbol ownerType && !IsFloatSpecialType(ownerType.SpecialType))
            return false;

        ArgumentSyntax? namedProvider = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "provider");
        if (namedProvider != null)
            return IsNullOrDefault(namedProvider.Expression);

        if (name == "Parse")
        {
            if (args.Count == 1) return true;
            if (args.Count == 2)
            {
                if (args[1].NameColon?.Name.Identifier.ValueText == "style") return true;
                return IsNullOrDefault(args[1].Expression) || IsNumberStyles(model, args[1].Expression);
            }
            return args.Count >= 3 && args[2].NameColon == null && IsNullOrDefault(args[2].Expression);
        }

        if (args.Count == 2) return true;
        if (args.Count == 3)
            return args[1].NameColon == null && IsNullOrDefault(args[1].Expression);
        return args.Count >= 4 && args[2].NameColon == null && IsNullOrDefault(args[2].Expression);
    }

    static bool IsDereferenced(ExpressionSyntax device)
    {
        while (device.Parent is ParenthesizedExpressionSyntax || device.Parent.IsKind(SyntaxKind.SuppressNullableWarningExpression))
            device = (ExpressionSyntax)device.Parent;
        return device.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax;
    }

    static bool Guarded(ExpressionSyntax site, ExpressionSyntax device)
    {
        bool Proves(ExpressionSyntax condition, bool truth)
        {
            if (condition is ParenthesizedExpressionSyntax parens) return Proves(parens.Expression, truth);
            if (condition is PrefixUnaryExpressionSyntax not && not.IsKind(SyntaxKind.LogicalNotExpression)) return Proves(not.Operand, !truth);
            if (condition is BinaryExpressionSyntax test)
            {
                if (test.IsKind(truth ? SyntaxKind.LogicalAndExpression : SyntaxKind.LogicalOrExpression))
                    return Proves(test.Left, truth) || Proves(test.Right, truth);
                return test.IsKind(truth ? SyntaxKind.NotEqualsExpression : SyntaxKind.EqualsExpression) &&
                    (test.Right.IsKind(SyntaxKind.NullLiteralExpression) && SyntaxFactory.AreEquivalent(test.Left, device) ||
                     test.Left.IsKind(SyntaxKind.NullLiteralExpression) && SyntaxFactory.AreEquivalent(test.Right, device));
            }
            if (condition is IsPatternExpressionSyntax pattern && SyntaxFactory.AreEquivalent(pattern.Expression, device))
            {
                var check = pattern.Pattern;
                if (check is UnaryPatternSyntax inverse) { truth = !truth; check = inverse.Pattern; }
                if (check is RecursivePatternSyntax or DeclarationPatternSyntax) return truth;
                return !truth && check is ConstantPatternSyntax constant && constant.Expression.IsKind(SyntaxKind.NullLiteralExpression);
            }
            return false;
        }

        foreach (var child in site.AncestorsAndSelf())
        {
            if (child is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax) break;
            switch (child.Parent)
            {
                case BinaryExpressionSyntax binary when binary.Right == child:
                    if (binary.IsKind(SyntaxKind.LogicalAndExpression) && Proves(binary.Left, true) ||
                        binary.IsKind(SyntaxKind.LogicalOrExpression) && Proves(binary.Left, false)) return true;
                    break;
                case ConditionalExpressionSyntax choice when choice.Condition != child:
                    if (Proves(choice.Condition, choice.WhenTrue == child)) return true;
                    break;
                case IfStatementSyntax branch when branch.Condition != child:
                    if (Proves(branch.Condition, branch.Statement == child)) return true;
                    break;
                case BlockSyntax or SwitchSectionSyntax when child is StatementSyntax statement:
                    foreach (var previous in child.Parent.ChildNodes().TakeWhile(s => s != statement).OfType<IfStatementSyntax>())
                    {
                        var last = previous.Statement is BlockSyntax body ? body.Statements.LastOrDefault() : previous.Statement;
                        if (last is ReturnStatementSyntax or ThrowStatementSyntax or ContinueStatementSyntax or BreakStatementSyntax && Proves(previous.Condition, false)) return true;
                    }
                    break;
            }
        }
        return false;
    }
}

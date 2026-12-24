using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2Cs.Assets;

static class LifecycleAudit
{
    static readonly HashSet<string> TeardownMethods = new(StringComparer.Ordinal)
    {
        "OnDisable", "OnDestroy", "OnApplicationQuit"
    };

    static readonly HashSet<string> InputActionEvents = new(StringComparer.Ordinal)
    {
        "performed", "started", "canceled"
    };

    static readonly HashSet<string> ExcludedStaticTypes = new(StringComparer.Ordinal)
    {
        "Mathf", "Time", "Debug", "Application", "Cursor", "Screen", "Physics", "Physics2D",
        "SceneManager", "Input", "InputSystem", "QualitySettings", "AudioListener", "RenderSettings",
        "Shader", "Graphics", "GUILayout", "Resources", "Color", "Vector2", "Vector3", "Vector4",
        "Quaternion", "Matrix4x4", "Bounds", "Rect", "LayerMask", "CultureInfo", "String", "Enum",
        "Convert", "Array", "Path", "File", "Directory", "Environment", "GC", "Task", "DOTween",
        "Object", "GameObject", "Camera", "Transform", "AudioSettings", "PlayerPrefs", "JsonUtility",
        "GUI", "Event", "GL", "Gizmos", "Handles", "EditorApplication", "Encoding", "Math",
        "BitConverter", "Regex", "Console", "Thread", "Interlocked", "Monitor", "Guid", "DateTime",
        "TimeSpan", "Type", "Activator", "Enumerable", "EqualityComparer", "Comparer", "StringComparer",
        "MemoryMarshal", "Unsafe", "Marshal", "RuntimeHelpers", "LocalizationSettings", "Addressables",
        "DOTweenModuleUI", "DOTweenModuleSprite", "DOTweenModuleAudio", "DOTweenModulePhysics",
        "DOTweenModulePhysics2D", "ShortcutExtensions", "TweenSettingsExtensions", "RenderPipelineManager",
        "SpriteAtlasManager", "SortingLayer", "Animator", "Animation", "Material", "Mesh", "Texture",
        "Texture2D", "RenderTexture", "Sprite", "Font", "AudioClip", "TextAsset", "ScriptableObject",
        "MonoBehaviour", "Component", "Behaviour", "Coroutine", "WaitForSeconds", "WaitForEndOfFrame",
        "WaitForFixedUpdate", "YieldInstruction", "Color32", "Vector2Int", "Vector3Int", "RectInt",
        "BoundsInt", "Ray", "Ray2D", "Plane", "Touch", "KeyCode", "InputDevice", "Keyboard", "Mouse",
        "Gamepad", "Touchscreen", "Pointer"
    };

    static readonly string[] ExcludedNamespacePrefixes =
    [
        "System.", "UnityEngine.", "UnityEditor.", "TMPro.", "DG.", "Microsoft."
    ];

    static readonly HashSet<string> ExactSingletonNames = new(StringComparer.Ordinal)
    {
        "Instance", "Current", "Singleton", "Main", "Shared", "Actions", "Input", "Events", "Channel"
    };

    static readonly string[] SingletonNameSuffixes =
    [
        "Instance", "Manager", "Service", "Actions", "Input", "Channel", "Events", "Controller", "System"
    ];

    static readonly string[] UnresolvedSingletonSuffixes =
    [
        "Instance", "Actions", "Events", "Channel"
    ];

    static readonly string[] SingletonOwnerSuffixes =
    [
        "Manager", "Service", "Controller", "System", "Singleton", "Locator", "Hub", "Provider", "Registry", "Store", "Dispatcher", "Bus"
    ];

    static readonly HashSet<string> ExistenceGuardNames = new(StringComparer.Ordinal)
    {
        "HasInstance", "InstanceExists", "Exists", "IsInitialized", "Initialized",
        "IsAlive", "IsValid", "IsReady", "IsAvailable", "HasCurrent", "Loaded", "IsLoaded"
    };

    static readonly HashSet<string> ExternalStaticEventOwners = new(StringComparer.Ordinal)
    {
        "SceneManager", "Application", "InputSystem", "Camera", "RenderPipelineManager",
        "LocalizationSettings", "AudioSettings", "QualitySettings", "SpriteAtlasManager",
        "Screen", "Focus", "Device"
    };

    static readonly HashSet<string> OneShotTweenCallbacks = new(StringComparer.Ordinal)
    {
        "onComplete", "onKill", "onUpdate", "onStart", "onPlay", "onPause", "onRewind", "onStepComplete"
    };

    public static void Check(
        CSharpCompilation player,
        SyntaxTree[] trees,
        Action<SyntaxTree, SyntaxNode, string, string> report)
    {
        var models = trees.ToDictionary(t => t, t => player.GetSemanticModel(t));
        CheckTeardownSingletons(trees, models, report);
        CheckUnbalancedEventSubscriptions(trees, models, report);
    }

    static bool IsTeardown(MethodDeclarationSyntax method) =>
        TeardownMethods.Contains(method.Identifier.ValueText) && method.ParameterList.Parameters.Count == 0 &&
        method.TypeParameterList == null && !method.Modifiers.Any(SyntaxKind.StaticKeyword);

    static void CheckTeardownSingletons(
        SyntaxTree[] trees,
        Dictionary<SyntaxTree, SemanticModel> models,
        Action<SyntaxTree, SyntaxNode, string, string> report)
    {
        foreach (var tree in trees)
        {
            var model = models[tree];
            var root = tree.GetRoot();
            foreach (var classDecl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (classDecl.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
                foreach (var method in classDecl.Members.OfType<MethodDeclarationSyntax>())
                {
                    if (!IsTeardown(method)) continue;
                    string methodName = method.Identifier.ValueText;
                    SyntaxNode? body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
                    if (body == null) continue;

                    var reportedInMethod = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var node in body.DescendantNodes(ShouldDescendInTeardown))
                    {
                        if (node is not MemberAccessExpressionSyntax access) continue;
                        if (!IsUnguardedDereference(access)) continue;
                        if (!IsMutableStaticSingletonRoot(model, access)) continue;
                        if (IsGuardedByNullOrExistenceCheck(access, access.Expression)) continue;
                        string key = access.ToString().Replace("global::", "", StringComparison.Ordinal);
                        if (!reportedInMethod.Add(key)) continue;
                        report(tree, access, "UNITY_TEARDOWN_UNGUARDED_SINGLETON",
                            $"Guard {access} against null in {methodName} before dereferencing it.");
                    }
                }
            }
        }
    }

    static bool ShouldDescendInTeardown(SyntaxNode node) =>
        node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or TypeOfExpressionSyntax) &&
        node is not InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } };

    static bool IsUnguardedDereference(ExpressionSyntax expr)
    {
        while (expr.Parent is ParenthesizedExpressionSyntax || expr.Parent.IsKind(SyntaxKind.SuppressNullableWarningExpression))
            expr = (ExpressionSyntax)expr.Parent;
        return expr.Parent is MemberAccessExpressionSyntax outer && outer.Expression == expr ||
            expr.Parent is ElementAccessExpressionSyntax elem && elem.Expression == expr;
    }

    static bool IsMutableStaticSingletonRoot(SemanticModel model, MemberAccessExpressionSyntax access)
    {
        var ownerExpr = access.Expression;
        if (ownerExpr is ThisExpressionSyntax or BaseExpressionSyntax or PredefinedTypeSyntax)
            return false;

        string memberName = access.Name.Identifier.ValueText;
        var ownerSymbol = model.GetSymbolInfo(ownerExpr).Symbol;
        if (ownerSymbol is ILocalSymbol or IParameterSymbol or IFieldSymbol or IPropertySymbol or IMethodSymbol or IEventSymbol or INamespaceSymbol)
            return false;

        if (ownerSymbol is INamedTypeSymbol ownerType)
        {
            if (ownerType.TypeKind == TypeKind.Enum) return false;
            if (IsExcludedStaticType(ownerType.ToDisplayString(), ownerType.Name)) return false;

            var memberSymbol = model.GetSymbolInfo(access).Symbol;
            if (memberSymbol is INamedTypeSymbol or IMethodSymbol or INamespaceSymbol)
                return false;

            if (memberSymbol is IFieldSymbol field)
            {
                if (!field.IsStatic || field.IsConst) return false;
                if (IsKnownNonNullableValueType(field.Type)) return false;
                if (IsGuaranteedNonNullField(field)) return false;
                return LooksLikeSingletonMemberName(memberName) || IsChainedNonConstantAccess(access);
            }

            if (memberSymbol is IPropertySymbol prop)
            {
                if (!prop.IsStatic) return false;
                if (IsKnownNonNullableValueType(prop.Type)) return false;
                if (IsGuaranteedNonNullProperty(prop)) return false;
                return LooksLikeSingletonMemberName(memberName) || IsChainedNonConstantAccess(access);
            }

            return LooksLikeSingletonMemberName(memberName);
        }

        if (!LooksLikeTypeNameExpression(model, ownerExpr, out string simpleOwnerName, out string fullOwnerText))
            return false;
        if (IsExcludedStaticType(fullOwnerText, simpleOwnerName))
            return false;

        if (ExactSingletonNames.Contains(memberName) ||
            UnresolvedSingletonSuffixes.Any(s => memberName.EndsWith(s, StringComparison.Ordinal)))
            return true;

        return SingletonNameSuffixes.Any(s => memberName.EndsWith(s, StringComparison.Ordinal)) &&
            SingletonOwnerSuffixes.Any(s => simpleOwnerName.EndsWith(s, StringComparison.Ordinal));
    }

    static bool IsExcludedStaticType(string fullName, string simpleName)
    {
        string clean = fullName.Replace("global::", "", StringComparison.Ordinal);
        if (ExcludedStaticTypes.Contains(simpleName)) return true;
        foreach (string prefix in ExcludedNamespacePrefixes)
            if (clean.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        return false;
    }

    static bool IsKnownNonNullableValueType(ITypeSymbol type) =>
        type.TypeKind != TypeKind.Error &&
        type.IsValueType &&
        type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T;

    static bool IsGuaranteedNonNullField(IFieldSymbol field)
    {
        foreach (var declRef in field.DeclaringSyntaxReferences)
        {
            if (declRef.GetSyntax() is not VariableDeclaratorSyntax { Initializer.Value: var init }) continue;
            if (!IsNonNullCreation(init)) continue;
            if (field.IsReadOnly) return true;
            if (IsCollectionTypeName(field.Type.Name) && !HasNullAssignmentInContainingType(field)) return true;
        }
        return false;
    }

    static bool IsGuaranteedNonNullProperty(IPropertySymbol prop)
    {
        if (prop.SetMethod != null) return false;
        foreach (var declRef in prop.DeclaringSyntaxReferences)
        {
            if (declRef.GetSyntax() is PropertyDeclarationSyntax p)
            {
                if (p.Initializer?.Value is { } init && IsNonNullCreation(init)) return true;
                if (p.ExpressionBody?.Expression is { } expr && IsNonNullCreation(expr)) return true;
            }
        }
        return false;
    }

    static bool IsNonNullCreation(ExpressionSyntax expr) =>
        expr is BaseObjectCreationExpressionSyntax or ArrayCreationExpressionSyntax or
            ImplicitArrayCreationExpressionSyntax or CollectionExpressionSyntax or
            LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression };

    static bool IsCollectionTypeName(string name) =>
        name is "List" or "HashSet" or "Dictionary" or "Queue" or "Stack" or "LinkedList" or "SortedSet" or "SortedDictionary" or "ConcurrentDictionary" or "ConcurrentQueue" or "ConcurrentBag";

    static bool HasNullAssignmentInContainingType(IFieldSymbol field)
    {
        foreach (var typeRef in field.ContainingType.DeclaringSyntaxReferences)
        {
            var syntax = typeRef.GetSyntax();
            foreach (var assign in syntax.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                string leftName = assign.Left switch
                {
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                    _ => ""
                };
                if (leftName == field.Name)
                    return true;
            }
        }
        return false;
    }

    static bool LooksLikeSingletonMemberName(string memberName) =>
        ExactSingletonNames.Contains(memberName) ||
        SingletonNameSuffixes.Any(s => memberName.EndsWith(s, StringComparison.Ordinal));

    static bool IsChainedNonConstantAccess(MemberAccessExpressionSyntax access)
    {
        ExpressionSyntax cur = access;
        while (cur.Parent is ParenthesizedExpressionSyntax || cur.Parent.IsKind(SyntaxKind.SuppressNullableWarningExpression))
            cur = (ExpressionSyntax)cur.Parent;
        return cur.Parent is MemberAccessExpressionSyntax outer && outer.Expression == cur;
    }

    static bool LooksLikeTypeNameExpression(SemanticModel model, ExpressionSyntax expr, out string simpleName, out string fullText)
    {
        simpleName = "";
        fullText = expr.ToString().Replace("global::", "", StringComparison.Ordinal);
        if (model.GetSymbolInfo(expr).Symbol is ILocalSymbol or IParameterSymbol or IFieldSymbol or IPropertySymbol or IMethodSymbol or IEventSymbol)
            return false;
        if (expr is IdentifierNameSyntax id)
        {
            simpleName = id.Identifier.ValueText;
            return simpleName.Length > 0 && char.IsUpper(simpleName[0]);
        }
        if (expr is GenericNameSyntax gen)
        {
            simpleName = gen.Identifier.ValueText;
            return simpleName.Length > 0 && char.IsUpper(simpleName[0]);
        }
        if (expr is MemberAccessExpressionSyntax ma)
        {
            simpleName = ma.Name.Identifier.ValueText;
            if (ExactSingletonNames.Contains(simpleName)) return false;
            return simpleName.Length > 0 && char.IsUpper(simpleName[0]) &&
                LooksLikeTypeNameExpression(model, ma.Expression, out _, out _);
        }
        return false;
    }

    static bool IsGuardedByNullOrExistenceCheck(ExpressionSyntax target, ExpressionSyntax ownerExpr)
    {
        bool IsNullLiteral(ExpressionSyntax expr)
        {
            while (expr is ParenthesizedExpressionSyntax p) expr = p.Expression;
            return expr.IsKind(SyntaxKind.NullLiteralExpression);
        }

        bool IsReferenceEqualsNull(InvocationExpressionSyntax call)
        {
            string? callee = call.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                _ => null
            };
            if (callee != "ReferenceEquals" || call.ArgumentList.Arguments.Count != 2)
                return false;
            var a = call.ArgumentList.Arguments[0].Expression;
            var b = call.ArgumentList.Arguments[1].Expression;
            return IsNullLiteral(b) && SyntaxFactory.AreEquivalent(a, target) ||
                IsNullLiteral(a) && SyntaxFactory.AreEquivalent(b, target);
        }

        bool IsOwnerExistenceFlag(ExpressionSyntax expr) =>
            expr is MemberAccessExpressionSyntax ma &&
            ExistenceGuardNames.Contains(ma.Name.Identifier.ValueText) &&
            SyntaxFactory.AreEquivalent(ma.Expression, ownerExpr);

        bool Proves(ExpressionSyntax condition, bool truth)
        {
            if (condition is ParenthesizedExpressionSyntax parens) return Proves(parens.Expression, truth);
            if (condition is PrefixUnaryExpressionSyntax not && not.IsKind(SyntaxKind.LogicalNotExpression))
                return Proves(not.Operand, !truth);
            if (condition is BinaryExpressionSyntax test)
            {
                if (test.IsKind(truth ? SyntaxKind.LogicalAndExpression : SyntaxKind.LogicalOrExpression))
                    return Proves(test.Left, truth) || Proves(test.Right, truth);
                if (test.IsKind(truth ? SyntaxKind.NotEqualsExpression : SyntaxKind.EqualsExpression) &&
                    (IsNullLiteral(test.Right) && SyntaxFactory.AreEquivalent(test.Left, target) ||
                     IsNullLiteral(test.Left) && SyntaxFactory.AreEquivalent(test.Right, target)))
                    return true;
                if (truth && test.IsKind(SyntaxKind.EqualsExpression) &&
                    (test.Right is ThisExpressionSyntax && SyntaxFactory.AreEquivalent(test.Left, target) ||
                     test.Left is ThisExpressionSyntax && SyntaxFactory.AreEquivalent(test.Right, target)))
                    return true;
                return false;
            }
            if (condition is IsPatternExpressionSyntax pattern && SyntaxFactory.AreEquivalent(pattern.Expression, target))
            {
                var check = pattern.Pattern;
                if (check is UnaryPatternSyntax inverse) { truth = !truth; check = inverse.Pattern; }
                if (check is RecursivePatternSyntax or DeclarationPatternSyntax) return truth;
                return !truth && check is ConstantPatternSyntax constant && IsNullLiteral(constant.Expression);
            }
            if (condition is InvocationExpressionSyntax inv && IsReferenceEqualsNull(inv))
                return !truth;
            if (truth && (SyntaxFactory.AreEquivalent(condition, target) || IsOwnerExistenceFlag(condition)))
                return true;
            return false;
        }

        foreach (var child in target.AncestorsAndSelf())
        {
            if (child is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax) break;
            switch (child.Parent)
            {
                case BinaryExpressionSyntax binary when binary.Right == child:
                    if (binary.IsKind(SyntaxKind.LogicalAndExpression) && Proves(binary.Left, true) ||
                        binary.IsKind(SyntaxKind.LogicalOrExpression) && Proves(binary.Left, false))
                        return true;
                    break;
                case ConditionalExpressionSyntax choice when choice.Condition != child:
                    if (Proves(choice.Condition, choice.WhenTrue == child))
                        return true;
                    break;
                case IfStatementSyntax branch when branch.Condition != child:
                    if (Proves(branch.Condition, branch.Statement == child))
                        return true;
                    break;
                case BlockSyntax or SwitchSectionSyntax when child is StatementSyntax statement:
                    foreach (var previous in child.Parent.ChildNodes().TakeWhile(s => s != statement).OfType<IfStatementSyntax>())
                    {
                        var last = previous.Statement is BlockSyntax body ? body.Statements.LastOrDefault() : previous.Statement;
                        if (last is ReturnStatementSyntax or ThrowStatementSyntax or ContinueStatementSyntax or BreakStatementSyntax &&
                            Proves(previous.Condition, false))
                            return true;
                    }
                    break;
            }
        }
        return false;
    }

    static void CheckUnbalancedEventSubscriptions(
        SyntaxTree[] trees,
        Dictionary<SyntaxTree, SemanticModel> models,
        Action<SyntaxTree, SyntaxNode, string, string> report)
    {
        var grouped = new Dictionary<INamedTypeSymbol, List<(SyntaxTree Tree, SemanticModel Model, ClassDeclarationSyntax Decl)>>(SymbolEqualityComparer.Default);
        foreach (var tree in trees)
        {
            var model = models[tree];
            foreach (var classDecl in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (classDecl.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
                if (model.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol) continue;
                if (!grouped.TryGetValue(symbol, out var list))
                {
                    list = [];
                    grouped[symbol] = list;
                }
                list.Add((tree, model, classDecl));
            }
        }

        var persistentCache = new Dictionary<INamedTypeSymbol, bool>(SymbolEqualityComparer.Default);
        bool CallsDontDestroyOnLoad(INamedTypeSymbol symbol)
        {
            if (persistentCache.TryGetValue(symbol, out bool cached)) return cached;
            persistentCache[symbol] = false;
            bool result = false;
            if (grouped.TryGetValue(symbol, out var parts))
            {
                foreach (var (_, _, decl) in parts)
                {
                    foreach (var inv in OwnDescendantNodes(decl).OfType<InvocationExpressionSyntax>())
                    {
                        string? name = inv.Expression switch
                        {
                            IdentifierNameSyntax id => id.Identifier.ValueText,
                            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                            _ => null
                        };
                        if (name == "DontDestroyOnLoad")
                        {
                            result = true;
                            break;
                        }
                    }
                    if (result) break;
                }
            }
            if (!result && symbol.BaseType is { } parent && parent.TypeKind != TypeKind.Error)
                result = CallsDontDestroyOnLoad(parent.OriginalDefinition);
            persistentCache[symbol] = result;
            return result;
        }

        var behaviours = grouped.Where(p => IsMonoBehaviour(p.Key) && !CallsDontDestroyOnLoad(p.Key)).ToArray();
        var clearedByOwner = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var clears = new Dictionary<INamedTypeSymbol, List<ExpressionSyntax>>(SymbolEqualityComparer.Default);
        foreach (var (owner, declarations) in behaviours)
        {
            foreach (var (_, model, decl) in declarations)
            foreach (var method in decl.Members.OfType<MethodDeclarationSyntax>())
            {
                if (!IsTeardown(method)) continue;
                foreach (var node in method.DescendantNodes(ShouldDescendInTeardown))
                {
                    ExpressionSyntax? target = node switch
                    {
                        AssignmentExpressionSyntax a when a.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                            a.Right.IsKind(SyntaxKind.NullLiteralExpression) => a.Left,
                        InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0, Expression: MemberAccessExpressionSyntax
                            { Name.Identifier.ValueText: "RemoveAllListeners" } remove } => remove.Expression,
                        _ => null
                    };
                    if (target == null) continue;
                    if (!clears.TryGetValue(owner, out var list)) clears[owner] = list = [];
                    list.Add(target);
                    if (method.Identifier.ValueText is "OnDisable" or "OnDestroy" &&
                        target is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } &&
                        model.GetSymbolInfo(target).Symbol is { IsStatic: false } member &&
                        member is IEventSymbol or IFieldSymbol or IPropertySymbol &&
                        SymbolEqualityComparer.Default.Equals(member.ContainingType, owner))
                        clearedByOwner.Add(member);
                }
            }
        }

        foreach (var (symbol, parts) in behaviours)
        {
            bool Cleared(SemanticModel model, ExpressionSyntax target)
            {
                if (clears.TryGetValue(symbol, out var cleanup) && cleanup.Any(other =>
                    SameMember(model, target, models[other.SyntaxTree], other))) return true;
                if (target is MemberAccessExpressionSyntax { Expression: MemberAccessExpressionSyntax ownerAccess } &&
                    IsMutableStaticSingletonRoot(model, ownerAccess)) return false;
                return model.GetSymbolInfo(target).Symbol is { } member && !InputActionEvents.Contains(member.Name) &&
                    clearedByOwner.Contains(member.OriginalDefinition);
            }

            var unsubscribedTargets = new HashSet<(string ReceiverLeaf, string EventName)>();
            var unsubscribedHandlers = new HashSet<(string EventName, string HandlerName)>();
            foreach (var (_, _, decl) in parts)
            {
                foreach (var assign in OwnDescendantNodes(decl).OfType<AssignmentExpressionSyntax>())
                {
                    if (!assign.IsKind(SyntaxKind.SubtractAssignmentExpression)) continue;
                    string? eventName;
                    string receiverLeaf;
                    if (assign.Left is MemberAccessExpressionSyntax ma)
                    {
                        eventName = ma.Name.Identifier.ValueText;
                        receiverLeaf = ReceiverLeaf(ma.Expression);
                    }
                    else if (assign.Left is IdentifierNameSyntax id)
                    {
                        eventName = id.Identifier.ValueText;
                        receiverLeaf = "";
                    }
                    else continue;

                    unsubscribedTargets.Add((receiverLeaf, eventName));
                    if (HandlerName(assign.Right) is { } handler)
                        unsubscribedHandlers.Add((eventName, handler));
                }
            }

            var removals = parts.SelectMany(part => OwnDescendantNodes(part.Decl)).OfType<InvocationExpressionSyntax>()
                .Where(i => i is { ArgumentList.Arguments.Count: 1, Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "RemoveListener" } }).ToArray();
            var inherited = InheritedTeardown(symbol).ToArray();
            foreach (var (tree, model, decl) in parts)
            {
                foreach (var method in decl.Members.OfType<MethodDeclarationSyntax>())
                {
                    if (method.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
                    if (IsTeardown(method)) continue;
                    SyntaxNode? body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
                    if (body == null) continue;

                    foreach (var call in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if (call.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "AddListener" } add ||
                            call.ArgumentList.Arguments is not [var handler] ||
                            model.GetSymbolInfo(call).Symbol is not IMethodSymbol { ContainingType.Name: "UnityEvent" } listener ||
                            listener.ContainingNamespace.ToDisplayString() != "UnityEngine.Events" || Cleared(model, add.Expression)) continue;
                        if (removals.Any(remove => SameMember(model, add.Expression, models[remove.SyntaxTree],
                            ((MemberAccessExpressionSyntax)remove.Expression).Expression) &&
                            SameMember(model, handler.Expression, models[remove.SyntaxTree], remove.ArgumentList.Arguments[0].Expression, requireSymbol: true))) continue;
                        report(tree, call, "UNITY_EVENT_SUBSCRIPTION_UNBALANCED",
                            $"Listener on {add.Expression} has no matching cleanup in {symbol.Name}.");
                    }

                    foreach (var assign in body.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                    {
                        if (!assign.IsKind(SyntaxKind.AddAssignmentExpression)) continue;
                        if (assign.Left is not MemberAccessExpressionSyntax target) continue;
                        if (target.Expression is ThisExpressionSyntax or BaseExpressionSyntax) continue;

                        string eventName = target.Name.Identifier.ValueText;
                        string receiverLeaf = ReceiverLeaf(target.Expression);
                        string? handlerName = HandlerName(assign.Right);
                        if (unsubscribedTargets.Contains((receiverLeaf, eventName)) ||
                            unsubscribedTargets.Contains(("", eventName)) ||
                            handlerName != null && unsubscribedHandlers.Contains((eventName, handlerName)))
                            continue;
                        if (!IsDelegateHandlerRhs(model, assign.Right)) continue;
                        if (!IsExternalOrInputEventTarget(model, target, eventName)) continue;
                        if (IsOneShotCallback(model, target, eventName)) continue;
                        if (Cleared(model, target)) continue;
                        if (handlerName != null && inherited.Any(remove =>
                            SameMember(model, target, models[remove.SyntaxTree], remove.Left) &&
                            SameMember(model, assign.Right, models[remove.SyntaxTree], remove.Right, requireSymbol: true))) continue;

                        report(tree, assign, "UNITY_EVENT_SUBSCRIPTION_UNBALANCED",
                            $"Event subscription {target} += ... has no matching -= in {symbol.Name}.");
                    }
                }
            }
        }

        IEnumerable<AssignmentExpressionSyntax> InheritedTeardown(INamedTypeSymbol type)
        {
            var active = new HashSet<string>(TeardownMethods, StringComparer.Ordinal);
            for (var current = type; current != null && active.Count != 0 &&
                grouped.TryGetValue(current.OriginalDefinition, out var declarations); current = current.BaseType)
            {
                foreach (var (_, model, decl) in declarations)
                foreach (var method in decl.Members.OfType<MethodDeclarationSyntax>())
                {
                    string name = method.Identifier.ValueText;
                    if (!active.Contains(name) || !IsTeardown(method)) continue;
                    if (method.Modifiers.Any(SyntaxKind.PartialKeyword) && method.Body == null && method.ExpressionBody == null) continue;
                    var nodes = method.DescendantNodes(ShouldDescendInTeardown);
                    if (!nodes.OfType<InvocationExpressionSyntax>().Any(call =>
                        call.Expression is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } member &&
                        member.Name.Identifier.ValueText == name && call.ArgumentList.Arguments.Count == 0 &&
                        model.GetSymbolInfo(call).Symbol is IMethodSymbol { Parameters.Length: 0 }))
                        active.Remove(name);
                    if (!SymbolEqualityComparer.Default.Equals(current, type))
                        foreach (var remove in nodes.OfType<AssignmentExpressionSyntax>())
                            if (remove.IsKind(SyntaxKind.SubtractAssignmentExpression)) yield return remove;
                }
            }
        }
    }

    static bool SameMember(SemanticModel leftModel, ExpressionSyntax left, SemanticModel rightModel, ExpressionSyntax right, bool requireSymbol = false)
    {
        static ISymbol? Definition(SemanticModel model, ExpressionSyntax expression)
        {
            var info = model.GetSymbolInfo(expression);
            var symbol = info.Symbol ?? (info.CandidateSymbols is [var single] ? single : null);
            while (symbol is IMethodSymbol { OverriddenMethod: { } parent }) symbol = parent;
            return symbol?.OriginalDefinition;
        }

        if (HandlerName(left) != HandlerName(right)) return false;
        var definition = Definition(leftModel, left);
        if (requireSymbol && definition == null) return false;
        if (!SymbolEqualityComparer.Default.Equals(definition, Definition(rightModel, right))) return false;
        static ExpressionSyntax? Receiver(ExpressionSyntax expression) =>
            expression is MemberAccessExpressionSyntax { Expression: not (ThisExpressionSyntax or BaseExpressionSyntax) } member ? member.Expression : null;
        var a = Receiver(left);
        var b = Receiver(right);
        return a == null || b == null ? a == b : SyntaxFactory.AreEquivalent(a, b) &&
            SymbolEqualityComparer.Default.Equals(Definition(leftModel, a), Definition(rightModel, b));
    }

    static string ReceiverLeaf(ExpressionSyntax expr)
    {
        while (expr is ParenthesizedExpressionSyntax p) expr = p.Expression;
        return expr switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            GenericNameSyntax gen => gen.Identifier.ValueText,
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
            _ => expr.ToString()
        };
    }

    static string? HandlerName(ExpressionSyntax expr)
    {
        while (expr is ParenthesizedExpressionSyntax p) expr = p.Expression;
        return expr switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            GenericNameSyntax gen => gen.Identifier.ValueText,
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
            _ => null
        };
    }

    static IEnumerable<SyntaxNode> OwnDescendantNodes(ClassDeclarationSyntax decl) =>
        decl.Members.SelectMany(m => m is BaseTypeDeclarationSyntax ? [] : m.DescendantNodesAndSelf(n => n is not BaseTypeDeclarationSyntax));

    static bool IsMonoBehaviour(INamedTypeSymbol type)
    {
        for (var current = type; current?.BaseType is { } parent; current = parent)
        {
            if (parent.Name != "MonoBehaviour") continue;
            if (parent.TypeKind == TypeKind.Error)
            {
                if (current.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ClassDeclarationSyntax decl &&
                    decl.BaseList?.Types.Any(b => IsUnityMonoBehaviourName(b.Type)) == true))
                    return true;
            }
            else if (parent.ContainingNamespace?.ToDisplayString() == "UnityEngine")
                return true;
        }
        return false;
    }

    static bool IsUnityMonoBehaviourName(TypeSyntax typeSyntax)
    {
        string name = typeSyntax.ToString().Replace("global::", "", StringComparison.Ordinal);
        return name is "MonoBehaviour" or "UnityEngine.MonoBehaviour";
    }

    static bool IsDelegateHandlerRhs(SemanticModel model, ExpressionSyntax rhs)
    {
        while (rhs is ParenthesizedExpressionSyntax p) rhs = p.Expression;

        if (rhs is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax)
            return true;

        if (rhs is LiteralExpressionSyntax or InterpolatedStringExpressionSyntax or
            BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or
            ConditionalExpressionSyntax or CastExpressionSyntax or InvocationExpressionSyntax)
            return false;

        if (rhs is ObjectCreationExpressionSyntax creation)
        {
            var created = model.GetTypeInfo(creation).Type;
            if (created?.TypeKind == TypeKind.Delegate) return true;
            string typeName = creation.Type.ToString();
            return typeName is "Action" or "EventHandler" or "UnityAction" ||
                typeName.EndsWith("Handler", StringComparison.Ordinal) ||
                typeName.EndsWith("Callback", StringComparison.Ordinal) ||
                typeName.EndsWith("Delegate", StringComparison.Ordinal);
        }

        if (rhs is not (IdentifierNameSyntax or MemberAccessExpressionSyntax or GenericNameSyntax))
            return false;

        var info = model.GetSymbolInfo(rhs);
        if (info.Symbol is IMethodSymbol || info.CandidateSymbols.Any(s => s is IMethodSymbol))
            return true;

        ITypeSymbol? rhsType = info.Symbol switch
        {
            ILocalSymbol local => local.Type,
            IParameterSymbol param => param.Type,
            IFieldSymbol field => field.Type,
            IPropertySymbol prop => prop.Type,
            _ => model.GetTypeInfo(rhs).Type
        };

        if (rhsType != null)
        {
            if (rhsType.TypeKind == TypeKind.Delegate) return true;
            if (rhsType.TypeKind != TypeKind.Error) return false;
            return LooksLikeDelegateTypeName(rhsType.Name);
        }

        return false;
    }

    static bool LooksLikeDelegateTypeName(string name) =>
        name is "Action" or "Func" or "EventHandler" or "UnityAction" ||
        name.EndsWith("Handler", StringComparison.Ordinal) ||
        name.EndsWith("Callback", StringComparison.Ordinal) ||
        name.EndsWith("Delegate", StringComparison.Ordinal);

    static bool IsExternalOrInputEventTarget(SemanticModel model, MemberAccessExpressionSyntax target, string eventName)
    {
        if (InputActionEvents.Contains(eventName))
            return true;

        var targetSymbol = model.GetSymbolInfo(target).Symbol;
        if (targetSymbol is IEventSymbol)
            return true;

        if (targetSymbol is IFieldSymbol or IPropertySymbol)
        {
            ITypeSymbol memberType = targetSymbol is IFieldSymbol f ? f.Type : ((IPropertySymbol)targetSymbol).Type;
            if (memberType.TypeKind == TypeKind.Delegate)
                return true;
            if (memberType.TypeKind != TypeKind.Error)
                return false;
        }

        var ownerSymbol = model.GetSymbolInfo(target.Expression).Symbol;
        if (ownerSymbol is INamedTypeSymbol)
            return true;

        if (target.Expression is MemberAccessExpressionSyntax ownerAccess &&
            IsMutableStaticSingletonRoot(model, ownerAccess))
            return true;

        if (LooksLikeTypeNameExpression(model, target.Expression, out string simpleOwner, out _) &&
            ExternalStaticEventOwners.Contains(simpleOwner))
            return true;

        // External component/service event where receiver is a field/property/parameter (not a local arithmetic var).
        if (ownerSymbol is IFieldSymbol or IPropertySymbol or IParameterSymbol)
            return true;

        return false;
    }

    static bool IsOneShotCallback(SemanticModel model, MemberAccessExpressionSyntax target, string eventName)
    {
        if (OneShotTweenCallbacks.Contains(eventName))
            return true;

        if (eventName is "completed" or "Completed")
        {
            var receiverType = model.GetTypeInfo(target.Expression).Type;
            string typeName = receiverType?.Name ?? "";
            if (typeName.Contains("AsyncOperation", StringComparison.Ordinal) ||
                typeName.Contains("Request", StringComparison.Ordinal) ||
                typeName.Contains("Handle", StringComparison.Ordinal) ||
                target.Expression is InvocationExpressionSyntax ||
                model.GetSymbolInfo(target.Expression).Symbol is ILocalSymbol)
                return true;
        }

        return false;
    }
}

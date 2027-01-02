using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using static Cpp2Cs.DeclarationJoin;

namespace Cpp2Cs;

sealed record GeneratedAliases(
    Dictionary<string, string> Types,
    Dictionary<int, IMethodSymbol> LambdaMethods,
    HashSet<string> ResolvedTypes,
    Regex? TypePattern,
    Dictionary<(string Owner, string Method), (string Owner, string Method)>? LambdaMembers)
{
    public MethodContract Align(MethodContract contract, FamilyComparison? comparison = null)
    {
        if (LambdaMembers != null) contract = FamilyComparison.AlignMembers(contract, LambdaMembers);
        if (comparison != null && comparison.Types.Any(pair => Types.GetValueOrDefault(pair.Key) != pair.Value))
        {
            // A family can resolve a type that has conflicting aliases across families.
            var local = new Dictionary<string, string>(Types);
            foreach (var (key, value) in comparison.Types) local[key] = value;
            return FamilyComparison.AlignTypes(contract, local, members: comparison.Members);
        }
        return FamilyComparison.AlignTypes(contract, Types, TypePattern, comparison?.Members);
    }

    public static GeneratedAliases Resolve(
        ImageRow image, Metadata catalog, RuntimeTypes runtime, IAssemblySymbol original, IAssemblySymbol candidate,
        IEnumerable<FamilyComparison> comparisons, IEnumerable<(int Index, IMethodSymbol Method)> methods)
    {
        var aliases = comparisons.Distinct().SelectMany(c => c.Types).Distinct().GroupBy(p => p.Key).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Value);
        var resolvedTypeAliases = ResolveStateMachineAliases(Enumerable.Range(image.Types.Start, image.Types.Count).Select(runtime.Name), candidate, aliases, original);
        var displayClassAliases = ResolveDisplayClassAliases(
            Enumerable.Range(image.Types.Start, image.Types.Count).Select(i => (
                runtime.Name(i),
                Enumerable.Range(catalog.Types[i].Methods.Start, catalog.Types[i].Methods.Count).Select(m => catalog.Methods[m].Name))),
            candidate,
            aliases);
        resolvedTypeAliases.UnionWith(displayClassAliases);
        var typePattern = FamilyComparison.CompileTypePattern(aliases);
        var lambdaMethodAliases = ResolveLambdaMethodAliases(
            methods.Select(m => (m.Index, runtime.Name(catalog.Methods[m.Index].Owner), m.Method, runtime.OpenSignature(m.Index))),
            candidate,
            aliases);
        Dictionary<(string Owner, string Method), (string Owner, string Method)>? lambdaMemberMap = null;
        if (lambdaMethodAliases.Count != 0)
        {
            lambdaMemberMap = [];
            foreach (var (methodIndex, candMethod) in lambdaMethodAliases)
            {
                string owner = $"{image.Name}!{runtime.Name(catalog.Methods[methodIndex].Owner)}";
                lambdaMemberMap[(owner, catalog.Methods[methodIndex].Name)] = (owner, candMethod.MetadataName);
            }
        }
        return new(aliases, lambdaMethodAliases, resolvedTypeAliases, typePattern, lambdaMemberMap);
    }

    internal static bool TryParseStateMachineTypeName(string fullMetadataName, out string enclosing, out string prefix, out string aritySuffix)
    {
        enclosing = "";
        prefix = "";
        aritySuffix = "";
        int plus = fullMetadataName.LastIndexOf('+');
        if (plus <= 0 || plus + 1 >= fullMetadataName.Length) return false;
        if (!TryParseStateMachineNestedName(fullMetadataName[(plus + 1)..], out prefix, out aritySuffix)) return false;
        enclosing = fullMetadataName[..plus];
        return true;
    }

    internal static bool TryParseStateMachineNestedName(string nestedMetadataName, out string prefix, out string aritySuffix)
    {
        prefix = "";
        aritySuffix = "";
        if (!nestedMetadataName.StartsWith('<')) return false;
        int marker = nestedMetadataName.IndexOf(">d__", StringComparison.Ordinal);
        if (marker <= 1) return false;
        int pos = marker + 4;
        int digitsStart = pos;
        while (pos < nestedMetadataName.Length && char.IsAsciiDigit(nestedMetadataName[pos])) pos++;
        if (pos == digitsStart) return false;
        if (pos < nestedMetadataName.Length)
        {
            if (nestedMetadataName[pos] != '`') return false;
            int arityStart = pos + 1;
            int arityPos = arityStart;
            while (arityPos < nestedMetadataName.Length && char.IsAsciiDigit(nestedMetadataName[arityPos])) arityPos++;
            if (arityPos == arityStart || arityPos != nestedMetadataName.Length) return false;
        }
        prefix = nestedMetadataName[..(marker + 4)];
        aritySuffix = nestedMetadataName[pos..];
        return true;
    }

    static IMethodSymbol[] StateMachineOwners(INamedTypeSymbol? type, string method) =>
        type == null ? [] : [.. type.GetMembers().OfType<IMethodSymbol>().Where(m => m.MetadataName == method ||
            !m.ExplicitInterfaceImplementations.IsEmpty && Regex.Replace(m.MetadataName, @"\W", "-") == method).Take(2)];

    internal static bool SameOwnerSignature(IMethodSymbol original, IMethodSymbol candidate) =>
        original.IsStatic == candidate.IsStatic && original.Arity == candidate.Arity && original.RefKind == candidate.RefKind &&
        OpenName(original.ReturnType) == OpenName(candidate.ReturnType) &&
        original.Parameters.Select(p => (p.RefKind, OpenName(p.Type))).SequenceEqual(candidate.Parameters.Select(p => (p.RefKind, OpenName(p.Type))));

    internal static HashSet<string> ResolveStateMachineAliases(IEnumerable<string> nativeTypeNames, IAssemblySymbol candidate, Dictionary<string, string> aliases, IAssemblySymbol? original = null)
    {
        HashSet<string> resolved = new(StringComparer.Ordinal);
        string[] allNative = [.. nativeTypeNames];
        HashSet<string> nativeSet = new(allNative, StringComparer.Ordinal);
        HashSet<string> claimedTargets = new(aliases.Values, StringComparer.Ordinal);
        var nativeGroups = allNative
            .Select(name => TryParseStateMachineTypeName(name, out string enclosing, out string prefix, out string arity)
                ? (Valid: true, Name: name, Enclosing: enclosing, Prefix: prefix, Arity: arity)
                : default)
            .Where(x => x.Valid)
            .GroupBy(x => (x.Enclosing, x.Prefix, x.Arity));

        foreach (var group in nativeGroups.OrderBy(g => g.Key.Enclosing.Length))
        {
            if (group.Count() != 1) continue;
            var entry = group.Single();
            if (aliases.ContainsKey(entry.Name)) continue;
            if (candidate.GetTypeByMetadataName(entry.Name) != null) continue;
            string enclosingName = aliases.GetValueOrDefault(entry.Enclosing, entry.Enclosing);
            var enclosingType = candidate.GetTypeByMetadataName(enclosingName);
            if (enclosingType == null) continue;
            string method = entry.Prefix[1..^4];
            var candidates = StateMachineOwners(enclosingType, method);
            var originals = StateMachineOwners(original?.GetTypeByMetadataName(entry.Enclosing), method);
            if (candidates.Length > 1 || candidates.Length == 0 && method.IndexOfAny(['-', '<', '>', '[', ']']) >= 0) continue;
            if (original != null && (originals.Length != 0 || candidates.Length != 0) &&
                (originals is not [var before] || candidates is not [var after] || !SameOwnerSignature(before, after))) continue;
            var candidateMatches = enclosingType.GetTypeMembers()
                .Where(nt => TryParseStateMachineNestedName(nt.MetadataName, out string p, out string a) && p == entry.Prefix && a == entry.Arity)
                .ToArray();
            if (candidateMatches.Length != 1) continue;
            string candidateName = enclosingName + "+" + candidateMatches[0].MetadataName;
            if (nativeSet.Contains(candidateName) || !claimedTargets.Add(candidateName)) continue;
            aliases[entry.Name] = candidateName;
            resolved.Add(entry.Name);
        }

        return resolved;
    }

    static bool TryParseDisplayClassTypeName(string fullMetadataName, out string enclosing, out string aritySuffix)
    {
        enclosing = "";
        aritySuffix = "";
        int plus = fullMetadataName.LastIndexOf('+');
        if (plus <= 0 || plus + 1 >= fullMetadataName.Length) return false;
        if (!TryParseDisplayClassNestedName(fullMetadataName[(plus + 1)..], out aritySuffix)) return false;
        enclosing = fullMetadataName[..plus];
        return true;
    }

    static bool TryParseDisplayClassNestedName(string nestedMetadataName, out string aritySuffix)
    {
        aritySuffix = "";
        const string prefix = "<>c__DisplayClass";
        if (!nestedMetadataName.StartsWith(prefix, StringComparison.Ordinal)) return false;
        int pos = prefix.Length;
        int firstDigits = pos;
        while (pos < nestedMetadataName.Length && char.IsAsciiDigit(nestedMetadataName[pos])) pos++;
        if (pos == firstDigits || pos >= nestedMetadataName.Length || nestedMetadataName[pos] != '_') return false;
        pos++;
        int secondDigits = pos;
        while (pos < nestedMetadataName.Length && char.IsAsciiDigit(nestedMetadataName[pos])) pos++;
        if (pos == secondDigits) return false;
        if (pos < nestedMetadataName.Length)
        {
            if (nestedMetadataName[pos] != '`') return false;
            int arityStart = pos + 1;
            int arityPos = arityStart;
            while (arityPos < nestedMetadataName.Length && char.IsAsciiDigit(nestedMetadataName[arityPos])) arityPos++;
            if (arityPos == arityStart || arityPos != nestedMetadataName.Length) return false;
        }
        aritySuffix = nestedMetadataName[pos..];
        return true;
    }

    internal static bool TryParseLambdaMethodName(string methodName, out string prefix)
    {
        prefix = "";
        if (!methodName.StartsWith('<')) return false;
        int marker = methodName.IndexOf(">b__", StringComparison.Ordinal);
        if (marker <= 1) return false;
        int pos = marker + 4;
        int firstDigits = pos;
        while (pos < methodName.Length && char.IsAsciiDigit(methodName[pos])) pos++;
        if (pos == firstDigits) return false;
        if (pos < methodName.Length)
        {
            if (methodName[pos] != '_') return false;
            pos++;
            int secondDigits = pos;
            while (pos < methodName.Length && char.IsAsciiDigit(methodName[pos])) pos++;
            if (pos == secondDigits || pos != methodName.Length) return false;
        }
        prefix = methodName[..(marker + 4)];
        return true;
    }

    internal static bool IsLambdaContainerName(string fullMetadataName)
    {
        int plus = fullMetadataName.LastIndexOf('+');
        if (plus <= 0 || plus + 1 >= fullMetadataName.Length) return false;
        string nested = fullMetadataName[(plus + 1)..];
        if (nested == "<>c") return true;
        if (nested.StartsWith("<>c`", StringComparison.Ordinal))
        {
            int pos = 4;
            while (pos < nested.Length && char.IsAsciiDigit(nested[pos])) pos++;
            return pos > 4 && pos == nested.Length;
        }
        return TryParseDisplayClassNestedName(nested, out _);
    }

    static bool TryGetSoleLambdaPrefix(IEnumerable<string> methodNames, out string prefix)
    {
        prefix = "";
        string? found = null;
        foreach (string name in methodNames)
        {
            if (!TryParseLambdaMethodName(name, out string p)) continue;
            if (found == null) found = p;
            else return false;
        }
        if (found == null) return false;
        prefix = found;
        return true;
    }

    internal static HashSet<string> ResolveDisplayClassAliases(
        IEnumerable<(string TypeName, IEnumerable<string> MethodNames)> nativeTypes,
        IAssemblySymbol candidate,
        Dictionary<string, string> aliases)
    {
        HashSet<string> resolved = new(StringComparer.Ordinal);
        var allNative = nativeTypes.ToArray();
        HashSet<string> nativeSet = new(allNative.Select(t => t.TypeName), StringComparer.Ordinal);
        HashSet<string> claimedTargets = new(aliases.Values, StringComparer.Ordinal);
        var nativeGroups = allNative
            .Select(t => TryParseDisplayClassTypeName(t.TypeName, out string enclosing, out string arity) &&
                         TryGetSoleLambdaPrefix(t.MethodNames, out string prefix)
                ? (Valid: true, Name: t.TypeName, Enclosing: enclosing, Prefix: prefix, Arity: arity)
                : default)
            .Where(x => x.Valid)
            .GroupBy(x => (x.Enclosing, x.Prefix, x.Arity));

        foreach (var group in nativeGroups.OrderBy(g => g.Key.Enclosing.Length))
        {
            if (group.Count() != 1) continue;
            var entry = group.Single();
            if (aliases.ContainsKey(entry.Name)) continue;
            if (candidate.GetTypeByMetadataName(entry.Name) != null) continue;
            string enclosingName = aliases.GetValueOrDefault(entry.Enclosing, entry.Enclosing);
            var enclosingType = candidate.GetTypeByMetadataName(enclosingName);
            if (enclosingType == null) continue;
            var candidateMatches = enclosingType.GetTypeMembers()
                .Where(nt => TryParseDisplayClassNestedName(nt.MetadataName, out string a) && a == entry.Arity &&
                             TryGetSoleLambdaPrefix(nt.GetMembers().OfType<IMethodSymbol>().Select(m => m.MetadataName), out string cp) &&
                             cp == entry.Prefix)
                .ToArray();
            if (candidateMatches.Length != 1) continue;
            string candidateName = enclosingName + "+" + candidateMatches[0].MetadataName;
            if (nativeSet.Contains(candidateName) || !claimedTargets.Add(candidateName)) continue;
            aliases[entry.Name] = candidateName;
            resolved.Add(entry.Name);
        }

        return resolved;
    }

    internal static Dictionary<int, IMethodSymbol> ResolveLambdaMethodAliases(
        IEnumerable<(int MethodIndex, string OwnerName, IMethodSymbol Original, MethodSignature Signature)> nativeMethods,
        IAssemblySymbol candidate,
        IReadOnlyDictionary<string, string> aliases)
    {
        Dictionary<int, IMethodSymbol> resolved = [];
        foreach (var ownerGroup in nativeMethods.Where(m => IsLambdaContainerName(m.OwnerName)).GroupBy(m => m.OwnerName, StringComparer.Ordinal))
        {
            string candidateOwnerName = aliases.GetValueOrDefault(ownerGroup.Key, ownerGroup.Key);
            var owner = candidate.GetTypeByMetadataName(candidateOwnerName);
            if (owner == null) continue;
            var ownerList = ownerGroup.ToArray();
            HashSet<string> nativeNames = new(ownerList.Select(m => m.Original.Name), StringComparer.Ordinal);
            HashSet<int> claimed = [];
            var candidateLambdas = owner.GetMembers().OfType<IMethodSymbol>()
                .Select(cm => TryParseLambdaMethodName(cm.MetadataName, out string cp) ? (Valid: true, Prefix: cp, Method: cm) : default)
                .Where(x => x.Valid)
                .ToLookup(x => x.Prefix, x => x.Method, StringComparer.Ordinal);

            var nativeLambdaGroups = ownerList
                .Select(m => TryParseLambdaMethodName(m.Original.Name, out string np) ? (Valid: true, Prefix: np, Item: m) : default)
                .Where(x => x.Valid)
                .GroupBy(x => x.Prefix, StringComparer.Ordinal);

            foreach (var prefixGroup in nativeLambdaGroups)
            {
                if (prefixGroup.Count() != 1) continue;
                var item = prefixGroup.Single().Item;
                if (owner.GetMembers(item.Original.Name).OfType<IMethodSymbol>().Any(m => Matches(m, item.Original, item.Signature)))
                    continue;
                var matches = candidateLambdas[prefixGroup.Key].ToArray();
                if (matches.Length != 1) continue;
                var candidateMethod = matches[0];
                if (nativeNames.Contains(candidateMethod.MetadataName)) continue;
                if (!Matches(candidateMethod, item.Original, item.Signature)) continue;
                if (!claimed.Add(candidateMethod.MetadataToken)) continue;
                resolved[item.MethodIndex] = candidateMethod;
            }
        }
        return resolved;
    }
}

using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace Cpp2Cs;

static partial class DelegateInvokeParity
{
    [GeneratedRegex(@"<>c__DisplayClass\d+(?=_\d+)|(<[^<>+]+>d__)\d+")]
    private static partial Regex GeneratedTypeOrdinal();

    [GeneratedRegex(@"^(<[^<>]+>5__)\d+$")]
    private static partial Regex HoistedLocalOrdinal();

    internal static string NormalizeDeclaringType(string declaringType)
    {
        if (!declaringType.Contains("+<", StringComparison.Ordinal) && !declaringType.StartsWith('<'))
            return declaringType;
        return GeneratedTypeOrdinal().Replace(declaringType, static m =>
            m.Groups[1].Success ? m.Groups[1].Value : "<>c__DisplayClass");
    }

    internal static string NormalizeField(string field) =>
        field.StartsWith('<') && field.Contains(">5__", StringComparison.Ordinal)
            ? HoistedLocalOrdinal().Replace(field, "$1")
            : field;

    static (string Type, string Field) Alias((string DeclaringType, string Field) key) =>
        (NormalizeDeclaringType(key.DeclaringType), NormalizeField(key.Field));

    public static Finding[] Compare(
        MethodContract original,
        MethodContract candidate,
        ulong imageBase,
        PEReader pe,
        int token,
        Func<string, MethodContract?>? resolveOriginal = null)
    {
        if (!original.CompleteExtent || original.DelegateInvokes.Length == 0)
            return [];

        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var reader = pe.GetMetadataReader();
        var method = reader.GetMethodDefinition(handle);
        if (method.RelativeVirtualAddress == 0)
            return [];

        var nativeCalls = original.Calls
            .SelectMany(c => c.Candidates)
            .Select(s => ParentingCall.Normalize(s.Split(" slot ", 2)[0]))
            .ToHashSet(StringComparer.Ordinal);

        HashSet<(string DeclaringType, string Field)> candidateInvokes = [];
        foreach (var inv in candidate.DelegateInvokes)
            candidateInvokes.Add((inv.DeclaringType, inv.Field));

        var expanded = CilClosure.Read(pe, handle, nativeCalls).ToArray();
        foreach (var part in expanded)
            foreach (var inv in part.Contract.DelegateInvokes)
                candidateInvokes.Add((inv.DeclaringType, inv.Field));

        Dictionary<string, (string DeclaringType, string Field)> fieldReadOrigins = new(StringComparer.Ordinal);
        HashSet<string> ambiguous = [];
        void CollectReads(MethodContract body)
        {
            foreach (var f in body.Fields)
                if (f.Access == Iced.Intel.OpAccess.Read && f.DeclaringType != null)
                {
                    string source = f.Receiver + "." + f.Field;
                    var key = (f.DeclaringType, f.Field);
                    if (fieldReadOrigins.TryGetValue(source, out var prior) && prior != key) ambiguous.Add(source);
                    fieldReadOrigins[source] = key;
                }
        }
        CollectReads(candidate);
        foreach (var part in expanded)
            CollectReads(part.Contract);

        var expandedCalls = expanded.SelectMany(b => b.Path).Select(p => (p.Caller.Key, p.Offset)).ToHashSet();
        HashSet<(string DeclaringType, string Field)> forwardedToUnexpanded = [];
        List<string> unexpandedTargets = [];
        void CollectUnexpanded(MethodContract body)
        {
            foreach (var c in body.Calls)
            {
                if (expandedCalls.Contains((body.Key, (int)c.Site)))
                    continue;
                bool anyNonNative = false;
                foreach (var raw in c.Candidates)
                {
                    string target = ParentingCall.Normalize(raw.Split(" slot ", 2)[0]);
                    if (nativeCalls.Contains(target) || IlCalls.IsArrayIntrinsic(target))
                        continue;
                    anyNonNative = true;
                    unexpandedTargets.Add(target);
                }
                if (anyNonNative)
                {
                    foreach (var arg in c.Arguments)
                        if (arg.Value is { Origin.Length: > 0 } val && !ambiguous.Contains(val.Origin) && fieldReadOrigins.TryGetValue(val.Origin, out var fld))
                            forwardedToUnexpanded.Add(fld);
                }
            }
        }
        CollectUnexpanded(candidate);
        foreach (var part in expanded)
            CollectUnexpanded(part.Contract);
        string[] unexpandedNonNative = unexpandedTargets.Distinct(StringComparer.Ordinal).ToArray();

        candidateInvokes.UnionWith(forwardedToUnexpanded);
        var expectedSites = original.DelegateInvokes.DistinctBy(d => (d.DeclaringType, d.Field)).ToArray();
        var nativeTypes = expectedSites.Select(d => d.DeclaringType).Distinct().ToLookup(NormalizeDeclaringType);
        var candidateTypes = candidateInvokes.Select(d => d.DeclaringType).Distinct().ToLookup(NormalizeDeclaringType);
        var nativeAliases = expectedSites.ToLookup(d => Alias((d.DeclaringType, d.Field)));
        var candidateAliases = candidateInvokes.ToLookup(Alias);
        List<Finding> findings = [];
        foreach (var expected in expectedSites)
        {
            var expectedKey = (expected.DeclaringType, expected.Field);
            if (candidateInvokes.Contains(expectedKey)) continue;
            var alias = Alias(expectedKey);
            if (nativeTypes[alias.Type].Count() == 1 && candidateTypes[alias.Type].Count() == 1 &&
                nativeAliases[alias].Count() == 1 && candidateAliases[alias].Count() == 1) continue;
            if (ExplainedByHelper(expectedKey, unexpandedNonNative, resolveOriginal))
                continue;

            string expectedText = $"{expected.DeclaringType}::{expected.Field}.Invoke";
            findings.Add(new(
                "DELEGATE_INVOKE_MISSING",
                "HIGH",
                $"0x{expected.Site - imageBase:X8}",
                expectedText,
                "absent",
                Reports.Fingerprint(new[] { original.Key, "DELEGATE_INVOKE_MISSING", expectedText }),
                false));
        }
        return [.. findings];
    }

    static bool ExplainedByHelper((string DeclaringType, string Field) expectedKey, string[] unexpandedNonNative, Func<string, MethodContract?>? resolveOriginal)
    {
        foreach (var target in unexpandedNonNative)
        {
            if (resolveOriginal?.Invoke(target) is { } helper)
            {
                if (helper.DelegateInvokes.Any(h => (h.DeclaringType, h.Field) == expectedKey))
                    return true;
                if (!helper.CompleteExtent && DeclaringTypeOf(target) is string dt && dt == expectedKey.DeclaringType && !dt.Contains("+<", StringComparison.Ordinal))
                    return true;
            }
            else if (DeclaringTypeOf(target) is string dt && dt == expectedKey.DeclaringType && !dt.Contains("+<", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    static string? DeclaringTypeOf(string signature)
    {
        int bang = signature.IndexOf('!');
        int sep = signature.IndexOf("::", StringComparison.Ordinal);
        return bang >= 0 && sep > bang ? signature[(bang + 1)..sep] : null;
    }
}

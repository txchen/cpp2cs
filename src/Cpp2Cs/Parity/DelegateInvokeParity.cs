using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class DelegateInvokeParity
{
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
        void CollectReads(MethodContract body)
        {
            foreach (var f in body.Fields)
                if (f.Access == Iced.Intel.OpAccess.Read && f.DeclaringType != null)
                    fieldReadOrigins[f.Receiver + "." + f.Field] = (f.DeclaringType, f.Field);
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
                        if (arg.Value is { Origin.Length: > 0 } val && fieldReadOrigins.TryGetValue(val.Origin, out var fld))
                            forwardedToUnexpanded.Add(fld);
                }
            }
        }
        CollectUnexpanded(candidate);
        foreach (var part in expanded)
            CollectUnexpanded(part.Contract);
        string[] unexpandedNonNative = unexpandedTargets.Distinct(StringComparer.Ordinal).ToArray();

        List<Finding> findings = [];
        foreach (var expected in original.DelegateInvokes.DistinctBy(d => (d.DeclaringType, d.Field)))
        {
            if (candidateInvokes.Contains((expected.DeclaringType, expected.Field)))
                continue;
            if (forwardedToUnexpanded.Contains((expected.DeclaringType, expected.Field)))
                continue;
            if (ExplainedByHelper(expected, unexpandedNonNative, resolveOriginal))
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

    static bool ExplainedByHelper(DelegateInvokeSite expected, string[] unexpandedNonNative, Func<string, MethodContract?>? resolveOriginal)
    {
        foreach (var target in unexpandedNonNative)
        {
            if (resolveOriginal?.Invoke(target) is { } helper)
            {
                if (helper.DelegateInvokes.Any(h => h.DeclaringType == expected.DeclaringType && h.Field == expected.Field))
                    return true;
                if (!helper.CompleteExtent && DeclaringTypeOf(target) == expected.DeclaringType)
                    return true;
            }
            else if (DeclaringTypeOf(target) == expected.DeclaringType)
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

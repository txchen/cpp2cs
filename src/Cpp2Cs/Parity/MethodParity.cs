using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class MethodParity
{
    static bool SameSite(string? left, string? right) => left == right ||
        left is ['0', 'x', ..] && right is ['0', 'x', ..] &&
        left.AsSpan(2).TrimStart('0').Equals(right.AsSpan(2).TrimStart('0'), StringComparison.OrdinalIgnoreCase);

    public static Finding[] Compare(MethodContract original, ulong imageBase, PEReader pe, IMethodSymbol method, RegistrationTable? table, ParityOptions options, FamilyComparison? family, Func<string, int, bool> diagnosticSlot, Action<string>? compared = null, Func<string, bool>? originalMethod = null, PEReader? originalPe = null, Func<string, string, bool>? sameVirtualSlot = null, Func<string, MethodContract?>? resolveOriginal = null, Func<MethodContract, FieldAccess[]>? staticRootedFields = null, Func<string, string, bool>? isDevirtualized = null, IAbiLowering? abi = null, Slice? slices = null)
    {
        original = options.MapCalls(original);
        int token = method.MetadataToken;
        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var reader = pe.GetMetadataReader();
        var definition = reader.GetMethodDefinition(handle);
        if (definition.RelativeVirtualAddress == 0) return [];
        var body = pe.GetMethodBody(definition.RelativeVirtualAddress);
        var decoded = CilBody.Read(body, reader);
        var candidate = CilContract.Read(pe, handle, decoded: decoded);
        bool reuse = decoded.Locals.Length != 0 || decoded.Instructions.Any(i => i.Op.Name is "dup" or "starg" or "starg.s");
        abi ??= new Win64();
        var returnFindings = ReturnParity.Compare(original, candidate);
        List<Finding> findings = [.. ExtentParity.Compare(original, body.GetILReader().Length), .. EffectParity.Compare(original, candidate, imageBase, reuse), .. AwaitPhaseOrderParity.Compare(original, candidate, decoded, imageBase, sameVirtualSlot), .. FieldGuardParity.Compare(original, candidate, imageBase), .. NullFallthroughParity.Compare(original, candidate, decoded, imageBase, pe), .. ScalarMathParity.Compare(original, candidate, imageBase), .. ArrayIndexParity.Compare(original, candidate, imageBase), .. SwitchFieldWriteParity.Compare(original, candidate, imageBase), .. VectorAxisCompareParity.Compare(original, candidate, imageBase), .. CollectionAddParity.Compare(original, candidate, imageBase), .. TailMergeCallArgParity.Compare(original, candidate, imageBase, sameVirtualSlot), .. returnFindings, .. (returnFindings.Length == 0 ? TailMergeReturnParity.Compare(original, candidate, imageBase, sameVirtualSlot) : []), .. GuardReturnParity.Compare(original, candidate, imageBase, sameVirtualSlot), .. DiscardedQueryParity.Compare(original, candidate, imageBase, sameVirtualSlot, decoded), .. BoolTailParity.Compare(original, candidate), .. BranchPolarityParity.Compare(original, candidate, decoded, imageBase, sameVirtualSlot), .. LiteralParity.Floats(original, candidate, imageBase, options.CheckFloatMultiplicity, pe, decoded)];
        if (ValueOriginParity.Compare(original, candidate, imageBase, compared) is { } origin) findings.Add(origin);
        else if (abi is Win64 && Win64OriginParity.Compare(original, candidate, decoded, imageBase, compared) is { } copy) findings.Add(copy);
        if (PredicateEffectParity.Compare(original, candidate, decoded, imageBase, compared) is { } predicate) findings.Add(predicate);
        else if (abi is Win64 && VectorRangeParity.Compare(original, candidate, decoded, imageBase, compared) is { } range) findings.Add(range);
        if (abi is Win64)
        {
            if (resolveOriginal != null && ExpressionParity.RegisteredOrder(original, candidate, decoded, pe, imageBase, slices, resolveOriginal, compared) is { } comparator)
                findings.Add(comparator);
            if (ExpressionParity.CallBoundary(original, candidate, decoded, pe, handle, imageBase, compared) is { } boundary)
                findings.Add(boundary);
            if (LocalEffectParity.Compare(original, candidate, decoded, pe, imageBase, slices, compared) is { } sequence)
                findings.Add(sequence);
            if (PredicateEffectParity.Bitmask(original, candidate, decoded, imageBase, compared) is { } mask) findings.Add(mask);
            if (PredicateEffectParity.GuardedCall(original, candidate, decoded, imageBase, compared) is { } guarded &&
                !findings.Any(f => f.Code == guarded.Code && f.Site == guarded.Site)) findings.Add(guarded);
        }
        if (CollectionOrderParity.Compare(original, candidate, imageBase, pe, handle, abi is Win64, compared) is { } order) findings.Add(order);
        if (ControlExitParity.Compare(original, candidate, decoded, imageBase, pe, handle, compared) is { } exit) findings.Add(exit);
        if (BranchPolarityParity.SpriteChoice(original, candidate, decoded, imageBase, abi) is { } sprite) findings.Add(sprite);
        findings.AddRange(candidate.OpaqueHandler
            ? FieldGuardParity.EarlyEqualityExit(original, candidate, decoded, imageBase)
            : FieldGuardParity.EqualitySet(original, candidate, decoded, imageBase));
        findings.AddRange(ScalarMathParity.MissingScale(original, candidate, decoded, imageBase, abi));
        findings.AddRange(UnityNullParity.Compare(original, candidate, reader, method, decoded));
        findings.AddRange(NumericTestParity.Compare(original, candidate, imageBase));
        if (method.Parameters is [{ Type.SpecialType: SpecialType.System_Int32 }]) findings.AddRange(DispatchParity.Compare(original, decoded, !method.IsStatic));
        if (original.Calls.Length != 0 || candidate.Calls.Length != 0 || LiteralParity.NeedsStrings(original, false)) findings.AddRange(IlCalls.Compare(original, imageBase, pe, token, table, options, decoded, candidate, diagnosticSlot, compared, originalMethod, originalPe, sameVirtualSlot, resolveOriginal, staticRootedFields, isDevirtualized, method.ContainingAssembly));
        if (method.ContainingType.GetMembers(method.Name).OfType<IMethodSymbol>().Skip(1).Any()) findings.AddRange(OverloadCoverage.Compare(pe, token, original));
        if (original.Fields.Length != 0) findings.AddRange(FieldParity.Compare(original, imageBase, pe, token, family?.CaptureTypes, resolveOriginal, abi));
        if (abi is Win64)
            foreach (var payload in ExpressionParity.OrderedPayloads(original, candidate, decoded, imageBase, compared))
                if (!findings.Any(f => f.Code == payload.Code && SameSite(f.Site, payload.Site))) findings.Add(payload);
        foreach (var argument in ExpressionParity.OrderedArguments(original, candidate, decoded, pe, imageBase, compared))
            if (!findings.Any(f => f.Code == argument.Code && SameSite(f.Site, argument.Site))) findings.Add(argument);
        if (original.NumericCompares.Length != 0 && candidate.NumericCompares.Length != 0)
        {
            HashSet<ulong> suppressedCmpSites = [];
            foreach (var f in findings)
                if (f.Code is "NUMERIC_CMP_OP_MISMATCH" or "VECTOR_AXIS_COMPARE_MISMATCH" && f.Site is { Length: > 2 } s &&
                    ulong.TryParse(s.AsSpan(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ulong rva))
                    suppressedCmpSites.Add(imageBase + rva);
            findings.AddRange(CompareDirectionParity.Compare(original, candidate, decoded, imageBase, sameVirtualSlot, suppressedSites: suppressedCmpSites));
        }
        if (original.ArithmeticOps.Length != 0 && candidate.ArithmeticOps.Length != 0)
        {
            HashSet<ulong> suppressedArithSites = [];
            HashSet<string> suppressedRmwFields = new(StringComparer.Ordinal);
            foreach (var f in findings)
            {
                if (f.Code is "ARITH_SIGN_MISMATCH" or "DIV_OP_MISSING" && f.Site is { Length: > 2 } s &&
                    ulong.TryParse(s.AsSpan(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ulong rva))
                    suppressedArithSites.Add(imageBase + rva);
                if (f.Code == "FIELD_RMW_SIGN_MISMATCH")
                {
                    int sep = f.Expected.IndexOf(": ", StringComparison.Ordinal);
                    int paren = f.Expected.LastIndexOf(" (", StringComparison.Ordinal);
                    if (sep >= 0 && paren > sep + 2)
                        suppressedRmwFields.Add(f.Expected[(sep + 2)..paren]);
                }
            }
            findings.AddRange(ArithmeticOpParity.Compare(original, candidate, imageBase, suppressedArithSites, suppressedRmwFields, abi is Win64 ? decoded : null));
        }
        if (original.DelegateInvokes.Length != 0) findings.AddRange(DelegateInvokeParity.Compare(original, candidate, imageBase, pe, token, resolveOriginal));
        if (original.TryBlocks.Length != 0) findings.AddRange(CatchHandlerParity.Compare(original, imageBase, pe, handle, decoded, sameVirtualSlot));
        if (returnFindings.Length == 0 && original.CompleteExtent && !original.OpaqueHandler &&
            method.ReturnType.SpecialType is SpecialType.System_Boolean or SpecialType.System_Int32 &&
            (original.Predicates.Length != 0 || original.Calls.Length != 0) && original.Flow.Sum(b => b.Sites.Length) >= 20 &&
            ScalarParity.Read(body.GetILReader(), method.ReturnType.SpecialType == SpecialType.System_Boolean ? "System.Boolean" : "System.Int32") is double value &&
            (original.Returns.Any(r => r.Value == null) || original.Returns.Select(r => r.Value).Distinct().Skip(1).Any() ||
             original.Flow.Any(b => b.Edges.Any(e => e.Kind == "tail call" && !original.Flow.Any(t => t.Start == e.Target))) ||
             method.ReturnType.SpecialType == SpecialType.System_Boolean && original.Returns.Any(r => r.Value == (value == 0 ? "1" : "0"))))
        {
            string code = method.ReturnType.SpecialType == SpecialType.System_Boolean ? "BOOL_RETURN_MISMATCH" : "CONST_INT_RETURN_MISMATCH";
            findings.Add(new(code, "HIGH", null, "computed return", Managed.Number(value), Reports.Fingerprint(new[] { original.Key, code, Managed.Number(value) }), false));
        }
        if (abi is Win64)
            foreach (var finding in ExpressionParity.Compare(original, candidate, decoded, pe, handle, imageBase, slices, compared))
                if (!findings.Any(f => SameSite(f.Site, finding.Site) && (f.Code == finding.Code ||
                    finding.Code == "COMPARE_DIRECTION_MISMATCH" && f.Code is "NUMERIC_CMP_OP_MISMATCH" or "VECTOR_AXIS_COMPARE_MISMATCH")))
                    findings.Add(finding);
        return [.. findings];
    }
}

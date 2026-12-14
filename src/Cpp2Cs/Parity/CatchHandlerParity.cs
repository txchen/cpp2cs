using System.Globalization;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class CatchHandlerParity
{
    const string Code = "CATCH_HANDLER_MISMATCH";

    sealed record NativeClause(int TryBlockIndex, EhHandler Handler, string CatchType, int Ordinal);
    sealed record CandidateClause(
        bool IsFilter,
        string? CatchType,
        HashSet<string> Calls,
        bool HasIndirectOrUnknownCall,
        HashSet<string> UnexpandedLocalCalls,
        HashSet<string> UnmatchedExternalCalls,
        bool HasEmptyArrayAlloc);

    public static Finding[] Compare(
        MethodContract original,
        ulong imageBase,
        PEReader pe,
        MethodDefinitionHandle root,
        CilBody decoded,
        Func<string, string, bool>? sameVirtualSlot = null)
    {
        if (original.TryBlocks.Length == 0 || decoded.Instructions.Length == 0)
            return [];

        List<NativeClause> nativeClauses = [];
        for (int tbIdx = 0; tbIdx < original.TryBlocks.Length; tbIdx++)
        {
            foreach (var h in original.TryBlocks[tbIdx].Handlers)
            {
                if (!IsProvenManagedCatch(h)) continue;
                foreach (string catchType in h.CatchTypes)
                    nativeClauses.Add(new(tbIdx, h, catchType, nativeClauses.Count));
            }
        }
        if (nativeClauses.Count == 0)
            return [];

        var reader = pe.GetMetadataReader();
        var names = new CallNames(reader);
        string image = reader.GetString(reader.GetModuleDefinition().Name);
        var nativeAllCalls = original.Calls
            .Where(c => c.Candidates.Length == 1)
            .Select(c => ParentingCall.Normalize(c.Candidates[0].Split(" slot ", 2)[0]))
            .Concat(nativeClauses.Select(n => n.Handler).Distinct().SelectMany(h => h.Calls).Select(c => ParentingCall.Normalize(c.Target)))
            .ToHashSet(StringComparer.Ordinal);
        var nativeAllCallsBcl = nativeAllCalls.Select(CalleeEquivalence.NormalizeBcl).ToHashSet(StringComparer.Ordinal);

        List<CandidateClause> candidateClauses = [];
        bool hasFinallyOrFault = false;

        void CollectFromBody(CilBody body, MethodDefinitionHandle ownerHandle, CallNames bodyNames)
        {
            foreach (var region in body.Regions)
                if (region.Kind is ExceptionRegionKind.Finally or ExceptionRegionKind.Fault)
                    hasFinallyOrFault = true;

            var catchRegions = body.Regions
                .Where(r => r.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter)
                .ToArray();
            if (catchRegions.Length == 0) return;

            var blocks = body.Blocks();
            var byStart = blocks.ToDictionary(b => b.Start);
            var insByOffset = body.Instructions.ToDictionary(i => i.Offset);

            bool InAnyCatchRegion(int offset) => catchRegions.Any(r =>
                offset >= r.HandlerOffset && offset < r.HandlerOffset + r.HandlerLength ||
                r.Kind == ExceptionRegionKind.Filter && offset >= r.FilterOffset && offset < r.HandlerOffset);

            // Compute normal (non-catch) reachable blocks once per body.
            HashSet<ulong> normalReachable = [];
            Queue<ulong> normalQueue = new();
            if (blocks.Length != 0 && !InAnyCatchRegion((int)blocks[0].Start) && normalReachable.Add(blocks[0].Start))
                normalQueue.Enqueue(blocks[0].Start);
            while (normalQueue.TryDequeue(out ulong cur))
            {
                if (!byStart.TryGetValue(cur, out var blk)) continue;
                foreach (var edge in blk.Edges)
                    if (!InAnyCatchRegion((int)edge.Target) && normalReachable.Add(edge.Target))
                        normalQueue.Enqueue(edge.Target);
                if (blk.Sites.Length != 0 && insByOffset.TryGetValue((int)blk.Sites[^1], out var last) &&
                    (last.Op == OpCodes.Leave || last.Op == OpCodes.Leave_S) && last.Targets is [int t] &&
                    !InAnyCatchRegion(t) && normalReachable.Add((ulong)t))
                    normalQueue.Enqueue((ulong)t);
            }

            foreach (var region in catchRegions)
            {
                bool isFilter = region.Kind == ExceptionRegionKind.Filter;
                string? catchType = isFilter
                    ? null
                    : (region.CatchType.IsNil ? "System.Object" : bodyNames.Owner(region.CatchType));
                if (catchType is "?" || catchType != null && catchType.StartsWith('!'))
                    catchType = null;

                bool InThisRegion(int offset) =>
                    offset >= region.HandlerOffset && offset < region.HandlerOffset + region.HandlerLength ||
                    isFilter && offset >= region.FilterOffset && offset < region.HandlerOffset;

                HashSet<int> regionOffsets = [];
                HashSet<ulong> leaveTargets = [];
                foreach (var ins in body.Instructions)
                {
                    if (!InThisRegion(ins.Offset)) continue;
                    regionOffsets.Add(ins.Offset);
                    if ((ins.Op == OpCodes.Leave || ins.Op == OpCodes.Leave_S) && ins.Targets is [int lt])
                        leaveTargets.Add((ulong)lt);
                }

                Queue<ulong> excQueue = new();
                HashSet<ulong> excVisited = [];
                foreach (ulong target in leaveTargets)
                    if (!normalReachable.Contains(target) && excVisited.Add(target))
                        excQueue.Enqueue(target);
                while (excQueue.TryDequeue(out ulong cur))
                {
                    if (!byStart.TryGetValue(cur, out var blk)) continue;
                    foreach (ulong site in blk.Sites)
                        regionOffsets.Add((int)site);
                    foreach (var edge in blk.Edges)
                        if (!normalReachable.Contains(edge.Target) && excVisited.Add(edge.Target))
                            excQueue.Enqueue(edge.Target);
                }

                var catchInsns = body.Instructions.Where(i => regionOffsets.Contains(i.Offset)).ToArray();
                var catchSlice = new CilBody(catchInsns, body.Locals, []);
                HashSet<string> calls = new(StringComparer.Ordinal);
                bool hasIndirectOrUnknownCall = false;
                HashSet<string> unexpandedLocalCalls = new(StringComparer.Ordinal);
                HashSet<string> unmatchedExternalCalls = new(StringComparer.Ordinal);
                CalleeEquivalence.AddConstrainedCalls(catchSlice, reader, bodyNames, calls);
                bool hasEmptyArrayAlloc = CalleeEquivalence.HasEmptyArrayAllocation(catchSlice);

                foreach (var ins in catchInsns)
                {
                    if (ins.Op == OpCodes.Calli) { hasIndirectOrUnknownCall = true; continue; }
                    if (ins.Op != OpCodes.Call && ins.Op != OpCodes.Callvirt && ins.Op != OpCodes.Newobj) continue;
                    if (bodyNames.Method(ins.Member) is not { } rawTarget) { hasIndirectOrUnknownCall = true; continue; }
                    string normalized = ParentingCall.Normalize(rawTarget);
                    calls.Add(normalized);
                    if (IlCalls.IsArrayIntrinsic(normalized) || nativeAllCalls.Contains(normalized) || nativeAllCallsBcl.Contains(CalleeEquivalence.NormalizeBcl(normalized)))
                        continue;
                    if (!normalized.StartsWith(image + "!", StringComparison.Ordinal))
                    {
                        if (!IsCatchPlumbing(normalized))
                            unmatchedExternalCalls.Add(normalized);
                        continue;
                    }
                    if (TryResolveLocalMethod(reader, bodyNames, ins.Member, ownerHandle, out var helper, out var mArgs, out var tArgs))
                    {
                        var expanded = CilClosure.Read(pe, helper, nativeAllCalls, initialDepth: 1, methodArguments: mArgs, typeArguments: tArgs).ToArray();
                        if (expanded.Length == 0 || expanded.Any(e => !e.Contract.CompleteExtent || e.Contract.Calls.Any(c => c.Candidates.Length != 1)))
                        {
                            unexpandedLocalCalls.Add(normalized);
                            continue;
                        }
                        foreach (var part in expanded)
                        {
                            foreach (var c in part.Contract.Calls)
                                calls.Add(ParentingCall.Normalize(c.Candidates[0]));
                            CalleeEquivalence.AddConstrainedCalls(part.Decoded, reader, new CallNames(reader, [.. part.MethodArguments], [.. part.TypeArguments]), calls);
                            if (!hasEmptyArrayAlloc && CalleeEquivalence.HasEmptyArrayAllocation(part.Decoded))
                                hasEmptyArrayAlloc = true;
                        }
                    }
                    else
                    {
                        unexpandedLocalCalls.Add(normalized);
                    }
                }

                candidateClauses.Add(new(isFilter, catchType, calls, hasIndirectOrUnknownCall, unexpandedLocalCalls, unmatchedExternalCalls, hasEmptyArrayAlloc));
            }
        }

        CollectFromBody(decoded, root, names);

        // If candidate delegates a try/catch to a non-native local helper (inlined by IL2CPP), include its catch regions.
        HashSet<MethodDefinitionHandle> visitedHelpers = [root];
        foreach (var ins in decoded.Instructions)
        {
            if (ins.Op != OpCodes.Call && ins.Op != OpCodes.Callvirt && ins.Op != OpCodes.Newobj) continue;
            if (names.Method(ins.Member) is not { } rawTarget) continue;
            string normalized = ParentingCall.Normalize(rawTarget);
            if (!normalized.StartsWith(image + "!", StringComparison.Ordinal) || nativeAllCalls.Contains(normalized))
                continue;
            if (!TryResolveLocalMethod(reader, names, ins.Member, root, out var helper, out var mArgs, out var tArgs))
                continue;
            if (!visitedHelpers.Add(helper)) continue;
            var helperDef = reader.GetMethodDefinition(helper);
            if (helperDef.RelativeVirtualAddress == 0) continue;
            var helperBody = CilBody.Read(pe.GetMethodBody(helperDef.RelativeVirtualAddress), reader);
            if (helperBody.Regions.Any(r => r.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter))
                CollectFromBody(helperBody, helper, new CallNames(reader, [.. mArgs], [.. tArgs]));
        }

        string? Site(ulong ip) => ip >= imageBase ? $"0x{ip - imageBase:X8}" : null;

        bool CallMatchesCandidate(string expectedCall, CandidateClause cand)
        {
            string expectedBcl = CalleeEquivalence.NormalizeBcl(expectedCall);
            if (cand.Calls.Contains(expectedCall)) return true;
            if (cand.Calls.Any(c => CalleeEquivalence.NormalizeBcl(c) == expectedBcl)) return true;
            if (CalleeEquivalence.Matches(expectedCall, expectedBcl, cand.Calls, cand.HasEmptyArrayAlloc)) return true;
            return sameVirtualSlot != null && cand.Calls.Any(c => sameVirtualSlot(expectedCall, c));
        }

        int CallScore(EhHandler h, CandidateClause cand) =>
            h.Calls.Count(c => !IsCatchPlumbing(ParentingCall.Normalize(c.Target)) && CallMatchesCandidate(ParentingCall.Normalize(c.Target), cand));

        // Match native catch clauses to candidate catch clauses 1-to-1 (preserving multiplicity).
        var matchedCandidate = new Dictionary<int, int>(); // nativeOrdinal -> candidateIndex
        var usedCandidates = new HashSet<int>();

        void MatchPass(Func<NativeClause, CandidateClause, bool> accepts)
        {
            foreach (var nat in nativeClauses)
            {
                if (matchedCandidate.ContainsKey(nat.Ordinal)) continue;
                int bestIdx = -1;
                int bestScore = -1;
                for (int cIdx = 0; cIdx < candidateClauses.Count; cIdx++)
                {
                    if (usedCandidates.Contains(cIdx)) continue;
                    var cand = candidateClauses[cIdx];
                    if (!accepts(nat, cand)) continue;
                    int score = CallScore(nat.Handler, cand);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestIdx = cIdx;
                    }
                }
                if (bestIdx >= 0)
                {
                    matchedCandidate[nat.Ordinal] = bestIdx;
                    usedCandidates.Add(bestIdx);
                }
            }
        }

        // Pass 1: exact exception type match
        MatchPass((nat, cand) => !cand.IsFilter && cand.CatchType == nat.CatchType);
        // Pass 2: bare catch (System.Object) <-> catch (System.Exception)
        MatchPass((nat, cand) => !cand.IsFilter &&
            nat.CatchType is "System.Object" or "System.Exception" &&
            cand.CatchType is "System.Object" or "System.Exception");
        // Pass 3: filter region (1-to-1, does not disable unmatched handlers)
        MatchPass((_, cand) => cand.IsFilter);

        List<Finding> findings = [];

        if (candidateClauses.Count == 0 && hasFinallyOrFault && nativeClauses.All(n => n.CatchType == "System.Object"))
            return [];

        foreach (var nat in nativeClauses)
        {
            if (matchedCandidate.ContainsKey(nat.Ordinal)) continue;
            int unusedIdx = -1;
            for (int cIdx = 0; cIdx < candidateClauses.Count; cIdx++)
            {
                if (!usedCandidates.Contains(cIdx) && !candidateClauses[cIdx].IsFilter && candidateClauses[cIdx].CatchType != null)
                {
                    unusedIdx = cIdx;
                    break;
                }
            }
            string expected = $"catch ({nat.CatchType})";
            if (unusedIdx >= 0)
            {
                usedCandidates.Add(unusedIdx);
                string actual = $"catch ({candidateClauses[unusedIdx].CatchType})";
                findings.Add(new(Code, "HIGH", Site(nat.Handler.Funclet), expected, actual,
                    Reports.Fingerprint([original.Key, Code, "type", nat.Ordinal.ToString(CultureInfo.InvariantCulture), nat.CatchType, actual]), false));
            }
            else
            {
                findings.Add(new(Code, "HIGH", Site(nat.Handler.Funclet), expected, "absent",
                    Reports.Fingerprint([original.Key, Code, "omitted", nat.Ordinal.ToString(CultureInfo.InvariantCulture), nat.CatchType]), false));
            }
        }

        bool CallMayBeHiddenByOpaque(string expectedCall, CandidateClause cand)
        {
            if (cand.HasIndirectOrUnknownCall || cand.UnexpandedLocalCalls.Count != 0)
                return true;
            if (expectedCall.StartsWith(image + "!", StringComparison.Ordinal))
                return false;
            if (cand.UnmatchedExternalCalls.Count == 0)
                return false;
            string expectedBcl = CalleeEquivalence.NormalizeBcl(expectedCall);
            bool expectedIsBcl = expectedBcl.StartsWith("mscorlib.dll!", StringComparison.Ordinal);
            string expectedType = DeclaringTypePart(expectedBcl);
            foreach (string ext in cand.UnmatchedExternalCalls)
            {
                string extBcl = CalleeEquivalence.NormalizeBcl(ext);
                if (extBcl.StartsWith("mscorlib.dll!", StringComparison.Ordinal) && !expectedIsBcl)
                    continue;
                if (IsExceptionGetter(extBcl) && DeclaringTypePart(extBcl) != expectedType)
                    continue;
                return true;
            }
            return false;
        }

        // Per-handler, per-expected-call parity for matched handlers
        foreach (var group in nativeClauses.GroupBy(n => n.Handler))
        {
            var handler = group.Key;
            var matchedForHandler = group
                .Where(n => matchedCandidate.ContainsKey(n.Ordinal))
                .Select(n => candidateClauses[matchedCandidate[n.Ordinal]])
                .ToArray();
            if (matchedForHandler.Length == 0)
                continue;

            HashSet<string> reportedCalls = new(StringComparer.Ordinal);
            foreach (var call in handler.Calls)
            {
                string expectedCall = ParentingCall.Normalize(call.Target);
                if (IsCatchPlumbing(expectedCall) || !reportedCalls.Add(expectedCall))
                    continue;
                if (matchedForHandler.Any(c => CallMatchesCandidate(expectedCall, c) || CallMayBeHiddenByOpaque(expectedCall, c)))
                    continue;
                string expected = $"catch call {expectedCall}";
                findings.Add(new(Code, "HIGH", Site(call.Site), expected, "absent",
                    Reports.Fingerprint([original.Key, Code, "call", expectedCall]), false));
            }
        }

        return [.. findings];
    }

    static bool IsProvenManagedCatch(EhHandler h) =>
        !h.IsFinallyLowering &&
        (!h.HasTypeDescriptor || h.CppType != null) &&
        h.CatchTypes.Length != 0;

    static string DeclaringTypePart(string call)
    {
        int sep = call.IndexOf("::", StringComparison.Ordinal);
        return sep > 0 ? call[..sep] : call;
    }

    static bool IsExceptionGetter(string bclNormalizedCall) =>
        bclNormalizedCall.StartsWith("mscorlib.dll!System.Exception::get_", StringComparison.Ordinal) ||
        bclNormalizedCall.Contains("Exception::get_", StringComparison.Ordinal);

    static bool IsCatchPlumbing(string callee)
    {
        string norm = CalleeEquivalence.NormalizeBcl(callee);
        return norm.Contains(".CompilerServices.", StringComparison.Ordinal) ||
            norm.EndsWith("!System.Object::.ctor()->System.Void", StringComparison.Ordinal) ||
            norm.EndsWith("::Dispose()->System.Void", StringComparison.Ordinal) ||
            norm.StartsWith("mscorlib.dll!System.ThrowHelper::", StringComparison.Ordinal) ||
            norm.Contains("::SetException(", StringComparison.Ordinal) ||
            norm.Contains("+<>", StringComparison.Ordinal);
    }

    static bool TryResolveLocalMethod(
        MetadataReader reader,
        CallNames names,
        EntityHandle member,
        MethodDefinitionHandle current,
        out MethodDefinitionHandle resolved,
        out string[] methodArgs,
        out string[] typeArgs)
    {
        resolved = default;
        methodArgs = [];
        typeArgs = [];
        var handle = member;
        string[] mArgs = [];
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            var spec = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
            mArgs = [.. spec.DecodeSignature(names, default)];
            handle = spec.Method;
        }
        methodArgs = mArgs;
        if (handle.Kind == HandleKind.MemberReference)
        {
            var reference = reader.GetMemberReference((MemberReferenceHandle)handle);
            var instance = names.TypeInstance(reference.Parent);
            if (instance.Type.Kind == HandleKind.TypeDefinition && names.Signature(member) is { } wanted)
            {
                var matches = reader.GetTypeDefinition((TypeDefinitionHandle)instance.Type).GetMethods().Where(h =>
                {
                    var def = reader.GetMethodDefinition(h);
                    if (!reader.StringComparer.Equals(def.Name, reader.GetString(reference.Name))) return false;
                    var sig = def.DecodeSignature(names, (instance.Arguments, [.. mArgs]));
                    return sig.Header == wanted.Header && sig.GenericParameterCount == wanted.GenericParameterCount &&
                        sig.ReturnType == wanted.ReturnType && sig.ParameterTypes.SequenceEqual(wanted.ParameterTypes);
                }).ToArray();
                if (matches is [var match])
                {
                    handle = match;
                    typeArgs = [.. instance.Arguments];
                }
            }
        }
        if (handle.Kind != HandleKind.MethodDefinition) return false;
        resolved = (MethodDefinitionHandle)handle;
        if (resolved == current) return false;
        var def = reader.GetMethodDefinition(resolved);
        return def.RelativeVirtualAddress != 0;
    }
}

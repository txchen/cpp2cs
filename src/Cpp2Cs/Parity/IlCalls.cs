using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class IlCalls
{
    internal static bool IsArrayIntrinsic(string name)
    {
        int sep = name.IndexOf("::", StringComparison.Ordinal);
        return sep > 0 && name[sep - 1] == ']';
    }

    static bool IsKnownOpaqueFrameworkCall(string name)
    {
        string normalized = NormalizeBcl(name);
        return normalized.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.Pool.CollectionPool`", StringComparison.Ordinal) ||
            normalized.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.Pool.PooledObject`", StringComparison.Ordinal) ||
            normalized.StartsWith("mscorlib.dll!System.Collections.Generic.List`1", StringComparison.Ordinal) ||
            normalized.StartsWith("mscorlib.dll!System.Collections.Generic.HashSet`1", StringComparison.Ordinal) ||
            normalized.StartsWith("mscorlib.dll!System.Collections.Generic.Queue`1", StringComparison.Ordinal) ||
            normalized.StartsWith("mscorlib.dll!System.Collections.Generic.Dictionary`2", StringComparison.Ordinal) ||
            normalized.StartsWith("mscorlib.dll!System.Threading.Monitor::", StringComparison.Ordinal) ||
            normalized.EndsWith("!System.Object::.ctor()->System.Void", StringComparison.Ordinal) ||
            normalized.Contains(".CompilerServices.", StringComparison.Ordinal) ||
            normalized.Contains("::AwaitUnsafeOnCompleted", StringComparison.Ordinal) ||
            normalized.Contains("::AwaitOnCompleted", StringComparison.Ordinal);
    }

    static bool IsOpaquePlumbingCall(string name) =>
        name.EndsWith("::Dispose()->System.Void", StringComparison.Ordinal) ||
        name.EndsWith(".Dispose()->System.Void", StringComparison.Ordinal) ||
        name.Contains("::GetEnumerator()->", StringComparison.Ordinal) ||
        name.Contains("+Enumerator<", StringComparison.Ordinal) ||
        name.Contains("+Enumerator::", StringComparison.Ordinal) ||
        name.Contains("::AddWithResize(", StringComparison.Ordinal) ||
        name.Contains(".CompilerServices.", StringComparison.Ordinal) ||
        name.Contains("::AwaitUnsafeOnCompleted", StringComparison.Ordinal) ||
        name.Contains("::AwaitOnCompleted", StringComparison.Ordinal) ||
        name.EndsWith("!System.Object::.ctor()->System.Void", StringComparison.Ordinal) ||
        name.StartsWith("mscorlib.dll!System.Threading.Monitor::", StringComparison.Ordinal) ||
        name.Contains("+<>", StringComparison.Ordinal);

    static CilInstruction[]? StraightLine(CilBody decoded)
    {
        if (decoded.Regions.Length != 0) return null;
        foreach (var i in decoded.Instructions)
        {
            if (i.Targets.Length != 0 || i.Op == OpCodes.Switch || i.Op == OpCodes.Jmp || i.Op == OpCodes.Calli) return null;
            if (i.Op.FlowControl is FlowControl.Throw or FlowControl.Return && i != decoded.Instructions[^1]) return null;
        }
        return decoded.Instructions;
    }

    public static Finding[] Compare(MethodContract contract, ulong imageBase, PEReader pe, int token, RegistrationTable? table = null, ParityOptions? options = null, CilBody? decoded = null, MethodContract? direct = null, Func<string, int, bool>? diagnosticSlot = null, Action<string>? compared = null, Func<string, bool>? originalMethod = null, PEReader? originalPe = null, Func<string, string, bool>? sameVirtualSlot = null, Func<string, MethodContract?>? resolveOriginal = null, Func<MethodContract, FieldAccess[]>? staticRootedFields = null, Func<string, string, bool>? isDevirtualized = null, IAssemblySymbol? candidateAssembly = null)
    {
        var reader = pe.GetMetadataReader();
        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var method = reader.GetMethodDefinition(handle);
        if (method.RelativeVirtualAddress == 0) return [];
        var body = pe.GetMethodBody(method.RelativeVirtualAddress);
        decoded ??= CilBody.Read(body, reader);
        direct ??= CilContract.Read(pe, handle, decoded: decoded);
        if (resolveOriginal != null && contract.CompleteExtent && direct.CompleteExtent && !contract.OpaqueHandler &&
            contract.Calls.Length != 0 && direct.Calls.Length != 0)
            contract = ReconcileForwarders(contract, direct, resolveOriginal);
        var repeated = CallMultiplicity.Compare(contract, imageBase, direct, decoded, new CallNames(reader), options);
        bool Owned(CallSite c) => contract.CompleteExtent || c.Site >= imageBase && contract.Fragments.Any(f => c.Site - imageBase >= f.Begin && c.Site - imageBase < f.End);
        var required = contract.Calls.Where(c => c.Candidates.Length == 1 && c.Result != null && Owned(c)).GroupBy(c => ParentingCall.Normalize(CallSite.Signature(c.Candidates[0]))).ToArray();
        if (direct.Fields.Length != 0)
            required = required.Where(g => !direct.Fields.Any(f => FieldParity.UnityValueGetter(f, g.Key))).ToArray();
        if (contract.CompleteExtent && direct.Calls.Any(c => c.Candidates is [var target] && CalleeEquivalence.IsAwaitableStart(target)))
            required = required.Where(g => !CalleeEquivalence.IsAwaitableStartEffect(g.Key)).ToArray();
        var nativeTargets = required.Select(g => g.Key).ToHashSet();
        ExpandedBody[]? expanded = null;
        ExpandedBody[] Expand() => expanded ??= CilClosure.Read(pe, handle, nativeTargets).ToArray();
        if (repeated.Length == 0 && CallMultiplicity.PositionReadback(contract, direct, imageBase, Expand) is { } position)
            repeated = [position];
        if (contract.OpaqueHandler || !direct.CompleteExtent || direct.Calls.Any(c => c.Candidates.Length != 1))
        {
            var loop = !contract.OpaqueHandler && contract.CompleteExtent && ForeachCleanup.Only(decoded, direct, new CallNames(reader))
                ? direct with { CompleteExtent = true, OpaqueHandler = false } : null;
            return [.. repeated, .. CompareOpaqueVirtualCalls(contract, imageBase, pe, handle, decoded, required, options, sameVirtualSlot, resolveOriginal, isDevirtualized, candidateAssembly, loop)];
        }
        var calls = direct.Calls.SelectMany(c => c.Candidates).Select(ParentingCall.Normalize).ToHashSet();
        var virtualCalls = new HashSet<string>(StringComparer.Ordinal);
        var rootNames = new CallNames(reader);
        AddCallvirtTargets(decoded, rootNames, virtualCalls);
        var aligned = direct;
        var effects = direct.Calls.Select(c => c.Candidates[0]).ToHashSet();
        bool completeEffects = true;
        IEnumerable<Finding> stringFindings = [];
        bool CandidateOnly(string name) => name.StartsWith(direct.Identity.Image + "!", StringComparison.Ordinal) && !IsArrayIntrinsic(name) && !nativeTargets.Contains(ParentingCall.Normalize(name)) && originalMethod?.Invoke(name) != true;
        bool checkStrings = LiteralParity.NeedsStrings(contract, originalPe != null);
        bool completeCoverage = true;
        bool hasEmptyArrayAlloc = CalleeEquivalence.HasEmptyArrayAllocation(decoded);
        bool Local(string name) => name.StartsWith(direct.Identity.Image + "!", StringComparison.Ordinal);
        if (checkStrings && !calls.Any(Local) && !nativeTargets.Any(Local))
            stringFindings = direct.Delegates.Length != 0 || direct.Flow.Length > 1 && direct.Usages.Any(u => u.Usage.Kind == 5)
                ? LiteralParity.Strings(contract, pe, handle, [new([], direct, [], decoded, [], [])], imageBase, options, diagnosticSlot, originalPe)
                : LiteralParity.Strings(contract, direct, imageBase, options, diagnosticSlot);
        else if (checkStrings || calls.Any(Local) && (calls.Any(CandidateOnly) || nativeTargets.Except(calls).Any()))
        {
            expanded = Expand();
            static bool Complete(ExpandedBody b) => b.Contract.CompleteExtent && b.Contract.Calls.All(c => c.Candidates.Length == 1);
            bool IsStubThrowCtor(ExpandedBody b, CallSite c) =>
                b.Path.Length != 0 && b.Decoded.IsNotImplementedStub(reader) &&
                c.Candidates is [var cn] && cn.EndsWith("!System.NotImplementedException::.ctor()->System.Void", StringComparison.Ordinal);
            completeCoverage = expanded.All(Complete);
            completeEffects = expanded.Where(b => b.Path.All(e => CandidateOnly(e.Target))).All(Complete);
            var edges = expanded.Where(b => b.Path.Length != 0).Select(b => (b.Path[^1].Caller, (ulong)b.Path[^1].Offset)).ToHashSet();
            var paths = expanded.Where(Complete).SelectMany(b => b.Contract.Calls.Where(c => !IsStubThrowCtor(b, c)).Select(c => (Body: b, Call: c))).ToArray();
            if (checkStrings) stringFindings = LiteralParity.Strings(contract, pe, handle, expanded, imageBase, options, diagnosticSlot, originalPe);
            static bool Unconditional(ExpandedBody part, CallSite call) => part.Path.All(p => p.InEntry) && part.Contract.Flow.FirstOrDefault()?.Sites.Contains(call.Site) == true;
            var unique = paths.Where(p => p.Body.Path.Length != 0 && p.Body.Path.All(e => !nativeTargets.Contains(ParentingCall.Normalize(e.Target)))).GroupBy(p => ParentingCall.Normalize(p.Call.Candidates[0]))
                .Where(g => !calls.Contains(g.Key) && g.Count() == 1 && required.Any(r => r.Key == g.Key && r.Count() == 1))
                .Select(g => g.Single()).Where(p => Unconditional(p.Body, p.Call));
            aligned = direct with { Calls = [.. direct.Calls, .. unique.Select(p => p.Call)] };
            foreach (var (part, call) in paths.Where(p => p.Body.Path.All(e => CandidateOnly(e.Target))))
            {
                string name = call.Candidates[0];
                if (part.Path.Length != 0 && Unconditional(part, call)) effects.Add(name);
                else if (part.Path.Length != 0) completeEffects = false;
                if (CandidateOnly(name) && !edges.Contains((part.Contract, call.Site)))
                {
                    completeEffects = false;
                    completeCoverage = false;
                }
            }
            calls.UnionWith(paths.Select(p => ParentingCall.Normalize(p.Call.Candidates[0])));
            foreach (var part in expanded.Where(Complete))
            {
                var partNames = new CallNames(reader, [.. part.MethodArguments], [.. part.TypeArguments]);
                CalleeEquivalence.AddConstrainedCalls(part.Decoded, reader, partNames, calls);
                AddCallvirtTargets(part.Decoded, partNames, virtualCalls);
                if (!hasEmptyArrayAlloc && CalleeEquivalence.HasEmptyArrayAllocation(part.Decoded))
                    hasEmptyArrayAlloc = true;
            }
        }
        var il = StraightLine(decoded);
        List<Finding> findings = [.. repeated, .. ComponentParity.Compare(contract, direct, calls, imageBase, completeCoverage, Expand), .. AlignedCallParity.Compare(contract, aligned, imageBase, options, direct), .. stringFindings];
        void Add(string code, string severity, ulong ip, string expected, string actual) => findings.Add(new(code, severity, $"0x{ip - imageBase:X8}", expected, actual, Reports.Fingerprint(new[] { contract.Key, code, expected, actual }), false));
        var names = rootNames;
        CalleeEquivalence.AddConstrainedCalls(decoded, reader, names, calls);
        var bclCalls = calls.Select(NormalizeBcl).ToHashSet(StringComparer.Ordinal);
        bool allowLocalDevirtualizedFallback = options?.AssemblyAliases.Count > 0;
        bool Matches(IGrouping<string, CallSite> group)
        {
            string expectedBcl = NormalizeBcl(group.Key);
            return calls.Contains(group.Key) || ComponentParity.Migrated(group.Key, calls) || bclCalls.Contains(expectedBcl) || group.All(c => LiteralParity.MatchesReplace(c, direct.Calls)) ||
                CalleeEquivalence.Inherited(group.Key, calls, reader, names, candidateAssembly) ||
                group.All(c => c.EquivalentGetter != null && calls.Contains(c.EquivalentGetter)) ||
                CalleeEquivalence.Matches(group.Key, expectedBcl, calls, hasEmptyArrayAlloc) ||
                CalleeEquivalence.MatchesTrailingOptionalParameters(group.Key, calls, reader, names, candidateAssembly) ||
                group.Any(c => c.Slot.HasValue) && MatchesVirtualOverride(group.Key, calls, reader, names, sameVirtualSlot) ||
                !group.Any(c => c.Slot.HasValue) && virtualCalls.Count != 0 && MatchesDevirtualizedCall(group.Key, virtualCalls, reader, names, isDevirtualized, allowLocalDevirtualizedFallback);
        }
        if (!contract.CompleteExtent)
        {
            if (completeCoverage && required.Length != 0) compared?.Invoke("TRUNCATED_CALLEE_MISSING");
            foreach (var group in required.Where(g => completeCoverage && !Matches(g)))
                Add("TRUNCATED_CALLEE_MISSING", "HIGH", group.First().Site, group.Key, "absent");
            return [.. findings];
        }
        var baseCalls = new HashSet<string>(StringComparer.Ordinal);
        var parent = reader.GetTypeDefinition(method.GetDeclaringType()).BaseType;
        if (!parent.IsNil && !reader.StringComparer.Equals(method.Name, ".ctor") && !method.Attributes.HasFlag(System.Reflection.MethodAttributes.Static))
        {
            string signature = names.Method(handle)!;
            string suffix = "!" + names.Owner(parent) + signature[signature.IndexOf("::", StringComparison.Ordinal)..];
            foreach (var op in decoded.Instructions.Where(i => i.Op == OpCodes.Call))
                if (names.Method(op.Member) is { } called && called.EndsWith(suffix, StringComparison.Ordinal) && direct.Calls.FirstOrDefault(c => c.Site == (ulong)op.Offset)?.Arguments.Any(a => a.Role == "receiver" && a.Value?.Origin == "this") == true) baseCalls.Add(called);
        }
        bool Critical(string name) => EngineEffects.Observable(name) || baseCalls.Contains(name) || options?.CriticalCalls.Contains(name) == true;
        bool stub = il is [{ Op: var ret }] && ret == OpCodes.Ret || il is [_, { Op: var throws }] && throws == OpCodes.Throw;
        if (completeCoverage && required.Length != 0 && contract.Calls.All(c => c.Result != null && c.Candidates.Length == 1)) compared?.Invoke("CALLEE_MISSING");
        bool Covered(IGrouping<string, CallSite> group)
        {
            if (group.Any(c => c.StructProducer == null)) return completeCoverage;
            string type = group.First().Arguments.Single().Type;
            if (direct.Fields.Any(f => f.DeclaringType == type) ||
                direct.Calls.Any(c => c.Arguments.Any(a => a.Role != "receiver" && (a.Type == type || a.Type == type + "&")))) return false;
            if (type == "UnityEngine.Rect" && direct.Calls.Any(c => c.Candidates[0] is
                "UnityEngine.CoreModule.dll!UnityEngine.Rect::get_size()->UnityEngine.Vector2" or
                "UnityEngine.CoreModule.dll!UnityEngine.Rect::get_xMax()->System.Single" or
                "UnityEngine.CoreModule.dll!UnityEngine.Rect::get_yMax()->System.Single")) return false;
            var matched = CilClosure.MatchedSites(contract, direct, exactReceiver: false);
            foreach (var getter in group)
            {
                var producer = contract.Calls.Single(c => c.Site == getter.StructProducer);
                if (producer.Candidates is not [var signature] || direct.Calls.Where(c => c.Candidates[0] == signature).ToArray() is not [var peer] ||
                    !matched.Contains(peer.Site)) return false;
            }
            return completeCoverage || CilClosure.CoversHelpers(contract, direct, expanded, (c, _) => Local(c.Candidates[0]) ||
                c.Arguments.Any(a => a.Role != "receiver" && (a.Type == type || a.Type == type + "&")),
                c => c.Candidates[0] == group.Key);
        }
        foreach (var group in required)
        {
            if (!Covered(group) || Matches(group)) continue;
            string? transform = group.Count() == 1 ? MissingTransform(group.First(), group.Key, contract, direct, calls) : null;
            bool high = stub || Critical(group.Key) || transform != null;
            if (!high && (ScalarMath.Matches(group, contract, direct) || DictionaryLookup.Matches(group.Key, contract, direct, decoded, Expand))) continue;
            Add("CALLEE_MISSING", high ? "HIGH" : "MEDIUM", group.First().Site, transform ?? group.Key, "absent");
        }
        if (contract.Calls.All(c => c.IsRuntimeHelper || c.Result != null && c.Candidates.Length == 1))
        {
            if (completeEffects) compared?.Invoke("EXTRA_CRITICAL_CALL");
            if (completeEffects) compared?.Invoke("UNITY_LIFECYCLE_OVERLOAD_MISMATCH");
            var knownCalls = required.Select(g => g.Key).ToHashSet();
            var knownBcl = knownCalls.Select(NormalizeBcl).ToHashSet(StringComparer.Ordinal);
            var virtualKnown = required.Where(g => g.Any(c => c.Slot.HasValue)).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            bool KnownCall(string name, bool isBaseCall) =>
                knownCalls.Contains(name) ||
                knownBcl.Contains(NormalizeBcl(name)) ||
                knownCalls.Any(n => CalleeEquivalence.Inherited(n, [name], reader, names, candidateAssembly)) ||
                (!isBaseCall && virtualKnown.Count != 0 && MatchesVirtualOverride(name, virtualKnown, reader, names, sameVirtualSlot));
            HashSet<(string? DeclaringType, string Field)>? callerFields = null;
            HashSet<string> emitted = new(StringComparer.Ordinal);
            FieldAccess[]? staticFields = null;
            FieldAccess[] StaticFields() => staticFields ??= staticRootedFields?.Invoke(contract) ?? [];
            bool checkExtraGameCalls = options?.ExtraGameCalls == true;
            foreach (var raw in effects)
            {
                bool core = Critical(raw);
                bool game = !core && checkExtraGameCalls && IsExtraGameCall(raw, direct.Identity.Image, originalMethod);
                if (!core && !game) continue;
                string extra = ParentingCall.Normalize(raw);
                if (!emitted.Add(extra) || KnownCall(extra, baseCalls.Contains(raw))) continue;
                if (Local(raw))
                {
                    if (MatchesFieldHelper(extra, contract, direct, pe, decoded, reader, StaticFields)) continue;
                    expanded ??= CilClosure.Read(pe, handle, nativeTargets).ToArray();
                    if (MatchesSmallHelper(raw, contract, direct, expanded)) continue;
                }
                if (game && WasInlined(extra, contract, knownCalls, knownBcl, ref callerFields, resolveOriginal)) continue;
                Add(ParentingCall.IsMutation(extra) && knownCalls.Any(ParentingCall.IsMutation) ? "UNITY_LIFECYCLE_OVERLOAD_MISMATCH" : "EXTRA_CRITICAL_CALL", "HIGH", contract.Entry, "absent", extra);
            }
        }
        if (il == null || contract.Blocks.Length != 1 && table == null && RegistrationOrder.LinearOrder(contract) == null) return findings.ToArray();
        var functions = il.Where(i => i.Op == OpCodes.Ldftn || i.Op == OpCodes.Ldvirtftn).Select(i => names.Method(i.Member)).ToArray();
        if (functions.Contains(null)) return findings.ToArray();
        var expected = contract.Delegates.Where(d => d.Target != null).OrderBy(d => d.Site).ToArray();
        if (expected.Length == 0 && table == null || functions.Any(f => f!.Contains("::<", StringComparison.Ordinal))) return findings.ToArray();
        foreach (var group in expected.GroupBy(d => d.Method))
            if (!functions.Contains(group.Key)) Add("DELEGATE_MISSING", "HIGH", group.First().Site, group.Key, "absent");
        if ((table?.Entries ?? RegistrationOrder.Native(contract)) is { } native && RegistrationOrder.Managed(il, names, native) is { } managed && !native.SequenceEqual(managed))
            Add(native.Length == managed.Length ? "DELEGATE_ORDER_MISMATCH" : "DELEGATE_MISSING", "HIGH", contract.Entry, System.Text.Json.JsonSerializer.Serialize(native), System.Text.Json.JsonSerializer.Serialize(managed));
        return findings.ToArray();
    }

    internal static string? MissingTransform(CallSite call, string target, MethodContract native, MethodContract cil, HashSet<string> closure)
    {
        if (NormalizeBcl(target) == "mscorlib.dll!System.String::Substring(System.Int32,System.Int32)->System.String" &&
            call.Arguments is [{ Value.Origin: var source }, { Value: { Kind: "integer", Bits: 0 } }, { Value: { Kind: "integer", Bits: > 0 and < int.MaxValue } length }] &&
            !closure.Any(t => t.Contains("!System.String::Substring(", StringComparison.Ordinal)) &&
            native.Calls.FirstOrDefault(c => source == $"result:{c.Site:X}") is { Candidates: [var getter], Arguments: [{ Value.Origin: var receiver }] } &&
            getter.Contains("::get_", StringComparison.Ordinal) && receiver.StartsWith("this.", StringComparison.Ordinal))
        {
            string setter = CallSite.Signature(getter).Replace("::get_", "::set_", StringComparison.Ordinal)
                .Replace("()->System.String", "(System.String)->System.Void", StringComparison.Ordinal);
            var writes = native.Calls.Where(c => c.Candidates is [var name] && CallSite.Signature(name) == setter &&
                c.Arguments is [{ Value.Origin: var root }, _] && root == receiver).ToArray();
            if (writes.Length == 2 && writes.Any(c => c.Arguments[1].Value?.Origin == $"result:{call.Site:X}") &&
                cil.Calls.Count(c => c.Candidates is [var name] && name == setter && c.Arguments.FirstOrDefault()?.Value?.Origin == receiver) == 1)
                return $"{target} (0, {length.Bits}) on {receiver}";
        }
        if (target == "UnityEngine.CoreModule.dll!UnityEngine.Mathf::Min(System.Int32,System.Int32)->System.Int32" &&
            call.Arguments is [{ Value: { Kind: "integer", Bits: > 0 and < int.MaxValue } bound }, { Value: { Kind: "index offset", Origin: var input, Text: "+1" } }] &&
            native.Calls.FirstOrDefault(c => input == $"result:{c.Site:X}") is { Candidates: [var producer], Result.Type: "System.Int32" } &&
            cil.Calls.Where(c => c.Candidates is [var name] && name == CallSite.Signature(producer)).ToArray() is [var direct] &&
            cil.Calls.Any(c => c.Candidates is [var name] && NormalizeBcl(name) == "mscorlib.dll!System.Int32::ToString()->System.String" &&
                c.Arguments.FirstOrDefault()?.Value?.IntegerValue?.Origin == $"call:{direct.Site}") &&
            !closure.Any(t => t.Contains("::Min(", StringComparison.Ordinal) || t.Contains("::Clamp(", StringComparison.Ordinal)) &&
            !cil.NumericCompares.Any(c => c.IntConstant == (long)bound.Bits))
            return $"{target} ({bound.Bits}, {CallSite.Signature(producer)} + 1)";
        return null;
    }

    static MethodContract ReconcileForwarders(MethodContract native, MethodContract cil, Func<string, MethodContract?> resolve)
    {
        var candidates = cil.Calls.Where(c => c.Candidates.Length == 1).ToLookup(c => c.Candidates[0]);
        var known = native.Calls.SelectMany(c => c.Candidates).ToHashSet(StringComparer.Ordinal);
        CallSite[]? adjusted = null;
        foreach (var (index, site) in native.Calls.Index())
        {
            if (site.Slot != null || site.Candidates is not [var name] || site.Result == null ||
                site.GenericArguments.Length != 0 || candidates.Contains(name)) continue;
            var seen = new HashSet<string>(StringComparer.Ordinal) { native.Signature };
            for (int depth = 0; depth < 2; depth++)
            {
                if (!name.StartsWith(native.Identity.Image + "!", StringComparison.Ordinal) || !seen.Add(name) ||
                    resolve(name) is not { CompleteExtent: true, OpaqueHandler: false, RawBlocks: [{ Instructions: [var jump] }],
                        Calls: [{ Candidates: [var next], Slot: null, GenericArguments.Length: 0 } target] } ||
                    jump.Mnemonic != Iced.Intel.Mnemonic.Jmp || jump.FlowControl != Iced.Intel.FlowControl.UnconditionalBranch ||
                    target.Site != jump.IP || seen.Contains(next) || known.Contains(next) || target.Result?.Type != site.Result.Type ||
                    !target.Arguments.Select(a => (a.Type, a.IsImplicit)).SequenceEqual(site.Arguments.Select(a => (a.Type, a.IsImplicit)))) break;
                name = next;
                if (!candidates.Contains(name)) continue;
                if (candidates[name].Count() == 1 && known.Add(name))
                {
                    adjusted ??= [.. native.Calls];
                    adjusted[index] = site with { Candidates = [name] };
                }
                break;
            }
        }
        return adjusted == null ? native : native with { Calls = adjusted };
    }

    static bool IsExtraGameCall(string name, string localImage, Func<string, bool>? originalMethod)
    {
        if (!name.StartsWith(localImage + "!", StringComparison.Ordinal)) return false;
        if (originalMethod != null && !originalMethod(name)) return false;
        int bang = localImage.Length;
        int sep = name.IndexOf("::", bang + 1, StringComparison.Ordinal);
        if (sep <= bang + 1) return false;
        int paren = name.IndexOf('(', sep + 2);
        if (paren <= sep + 2) return false;
        var typeSpan = name.AsSpan(bang + 1, sep - bang - 1);
        var methodSpan = name.AsSpan(sep + 2, paren - sep - 2);
        if (IsCompilerGenerated(typeSpan, methodSpan)) return false;
        if (methodSpan.StartsWith("get_", StringComparison.Ordinal)) return false;
        return true;
    }

    static bool IsCompilerGenerated(ReadOnlySpan<char> typeSpan, ReadOnlySpan<char> methodSpan)
    {
        if (methodSpan.StartsWith("<", StringComparison.Ordinal)) return true;
        int depth = 0;
        for (int i = 0; i < typeSpan.Length; i++)
        {
            char c = typeSpan[i];
            if (c == '<')
            {
                if (depth == 0 && (i == 0 || typeSpan[i - 1] is '.' or '+')) return true;
                depth++;
            }
            else if (c == '>' && depth > 0) depth--;
        }
        return false;
    }

    static bool MatchesSmallHelper(string target, MethodContract native, MethodContract caller, ExpandedBody[] bodies)
    {
        if (caller.Calls.Where(c => c.Candidates is [var name] && name == target).ToArray() is not [var site]) return false;
        var child = bodies.FirstOrDefault(b => b.Path is [var step] && step.Offset == (int)site.Site);
        if (child is not { SmallHelper: true }) return false;
        var helper = child.Contract;
        foreach (var field in helper.Fields)
            if (field.Receiver is "" or "?" || !native.Fields.Any(f => f.Access == field.Access && f.Type == field.Type &&
                f.Field == field.Field && f.DeclaringType == field.DeclaringType && f.Receiver == field.Receiver)) return false;

        static string Key(string name) => NormalizeBcl(ParentingCall.Normalize(CallSite.Signature(name)));
        var available = native.Calls.Where(c => c.Result != null && c.Candidates.Length == 1).ToList();
        foreach (var call in helper.Calls)
        {
            if (call.Candidates is not [var name] || caller.Calls.Any(c => c.Candidates.Any(n => Key(n) == Key(name)))) return false;
            bool Matches(CallSite candidate)
            {
                if (Key(candidate.Candidates[0]) != Key(name)) return false;
                var arguments = candidate.Arguments.Where(a => !(a.IsImplicit && a.Role == "result")).ToArray();
                foreach (var argument in call.Arguments)
                {
                    var value = arguments.ElementAtOrDefault(argument.Position)?.Value;
                    bool literal = argument.Value?.Kind == "usage";
                    if (literal != (value?.Kind is "usage" or "string") || literal && argument.Value!.Text != value!.Text) return false;
                    string? origin = argument.Value?.Origin;
                    if (argument.Role == "receiver" && (string.IsNullOrEmpty(origin) || origin != value?.Origin)) return false;
                    if (origin is { Length: > 0 } && value?.Origin is { Length: > 0 } other && origin != other &&
                        (origin == "this" || origin.StartsWith("this.", StringComparison.Ordinal) ||
                         origin.StartsWith("arg", StringComparison.Ordinal) || origin.StartsWith("static.", StringComparison.Ordinal))) return false;
                }
                return true;
            }
            int index = available.FindIndex(Matches);
            if (index < 0) return false;
            available.RemoveAt(index);
        }
        var literals = child.Decoded.Instructions.Where(i => i.Op.Name == "ldstr").ToArray();
        foreach (var literal in literals)
            if (caller.Usages.Any(u => u.Usage.Kind == 5 && u.Usage.Value == literal.Text) ||
                !native.StringReads.Concat(native.Returns.Select(r => r.StringValue)).Concat(native.StringSinks.Select(s => s.Value))
                    .Concat(native.Calls.SelectMany(c => c.Arguments).Select(a => a.Value))
                    .Any(v => v?.Kind is "usage" or "string" && v.Text == literal.Text)) return false;
        return helper.Calls.Length != 0 || helper.Fields.Length != 0 || literals.Length != 0;
    }

    static bool MatchesFieldHelper(string target, MethodContract native, MethodContract caller, PEReader pe, CilBody body, MetadataReader reader, Func<FieldAccess[]> staticFields)
    {
        FieldAccess? SimpleField(CallSite site, CilBody source, int depth)
        {
            if (depth > 4) return null;
            var instruction = source.Instructions.FirstOrDefault(i => (ulong)i.Offset == site.Site);
            if (instruction is not { Op.Name: "call" or "callvirt", Member.Kind: HandleKind.MethodDefinition }) return null;
            var handle = (MethodDefinitionHandle)instruction.Member;
            var method = reader.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0 || method.GetGenericParameters().Count != 0 ||
                method.Attributes.HasFlag(System.Reflection.MethodAttributes.Virtual) &&
                !method.Attributes.HasFlag(System.Reflection.MethodAttributes.Final) &&
                !reader.GetTypeDefinition(method.GetDeclaringType()).Attributes.HasFlag(System.Reflection.TypeAttributes.Sealed)) return null;
            var helper = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
            if (helper.Regions.Length != 0 || helper.Instructions.Length > 12) return null;
            var instructions = helper.Instructions.Where(i => i.Op != OpCodes.Nop).ToArray();
            if (instructions is [.., { StoredLocal: 0 }, { Op.Name: "br.s", Targets: [var jump] },
                { LoadedLocal: 0, Offset: var reload }, { Op.Name: "ret" }] && jump == reload)
                instructions = [.. instructions[..^4], instructions[^1]];
            var ops = instructions.Select(i => i.Op.Name).ToArray();
            bool load = ops is ["ldarg.0" or "ldsfld", .., "ldfld", "ret"] && ops[1..^2].All(op => op == "ldfld");
            if (!load && ops is not (["ldsfld", "ret"] or ["ldarg.0", "ldarg.1", "stfld", "ret"] or
                ["ldarg.0", "stsfld", "ret"] or ["ldarg.0", "call" or "callvirt", "ret"] or ["call", "ret"] or
                ["ldarg.0", "ldarg.1", "call" or "callvirt", "ret"])) return null;
            var bound = CilContract.Read(pe, handle, arguments: site.Arguments, decoded: helper);
            if (bound.Calls is [var nested] && bound.Fields.Length == 0 &&
                nested.Candidates is [var accessor] && (accessor.Contains("::get_") || accessor.Contains("::set_")))
                return SimpleField(nested, helper, depth + 1);
            if (bound.Calls.Length != 0 || bound.Fields.Length == 0) return null;
            foreach (var parent in bound.Fields.SkipLast(1))
                if (parent.IsWrite || !Present(parent)) return null;
            return bound.Fields[^1].Receiver is not ("?" or "") ? bound.Fields[^1] : null;
        }

        bool Present(FieldAccess field)
        {
            bool Matches(FieldAccess f) => f.DeclaringType == field.DeclaringType && f.Field == field.Field &&
                f.Type == field.Type && f.Access == field.Access && f.Receiver == field.Receiver;
            return native.Fields.Any(Matches) || (field.Receiver == "static" || field.Receiver.StartsWith("static.", StringComparison.Ordinal)) &&
                staticFields().Any(Matches);
        }

        FieldAccess? Resolve(CallSite site, int depth)
        {
            if (SimpleField(site, body, depth) is not { } field) return null;
            if (!field.Receiver.StartsWith("call:", StringComparison.Ordinal)) return field;
            var source = caller.Calls.FirstOrDefault(c => $"call:{c.Site}" == field.Receiver);
            if (source == null || Resolve(source, depth + 1) is not { IsWrite: false } parent || !Present(parent)) return null;
            return field with { Receiver = parent.Receiver + "." + parent.Field };
        }

        var sites = caller.Calls.Where(c => c.Candidates is [var name] && name == target).ToArray();
        return sites.Length != 0 && sites.All(site => Resolve(site, 0) is { } field && Present(field));
    }

    static bool WasInlined(string helperName, MethodContract caller, HashSet<string> callerCalls, HashSet<string> callerBclCalls, ref HashSet<(string? DeclaringType, string Field)>? callerFields, Func<string, MethodContract?>? resolveOriginal)
    {
        if (resolveOriginal == null || helperName == caller.Signature) return false;
        if (resolveOriginal(helperName) is not { } helper) return false;
        if (HasWitness(helper, caller, callerCalls, callerBclCalls, ref callerFields)) return true;
        if (!SmallHelper(helper, 120) || helper.Fields.Any(f => f.IsWrite) ||
            helper.Calls.Count(c => !c.IsRuntimeHelper) != 1) return false;
        var visited = new HashSet<string>(StringComparer.Ordinal) { caller.Signature, helperName };
        foreach (var call in helper.Calls)
        {
            if (call.IsRuntimeHelper || call.Slot != null || call.Candidates is not [var target] || call.Result == null ||
                !target.StartsWith(caller.Identity.Image + "!", StringComparison.Ordinal) || !visited.Add(target)) continue;
            if (resolveOriginal(target) is not { } nested || !SmallHelper(nested, 90) ||
                nested.Calls.Any(c => c.Candidates.Any(n => n == caller.Signature || n == helperName || n == target))) continue;
            var effects = nested.Calls.Where(c => !c.IsRuntimeHelper).ToArray();
            if (effects.Length != 0 && !nested.Fields.Any(f => f.IsWrite) &&
                effects.All(c => c.Candidates is [var name] && c.Result != null &&
                    (callerCalls.Contains(name) || callerBclCalls.Contains(NormalizeBcl(name))))) return true;
        }
        return false;
    }

    static bool SmallHelper(MethodContract helper, int limit) =>
        helper.CompleteExtent && !helper.OpaqueHandler && helper.Calls.Length <= limit &&
        helper.Blocks.Sum(b => b.Instructions.Length) <= limit && helper.Flow.Sum(b => b.Sites.Length) <= limit;

    static bool HasWitness(MethodContract helper, MethodContract caller, HashSet<string> callerCalls, HashSet<string> callerBclCalls, ref HashSet<(string? DeclaringType, string Field)>? callerFields)
    {
        foreach (var call in helper.Calls)
        {
            if (call.Candidates.Length != 1 || call.Result == null) continue;
            string target = ParentingCall.Normalize(CallSite.Signature(call.Candidates[0]));
            if (callerCalls.Contains(target) || callerBclCalls.Contains(NormalizeBcl(target))) return true;
        }
        if (helper.Fields.Length != 0 && caller.Fields.Length != 0)
        {
            callerFields ??= caller.Fields.Select(f => (f.DeclaringType, f.Field)).ToHashSet();
            foreach (var field in helper.Fields)
                if (callerFields.Contains((field.DeclaringType, field.Field)) ||
                    field.DeclaringType == null && caller.Fields.Any(f => f.Field == field.Field) ||
                    caller.Fields.Any(f => f.DeclaringType == null && f.Field == field.Field))
                    return true;
        }
        return false;
    }

    static string NormalizeBcl(string name) => CalleeEquivalence.NormalizeBcl(name);

    static Finding[] CompareOpaqueVirtualCalls(MethodContract contract, ulong imageBase, PEReader pe, MethodDefinitionHandle root, CilBody decoded, IGrouping<string, CallSite>[] required, ParityOptions? options, Func<string, string, bool>? sameVirtualSlot, Func<string, MethodContract?>? resolveOriginal = null, Func<string, string, bool>? isDevirtualized = null, IAssemblySymbol? candidateAssembly = null, MethodContract? loop = null)
    {
        var checkedRequired = contract.CompleteExtent
            ? required.Where(g => g.Any(c => c.Slot.HasValue && c.Dispatch != null) || !IsOpaquePlumbingCall(g.Key) && g.Any(c => c.StructProducer == null)).ToArray()
            : required.Where(g => g.Any(c => c.Slot.HasValue && c.Dispatch != null)).ToArray();
        if (checkedRequired.Length == 0) return [];
        var reader = pe.GetMetadataReader();
        var names = new CallNames(reader);
        string image = reader.GetString(reader.GetModuleDefinition().Name);
        var nativeTargets = required.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var nativeTargetsBcl = nativeTargets.Select(NormalizeBcl).ToHashSet(StringComparer.Ordinal);
        HashSet<string> calls = new(StringComparer.Ordinal);
        HashSet<string> virtualCalls = new(StringComparer.Ordinal);
        List<(MethodDefinitionHandle Target, string[] MethodArgs, string[] TypeArgs)> localHelpers = [];
        bool completeCoverage = true;
        bool directCoverage = true;
        bool onlyLoopQueries = loop != null;
        bool simpleLoop = loop != null && !loop.Calls.Any(c => c.Candidates[0].StartsWith(image + "!", StringComparison.Ordinal)) &&
            !nativeTargets.Any(n => n.Contains("!System.Linq.Enumerable::", StringComparison.Ordinal));
        bool hasEmptyArrayAlloc = CalleeEquivalence.HasEmptyArrayAllocation(decoded);

        void AccountExternalCall(string normalized)
        {
            if (IsArrayIntrinsic(normalized) || nativeTargets.Contains(normalized) || nativeTargetsBcl.Contains(NormalizeBcl(normalized)) || IsKnownOpaqueFrameworkCall(normalized))
                return;
            if (loop != null)
            {
                string bcl = NormalizeBcl(normalized);
                bool enumeration = bcl == "mscorlib.dll!System.IDisposable::Dispose()->System.Void" ||
                    bcl.StartsWith("mscorlib.dll!System.Collections.", StringComparison.Ordinal) &&
                    (IsOpaquePlumbingCall(bcl) || bcl.Contains("::MoveNext()", StringComparison.Ordinal) || bcl.Contains("::get_Current()", StringComparison.Ordinal));
                if (enumeration && simpleLoop) return;
                onlyLoopQueries &= enumeration || ComponentParity.Operation(normalized) != null ||
                    normalized is "UnityEngine.CoreModule.dll!UnityEngine.Transform::GetEnumerator()->System.Collections.IEnumerator" or
                        "UnityEngine.CoreModule.dll!UnityEngine.Object::op_Implicit(UnityEngine.Object)->System.Boolean" ||
                    contract.Calls.Any(c => c.Candidates.Contains(normalized));
            }
            if (resolveOriginal?.Invoke(normalized) is { } helper)
            {
                if (!helper.CompleteExtent || helper.OpaqueHandler || helper.Calls.Any(c => !c.IsRuntimeHelper && (c.Candidates.Length != 1 || c.Result == null)))
                {
                    directCoverage = false;
                    return;
                }
                foreach (var hc in helper.Calls)
                    if (!hc.IsRuntimeHelper && hc.Candidates is [var hTarget])
                        calls.Add(ParentingCall.Normalize(CallSite.Signature(hTarget)));
            }
            else if (!IsKnownOpaqueFrameworkCall(normalized))
            {
                directCoverage = false;
            }
        }

        foreach (var ins in decoded.Instructions)
        {
            if (ins.Op == OpCodes.Calli) return [];
            if (ins.Op != OpCodes.Call && ins.Op != OpCodes.Callvirt && ins.Op != OpCodes.Newobj) continue;
            if (names.Method(ins.Member) is not { } target) return [];
            string normalized = ParentingCall.Normalize(target);
            calls.Add(normalized);
            if (ins.Op == OpCodes.Callvirt) virtualCalls.Add(normalized);
            if (!normalized.StartsWith(image + "!", StringComparison.Ordinal))
            {
                AccountExternalCall(normalized);
                continue;
            }
            if (IsArrayIntrinsic(normalized) || nativeTargets.Contains(normalized)) continue;
            var member = ins.Member;
            string[] methodArgs = [];
            string[] typeArgs = [];
            if (member.Kind == HandleKind.MethodSpecification)
            {
                var spec = reader.GetMethodSpecification((MethodSpecificationHandle)member);
                methodArgs = [.. spec.DecodeSignature(names, default)];
                member = spec.Method;
            }
            if (member.Kind == HandleKind.MemberReference)
            {
                var reference = reader.GetMemberReference((MemberReferenceHandle)member);
                var instance = names.TypeInstance(reference.Parent);
                if (instance.Type.Kind == HandleKind.TypeDefinition && names.Signature(ins.Member) is { } wanted)
                {
                    var matches = reader.GetTypeDefinition((TypeDefinitionHandle)instance.Type).GetMethods().Where(h =>
                    {
                        var def = reader.GetMethodDefinition(h);
                        if (!reader.StringComparer.Equals(def.Name, reader.GetString(reference.Name))) return false;
                        var sig = def.DecodeSignature(names, (instance.Arguments, [.. methodArgs]));
                        return sig.Header == wanted.Header && sig.GenericParameterCount == wanted.GenericParameterCount &&
                            sig.ReturnType == wanted.ReturnType && sig.ParameterTypes.SequenceEqual(wanted.ParameterTypes);
                    }).ToArray();
                    if (matches is [var resolved])
                    {
                        member = resolved;
                        typeArgs = [.. instance.Arguments];
                    }
                }
            }
            if (member.Kind != HandleKind.MethodDefinition) { completeCoverage = false; continue; }
            var defHandle = (MethodDefinitionHandle)member;
            if (defHandle == root) continue;
            var def = reader.GetMethodDefinition(defHandle);
            if (def.RelativeVirtualAddress == 0) { completeCoverage = false; continue; }
            var declaring = reader.GetTypeDefinition(def.GetDeclaringType());
            if (declaring.GetGenericParameters().Count != typeArgs.Length || def.GetGenericParameters().Count != methodArgs.Length)
            {
                completeCoverage = false;
                continue;
            }
            if (ins.Op == OpCodes.Callvirt &&
                def.Attributes.HasFlag(System.Reflection.MethodAttributes.Virtual) &&
                !def.Attributes.HasFlag(System.Reflection.MethodAttributes.Final) &&
                !declaring.Attributes.HasFlag(System.Reflection.TypeAttributes.Sealed))
            {
                onlyLoopQueries = false;
                continue;
            }
            localHelpers.Add((defHandle, methodArgs, typeArgs));
        }

        CalleeEquivalence.AddConstrainedCalls(decoded, reader, names, calls);

        bool allowLocalDevirtualizedFallback = options?.AssemblyAliases.Count > 0;
        bool OpaqueMatches(IGrouping<string, CallSite> group, HashSet<string> bclSet)
        {
            string expectedBcl = NormalizeBcl(group.Key);
            return calls.Contains(group.Key) || ComponentParity.Migrated(group.Key, calls) || bclSet.Contains(expectedBcl) ||
                CalleeEquivalence.Inherited(group.Key, calls, reader, names, candidateAssembly) ||
                group.All(c => c.EquivalentGetter != null && calls.Contains(c.EquivalentGetter)) ||
                CalleeEquivalence.Matches(group.Key, expectedBcl, calls, hasEmptyArrayAlloc) ||
                CalleeEquivalence.MatchesTrailingOptionalParameters(group.Key, calls, reader, names, candidateAssembly) ||
                group.Any(c => c.Slot.HasValue) && MatchesVirtualOverride(group.Key, calls, reader, names, sameVirtualSlot) ||
                !group.Any(c => c.Slot.HasValue) && virtualCalls.Count != 0 && MatchesDevirtualizedCall(group.Key, virtualCalls, reader, names, isDevirtualized, allowLocalDevirtualizedFallback);
        }

        var initialBcl = calls.Select(NormalizeBcl).ToHashSet(StringComparer.Ordinal);
        if (loop == null && checkedRequired.All(g => OpaqueMatches(g, initialBcl)))
            return [];

        foreach (var (helper, methodArgs, typeArgs) in localHelpers)
        {
            var expanded = CilClosure.Read(pe, helper, nativeTargets, initialDepth: 1, methodArguments: methodArgs, typeArguments: typeArgs).ToArray();
            if (expanded.Length == 0) { completeCoverage = false; continue; }
            var edges = expanded.Where(b => b.Path.Length != 0).Select(b => (b.Path[^1].Caller, (ulong)b.Path[^1].Offset)).ToHashSet();
            foreach (var part in expanded)
            {
                if (!part.Contract.CompleteExtent || part.Contract.Calls.Any(c => c.Candidates.Length != 1))
                {
                    completeCoverage = false;
                    continue;
                }
                foreach (var c in part.Contract.Calls)
                {
                    string name = ParentingCall.Normalize(c.Candidates[0]);
                    calls.Add(name);
                    if (!name.StartsWith(image + "!", StringComparison.Ordinal))
                        AccountExternalCall(name);
                    else if (!IsArrayIntrinsic(name) && !nativeTargets.Contains(name) && !edges.Contains((part.Contract, c.Site)))
                        completeCoverage = false;
                }
                var partNames = new CallNames(reader, [.. part.MethodArguments], [.. part.TypeArguments]);
                CalleeEquivalence.AddConstrainedCalls(part.Decoded, reader, partNames, calls);
                AddCallvirtTargets(part.Decoded, partNames, virtualCalls);
                if (!hasEmptyArrayAlloc && CalleeEquivalence.HasEmptyArrayAllocation(part.Decoded))
                    hasEmptyArrayAlloc = true;
            }
        }

        if (!completeCoverage) return [];
        var finalBcl = calls.Select(NormalizeBcl).ToHashSet(StringComparer.Ordinal);
        List<Finding> findings = [];
        if (loop != null)
            findings.AddRange(ComponentParity.Compare(contract, loop, calls, imageBase));
        string code = contract.CompleteExtent ? "CALLEE_MISSING" : "TRUNCATED_CALLEE_MISSING";
        foreach (var group in checkedRequired)
        {
            bool isVirtual = group.Any(c => c.Slot.HasValue && c.Dispatch != null);
            if (!isVirtual && !directCoverage && !(onlyLoopQueries && EngineEffects.Observable(group.Key))) continue;
            if (OpaqueMatches(group, finalBcl)) continue;
            string severity = !contract.CompleteExtent || EngineEffects.Observable(group.Key) || options?.CriticalCalls.Contains(group.Key) == true ? "HIGH" : "MEDIUM";
            findings.Add(new(code, severity, $"0x{group.First().Site - imageBase:X8}", group.Key, "absent",
                Reports.Fingerprint(new[] { contract.Key, code, group.Key, "absent" }), false));
        }
        return [.. findings];
    }

    static void AddCallvirtTargets(CilBody decoded, CallNames names, HashSet<string> virtualCalls)
    {
        foreach (var ins in decoded.Instructions)
            if (ins.Op == OpCodes.Callvirt && names.Method(ins.Member) is { } target)
                virtualCalls.Add(ParentingCall.Normalize(target));
    }

    static bool MatchesDevirtualizedCall(
        string expected,
        IReadOnlySet<string> virtualCalls,
        MetadataReader reader,
        CallNames names,
        Func<string, string, bool>? isDevirtualized,
        bool allowLocalFallback)
    {
        int bang = expected.IndexOf('!');
        int sep = expected.IndexOf("::", StringComparison.Ordinal);
        if (bang < 0 || sep <= bang) return false;
        string expectedNorm = NormalizeBcl(expected);
        int expNormBang = expectedNorm.IndexOf('!');
        int expNormSep = expectedNorm.IndexOf("::", StringComparison.Ordinal);
        string expectedImage = expectedNorm[..expNormBang];
        string expectedType = expectedNorm[(expNormBang + 1)..expNormSep];
        string suffix = expectedNorm[expNormSep..];
        string localImage = reader.GetString(reader.GetModuleDefinition().Name);
        Dictionary<string, TypeDefinitionHandle>? localTypes = null;

        bool LocalDerivesOrImplements(string derivedType, string targetImage, string targetType)
        {
            if (expectedImage != localImage) return false;
            localTypes ??= BuildLocalTypeMap(reader, names);
            int lt = derivedType.IndexOf('<');
            string openDerived = lt >= 0 ? derivedType[..lt] : derivedType;
            if (!localTypes.TryGetValue(openDerived, out var derivedHandle)) return false;

            string targetDecl = $"{targetImage}!{targetType}{suffix}";

            bool HasConflictingMethodImpl(TypeDefinitionHandle stopAt, MethodDefinitionHandle matchedBody)
            {
                var h = derivedHandle;
                for (int d = 0; d < 32; d++)
                {
                    var td = reader.GetTypeDefinition(h);
                    foreach (var implHandle in td.GetMethodImplementations())
                    {
                        var impl = reader.GetMethodImplementation(implHandle);
                        if (names.Method(impl.MethodDeclaration) is { } decl &&
                            NormalizeBcl(decl) == targetDecl &&
                            impl.MethodBody != matchedBody)
                            return true;
                    }
                    if (h == stopAt || td.BaseType.IsNil) break;
                    var next = names.TypeInstance(td.BaseType).Type;
                    if (next.Kind != HandleKind.TypeDefinition) break;
                    h = (TypeDefinitionHandle)next;
                }
                return false;
            }

            bool ImplementsInterface(TypeDefinitionHandle tdHandle, HashSet<string> visitedIfaces)
            {
                var td = reader.GetTypeDefinition(tdHandle);
                foreach (var implHandle in td.GetInterfaceImplementations())
                {
                    var iface = reader.GetInterfaceImplementation(implHandle).Interface;
                    string ifaceType = names.Owner(iface);
                    string rawIfaceImg = names.TypeImage(iface);
                    string ifaceImg = NormalizeBcl($"{rawIfaceImg}!{ifaceType}::X()->System.Void");
                    ifaceImg = ifaceImg[..ifaceImg.IndexOf('!')];
                    if (ifaceImg == targetImage && ifaceType == targetType)
                        return true;
                    var unwrapped = names.TypeInstance(iface).Type;
                    if (unwrapped.Kind == HandleKind.TypeDefinition && visitedIfaces.Add(ifaceType) &&
                        ImplementsInterface((TypeDefinitionHandle)unwrapped, visitedIfaces))
                        return true;
                }
                return false;
            }

            MethodDefinitionHandle matchedMethod = default;
            bool blockedBaseOverride = false;
            var curHandle = derivedHandle;
            var visitedIfaces = new HashSet<string>(StringComparer.Ordinal);
            for (int depth = 0; depth < 32; depth++)
            {
                var td = reader.GetTypeDefinition(curHandle);
                foreach (var mh in td.GetMethods())
                {
                    if (names.Method(mh) is not { } full || !full.EndsWith(suffix, StringComparison.Ordinal)) continue;
                    var md = reader.GetMethodDefinition(mh);
                    if (!md.Attributes.HasFlag(System.Reflection.MethodAttributes.Virtual)) return false;
                    if (matchedMethod.IsNil) matchedMethod = mh;
                    if (md.Attributes.HasFlag(System.Reflection.MethodAttributes.NewSlot))
                        blockedBaseOverride = true;
                    break;
                }
                if (!matchedMethod.IsNil && ImplementsInterface(curHandle, visitedIfaces))
                    return !HasConflictingMethodImpl(curHandle, matchedMethod);
                if (td.BaseType.IsNil) return false;
                string baseType = names.Owner(td.BaseType);
                string rawBaseImg = names.TypeImage(td.BaseType);
                string baseImg = NormalizeBcl($"{rawBaseImg}!{baseType}::X()->System.Void");
                baseImg = baseImg[..baseImg.IndexOf('!')];
                if (!blockedBaseOverride && !matchedMethod.IsNil && baseImg == targetImage && baseType == targetType)
                    return true;
                if (blockedBaseOverride) return false;
                var next = names.TypeInstance(td.BaseType).Type;
                if (next.Kind != HandleKind.TypeDefinition) return false;
                curHandle = (TypeDefinitionHandle)next;
            }
            return false;
        }

        foreach (string cand in virtualCalls)
        {
            string candNorm = NormalizeBcl(cand);
            if (!candNorm.EndsWith(suffix, StringComparison.Ordinal)) continue;
            if (candNorm == expectedNorm) continue;
            if (isDevirtualized != null)
            {
                if (isDevirtualized(expected, cand)) return true;
                if (!allowLocalFallback) continue;
            }
            int cb = candNorm.IndexOf('!');
            int cs = candNorm.IndexOf("::", StringComparison.Ordinal);
            if (cb > 0 && cs > cb && LocalDerivesOrImplements(expectedType, candNorm[..cb], candNorm[(cb + 1)..cs]))
                return true;
        }
        return false;
    }

    static bool MatchesVirtualOverride(string expected, IReadOnlySet<string> calls, MetadataReader reader, CallNames names, Func<string, string, bool>? sameVirtualSlot)
    {
        int bang = expected.IndexOf('!');
        int sep = expected.IndexOf("::", StringComparison.Ordinal);
        if (bang < 0 || sep <= bang) return false;
        string expectedImage = expected[..bang];
        string expectedType = expected[(bang + 1)..sep];
        string suffix = expected[sep..];
        string localImage = reader.GetString(reader.GetModuleDefinition().Name);
        Dictionary<string, TypeDefinitionHandle>? localTypes = null;

        bool LocalSameSlot(string derivedType, string ancestorType)
        {
            if (expectedImage != localImage) return false;
            localTypes ??= BuildLocalTypeMap(reader, names);
            if (!localTypes.TryGetValue(derivedType, out var derivedHandle)) return false;
            string? current = derivedType;
            for (int depth = 0; depth < 32 && current != null; depth++)
            {
                if (!localTypes.TryGetValue(current, out var curHandle)) return false;
                var td = reader.GetTypeDefinition(curHandle);
                foreach (var mh in td.GetMethods())
                {
                    if (names.Method(mh) is not { } full || !full.EndsWith(suffix, StringComparison.Ordinal)) continue;
                    var md = reader.GetMethodDefinition(mh);
                    if (!md.Attributes.HasFlag(System.Reflection.MethodAttributes.Virtual)) return false;
                    if (current != ancestorType && md.Attributes.HasFlag(System.Reflection.MethodAttributes.NewSlot))
                        return false;
                    break;
                }
                if (current == ancestorType) return true;
                if (td.BaseType.IsNil) return false;
                current = names.Owner(td.BaseType);
                if (current == ancestorType) return true;
            }
            return false;
        }

        foreach (string cand in calls)
        {
            if (!cand.EndsWith(suffix, StringComparison.Ordinal)) continue;
            if (sameVirtualSlot != null)
            {
                if (sameVirtualSlot(expected, cand)) return true;
                continue;
            }
            int cb = cand.IndexOf('!');
            int cs = cand.IndexOf("::", StringComparison.Ordinal);
            if (cb < 0 || cs <= cb) continue;
            string candImage = cand[..cb];
            string candType = cand[(cb + 1)..cs];
            if (candImage == expectedImage && (LocalSameSlot(expectedType, candType) || LocalSameSlot(candType, expectedType)))
                return true;
        }
        return false;
    }

    static Dictionary<string, TypeDefinitionHandle> BuildLocalTypeMap(MetadataReader reader, CallNames names)
    {
        Dictionary<string, TypeDefinitionHandle> map = new(StringComparer.Ordinal);
        foreach (var handle in reader.TypeDefinitions)
            map[names.GetTypeFromDefinition(reader, handle, 0)] = handle;
        return map;
    }
}

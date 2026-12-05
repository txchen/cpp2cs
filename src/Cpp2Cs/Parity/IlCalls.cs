using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

record IlTokens(OpCode Op, EntityHandle Member, string? Text, int Integer);

static class IlCalls
{
    static List<IlTokens>? StraightLine(CilBody decoded)
    {
        if (decoded.Regions.Length != 0) return null;
        List<IlTokens> result = [];
        foreach (var i in decoded.Instructions)
        {
            if (i.Targets.Length != 0 || i.Op == OpCodes.Switch || i.Op == OpCodes.Jmp || i.Op == OpCodes.Calli) return null;
            if (i.Op.FlowControl is FlowControl.Throw or FlowControl.Return && i != decoded.Instructions[^1]) return null;
            result.Add(new(i.Op, i.Member, i.Text, unchecked((int)i.Bits)));
        }
        return result;
    }

    public static Finding[] Compare(MethodContract contract, ulong imageBase, PEReader pe, int token, RegistrationTable? table = null, ParityOptions? options = null, CilBody? decoded = null, MethodContract? direct = null, Func<string, int, bool>? diagnosticSlot = null, Action<string>? compared = null, Func<string, bool>? originalMethod = null, PEReader? originalPe = null)
    {
        if (contract.OpaqueHandler) return [];
        var reader = pe.GetMetadataReader();
        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var method = reader.GetMethodDefinition(handle);
        if (method.RelativeVirtualAddress == 0) return [];
        var body = pe.GetMethodBody(method.RelativeVirtualAddress);
        decoded ??= CilBody.Read(body, reader);
        direct ??= CilContract.Read(pe, handle, decoded: decoded);
        if (!direct.CompleteExtent || direct.Calls.Any(c => c.Candidates.Length != 1)) return [];
        var calls = direct.Calls.SelectMany(c => c.Candidates).Select(ParentingCall.Normalize).ToHashSet();
        bool Owned(CallSite c) => contract.CompleteExtent || c.Site >= imageBase && contract.Fragments.Any(f => c.Site - imageBase >= f.Begin && c.Site - imageBase < f.End);
        var required = contract.Calls.Where(c => c.Candidates.Length == 1 && c.Result != null && Owned(c)).GroupBy(c => ParentingCall.Normalize(c.Candidates[0].Split(" slot ", StringSplitOptions.None)[0])).ToArray();
        var aligned = direct;
        var effects = direct.Calls.Select(c => c.Candidates[0]).ToHashSet();
        bool completeEffects = true;
        IEnumerable<Finding> stringFindings = [];
        var nativeTargets = required.Select(g => g.Key).ToHashSet();
        bool CandidateOnly(string name) => name.StartsWith(direct.Identity.Image + "!", StringComparison.Ordinal) && !nativeTargets.Contains(ParentingCall.Normalize(name)) && originalMethod?.Invoke(name) != true;
        bool checkStrings = LiteralParity.NeedsStrings(contract, originalPe != null);
        bool completeCoverage = true;
        bool Local(string name) => name.StartsWith(direct.Identity.Image + "!", StringComparison.Ordinal);
        if (checkStrings && !calls.Any(Local) && !nativeTargets.Any(Local))
            stringFindings = LiteralParity.Strings(contract, direct, imageBase, options, diagnosticSlot);
        else if (checkStrings || calls.Any(Local) && (calls.Any(CandidateOnly) || nativeTargets.Except(calls).Any()))
        {
            var expanded = CilClosure.Read(pe, handle, nativeTargets).ToArray();
            static bool Complete(ExpandedBody b) => b.Contract.CompleteExtent && b.Contract.Calls.All(c => c.Candidates.Length == 1);
            completeCoverage = expanded.All(Complete);
            completeEffects = expanded.Where(b => b.Path.All(e => CandidateOnly(e.Target))).All(Complete);
            var edges = expanded.Where(b => b.Path.Length != 0).Select(b => (b.Path[^1].Caller, (ulong)b.Path[^1].Offset)).ToHashSet();
            var paths = expanded.Where(Complete).SelectMany(b => b.Contract.Calls.Select(c => (Body: b, Call: c))).ToArray();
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
        }
        var il = StraightLine(decoded);
        List<Finding> findings = [.. completeCoverage ? ComponentParity.Compare(contract, direct, calls, imageBase) : [], .. AlignedCallParity.Compare(contract, aligned, imageBase, options), .. stringFindings];
        void Add(string code, string severity, ulong ip, string expected, string actual) => findings.Add(new(code, severity, $"0x{ip - imageBase:X8}", expected, actual, Reports.Fingerprint(new[] { contract.Key, code, expected, actual }), false));
        if (!contract.CompleteExtent)
        {
            if (completeCoverage && required.Length != 0) compared?.Invoke("TRUNCATED_CALLEE_MISSING");
            foreach (var group in required.Where(g => completeCoverage && !calls.Contains(g.Key)))
                Add("TRUNCATED_CALLEE_MISSING", "HIGH", group.First().Site, group.Key, "absent");
            return [.. findings];
        }
        var names = new CallNames(reader);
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
        foreach (var group in required)
            if (completeCoverage && !calls.Contains(group.Key)) Add("CALLEE_MISSING", stub || Critical(group.Key) ? "HIGH" : "MEDIUM", group.First().Site, group.Key, "absent");
        bool KnownEffect(Obligation open)
        {
            if (open.Reason == "return value") return true;
            if (open.Reason != "unresolved memory access") return false;
            var instruction = contract.Blocks.SelectMany(b => b.Instructions).FirstOrDefault(i => i.IP == open.Site);
            return !instruction.IsInvalid && instruction.FlowControl == Iced.Intel.FlowControl.Next && new Iced.Intel.InstructionInfoFactory().GetInfo(instruction).GetUsedMemory().All(m => m.Access is Iced.Intel.OpAccess.Read or Iced.Intel.OpAccess.CondRead);
        }
        if (contract.Unknowns.All(KnownEffect) && contract.Calls.All(c => c.Result != null && c.Candidates.Length == 1))
        {
            if (completeEffects) compared?.Invoke("EXTRA_CRITICAL_CALL");
            if (completeEffects) compared?.Invoke("UNITY_LIFECYCLE_OVERLOAD_MISMATCH");
            var knownCalls = required.Select(g => g.Key).ToHashSet();
            foreach (var extra in effects.Where(Critical).Select(ParentingCall.Normalize).Distinct().Where(name => !knownCalls.Contains(name)))
                Add(ParentingCall.IsMutation(extra) && knownCalls.Any(ParentingCall.IsMutation) ? "UNITY_LIFECYCLE_OVERLOAD_MISMATCH" : "EXTRA_CRITICAL_CALL", "HIGH", contract.Entry, "absent", extra);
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
}

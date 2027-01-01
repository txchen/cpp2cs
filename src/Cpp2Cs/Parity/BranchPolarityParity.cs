using System.Globalization;
using System.Reflection.Emit;
using Iced.Intel;
using FlowControl = Iced.Intel.FlowControl;

namespace Cpp2Cs;

static class BranchPolarityParity
{
    internal readonly record struct Landmark(string Description, ulong NativeSite, ulong CandidateSite);
    internal readonly record struct BypassOutcome(bool? BoolReturn, (string FieldKey, bool Value)? BoolFieldWrite, ulong? ResolvedTarget);

    internal static bool IsGuardCall(string signature) =>
        signature.EndsWith("->System.Boolean", StringComparison.Ordinal) &&
        !signature.Contains("::op_", StringComparison.Ordinal) &&
        !signature.Contains("::Equals(", StringComparison.Ordinal) &&
        !signature.Contains("::ReferenceEquals(", StringComparison.Ordinal);

    public static Finding[] Compare(
        MethodContract original,
        MethodContract candidate,
        CilBody? candidateCil,
        ulong imageBase,
        Func<string, string, bool>? sameVirtualSlot = null,
        CilBody? originalCil = null)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent || candidate.OpaqueHandler)
            return [];
        if (original.BoolGuardBranches.Length == 0 || candidate.BoolGuardBranches.Length == 0)
            return [];
        if (original.Flow.Length == 0 || candidate.Flow.Length == 0)
            return [];

        bool MatchesCall(string nativeCallee, string candidateCallee) =>
            nativeCallee == candidateCallee || sameVirtualSlot?.Invoke(nativeCallee, candidateCallee) == true;

        bool MatchesGuard(BoolGuardBranch nativeGuard, BoolGuardBranch candidateGuard) =>
            nativeGuard.Kind == candidateGuard.Kind &&
            (nativeGuard.Kind == "call"
                ? MatchesCall(nativeGuard.Key, candidateGuard.Key)
                : nativeGuard.Key == candidateGuard.Key);

        int UnderlyingCount(MethodContract body, string kind, string key, Func<string, string, bool>? matcher) =>
            kind == "call"
                ? body.Calls.Count(c => c.Candidates is [var raw] && (matcher != null ? matcher(key, CallSite.Signature(raw)) : CallSite.Signature(raw) == key))
                : body.Fields.Count(f => f.Access == OpAccess.Read && f.Type == "System.Boolean" && f.DeclaringType != null && f.DeclaringType + "::" + f.Field == key);

        var origBlocks = original.Flow.ToDictionary(b => b.Start);
        var candBlocks = candidate.Flow.ToDictionary(b => b.Start);
        var origReturnSites = original.Returns.Select(r => r.Site).ToHashSet();
        var candReturnSites = candidate.Returns.Select(r => r.Site).ToHashSet();

        List<Finding> findings = [];
        foreach (var origGuard in original.BoolGuardBranches)
        {
            if (origGuard.Kind == "call" && !IsGuardCall(origGuard.Key)) continue;
            if (original.BoolGuardBranches.Count(g => g.Kind == origGuard.Kind && g.Key == origGuard.Key) != 1) continue;
            if (UnderlyingCount(original, origGuard.Kind, origGuard.Key, null) != 1) continue;

            var matchingCand = candidate.BoolGuardBranches.Where(g => MatchesGuard(origGuard, g)).ToArray();
            if (matchingCand is not [var candGuard]) continue;
            if (UnderlyingCount(candidate, origGuard.Kind, origGuard.Key, MatchesCall) != 1) continue;

            var origGuardBlock = original.Flow.FirstOrDefault(b => b.Sites.Contains(origGuard.Site));
            var candGuardBlock = candidate.Flow.FirstOrDefault(b => b.Sites.Contains(candGuard.Site));
            if (origGuardBlock == null || candGuardBlock == null) continue;
            if (origGuard.TrueTarget == origGuard.FalseTarget || candGuard.TrueTarget == candGuard.FalseTarget) continue;
            if (!origBlocks.ContainsKey(origGuard.TrueTarget) || !origBlocks.ContainsKey(origGuard.FalseTarget)) continue;
            if (!candBlocks.ContainsKey(candGuard.TrueTarget) || !candBlocks.ContainsKey(candGuard.FalseTarget)) continue;

            var landmarks = CollectLandmarks(original, candidate, origGuard, MatchesCall);
            if (landmarks.Length == 0) continue;

            var origTrueBypass = originalCil != null
                ? EvaluateCilBypass(originalCil, original, origGuard.TrueTarget, origGuardBlock.Start)
                : EvaluateNativeBypass(original, origGuard.TrueTarget, origGuardBlock.Start);
            var origFalseBypass = originalCil != null
                ? EvaluateCilBypass(originalCil, original, origGuard.FalseTarget, origGuardBlock.Start)
                : EvaluateNativeBypass(original, origGuard.FalseTarget, origGuardBlock.Start);
            var candTrueBypass = candidateCil != null
                ? EvaluateCilBypass(candidateCil, candidate, candGuard.TrueTarget, candGuardBlock.Start)
                : null;
            var candFalseBypass = candidateCil != null
                ? EvaluateCilBypass(candidateCil, candidate, candGuard.FalseTarget, candGuardBlock.Start)
                : null;

            ulong origTrueStart = origTrueBypass?.ResolvedTarget ?? origGuard.TrueTarget;
            ulong origFalseStart = origFalseBypass?.ResolvedTarget ?? origGuard.FalseTarget;
            ulong candTrueStart = candTrueBypass?.ResolvedTarget ?? candGuard.TrueTarget;
            ulong candFalseStart = candFalseBypass?.ResolvedTarget ?? candGuard.FalseTarget;

            Finding? mismatch = null;
            bool? sharedEvalArm = null;
            string? sharedEvalLandmark = null;

            foreach (var landmark in landmarks)
            {
                if (MayReach(origBlocks, original.Entry, landmark.NativeSite, origGuardBlock.Start)) continue;
                if (MayReach(candBlocks, candidate.Entry, landmark.CandidateSite, candGuardBlock.Start)) continue;

                bool origTrue = MayReach(origBlocks, origTrueStart, landmark.NativeSite, origGuardBlock.Start);
                bool origFalse = MayReach(origBlocks, origFalseStart, landmark.NativeSite, origGuardBlock.Start);
                bool candTrue = MayReach(candBlocks, candTrueStart, landmark.CandidateSite, candGuardBlock.Start);
                bool candFalse = MayReach(candBlocks, candFalseStart, landmark.CandidateSite, candGuardBlock.Start);

                // Check A: strictly exclusive landmark on opposite truth arms.
                if (origTrue != origFalse && candTrue != candFalse)
                {
                    if (origTrue != candTrue)
                    {
                        mismatch = MakeFinding(
                            original.Key, origGuard, imageBase,
                            $"{origGuard.Key} == {(origTrue ? "true" : "false")} reaches {landmark.Description}",
                            $"{origGuard.Key} == {(candTrue ? "true" : "false")} reaches {landmark.Description}",
                            landmark.Description);
                        break;
                    }
                    sharedEvalArm ??= origTrue;
                    sharedEvalLandmark ??= landmark.Description;
                    continue;
                }

                // Check A1: one side NEVER reaches the landmark on arm X while the other side ALWAYS reaches it on arm X.
                if (origTrue != origFalse || candTrue != candFalse)
                {
                    // Check arm == true: never vs always while arm == false can reach on both sides.
                    if (origFalse && candFalse)
                    {
                        bool origMustTrue = origTrue && MustReach(origBlocks, origReturnSites, origTrueStart, landmark.NativeSite, origGuardBlock.Start);
                        bool candMustTrue = candTrue && MustReach(candBlocks, candReturnSites, candTrueStart, landmark.CandidateSite, candGuardBlock.Start);
                        if (!origTrue && candMustTrue || origMustTrue && !candTrue)
                        {
                            mismatch = MakeFinding(
                                original.Key, origGuard, imageBase,
                                $"{origGuard.Key} == true {(origMustTrue ? "always reaches" : "skips")} {landmark.Description}",
                                $"{origGuard.Key} == true {(candMustTrue ? "always reaches" : "skips")} {landmark.Description}",
                                landmark.Description);
                            break;
                        }
                    }

                    // Check arm == false: never vs always while arm == true can reach on both sides.
                    if (origTrue && candTrue)
                    {
                        bool origMustFalse = origFalse && MustReach(origBlocks, origReturnSites, origFalseStart, landmark.NativeSite, origGuardBlock.Start);
                        bool candMustFalse = candFalse && MustReach(candBlocks, candReturnSites, candFalseStart, landmark.CandidateSite, candGuardBlock.Start);
                        if (!origFalse && candMustFalse || origMustFalse && !candFalse)
                        {
                            mismatch = MakeFinding(
                                original.Key, origGuard, imageBase,
                                $"{origGuard.Key} == false {(origMustFalse ? "always reaches" : "skips")} {landmark.Description}",
                                $"{origGuard.Key} == false {(candMustFalse ? "always reaches" : "skips")} {landmark.Description}",
                                landmark.Description);
                            break;
                        }
                    }
                }
            }

            // Check B: both sides evaluate the downstream landmark on the same arm,
            // but the bypass arm short-circuits to strictly opposite constant bool values (e.g. !A && B vs A || B).
            if (mismatch == null && sharedEvalArm is bool evalOnTrue)
            {
                string bypassLabel = evalOnTrue ? "false" : "true";
                var origBypass = evalOnTrue ? origFalseBypass : origTrueBypass;
                var candBypass = evalOnTrue ? candFalseBypass : candTrueBypass;

                if (origBypass?.BoolReturn is bool origRet && candBypass?.BoolReturn is bool candRet && origRet != candRet)
                {
                    mismatch = MakeFinding(
                        original.Key, origGuard, imageBase,
                        $"{origGuard.Key} == {bypassLabel} short-circuits to return {(origRet ? "true" : "false")} (bypassing {sharedEvalLandmark})",
                        $"{origGuard.Key} == {bypassLabel} short-circuits to return {(candRet ? "true" : "false")} (bypassing {sharedEvalLandmark})",
                        $"return:{bypassLabel}");
                }
                else if (origBypass?.BoolFieldWrite is { } origWrite && candBypass?.BoolFieldWrite is { } candWrite &&
                    origWrite.FieldKey == candWrite.FieldKey && origWrite.Value != candWrite.Value)
                {
                    mismatch = MakeFinding(
                        original.Key, origGuard, imageBase,
                        $"{origGuard.Key} == {bypassLabel} writes {origWrite.FieldKey} = {(origWrite.Value ? "true" : "false")} (bypassing {sharedEvalLandmark})",
                        $"{origGuard.Key} == {bypassLabel} writes {candWrite.FieldKey} = {(candWrite.Value ? "true" : "false")} (bypassing {sharedEvalLandmark})",
                        $"write:{origWrite.FieldKey}:{bypassLabel}");
                }
            }

            if (mismatch != null)
                findings.Add(mismatch);
        }

        return [.. findings];
    }

    internal static BoolGuardBranch[] ExtractNative(
        BasicBlock[] projected,
        List<Predicate> predicates,
        CallSite[] calls,
        List<FieldAccess> fields,
        InstructionInfoFactory info,
        IAbiLowering abi)
    {
        if (projected.Length == 0 || predicates.Count == 0) return [];
        var predBySite = predicates.ToDictionary(p => p.Site);
        var callBySite = calls.ToDictionary(c => c.Site);
        var boolFieldReadBySite = fields
            .Where(f => f.Access == OpAccess.Read && f.Type == "System.Boolean" && f.DeclaringType != null)
            .GroupBy(f => f.Site)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().DeclaringType + "::" + g.Single().Field);

        var predsByBlock = projected.ToDictionary(b => b.Start, _ => new List<BasicBlock>());
        foreach (var b in projected)
            foreach (var e in b.Edges)
                if (e.Kind != "tail call" && predsByBlock.TryGetValue(e.Target, out var list))
                    list.Add(b);
        var uniquePred = predsByBlock
            .Where(p => p.Value.Count == 1)
            .ToDictionary(p => p.Key, p => p.Value[0]);

        static bool IsCalleeSaved(Register reg, IAbiLowering abiLowering) =>
            abiLowering is Win64
                ? reg is Register.RBX or Register.RBP or Register.RDI or Register.RSI or Register.R12 or Register.R13 or Register.R14 or Register.R15
                : reg is Register.RBX or Register.RBP or Register.R12 or Register.R13 or Register.R14 or Register.R15;

        List<BoolGuardBranch> result = [];
        foreach (var block in projected)
        {
            if (block.Instructions.Length < 2) continue;
            var branch = block.Instructions[^1];
            if (branch.Mnemonic is not (Mnemonic.Je or Mnemonic.Jne)) continue;
            if (!predBySite.TryGetValue(branch.IP, out var pred) || pred.IsNullTrap) continue;

            int flagsIdx = -1;
            for (int k = block.Instructions.Length - 2; k >= 0; k--)
            {
                var cand = block.Instructions[k];
                if (((cand.RflagsWritten | cand.RflagsSet | cand.RflagsCleared) & RflagsBits.ZF) != 0)
                {
                    flagsIdx = k;
                    break;
                }
            }
            if (flagsIdx < 0) continue;
            var flags = block.Instructions[flagsIdx];

            // Pattern 1: direct memory compare cmp byte ptr [mem], 0/1
            if (flags.Mnemonic == Mnemonic.Cmp && flags.Op0Kind == OpKind.Memory &&
                flags.MemorySize.GetSize() == 1 && flags.Op1Kind == OpKind.Immediate8 &&
                flags.GetImmediate(1) is ulong memImm and (0 or 1) &&
                boolFieldReadBySite.TryGetValue(flags.IP, out string? directField))
            {
                bool trueOnTaken = (branch.Mnemonic == Mnemonic.Jne) ^ (memImm == 1);
                result.Add(new(branch.IP, "field", directField,
                    trueOnTaken ? branch.NearBranchTarget : branch.NextIP,
                    trueOnTaken ? branch.NextIP : branch.NearBranchTarget));
                continue;
            }

            // Pattern 2: register test/cmp traced backward to a bool call or bool field load.
            if (!IsZeroOneTest(flags, out var tracked, out int cmpImm)) continue;

            bool inverted = false;
            string? foundKind = null;
            string? foundKey = null;

            var curBlock = block;
            int idx = flagsIdx - 1;
            HashSet<ulong> seenBlocks = [curBlock.Start];

            for (int hop = 0; hop < 3 && foundKey == null; hop++)
            {
                bool aborted = false;
                for (int k = idx; k >= 0; k--)
                {
                    var ins = curBlock.Instructions[k];
                    if (ins.Mnemonic == Mnemonic.Nop) continue;
                    if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
                    {
                        if (tracked == Register.RAX)
                        {
                            if (callBySite.TryGetValue(ins.IP, out var call) &&
                                call.Candidates is [var target] &&
                                call.Result?.Type == "System.Boolean")
                            {
                                string sig = CallSite.Signature(target);
                                if (IsGuardCall(sig))
                                {
                                    foundKind = "call";
                                    foundKey = sig;
                                }
                            }
                            aborted = true;
                            break;
                        }
                        if (!IsCalleeSaved(tracked, abi))
                        {
                            aborted = true;
                            break;
                        }
                        continue;
                    }

                    if (ins.Op0Kind == OpKind.Register && ins.Op0Register.GetFullRegister() == tracked)
                    {
                        if (ins.Mnemonic == Mnemonic.Xor &&
                            ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 &&
                            ins.GetImmediate(1) == 1)
                        {
                            inverted = !inverted;
                            continue;
                        }
                        if (ins.Mnemonic == Mnemonic.And &&
                            ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 &&
                            ins.GetImmediate(1) == 1)
                        {
                            continue;
                        }
                        if (ins.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx &&
                            ins.Op1Kind == OpKind.Register && ins.Op1Register.IsGPR())
                        {
                            tracked = ins.Op1Register.GetFullRegister();
                            continue;
                        }
                        if (ins.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx &&
                            ins.Op1Kind == OpKind.Memory && ins.MemorySize.GetSize() == 1)
                        {
                            if (boolFieldReadBySite.TryGetValue(ins.IP, out string? loadedField))
                            {
                                foundKind = "field";
                                foundKey = loadedField;
                            }
                            aborted = true;
                            break;
                        }
                        if (ins.Mnemonic is Mnemonic.Sete or Mnemonic.Setne)
                        {
                            // Look for the immediately preceding ZF producer inside the same block.
                            int prevZf = -1;
                            for (int j = k - 1; j >= 0; j--)
                            {
                                var p = curBlock.Instructions[j];
                                if (((p.RflagsWritten | p.RflagsSet | p.RflagsCleared) & RflagsBits.ZF) != 0)
                                {
                                    prevZf = j;
                                    break;
                                }
                            }
                            if (prevZf < 0) { aborted = true; break; }
                            var zfIns = curBlock.Instructions[prevZf];
                            bool isSete = ins.Mnemonic == Mnemonic.Sete;
                            if (zfIns.Mnemonic == Mnemonic.Cmp && zfIns.Op0Kind == OpKind.Memory &&
                                zfIns.MemorySize.GetSize() == 1 && zfIns.Op1Kind == OpKind.Immediate8 &&
                                zfIns.GetImmediate(1) is ulong zImm and (0 or 1) &&
                                boolFieldReadBySite.TryGetValue(zfIns.IP, out string? zField))
                            {
                                if (isSete ^ (zImm == 1)) inverted = !inverted;
                                foundKind = "field";
                                foundKey = zField;
                                aborted = true;
                                break;
                            }
                            if (IsZeroOneTest(zfIns, out var prevReg, out int prevImm))
                            {
                                if (isSete ^ (prevImm == 1)) inverted = !inverted;
                                tracked = prevReg;
                                k = prevZf;
                                continue;
                            }
                            aborted = true;
                            break;
                        }
                        aborted = true;
                        break;
                    }

                    bool writesTracked = false;
                    foreach (var r in info.GetInfo(ins).GetUsedRegisters())
                        if (r.Access != OpAccess.Read && r.Access != OpAccess.CondRead && r.Register.GetFullRegister() == tracked)
                        {
                            writesTracked = true;
                            break;
                        }
                    if (writesTracked)
                    {
                        aborted = true;
                        break;
                    }
                }
                if (aborted || foundKey != null) break;
                if (!uniquePred.TryGetValue(curBlock.Start, out var predBlock) || !seenBlocks.Add(predBlock.Start))
                    break;
                curBlock = predBlock;
                idx = curBlock.Instructions.Length - 1;
            }

            if (foundKind != null && foundKey != null)
            {
                bool trueOnTaken = ((branch.Mnemonic == Mnemonic.Jne) ^ (cmpImm == 1)) ^ inverted;
                result.Add(new(branch.IP, foundKind, foundKey,
                    trueOnTaken ? branch.NearBranchTarget : branch.NextIP,
                    trueOnTaken ? branch.NextIP : branch.NearBranchTarget));
            }
        }

        return [.. result];
    }

    static bool IsZeroOneTest(Instruction ins, out Register reg, out int cmpImm)
    {
        reg = Register.None;
        cmpImm = 0;
        if (ins.Mnemonic == Mnemonic.Test && ins.Op0Kind == OpKind.Register && ins.Op0Register.IsGPR())
        {
            if (ins.Op1Kind == OpKind.Register && ins.Op0Register == ins.Op1Register)
            {
                reg = ins.Op0Register.GetFullRegister();
                cmpImm = 0;
                return true;
            }
            if (ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate32 && ins.GetImmediate(1) == 1)
            {
                reg = ins.Op0Register.GetFullRegister();
                cmpImm = 0;
                return true;
            }
        }
        if (ins.Mnemonic == Mnemonic.Cmp && ins.Op0Kind == OpKind.Register && ins.Op0Register.IsGPR() &&
            ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32 &&
            ins.GetImmediate(1) is ulong imm and (0 or 1))
        {
            reg = ins.Op0Register.GetFullRegister();
            cmpImm = (int)imm;
            return true;
        }
        return false;
    }

    internal static string? BoolWriteKey(FieldAccess f) =>
        f.Access == OpAccess.Write && f.Type == "System.Boolean" &&
        f.DeclaringType != null && f.Receiver.Length > 0 && !f.Receiver.Contains('?')
            ? $"{f.Receiver}:{f.DeclaringType}::{f.Field}"
            : null;

    internal static bool IsFinalBypassStore(
        MethodContract body,
        Dictionary<ulong, ContractBlock> blocks,
        FieldAccess store,
        ulong guardBlockStart) =>
        IsFinalBypassStore(body.Flow, blocks, body.Fields, store, guardBlockStart);

    internal static bool IsFinalBypassStore(
        ContractBlock[] flow,
        Dictionary<ulong, ContractBlock> blocks,
        FieldAccess[] fields,
        FieldAccess store,
        ulong guardBlockStart)
    {
        var storeBlock = flow.FirstOrDefault(b => b.Sites.Contains(store.Site));
        if (storeBlock == null) return false;
        int storeIdx = Array.IndexOf(storeBlock.Sites, store.Site);
        foreach (var other in fields)
        {
            if (!other.IsWrite || other.Site == store.Site) continue;
            if (other.Receiver != store.Receiver || other.DeclaringType != store.DeclaringType || other.Field != store.Field)
                continue;
            int otherIdx = Array.IndexOf(storeBlock.Sites, other.Site);
            if (otherIdx > storeIdx) return false;
            foreach (var edge in storeBlock.Edges)
                if (edge.Kind != "tail call" && MayReach(blocks, edge.Target, other.Site, guardBlockStart))
                    return false;
        }
        return true;
    }

    static Finding MakeFinding(string methodKey, BoolGuardBranch guard, ulong imageBase, string expected, string actual, string landmarkKey)
    {
        const string code = "BRANCH_POLARITY_MISMATCH";
        string? site = guard.Site >= imageBase ? $"0x{guard.Site - imageBase:X8}" : null;
        return new(code, "HIGH", site, expected, actual,
            Reports.Fingerprint(new[] { methodKey, code, guard.Kind, guard.Key, landmarkKey }), false);
    }

    internal static Landmark[] CollectLandmarks(
        MethodContract original,
        MethodContract candidate,
        BoolGuardBranch? guard,
        Func<string, string, bool> matchesCall,
        double? excludeFloatLiteral = null)
    {
        List<Landmark> result = [];

        // L1: Uniquely matched calls (void or non-void, excluding the guard call itself).
        var origCalls = original.Calls
            .Where(c => c.Candidates is [var raw] && (guard == null || guard.Kind != "call" || CallSite.Signature(raw) != guard.Key))
            .GroupBy(c => CallSite.Signature(c.Candidates[0]), StringComparer.Ordinal)
            .Where(g => g.Count() == 1)
            .Select(g => (Sig: g.Key, Site: g.Single().Site));
        foreach (var (sig, origSite) in origCalls)
        {
            var matches = candidate.Calls
                .Where(c => c.Candidates is [var raw] && matchesCall(sig, CallSite.Signature(raw)))
                .ToArray();
            if (matches is [var candCall])
                result.Add(new(sig, origSite, candCall.Site));
        }

        // L2: Uniquely matched field writes.
        var origWrites = original.Fields
            .Where(f => f.IsWrite && f.DeclaringType != null)
            .GroupBy(f => f.DeclaringType + "::" + f.Field, StringComparer.Ordinal)
            .Where(g => g.Count() == 1)
            .Select(g => (Key: g.Key, Site: g.Single().Site));
        foreach (var (fieldKey, origSite) in origWrites)
        {
            var matches = candidate.Fields
                .Where(f => f.IsWrite && f.DeclaringType != null && f.DeclaringType + "::" + f.Field == fieldKey)
                .ToArray();
            if (matches is [var candWrite])
                result.Add(new($"write {fieldKey}", origSite, candWrite.Site));
        }

        // L3: Uniquely matched non-trivial float/double literals (e.g. 0.5f).
        static bool TryNonTrivialScalar(LiteralUse lit, out double value)
        {
            value = 0;
            if (lit.Width is not (4 or 8)) return false;
            if (lit.Text.Length == 0 || lit.Text[^1] is not ('f' or 'd') && !lit.Text.Contains('.') && !lit.Text.Contains('E') && !lit.Text.Contains('e'))
                return false;
            value = lit.Width == 4
                ? BitConverter.UInt32BitsToSingle((uint)lit.Bits)
                : BitConverter.UInt64BitsToDouble(lit.Bits);
            return double.IsFinite(value) && value is not (0 or 1 or -1);
        }
        static bool Near(double a, double b) => Math.Abs(a - b) <= Math.Max(Math.Abs(a), Math.Abs(b)) * 0.0001;

        var origFloats = original.Literals
            .Select(l => (Lit: l, Ok: TryNonTrivialScalar(l, out double v), Val: v))
            .Where(x => x.Ok)
            .ToArray();
        var candFloats = candidate.Literals
            .Select(l => (Lit: l, Ok: TryNonTrivialScalar(l, out double v), Val: v))
            .Where(x => x.Ok)
            .ToArray();
        foreach (var of in origFloats)
        {
            if (excludeFloatLiteral is double excl && Near(of.Val, excl)) continue;
            if (origFloats.Count(x => Near(x.Val, of.Val)) != 1) continue;
            var matches = candFloats.Where(x => Near(x.Val, of.Val)).ToArray();
            if (matches is [var cf])
                result.Add(new($"literal {of.Lit.Text}", of.Lit.Site, cf.Lit.Site));
        }

        // L4: Uniquely matched non-void constant returns (excluding bool, which is checked by Check B).
        var origRets = original.Returns
            .Where(r => r.Value != null && r.Type != "System.Void" && r.Type != "System.Boolean")
            .GroupBy(r => (r.Type, r.Value!))
            .Where(g => g.Count() == 1)
            .Select(g => g.Single());
        foreach (var or in origRets)
        {
            var matches = candidate.Returns
                .Where(r => r.Type == or.Type && r.Value == or.Value)
                .ToArray();
            if (matches is [var cr])
                result.Add(new($"return {or.Value}", or.Site, cr.Site));
        }

        return [.. result];
    }

    internal static Finding? SpriteChoice(MethodContract native, MethodContract cil, CilBody body, ulong imageBase, IAbiLowering abi)
    {
        var sprite = abi.Argument(1, false).Register;
        const string setter = "UnityEngine.UI.dll!UnityEngine.UI.Image::set_sprite(UnityEngine.Sprite)->System.Void";
        const string compare = "mscorlib.dll!System.String::CompareTo(System.String)->System.Int32";
        const string equal = "mscorlib.dll!System.String::op_Equality(System.String,System.String)->System.Boolean";
        if (!native.CompleteExtent || native.OpaqueHandler || !cil.CompleteExtent ||
            native.Calls.Where(c => c.Candidates is [setter]).ToArray() is not [var sink] ||
            cil.Calls.Where(c => c.Candidates is [setter]).ToArray() is not [var use] ||
            native.Blocks.FirstOrDefault(b => b.Instructions.Any(i => i.IP == sink.Site)) is not { } merge ||
            merge.Instructions.TakeWhile(i => i.IP != sink.Site).Any(i => i.Mnemonic is not (Mnemonic.Mov or Mnemonic.Xor) ||
                i.Op0Kind != OpKind.Register || i.Op0Register.GetFullRegister() == sprite)) return null;

        var arms = native.Blocks.Where(b => b.Edges is [var e] && e.Target == merge.Start).ToArray();
        if (arms.Length != 2) return null;
        FieldAccess? Load(BasicBlock block) =>
            block.Instructions is [{ Code: Code.Mov_r64_rm64 } mov, ..] && mov.Op0Register == sprite &&
            block.Instructions.Skip(1).All(i => i.Mnemonic == Mnemonic.Jmp)
                ? native.Fields.FirstOrDefault(f => f.Site == mov.IP && f.Receiver == "this" && f.Type == "UnityEngine.Sprite") : null;
        if (Load(arms[0]) is not { } a || Load(arms[1]) is not { } b || a.Field == b.Field || a.DeclaringType != b.DeclaringType) return null;

        var il = body.Instructions;
        int end = Array.FindIndex(il, i => (ulong)i.Offset == use.Site);
        if (end < 7 || il[(end - 7)..end] is not [var test, { Op.Name: "brtrue.s" or "brtrue" or "brfalse" or "brfalse.s", Targets: [var taken] } branch,
            { Op.Name: "ldarg.0" }, { Op.Name: "ldfld" } left, { Op.Name: "br" or "br.s", Targets: [var exit] },
            { Op.Name: "ldarg.0" } rightStart, { Op.Name: "ldfld" } right] || taken != rightStart.Offset || exit != il[end].Offset ||
            cil.Calls.FirstOrDefault(c => c.Site == (ulong)test.Offset) is not { Candidates: [var predicate], Arguments: [{ Value.Origin: var arg }, { Value: { Kind: "usage", Text: var literal } }] } ||
            CalleeEquivalence.NormalizeBcl(predicate) != equal || !arg.StartsWith("arg", StringComparison.Ordinal)) return null;
        var comparisons = native.Calls.Where(c => c.Candidates is [var name] && CalleeEquivalence.NormalizeBcl(name) == compare &&
            c.Arguments is [{ Value.Origin: var root }, { Value: { Kind: "usage", Text: var text } }] && root == arg && text == literal);
        if (comparisons.ToArray() is not [var call] ||
            native.Blocks.FirstOrDefault(x => x.Instructions.Any(i => i.IP == call.Site)) is not { Instructions: [.., var invoke,
                { Mnemonic: Mnemonic.Test, Op0Register: Register.EAX, Op1Register: Register.EAX }, { Mnemonic: Mnemonic.Je or Mnemonic.Jne } jump] } guard ||
            invoke.IP != call.Site) return null;

        var blocks = native.Flow.ToDictionary(x => x.Start);
        bool Reaches(ulong start, FieldAccess f) => MayReach(blocks, start, f.Site, guard.Start);
        var (yes, no) = jump.Mnemonic == Mnemonic.Je ? (jump.NearBranchTarget, jump.NextIP) : (jump.NextIP, jump.NearBranchTarget);
        if (Reaches(yes, a) == Reaches(yes, b) || Reaches(yes, a) != Reaches(no, b) || Reaches(yes, b) != Reaches(no, a)) return null;
        var (expected, other) = Reaches(yes, a) ? (a, b) : (b, a);
        var (whenTrue, whenFalse) = branch.Op == OpCodes.Brtrue || branch.Op == OpCodes.Brtrue_S ? (right, left) : (left, right);
        bool Matches(CilInstruction i, FieldAccess f) => cil.Fields.Any(g => g.Site == (ulong)i.Offset && g.Receiver == f.Receiver &&
            g.DeclaringType == f.DeclaringType && g.Field == f.Field && g.Type == f.Type);
        if (!Matches(whenTrue, other) || !Matches(whenFalse, expected)) return null;
        string before = $"{arg} == {literal}: {setter} from this.{expected.Field}";
        return new("BRANCH_POLARITY_MISMATCH", "HIGH", $"0x{jump.IP - imageBase:X8}", before, $"this.{other.Field}",
            Reports.Fingerprint(new[] { native.Key, "BRANCH_POLARITY_MISMATCH", before, other.Field }), false);
    }

    internal static bool MayReach(Dictionary<ulong, ContractBlock> blocks, ulong start, ulong targetSite, ulong stopBlock)
    {
        HashSet<ulong> visited = [];
        Stack<ulong> pending = new([start]);
        while (pending.TryPop(out ulong address))
        {
            if (address == stopBlock) continue;
            if (!blocks.TryGetValue(address, out var block) || !visited.Add(address)) continue;
            if (block.Sites.Contains(targetSite)) return true;
            foreach (var edge in block.Edges)
                if (edge.Kind != "tail call") pending.Push(edge.Target);
        }
        return false;
    }

    internal static bool MustReach(
        Dictionary<ulong, ContractBlock> blocks,
        HashSet<ulong> returnSites,
        ulong start,
        ulong targetSite,
        ulong stopBlock)
    {
        // Every path from `start` that does not hit `targetSite` must NOT reach a normal exit (or loop back to stopBlock / dead-end).
        // Also require that `targetSite` is actually reachable from `start`.
        if (!MayReach(blocks, start, targetSite, stopBlock)) return false;
        HashSet<ulong> visited = [];
        Stack<ulong> pending = new([start]);
        while (pending.TryPop(out ulong address))
        {
            if (address == stopBlock) return false;
            if (!blocks.TryGetValue(address, out var block)) return false;
            if (!visited.Add(address)) continue;
            if (block.Sites.Contains(targetSite)) continue; // Hit landmark on this path.
            var normalEdges = block.Edges.Where(e => e.Kind != "tail call").ToArray();
            if (normalEdges.Length == 0)
            {
                // Reached an exit without hitting targetSite.
                // Only ignore cold fault/throw exits if no return site is here — wait: even a throw exit means targetSite was not executed!
                if (block.Sites.Any(returnSites.Contains) || block.Sites.Length > 0) return false;
                return false;
            }
            foreach (var edge in normalEdges)
                pending.Push(edge.Target);
        }
        return true;
    }

    internal static BypassOutcome? EvaluateCilBypass(CilBody cil, MethodContract candidate, ulong startOffset, ulong guardBlockStart)
    {
        Dictionary<int, int> indexByOffset = new(cil.Instructions.Length);
        for (int k = 0; k < cil.Instructions.Length; k++)
            indexByOffset[cil.Instructions[k].Offset] = k;

        if (!indexByOffset.TryGetValue((int)startOffset, out int idx))
            return null;

        var boolReturnSites = candidate.Returns
            .Where(r => r.Type == "System.Boolean")
            .Select(r => r.Site)
            .ToHashSet();
        var candFlowBlocks = candidate.Flow.ToDictionary(b => b.Start);
        var boolFieldWrites = candidate.Fields
            .Where(f => BoolWriteKey(f) != null)
            .GroupBy(f => f.Site)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single());

        Stack<int?> stack = new();
        Dictionary<int, int?> locals = [];
        HashSet<int> visited = [];
        ulong? resolvedTarget = null;

        for (int step = 0; step < 32 && (uint)idx < (uint)cil.Instructions.Length; step++)
        {
            var ins = cil.Instructions[idx];
            if ((ulong)ins.Offset == guardBlockStart && step > 0) break;
            if (!visited.Add(ins.Offset)) break;

            var op = ins.Op;
            string name = op.Name ?? "";

            if (op == OpCodes.Nop)
            {
                idx++;
                continue;
            }
            if (ins.Int32Constant is int c)
            {
                stack.Push(c is 0 or 1 ? c : null);
                idx++;
                continue;
            }
            if (name.StartsWith("ldarg", StringComparison.Ordinal))
            {
                stack.Push(null);
                idx++;
                continue;
            }
            if (op == OpCodes.Dup)
            {
                if (stack.Count == 0) break;
                stack.Push(stack.Peek());
                idx++;
                continue;
            }
            if (op == OpCodes.Pop)
            {
                if (stack.Count == 0) break;
                stack.Pop();
                idx++;
                continue;
            }
            if (ins.StoredLocal is int stLoc)
            {
                if (stack.Count == 0) break;
                locals[stLoc] = stack.Pop();
                idx++;
                continue;
            }
            if (ins.LoadedLocal is int ldLoc)
            {
                stack.Push(locals.GetValueOrDefault(ldLoc));
                idx++;
                continue;
            }
            if (op == OpCodes.Ceq)
            {
                if (stack.Count < 2) break;
                int? rhs = stack.Pop();
                int? lhs = stack.Pop();
                if (lhs is int lv and (0 or 1) && rhs is int rv and (0 or 1))
                    stack.Push(lv == rv ? 1 : 0);
                else
                    stack.Push(null);
                idx++;
                continue;
            }
            if (op == OpCodes.Cgt_Un)
            {
                if (stack.Count < 2) break;
                int? rhs = stack.Pop();
                int? lhs = stack.Pop();
                stack.Push(lhs is int lv and (0 or 1) && rhs == 0 ? lv : null);
                idx++;
                continue;
            }
            if (op == OpCodes.Br || op == OpCodes.Br_S)
            {
                if (ins.Targets.Length != 1 || !indexByOffset.TryGetValue(ins.Targets[0], out idx)) break;
                continue;
            }
            if (name is "brtrue" or "brtrue.s" or "brfalse" or "brfalse.s")
            {
                if (stack.Count == 0 || stack.Pop() is not int cond || cond is not (0 or 1)) break;
                bool take = name.StartsWith("brtrue", StringComparison.Ordinal) ? cond != 0 : cond == 0;
                if (take)
                {
                    if (ins.Targets.Length != 1 || !indexByOffset.TryGetValue(ins.Targets[0], out int targetIdx)) break;
                    resolvedTarget ??= (ulong)ins.Targets[0];
                    idx = targetIdx;
                }
                else
                {
                    if (idx + 1 >= cil.Instructions.Length) break;
                    resolvedTarget ??= (ulong)cil.Instructions[idx + 1].Offset;
                    idx++;
                }
                continue;
            }
            if (name is "stfld" or "stsfld")
            {
                if (stack.Count == 0) break;
                int? val = stack.Pop();
                if (name == "stfld" && stack.Count > 0)
                    stack.Pop();
                if (val is int bv and (0 or 1) &&
                    boolFieldWrites.TryGetValue((ulong)ins.Offset, out var fieldAccess) &&
                    BoolWriteKey(fieldAccess) is { } fieldKey &&
                    IsFinalBypassStore(candidate, candFlowBlocks, fieldAccess, guardBlockStart))
                    return new(null, (fieldKey, bv == 1), resolvedTarget);
                break;
            }
            if (op == OpCodes.Ret)
            {
                if (boolReturnSites.Contains((ulong)ins.Offset) && stack.Count > 0 && stack.Peek() is int retVal and (0 or 1))
                    return new(retVal == 1, null, resolvedTarget);
                break;
            }
            break;
        }

        return resolvedTarget != null ? new(null, null, resolvedTarget) : null;
    }

    static void SeedNativeGuardRegs(
        BasicBlock guardBlock,
        ulong startIp,
        InstructionInfoFactory info,
        Dictionary<Register, int> constRegs)
    {
        if (guardBlock.Instructions.Length < 2) return;
        var branch = guardBlock.Instructions[^1];
        if (branch.FlowControl != FlowControl.ConditionalBranch) return;
        if (startIp != branch.NearBranchTarget && startIp != branch.NextIP) return;

        static bool IsAbiCalleeSaved(Register reg) =>
            reg is Register.RBX or Register.RBP or Register.R12 or Register.R13 or Register.R14 or Register.R15;

        int flagsIdx = -1;
        for (int k = 0; k < guardBlock.Instructions.Length - 1; k++)
        {
            var ins = guardBlock.Instructions[k];
            if (((ins.RflagsWritten | ins.RflagsSet | ins.RflagsCleared) & RflagsBits.ZF) != 0)
                flagsIdx = k;

            if (ins.Mnemonic == Mnemonic.Nop) continue;
            if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
            {
                foreach (var reg in constRegs.Keys.ToArray())
                    if (!IsAbiCalleeSaved(reg)) constRegs.Remove(reg);
                continue;
            }
            if (ins.Mnemonic == Mnemonic.Xor && ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register && ins.Op0Register == ins.Op1Register)
            {
                constRegs[ins.Op0Register.GetFullRegister()] = 0;
                continue;
            }
            if (ins.Mnemonic == Mnemonic.Mov && ins.Op0Kind == OpKind.Register &&
                ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate32 or OpKind.Immediate32to64 or OpKind.Immediate64)
            {
                var full = ins.Op0Register.GetFullRegister();
                ulong imm = ins.GetImmediate(1);
                if (imm is 0 or 1) constRegs[full] = (int)imm;
                else constRegs.Remove(full);
                continue;
            }
            if (ins.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx && ins.Op0Kind == OpKind.Register &&
                ins.Op1Kind == OpKind.Register && ins.Op1Register.IsGPR())
            {
                var dst = ins.Op0Register.GetFullRegister();
                var src = ins.Op1Register.GetFullRegister();
                if (constRegs.TryGetValue(src, out int sv)) constRegs[dst] = sv;
                else constRegs.Remove(dst);
                continue;
            }
            foreach (var r in info.GetInfo(ins).GetUsedRegisters())
                if (r.Access != OpAccess.Read && r.Access != OpAccess.CondRead)
                    constRegs.Remove(r.Register.GetFullRegister());
        }

        if (branch.Mnemonic is Mnemonic.Je or Mnemonic.Jne &&
            flagsIdx >= 0 && IsZeroOneTest(guardBlock.Instructions[flagsIdx], out var testedReg, out int cmpImm))
        {
            bool modified = false;
            for (int k = flagsIdx + 1; k < guardBlock.Instructions.Length - 1; k++)
            {
                var ins = guardBlock.Instructions[k];
                if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall && !IsAbiCalleeSaved(testedReg))
                {
                    modified = true;
                    break;
                }
                foreach (var r in info.GetInfo(ins).GetUsedRegisters())
                    if (r.Access != OpAccess.Read && r.Access != OpAccess.CondRead && r.Register.GetFullRegister() == testedReg)
                    {
                        modified = true;
                        break;
                    }
                if (modified) break;
            }
            if (!modified)
            {
                bool zfAtBranch = (startIp == branch.NearBranchTarget) == (branch.Mnemonic == Mnemonic.Je);
                constRegs[testedReg] = zfAtBranch ? cmpImm : 1 - cmpImm;
            }
        }
    }

    internal static BypassOutcome? EvaluateNativeBypass(MethodContract original, ulong startIp, ulong guardBlockStart)
    {
        if (original.Blocks.Length == 0)
            return EvaluateContractFlowBypass(original, startIp, guardBlockStart);
        var blockByStart = original.Blocks.ToDictionary(b => b.Start);
        if (!blockByStart.TryGetValue(startIp, out var block))
            return EvaluateContractFlowBypass(original, startIp, guardBlockStart);

        var boolReturnSites = original.Returns
            .Where(r => r.Type == "System.Boolean")
            .Select(r => r.Site)
            .ToHashSet();
        var origFlowBlocks = original.Flow.ToDictionary(b => b.Start);
        var boolFieldWrites = original.Fields
            .Where(f => BoolWriteKey(f) != null)
            .GroupBy(f => f.Site)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single());

        var info = new InstructionInfoFactory();
        Dictionary<Register, int> constRegs = [];
        if (blockByStart.TryGetValue(guardBlockStart, out var guardBlock))
            SeedNativeGuardRegs(guardBlock, startIp, info, constRegs);
        Dictionary<long, int> stackBools = [];
        bool? zf = null;
        HashSet<ulong> visited = [];
        ulong? resolvedTarget = null;
        int insIdx = 0;

        for (int step = 0; step < 32; step++)
        {
            if (insIdx >= block.Instructions.Length)
            {
                if (block.Edges is [var single] && single.Kind != "tail call" && blockByStart.TryGetValue(single.Target, out var nextBlock))
                {
                    if (nextBlock.Start == guardBlockStart) break;
                    block = nextBlock;
                    insIdx = 0;
                    continue;
                }
                break;
            }

            var ins = block.Instructions[insIdx];
            if (ins.IP == guardBlockStart && step > 0) break;
            if (!visited.Add(ins.IP)) break;

            if (ins.Mnemonic == Mnemonic.Nop)
            {
                insIdx++;
                continue;
            }
            if (ins.FlowControl == FlowControl.Return)
            {
                if (boolReturnSites.Contains(ins.IP) && constRegs.TryGetValue(Register.RAX, out int retVal) && retVal is 0 or 1)
                    return new(retVal == 1, null, resolvedTarget);
                break;
            }
            if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall or FlowControl.IndirectBranch or FlowControl.Exception or FlowControl.Interrupt)
                break;

            if (ins.FlowControl == FlowControl.UnconditionalBranch)
            {
                if (!blockByStart.TryGetValue(ins.NearBranchTarget, out var targetBlock) || targetBlock.Start == guardBlockStart)
                    break;
                block = targetBlock;
                insIdx = 0;
                continue;
            }
            if (ins.FlowControl == FlowControl.ConditionalBranch)
            {
                if (ins.Mnemonic is not (Mnemonic.Je or Mnemonic.Jne) || zf is not bool z) break;
                bool take = ins.Mnemonic == Mnemonic.Je ? z : !z;
                ulong dest = take ? ins.NearBranchTarget : ins.NextIP;
                if (!blockByStart.TryGetValue(dest, out var targetBlock) || targetBlock.Start == guardBlockStart)
                    break;
                resolvedTarget ??= dest;
                block = targetBlock;
                insIdx = 0;
                continue;
            }

            // Stack pointer adjustments & callee-saved register pops in epilogues.
            if (ins.Mnemonic is Mnemonic.Pop or Mnemonic.Push)
            {
                if (ins.Mnemonic == Mnemonic.Pop && ins.Op0Kind == OpKind.Register)
                    constRegs.Remove(ins.Op0Register.GetFullRegister());
                insIdx++;
                continue;
            }
            if (ins.Op0Kind == OpKind.Register && ins.Op0Register.GetFullRegister() == Register.RSP &&
                ins.Mnemonic is Mnemonic.Add or Mnemonic.Sub or Mnemonic.Lea)
            {
                if (ins.Mnemonic != Mnemonic.Lea) zf = null;
                insIdx++;
                continue;
            }

            // Check bool field store: mov byte ptr [mem], imm/reg
            if (ins.Mnemonic == Mnemonic.Mov && ins.Op0Kind == OpKind.Memory && boolFieldWrites.TryGetValue(ins.IP, out var fieldAccess))
            {
                int? stored = null;
                if (ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 && ins.GetImmediate(1) is ulong imm and (0 or 1))
                    stored = (int)imm;
                else if (ins.Op1Kind == OpKind.Register && constRegs.TryGetValue(ins.Op1Register.GetFullRegister(), out int rv) && rv is 0 or 1)
                    stored = rv;
                if (stored is int bv &&
                    BoolWriteKey(fieldAccess) is { } fieldKey &&
                    IsFinalBypassStore(original, origFlowBlocks, fieldAccess, guardBlockStart))
                    return new(null, (fieldKey, bv == 1), resolvedTarget);
                break;
            }

            // Stack spill store/load on RSP
            if (ins.Mnemonic == Mnemonic.Mov && ins.Op0Kind == OpKind.Memory && ins.MemoryBase == Register.RSP && ins.MemoryIndex == Register.None)
            {
                long off = (long)ins.MemoryDisplacement64;
                if (ins.Op1Kind is OpKind.Immediate8 && ins.GetImmediate(1) is ulong imm and (0 or 1))
                    stackBools[off] = (int)imm;
                else if (ins.Op1Kind == OpKind.Register && constRegs.TryGetValue(ins.Op1Register.GetFullRegister(), out int rv))
                    stackBools[off] = rv;
                else
                    stackBools.Remove(off);
                insIdx++;
                continue;
            }
            if (ins.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx && ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Memory && ins.MemoryBase == Register.RSP && ins.MemoryIndex == Register.None)
            {
                long off = (long)ins.MemoryDisplacement64;
                var full = ins.Op0Register.GetFullRegister();
                if (stackBools.TryGetValue(off, out int sv)) constRegs[full] = sv;
                else constRegs.Remove(full);
                insIdx++;
                continue;
            }

            // Stop on any other memory write (observable side effect).
            if (info.GetInfo(ins).GetUsedMemory().Any(m => m.Access != OpAccess.Read && m.Access != OpAccess.CondRead))
                break;

            if (ins.Mnemonic == Mnemonic.Xor && ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register && ins.Op0Register == ins.Op1Register)
            {
                constRegs[ins.Op0Register.GetFullRegister()] = 0;
                zf = true;
                insIdx++;
                continue;
            }
            if (ins.Mnemonic == Mnemonic.Xor && ins.Op0Kind == OpKind.Register && ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 && ins.GetImmediate(1) == 1)
            {
                var full = ins.Op0Register.GetFullRegister();
                if (constRegs.TryGetValue(full, out int v))
                {
                    constRegs[full] = v ^ 1;
                    zf = (v ^ 1) == 0;
                }
                else zf = null;
                insIdx++;
                continue;
            }
            if (ins.Mnemonic == Mnemonic.Mov && ins.Op0Kind == OpKind.Register && ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate32 or OpKind.Immediate32to64 or OpKind.Immediate64)
            {
                var full = ins.Op0Register.GetFullRegister();
                ulong imm = ins.GetImmediate(1);
                if (imm is 0 or 1) constRegs[full] = (int)imm;
                else constRegs.Remove(full);
                insIdx++;
                continue;
            }
            if (ins.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx && ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Register && ins.Op1Register.IsGPR())
            {
                var dst = ins.Op0Register.GetFullRegister();
                var src = ins.Op1Register.GetFullRegister();
                if (constRegs.TryGetValue(src, out int sv)) constRegs[dst] = sv;
                else constRegs.Remove(dst);
                insIdx++;
                continue;
            }
            if (ins.Mnemonic == Mnemonic.And && ins.Op0Kind == OpKind.Register && ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 && ins.GetImmediate(1) == 1)
            {
                var full = ins.Op0Register.GetFullRegister();
                zf = constRegs.TryGetValue(full, out int v) ? (v & 1) == 0 : null;
                insIdx++;
                continue;
            }
            if (ins.Mnemonic == Mnemonic.Test && ins.Op0Kind == OpKind.Register && ins.Op0Register.IsGPR())
            {
                var full = ins.Op0Register.GetFullRegister();
                if (ins.Op1Kind == OpKind.Register && ins.Op0Register == ins.Op1Register)
                    zf = constRegs.TryGetValue(full, out int v) ? v == 0 : null;
                else if (ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate32 && ins.GetImmediate(1) == 1)
                    zf = constRegs.TryGetValue(full, out int v) ? (v & 1) == 0 : null;
                else zf = null;
                insIdx++;
                continue;
            }
            if (ins.Mnemonic == Mnemonic.Cmp && ins.Op0Kind == OpKind.Register && ins.Op0Register.IsGPR() &&
                ins.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32 &&
                ins.GetImmediate(1) is ulong cmpImm and (0 or 1))
            {
                var full = ins.Op0Register.GetFullRegister();
                zf = constRegs.TryGetValue(full, out int v) ? v == (int)cmpImm : null;
                insIdx++;
                continue;
            }
            if (ins.Mnemonic is Mnemonic.Sete or Mnemonic.Setne && ins.Op0Kind == OpKind.Register)
            {
                var full = ins.Op0Register.GetFullRegister();
                if (zf is bool z)
                    constRegs[full] = ins.Mnemonic == Mnemonic.Sete ? (z ? 1 : 0) : (z ? 0 : 1);
                else
                    constRegs.Remove(full);
                insIdx++;
                continue;
            }

            // Other pure register/read instruction: invalidate written registers and ZF.
            foreach (var r in info.GetInfo(ins).GetUsedRegisters())
                if (r.Access != OpAccess.Read && r.Access != OpAccess.CondRead)
                    constRegs.Remove(r.Register.GetFullRegister());
            if ((ins.RflagsModified & RflagsBits.ZF) != 0) zf = null;
            insIdx++;
        }

        return resolvedTarget != null ? new(null, null, resolvedTarget) : null;
    }

    static BypassOutcome? EvaluateContractFlowBypass(MethodContract body, ulong startIp, ulong guardBlockStart)
    {
        var blocks = body.Flow.ToDictionary(b => b.Start);
        HashSet<ulong> visited = [];
        ulong current = startIp;
        for (int step = 0; step < 8; step++)
        {
            if (current == guardBlockStart || !visited.Add(current) || !blocks.TryGetValue(current, out var block))
                return null;
            if (body.Calls.Any(c => block.Sites.Contains(c.Site))) return null;
            var boolWrite = body.Fields.FirstOrDefault(f =>
                block.Sites.Contains(f.Site) &&
                BoolWriteKey(f) != null &&
                f.Value is "true" or "false" &&
                IsFinalBypassStore(body, blocks, f, guardBlockStart));
            if (boolWrite != null)
                return new(null, (BoolWriteKey(boolWrite)!, boolWrite.Value == "true"), null);
            var boolRet = body.Returns.FirstOrDefault(r => block.Sites.Contains(r.Site) && r.Type == "System.Boolean" && r.Value is "0" or "1");
            if (boolRet != null)
                return new(boolRet.Value == "1", null, null);
            var edges = block.Edges.Where(e => e.Kind != "tail call").ToArray();
            if (edges is [var only]) current = only.Target;
            else return null;
        }
        return null;
    }
}

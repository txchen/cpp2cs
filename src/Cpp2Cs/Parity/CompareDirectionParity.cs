using System.Globalization;
using Iced.Intel;
using FlowControl = Iced.Intel.FlowControl;

namespace Cpp2Cs;

static class CompareDirectionParity
{
    internal readonly record struct RawOperand(
        string Kind,       // "field", "param", "float-const", "int-const", "other"
        string Key,
        bool IsFloat,
        bool IsUnsigned,
        bool IsNegated,
        double FloatValue,
        long IntValue,
        string Text);

    internal readonly record struct RawCompare(
        ulong Site,
        RawOperand Left,
        RawOperand Right,
        bool IsFloat);

    internal static bool IsNumericNonBoolType(string type) => type is
        "System.Single" or "System.Double" or
        "System.SByte" or "System.Byte" or
        "System.Int16" or "System.UInt16" or
        "System.Int32" or "System.UInt32" or
        "System.Int64" or "System.UInt64";

    internal static bool IsUnsignedIntType(string type) => type is
        "System.Byte" or "System.UInt16" or "System.UInt32" or "System.UInt64" or "System.Char";

    internal static bool IsInfrastructureField(string field) =>
        field.Length == 0 || field.StartsWith("<>", StringComparison.Ordinal) || field.Contains('$');

    internal static bool IsCanonicalReceiver(string receiver) =>
        receiver is "this" or "static" ||
        receiver.StartsWith("this.", StringComparison.Ordinal) ||
        receiver.StartsWith("arg", StringComparison.Ordinal);

    internal static string FlipRelation(string rel) => rel switch
    {
        "<" => ">",
        "<=" => ">=",
        ">" => "<",
        ">=" => "<=",
        _ => rel
    };

    internal static NumericCompare? Build(
        ulong site,
        RawOperand left,
        RawOperand right,
        bool isFloat,
        string rawRelation,
        ulong taken,
        ulong fallthrough,
        bool? directBoolResultOnRawTrue = null,
        string? directBoolFieldWrite = null)
    {
        bool isEquality = rawRelation is "==" or "!=";
        if (!isEquality && rawRelation is not ("<" or "<=" or ">" or ">="))
            return null;
        if (left.Kind == "blocked" || right.Kind == "blocked")
            return null;

        bool leftConst = left.Kind is "float-const" or "int-const";
        bool rightConst = right.Kind is "float-const" or "int-const";
        if (leftConst && rightConst) return null;

        string rel = rawRelation;

        // Canonicalize: put constant on the right, or sort field-field pairs ordinally.
        if (leftConst)
        {
            (left, right) = (right, left);
            rel = FlipRelation(rel);
        }
        else if (left.Kind == "field" && right.Kind == "field")
        {
            if (left.Key == right.Key || left.IsNegated || right.IsNegated) return null;
            if (StringComparer.Ordinal.Compare(left.Key, right.Key) > 0)
            {
                (left, right) = (right, left);
                rel = FlipRelation(rel);
            }
        }

        // Normalize (-X) op C  ==>  X flip(op) (-C)
        if (left.IsNegated)
        {
            if (right.Kind == "float-const")
            {
                double neg = right.FloatValue == 0 ? 0.0 : -right.FloatValue;
                right = right with { FloatValue = neg, Text = FormatFloat(neg) };
                left = left with { IsNegated = false };
                rel = FlipRelation(rel);
            }
            else if (right.Kind == "int-const")
            {
                if (right.IntValue is long.MinValue or int.MinValue) return null;
                long neg = -right.IntValue;
                right = right with { IntValue = neg, Text = neg.ToString(CultureInfo.InvariantCulture) };
                left = left with { IsNegated = false };
                rel = FlipRelation(rel);
            }
            else
            {
                return null;
            }
        }

        string kind;
        string operandKey;
        double floatConst = 0;
        long intConst = 0;
        long intCut = 0;
        string constText = "";

        if (left.Kind == "field" && right.Kind == "field")
        {
            kind = "field-field";
            operandKey = left.Key + "|" + right.Key;
        }
        else if (right.Kind == "float-const")
        {
            if (!isFloat || !double.IsFinite(right.FloatValue)) return null;
            floatConst = right.FloatValue == 0 ? 0.0 : right.FloatValue;
            constText = right.Text.Length != 0 ? right.Text : FormatFloat(floatConst);
            if (left.Kind == "field")
            {
                kind = "field-const";
                operandKey = left.Key;
            }
            else if (left.Kind == "param")
            {
                kind = "param-const";
                operandKey = left.Key;
            }
            else
            {
                if (floatConst is 0 or 1 or -1) return null;
                kind = "const";
                operandKey = "";
            }
        }
        else if (right.Kind == "int-const")
        {
            if (isFloat) return null;
            if (right.IntValue == long.MinValue) return null;
            intConst = right.IntValue;
            constText = right.Text.Length != 0 ? right.Text : intConst.ToString(CultureInfo.InvariantCulture);
            if (!isEquality)
            {
                if (rel is "<" or ">=" && intConst == long.MinValue) return null;
                intCut = rel is "<" or ">=" ? intConst - 1 : intConst;
            }
            if (left.Kind == "field")
            {
                kind = "field-const";
                operandKey = left.Key;
            }
            else if (left.Kind == "param")
            {
                kind = "param-const";
                operandKey = left.Key;
            }
            else
            {
                long abs = Math.Abs(intConst);
                if (abs < 2 || abs > 0x0fffffff) return null;
                kind = "const";
                operandKey = "";
            }
        }
        else
        {
            return null;
        }

        // First = Low (x < C) or Eq (x == C); Second = High (x > C) or Ne (x != C).
        bool rawTrueIsFirst = rel is "<" or "<=" or "==";

        if (directBoolResultOnRawTrue is bool rawTrueBool)
        {
            bool boolOnSecond = rawTrueIsFirst ? !rawTrueBool : rawTrueBool;
            return new(site, kind, operandKey, isFloat, isEquality, floatConst, intConst, intCut, constText, 0, 0, boolOnSecond, directBoolFieldWrite);
        }

        ulong firstTarget = rawTrueIsFirst ? taken : fallthrough;
        ulong secondTarget = rawTrueIsFirst ? fallthrough : taken;
        return new(site, kind, operandKey, isFloat, isEquality, floatConst, intConst, intCut, constText, firstTarget, secondTarget);
    }

    internal static NumericCompare[] ExtractNative(
        BasicBlock[] projected,
        ContractBlock[] contractFlow,
        List<Predicate> predicates,
        FieldAccess[] contractFields,
        List<ReturnSite> returns,
        Dictionary<ulong, RawCompare> rawCompares,
        Dictionary<ulong, (string Key, string StorageType)> fieldKeyByReadSite,
        InstructionInfoFactory info)
    {
        if (projected.Length == 0 || rawCompares.Count == 0) return [];
        var predBySite = predicates.ToDictionary(p => p.Site);
        var flowByStart = contractFlow.ToDictionary(b => b.Start);
        var boolReturnSites = returns.Where(r => r.Type == "System.Boolean").Select(r => r.Site).ToHashSet();
        var boolFieldWriteBySite = contractFields
            .Select(f => (Field: f, Key: BranchPolarityParity.BoolWriteKey(f)))
            .Where(x => x.Key != null)
            .GroupBy(x => x.Field.Site)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => (g.Single().Field, Key: g.Single().Key!));

        // Count how many non-parity branches/setccs consume each compare IP; exclude ambiguous multi-kind compares
        // such as `cmp eax, 2; je L2; jg L3`.
        Dictionary<ulong, (bool HasEq, bool HasRel)> consumerKinds = [];
        List<(BasicBlock Block, int FlagsIdx, RawCompare Raw, Instruction Consumer, int ConsumerIdx, string Relation)> candidates = [];

        static string? BranchRelation(Mnemonic mnemonic, RawCompare raw)
        {
            if (raw.IsFloat)
            {
                return mnemonic switch
                {
                    Mnemonic.Ja => ">",
                    Mnemonic.Jae => ">=",
                    Mnemonic.Jb => "<",
                    Mnemonic.Jbe => "<=",
                    Mnemonic.Je => "==",
                    Mnemonic.Jne => "!=",
                    _ => null
                };
            }
            if (mnemonic is Mnemonic.Je or Mnemonic.Jne)
                return mnemonic == Mnemonic.Je ? "==" : "!=";
            if (mnemonic is Mnemonic.Jg or Mnemonic.Jge or Mnemonic.Jl or Mnemonic.Jle)
            {
                return mnemonic switch
                {
                    Mnemonic.Jg => ">",
                    Mnemonic.Jge => ">=",
                    Mnemonic.Jl => "<",
                    Mnemonic.Jle => "<=",
                    _ => null
                };
            }
            if (mnemonic is Mnemonic.Ja or Mnemonic.Jae or Mnemonic.Jb or Mnemonic.Jbe)
            {
                // Only allow unsigned jumps for known unsigned typed fields/params to avoid range-check tricks.
                bool knownUnsigned =
                    (raw.Left.Kind is "field" or "param" && raw.Left.IsUnsigned) ||
                    (raw.Right.Kind is "field" or "param" && raw.Right.IsUnsigned);
                if (!knownUnsigned) return null;
                return mnemonic switch
                {
                    Mnemonic.Ja => ">",
                    Mnemonic.Jae => ">=",
                    Mnemonic.Jb => "<",
                    Mnemonic.Jbe => "<=",
                    _ => null
                };
            }
            return null;
        }

        static string? SetccRelation(Mnemonic mnemonic, RawCompare raw)
        {
            if (raw.IsFloat)
            {
                return mnemonic switch
                {
                    Mnemonic.Seta => ">",
                    Mnemonic.Setae => ">=",
                    Mnemonic.Setb => "<",
                    Mnemonic.Setbe => "<=",
                    Mnemonic.Sete => "==",
                    Mnemonic.Setne => "!=",
                    _ => null
                };
            }
            if (mnemonic is Mnemonic.Sete or Mnemonic.Setne)
                return mnemonic == Mnemonic.Sete ? "==" : "!=";
            if (mnemonic is Mnemonic.Setg or Mnemonic.Setge or Mnemonic.Setl or Mnemonic.Setle)
            {
                return mnemonic switch
                {
                    Mnemonic.Setg => ">",
                    Mnemonic.Setge => ">=",
                    Mnemonic.Setl => "<",
                    Mnemonic.Setle => "<=",
                    _ => null
                };
            }
            if (mnemonic is Mnemonic.Seta or Mnemonic.Setae or Mnemonic.Setb or Mnemonic.Setbe)
            {
                bool knownUnsigned =
                    (raw.Left.Kind is "field" or "param" && raw.Left.IsUnsigned) ||
                    (raw.Right.Kind is "field" or "param" && raw.Right.IsUnsigned);
                if (!knownUnsigned) return null;
                return mnemonic switch
                {
                    Mnemonic.Seta => ">",
                    Mnemonic.Setae => ">=",
                    Mnemonic.Setb => "<",
                    Mnemonic.Setbe => "<=",
                    _ => null
                };
            }
            return null;
        }

        RawCompare EnrichIntRegField(BasicBlock block, int flagsIdx, RawCompare raw)
        {
            if (raw.IsFloat || raw.Left.Kind != "other" || raw.Left.IsNegated) return raw;
            var flagsIns = block.Instructions[flagsIdx];
            if (flagsIns.Op0Kind != OpKind.Register || !flagsIns.Op0Register.IsGPR()) return raw;
            var tracked = flagsIns.Op0Register.GetFullRegister();
            for (int k = flagsIdx - 1; k >= 0; k--)
            {
                var prev = block.Instructions[k];
                if (prev.Mnemonic == Mnemonic.Nop) continue;
                if (prev.FlowControl is FlowControl.Call or FlowControl.IndirectCall) break;
                if (prev.Op0Kind == OpKind.Register && prev.Op0Register.GetFullRegister() == tracked)
                {
                    if (prev.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx or Mnemonic.Movsx or Mnemonic.Movsxd)
                    {
                        if (prev.Op1Kind == OpKind.Memory && fieldKeyByReadSite.TryGetValue(prev.IP, out var fk) &&
                            fk.StorageType is not ("System.Single" or "System.Double"))
                        {
                            return raw with { Left = new("field", fk.Key, false, IsUnsignedIntType(fk.StorageType), false, 0, 0, "") };
                        }
                        if (prev.Op1Kind == OpKind.Register && prev.Op1Register.IsGPR())
                        {
                            tracked = prev.Op1Register.GetFullRegister();
                            continue;
                        }
                    }
                    break;
                }
                bool writes = false;
                foreach (var r in info.GetInfo(prev).GetUsedRegisters())
                    if (r.Access != OpAccess.Read && r.Access != OpAccess.CondRead && r.Register.GetFullRegister() == tracked)
                    {
                        writes = true;
                        break;
                    }
                if (writes) break;
            }
            return raw;
        }

        foreach (var block in projected)
        {
            if (block.Instructions.Length < 2) continue;

            // Scan for setcc consumers inside the block (register or direct memory byte store).
            for (int idx = 1; idx < block.Instructions.Length; idx++)
            {
                var ins = block.Instructions[idx];
                if (ins.Op0Kind is not (OpKind.Register or OpKind.Memory) || ins.Mnemonic is not (
                    Mnemonic.Seta or Mnemonic.Setae or Mnemonic.Setb or Mnemonic.Setbe or
                    Mnemonic.Setg or Mnemonic.Setge or Mnemonic.Setl or Mnemonic.Setle or
                    Mnemonic.Sete or Mnemonic.Setne))
                    continue;
                int flagsIdx = FindFlagsProducer(block, idx);
                if (flagsIdx < 0 || !rawCompares.TryGetValue(block.Instructions[flagsIdx].IP, out var raw)) continue;
                raw = EnrichIntRegField(block, flagsIdx, raw);
                if (SetccRelation(ins.Mnemonic, raw) is not string rel) continue;
                bool isEq = rel is "==" or "!=";
                var prev = consumerKinds.GetValueOrDefault(raw.Site);
                consumerKinds[raw.Site] = (prev.HasEq || isEq, prev.HasRel || !isEq);
                candidates.Add((block, flagsIdx, raw, ins, idx, rel));
            }

            // Check block terminator conditional branch.
            var branch = block.Instructions[^1];
            if (branch.FlowControl == FlowControl.ConditionalBranch &&
                predBySite.TryGetValue(branch.IP, out var pred) && !pred.IsNullTrap)
            {
                int flagsIdx = FindFlagsProducer(block, block.Instructions.Length - 1);
                if (flagsIdx >= 0 && rawCompares.TryGetValue(block.Instructions[flagsIdx].IP, out var raw))
                {
                    raw = EnrichIntRegField(block, flagsIdx, raw);
                    if (BranchRelation(branch.Mnemonic, raw) is string rel)
                    {
                        bool isEq = rel is "==" or "!=";
                        var prev = consumerKinds.GetValueOrDefault(raw.Site);
                        consumerKinds[raw.Site] = (prev.HasEq || isEq, prev.HasRel || !isEq);
                        candidates.Add((block, flagsIdx, raw, branch, block.Instructions.Length - 1, rel));
                    }
                }
            }
        }

        List<NumericCompare> result = [];
        foreach (var (block, _, raw, consumer, consumerIdx, rel) in candidates)
        {
            if (consumerKinds.TryGetValue(raw.Site, out var ck) && ck.HasEq && ck.HasRel)
                continue;

            if (consumer.FlowControl == FlowControl.ConditionalBranch)
            {
                if (Build(consumer.IP, raw.Left, raw.Right, raw.IsFloat, rel, consumer.NearBranchTarget, consumer.NextIP) is { } built)
                    result.Add(built);
                continue;
            }

            if (consumer.Op0Kind == OpKind.Memory)
            {
                if (boolFieldWriteBySite.TryGetValue(consumer.IP, out var memWrite) &&
                    BranchPolarityParity.IsFinalBypassStore(contractFlow, flowByStart, contractFields, memWrite.Field, block.Start) &&
                    Build(consumer.IP, raw.Left, raw.Right, raw.IsFloat, rel, 0, 0, true, memWrite.Key) is { } builtMemStore)
                    result.Add(builtMemStore);
                continue;
            }

            // Trace setcc output forward within the same block to ret, bool field store, or test/cmp + je/jne.
            var reg = consumer.Op0Register.GetFullRegister();
            bool inverted = false;
            for (int k = consumerIdx + 1; k < block.Instructions.Length; k++)
            {
                var next = block.Instructions[k];
                if (next.Mnemonic == Mnemonic.Nop) continue;
                if (next.FlowControl is FlowControl.Call or FlowControl.IndirectCall) break;

                if (next.FlowControl == FlowControl.Return)
                {
                    if (reg == Register.RAX && boolReturnSites.Contains(next.IP) &&
                        Build(consumer.IP, raw.Left, raw.Right, raw.IsFloat, rel, 0, 0, !inverted) is { } builtRet)
                        result.Add(builtRet);
                    break;
                }

                if (next.Mnemonic == Mnemonic.Mov && next.Op0Kind == OpKind.Memory &&
                    next.Op1Kind == OpKind.Register && next.Op1Register.GetFullRegister() == reg &&
                    boolFieldWriteBySite.TryGetValue(next.IP, out var regWrite))
                {
                    if (BranchPolarityParity.IsFinalBypassStore(contractFlow, flowByStart, contractFields, regWrite.Field, block.Start) &&
                        Build(consumer.IP, raw.Left, raw.Right, raw.IsFloat, rel, 0, 0, !inverted, regWrite.Key) is { } builtStore)
                        result.Add(builtStore);
                    break;
                }

                if (next.Mnemonic == Mnemonic.Xor && next.Op0Kind == OpKind.Register && next.Op0Register.GetFullRegister() == reg &&
                    next.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 && next.GetImmediate(1) == 1)
                {
                    inverted = !inverted;
                    continue;
                }
                if (next.Mnemonic == Mnemonic.And && next.Op0Kind == OpKind.Register && next.Op0Register.GetFullRegister() == reg &&
                    next.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate32 && next.GetImmediate(1) == 1)
                    continue;
                if (next.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx && next.Op0Kind == OpKind.Register &&
                    next.Op1Kind == OpKind.Register && next.Op1Register.GetFullRegister() == reg)
                {
                    reg = next.Op0Register.GetFullRegister();
                    continue;
                }
                if (next.Mnemonic is Mnemonic.Test or Mnemonic.Cmp && next.Op0Kind == OpKind.Register &&
                    next.Op0Register.GetFullRegister() == reg && k + 1 < block.Instructions.Length)
                {
                    int? cmpImm = null;
                    if (next.Mnemonic == Mnemonic.Test && next.Op1Kind == OpKind.Register && next.Op1Register == next.Op0Register)
                        cmpImm = 0;
                    else if (next.Mnemonic == Mnemonic.Cmp &&
                        next.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32 &&
                        next.GetImmediate(1) is ulong imm and (0 or 1))
                        cmpImm = (int)imm;
                    if (cmpImm is int ci && block.Instructions[^1] is { Mnemonic: Mnemonic.Je or Mnemonic.Jne } tailBranch &&
                        k == FindFlagsProducer(block, block.Instructions.Length - 1) &&
                        predBySite.TryGetValue(tailBranch.IP, out var tailPred) && !tailPred.IsNullTrap)
                    {
                        bool trueOnTaken = ((tailBranch.Mnemonic == Mnemonic.Jne) ^ (ci == 1)) ^ inverted;
                        ulong taken = trueOnTaken ? tailBranch.NearBranchTarget : tailBranch.NextIP;
                        ulong fall = trueOnTaken ? tailBranch.NextIP : tailBranch.NearBranchTarget;
                        if (Build(tailBranch.IP, raw.Left, raw.Right, raw.IsFloat, rel, taken, fall) is { } builtBr)
                            result.Add(builtBr);
                    }
                    break;
                }

                // Allow stack epilogue instructions (`pop`, `add rsp`) without clobbering `reg`.
                if (next.Mnemonic == Mnemonic.Pop && next.Op0Kind == OpKind.Register && next.Op0Register.GetFullRegister() != reg)
                    continue;
                if (next.Op0Kind == OpKind.Register && next.Op0Register.GetFullRegister() == Register.RSP &&
                    next.Mnemonic is Mnemonic.Add or Mnemonic.Sub or Mnemonic.Lea)
                    continue;

                bool writesReg = false;
                foreach (var r in info.GetInfo(next).GetUsedRegisters())
                    if (r.Access != OpAccess.Read && r.Access != OpAccess.CondRead && r.Register.GetFullRegister() == reg)
                    {
                        writesReg = true;
                        break;
                    }
                if (writesReg) break;
            }
        }

        return [.. result];
    }

    static int FindFlagsProducer(BasicBlock block, int consumerIdx)
    {
        var consumer = block.Instructions[consumerIdx];
        var readFlags = consumer.RflagsRead;
        for (int k = consumerIdx - 1; k >= 0; k--)
        {
            var ins = block.Instructions[k];
            var modified = ins.RflagsWritten | ins.RflagsSet | ins.RflagsCleared;
            if ((modified & readFlags) != 0)
                return (modified & readFlags) == readFlags ? k : -1;
        }
        return -1;
    }

    public static Finding[] Compare(
        MethodContract original,
        MethodContract candidate,
        CilBody? candidateCil,
        ulong imageBase,
        Func<string, string, bool>? sameVirtualSlot = null,
        CilBody? originalCil = null,
        HashSet<ulong>? suppressedSites = null)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent || candidate.OpaqueHandler)
            return [];
        if (original.NumericCompares.Length == 0 || candidate.NumericCompares.Length == 0)
            return [];
        if (original.Flow.Length == 0 || candidate.Flow.Length == 0)
            return [];

        bool MatchesCall(string nativeCallee, string candidateCallee) =>
            nativeCallee == candidateCallee || sameVirtualSlot?.Invoke(nativeCallee, candidateCallee) == true;

        var pairs = MatchCompares(original.NumericCompares, candidate.NumericCompares);
        if (pairs.Length == 0) return [];

        var origBlocks = original.Flow.ToDictionary(b => b.Start);
        var candBlocks = candidate.Flow.ToDictionary(b => b.Start);
        var origReturnSites = original.Returns.Select(r => r.Site).ToHashSet();
        var candReturnSites = candidate.Returns.Select(r => r.Site).ToHashSet();

        List<Finding> findings = [];
        foreach (var (origCmp, candCmp) in pairs)
        {
            if (suppressedSites != null && suppressedSites.Contains(origCmp.Site))
                continue;

            var origBlock = original.Flow.FirstOrDefault(b => b.Sites.Contains(origCmp.Site));
            var candBlock = candidate.Flow.FirstOrDefault(b => b.Sites.Contains(candCmp.Site));
            if (origBlock == null || candBlock == null) continue;

            // Resolve direct or bypass boolean outcomes on both sides.
            BranchPolarityParity.BypassOutcome? origFirstBypass = null;
            BranchPolarityParity.BypassOutcome? origSecondBypass = null;
            BranchPolarityParity.BypassOutcome? candFirstBypass = null;
            BranchPolarityParity.BypassOutcome? candSecondBypass = null;

            bool origIsBranch = origCmp.DirectBoolOnSecond == null &&
                origCmp.FirstTarget != origCmp.SecondTarget &&
                origBlocks.ContainsKey(origCmp.FirstTarget) && origBlocks.ContainsKey(origCmp.SecondTarget);
            bool candIsBranch = candCmp.DirectBoolOnSecond == null &&
                candCmp.FirstTarget != candCmp.SecondTarget &&
                candBlocks.ContainsKey(candCmp.FirstTarget) && candBlocks.ContainsKey(candCmp.SecondTarget);

            if (origIsBranch)
            {
                origFirstBypass = originalCil != null
                    ? BranchPolarityParity.EvaluateCilBypass(originalCil, original, origCmp.FirstTarget, origBlock.Start)
                    : BranchPolarityParity.EvaluateNativeBypass(original, origCmp.FirstTarget, origBlock.Start);
                origSecondBypass = originalCil != null
                    ? BranchPolarityParity.EvaluateCilBypass(originalCil, original, origCmp.SecondTarget, origBlock.Start)
                    : BranchPolarityParity.EvaluateNativeBypass(original, origCmp.SecondTarget, origBlock.Start);
            }
            if (candIsBranch && candidateCil != null)
            {
                candFirstBypass = BranchPolarityParity.EvaluateCilBypass(candidateCil, candidate, candCmp.FirstTarget, candBlock.Start);
                candSecondBypass = BranchPolarityParity.EvaluateCilBypass(candidateCil, candidate, candCmp.SecondTarget, candBlock.Start);
            }

            // Check 0: Pure boolean return or boolean field write outcome on (First, Second) arms.
            bool? origBoolOnSecond = ResolveBoolReturnOnSecond(origCmp, origFirstBypass, origSecondBypass);
            bool? candBoolOnSecond = ResolveBoolReturnOnSecond(candCmp, candFirstBypass, candSecondBypass);
            if (origBoolOnSecond is bool ob && candBoolOnSecond is bool cb)
            {
                if (ob != cb)
                {
                    findings.Add(MakeFinding(
                        original.Key, origCmp, imageBase,
                        FormatBoolReturn(origCmp, ob),
                        FormatBoolReturn(candCmp, cb),
                        "bool-return"));
                }
                continue;
            }

            var origFieldBool = ResolveBoolFieldWriteOnSecond(origCmp, origFirstBypass, origSecondBypass);
            var candFieldBool = ResolveBoolFieldWriteOnSecond(candCmp, candFirstBypass, candSecondBypass);
            if (origFieldBool is var (oField, oVal) && candFieldBool is var (cField, cVal) && oField == cField)
            {
                if (oVal != cVal)
                {
                    findings.Add(MakeFinding(
                        original.Key, origCmp, imageBase,
                        $"{DescribeSubject(origCmp)}: {(oVal ? SecondLabel(origCmp) : FirstLabel(origCmp))} writes {oField} = true",
                        $"{DescribeSubject(candCmp)}: {(cVal ? SecondLabel(candCmp) : FirstLabel(candCmp))} writes {cField} = true",
                        "bool-write:" + oField));
                }
                continue;
            }

            if (!origIsBranch || !candIsBranch) continue;

            double? exclFloat = origCmp.IsFloat && origCmp.Kind != "field-field" ? origCmp.FloatConstant : null;
            var landmarks = BranchPolarityParity.CollectLandmarks(original, candidate, null, MatchesCall, exclFloat);
            if (landmarks.Length == 0) continue;

            ulong origFirstStart = origFirstBypass?.ResolvedTarget ?? origCmp.FirstTarget;
            ulong origSecondStart = origSecondBypass?.ResolvedTarget ?? origCmp.SecondTarget;
            ulong candFirstStart = candFirstBypass?.ResolvedTarget ?? candCmp.FirstTarget;
            ulong candSecondStart = candSecondBypass?.ResolvedTarget ?? candCmp.SecondTarget;

            Finding? mismatch = null;
            bool? sharedEvalOnSecond = null;
            string? sharedEvalLandmark = null;

            foreach (var landmark in landmarks)
            {
                if (origBlock.Sites.Contains(landmark.NativeSite) || candBlock.Sites.Contains(landmark.CandidateSite))
                    continue;
                if (BranchPolarityParity.MayReach(origBlocks, original.Entry, landmark.NativeSite, origBlock.Start)) continue;
                if (BranchPolarityParity.MayReach(candBlocks, candidate.Entry, landmark.CandidateSite, candBlock.Start)) continue;

                bool origFirst = BranchPolarityParity.MayReach(origBlocks, origFirstStart, landmark.NativeSite, origBlock.Start);
                bool origSecond = BranchPolarityParity.MayReach(origBlocks, origSecondStart, landmark.NativeSite, origBlock.Start);
                bool candFirst = BranchPolarityParity.MayReach(candBlocks, candFirstStart, landmark.CandidateSite, candBlock.Start);
                bool candSecond = BranchPolarityParity.MayReach(candBlocks, candSecondStart, landmark.CandidateSite, candBlock.Start);

                // Check A: strictly exclusive landmark on opposite comparison arms.
                if (origFirst != origSecond && candFirst != candSecond)
                {
                    if (origFirst != candFirst)
                    {
                        mismatch = MakeFinding(
                            original.Key, origCmp, imageBase,
                            $"{DescribeSubject(origCmp)}: {(origFirst ? FirstLabel(origCmp) : SecondLabel(origCmp))} reaches {landmark.Description}",
                            $"{DescribeSubject(candCmp)}: {(candFirst ? FirstLabel(candCmp) : SecondLabel(candCmp))} reaches {landmark.Description}",
                            landmark.Description);
                        break;
                    }
                    sharedEvalOnSecond ??= origSecond;
                    sharedEvalLandmark ??= landmark.Description;
                    continue;
                }

                // Check A1: never vs always on one arm while the opposite arm reaches on both sides.
                if (origFirst != origSecond || candFirst != candSecond)
                {
                    if (origSecond && candSecond)
                    {
                        bool origMustFirst = origFirst && BranchPolarityParity.MustReach(origBlocks, origReturnSites, origFirstStart, landmark.NativeSite, origBlock.Start);
                        bool candMustFirst = candFirst && BranchPolarityParity.MustReach(candBlocks, candReturnSites, candFirstStart, landmark.CandidateSite, candBlock.Start);
                        if (!origFirst && candMustFirst && !BranchPolarityParity.MustReach(candBlocks, candReturnSites, candSecondStart, landmark.CandidateSite, candBlock.Start) ||
                            origMustFirst && !candFirst && !BranchPolarityParity.MustReach(origBlocks, origReturnSites, origSecondStart, landmark.NativeSite, origBlock.Start))
                        {
                            mismatch = MakeFinding(
                                original.Key, origCmp, imageBase,
                                $"{DescribeSubject(origCmp)}: {FirstLabel(origCmp)} {(origMustFirst ? "always reaches" : "skips")} {landmark.Description}",
                                $"{DescribeSubject(candCmp)}: {FirstLabel(candCmp)} {(candMustFirst ? "always reaches" : "skips")} {landmark.Description}",
                                landmark.Description);
                            break;
                        }
                    }

                    if (origFirst && candFirst)
                    {
                        bool origMustSecond = origSecond && BranchPolarityParity.MustReach(origBlocks, origReturnSites, origSecondStart, landmark.NativeSite, origBlock.Start);
                        bool candMustSecond = candSecond && BranchPolarityParity.MustReach(candBlocks, candReturnSites, candSecondStart, landmark.CandidateSite, candBlock.Start);
                        if (!origSecond && candMustSecond && !BranchPolarityParity.MustReach(candBlocks, candReturnSites, candFirstStart, landmark.CandidateSite, candBlock.Start) ||
                            origMustSecond && !candSecond && !BranchPolarityParity.MustReach(origBlocks, origReturnSites, origFirstStart, landmark.NativeSite, origBlock.Start))
                        {
                            mismatch = MakeFinding(
                                original.Key, origCmp, imageBase,
                                $"{DescribeSubject(origCmp)}: {SecondLabel(origCmp)} {(origMustSecond ? "always reaches" : "skips")} {landmark.Description}",
                                $"{DescribeSubject(candCmp)}: {SecondLabel(candCmp)} {(candMustSecond ? "always reaches" : "skips")} {landmark.Description}",
                                landmark.Description);
                            break;
                        }
                    }
                }
            }

            // Check B: both sides evaluate the downstream landmark on the same arm,
            // but the bypass arm short-circuits to opposite bool return or bool field write.
            if (mismatch == null && sharedEvalOnSecond is bool evalOnSecond)
            {
                string bypassLabel = evalOnSecond ? FirstLabel(origCmp) : SecondLabel(origCmp);
                var origBypass = evalOnSecond ? origFirstBypass : origSecondBypass;
                var candBypass = evalOnSecond ? candFirstBypass : candSecondBypass;

                if (origBypass?.BoolReturn is bool origRet && candBypass?.BoolReturn is bool candRet && origRet != candRet)
                {
                    mismatch = MakeFinding(
                        original.Key, origCmp, imageBase,
                        $"{DescribeSubject(origCmp)}: {bypassLabel} short-circuits to return {(origRet ? "true" : "false")} (bypassing {sharedEvalLandmark})",
                        $"{DescribeSubject(candCmp)}: {bypassLabel} short-circuits to return {(candRet ? "true" : "false")} (bypassing {sharedEvalLandmark})",
                        $"return:{bypassLabel}");
                }
                else if (origBypass?.BoolFieldWrite is { } origWrite && candBypass?.BoolFieldWrite is { } candWrite &&
                    origWrite.FieldKey == candWrite.FieldKey && origWrite.Value != candWrite.Value)
                {
                    mismatch = MakeFinding(
                        original.Key, origCmp, imageBase,
                        $"{DescribeSubject(origCmp)}: {bypassLabel} writes {origWrite.FieldKey} = {(origWrite.Value ? "true" : "false")} (bypassing {sharedEvalLandmark})",
                        $"{DescribeSubject(candCmp)}: {bypassLabel} writes {candWrite.FieldKey} = {(candWrite.Value ? "true" : "false")} (bypassing {sharedEvalLandmark})",
                        $"write:{origWrite.FieldKey}:{bypassLabel}");
                }
            }

            if (mismatch != null)
                findings.Add(mismatch);
        }

        return [.. findings];
    }

    static bool? ResolveBoolReturnOnSecond(
        NumericCompare cmp,
        BranchPolarityParity.BypassOutcome? firstBypass,
        BranchPolarityParity.BypassOutcome? secondBypass)
    {
        if (cmp.DirectBoolOnSecond is bool direct && cmp.DirectBoolFieldWrite == null)
            return direct;
        if (firstBypass?.BoolReturn is bool fb && secondBypass?.BoolReturn is bool sb && fb != sb)
            return sb;
        return null;
    }

    static (string FieldKey, bool ValueOnSecond)? ResolveBoolFieldWriteOnSecond(
        NumericCompare cmp,
        BranchPolarityParity.BypassOutcome? firstBypass,
        BranchPolarityParity.BypassOutcome? secondBypass)
    {
        if (cmp.DirectBoolOnSecond is bool direct && cmp.DirectBoolFieldWrite is string fk)
            return (fk, direct);
        if (firstBypass?.BoolFieldWrite is { } fw && secondBypass?.BoolFieldWrite is { } sw &&
            fw.FieldKey == sw.FieldKey && fw.Value != sw.Value)
            return (fw.FieldKey, sw.Value);
        return null;
    }

    static (NumericCompare Original, NumericCompare Candidate)[] MatchCompares(
        NumericCompare[] original,
        NumericCompare[] candidate)
    {
        List<(NumericCompare, NumericCompare)> matched = [];
        HashSet<int> usedOrig = [];
        HashSet<int> usedCand = [];

        static bool NearFloat(double a, double b) =>
            a == 0 || b == 0
                ? a == 0 && b == 0
                : Math.Abs(a - b) <= Math.Max(Math.Abs(a), Math.Abs(b)) * 0.0001;

        static bool HasNeighborIntCut(NumericCompare[] all, int selfIdx, NumericCompare target, bool sameKeyOnly)
        {
            for (int i = 0; i < all.Length; i++)
            {
                if (i == selfIdx) continue;
                var other = all[i];
                if (other.IsFloat || other.IsEquality || other.Kind == "field-field") continue;
                if (sameKeyOnly && other.OperandKey != target.OperandKey) continue;
                if (Math.Abs(other.IntCutPoint - target.IntCutPoint) <= 1)
                    return true;
            }
            return false;
        }

        static bool MatchesConstant(
            NumericCompare a, int aIdx, NumericCompare[] allA,
            NumericCompare b, int bIdx, NumericCompare[] allB,
            bool sameKeyOnly)
        {
            if (a.IsFloat != b.IsFloat || a.IsEquality != b.IsEquality) return false;
            if (a.IsFloat) return NearFloat(a.FloatConstant, b.FloatConstant);
            if (a.IsEquality) return a.IntConstant == b.IntConstant;
            if (a.IntCutPoint == b.IntCutPoint) return true;
            if (a.IntConstant == b.IntConstant &&
                !HasNeighborIntCut(allA, aIdx, a, sameKeyOnly) &&
                !HasNeighborIntCut(allB, bIdx, b, sameKeyOnly))
                return true;
            return false;
        }

        static bool IsNonTrivialConstant(NumericCompare c) =>
            c.Kind != "field-field" &&
            (c.IsFloat
                ? double.IsFinite(c.FloatConstant) && c.FloatConstant is not (0 or 1 or -1)
                : Math.Abs(c.IntConstant) >= 2 && Math.Abs(c.IntConstant) <= 0x0fffffff);

        // Pass 1: field-field exact unique match.
        for (int i = 0; i < original.Length; i++)
        {
            var o = original[i];
            if (o.Kind != "field-field") continue;
            if (original.Count(x => x.Kind == "field-field" && x.OperandKey == o.OperandKey && x.IsFloat == o.IsFloat && x.IsEquality == o.IsEquality) != 1)
                continue;
            var candIdx = Enumerable.Range(0, candidate.Length)
                .Where(j => candidate[j].Kind == "field-field" && candidate[j].OperandKey == o.OperandKey && candidate[j].IsFloat == o.IsFloat && candidate[j].IsEquality == o.IsEquality)
                .ToArray();
            if (candIdx is [int j])
            {
                usedOrig.Add(i);
                usedCand.Add(j);
                matched.Add((o, candidate[j]));
            }
        }

        // Pass 2 & 3: field-const and param-const exact key + constant unique match.
        foreach (string targetKind in new[] { "field-const", "param-const" })
        {
            for (int i = 0; i < original.Length; i++)
            {
                if (usedOrig.Contains(i)) continue;
                var o = original[i];
                if (o.Kind != targetKind) continue;

                int origCount = 0;
                for (int k = 0; k < original.Length; k++)
                    if (original[k].Kind == targetKind && original[k].OperandKey == o.OperandKey &&
                        MatchesConstant(o, i, original, original[k], k, original, sameKeyOnly: true))
                        origCount++;
                if (origCount != 1) continue;

                List<int> candMatches = [];
                for (int j = 0; j < candidate.Length; j++)
                    if (!usedCand.Contains(j) && candidate[j].Kind == targetKind && candidate[j].OperandKey == o.OperandKey &&
                        MatchesConstant(o, i, original, candidate[j], j, candidate, sameKeyOnly: true))
                        candMatches.Add(j);
                if (candMatches is [int matchIdx])
                {
                    usedOrig.Add(i);
                    usedCand.Add(matchIdx);
                    matched.Add((o, candidate[matchIdx]));
                }
            }
        }

        // Pass 4: constant-unique fallback for non-trivial constants (e.g. Math.Abs(x) > 0.5f, GetMode() == 2).
        for (int i = 0; i < original.Length; i++)
        {
            if (usedOrig.Contains(i)) continue;
            var o = original[i];
            if (!IsNonTrivialConstant(o)) continue;

            int origCount = 0;
            for (int k = 0; k < original.Length; k++)
                if (original[k].Kind != "field-field" &&
                    MatchesConstant(o, i, original, original[k], k, original, sameKeyOnly: false))
                    origCount++;
            if (origCount != 1) continue;

            List<int> candMatches = [];
            for (int j = 0; j < candidate.Length; j++)
                if (candidate[j].Kind != "field-field" &&
                    MatchesConstant(o, i, original, candidate[j], j, candidate, sameKeyOnly: false))
                    candMatches.Add(j);

            if (candMatches is [int matchIdx] && !usedCand.Contains(matchIdx))
            {
                var c = candidate[matchIdx];
                // Never match two DIFFERENT known fields/params against each other.
                if (o.OperandKey.Length != 0 && c.OperandKey.Length != 0 && o.OperandKey != c.OperandKey)
                    continue;
                usedOrig.Add(i);
                usedCand.Add(matchIdx);
                matched.Add((o, c));
            }
        }

        return [.. matched];
    }

    static string FirstLabel(NumericCompare cmp) => cmp.IsEquality ? "==" : "<";
    static string SecondLabel(NumericCompare cmp) => cmp.IsEquality ? "!=" : ">";

    static string DescribeSubject(NumericCompare cmp) => cmp.Kind == "field-field"
        ? cmp.OperandKey.Replace("|", " vs ", StringComparison.Ordinal)
        : cmp.OperandKey.Length != 0
            ? $"{cmp.OperandKey} vs {cmp.ConstantText}"
            : $"value vs {cmp.ConstantText}";

    static string FormatBoolReturn(NumericCompare cmp, bool boolOnSecond) =>
        $"{DescribeSubject(cmp)}: returns true on {(boolOnSecond ? SecondLabel(cmp) : FirstLabel(cmp))}";

    static string FormatFloat(double d) =>
        d.ToString("G9", CultureInfo.InvariantCulture) + "f";

    static Finding MakeFinding(
        string methodKey,
        NumericCompare cmp,
        ulong imageBase,
        string expected,
        string actual,
        string landmarkKey)
    {
        const string code = "COMPARE_DIRECTION_MISMATCH";
        string? site = cmp.Site >= imageBase ? $"0x{cmp.Site - imageBase:X8}" : null;
        string subjectKey = cmp.Kind == "field-field"
            ? cmp.OperandKey
            : cmp.OperandKey + "|" + (cmp.IsFloat ? cmp.FloatConstant.ToString("G9", CultureInfo.InvariantCulture) : cmp.IntConstant.ToString(CultureInfo.InvariantCulture));
        return new(code, "HIGH", site, expected, actual,
            Reports.Fingerprint(new[] { methodKey, code, cmp.Kind, subjectKey, cmp.IsEquality ? "eq" : "rel", landmarkKey }), false);
    }
}

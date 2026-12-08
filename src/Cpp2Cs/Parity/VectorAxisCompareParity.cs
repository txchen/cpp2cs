using System.Globalization;
using Iced.Intel;

namespace Cpp2Cs;

static class VectorAxisCompareParity
{
    public static string Flip(string relation) => relation switch
    {
        "<" => ">",
        "<=" => ">=",
        ">" => "<",
        ">=" => "<=",
        _ => relation
    };

    public static string Negate(string relation) => relation switch
    {
        "<" => ">=",
        "<=" => ">",
        ">" => "<=",
        ">=" => "<",
        _ => relation
    };

    public static int Direction(string? relation) => relation switch
    {
        "<" or "<=" => -1,
        ">" or ">=" => 1,
        _ => 0
    };

    public static VectorAxisCompare Canonicalize(
        ulong site,
        string leftSource,
        string leftAxis,
        string rightSource,
        string rightAxis,
        string? relation,
        bool isReturnOrGuard)
    {
        bool swap = false;
        if (leftAxis.Length == 0 && rightAxis.Length != 0)
        {
            swap = true;
        }
        else if (leftAxis.Length != 0 && rightAxis.Length != 0)
        {
            int cmp = StringComparer.Ordinal.Compare(leftSource, rightSource);
            if (cmp == 0) cmp = StringComparer.Ordinal.Compare(leftAxis, rightAxis);
            swap = cmp > 0;
        }
        if (swap)
        {
            (leftSource, rightSource) = (rightSource, leftSource);
            (leftAxis, rightAxis) = (rightAxis, leftAxis);
            if (relation != null) relation = Flip(relation);
        }
        return new(site, leftSource, leftAxis, rightSource, rightAxis, relation, isReturnOrGuard);
    }

    enum ArmKind { Other, BoolTrue, BoolFalse, EmptyExit, ActiveBody }

    public static (string? Relation, bool IsReturnOrGuard) ResolveBranchPolarity(
        ContractBlock[] flow,
        FieldAccess[] fields,
        CallSite[] calls,
        ReturnSite[] returns,
        ulong taken,
        ulong fallthrough,
        string branchRelation)
    {
        var byStart = flow.ToDictionary(b => b.Start);
        var returnBySite = returns.ToDictionary(r => r.Site);
        var callSites = calls.Select(c => c.Site).ToHashSet();
        var writeSites = fields.Where(f => f.Access == OpAccess.Write).Select(f => f.Site).ToHashSet();

        ArmKind Classify(ulong target)
        {
            ulong cur = target;
            for (int hop = 0; hop < 3; hop++)
            {
                if (!byStart.TryGetValue(cur, out var block) || block.Sites.Length == 0) return ArmKind.Other;
                bool hasEffect = block.Sites.Any(s => callSites.Contains(s) || writeSites.Contains(s));
                if (hasEffect) return ArmKind.ActiveBody;
                if (block.Edges is [{ Kind: "goto" or "next" } edge] && !returnBySite.ContainsKey(block.Sites[^1]))
                {
                    cur = edge.Target;
                    continue;
                }
                if (block.Edges.Length == 0 && returnBySite.TryGetValue(block.Sites[^1], out var ret))
                {
                    if (ret.Type == "System.Boolean")
                        return ret.Value is "1" or "true" ? ArmKind.BoolTrue : ret.Value is "0" or "false" ? ArmKind.BoolFalse : ArmKind.Other;
                    if (ret.Type == "System.Void" || IsLiteralConstant(ret.Value))
                        return ArmKind.EmptyExit;
                    return ArmKind.Other;
                }
                return ArmKind.ActiveBody;
            }
            return ArmKind.ActiveBody;
        }

        var takenKind = Classify(taken);
        var fallKind = Classify(fallthrough);
        if (takenKind == ArmKind.BoolTrue && fallKind == ArmKind.BoolFalse) return (branchRelation, true);
        if (takenKind == ArmKind.BoolFalse && fallKind == ArmKind.BoolTrue) return (Negate(branchRelation), true);
        if (takenKind == ArmKind.EmptyExit && fallKind == ArmKind.ActiveBody) return (Negate(branchRelation), true);
        if (takenKind == ArmKind.ActiveBody && fallKind == ArmKind.EmptyExit) return (branchRelation, true);
        return (null, false);
    }

    static bool IsLiteralConstant(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (value is "null" or "true" or "false") return true;
        if (long.TryParse(value, CultureInfo.InvariantCulture, out _)) return true;
        if ((value.EndsWith('f') || value.EndsWith('d')) && double.TryParse(value.AsSpan(0, value.Length - 1), CultureInfo.InvariantCulture, out _)) return true;
        return false;
    }

    static string FormatOperand(string source, string axis) => axis.Length == 0 ? source : $"{source}.{axis}";
    static string FormatAxisPair(string leftAxis, string rightAxis) => rightAxis.Length == 0 ? $".{leftAxis}" : $".{leftAxis}/.{rightAxis}";

    public static Finding[] Compare(MethodContract original, MethodContract candidate, ulong imageBase)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent || candidate.OpaqueHandler)
            return [];
        if (original.VectorAxisCompares.Length == 0 || candidate.VectorAxisCompares.Length == 0)
            return [];

        List<Finding> findings = [];
        var nativeGroups = original.VectorAxisCompares.GroupBy(c => (c.LeftSource, c.RightSource)).ToDictionary(g => g.Key, g => g.ToArray());
        var candGroups = candidate.VectorAxisCompares.GroupBy(c => (c.LeftSource, c.RightSource)).ToDictionary(g => g.Key, g => g.ToArray());

        foreach (var (key, nativeItems) in nativeGroups)
        {
            if (!candGroups.TryGetValue(key, out var candItems)) continue;
            var nativeAxes = nativeItems.Select(c => FormatAxisPair(c.LeftAxis, c.RightAxis)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var candAxes = candItems.Select(c => FormatAxisPair(c.LeftAxis, c.RightAxis)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (nativeAxes.Except(candAxes, StringComparer.Ordinal).Any() && candAxes.Except(nativeAxes, StringComparer.Ordinal).Any())
            {
                string expected = $"{key.LeftSource} vs {key.RightSource} ({string.Join(", ", nativeAxes)})";
                string actual = $"{key.LeftSource} vs {key.RightSource} ({string.Join(", ", candAxes)})";
                findings.Add(new(
                    "VECTOR_AXIS_COMPARE_MISMATCH",
                    "HIGH",
                    $"0x{nativeItems[0].Site - imageBase:X8}",
                    expected,
                    actual,
                    Reports.Fingerprint(new[] { original.Key, "VECTOR_AXIS_COMPARE_MISMATCH", expected, actual }),
                    false));
            }
        }

        if (findings.Count == 0 &&
            !ControlFlow.HasCycle(original.Flow) &&
            !ControlFlow.HasCycle(candidate.Flow) &&
            original.VectorAxisCompares is [{ IsReturnOrGuard: true, Relation: { } origRel } orig] &&
            candidate.VectorAxisCompares is [{ IsReturnOrGuard: true, Relation: { } candRel } cand] &&
            orig.LeftSource == cand.LeftSource &&
            orig.LeftAxis == cand.LeftAxis &&
            orig.RightSource == cand.RightSource &&
            orig.RightAxis == cand.RightAxis &&
            Direction(origRel) != 0 &&
            Direction(candRel) != 0 &&
            Direction(origRel) != Direction(candRel))
        {
            string expected = $"{FormatOperand(orig.LeftSource, orig.LeftAxis)} {origRel} {FormatOperand(orig.RightSource, orig.RightAxis)}";
            string actual = $"{FormatOperand(cand.LeftSource, cand.LeftAxis)} {candRel} {FormatOperand(cand.RightSource, cand.RightAxis)}";
            findings.Add(new(
                "VECTOR_AXIS_COMPARE_MISMATCH",
                "HIGH",
                $"0x{orig.Site - imageBase:X8}",
                expected,
                actual,
                Reports.Fingerprint(new[] { original.Key, "VECTOR_AXIS_COMPARE_MISMATCH", expected, actual }),
                false));
        }

        return [.. findings];
    }
}

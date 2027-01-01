using System.Globalization;
using Iced.Intel;
using FlowControl = Iced.Intel.FlowControl;

namespace Cpp2Cs;

static class ArithmeticOpParity
{
    internal static ArithmeticOp? BuildFloatConst(
        ulong site,
        string family,
        string rawOp,
        string operandKey,
        double value,
        string text,
        bool constOnLeft,
        bool operandNegated,
        string? rmwFieldKey = null)
    {
        if (!double.IsFinite(value) || value == 0 || operandNegated) return null;
        if (family == "addsub")
        {
            if (rawOp == "sub" && constOnLeft) return null;
            string op = (rawOp == "add") == (value > 0) ? "add" : "sub";
            double abs = Math.Abs(value);
            if (operandKey.Length == 0 && Math.Abs(abs - 1.0) <= 0.0001) return null;
            return new(site, "float-const", "addsub", op, operandKey, abs, 0, FormatFloat(abs), rmwFieldKey);
        }
        if (family == "muldiv")
        {
            if (rawOp == "div" && constOnLeft) return null;
            if (Math.Abs(Math.Abs(value) - 1.0) <= 0.0001) return null;
            string label = text.Length != 0 ? text : FormatFloat(value);
            return new(site, "float-const", "muldiv", rawOp, operandKey, value, 0, label, rmwFieldKey);
        }
        return null;
    }

    internal static ArithmeticOp? BuildIntConst(
        ulong site,
        string family,
        string rawOp,
        string operandKey,
        long value,
        bool constOnLeft,
        bool operandNegated,
        string? rmwFieldKey = null)
    {
        if (value == 0 || value == long.MinValue || value == int.MinValue || operandNegated) return null;
        if (family == "addsub")
        {
            if (rawOp == "sub" && constOnLeft) return null;
            string op = (rawOp == "add") == (value > 0) ? "add" : "sub";
            long abs = Math.Abs(value);
            if (abs < 2 || abs > 0x0fffffff) return null;
            return new(site, "int-const", "addsub", op, operandKey, 0, abs, abs.ToString(CultureInfo.InvariantCulture), rmwFieldKey);
        }
        if (family == "muldiv")
        {
            if (rawOp == "div" && constOnLeft) return null;
            long abs = Math.Abs(value);
            if (abs < 2 || abs > 0x0fffffff) return null;
            return new(site, "int-const", "muldiv", rawOp, operandKey, 0, value, value.ToString(CultureInfo.InvariantCulture), rmwFieldKey);
        }
        return null;
    }

    internal static ArithmeticOp? BuildFieldPair(
        ulong site,
        string family,
        string rawOp,
        string leftKey,
        string rightKey,
        bool leftNegated,
        bool rightNegated,
        string? rmwFieldKey = null)
    {
        if (leftKey.Length == 0 || rightKey.Length == 0 || leftKey == rightKey || leftNegated || rightNegated)
            return null;
        string key = StringComparer.Ordinal.Compare(leftKey, rightKey) <= 0
            ? leftKey + "|" + rightKey
            : rightKey + "|" + leftKey;
        return new(site, "field-field", family, rawOp, key, 0, 0, "", rmwFieldKey);
    }

    // Filter out native arithmetic instructions whose result is immediately negated, used as a subtrahend/divisor,
    // or feeds an unsigned range check (e.g. switch lowering `add eax, -lo; cmp eax, hi; ja`).
    internal static ArithmeticOp[] FilterNative(
        BasicBlock[] projected,
        List<(ArithmeticOp Op, Register DstReg)> rawOps,
        List<FieldAccess> fields,
        InstructionInfoFactory info)
    {
        if (rawOps.Count == 0 || projected.Length == 0) return [];
        var blockBySite = new Dictionary<ulong, (BasicBlock Block, int Index)>();
        foreach (var b in projected)
            for (int k = 0; k < b.Instructions.Length; k++)
                blockBySite[b.Instructions[k].IP] = (b, k);

        var rmwWriteBySite = fields
            .Where(f => f.RmwOp != null && f.DeclaringType != null)
            .GroupBy(f => f.Site)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().DeclaringType + "::" + g.Single().Field);

        List<ArithmeticOp> result = [];
        foreach (var (op, dstReg) in rawOps)
        {
            if (!blockBySite.TryGetValue(op.Site, out var loc)) continue;
            var (block, startIdx) = loc;
            var fullDst = dstReg.GetFullRegister();
            bool excluded = false;
            string? rmwField = op.RmwFieldKey;

            if (fullDst != Register.None)
            {
                for (int k = startIdx + 1; k < block.Instructions.Length; k++)
                {
                    var next = block.Instructions[k];
                    if (next.Mnemonic == Mnemonic.Nop) continue;
                    if (next.FlowControl is FlowControl.Call or FlowControl.IndirectCall) break;

                    // Track if this op directly stores into an RMW field so we can deduplicate against FIELD_RMW_SIGN_MISMATCH.
                    if (rmwField == null &&
                        next.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd &&
                        next.Op0Kind == OpKind.Memory && next.Op1Kind == OpKind.Register &&
                        next.Op1Register.GetFullRegister() == fullDst &&
                        rmwWriteBySite.TryGetValue(next.IP, out string? fk))
                    {
                        rmwField = fk;
                    }

                    // Exclude `a - (x + C)` / `-(x + C)` sign inversions.
                    if (op.Family == "addsub")
                    {
                        if (next.Mnemonic is Mnemonic.Subss or Mnemonic.Subsd or Mnemonic.Sub &&
                            next.Op1Kind == OpKind.Register && next.Op1Register.GetFullRegister() == fullDst)
                        {
                            excluded = true;
                            break;
                        }
                        if (next.Mnemonic == Mnemonic.Neg &&
                            next.Op0Kind == OpKind.Register && next.Op0Register.GetFullRegister() == fullDst)
                        {
                            excluded = true;
                            break;
                        }
                        if (next.Mnemonic is Mnemonic.Xorps or Mnemonic.Xorpd &&
                            next.Op0Kind == OpKind.Register && next.Op0Register.GetFullRegister() == fullDst &&
                            !(next.Op1Kind == OpKind.Register && next.Op0Register == next.Op1Register))
                        {
                            excluded = true;
                            break;
                        }
                        // Exclude switch/range-check normalization: `add/lea eax, -lo; cmp eax, max; ja/jae/jb/jbe`
                        if (op.Kind == "int-const" && next.Mnemonic == Mnemonic.Cmp &&
                            next.Op0Kind == OpKind.Register && next.Op0Register.GetFullRegister() == fullDst &&
                            block.Instructions[^1].Mnemonic is Mnemonic.Ja or Mnemonic.Jae or Mnemonic.Jb or Mnemonic.Jbe)
                        {
                            excluded = true;
                            break;
                        }
                        // Exclude signed division power-of-2 bias (e.g. `lea eax, [edx+7]; test edx, edx; cmovs edx, eax; sar edx, 3` or `cmovns eax, edx`)
                        if (IsCmov(next.Mnemonic) &&
                            ((next.Op0Kind == OpKind.Register && next.Op0Register.GetFullRegister() == fullDst) ||
                             (next.Op1Kind == OpKind.Register && next.Op1Register.GetFullRegister() == fullDst)))
                        {
                            excluded = true;
                            break;
                        }
                    }

                    // Exclude `a / (x * C)` / `a / (x / C)` divisor inversions.
                    if (op.Family == "muldiv")
                    {
                        if (next.Mnemonic is Mnemonic.Divss or Mnemonic.Divsd &&
                            next.Op1Kind == OpKind.Register && next.Op1Register.GetFullRegister() == fullDst)
                        {
                            excluded = true;
                            break;
                        }
                        if (next.Mnemonic is Mnemonic.Idiv or Mnemonic.Div &&
                            next.Op0Kind == OpKind.Register && next.Op0Register.GetFullRegister() == fullDst)
                        {
                            excluded = true;
                            break;
                        }
                    }

                    // Follow simple register copy within the block.
                    if (next.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Movaps &&
                        next.Op0Kind == OpKind.Register && next.Op1Kind == OpKind.Register &&
                        next.Op1Register.GetFullRegister() == fullDst)
                    {
                        fullDst = next.Op0Register.GetFullRegister();
                        continue;
                    }

                    bool overwrites = false;
                    foreach (var r in info.GetInfo(next).GetUsedRegisters())
                        if (r.Access != OpAccess.Read && r.Access != OpAccess.CondRead && r.Register.GetFullRegister() == fullDst)
                        {
                            overwrites = true;
                            break;
                        }
                    if (overwrites) break;
                }
            }

            if (!excluded)
                result.Add(rmwField != op.RmwFieldKey ? op with { RmwFieldKey = rmwField } : op);
        }
        return [.. result];
    }

    public static Finding[] Compare(
        MethodContract original,
        MethodContract candidate,
        ulong imageBase,
        HashSet<ulong>? suppressedSites = null,
        HashSet<string>? suppressedRmwFields = null,
        CilBody? win64Body = null)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent || candidate.OpaqueHandler)
            return [];
        if (original.ArithmeticOps.Length == 0 || candidate.ArithmeticOps.Length == 0)
            return [];

        var origFloatValues = CollectFloatValues(original);
        var candFloatValues = CollectFloatValues(candidate);

        var pairs = MatchOps(original.ArithmeticOps, candidate.ArithmeticOps);
        if (pairs.Length == 0) return [];

        List<Finding> findings = [];
        foreach (var (o, c) in pairs)
        {
            if (o.Operator == c.Operator) continue;
            if (win64Body != null && IntegerRemainder.Matches(original, o, win64Body, c)) continue;
            if (suppressedSites != null && suppressedSites.Contains(o.Site)) continue;
            if (suppressedRmwFields != null &&
                ((o.RmwFieldKey != null && suppressedRmwFields.Contains(o.RmwFieldKey)) ||
                 (c.RmwFieldKey != null && suppressedRmwFields.Contains(c.RmwFieldKey))))
                continue;

            // Reciprocal guard: never flag float mul vs div when either side contains the reciprocal 1/C.
            if (o.Kind == "float-const" && o.Family == "muldiv")
            {
                if (HasReciprocal(origFloatValues, o.FloatConstant) || HasReciprocal(candFloatValues, c.FloatConstant))
                    continue;
            }

            string origSym = OpSymbol(o.Operator);
            string candSym = OpSymbol(c.Operator);
            string expected = FormatOp(o, origSym);
            string actual = FormatOp(c, candSym);
            string? site = o.Site >= imageBase ? $"0x{o.Site - imageBase:X8}" : null;
            string subjectKey = o.Kind == "field-field"
                ? o.OperandKey
                : o.OperandKey + "|" + (o.Kind == "float-const"
                    ? o.FloatConstant.ToString("G9", CultureInfo.InvariantCulture)
                    : o.IntConstant.ToString(CultureInfo.InvariantCulture));
            findings.Add(new(
                "ARITHMETIC_OP_MISMATCH",
                "HIGH",
                site,
                expected,
                actual,
                Reports.Fingerprint(new[] { original.Key, "ARITHMETIC_OP_MISMATCH", o.Kind, o.Family, subjectKey, o.Operator, c.Operator }),
                false));
        }

        return [.. findings];
    }

    static double[] CollectFloatValues(MethodContract body)
    {
        List<double> values = [];
        foreach (var lit in body.Literals)
        {
            if (lit.Width is not (4 or 8)) continue;
            if (lit.Text.Length == 0 || lit.Text[^1] is not ('f' or 'd') && !lit.Text.Contains('.') && !lit.Text.Contains('E') && !lit.Text.Contains('e'))
                continue;
            double v = lit.Width == 4
                ? BitConverter.UInt32BitsToSingle((uint)lit.Bits)
                : BitConverter.UInt64BitsToDouble(lit.Bits);
            if (double.IsFinite(v) && v != 0)
                values.Add(v);
        }
        foreach (var op in body.ArithmeticOps)
            if (op.Kind == "float-const" && double.IsFinite(op.FloatConstant) && op.FloatConstant != 0)
                values.Add(op.FloatConstant);
        return [.. values];
    }

    static bool HasReciprocal(double[] values, double constant)
    {
        if (constant == 0 || !double.IsFinite(constant)) return false;
        double recip = 1.0 / constant;
        foreach (double v in values)
        {
            if (NearFloat(v, recip))
                return true;
        }
        return false;
    }

    static bool NearFloat(double a, double b) =>
        a == 0 || b == 0
            ? a == 0 && b == 0
            : Math.Abs(a - b) <= Math.Max(Math.Abs(a), Math.Abs(b)) * 0.0001;

    static bool MatchesConst(ArithmeticOp a, ArithmeticOp b) =>
        a.Kind == b.Kind && a.Family == b.Family &&
        (a.Kind == "float-const" ? NearFloat(a.FloatConstant, b.FloatConstant) : a.IntConstant == b.IntConstant);

    static bool IsNonTrivialConst(ArithmeticOp op) => op.Kind switch
    {
        "float-const" => double.IsFinite(op.FloatConstant) && op.FloatConstant != 0 && Math.Abs(Math.Abs(op.FloatConstant) - 1.0) > 0.0001,
        "int-const" => Math.Abs(op.IntConstant) >= 2 && Math.Abs(op.IntConstant) <= 0x0fffffff,
        _ => false
    };

    static (ArithmeticOp Original, ArithmeticOp Candidate)[] MatchOps(
        ArithmeticOp[] original,
        ArithmeticOp[] candidate)
    {
        List<(ArithmeticOp, ArithmeticOp)> matched = [];
        HashSet<int> usedOrig = [];
        HashSet<int> usedCand = [];

        // Pass 1: field-field exact unique pair match.
        for (int i = 0; i < original.Length; i++)
        {
            var o = original[i];
            if (o.Kind != "field-field") continue;
            if (original.Count(x => x.Kind == "field-field" && x.Family == o.Family && x.OperandKey == o.OperandKey) != 1)
                continue;
            var candIdx = Enumerable.Range(0, candidate.Length)
                .Where(j => candidate[j].Kind == "field-field" && candidate[j].Family == o.Family && candidate[j].OperandKey == o.OperandKey)
                .ToArray();
            if (candIdx is [int j])
            {
                usedOrig.Add(i);
                usedCand.Add(j);
                matched.Add((o, candidate[j]));
            }
        }

        // Pass 2: tracked operandKey + constant exact unique match.
        for (int i = 0; i < original.Length; i++)
        {
            if (usedOrig.Contains(i)) continue;
            var o = original[i];
            if (o.Kind == "field-field" || o.OperandKey.Length == 0) continue;
            if (original.Count(x => x.OperandKey == o.OperandKey && MatchesConst(o, x)) != 1)
                continue;
            var candIdx = Enumerable.Range(0, candidate.Length)
                .Where(j => !usedCand.Contains(j) && candidate[j].OperandKey == o.OperandKey && MatchesConst(o, candidate[j]))
                .ToArray();
            if (candIdx is [int j])
            {
                usedOrig.Add(i);
                usedCand.Add(j);
                matched.Add((o, candidate[j]));
            }
        }

        // Pass 3: unique non-trivial constant match (handles untracked expressions like `call() + 0.5f` or spilled regs).
        for (int i = 0; i < original.Length; i++)
        {
            if (usedOrig.Contains(i)) continue;
            var o = original[i];
            if (!IsNonTrivialConst(o)) continue;
            if (original.Count(x => MatchesConst(o, x)) != 1)
                continue;
            var candIdx = Enumerable.Range(0, candidate.Length)
                .Where(j => MatchesConst(o, candidate[j]))
                .ToArray();
            if (candIdx is [int j] && !usedCand.Contains(j))
            {
                var c = candidate[j];
                if (o.OperandKey.Length != 0 && c.OperandKey.Length != 0 && o.OperandKey != c.OperandKey)
                    continue;
                usedOrig.Add(i);
                usedCand.Add(j);
                matched.Add((o, c));
            }
        }

        return [.. matched];
    }

    static bool IsCmov(Mnemonic m) => m is
        Mnemonic.Cmova or Mnemonic.Cmovae or Mnemonic.Cmovb or Mnemonic.Cmovbe or
        Mnemonic.Cmove or Mnemonic.Cmovg or Mnemonic.Cmovge or Mnemonic.Cmovl or
        Mnemonic.Cmovle or Mnemonic.Cmovne or Mnemonic.Cmovno or Mnemonic.Cmovnp or
        Mnemonic.Cmovns or Mnemonic.Cmovo or Mnemonic.Cmovp or Mnemonic.Cmovs;

    static string OpSymbol(string op) => op switch
    {
        "add" => "+",
        "sub" => "-",
        "mul" => "*",
        "div" => "/",
        _ => op
    };

    static string FormatOp(ArithmeticOp op, string sym) => op.Kind == "field-field"
        ? op.OperandKey.Replace("|", $" {sym} ", StringComparison.Ordinal)
        : op.OperandKey.Length != 0
            ? $"{op.OperandKey} {sym} {op.ConstantText}"
            : $"value {sym} {op.ConstantText}";

    static string FormatFloat(double d) =>
        d.ToString("G9", CultureInfo.InvariantCulture) + "f";
}

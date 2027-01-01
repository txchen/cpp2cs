using Iced.Intel;

namespace Cpp2Cs;

static class ScalarMathParity
{
    static double Value(ScalarOperation op) => op.Width == 4 ? BitConverter.UInt32BitsToSingle((uint)op.Bits) : BitConverter.UInt64BitsToDouble(op.Bits);

    public static bool Equivalent(ScalarOperation a, ScalarOperation b)
    {
        if (a.Operand != b.Operand || a.Width != b.Width) return false;
        if (a.RightOperand != null || b.RightOperand != null) return a.Operator == b.Operator && a.RightOperand == b.RightOperand;
        if (a.Operator == b.Operator) return a.Bits == b.Bits;
        double x = Value(a), y = Value(b);
        if (!double.IsFinite(x) || !double.IsFinite(y) || x == 0 || y == 0) return false;
        if ((a.Operator, b.Operator) is ("add", "sub") or ("sub", "add")) return x == -y;
        if (a.Operator == "mul" && b.Operator == "div") return Equivalent(b, a);
        return a.Operator == "div" && b.Operator == "mul" && (a.Width == 4 ? 1f / (float)x : 1d / x) == y;
    }

    public static IEnumerable<Finding> MissingScale(MethodContract native, MethodContract cil, CilBody body, ulong imageBase, IAbiLowering abi)
    {
        if (!native.CompleteExtent || native.OpaqueHandler || !cil.CompleteExtent || cil.OpaqueHandler ||
            !native.ArithmeticOps.Any(o => o.Kind == "float-const" && o.Operator == "mul")) yield break;

        foreach (var source in native.Calls.Where(c => c.Result?.Type == "System.Single" && c.Candidates.Length == 1))
        {
            string name = CallSite.Signature(source.Candidates[0]);
            if (native.Calls.Count(c => c.Candidates is [var n] && CallSite.Signature(n) == name) != 1 ||
                cil.Calls.Where(c => c.Candidates is [var n] && n == name).ToArray() is not [var peer]) continue;
            var block = native.Blocks.FirstOrDefault(b => b.Instructions.Any(i => i.IP == source.Site));
            if (block == null) continue;
            var ops = block.Instructions.SkipWhile(i => i.IP != source.Site).Skip(1);
            if (native.Predicates.FirstOrDefault(p => p.Site == block.Instructions[^1].IP && p.IsNullTrap) is { } trap &&
                native.Blocks.FirstOrDefault(b => b.Start == (trap.Condition == Mnemonic.Je ? trap.Fallthrough : trap.Taken)) is { } live &&
                native.Blocks.Count(b => b.Edges.Any(e => e.Target == live.Start)) == 1)
                ops = ops.Concat(live.Instructions);
            var sequence = ops.Take(16).TakeWhile(i => i.FlowControl is not (FlowControl.Call or FlowControl.Return)).ToArray();
            if (sequence.Length == 16 || ops.Skip(sequence.Length).FirstOrDefault() is not { IP: > 0 } sink) continue;
            var xmm = sequence.Where(i => i.Op0Kind == OpKind.Register && i.Op0Register.IsXMM()).ToArray();
            var scale = xmm.LastOrDefault(i => i.Mnemonic == Mnemonic.Mulss && i.Op0Register == Register.XMM0 && i.IsIPRelativeMemoryOperand);
            if (scale.IP == 0 || native.ArithmeticOps.FirstOrDefault(o => o.Site == scale.IP && o.Kind == "float-const") is not { } factor ||
                !float.IsNormal((float)factor.FloatConstant) || Math.Abs(factor.FloatConstant) == 1) continue;
            var after = body.Instructions.SkipWhile(i => (ulong)i.Offset != peer.Site).Skip(1).Take(4).ToArray();
            string? destination = null;
            if (sink.FlowControl == FlowControl.Return && native.Returns.Length == 1 && native.Returns.Any(r => r.Site == sink.IP && r.Type == "System.Single") &&
                xmm.Last().IP == scale.IP && xmm.All(i => i.Op0Register != Register.XMM0 || i.Mnemonic is Mnemonic.Divss or Mnemonic.Addss or Mnemonic.Subss or Mnemonic.Mulss) &&
                after is [{ Op.Name: "add" or "sub" } combine, { Op.Name: "ret" }, ..] &&
                xmm.Count(i => i.Op0Register == Register.XMM0 && i.Mnemonic == (combine.Op.Name == "add" ? Mnemonic.Addss : Mnemonic.Subss)) == 1 &&
                cil.Flow.Length == 1 && !cil.Operations.Any(o => o.Operator is "mul" or "div") &&
                native.Calls.Count(c => c.Result?.Type == "System.Single") == 2 &&
                native.Calls.Where(c => c.Result?.Type == "System.Single").All(c => c.Candidates is [var n] && cil.Calls.Any(p => p.Candidates.Contains(CallSite.Signature(n)))))
                destination = "return";
            var argument = abi.Parameter(1, 1, 0, true, 0).Register;
            if (xmm is [var first, { Mnemonic: Mnemonic.Mulss, Op0Register: Register.XMM0 } product, ..] && first.IP == scale.IP &&
                (argument == Register.XMM0 ? xmm.Length == 2 :
                    xmm is [_, _, { Mnemonic: Mnemonic.Movaps, Op1Register: Register.XMM0 } move] && move.Op0Register == argument) &&
                native.Fields.FirstOrDefault(f => f.Site == product.IP && !f.IsWrite && f.Type == "System.Single") is { } field &&
                native.Calls.FirstOrDefault(c => c.Site == sink.IP) is { Candidates: [var target], Arguments: [{ Role: "receiver" }, { Type: "System.Single", Position: 1 }] } &&
                native.Calls.Count(c => c.Candidates.Contains(target)) == 1 &&
                after is [{ Op.Name: "ldarg.0" }, { Op.Name: "ldfld" } load, { Op.Name: "mul" }, var use] &&
                cil.Fields.Any(f => f.Site == (ulong)load.Offset && f.Receiver == field.Receiver && f.DeclaringType == field.DeclaringType && f.Field == field.Field && f.Type == field.Type) &&
                cil.Calls.Where(c => c.Candidates.Contains(CallSite.Signature(target))).ToArray() is [var consumer] && consumer.Site == (ulong)use.Offset &&
                cil.Flow.Any(b => b.Sites.Contains(peer.Site) && b.Sites.Contains(consumer.Site)))
                destination = CallSite.Signature(target);
            if (destination == null) continue;
            string expected = $"{name} to {destination}: multiply by {factor.ConstantText}";
            yield return new("ARITHMETIC_OP_MISMATCH", "HIGH", $"0x{scale.IP - imageBase:X8}", expected, "scale absent",
                Reports.Fingerprint(new[] { native.Key, "ARITHMETIC_OP_MISMATCH", expected }), false);
        }
    }

    public static IEnumerable<Finding> Compare(MethodContract original, MethodContract candidate, ulong imageBase)
    {
        if (!original.CompleteExtent || !candidate.CompleteExtent || original.OpaqueHandler || candidate.OpaqueHandler || original.Flow.Sum(b => b.Sites.Length) > 120 || candidate.Flow.Sum(b => b.Sites.Length) > 80 || candidate.Operations.Any(op => op.Operator is "neg" or "rem" or "rem.un")) yield break;
        var nativeCalls = original.Calls.SelectMany(c => c.Candidates).Select(CallSite.Signature).ToHashSet();
        if (candidate.Calls.Any(c => c.Candidates is not [var target] || !nativeCalls.Contains(target) || target.Contains("::op_Division(", StringComparison.Ordinal))) yield break;
        if (candidate.Operations.Any(op => op.Operator is "add" or "sub" or "mul" or "div" && !candidate.ScalarOperations.Any(s => s.Site == op.Site))) yield break;
        static string? Path(MethodContract body, ulong site) => body.Flow.Any(b => b.Start == body.Entry && b.Sites.Contains(site)) ? "entry" : TruthArms.At(body, site) is { } arm ? $"{arm.Predicate}:{arm.Value}" : null;
        var available = candidate.ScalarOperations.ToList();
        List<ScalarOperation> unmatched = [];
        foreach (var op in original.ScalarOperations)
        {
            string? path = Path(original, op.Site);
            if (path == null || available.Any(peer => Path(candidate, peer.Site) == null)) continue;
            int match = available.FindIndex(peer => Path(candidate, peer.Site) == path && Equivalent(op, peer));
            if (match < 0) unmatched.Add(op);
            else available.RemoveAt(match);
        }
        foreach (var op in unmatched)
        {
            string? code = op.Operator switch
            {
                "div" when !available.Any(peer => peer.Operator == "div" && op.Operand == peer.Operand) => "DIV_OP_MISSING",
                "add" or "sub" when original.ScalarOperations.All(p => p.Operator == op.Operator) && candidate.ScalarOperations.Length != 0 && candidate.ScalarOperations.All(p => p.Operator == (op.Operator == "add" ? "sub" : "add")) => "ARITH_SIGN_MISMATCH",
                _ => null
            };
            if (code == null) continue;
            string expected = $"{op.Operator}({op.Operand}, {op.RightOperand ?? $"0x{op.Bits:X}"})";
            yield return new(code, "HIGH", $"0x{op.Site - imageBase:X8}", expected, "no equivalent operation", Reports.Fingerprint(new[] { original.Key, code, expected }), false);
        }
    }
}

using Iced.Intel;

namespace Cpp2Cs;

static class NumericTestParity
{
    // Bits in order: less, equal, greater, unordered.
    internal static int FloatOutcomes(Mnemonic branch) => branch switch
    {
        Mnemonic.Ja => 4, Mnemonic.Jae => 6, Mnemonic.Jb => 9, Mnemonic.Jbe => 11,
        Mnemonic.Je => 10, Mnemonic.Jne => 5, Mnemonic.Jp => 8, Mnemonic.Jnp => 7,
        Mnemonic.Jg => 5, Mnemonic.Jle => 10, Mnemonic.Jge or Mnemonic.Jno or Mnemonic.Jns => 15,
        _ => 0
    };

    internal static string? Operand(FrameValue? value) => value switch
    {
        { Kind: "parameter" } => value.Text,
        { Kind: "scalar field", Origin.Length: > 0 } => value.Origin,
        { Kind: "scalar" } => $"#{value.Bits:X}",
        { Kind: "zero vector" } => "#0",
        _ => null
    };

    internal static Finding[] Compare(MethodContract native, MethodContract cil, ulong imageBase)
    {
        if (!native.CompleteExtent || !cil.CompleteExtent || native.OpaqueHandler || cil.OpaqueHandler) return [];
        Finding Difference(ulong site, string before, string after, string code = "NUMERIC_CMP_OP_MISMATCH") =>
            new(code, "HIGH", $"0x{site - imageBase:X8}", before, after,
                Reports.Fingerprint(new[] { native.Key, code, before, after }), false);

        if (native.MaskTests is [var mask])
        {
            string a = $"and({mask.Left},{mask.Right})", b = $"and({mask.Right},{mask.Left})";
            bool changed = mask.Outcomes == 0
                ? cil.Returns is [{ Type: "System.Boolean", Value: { } result }] &&
                  (result == $"cgt({a},0)" || result == $"cgt({b},0)")
                : native.Predicates.Length == 1 && cil.Predicates.Length == 1 &&
                  cil.MaskTests is [var peer] && (peer.Left == a || peer.Left == b) &&
                  AlignedOutcomes(native, cil, mask, peer, 7) == (mask.Outcomes == 6 ? 2 : 5);
            if (changed) return [Difference(mask.Site, $"{a} != 0", $"{a} > 0 (signed)", "TEST_BITAND_VS_CMP_MISMATCH")];
        }

        if (native.Predicates.Length == 1 && cil.Predicates.Length == 1 &&
            native.FloatBranches is [var test] && cil.FloatBranches is [var other] &&
            test.Left != test.Right && !native.FieldTests.Any(t => t.Site == test.Site && t.Constant != null))
        {
            if (test.Left == other.Right && test.Right == other.Left)
                other = other with { Left = other.Right, Right = other.Left, Outcomes = FieldGuardParity.Reverse(other.Outcomes) };
            if (test.Left == other.Left && test.Right == other.Right &&
                AlignedOutcomes(native, cil, test, other, 15) is int outcomes && outcomes != test.Outcomes)
                return [Difference(test.Site, $"{test.Left}, {test.Right}: outcome mask {test.Outcomes}", $"outcome mask {outcomes}")];
        }

        if (native.ScalarOperations is [{ Operator: "Min" or "Max", RightOperand: { } right } op] &&
            native.Blocks is [{ Instructions: [.., var select, { FlowControl: FlowControl.Return }] }] &&
            select.IP == op.Site && select.Op0Register == Register.XMM0 && op.Operand != right &&
            cil.Calls is [{ Candidates: [var name], Arguments: [var first, var second] } call] &&
            name == $"UnityEngine.CoreModule.dll!UnityEngine.Mathf::{op.Operator}(System.Single,System.Single)->System.Single" &&
            cil.Returns is [{ Type: "System.Single", SourceCall: { } source }] && source == call.Site &&
            Operand(first.Value) == right && Operand(second.Value) == op.Operand)
            return [Difference(op.Site, $"{op.Operator}({op.Operand}, {right})", $"{op.Operator}({right}, {op.Operand})")];
        return [];
    }

    static int? AlignedOutcomes(MethodContract native, MethodContract cil, NumericTest test, NumericTest peer, int all)
    {
        var a = native.Predicates[0];
        var b = cil.Predicates[0];
        if (a.Site != test.Site || b.Site != peer.Site) return null;
        string? taken = FieldGuardParity.Exit(native, a.Taken), other = FieldGuardParity.Exit(native, a.Fallthrough);
        if (taken == null || other == null || taken == other) return null;
        string? yes = FieldGuardParity.Exit(cil, b.Taken), no = FieldGuardParity.Exit(cil, b.Fallthrough);
        if (yes == taken && no == other) return peer.Outcomes;
        return yes == other && no == taken ? peer.Outcomes ^ all : null;
    }
}

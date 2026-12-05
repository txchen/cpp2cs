using System.Globalization;
using System.Text;
using Iced.Intel;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class IntegerGraph
{
    public static string? Proof(PhysicalMethod trace, ulong entry, IMethodSymbol method)
    {
        var ops = trace.Instructions;
        if (!trace.Complete || trace.Handler || ops.Length is 0 or > 128 || ops[0].IP != entry || method.ReturnType.SpecialType != SpecialType.System_Int32 || method.Parameters.Any(p => p.Type.SpecialType != SpecialType.System_Int32 || p.RefKind != RefKind.None)) return null;
        Register[] args = [Register.ECX, Register.EDX, Register.R8D, Register.R9D];
        Register[] registers = [Register.EAX, .. args, Register.R10D, Register.R11D];
        var targets = ops.Where(i => i.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch).Select(i => i.NearBranchTarget).ToHashSet();
        if (!targets.IsSubsetOf(ops.Select(i => i.IP))) return null;
        var source = new StringBuilder("{ unchecked {");
        foreach (var reg in registers)
        {
            int position = Array.IndexOf(args, reg) - (method.IsStatic ? 0 : 1);
            string init = (uint)position < method.Parameters.Length ? " = @" + method.Parameters[position].Name : "";
            source.Append($"int {reg}{init};");
        }
        string? left = null, right = null;
        for (int n = 0; n < ops.Length; n++)
        {
            var op = ops[n];
            if (targets.Contains(op.IP)) { source.Append($"L{op.IP:X}: "); left = right = null; }
            if (op.Code == Code.Retnq) { source.Append("return EAX;"); continue; }
            if (op.FlowControl == FlowControl.UnconditionalBranch) { source.Append($"goto L{op.NearBranchTarget:X};"); continue; }
            if (n + 1 == ops.Length || op.NextIP != ops[n + 1].IP) return null;
            if (op.FlowControl == FlowControl.ConditionalBranch)
            {
                string? condition = op.Mnemonic switch { Mnemonic.Je => "==", Mnemonic.Jne => "!=", Mnemonic.Jg or Mnemonic.Ja => ">", Mnemonic.Jge or Mnemonic.Jae => ">=", Mnemonic.Jl or Mnemonic.Jb => "<", Mnemonic.Jle or Mnemonic.Jbe => "<=", _ => null };
                if (condition == null || left == null || right == null) return null;
                string cast = op.Mnemonic is Mnemonic.Ja or Mnemonic.Jae or Mnemonic.Jb or Mnemonic.Jbe ? "(uint)" : "";
                source.Append($"if ({cast}({left}) {condition} {cast}({right})) goto L{op.NearBranchTarget:X};");
                left = right = null;
                continue;
            }
            left = right = null;
            if (op.OpCount != 2 || op.Op0Kind != OpKind.Register || !registers.Contains(op.Op0Register)) return null;
            string? value = op.Op1Kind switch { OpKind.Immediate8to32 or OpKind.Immediate32 => unchecked((int)op.GetImmediate(1)).ToString(CultureInfo.InvariantCulture), OpKind.Register when registers.Contains(op.Op1Register) => op.Op1Register.ToString(), _ => null };
            if (value == null) return null;
            if (op.Mnemonic == Mnemonic.Cmp) { left = op.Op0Register.ToString(); right = value; continue; }
            if (op.Mnemonic == Mnemonic.Test) { left = $"({op.Op0Register} & {value})"; right = "0"; continue; }
            if (op.Mnemonic == Mnemonic.Xor && op.Op1Register == op.Op0Register) { source.Append($"{op.Op0Register} = 0;"); continue; }
            string? assign = op.Mnemonic switch { Mnemonic.Mov => "=", Mnemonic.Add => "+=", Mnemonic.Sub => "-=", Mnemonic.And => "&=", Mnemonic.Or => "|=", Mnemonic.Xor => "^=", _ => null };
            if (assign == null) return null;
            source.Append($"{op.Op0Register} {assign} {value};");
        }
        return source.Append("} }").ToString();
    }
}

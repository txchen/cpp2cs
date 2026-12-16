using Iced.Intel;
using Microsoft.CodeAnalysis;
using System.Globalization;

namespace Cpp2Cs;

static class IntegerBody
{
    internal static Dictionary<Register, string> ParameterRegisters(IMethodSymbol method, IAbiLowering abi)
    {
        Dictionary<Register, string> parameters = [];
        var cursor = new AbiCursor(abi);
        if (!method.IsStatic) cursor.Next(ParamClass.Integer);
        foreach (var parameter in method.Parameters)
        {
            if (parameter.RefKind != RefKind.None || parameter.Type.SpecialType != SpecialType.System_Int32) break;
            var register = cursor.Next(ParamClass.Integer).Location.Register;
            if (register == Register.None) break;
            parameters.Add(register.GetFullRegister32(), "@" + parameter.Name);
        }
        return parameters;
    }

    public static string? Prove(PhysicalMethod trace, ulong entry, IMethodSymbol method, IAbiLowering abi, bool comparison = false)
    {
        if (!trace.Complete || trace.Handler || method.ReturnType.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_Boolean) || method.Parameters.Any(p => p.RefKind != RefKind.None || p.Type.SpecialType != SpecialType.System_Int32)) return null;
        var instructions = trace.Instructions;
        int branches = instructions.Count(i => i.FlowControl == FlowControl.ConditionalBranch);
        int branchLimit = method.ReturnType.SpecialType == SpecialType.System_Boolean ? 4 : 2;
        if (instructions.Length == 0 || branches > (comparison ? 5 : branchLimit) || instructions.Length > (comparison ? 48 : branches <= 2 && branches != 0 ? 18 : 24)) return null;
        var code = instructions.ToDictionary(i => i.IP);
        HashSet<ulong> covered = [];
        var initial = ParameterRegisters(method, abi);
        if (instructions is [var lea, var ret] && lea.Code == Code.Lea_r32_m && lea.Op0Register == Register.EAX &&
            lea.IP == entry && lea.NextIP == ret.IP && TypedReturn.IsReturn(ret) && lea.SegmentPrefix == Register.None &&
            method.ReturnType.SpecialType == SpecialType.System_Int32 && method.RefKind == RefKind.None && !method.IsGenericMethod)
        {
            // Only the low 32 bits of the address contribute to EAX.
            List<string> terms = [];
            if (lea.MemoryBase != Register.None)
            {
                if (!initial.TryGetValue(lea.MemoryBase.GetFullRegister32(), out var value)) return null;
                terms.Add(value);
            }
            if (lea.MemoryIndex != Register.None)
            {
                if (!initial.TryGetValue(lea.MemoryIndex.GetFullRegister32(), out var index)) return null;
                terms.Add(lea.MemoryIndexScale == 1 ? index : $"{index} * {lea.MemoryIndexScale}");
            }
            if (terms.Count == 0) return null;
            int offset = unchecked((int)lea.MemoryDisplacement64);
            string sum = string.Join(" + ", terms);
            if (offset == int.MinValue) sum += " + int.MinValue";
            else if (offset > 0) sum += " + " + offset.ToString(CultureInfo.InvariantCulture);
            else if (offset < 0) sum += " - " + (-offset).ToString(CultureInfo.InvariantCulture);
            return " { return unchecked(" + sum + "); }";
        }
        string? Condition(Mnemonic mnemonic, (string Left, string Right) pair)
        {
            string? operation = mnemonic switch { Mnemonic.Je or Mnemonic.Sete => "==", Mnemonic.Jne or Mnemonic.Setne => "!=", Mnemonic.Jl or Mnemonic.Setl or Mnemonic.Jb or Mnemonic.Setb => "<", Mnemonic.Jle or Mnemonic.Setle or Mnemonic.Jbe or Mnemonic.Setbe => "<=", Mnemonic.Jg or Mnemonic.Setg or Mnemonic.Ja or Mnemonic.Seta => ">", Mnemonic.Jge or Mnemonic.Setge or Mnemonic.Jae or Mnemonic.Setae => ">=", _ => null };
            string cast = mnemonic is Mnemonic.Jb or Mnemonic.Jbe or Mnemonic.Ja or Mnemonic.Jae or Mnemonic.Setb or Mnemonic.Setbe or Mnemonic.Seta or Mnemonic.Setae ? "(uint)" : "";
            return operation == null ? null : $"{cast}({pair.Left}) {operation} {cast}({pair.Right})";
        }
        string? Path(ulong ip, Dictionary<Register, string> state, HashSet<ulong> visited, (string Left, string Right)? compare)
        {
            while (visited.Add(ip) && code.TryGetValue(ip, out var op))
            {
                covered.Add(ip);
                if (op.Code == Code.Retnq)
                {
                    var value = state.GetValueOrDefault(Register.EAX);
                    return value == null || method.ReturnType.SpecialType != SpecialType.System_Boolean ? value : $"((byte)({value}) != 0)";
                }
                if (op.FlowControl == FlowControl.UnconditionalBranch) { ip = op.NearBranchTarget; continue; }
                if (op.FlowControl == FlowControl.ConditionalBranch && compare is { } pair)
                {
                    string? condition = Condition(op.Mnemonic, pair);
                    if (condition == null) return null;
                    var yes = Path(op.NearBranchTarget, new(state), new(visited), compare);
                    var no = Path(op.NextIP, new(state), new(visited), compare);
                    return yes == null || no == null ? null : $"({condition} ? {yes} : {no})";
                }
                if (op.Op0Register == Register.AL && op.OpCount == 1 && compare is { } flags && Condition(op.Mnemonic, flags) is string conditionText && method.ReturnType.SpecialType == SpecialType.System_Boolean && code.TryGetValue(op.NextIP, out var exit) && exit.Code == Code.Retnq)
                {
                    covered.Add(exit.IP);
                    return conditionText;
                }
                if (op.Op0Kind != OpKind.Register || !op.Op0Register.IsGPR32() ||
                    !abi.VolatileRegisters.Contains(op.Op0Register.GetFullRegister())) return null;
                var register = op.Op0Register;
                string? left = state.GetValueOrDefault(register);
                string? right = op.Op1Kind switch { OpKind.Register => state.GetValueOrDefault(op.Op1Register), OpKind.Immediate32 => unchecked((int)op.Immediate32).ToString(CultureInfo.InvariantCulture), OpKind.Immediate8to32 => op.Immediate8to32.ToString(CultureInfo.InvariantCulture), _ => null };
                if (op.Mnemonic == Mnemonic.Xor && op.Op1Register == register) { state[register] = "0"; compare = null; }
                else if (right == null) return null;
                else if (op.Mnemonic == Mnemonic.Mov) state[register] = right;
                else if (left == null || left.Length + right.Length > 4096) return null;
                else if (op.Mnemonic == Mnemonic.Cmp) compare = (left, right);
                else if (op.Mnemonic == Mnemonic.Test && op.Op1Register == register) compare = (left, "0");
                else
                {
                    string? operation = op.Mnemonic switch { Mnemonic.Add => "+", Mnemonic.Sub => "-", Mnemonic.And => "&", Mnemonic.Or => "|", Mnemonic.Xor => "^", _ => null };
                    if (operation == null) return null;
                    state[register] = $"({left} {operation} {right})";
                    compare = null;
                }
                ip = op.NextIP;
            }
            return null;
        }
        var expression = Path(entry, initial, [], null);
        if (expression == null || covered.Count != instructions.Length) return null;
        return " { return unchecked(" + expression + "); }";
    }
}

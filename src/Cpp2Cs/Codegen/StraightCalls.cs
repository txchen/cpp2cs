using System.Globalization;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class StraightCalls
{
    public static string? Prove(MethodContract contract, IMethodSymbol owner, Func<string, IMethodSymbol?> resolve)
    {
        if (owner.MethodKind != MethodKind.Ordinary || contract.Calls.Length == 0 || contract.Unknowns.Any(u => u.Reason != "return value") || TypedReturn.Sequence(contract) is not { } ops || ops.Length > 24 || ops is not [.., { Code: Code.Retnq }]) return null;
        Dictionary<string, (string Source, ITypeSymbol Type)> results = [];
        List<string> statements = [];
        var sites = contract.Calls.ToDictionary(c => c.Site);
        int stack = 0;
        string? result = null;
        bool Volatile(Register register) => register.GetFullRegister() is Register.RAX or Register.RCX or Register.RDX or Register.R8 or Register.R9 or Register.R10 or Register.R11 or Register.ZMM0 or Register.ZMM1 or Register.ZMM2 or Register.ZMM3 or Register.ZMM4 or Register.ZMM5;
        string? Expression(FrameValue value, ITypeSymbol type)
        {
            if (results.TryGetValue(value.Origin, out var local) && SymbolEqualityComparer.Default.Equals(type, local.Type)) return local.Source;
            if (value.Origin == "this" && !owner.IsStatic && SymbolEqualityComparer.Default.Equals(type, owner.ContainingType)) return "this";
            string origin = value.Kind == "parameter" ? value.Text : value.Origin;
            if (origin.StartsWith("arg", StringComparison.Ordinal) && int.TryParse(origin.AsSpan(3), out int pos) && (uint)pos < owner.Parameters.Length && owner.Parameters[pos].RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(owner.Parameters[pos].Type, type)) return Declarations.Id(owner.Parameters[pos].Name);
            return value.Kind switch
            {
                "integer" when type.SpecialType == SpecialType.System_Int32 => unchecked((int)value.Bits).ToString(CultureInfo.InvariantCulture),
                "integer" when type.SpecialType == SpecialType.System_Boolean && value.Bits < 2 => value.Bits == 0 ? "false" : "true",
                "usage" when type.SpecialType == SpecialType.System_String && contract.Usages.Any(u => u.Usage.Kind == 5 && (ulong)u.Usage.Index == value.Bits && u.Usage.Value == value.Text) => SymbolDisplay.FormatLiteral(value.Text, true),
                "scalar" when type.SpecialType == SpecialType.System_Single && value.Text.EndsWith('f') || type.SpecialType == SpecialType.System_Double && value.Text.EndsWith('d') => value.Text,
                _ => null
            };
        }
        foreach (var op in ops[..^1])
        {
            if (op.SegmentPrefix != Register.None) return null;
            if (op.Op0Register == Register.RSP && op.Mnemonic is Mnemonic.Add or Mnemonic.Sub && op.Op1Kind is OpKind.Immediate8to64 or OpKind.Immediate32to64)
            {
                long size = unchecked((long)op.GetImmediate(1));
                if (size < 40 || size > 4096 || size % 16 != 8) return null;
                if (op.Mnemonic == Mnemonic.Sub && stack == 0) stack = (int)size;
                else if (op.Mnemonic == Mnemonic.Add && size == stack) stack = 0;
                else return null;
                continue;
            }
            if (sites.TryGetValue(op.IP, out var call))
            {
                if (stack == 0 || op.FlowControl != FlowControl.Call || call.Candidates is not [string signature] || call.Result is not { Indirect: false } || resolve(signature) is not { } method || method.IsGenericMethod || method.MethodKind != MethodKind.Ordinary || method.RefKind != RefKind.None || method.Parameters.Any(p => p.RefKind != RefKind.None) || method.IsVirtual && !method.IsSealed) return null;
                int shift = method.IsStatic ? 0 : 1;
                if (call.Arguments.Length != shift + method.Parameters.Length) return null;
                string? receiver = method.IsStatic ? Declarations.Type(method.ContainingType) : call.Arguments[0].Value is { } target ? Expression(target, method.ContainingType) : null;
                if (receiver == null) return null;
                List<string> args = [];
                for (int i = 0; i < method.Parameters.Length; i++)
                {
                    if (call.Arguments[i + shift].Value is not { } value || Expression(value, method.Parameters[i].Type) is not string expression) return null;
                    args.Add("(" + Declarations.Type(method.Parameters[i].Type) + ")(" + expression + ")");
                }
                string invocation = receiver + "." + Declarations.Id(method.Name) + "(" + string.Join(", ", args) + ")";
                if (method.ReturnsVoid) { statements.Add(invocation + ";"); result = null; }
                else
                {
                    string name = "_call" + results.Count;
                    if (owner.Parameters.Any(p => p.Name == name)) return null;
                    results.Add($"result:{op.IP:X}", (name, method.ReturnType));
                    statements.Add("var " + name + " = " + invocation + ";");
                    result = SymbolEqualityComparer.Default.Equals(method.ReturnType, owner.ReturnType) ? name : null;
                }
                continue;
            }
            if (op.Op0Register.GetFullRegister() is Register.RAX or Register.ZMM0) result = null;
            if (op.Op0Kind != OpKind.Register || !Volatile(op.Op0Register)) return null;
            if (op.Mnemonic == Mnemonic.Mov && (op.Op1Kind == OpKind.Register && Volatile(op.Op1Register) || op.Op1Kind is OpKind.Immediate32 or OpKind.Immediate64)) continue;
            if (op.Mnemonic == Mnemonic.Xor && op.Op0Register == op.Op1Register) continue;
            if (op.IsIPRelativeMemoryOperand && (contract.Literals.Any(l => l.Site == op.IP) || contract.Usages.Any(u => u.Site == op.IP))) continue;
            return null;
        }
        if (stack != 0 || !owner.ReturnsVoid && result == null) return null;
        if (!owner.ReturnsVoid) statements.Add("return " + result + ";");
        return " { " + string.Join(' ', statements) + " }";
    }
}

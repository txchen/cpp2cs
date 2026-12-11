using System.Globalization;
using Iced.Intel;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

record ConstructorBody(string Initializer, string Body)
{
    public static ConstructorBody? Prove(MethodContract contract, IMethodSymbol method, Metadata catalog, RuntimeTypes runtime)
    {
        if (method.MethodKind != MethodKind.Constructor || contract.OpaqueHandler || !contract.CompleteExtent || contract.Unknowns.Length != 0 || contract.Blocks is not [var block] || block.Instructions is not [.., { Code: Code.Retnq }] || contract.Calls is not [var call] || call.Candidates is not [var signature] || call.Arguments is not [{ Role: "receiver", Value.Origin: "this" }, ..]) return null;
        var targets = Enumerable.Range(0, catalog.Methods.Length).Where(i => catalog.Methods[i].Name == ".ctor" && runtime.Method(i) == signature).Take(2).ToArray();
        if (targets is not [int target]) return null;
        string owner = runtime.Name(catalog.Methods[target].Owner);
        var format = SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None);
        string? Name(ITypeSymbol? type) => type?.ToDisplayString(format).Replace("global::", "", StringComparison.Ordinal);
        string? chain = owner == Name(method.ContainingType) ? "this" : owner == Name(method.ContainingType.BaseType) ? "base" : null;
        if (chain == null || chain == "this" && DeclarationJoin.Matches(method, runtime.Signature(target))) return null;
        List<string> arguments = [];
        foreach (var argument in call.Arguments.Skip(1))
        {
            string origin = argument.Value?.Origin ?? "";
            string text = argument.Value?.Text ?? "";
            string parameter = origin.StartsWith("arg", StringComparison.Ordinal) ? origin : text;
            if (parameter.StartsWith("arg", StringComparison.Ordinal) && int.TryParse(parameter.AsSpan(3), out int index) && (uint)index < method.Parameters.Length && Name(method.Parameters[index].Type) == argument.Type && method.Parameters[index].RefKind == RefKind.None) arguments.Add("@" + method.Parameters[index].Name);
            else if (argument.Value is { Kind: "integer" } value && argument.Type == "System.Int32") arguments.Add(unchecked((int)value.Bits).ToString(CultureInfo.InvariantCulture));
            else if (argument.Value is { Kind: "integer", Bits: <= 1 } flag && argument.Type == "System.Boolean") arguments.Add(flag.Bits == 0 ? "false" : "true");
            else return null;
        }
        long stack = 0;
        Stack<(Register Register, long Depth)> saved = [];
        static bool Nonvolatile(Register r) => r is Register.RBX or Register.RBP or Register.RSI or Register.RDI or Register.R12 or Register.R13 or Register.R14 or Register.R15;
        List<string> statements = [];
        foreach (var op in block.Instructions)
        {
            if (op.Code == Code.Retnq || op.IP == call.Site && op.FlowControl == FlowControl.Call) continue;
            if (op.Mnemonic == Mnemonic.Push && op.Op0Kind == OpKind.Register && Nonvolatile(op.Op0Register)) { stack += 8; saved.Push((op.Op0Register, stack)); continue; }
            if (op.Mnemonic == Mnemonic.Pop && saved.TryPeek(out var entry) && entry == (op.Op0Register, stack)) { stack -= 8; saved.Pop(); continue; }
            if (op.Mnemonic == Mnemonic.Mov && op.Op1Register == Register.RCX && saved.Any(s => s.Register == op.Op0Register) && op.IP < call.Site) continue;
            if (op.Op0Register == Register.RSP && op.Op1Kind == OpKind.Immediate8to64 && op.Mnemonic is Mnemonic.Sub or Mnemonic.Add)
            {
                long delta = op.Immediate8to64;
                if (delta <= 0 || delta > 120) return null;
                stack += op.Mnemonic == Mnemonic.Sub ? delta : -delta;
                if (stack < 0) return null;
                continue;
            }
            if (op.IP < call.Site && op.Op0Kind == OpKind.Register && op.Op0Register is Register.EDX or Register.R8D or Register.R9D && op.Mnemonic == Mnemonic.Mov && op.Op1Kind is OpKind.Immediate32 or OpKind.Register) continue;
            if (op.IP > call.Site && op.Mnemonic == Mnemonic.Mov && op.Op0Kind == OpKind.Memory && contract.Fields.Where(f => f.Site == op.IP).Take(2).ToArray() is [{ Coalesced: false, Receiver: "this", Value: not null } field] && method.ContainingType.GetMembers(field.Field).OfType<IFieldSymbol>().SingleOrDefault() is { IsStatic: false } storage && Name(storage.Type) == field.Type)
                statements.Add("this.@" + storage.Name + " = " + field.Value + ";");
            else return null;
        }
        return stack != 0 || saved.Count != 0 ? null : new(" : " + chain + "(" + string.Join(", ", arguments) + ")", " { " + string.Join(' ', statements) + " }");
    }
}

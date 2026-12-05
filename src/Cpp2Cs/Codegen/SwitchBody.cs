using Iced.Intel;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class SwitchBody
{
    public static string? Proof(PhysicalMethod trace, ulong entry, IMethodSymbol method)
    {
        if (!trace.Complete || trace.Handler || trace.Tables is not [var table] || table.Targets.Length > 256 || method.ReturnType.SpecialType != SpecialType.System_Int32) return null;
        var code = trace.Instructions.ToDictionary(i => i.IP);
        if (!code.TryGetValue(entry, out var index) || index.Op0Kind != OpKind.Register || index.Op0Register.GetSize() != 4) return null;
        Register source;
        if (index.Mnemonic == Mnemonic.Mov && index.Op1Kind == OpKind.Register) source = index.Op1Register;
        else if (index.Mnemonic is Mnemonic.Add or Mnemonic.Sub && index.Op1Kind is OpKind.Immediate8to32 or OpKind.Immediate32) source = index.Op0Register;
        else return null;
        Register[] registers = [Register.ECX, Register.EDX, Register.R8D, Register.R9D];
        int parameter = Array.IndexOf(registers, source) - (method.IsStatic ? 0 : 1);
        if ((uint)parameter >= method.Parameters.Length || method.Parameters.Take(parameter + 1).Any(p => p.RefKind != RefKind.None || p.Type.SpecialType != SpecialType.System_Int32)) return null;
        if (!code.TryGetValue(index.NextIP, out var cmp) || cmp.Mnemonic != Mnemonic.Cmp || cmp.Op0Register != index.Op0Register || !code.TryGetValue(cmp.NextIP, out var branch) || branch.Mnemonic != Mnemonic.Ja) return null;
        if (!code.TryGetValue(branch.NextIP, out var address) || address.Mnemonic != Mnemonic.Lea || !code.TryGetValue(address.NextIP, out var load) || load.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movsxd) || !code.TryGetValue(load.NextIP, out var add) || add.Mnemonic != Mnemonic.Add || !code.TryGetValue(add.NextIP, out var jump) || jump.IP != table.Site) return null;
        HashSet<ulong> covered = [entry, cmp.IP, branch.IP, address.IP, load.IP, add.IP, jump.IP];
        Dictionary<ulong, int> results = [];
        foreach (var target in table.Targets.Append(table.Default).Distinct())
        {
            if (!code.TryGetValue(target, out var value) || value.Code != Code.Mov_r32_imm32 || value.Op0Register != Register.EAX || !code.TryGetValue(value.NextIP, out var ret) || ret.Code != Code.Retnq) return null;
            results[target] = unchecked((int)value.Immediate32);
            covered.Add(target); covered.Add(ret.IP);
        }
        if (covered.Count != code.Count) return null;
        string cases = string.Concat(table.Targets.Select((target, n) => $"case {unchecked((int)(table.Low + n))}: return {results[target]}; "));
        return $"{{ switch (@{method.Parameters[parameter].Name}) {{ {cases}default: return {results[table.Default]}; }} }}";
    }
}

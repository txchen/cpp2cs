using Iced.Intel;

namespace Cpp2Cs;

static class RedundantGuard
{
    public static bool Matches(MethodContract native, FieldAccess read)
    {
        if (read.Receiver != "this" || native.GuardedTraps.Length == 0) return false;
        string origin = "this." + read.Field;
        if (native.GuardedTraps.Where(g => g.Guard.Origin == origin).ToArray() is not [{ Guard: var guard, Block: var block }] ||
            !guard.Unity || block != guard.NonNullTarget || guard.NullTarget == block ||
            native.Fields.Where(f => f.Receiver == "this" && f.Field == read.Field).OrderBy(f => f.Site).ToArray() is not [var first, var second] ||
            first != read || second.Access != OpAccess.Read || second.Type != first.Type || second.DeclaringType != first.DeclaringType ||
            native.Calls.Where(c => c.Arguments.Any(a => a.Value?.Origin == origin)).ToArray() is not [{ Candidates: [var name] } call] ||
            !CallSite.Signature(name).EndsWith("!UnityEngine.Object::op_Inequality(UnityEngine.Object,UnityEngine.Object)->System.Boolean", StringComparison.Ordinal)) return false;

        var blocks = native.Blocks.ToDictionary(b => b.Start);
        if (!blocks.TryGetValue(block, out var trap) || trap.Instructions is not [{ Mnemonic: Mnemonic.Cmp } cmp, { Mnemonic: Mnemonic.Je } je] ||
            cmp.IP != second.Site || je.NextIP != guard.NullTarget || trap.Edges.Length != 2 ||
            !trap.Edges.Any(e => e.Kind == "otherwise" && e.Target == guard.NullTarget) ||
            !blocks.TryGetValue(guard.NullTarget, out var join)) return false;
        var test = native.Blocks.FirstOrDefault(b => b.Instructions.LastOrDefault().IP == guard.Site);
        if (test?.Instructions is not [.., { Code: Code.Mov_r64_rm64, Op0Register: Register.RCX } move, { Code: Code.Call_rel32_64 } invoke,
            { Code: Code.Mov_r64_rm64, MemoryBase: Register.RSP } restore, { Code: Code.Test_rm8_r8, Op0Register: Register.AL, Op1Register: Register.AL },
            { Mnemonic: Mnemonic.Je }] || invoke.IP != call.Site || move.Op1Register != restore.Op0Register ||
            !test.Edges.Any(e => e.Target == guard.NonNullTarget) || !test.Edges.Any(e => e.Target == guard.NullTarget)) return false;
        var saved = restore.Op0Register;
        if (saved is not (Register.RBX or Register.RDI or Register.RSI or Register.R12 or Register.R13 or Register.R14 or Register.R15)) return false;
        var load = native.Blocks.FirstOrDefault(b => b.Instructions.Any(i => i.IP == read.Site));
        if (load == null || load.Instructions.Single(i => i.IP == read.Site) is not { Code: Code.Mov_r64_rm64 } field ||
            field.Op0Register != saved || field.MemoryBase != cmp.MemoryBase || field.MemoryDisplacement64 != cmp.MemoryDisplacement64 ||
            field.MemoryIndex != Register.None || cmp.MemoryIndex != Register.None) return false;

        // The saved reference must reach only the comparison. Class initialization can split the load from the call.
        var info = new InstructionInfoFactory();
        HashSet<ulong> seen = [];
        bool OnlyGuard(BasicBlock b)
        {
            if (!seen.Add(b.Start)) return b == test;
            foreach (var i in b.Instructions)
            {
                if (b == load && i.IP <= read.Site) continue;
                if (i.IP == move.IP) return true;
                if (i.FlowControl == FlowControl.Call && native.Calls.Any(c => c.Site == i.IP && c.RuntimeHelper == "helper il2cpp_runtime_class_init(UnityEngine.Object)")) continue;
                if (i.Mnemonic is not (Mnemonic.Test or Mnemonic.Cmp or Mnemonic.Je or Mnemonic.Jne or Mnemonic.Xor) ||
                    info.GetInfo(i).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == saved)) return false;
            }
            return b.Edges.Length > 0 && b.Edges.All(e => blocks.TryGetValue(e.Target, out var next) && OnlyGuard(next));
        }
        if (!OnlyGuard(load)) return false;
        // The common continuation discards both the Boolean result and the flags before use.
        bool receiverReplaced = false;
        foreach (var i in join.Instructions)
        {
            if (i.Code == Code.Call_rel32_64) return receiverReplaced && native.Calls.Any(c => c.Site == i.IP && c.Candidates.Length == 1);
            if (i.Mnemonic != Mnemonic.Mov) return false;
            foreach (var r in info.GetInfo(i).GetUsedRegisters())
            {
                if (r.Register.GetFullRegister() == Register.RAX) return false;
                if (r.Register.GetFullRegister() != Register.RCX) continue;
                if (r.Access != OpAccess.Write || r.Register != Register.RCX) return false;
                receiverReplaced = true;
            }
        }
        return false;
    }
}

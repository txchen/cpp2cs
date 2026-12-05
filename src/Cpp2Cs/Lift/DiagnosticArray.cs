using Iced.Intel;

namespace Cpp2Cs;

record DiagnosticReload(ulong First, ulong Reload, ulong Sink, string Text);

static class DiagnosticArray
{
    public static DiagnosticReload[] Read(Instruction[] code, SlotUse[] slots, CallSite[] calls, ulong? allocate, ulong? assignable)
    {
        if (allocate == null || assignable == null) return [];
        var ordered = code.OrderBy(i => i.IP).ToArray();
        var usages = slots.ToLookup(u => u.Site);
        var branches = ordered.Where(i => i.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch).ToLookup(i => i.NearBranchTarget);
        List<DiagnosticReload> found = [];
        foreach (var sink in calls.Where(c => c.Candidates is ["UnityEngine.CoreModule.dll!UnityEngine.Debug::LogFormat(System.String,System.Object[])->System.Void"]))
        {
            int last = Array.FindIndex(ordered, i => i.IP == sink.Site);
            if (last < 17) continue;
            var s = ordered[(last - 17)..(last + 1)];
            if (s.SkipLast(1).Where((i, n) => i.NextIP != s[n + 1].IP).Any() || s.Skip(1).Any(i => branches[i.IP].Any(b => b.IP != s[6].IP))) continue;
            bool Load(int n, Register dest, int kind) => s[n].Code == Code.Mov_r64_rm64 && s[n].Op0Register == dest && s[n].IsIPRelativeMemoryOperand && usages[s[n].IP].ToArray() is [var use] && use.Usage.Kind == kind;
            bool Copy(int n, Register dest, Register src) => s[n].Mnemonic == Mnemonic.Mov && s[n].Op0Register == dest && s[n].Op1Register == src;
            bool Memory(int n, Register dest, Register src, ulong offset) => s[n].Code == Code.Mov_r64_rm64 && s[n].Op0Register == dest && s[n].Op1Kind == OpKind.Memory && s[n].MemoryBase == src && s[n].MemoryIndex == Register.None && s[n].MemoryDisplacement64 == offset && s[n].SegmentPrefix == Register.None;
            bool Test(int n, Register r) => s[n].Mnemonic == Mnemonic.Test && s[n].Op0Register == r && s[n].Op1Register == r;
            if (!Load(0, Register.RCX, 1) || usages[s[0].IP].Single().Usage.Value != "System.Object" || s[1].Code != Code.Mov_r32_imm32 || s[1].Op0Register != Register.EDX || s[1].Immediate32 != 1 || s[2].FlowControl != FlowControl.Call || s[2].NearBranchTarget != allocate || !Copy(3, Register.RBX, Register.RAX)) continue;
            if (!Load(4, Register.RSI, 5) || !Test(5, Register.RSI) || s[6].Mnemonic != Mnemonic.Je || s[6].NearBranchTarget != s[13].IP || !Memory(7, Register.RCX, Register.RBX, 0) || !Memory(8, Register.RCX, Register.RCX, 0x40) || !Memory(9, Register.RDX, Register.RSI, 0) || s[10].FlowControl != FlowControl.Call || s[10].NearBranchTarget != assignable) continue;
            if (!Test(11, Register.AL) || s[12].Mnemonic != Mnemonic.Je || !ordered.Any(i => i.IP == s[12].NearBranchTarget && i.Mnemonic == Mnemonic.Ud2) || !Load(13, Register.RSI, 5) || usages[s[13].IP].Single().Usage != usages[s[4].IP].Single().Usage) continue;
            if (s[14].Code != Code.Mov_rm64_r64 || s[14].Op0Kind != OpKind.Memory || s[14].MemoryBase != Register.RBX || s[14].MemoryIndex != Register.None || s[14].SegmentPrefix != Register.None || s[14].MemoryDisplacement64 != 0x20 || s[14].Op1Register != Register.RSI || !Copy(15, Register.RDX, Register.RBX) || !Load(16, Register.RCX, 5) || s[17].FlowControl != FlowControl.Call) continue;
            found.Add(new(s[4].IP, s[13].IP, sink.Site, usages[s[4].IP].Single().Usage.Value));
        }
        return [.. found];
    }
}

using Iced.Intel;

namespace Cpp2Cs;

static class VectorLanes
{
    public static string? Read(ReadOnlySpan<Instruction> afterGetter)
    {
        var info = new InstructionInfoFactory();
        HashSet<Register> addresses = [Register.RAX];
        HashSet<Register> pairs = [];
        string? axis = null;
        Register lane = Register.None;
        foreach (var i in afterGetter)
        {
            if (i.FlowControl == FlowControl.Return) return pairs.Count == 0 && lane == Register.XMM0.GetFullRegister() ? axis : null;
            if (i.FlowControl != FlowControl.Next) return null;
            var access = info.GetInfo(i).GetUsedRegisters().ToArray();
            var destination = i.Op0Register.GetFullRegister();
            bool copy = i.Code is Code.Mov_r64_rm64 or Code.Mov_rm64_r64 && i.Op1Kind == OpKind.Register && addresses.Contains(i.Op1Register);
            bool shuffle = i.Mnemonic == Mnemonic.Shufps && pairs.Contains(destination) && i.Op1Register == i.Op0Register && i.Immediate8 == 0x55;
            bool load = i.Op1Kind == OpKind.Memory && addresses.Contains(i.MemoryBase) && i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None;
            foreach (var r in access)
            {
                var family = r.Register.GetFullRegister();
                if (r.Access is OpAccess.Write or OpAccess.CondWrite) continue;
                if (pairs.Contains(family) && !shuffle || addresses.Contains(family) && !load && !(copy && i.Op0Kind == OpKind.Register)) return null;
            }
            foreach (var r in access.Where(r => r.Access is not (OpAccess.Read or OpAccess.CondRead)))
            {
                if (lane == r.Register.GetFullRegister()) return null;
                addresses.Remove(r.Register.GetFullRegister());
                pairs.Remove(r.Register.GetFullRegister());
            }
            if (copy) addresses.Add(destination);
            string? next = null;
            if (load)
            {
                if (i.Mnemonic == Mnemonic.Movsd && i.MemoryDisplacement64 == 0) pairs.Add(destination);
                else if (i.Mnemonic == Mnemonic.Movss && i.MemoryDisplacement64 is 0 or 4 or 8) next = i.MemoryDisplacement64 switch { 0 => "x", 4 => "y", _ => "z" };
                else return null;
            }
            if (shuffle) next = "y";
            if (next != null && axis != null && axis != next) return null;
            if (next != null) { axis = next; lane = destination; }
        }
        return null;
    }
}

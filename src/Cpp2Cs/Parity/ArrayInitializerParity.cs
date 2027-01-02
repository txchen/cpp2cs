using Iced.Intel;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static class ArrayInitializerParity
{
    static bool Intact(MethodContract native, CallSite call, BoundArgument arg, ulong allocation, ArrayElement[] stores)
    {
        if (arg.Position is < 0 or >= 4 || CallEvidence.Prefix(native, call.Site) is not { } prefix) return false;
        var abi = new Win64();
        var info = new InstructionInfoFactory();
        var blocks = native.Blocks.ToDictionary(b => b.Start);
        var live = prefix.Select(b => b.Start).ToHashSet();
        Dictionary<ulong, (HashSet<Register> Aliases, int Count)> inputs = new() { [native.Entry] = ([], -1) };
        foreach (var block in prefix)
        {
            if (!blocks.TryGetValue(block.Start, out var code) || !inputs.TryGetValue(block.Start, out var input)) return false;
            HashSet<Register> aliases = [.. input.Aliases];
            int count = input.Count;
            foreach (var op in code.Instructions)
            {
                if (op.IP == call.Site)
                    return count == stores.Length && aliases.Contains(abi.Argument(arg.Position, false).Register);
                if (op.IP == allocation)
                {
                    aliases.Add(Register.RAX);
                    count = 0;
                    continue;
                }
                if (count < 0) continue;
                if (op.FlowControl == FlowControl.Call)
                {
                    for (int k = 0; k < 4; k++) if (aliases.Contains(abi.Argument(k, false).Register)) return false;
                    aliases.ExceptWith(abi.VolatileRegisters);
                    continue;
                }
                if (op.FlowControl == FlowControl.IndirectCall) return false;
                bool copy = op.Mnemonic == Mnemonic.Mov && op.Op0Kind == OpKind.Register && op.Op0Register.IsGPR64() && op.Op1Kind == OpKind.Register && aliases.Contains(op.Op1Register);
                bool test = op.Mnemonic == Mnemonic.Test && op.Op0Kind == OpKind.Register && op.Op0Register == op.Op1Register;
                bool access = (op.Op0Kind == OpKind.Memory || op.Op1Kind == OpKind.Memory) && aliases.Contains(op.MemoryBase) && op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None;
                bool store = count < stores.Length && op.IP == stores[count].Site;
                if (store)
                {
                    if (!access || op.Code != Code.Mov_rm64_r64 || op.MemoryDisplacement64 != 32UL + 8UL * (ulong)count ||
                        aliases.Contains(op.Op1Register)) return false;
                    count++;
                }
                bool header = access && (op.Code == Code.Mov_r64_rm64 && op.MemoryDisplacement64 == 0 ||
                    op.Mnemonic == Mnemonic.Cmp && op.MemoryDisplacement64 == 24);
                foreach (var r in info.GetInfo(op).GetUsedRegisters())
                {
                    var full = r.Register.GetFullRegister();
                    if (!aliases.Contains(full)) continue;
                    if (r.Access == OpAccess.Write && r.Register.IsGPR64()) aliases.Remove(full);
                    else if (r.Access != OpAccess.Read || !(copy || test || header || store)) return false;
                }
                if (copy) aliases.Add(op.Op0Register);
            }
            foreach (var edge in block.Edges.Where(e => live.Contains(e.Target)))
            {
                if (!inputs.TryAdd(edge.Target, (aliases, count)) &&
                    (inputs[edge.Target].Count != count || !inputs[edge.Target].Aliases.SetEquals(aliases))) return false;
            }
        }
        return false;
    }

    internal static Finding? Compare(MethodContract native, CallSite call, BoundArgument arg,
        MethodContract cil, CallSite peer, BoundArgument other, string label, ulong imageBase, Action<string>? compared)
    {
        if (arg.Value is not { Kind: "receiver", Text: "System.Object[]", ArrayLength: >= 2 } value ||
            other.Value is not { Kind: "object array" } array ||
            native.Calls.Where(c => c.IsRuntimeHelper && value.Origin == $"new:{c.Site:X}").ToArray() is not [var create] ||
            CallEvidence.Prefix(cil, peer.Site) is not [.., var block] || !block.Sites.Contains(array.Bits)) return null;
        var left = native.Initializers.Where(e => e.Allocation == create.Site).OrderBy(e => e.Index).ToArray();
        var right = cil.Initializers.Where(e => e.Allocation == array.Bits).OrderBy(e => e.Site).ToArray();
        if (left.Length != value.ArrayLength || left.Length != right.Length || !Intact(native, call, arg, create.Site, left)) return null;
        List<(int Index, string Before, string After)> changes = [];
        HashSet<string> seen = [];
        for (int i = 0; i < left.Length; i++)
        {
            if (left[i].Index != i || right[i].Index != i || !block.Sites.Contains(right[i].Site) ||
                right[i].Site <= array.Bits || right[i].Site >= peer.Site ||
                Path(native, left[i].Value, ordered: true) is not string a || !seen.Add(a) ||
                Path(cil, right[i].Value, ordered: true) is not string b) return null;
            if (a != b) changes.Add((i, a, b));
        }
        const string code = "CALL_ORIGIN_SWAP";
        compared?.Invoke(code);
        if (changes is not [var x, var y] || x.Before != y.After || x.After != y.Before) return null;
        return Difference(native, imageBase, call.Site, code,
            $"{label} elements {x.Index}, {y.Index}: ({x.Before}, {y.Before})", $"({x.After}, {y.After})");
    }
}

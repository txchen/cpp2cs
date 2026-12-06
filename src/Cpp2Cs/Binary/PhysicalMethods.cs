using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

record TableDispatch(ulong Site, ulong[] Targets, long Low, ulong Default);
record PhysicalMethod(Instruction[] Instructions, RuntimeFunction[] Fragments, bool Complete, bool Handler)
{
    public IReadOnlyDictionary<ulong, ulong> TailTargets { get; init; } = new Dictionary<ulong, ulong>();
    public TableDispatch[] Tables { get; init; } = [];
}

static class PhysicalMethods
{
    static TableDispatch? SwitchTargets(IBinaryImage image, Instruction jump, SortedDictionary<ulong, Instruction> decoded, out ulong first)
    {
        first = 0;
        if (jump.Mnemonic != Mnemonic.Jmp || jump.Op0Kind != OpKind.Register) return null;
        var ops = decoded.Values.Where(i => i.IP < jump.IP).TakeLast(16).ToArray();
        int begin = ops.Length;
        ulong next = jump.IP;
        while (begin > 0 && ops[begin-1].NextIP == next && ops[begin-1].FlowControl is FlowControl.Next or FlowControl.ConditionalBranch)
            next = ops[--begin].IP;
        ops = ops[begin..];
        var info = new InstructionInfoFactory();
        int Writer(Register register,int before)
        {
            for (int n = before-1; n >= 0; n--)
                if (info.GetInfo(ops[n]).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == register.GetFullRegister() && r.Access is not (OpAccess.Read or OpAccess.CondRead))) return n;
            return -1;
        }
        int addAt = Writer(jump.Op0Register,ops.Length);
        if (addAt < 1) return null;
        var add = ops[addAt];
        if (add.Code is not (Code.Add_rm64_r64 or Code.Add_r64_rm64) || add.Op0Register != jump.Op0Register || add.Op1Kind != OpKind.Register) return null;
        int loadAt = Writer(jump.Op0Register,addAt);
        if (loadAt < 0 || ops.Length-loadAt > 6) return null;
        var load = ops[loadAt];
        if (load.Code is not (Code.Mov_r32_rm32 or Code.Movsxd_r64_rm32) || load.Op1Kind != OpKind.Memory || load.Op0Register.GetFullRegister() != jump.Op0Register
            || load.MemoryIndex == Register.None || load.MemoryIndexScale != 4 || load.MemoryBase != add.Op1Register || load.MemoryBase == load.MemoryIndex
            || load.MemoryBase == jump.Op0Register || load.SegmentPrefix != Register.None) return null;
        int baseAt = Writer(load.MemoryBase,loadAt);
        if (baseAt < 0 || Writer(load.MemoryBase,addAt) != baseAt) return null;
        var address = ops[baseAt];
        if (address.Mnemonic != Mnemonic.Lea || address.Op0Register != load.MemoryBase || !address.IsIPRelativeMemoryOperand || address.IPRelativeMemoryAddress != image.Base) return null;
        int guardAt = Array.FindLastIndex(ops,loadAt,i => i.FlowControl == FlowControl.ConditionalBranch);
        if (guardAt < 1 || ops[guardAt].Mnemonic != Mnemonic.Ja || loadAt-guardAt > 12) return null;
        int compareAt = guardAt-1;
        while (compareAt >= 0 && ops[compareAt].RflagsModified == 0) compareAt--;
        if (compareAt < 0) return null;
        var compare = ops[compareAt];
        if (compare.Mnemonic != Mnemonic.Cmp || compare.Op0Kind != OpKind.Register || compare.Op0Register.GetFullRegister() != load.MemoryIndex
            || compare.Op1Kind is not (OpKind.Immediate8to32 or OpKind.Immediate32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)) return null;
        int normAt = Writer(load.MemoryIndex,compareAt);
        if (Writer(load.MemoryIndex,loadAt) != normAt) return null;
        long low = 0;
        int proof = Math.Min(baseAt,compareAt);
        if (normAt >= 0)
        {
            var norm = ops[normAt];
            if (norm.Op0Kind != OpKind.Register || norm.Op0Register != compare.Op0Register || norm.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movzx or Mnemonic.Lea or Mnemonic.Sub or Mnemonic.Add or Mnemonic.And)) return null;
            if (norm.Mnemonic is Mnemonic.Sub or Mnemonic.Add)
            {
                if (norm.Op1Kind is not (OpKind.Immediate8to32 or OpKind.Immediate32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)) return null;
                low = (norm.Mnemonic == Mnemonic.Sub ? 1L : -1L) * (int)norm.GetImmediate(1);
            }
            else if (norm.Mnemonic == Mnemonic.Lea && norm.MemoryIndex == Register.None) low = -(long)(int)norm.MemoryDisplacement64;
            proof = Math.Min(proof,normAt);
        }
        else if (compare.Op0Register.GetSize() != 8) return null;
        if (ops.Skip(proof).Count(i => i.FlowControl != FlowControl.Next) != 1) return null;
        first = ops[proof].IP;
        ulong highest = compare.GetImmediate(1);
        if (highest >= 65536) return null;
        var targets = new ulong[highest+1];
        try
        {
            var rows = image.Read(image.Base + load.MemoryDisplacement64,targets.Length*4,SectionCharacteristics.MemRead,true);
            for (int n = 0; n < targets.Length; n++)
            {
                uint rva = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(rows[(4*n)..]);
                if (load.Code == Code.Movsxd_r64_rm32 && rva > int.MaxValue) return null;
                targets[n] = image.Base + rva;
            }
        }
        catch (InvalidDataException) { return null; }
        return new(jump.IP,targets,low,ops[guardAt].NearBranchTarget);
    }
    static ulong TailTarget(IBinaryImage image, ulong entry, Instruction jump, SortedDictionary<ulong, Instruction> decoded)
    {
        if (jump.Code != Code.Jmp_rm64 || jump.SegmentPrefix != Register.None) return 0;
        ulong next = entry;
        var first = decoded[entry];
        bool frame = first is { Code: Code.Sub_rm64_imm8, Op0Register: Register.RSP, Immediate8: >= 40 and < 128 } && first.Immediate8 % 16 == 8;
        if (frame)
        {
            next = first.NextIP;
            if (decoded.TryGetValue(next, out var call) && call.Code == Code.Call_rel32_64) next = call.NextIP;
        }
        ulong address;
        bool pointer;
        if (jump.Op0Kind == OpKind.Register)
        {
            if (!decoded.TryGetValue(next, out var load) || load.Code is not (Code.Lea_r64_m or Code.Mov_r64_rm64) ||
                !load.IsIPRelativeMemoryOperand || load.SegmentPrefix != Register.None || load.Op0Register != jump.Op0Register ||
                load.Op0Register is not (Register.RAX or Register.R10 or Register.R11)) return 0;
            next = load.NextIP;
            pointer = load.Code == Code.Mov_r64_rm64;
            address = load.IPRelativeMemoryAddress;
        }
        else
        {
            if (!jump.IsIPRelativeMemoryOperand) return 0;
            address = jump.IPRelativeMemoryAddress;
            pointer = true;
        }
        if (frame)
        {
            if (!decoded.TryGetValue(next, out var pop) || pop is not { Code: Code.Add_rm64_imm8, Op0Register: Register.RSP } || pop.Immediate8 != first.Immediate8) return 0;
            next = pop.NextIP;
        }
        if (next != jump.IP) return 0;
        if (!pointer) return address;
        try { return System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(image.Read(address, 8, SectionCharacteristics.MemRead, true)); }
        catch (InvalidDataException) { return 0; }
    }

    public static PhysicalMethod Trace(IBinaryImage image, ulong entry, ulong[] sortedEntries) => Trace(image, entry, sortedEntries, true);

    static PhysicalMethod Trace(IBinaryImage image, ulong entry, ulong[] sortedEntries, bool allowSwitch)
    {
        HashSet<ulong> branchTargets = [entry];
        List<(ulong First, ulong Jump)> guards = [];
        List<TableDispatch> tables = [];
        Dictionary<ulong, ulong> tails = [];
        HashSet<ulong> callEnds = [];
        HashSet<ulong> traps = [];
        var regionAtEntry = image.Region(entry);
        var owning = regionAtEntry.Owner;
        int index = Array.BinarySearch(sortedEntries, entry);
        if (index < 0)
            throw new InvalidDataException("Unknown method entry.");
        ulong next = index + 1 < sortedEntries.Length ? sortedEntries[index + 1] : ulong.MaxValue;
        if (owning == null)
            next = Math.Min(next, regionAtEntry.End);
        ulong End(ulong ip)
        {
            var region = image.Region(ip);
            if (region.Owner != owning)
                return 0;
            if (owning != null)
                return region.End;
            if (ip < entry || ip >= next)
                return 0;
            return Math.Min(region.End, next);
        }
        INativeDisassembler disassembler = new Amd64();
        SortedDictionary<ulong, Instruction> decoded = [];
        HashSet<ulong> bytes = [];
        Stack<ulong> work = [];
        work.Push(entry);
        bool complete = true;
        void Branch(ulong target, bool jump)
        {
            branchTargets.Add(target);
            if (target != entry && Array.BinarySearch(sortedEntries, target) >= 0)
            {
                if (!jump)
                    complete = false;
                return;
            }
            if (End(target) == 0)
            {
                complete = false;
                return;
            }
            work.Push(target);
        }
        while (work.TryPop(out ulong ip))
        {
            if (decoded.ContainsKey(ip))
                continue;
            ulong end = End(ip);
            if (end <= ip || ip != entry && Array.BinarySearch(sortedEntries, ip) >= 0)
            {
                complete = false;
                continue;
            }
            int n = (int)Math.Min(15, end - ip);
            ReadOnlySpan<byte> code = [];
            while (n > 0)
            {
                try
                {
                    code = image.Read(ip, n, SectionCharacteristics.MemExecute);
                    break;
                }
                catch (InvalidDataException) { n--; }
            }
            if (n == 0)
            {
                complete = false;
                continue;
            }
            var instruction = disassembler.Decode(code, ip);
            if (instruction.IsInvalid || Enumerable.Range(0, instruction.Length).Any(i => bytes.Contains(ip + (uint)i) || i != 0 && Array.BinarySearch(sortedEntries, ip + (uint)i) >= 0))
            {
                complete = false;
                continue;
            }
            for (int i = 0; i < instruction.Length; i++)
                bytes.Add(ip + (uint)i);
            decoded.Add(ip, instruction);
            switch (instruction.FlowControl)
            {
                case FlowControl.Return:
                    if (instruction.Code is not (Code.Retnq or Code.Retnq_imm16))
                        complete = false;
                    break;
                case FlowControl.UnconditionalBranch:
                    Branch(instruction.NearBranchTarget, true);
                    break;
                case FlowControl.ConditionalBranch:
                    Branch(instruction.NearBranchTarget, false);
                    work.Push(instruction.NextIP);
                    break;
                case FlowControl.Call:
                    callEnds.Add(instruction.NextIP);
                    work.Push(instruction.NextIP);
                    break;
                case FlowControl.Interrupt when instruction.Code == Code.Int3:
                case FlowControl.Exception when instruction.Code == Code.Ud2:
                    traps.Add(ip);
                    break;
                case FlowControl.Next:
                case FlowControl.IndirectCall:
                    work.Push(instruction.NextIP);
                    break;
                case FlowControl.IndirectBranch:
                    ulong first = 0;
                    var table = allowSwitch ? SwitchTargets(image,instruction,decoded,out first) : null;
                    var targets = table?.Targets ?? [];
                    if (table != null)
                    {
                        guards.Add((first, ip));
                        tables.Add(table);
                    }
                    if (targets.Length == 0)
                    {
                        ulong destination = TailTarget(image, entry, instruction, decoded);
                        if (destination != 0 && destination != entry && Array.BinarySearch(sortedEntries, destination) >= 0)
                            tails.Add(ip, destination);
                        else complete = false;
                    }
                    foreach (ulong target in targets)
                        Branch(target, false);
                    break;
                default:
                    complete = false;
                    break;
            }
        }
        if (traps.Any(ip => !callEnds.Contains(ip) || branchTargets.Contains(ip))) complete = false;
        if (guards.Any(g => branchTargets.Any(t => t > g.First && t <= g.Jump)))
            return Trace(image, entry, sortedEntries, false);
        List<RuntimeFunction> leaf = [];
        if (owning == null)
            foreach (var i in decoded.Values)
            {
                uint begin = checked((uint)(i.IP - image.Base)), end = checked((uint)(i.NextIP - image.Base));
                if (leaf.Count != 0 && leaf[^1].End == begin)
                    leaf[^1] = leaf[^1] with
                    {
                        End = end
                    };
                else
                    leaf.Add(new(begin, end, 0));
            }
        return new(decoded.Values.ToArray(), owning?.Fragments ?? leaf.ToArray(), complete, owning?.HasHandler ?? false) { TailTargets = tails, Tables = tables.Where(t => t.Targets.All(decoded.ContainsKey) && decoded.ContainsKey(t.Default)).ToArray() };
    }
}

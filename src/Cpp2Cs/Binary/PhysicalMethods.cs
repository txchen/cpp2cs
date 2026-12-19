using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

record TableDispatch(ulong Site, ulong[] Targets, long Low, ulong Default)
{
    public ulong? LoadSite { get; init; }
}
record PhysicalMethod(Instruction[] Instructions, RuntimeFunction[] Fragments, bool Complete, bool Handler)
{
    public IReadOnlyDictionary<ulong, ulong> TailTargets { get; init; } = new Dictionary<ulong, ulong>();
    public TableDispatch[] Tables { get; init; } = [];
}

static class PhysicalMethods
{
    static TableDispatch? SwitchTargets(IBinaryImage image, ulong entry, Instruction jump, SortedDictionary<ulong, Instruction> decoded, out ulong first, List<(ulong LeaIp, Register Reg, ulong JumpIp)> hoistedBases)
    {
        first = 0;
        if (jump.Mnemonic != Mnemonic.Jmp || jump.Op0Kind != OpKind.Register) return null;
        var ops = decoded.Values.Where(i => i.IP < jump.IP).TakeLast(32).ToArray();
        int begin = ops.Length;
        ulong next = jump.IP;
        while (begin > 0 && ops[begin - 1].NextIP == next && ops[begin - 1].FlowControl is FlowControl.Next or FlowControl.ConditionalBranch)
            next = ops[--begin].IP;
        ops = ops[begin..];
        var info = new InstructionInfoFactory();
        int Writer(Register register, int before)
        {
            for (int n = before - 1; n >= 0; n--)
                if (info.GetInfo(ops[n]).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == register.GetFullRegister() && r.Access is not (OpAccess.Read or OpAccess.CondRead))) return n;
            return -1;
        }
        List<(ulong LeaIp, Register Reg, ulong JumpIp)> pendingHoisted = [];
        bool ResolveBaseAddress(Register reg, int beforeLoad, int beforeAdd, out int localAt, out ulong baseAddress)
        {
            baseAddress = 0;
            localAt = Writer(reg, beforeLoad);
            if (localAt >= 0)
            {
                if (Writer(reg, beforeAdd) != localAt) return false;
                var address = ops[localAt];
                if (address.Mnemonic != Mnemonic.Lea || address.Op0Register != reg || !address.IsIPRelativeMemoryOperand) return false;
                baseAddress = address.IPRelativeMemoryAddress;
                return true;
            }
            if (Writer(reg, beforeAdd) >= 0) return false;
            ulong cur = entry;
            ulong leaIp = 0;
            for (int step = 0; step < 32 && decoded.TryGetValue(cur, out var ins); step++)
            {
                if (ins.Mnemonic == Mnemonic.Lea && ins.Op0Register == reg && ins.IsIPRelativeMemoryOperand && ins.IPRelativeMemoryAddress == image.Base)
                {
                    leaIp = ins.IP;
                    break;
                }
                if (ins.FlowControl != FlowControl.Next) break;
                cur = ins.NextIP;
            }
            if (leaIp == 0) return false;
            pendingHoisted.Add((leaIp, reg.GetFullRegister(), jump.IP));
            baseAddress = image.Base;
            return true;
        }
        static bool IsTableLoad(Instruction ins, Register dstReg, Register baseReg) =>
            ins.Code is Code.Mov_r32_rm32 or Code.Movsxd_r64_rm32 &&
            ins.Op1Kind == OpKind.Memory &&
            ins.Op0Register.GetFullRegister() == dstReg.GetFullRegister() &&
            ins.MemoryIndex != Register.None &&
            ins.MemoryIndexScale == 4 &&
            ins.MemoryBase == baseReg &&
            ins.MemoryBase != ins.MemoryIndex &&
            ins.SegmentPrefix == Register.None;

        int addAt = Writer(jump.Op0Register, ops.Length);
        if (addAt < 1) return null;
        var add = ops[addAt];
        if (add.Code is not (Code.Add_rm64_r64 or Code.Add_r64_rm64) || add.Op0Register != jump.Op0Register || add.Op1Kind != OpKind.Register) return null;
        Register offReg = add.Op0Register, baseReg = add.Op1Register;
        int loadAt = Writer(offReg, addAt);
        if (loadAt < 0 || !IsTableLoad(ops[loadAt], offReg, baseReg))
        {
            offReg = add.Op1Register;
            baseReg = add.Op0Register;
            loadAt = Writer(offReg, addAt);
            if (loadAt < 0 || !IsTableLoad(ops[loadAt], offReg, baseReg)) return null;
        }
        if (ops.Length - loadAt > 8 || baseReg == offReg) return null;
        var load = ops[loadAt];
        if (!ResolveBaseAddress(baseReg, loadAt, addAt, out int baseAt, out ulong baseAddr)) return null;
        int guardAt = Array.FindLastIndex(ops, loadAt, i => i.FlowControl == FlowControl.ConditionalBranch);
        if (guardAt < 1 || ops[guardAt].Mnemonic is not (Mnemonic.Ja or Mnemonic.Jae) || loadAt - guardAt > 20) return null;

        Register curIdxReg = load.MemoryIndex;
        int idxUseAt = loadAt;
        Instruction? indexLoad = null;
        ulong indexBaseAddr = 0;
        int indexBaseAt = -1;
        ulong maxAllowed = 2047;
        for (int step = 0; step < 4; step++)
        {
            int w = Writer(curIdxReg, idxUseAt);
            if (w <= guardAt) break;
            var ins = ops[w];
            if (ins.Code == Code.Cdqe && curIdxReg == Register.RAX)
            {
                idxUseAt = w;
                continue;
            }
            if (ins.Op0Kind == OpKind.Register && ins.Op0Register.GetFullRegister() == curIdxReg &&
                ins.Op0Register.GetSize() >= 4 &&
                ins.Op1Kind == OpKind.Register &&
                ins.Op1Register is not (Register.AH or Register.BH or Register.CH or Register.DH))
            {
                if (ins.Mnemonic == Mnemonic.Mov && ins.Op1Register.GetSize() >= 4 ||
                    ins.Mnemonic == Mnemonic.Movsxd && ins.Op1Register.GetSize() == 4)
                {
                    curIdxReg = ins.Op1Register.GetFullRegister();
                    idxUseAt = w;
                    continue;
                }
                if (ins.Mnemonic == Mnemonic.Movzx && ins.Op1Register.GetSize() is 1 or 2)
                {
                    if (ins.Op1Register.GetSize() == 1) maxAllowed = Math.Min(maxAllowed, 255);
                    curIdxReg = ins.Op1Register.GetFullRegister();
                    idxUseAt = w;
                    continue;
                }
            }
            if (indexLoad == null &&
                ins.Mnemonic == Mnemonic.Movzx &&
                ins.Op0Kind == OpKind.Register &&
                ins.Op0Register.GetFullRegister() == curIdxReg &&
                ins.Op0Register.GetSize() >= 4 &&
                ins.Op1Kind == OpKind.Memory &&
                ins.SegmentPrefix == Register.None &&
                ins.MemoryIndexScale == 1 &&
                ins.MemorySize is MemorySize.UInt8 or MemorySize.Int8 &&
                ins.MemoryBase != Register.None &&
                ins.MemoryIndex != Register.None &&
                ins.MemoryBase != ins.MemoryIndex)
            {
                if (ResolveBaseAddress(ins.MemoryBase, w, w, out int idxBaseLocalAt, out ulong candidateBase))
                {
                    indexLoad = ins;
                    indexBaseAddr = candidateBase;
                    indexBaseAt = idxBaseLocalAt;
                    curIdxReg = ins.MemoryIndex;
                    idxUseAt = w;
                    continue;
                }
                if (ResolveBaseAddress(ins.MemoryIndex, w, w, out idxBaseLocalAt, out candidateBase))
                {
                    indexLoad = ins;
                    indexBaseAddr = candidateBase;
                    indexBaseAt = idxBaseLocalAt;
                    curIdxReg = ins.MemoryBase;
                    idxUseAt = w;
                    continue;
                }
            }
            break;
        }

        int compareAt = guardAt - 1;
        while (compareAt >= 0 && ops[compareAt].RflagsModified == 0) compareAt--;
        if (compareAt < 0) return null;
        var compare = ops[compareAt];
        if (compare.Mnemonic != Mnemonic.Cmp || compare.Op0Kind != OpKind.Register || compare.Op0Register.GetFullRegister() != curIdxReg
            || compare.Op1Kind is not (OpKind.Immediate8to32 or OpKind.Immediate32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)) return null;
        if (Writer(curIdxReg, idxUseAt) != Writer(curIdxReg, compareAt)) return null;
        long low = 0;
        int earliest = compareAt;
        if (baseAt >= 0) earliest = Math.Min(earliest, baseAt);
        if (indexBaseAt >= 0) earliest = Math.Min(earliest, indexBaseAt);
        int normAt = Writer(curIdxReg, compareAt);
        if (normAt >= 0)
        {
            var norm = ops[normAt];
            if (norm.Op0Kind == OpKind.Register && norm.Op0Register.GetFullRegister() == curIdxReg)
            {
                if (norm.Mnemonic is Mnemonic.Sub or Mnemonic.Add &&
                    norm.Op1Kind is OpKind.Immediate8to32 or OpKind.Immediate32 or OpKind.Immediate8to64 or OpKind.Immediate32to64)
                {
                    low = (norm.Mnemonic == Mnemonic.Sub ? 1L : -1L) * (int)norm.GetImmediate(1);
                    earliest = Math.Min(earliest, normAt);
                }
                else if (norm.Mnemonic == Mnemonic.Lea && norm.MemoryIndex == Register.None)
                {
                    low = -(long)(int)norm.MemoryDisplacement64;
                    earliest = Math.Min(earliest, normAt);
                }
            }
        }
        if (ops.Skip(compareAt).Count(i => i.FlowControl != FlowControl.Next) != 1) return null;
        first = ops[earliest].IP;
        ulong highest = compare.GetImmediate(1);
        if (ops[guardAt].Mnemonic == Mnemonic.Jae)
        {
            if (highest == 0) return null;
            highest--;
        }
        if (highest > maxAllowed) return null;
        int count = (int)highest + 1;
        var targets = new ulong[count];
        ReadOnlySpan<byte> ReadTable(ulong tableAddress, int byteCount)
        {
            if (byteCount <= 0 || image.IsWritableRange(tableAddress, byteCount))
                throw new InvalidDataException("Jump table outside read-only section.");
            return image.Read(tableAddress, byteCount, SectionCharacteristics.MemRead, false);
        }
        try
        {
            ulong jumpTableAddr = unchecked(baseAddr + load.MemoryDisplacement64);
            if (indexLoad is { } ind)
            {
                ulong indexTableAddr = unchecked(indexBaseAddr + ind.MemoryDisplacement64);
                var indexBytes = ReadTable(indexTableAddr, count);
                int maxSlot = 0;
                for (int n = 0; n < count; n++)
                    if (indexBytes[n] > maxSlot) maxSlot = indexBytes[n];
                var rows = ReadTable(jumpTableAddr, (maxSlot + 1) * 4);
                for (int n = 0; n < count; n++)
                {
                    uint word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(rows[(4 * indexBytes[n])..]);
                    targets[n] = load.Code == Code.Movsxd_r64_rm32
                        ? unchecked(baseAddr + (ulong)(long)(int)word)
                        : unchecked(baseAddr + word);
                }
            }
            else
            {
                var rows = ReadTable(jumpTableAddr, count * 4);
                for (int n = 0; n < count; n++)
                {
                    uint word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(rows[(4 * n)..]);
                    targets[n] = load.Code == Code.Movsxd_r64_rm32
                        ? unchecked(baseAddr + (ulong)(long)(int)word)
                        : unchecked(baseAddr + word);
                }
            }
        }
        catch (InvalidDataException) { return null; }
        hoistedBases.AddRange(pendingHoisted);
        return new(jump.IP, targets, low, ops[guardAt].NearBranchTarget) { LoadSite = load.IP };
    }

    static bool ValidateHoistedBases(IBinaryImage image, SortedDictionary<ulong, Instruction> decoded, List<(ulong LeaIp, Register Reg, ulong JumpIp)> hoistedBases, ulong[] sortedEntries)
    {
        var volatileRegs = Abi.For(image.Format).VolatileRegisters.Select(r => r.GetFullRegister()).ToHashSet();
        bool hasCall = decoded.Values.Any(i => i.FlowControl is FlowControl.Call or FlowControl.IndirectCall);
        var info = new InstructionInfoFactory();

        bool IsEpilogueWithoutReaching(ulong popIp, ulong jumpIp)
        {
            ulong cur = decoded[popIp].NextIP;
            for (int step = 0; step < 32 && decoded.TryGetValue(cur, out var ins); step++)
            {
                if (ins.IP == jumpIp) return false;
                if (ins.FlowControl == FlowControl.Return) return true;
                if (ins.FlowControl == FlowControl.UnconditionalBranch && Array.BinarySearch(sortedEntries, ins.NearBranchTarget) >= 0) return true;
                if (ins.FlowControl != FlowControl.Next) return false;
                cur = ins.NextIP;
            }
            return false;
        }

        foreach (var (leaIp, reg, jumpIp) in hoistedBases)
        {
            if (hasCall && volatileRegs.Contains(reg)) return false;
            foreach (var ins in decoded.Values)
            {
                if (ins.IP == leaIp) continue;
                if (!info.GetInfo(ins).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == reg && r.Access is not (OpAccess.Read or OpAccess.CondRead)))
                    continue;
                if (ins.Mnemonic != Mnemonic.Pop || !IsEpilogueWithoutReaching(ins.IP, jumpIp))
                    return false;
            }
        }
        return true;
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

    public static PhysicalMethod Trace(IBinaryImage image, ulong entry, ulong[] sortedEntries, Func<ulong, bool>? isTailHelper = null) => Trace(image, entry, sortedEntries, true, requireRegisteredEntry: true, isTailHelper: isTailHelper);

    public static PhysicalMethod TraceFunclet(IBinaryImage image, ulong entry, ulong[] sortedEntries) => Trace(image, entry, sortedEntries, true, requireRegisteredEntry: false);

    static PhysicalMethod Trace(IBinaryImage image, ulong entry, ulong[] sortedEntries, bool allowSwitch, bool requireRegisteredEntry = true, Func<ulong, bool>? isTailHelper = null)
    {
        HashSet<ulong> branchTargets = [entry];
        List<(ulong First, ulong Jump)> guards = [];
        List<(ulong LeaIp, Register Reg, ulong JumpIp)> hoistedBases = [];
        List<TableDispatch> tables = [];
        Dictionary<ulong, ulong> tails = [];
        HashSet<ulong> callEnds = [];
        HashSet<ulong> traps = [];
        var regionAtEntry = image.Region(entry);
        var owning = regionAtEntry.Owner;
        int index = Array.BinarySearch(sortedEntries, entry);
        if (requireRegisteredEntry && index < 0)
            throw new InvalidDataException("Unknown method entry.");
        int nextIndex = index >= 0 ? index + 1 : ~index;
        ulong next = nextIndex < sortedEntries.Length ? sortedEntries[nextIndex] : ulong.MaxValue;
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
            if (target != entry && (Array.BinarySearch(sortedEntries, target) >= 0 || jump && isTailHelper?.Invoke(target) == true))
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
                    List<(ulong LeaIp, Register Reg, ulong JumpIp)> tableHoisted = [];
                    var table = allowSwitch ? SwitchTargets(image, entry, instruction, decoded, out first, tableHoisted) : null;
                    if (table != null && table.Targets.Any(t => End(t) == 0 || t != entry && Array.BinarySearch(sortedEntries, t) >= 0))
                        table = null;
                    var targets = table?.Targets ?? [];
                    if (table != null)
                    {
                        guards.Add((first, ip));
                        hoistedBases.AddRange(tableHoisted);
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
        if (allowSwitch && (guards.Any(g => branchTargets.Any(t => t > g.First && t <= g.Jump))
            || tables.Any(t => !t.Targets.All(decoded.ContainsKey) || !decoded.ContainsKey(t.Default))
            || hoistedBases.Count != 0 && !ValidateHoistedBases(image, decoded, hoistedBases, sortedEntries)))
            return Trace(image, entry, sortedEntries, false, requireRegisteredEntry, isTailHelper);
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

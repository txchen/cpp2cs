using Iced.Intel;

namespace Cpp2Cs;

record FrameValue(string Kind, string Text, ulong Bits = 0, string Origin = "", ulong? LiteralSite = null)
{
    public FrameValue? IntegerValue { get; init; }
    internal ulong? FieldRead { get; init; }
    internal BitCondition? Condition { get; init; }
    internal int? ArrayLength { get; init; }
}
record InterfaceBinding(int Method, int Slot, FrameValue Receiver, FrameValue? Buffer);

sealed class CallFrame
{
    readonly Dictionary<Register, FrameValue> registers = [];
    readonly Dictionary<Register, FrameValue> byteRegisters = [];
    readonly Dictionary<Register, FrameValue> wordRegisters = [];
    readonly Dictionary<long, (FrameValue Value, int Width)> stack = [];
    readonly Dictionary<long, int> escapedStack = [];
    readonly InstructionInfoFactory info = new();
    long? depth = 0;
    long? frameOffset;
    public Instruction? Flags { get; private set; }
    static bool IsTrackedLowByteRegister(Register reg) =>
        reg is Register.AL or Register.CL or Register.DL or Register.R8L or Register.R9L or Register.DIL or Register.SIL;

    public static string UsageKind(int kind) => kind switch
    {
        1 => "type", 2 => "type handle", 3 => "method", 5 => "usage", 6 => "spec", _ => "metadata"
    };

    FrameValue? ConstantAddress(Instruction i)
    {
        ulong? Bits(Register r) => r == Register.None ? 0 : Value(r) is { Kind: "integer" } v ? v.Bits : null;
        if (i.IsIPRelativeMemoryOperand || i.MemoryBase == Register.None && i.MemoryIndex == Register.None ||
            Bits(i.MemoryBase) is not ulong basis || Bits(i.MemoryIndex) is not ulong index) return null;
        ulong bits = unchecked(basis + index * (ulong)i.MemoryIndexScale + i.MemoryDisplacement64);
        if (i.MemoryBase.IsGPR32() || i.MemoryIndex.IsGPR32()) bits = (uint)bits;
        return new("integer", bits.ToString(System.Globalization.CultureInfo.InvariantCulture), bits);
    }

    public CallFrame Copy()
    {
        var copy = new CallFrame { depth = depth, frameOffset = frameOffset, Flags = Flags };
        foreach (var pair in registers) copy.registers.Add(pair.Key, pair.Value);
        foreach (var pair in byteRegisters) copy.byteRegisters.Add(pair.Key, pair.Value);
        foreach (var pair in wordRegisters) copy.wordRegisters.Add(pair.Key, pair.Value);
        foreach (var pair in stack) copy.stack.Add(pair.Key, pair.Value);
        foreach (var pair in escapedStack) copy.escapedStack.Add(pair.Key, pair.Value);
        return copy;
    }

    public bool Meet(CallFrame incoming, Func<string, string, string?>? commonBase = null, ulong site = 0)
    {
        bool changed = false;
        if (Flags.HasValue && Flags != incoming.Flags) { Flags = null; changed = true; }
        if (depth != incoming.depth && depth.HasValue) { depth = null; stack.Clear(); escapedStack.Clear(); changed = true; }
        if (frameOffset != incoming.frameOffset && frameOffset.HasValue) { frameOffset = null; changed = true; }
        foreach (var (addr, width) in incoming.escapedStack)
        {
            if (!escapedStack.TryGetValue(addr, out int existing) || width > existing)
            {
                escapedStack[addr] = width;
                changed = true;
            }
        }
        static FrameValue? Join(FrameValue left, FrameValue? right) =>
            left == right ? left : right != null && left with { LiteralSite = right.LiteralSite } == right ? left with { LiteralSite = null } : null;
        foreach (var key in registers.Keys.ToArray())
        {
            var left = registers[key]; var right = incoming.registers.GetValueOrDefault(key);
            if (Join(left, right) is { } joined)
            {
                if (left != joined) { registers[key] = joined; changed = true; }
                continue;
            }
            if (left.Kind == "receiver" && right?.Kind == "receiver" && commonBase?.Invoke(left.Text, right.Text) is string shared)
            {
                var merged = new FrameValue("receiver", shared, Origin: $"join:{site:X}:{key}");
                if (left != merged) { registers[key] = merged; changed = true; }
            }
            else
            {
                if (left.Kind == "integer" && left.Bits <= 1 && incoming.byteRegisters.TryGetValue(key, out var incomingByte) && Join(left, incomingByte) is { } joinedByte)
                    byteRegisters[key] = joinedByte;
                registers.Remove(key);
                changed = true;
            }
        }
        foreach (var key in wordRegisters.Keys.ToArray())
            if (incoming.wordRegisters.GetValueOrDefault(key) != wordRegisters[key])
            {
                wordRegisters.Remove(key);
                changed = true;
            }
        foreach (var key in byteRegisters.Keys.ToArray())
        {
            var left = byteRegisters[key];
            var right = incoming.byteRegisters.GetValueOrDefault(key)
                ?? (incoming.registers.TryGetValue(key, out var full) && full.Kind == "integer" && full.Bits <= 1 ? full : null);
            if (Join(left, right) is { } joined)
            {
                if (left != joined) { byteRegisters[key] = joined; changed = true; }
            }
            else { byteRegisters.Remove(key); changed = true; }
        }
        foreach (var key in stack.Keys.ToArray())
        {
            var left = stack[key];
            if (incoming.stack.TryGetValue(key, out var right) && left.Width == right.Width && Join(left.Value, right.Value) is { } joined)
            {
                if (left.Value != joined) { stack[key] = (joined, left.Width); changed = true; }
            }
            else { stack.Remove(key); changed = true; }
        }
        return changed;
    }

    public void Replace(FrameValue oldValue, FrameValue newValue)
    {
        foreach (var key in registers.Keys.ToArray())
            if (registers[key] == oldValue) registers[key] = newValue;
        foreach (var key in stack.Keys.ToArray())
            if (stack[key].Value == oldValue) stack[key] = (newValue, stack[key].Width);
    }

    public FrameValue? Memory(Instruction i)
    {
        if (i.MemoryIndex != Register.None || i.SegmentPrefix != Register.None || i.MemorySize.GetSize() != 8) return null;
        var source = Value(i.MemoryBase);
        if (source?.Kind == "receiver" && i.MemoryDisplacement64 == 0) return new("class", source.Text, Origin: source.Origin);
        return source?.Kind == "class" ? new("member", source.Text, i.MemoryDisplacement64, source.Origin) : null;
    }

    public FrameValue? Value(Register register) => registers.GetValueOrDefault(register.GetFullRegister());
    public FrameValue? LowByteBoolValue(Register register)
    {
        var full = register.GetFullRegister();
        if (byteRegisters.TryGetValue(full, out var low)) return low;
        return registers.TryGetValue(full, out var fullVal) && fullVal.Kind == "integer" && fullVal.Bits <= 1 ? fullVal : null;
    }

    public void Assign(Register register, FrameValue value)
    {
        var full = register.GetFullRegister();
        registers[full] = value;
        byteRegisters.Remove(full);
        wordRegisters.Remove(full);
    }

    public void EntryLocation(ArgumentLocation location, FrameValue value, int width)
    {
        if (location.Register != Register.None) Assign(location.Register, value);
        else stack[location.StackOffset + 8L] = (value, width);
    }

    public FrameValue? Argument(IAbiLowering abi, int position, bool scalar, int width = 8) =>
        LocationValue(abi.Argument(position, scalar), width);

    public FrameValue? LocationValue(ArgumentLocation location, int width = 8) =>
        location.Register != Register.None
            ? Value(location.Register) ?? (width switch
            {
                1 => byteRegisters.GetValueOrDefault(location.Register.GetFullRegister()),
                2 => wordRegisters.GetValueOrDefault(location.Register.GetFullRegister()),
                _ => null
            })
            : depth is long offset && stack.TryGetValue(offset + location.StackOffset, out var saved) && saved.Width >= width ? saved.Value : null;

    public static bool TryParseStackAddress(string bufferText, out long address)
    {
        address = 0;
        return bufferText.StartsWith("stack[", StringComparison.Ordinal) && bufferText.EndsWith(']') &&
            long.TryParse(bufferText.AsSpan(6, bufferText.Length - 7), System.Globalization.CultureInfo.InvariantCulture, out address);
    }

    public bool TryGetStackAddress(Instruction i, out long address)
    {
        address = 0;
        if (i.MemoryIndex != Register.None || i.SegmentPrefix != Register.None) return false;
        if (depth.HasValue && i.MemoryBase == Register.RSP)
        {
            address = depth.Value + (long)i.MemoryDisplacement64;
            return true;
        }
        if (frameOffset.HasValue && i.MemoryBase == Register.RBP)
        {
            address = frameOffset.Value + (long)i.MemoryDisplacement64;
            return true;
        }
        if (i.MemoryBase != Register.None && Value(i.MemoryBase) is { Kind: "buffer" } buf && TryParseStackAddress(buf.Text, out long baseAddr))
        {
            address = baseAddr + (long)i.MemoryDisplacement64;
            return true;
        }
        return false;
    }

    public FrameValue? StackSlot(Instruction i)
    {
        if (!TryGetStackAddress(i, out long slotAddr) || !stack.TryGetValue(slotAddr, out var saved)) return null;
        int size = i.MemorySize.GetSize();
        if (saved.Width == size) return saved.Value;
        if (size == 8 && i.Mnemonic == Mnemonic.Movsd && saved.Width == 4 && saved.Value is { Kind: "vector axis", Text: "x", Origin.Length: > 0 })
            return new("vector xy", "xy", i.IP, saved.Value.Origin);
        return null;
    }

    public FrameValue? IntegerAt(FrameValue address) =>
        TryParseStackAddress(address.Text, out long slot) && stack.TryGetValue(slot, out var stored) && stored.Width == 4
            ? stored.Value : null;

    public void AssignBuffer(string bufferText, FrameValue value, int width = 8, long delta = 0)
    {
        if (!depth.HasValue || !TryParseStackAddress(bufferText, out long address))
            return;
        address += delta;
        foreach (var k in stack.Keys.Where(k => k < address + width && k + stack[k].Width > address).ToArray()) stack.Remove(k);
        stack[address] = (value, width);
    }

    public void MarkBufferWidth(string bufferText, int width)
    {
        if (TryParseStackAddress(bufferText, out long address) && escapedStack.ContainsKey(address))
            escapedStack[address] = width;
    }

    public void UnescapeBuffer(string bufferText)
    {
        if (TryParseStackAddress(bufferText, out long address))
            escapedStack.Remove(address);
    }

    bool IsStackAlias(Register reg) =>
        reg is Register.RSP or Register.RBP ||
        reg != Register.None && Value(reg) is { Kind: "buffer" } buf && TryParseStackAddress(buf.Text, out _);

    bool IsEscaped(long slot) =>
        stack.TryGetValue(slot, out var saved) &&
        escapedStack.Any(e => e.Key < slot + saved.Width && slot < e.Key + e.Value);

    void PruneEscaped()
    {
        if (escapedStack.Count == 0) return;
        HashSet<long> live = [];
        static void Collect(FrameValue v, HashSet<long> set)
        {
            if (v.Kind == "buffer" && TryParseStackAddress(v.Text, out long addr))
                set.Add(addr);
        }
        foreach (var v in registers.Values) Collect(v, live);
        foreach (var (v, _) in stack.Values) Collect(v, live);
        foreach (var k in escapedStack.Keys.Where(k => !live.Contains(k)).ToArray()) escapedStack.Remove(k);
    }

    public void Step(Instruction i, Func<ulong, Usage?> usage, LiteralUse? literal, Func<ulong, string?>? methodAt = null, IAbiLowering? abi = null, int? outgoingStackBytes = null)
    {
        var activeAbi = abi ?? new Win64();
        if (i.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
        {
            foreach (var r in activeAbi.VolatileRegisters)
            {
                var full = r.GetFullRegister();
                registers.Remove(full);
                byteRegisters.Remove(full);
                wordRegisters.Remove(full);
            }
            Flags = null;
            if (outgoingStackBytes is int knownOutgoing && depth is long d)
            {
                foreach (var k in stack.Keys.Where(k => k == 0 || k < d + knownOutgoing || IsEscaped(k)).ToArray()) stack.Remove(k);
                PruneEscaped();
            }
            else
            {
                foreach (var k in stack.Keys.Where(k => k < 8 || IsEscaped(k)).ToArray()) stack.Remove(k);
                PruneEscaped();
            }
            return;
        }
        if (i.RflagsModified != 0) Flags = i;
        bool push = i.Code is Code.Push_r64 or Code.Pushq_imm8 or Code.Pushq_imm32;
        FrameValue? pushed = push && i.Op0Kind == OpKind.Register ? Value(i.Op0Register) : null;
        bool rspOperand = depth.HasValue && i.MemoryBase == Register.RSP && i.MemoryIndex == Register.None && i.SegmentPrefix == Register.None;
        bool stackOperand = TryGetStackAddress(i, out long address);
        bool stackAliasMemory = IsStackAlias(i.MemoryBase) || IsStackAlias(i.MemoryIndex);
        long? nextFrameOffset = frameOffset;
        if (i.Op0Kind == OpKind.Register && i.Op0Register.GetFullRegister() == Register.RBP)
        {
            if (i.Mnemonic == Mnemonic.Mov && i.Op1Kind == OpKind.Register && i.Op1Register == Register.RSP) nextFrameOffset = depth;
            else if (i.Mnemonic == Mnemonic.Lea && rspOperand) nextFrameOffset = address;
            else nextFrameOffset = null;
        }
        FrameValue? value = null;
        if (i.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Movaps)
        {
            if (activeAbi is Win64 && i.Mnemonic == Mnemonic.Movss && i.Op0Kind == OpKind.Memory && i.Op1Kind == OpKind.Register &&
                Value(i.Op1Register)?.Kind == "zero vector") value = new("scalar", "0f");
            else if (i.Mnemonic is Mnemonic.Movss or Mnemonic.Movsd && i.Op0Kind == OpKind.Register && i.Op1Kind == OpKind.Register &&
                Value(i.Op1Register)?.Kind == "zero vector" && Value(i.Op0Register)?.Kind != "zero vector")
                value = new("scalar", i.Mnemonic == Mnemonic.Movss ? "0f" : "0d");
            else if (literal != null) value = new("scalar", literal.Text, literal.Bits, LiteralSite: literal.Site);
            else if (i.Mnemonic == Mnemonic.Mov && i.Op1Kind == OpKind.Register && i.Op1Register == Register.RSP && depth.HasValue && i.Op0Kind == OpKind.Register && i.Op0Register.GetFullRegister() != Register.RBP) value = new("buffer", $"stack[{depth.Value}]");
            else if (i.Op1Kind == OpKind.Register && i.Op1Register.GetSize() >= 4) value = Value(i.Op1Register);
            else if (i.Op1Kind == OpKind.Register && i.Op1Register.GetSize() == 1 && i.Op1Register is not (Register.AH or Register.BH or Register.CH or Register.DH)) value = LowByteBoolValue(i.Op1Register);
            else if (i.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate64 or OpKind.Immediate32to64) value = new("integer", i.GetImmediate(1).ToString(System.Globalization.CultureInfo.InvariantCulture), i.GetImmediate(1));
            else if (i.Code == Code.Mov_r64_rm64 && i.IsIPRelativeMemoryOperand && usage(i.IPRelativeMemoryAddress) is { } slot) value = new(UsageKind(slot.Kind), slot.Value, (uint)slot.Index);
            else if (i.Op1Kind == OpKind.Memory && StackSlot(i) is { } stackVal) value = stackVal;
            else if (i.Op1Kind == OpKind.Memory) value = Memory(i);
        }
        else if (i.Mnemonic == Mnemonic.Pop && depth is long top && stack.TryGetValue(top, out var popped) && popped.Width == 8) value = popped.Value;
        else if (i.Mnemonic == Mnemonic.Lea && i.IsIPRelativeMemoryOperand && methodAt?.Invoke(i.IPRelativeMemoryAddress) is string method) value = new("method pointer", method);
        else if (i.Code == Code.Lea_r64_m && i.IsIPRelativeMemoryOperand && usage(i.IPRelativeMemoryAddress) is { } slotAddress) value = new("slot address", slotAddress.Value, ((ulong)(uint)slotAddress.Kind << 32) | (uint)slotAddress.Index);
        else if (i.Mnemonic == Mnemonic.Lea && stackOperand && i.Op0Register.GetFullRegister() != Register.RBP) { value = new("buffer", $"stack[{address}]"); escapedStack[address] = 32; }
        else if (i.Mnemonic == Mnemonic.Movsxd && i.Op0Kind == OpKind.Register && i.Op1Kind == OpKind.Register && Value(i.Op1Register) is { Kind: "parameter" or "scalar field" or "index offset" } signExt) value = signExt;
        else if (i.Mnemonic == Mnemonic.Lea && i.Op0Kind == OpKind.Register && i.Op1Kind == OpKind.Memory && i.MemoryBase != Register.None && i.MemoryIndex == Register.None && Value(i.MemoryBase) is { Kind: "parameter" or "scalar field" or "native result" } leaBase && unchecked((long)i.MemoryDisplacement64) is 1 or -1)
            value = new("index offset", unchecked((long)i.MemoryDisplacement64) > 0 ? "+1" : "-1", Origin: leaBase.Origin.Length != 0 ? leaBase.Origin : leaBase.Text);
        else if (i.Code is Code.Lea_r32_m or Code.Lea_r64_m) value = ConstantAddress(i);
        else if (i.Mnemonic is Mnemonic.Inc or Mnemonic.Dec && i.Op0Kind == OpKind.Register && Value(i.Op0Register) is { Kind: "parameter" or "scalar field" or "native result" } stepBase)
            value = new("index offset", i.Mnemonic == Mnemonic.Inc ? "+1" : "-1", Origin: stepBase.Origin.Length != 0 ? stepBase.Origin : stepBase.Text);
        else if (i.Mnemonic is Mnemonic.Add or Mnemonic.Sub && i.Op0Kind == OpKind.Register && i.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32 or OpKind.Immediate32to64 && Value(i.Op0Register) is { Kind: "parameter" or "scalar field" or "native result" } arithBase)
        {
            long imm = i.Op0Register.GetSize() == 4 ? unchecked((int)i.GetImmediate(1)) : unchecked((long)i.GetImmediate(1));
            long delta = (i.Mnemonic == Mnemonic.Sub ? -1L : 1L) * imm;
            if (delta is 1 or -1) value = new("index offset", delta > 0 ? "+1" : "-1", Origin: arithBase.Origin.Length != 0 ? arithBase.Origin : arithBase.Text);
            else if (arithBase.Kind == "scalar field" && Slice.NormalizeSignedDelta(i.GetImmediate(1), arithBase.Text == "System.Int32" ? 4 : i.Op0Register.GetSize(), i.Mnemonic == Mnemonic.Add) is { } dir)
                value = new("field rmw", dir, Origin: arithBase.Origin);
        }
        else if (i.Mnemonic is Mnemonic.Add or Mnemonic.Sub && i.Op0Kind == OpKind.Register && i.Op1Kind == OpKind.Register && Value(i.Op0Register) is { Kind: "scalar field" } regField)
        {
            var rhs = Value(i.Op1Register);
            if (rhs is { Kind: "integer" })
            {
                long signed = i.Op0Register.GetSize() == 4 ? unchecked((int)rhs.Bits) : unchecked((long)rhs.Bits);
                if (signed != 0 && signed != int.MinValue && signed != long.MinValue)
                    value = new("field rmw", (signed > 0) == (i.Mnemonic == Mnemonic.Add) ? "add" : "sub", Origin: regField.Origin);
            }
            else if (rhs?.Kind != "negated")
                value = new("field rmw", i.Mnemonic == Mnemonic.Add ? "add" : "sub", Origin: regField.Origin);
        }
        else if (i.Mnemonic is Mnemonic.Addss or Mnemonic.Subss or Mnemonic.Addsd or Mnemonic.Subsd && i.Op0Kind == OpKind.Register && Value(i.Op0Register) is { Kind: "scalar field" } sseField)
        {
            bool isAdd = i.Mnemonic is Mnemonic.Addss or Mnemonic.Addsd;
            bool isSingle = i.Mnemonic is Mnemonic.Addss or Mnemonic.Subss;
            if (literal != null)
            {
                double d = isSingle ? BitConverter.UInt32BitsToSingle((uint)literal.Bits) : BitConverter.UInt64BitsToDouble(literal.Bits);
                if (!double.IsNaN(d) && d != 0.0)
                    value = new("field rmw", (d > 0) == isAdd ? "add" : "sub", Origin: sseField.Origin);
            }
            else if (i.Op1Kind == OpKind.Register)
            {
                var rhs = Value(i.Op1Register);
                if (rhs is { Kind: "scalar" })
                {
                    double d = isSingle ? BitConverter.UInt32BitsToSingle((uint)rhs.Bits) : BitConverter.UInt64BitsToDouble(rhs.Bits);
                    if (!double.IsNaN(d) && d != 0.0)
                        value = new("field rmw", (d > 0) == isAdd ? "add" : "sub", Origin: sseField.Origin);
                }
                else if (rhs?.Kind != "negated")
                    value = new("field rmw", isAdd ? "add" : "sub", Origin: sseField.Origin);
            }
        }
        else if (i.Mnemonic == Mnemonic.Neg && i.Op0Kind == OpKind.Register && i.Op0Register.GetSize() >= 4)
            value = NegatedValue(Value(i.Op0Register));
        else if (i.Mnemonic == Mnemonic.Sub && i.Op0Kind == OpKind.Register && i.Op1Kind == OpKind.Register && i.Op0Register.GetSize() >= 4 && Value(i.Op0Register) is { Kind: "integer", Bits: 0 })
            value = NegatedValue(Value(i.Op1Register));
        else if (i.Mnemonic is Mnemonic.Xorps or Mnemonic.Xorpd && i.Op0Kind == OpKind.Register)
            value = i.Op1Kind == OpKind.Register && i.Op0Register == i.Op1Register
                ? new("zero vector", "0") : NegatedValue(Value(i.Op0Register), i.IP);
        else if (i.Mnemonic == Mnemonic.Xor && i.Op0Kind == OpKind.Register && i.Op1Kind == OpKind.Register && i.Op0Register == i.Op1Register && (i.Op0Register.GetSize() >= 4 || IsTrackedLowByteRegister(i.Op0Register))) value = new("integer", "0");
        foreach (var r in info.GetInfo(i).GetUsedRegisters())
        {
            if (r.Access is OpAccess.Read or OpAccess.CondRead) continue;
            var full = r.Register.GetFullRegister();
            registers.Remove(full);
            byteRegisters.Remove(full);
            wordRegisters.Remove(full);
            if (full == Register.RBP) frameOffset = nextFrameOffset;
            if (full == Register.RSP)
            {
                if (i.Op0Register == Register.RSP && i.Mnemonic is Mnemonic.Sub or Mnemonic.Add && i.Op1Kind is OpKind.Immediate8to64 or OpKind.Immediate32to64) depth += (i.Mnemonic == Mnemonic.Sub ? -1 : 1) * (long)i.GetImmediate(1);
                else if (push) depth -= 8;
                else if (i.Code == Code.Pop_r64 && i.Op0Register != Register.RSP) depth += 8;
                else { depth = null; stack.Clear(); escapedStack.Clear(); }
            }
        }
        if (info.GetInfo(i).GetUsedMemory().Any(m => m.Access is not (OpAccess.Read or OpAccess.CondRead)))
        {
            if (push && depth is long topSlot)
            {
                foreach (var k in stack.Keys.Where(k => k < topSlot + 8 && k + stack[k].Width > topSlot).ToArray()) stack.Remove(k);
                if (pushed != null) stack[topSlot] = (pushed, 8);
            }
            else if (!stackOperand)
            {
                if (!depth.HasValue || stackAliasMemory)
                {
                    stack.Clear();
                    escapedStack.Clear();
                }
                else
                {
                    foreach (var k in stack.Keys.Where(IsEscaped).ToArray()) stack.Remove(k);
                }
            }
            else
            {
                int width = i.MemorySize.GetSize();
                foreach (var k in stack.Keys.Where(k => k < address + width && k + stack[k].Width > address).ToArray()) stack.Remove(k);
                if (value != null && (value.Kind == "integer" && width is 1 or 2 or 4 or 8 || value.Kind is "scalar" or "vector axis" && width is 4 or 8 || width == 4 && IntegerSource(value) || width == 8)) stack[address] = (value, width);
            }
        }
        if (value == null || i.Op0Kind != OpKind.Register || i.Mnemonic == Mnemonic.Movss && value.Kind == "scalar" && !value.Text.EndsWith('f')) return;
        if (i.Mnemonic == Mnemonic.Mov && i.Op0Register.IsGPR16() && i.Op1Kind == OpKind.Immediate16)
        {
            wordRegisters[i.Op0Register.GetFullRegister()] = value;
            return;
        }
        if (IsTrackedLowByteRegister(i.Op0Register))
        {
            if (value.Kind == "integer" && value.Bits <= 1)
                byteRegisters[i.Op0Register.GetFullRegister()] = new("integer", value.Bits == 0 ? "0" : "1", value.Bits);
            return;
        }
        if (i.Op1Kind == OpKind.Register && i.Op1Register.GetSize() == 4 && value.Kind is not ("integer" or "field rmw" or "negated") && !IntegerSource(value)) return;
        if (i.Op0Register.GetSize() == 4 && value.Kind == "integer")
        {
            uint bits = (uint)value.Bits;
            value = new("integer", bits.ToString(System.Globalization.CultureInfo.InvariantCulture), bits);
        }
        else if (i.Op0Register.GetSize() < 8 && !(i.Op0Register.GetSize() == 4 && (IntegerSource(value) || value.Kind is "field rmw" or "negated"))) return;
        Assign(i.Op0Register, value);
    }

    static FrameValue NegatedValue(FrameValue? inner, ulong? xorSite = null) => inner switch
    {
        { Kind: "scalar field", Origin.Length: > 0 } => new("negated", inner.Text, inner.Bits, "field:" + inner.Origin, LiteralSite: xorSite),
        { Kind: "parameter", Text.Length: > 0 } => new("negated", inner.Text, inner.Bits, "param:" + inner.Text, LiteralSite: xorSite),
        _ => new("negated", "", 0, "", LiteralSite: xorSite)
    };

    static bool IntegerSource(FrameValue value) => value.Kind is "parameter" or "index offset" or "native result" ||
        value is { Kind: "scalar field", Text: "System.Int32" };

    public InterfaceBinding? Interface(IAbiLowering abi, bool hidden, IReadOnlyDictionary<string, int[]> tables, Func<int, bool?> needsBuffer, Func<string, string, bool> compatible)
    {
        int shift = hidden ? 1 : 0;
        var slot = Argument(abi, shift, false);
        var type = Argument(abi, shift + 1, false);
        var receiver = Argument(abi, shift + 2, false);
        var buffer = hidden ? Argument(abi, 0, false) : null;
        if (slot is not { Kind: "integer" } || type is not { Kind: "type" } || receiver is not { Kind: "receiver" } || !compatible(receiver.Text, type.Text) || hidden && buffer?.Kind != "buffer" || !tables.TryGetValue(type.Text, out var methods) || slot.Bits >= (ulong)methods.Length) return null;
        int method = methods[(int)slot.Bits];
        return needsBuffer(method) == hidden ? new(method, (int)slot.Bits, receiver, buffer) : null;
    }
}

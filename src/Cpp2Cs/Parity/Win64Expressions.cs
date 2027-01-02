using Iced.Intel;

namespace Cpp2Cs;

static partial class ExpressionParity
{
    const int Flags = -1, StackBase = 1 << 20;
    static int Reg(Register r) => (int)r.GetFullRegister();
    static int Width(string type) => type switch
    {
        Bool or "System.Byte" or "System.SByte" => 1,
        "System.Int16" or "System.UInt16" or "System.Char" => 2,
        Int or UInt or Float => 4, Decimal => 16, _ => 8
    };

    static Value? Condition(Mnemonic m, Value? flags)
    {
        if (flags is not { Op: "flags", A: { } a, B: { } b }) return null;
        if (flags.Name == "sign")
            return m is Mnemonic.Js or Mnemonic.Jns ? Test(m == Mnemonic.Js ? "<" : ">=", a, b) : null;
        bool unsigned = m is Mnemonic.Ja or Mnemonic.Jae or Mnemonic.Jb or Mnemonic.Jbe or
            Mnemonic.Seta or Mnemonic.Setae or Mnemonic.Setb or Mnemonic.Setbe;
        string op = m switch
        {
            Mnemonic.Je or Mnemonic.Sete => "==", Mnemonic.Jne or Mnemonic.Setne => "!=",
            Mnemonic.Ja or Mnemonic.Seta or Mnemonic.Jg or Mnemonic.Setg => ">",
            Mnemonic.Jae or Mnemonic.Setae or Mnemonic.Jge or Mnemonic.Setge => ">=",
            Mnemonic.Jb or Mnemonic.Setb or Mnemonic.Jl or Mnemonic.Setl => "<",
            Mnemonic.Jbe or Mnemonic.Setbe or Mnemonic.Jle or Mnemonic.Setle => "<=",
            Mnemonic.Js or Mnemonic.Sets when flags.Name == "test" => "<",
            Mnemonic.Jns or Mnemonic.Setns when flags.Name == "test" => ">=",
            _ => ""
        };
        if (a.Type is Float or Double || b.Type is Float or Double)
        {
            if (flags.Name != a.Type || a.Type != b.Type || !unsigned && op is not ("==" or "!=")) return null;
            return Test(op, a, b, unordered: op is "<" or "<=" or "==");
        }
        return flags.Name is Float or Double ? null : Test(op, a, b, unsigned);
    }

    static Flow? NativeFlow(MethodContract body, string resultType, bool instance, Slice? metadata, bool replay = false)
    {
        if (body.Layout is not { } layout || body.Blocks.Length == 0 || !replay && body.Blocks.Length > 400) return null;
        var blocks = body.Blocks.ToDictionary(b => b.Start);
        var calls = body.Calls.ToLookup(c => c.Site);
        var fields = body.Fields.ToLookup(f => f.Site);
        var literals = body.Literals.ToLookup(l => l.Site);
        var usages = body.Usages.ToLookup(u => u.Site);
        var allocations = body.Calls.Where(c => c.Arguments is [{ Role: "receiver", Value: { } v }] &&
            v.Origin.StartsWith("new:", StringComparison.Ordinal) && ValueOriginParity.Target(c)?.EndsWith("::.ctor()->System.Void", StringComparison.Ordinal) == true)
            .ToLookup(c => c.Arguments[0].Value!.Origin);
        var abi = new Win64();
        var info = new InstructionInfoFactory();
        State initial = new();
        foreach (var p in layout.Inputs)
            initial[Reg(p.Register)] = new("arg", p.Type, p.Origin);
        if (instance)
            initial[Reg(abi.Argument(layout.Inputs.Any(p => p.Origin == "result") ? 1 : 0, false).Register)] =
                new("arg", body.Identity.DeclaringType, "this");
        static Value Pointer(int at) => new("stack", "", at.ToString());
        initial[Reg(Register.RSP)] = Pointer(StackBase);

        void Step(ContractBlock block, State s, Facts? facts)
        {
            int? Address(Value? ptr, long delta = 0) => ptr?.Op == "stack" && int.TryParse(ptr.Name, out int n) &&
                delta is > -65536 and < 65536 && n + delta is > StackBase - 65536 and < StackBase + 65536 ? n + (int)delta : null;
            void Forget(int? start = null, int width = 0)
            {
                foreach (int k in s.Slots.Keys)
                    if (k >= StackBase - 65536 && (start == null || k < start + width && k + Width(s[k]!.Type) > start))
                        s.Slots.Remove(k);
            }
            Value? ReadAbi(Register r, string type)
            {
                if (s[Reg(r)] is not { } value) return null;
                int width = Width(value.Type);
                return width < 4 && width < Width(type) ? null : value;
            }
            Value? Read(Register r)
            {
                var v = s[Reg(r)];
                if (v == null || r is Register.AH or Register.BH or Register.CH or Register.DH) return null;
                if (r.IsGPR8() && v.Type == Int && v.Op == "number") return Number(unchecked((byte)int.Parse(v.Name)));
                if (r.IsGPR32() && v.Type == Long) return Node(Int, Int, v);
                if (r.IsGPR() && r.GetSize() != Width(v.Type) && !(r.IsGPR64() && v.Type is Int or UInt)) return null;
                return v;
            }
            foreach (var i in blocks[block.Start].Instructions)
            {
                ulong site = i.IP;
                var m = i.Mnemonic;
                long offset = unchecked((long)i.MemoryDisplacement64);
                int width = i.MemorySize.GetSize();
                var receiver = Read(i.MemoryBase);
                int? address = i.MemoryIndex == Register.None ? Address(receiver, offset) : null;
                Value? Member(Value? root, ulong displacement, int bytes)
                {
                    if (root == null || root.Op is "stack" or "address" or "number") return null;
                    if (metadata?.ExpressionField(root.Type, displacement) is { } member && (bytes == 0 || member.Width == bytes))
                        return Field(root, root.Type, member.Name, member.Type, bytes == 0 && root.Op == "allocation" ? 0 : site);
                    if (fields[site].ToArray() is [{ DeclaringType: string owner, Coalesced: false } f] &&
                        Width(f.StorageType ?? f.Type) == bytes) return Field(root, owner, f.Field, f.Type, site);
                    return null;
                }
                Value? Memory()
                {
                    if (i.IsIPRelativeMemoryOperand)
                    {
                        if (usages[site].FirstOrDefault()?.Usage is { } u)
                        {
                            if (u.Kind == 5) return new("literal", "System.String", System.Text.Json.JsonSerializer.Serialize(u.Value));
                            if (u.Kind == 6) return new("slot", "", u.Index.ToString());
                        }
                        if (literals[site].ToArray() is [var lit] && lit.Width == width)
                            return width == 4 ? Real(BitConverter.UInt32BitsToSingle((uint)lit.Bits), Float) :
                                width == 8 ? Real(BitConverter.UInt64BitsToDouble(lit.Bits), Double) : null;
                        return null;
                    }
                    if (fields[site].ToArray() is [{ Receiver: "static", DeclaringType: Decimal, Field: "One" or "Zero" } constant] && width == 16)
                        return Number(constant.Field == "One" ? 1 : 0, Decimal);
                    if (offset == 0 && i.MemoryIndex == Register.None &&
                        receiver is { Op: "address", A: { Op: "field", A.Op: "allocation" } member } && Width(member.Type) == width)
                        return member;
                    if (receiver?.Type.EndsWith("[]", StringComparison.Ordinal) == true && offset == 24 &&
                        i.MemoryIndex == Register.None && width is 4 or 8) return Node("length", Int, receiver);
                    if (receiver != null && width == 4 && i.MemoryIndex == Register.None && i.Op0Kind == OpKind.Register &&
                        metadata?.CountGetter(receiver.Type, i.MemoryDisplacement64) is string getter)
                        return Call(CalleeEquivalence.NormalizeBcl(getter), Int, [receiver], site);
                    if (address is int at) return s[at] is { } saved && Width(saved.Type) == width ? saved : null;
                    if (i.MemoryIndex != Register.None)
                    {
                        if (receiver != null && receiver.Type.EndsWith("[]", StringComparison.Ordinal) && width == 8 &&
                            offset == 32 && i.MemoryIndexScale == 8 && Read(i.MemoryIndex) is { } index)
                            return Node("at", receiver.Type[..^2], receiver, index, site: site);
                        return null;
                    }
                    if (replay && fields[site].ToArray() is [var read] && Width(read.Type) == width)
                        return BoundRead(read, read.Receiver);
                    return Member(receiver, i.MemoryDisplacement64, width);
                }
                Value? Operand(int n) => i.GetOpKind(n) switch
                {
                    OpKind.Register => Read(i.GetOpRegister(n)), OpKind.Memory => Memory(),
                    _ when Amd64.TryGetImmediate(i, n, out ulong k) => Number(unchecked((int)k)), _ => null
                };

                if (i.FlowControl is FlowControl.Call or FlowControl.IndirectCall || block.Edges is [{ Kind: "tail call" }] && i == blocks[block.Start].Instructions[^1])
                {
                    var call = calls[site].ToArray() is [var single] ? single : null;
                    string? target = call == null ? null : ValueOriginParity.Target(call);
                    string? type = call?.Result?.Type;
                    var slots = call?.Arguments ?? [];
                    if (type == null && i.Code == Code.Call_rel32_64 && s[Reg(Register.R8)] is { Op: "slot" } slot &&
                        metadata?.InstanceTarget(int.Parse(slot.Name), i.NearBranchTarget) is { Parameters: [Int] } spec)
                    {
                        target = spec.ToString();
                        type = spec.Result;
                        slots = [new(0, "receiver", "", null), new(1, "parameter", Int, null)];
                    }
                    int? buffer = null;
                    Value? value = null;
                    if (target != null)
                    {
                        target = CalleeEquivalence.NormalizeBcl(target);
                        if (facts != null) facts.Calls[site] = target;
                        List<Value?> args = [];
                        int parameter = 0;
                        foreach (var a in slots)
                        {
                            var location = abi.Argument(a.Position, a.Type is Float or Double);
                            var v = location.Register != Register.None ? ReadAbi(location.Register, a.Type) : null;
                            if (a.Role == "result") { buffer = Address(v); continue; }
                            if (Address(v) is int at) v = s[at];
                            if (v?.Op == "address") v = v.A;
                            args.Add(v);
                            if (a.Role != "receiver") facts?.Uses.Add(new(site, target + " #" + parameter++, v));
                        }
                        if (facts != null) facts.Inputs[site] = [.. args];
                        if (type != null) value = Call(target, type, [.. args], site);
                    }
                    facts?.Barriers.Add(site);
                    foreach (var r in abi.VolatileRegisters) s[Reg(r)] = null;
                    s[Flags] = null;
                    if (target == "mscorlib.dll!System.Decimal::op_Implicit(System.Int32)->System.Decimal" &&
                        buffer is int output && Address(s[Reg(Register.RSP)]) is int sp)
                    {
                        Forget(sp, 32);
                        Forget(output, 16);
                    }
                    else Forget();
                    if (buffer is int dst && type == Decimal)
                    {
                        s[dst] = value;
                        s[Reg(Register.RAX)] = Pointer(dst);
                    }
                    else if (call?.Result?.Indirect != true && type != "System.Void")
                        s[Reg(type is Float or Double ? Register.XMM0 : Register.RAX)] = value;
                    if (call?.IsRuntimeHelper == true && allocations[$"new:{site:X}"].ToArray() is [var ctor])
                        s[Reg(Register.RAX)] = new("allocation", ctor.Arguments[0].Value!.Text, ValueOriginParity.Target(ctor)!, Site: site);
                    if (m == Mnemonic.Jmp) facts?.Uses.Add(new(site, "return", value));
                    continue;
                }
                if (i.FlowControl == FlowControl.Return)
                {
                    facts?.Returns.Add(site);
                    if (resultType != "System.Void")
                        facts?.Uses.Add(new(site, "return", ReadAbi(resultType is Float or Double ? Register.XMM0 : Register.RAX, resultType)));
                    continue;
                }
                if (i.FlowControl == FlowControl.ConditionalBranch)
                {
                    if (!body.Predicates.Any(p => p.Site == site && p.IsNullTrap)) facts?.Branch(block, Condition(m, s[Flags]));
                    continue;
                }
                if (i.FlowControl == FlowControl.UnconditionalBranch || m == Mnemonic.Nop) continue;
                var dstReg = i.Op0Register;
                var left = i.OpCount > 0 ? Operand(0) : null;
                var right = i.OpCount > 1 ? Operand(1) : null;
                Value? next = null, flags = null, high = null;
                bool move = m is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Movd or Mnemonic.Movq or
                    Mnemonic.Movaps or Mnemonic.Movups or Mnemonic.Movdqa or Mnemonic.Movdqu or Mnemonic.Movapd or Mnemonic.Movupd;
                if (m == Mnemonic.Movzx && right is { Op: "number", Type: "System.Byte" or "System.UInt16" })
                    next = new("number", Int, right.Name);
                else if (move || m is Mnemonic.Movzx or Mnemonic.Movsxd) next = right;
                else if (m is Mnemonic.Cmp or Mnemonic.Comiss or Mnemonic.Comisd or Mnemonic.Ucomiss or Mnemonic.Ucomisd)
                    flags = right == null ? null : Node("flags", "", left, right, m switch
                    {
                        Mnemonic.Comiss or Mnemonic.Ucomiss => Float,
                        Mnemonic.Comisd or Mnemonic.Ucomisd => Double,
                        _ => ""
                    });
                else if (m == Mnemonic.Test && i.Op0Kind == OpKind.Register && dstReg == i.Op1Register)
                    flags = Node("flags", "", left, Number(0), "test");
                else if (m == Mnemonic.Xor && dstReg != Register.None && dstReg == i.Op1Register)
                    next = Number(0);
                else if (m == Mnemonic.Lea)
                {
                    if (address.HasValue) next = Pointer(address.Value);
                    else if (dstReg.IsGPR64() && i.MemoryIndex == Register.None)
                        next = Node("address", "", Member(receiver, i.MemoryDisplacement64, 0));
                    else if (dstReg.IsGPR32())
                    {
                        var index = Read(i.MemoryIndex);
                        if (i.MemoryIndexScale > 1) index = Binary("*", index, Number(i.MemoryIndexScale));
                        next = i.MemoryBase == Register.None ? index : i.MemoryIndex == Register.None ? receiver : Binary("+", receiver, index);
                        if (offset != 0) next = Binary("+", next, Number((int)offset));
                    }
                }
                else if (m is Mnemonic.Push or Mnemonic.Pop || dstReg == Register.RSP)
                {
                    int? sp = Address(s[Reg(Register.RSP)]);
                    if (sp != null && (m is Mnemonic.Push or Mnemonic.Pop || m is Mnemonic.Add or Mnemonic.Sub && right?.Op == "number"))
                    {
                        int delta = m == Mnemonic.Push ? -8 : m == Mnemonic.Pop ? 8 : (m == Mnemonic.Sub ? -1 : 1) * int.Parse(right!.Name);
                        s[Reg(Register.RSP)] = Pointer(sp.Value + delta);
                        if (m == Mnemonic.Push) Forget(sp.Value - 8, 8);
                        if (m == Mnemonic.Pop) s[Reg(dstReg)] = null;
                        if (i.RflagsModified != 0) s[Flags] = null;
                        continue;
                    }
                }
                else if (m == Mnemonic.Add && Amd64.FieldOffset(i) is ulong d)
                    next = Node("address", "", Member(left, d, 0));
                else if (m is Mnemonic.Add or Mnemonic.Addss or Mnemonic.Addsd) next = Binary("+", left, right);
                else if (m is Mnemonic.Sub or Mnemonic.Subss or Mnemonic.Subsd) next = Binary("-", left, right);
                else if (m is Mnemonic.Inc or Mnemonic.Dec) next = Binary(m == Mnemonic.Inc ? "+" : "-", left, Number(1));
                else if (m is Mnemonic.Mulss or Mnemonic.Mulsd) next = Binary("*", left, right);
                else if (m is Mnemonic.Divss or Mnemonic.Divsd) next = Binary("/", left, right);
                else if (m is Mnemonic.Imul or Mnemonic.Mul && i.OpCount == 1 && dstReg.IsGPR32())
                {
                    var acc = Read(Register.EAX);
                    if (acc is { Op: "number" } && left?.Type == (m == Mnemonic.Imul ? Int : UInt))
                        high = Node("high", Int, left, name: m == Mnemonic.Imul ? acc.Name : unchecked((uint)int.Parse(acc.Name)).ToString());
                }
                else if (m == Mnemonic.Imul && dstReg.IsGPR32()) next = i.OpCount == 3 ? Binary("*", right, Operand(2)) : Binary("*", left, right);
                else if (m == Mnemonic.Shl) next = Binary("<<", left, right);
                else if (m is Mnemonic.Sar or Mnemonic.Shr && left != null && right?.Op == "number")
                {
                    if (left.Op == "high" && m == Mnemonic.Sar) next = Node("shift", Int, left, name: right.Name);
                    if (left.Op == "high" && m == Mnemonic.Shr && left.A?.Type == UInt) next = Reciprocal(left, int.Parse(right.Name), false);
                    if (m == Mnemonic.Shr && right.Name == "31") next = Node("sign", Int, left);
                }
                else if (m is Mnemonic.Cvttss2si or Mnemonic.Cvttsd2si && dstReg.IsGPR32()) next = Node(Int, Int, right);
                else if (m == Mnemonic.Neg && dstReg.IsGPR32() && left?.Type == Int) next = Node("neg", Int, left);
                else if (m is Mnemonic.Xorps or Mnemonic.Xorpd)
                {
                    if (dstReg == i.Op1Register) next = Real(0, m == Mnemonic.Xorps ? Float : Double);
                    else if (left?.Type == Float && layout.SingleSignMasks.Contains(site) ||
                        left?.Type == Double && layout.DoubleSignMasks.Contains(site)) next = Node("neg", left.Type, left);
                }
                else if (m is Mnemonic.Cvtsi2ss or Mnemonic.Cvtdq2ps or Mnemonic.Cvtsi2sd)
                {
                    string type = m == Mnemonic.Cvtsi2sd ? Double : Float;
                    next = Node(type, type, right);
                }
                else if (dstReg.IsGPR8()) next = Condition(m, s[Flags]);

                if (m is Mnemonic.Neg or Mnemonic.Dec && dstReg.IsGPR32() && next?.Type == Int)
                    flags = Node("flags", "", next, Number(0), "sign");
                var uses = info.GetInfo(i);
                foreach (var memory in uses.GetUsedMemory())
                    if (memory.Access is not (OpAccess.Read or OpAccess.CondRead or OpAccess.NoMemAccess))
                    {
                        Forget(address, width);
                        if (address is int at && move && right != null && Width(right.Type) == width) s[at] = right;
                        else if (move && left?.Op == "field")
                        {
                            facts?.Stores.Add(new(site, left, right));
                            facts?.Uses.Add(new(site, "write " + left.Text, right));
                        }
                        else facts?.Barriers.Add(site);
                    }
                foreach (var r in uses.GetUsedRegisters())
                    if (r.Access is not (OpAccess.Read or OpAccess.CondRead)) s[Reg(r.Register)] = null;
                if (i.RflagsModified != 0) s[Flags] = flags;
                if (dstReg.IsGPR8() || dstReg.IsGPR16())
                {
                    if (next is { Op: "number", Type: Int })
                        next = new("number", dstReg.IsGPR8() ? "System.Byte" : "System.UInt16", next.Name);
                    else if (next != null && Width(next.Type) != dstReg.GetSize()) next = null;
                }
                if (dstReg != Register.None && next != null && dstReg is not (Register.AH or Register.BH or Register.CH or Register.DH))
                    s[Reg(dstReg)] = next;
                if (high != null) s[Reg(Register.RDX)] = high;
            }
        }
        Flow flow = new(body.Flow, body.Entry, Step);
        return replay || flow.Solve(initial) ? flow : null;
    }
}

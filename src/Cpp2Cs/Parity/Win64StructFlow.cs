using Iced.Intel;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

sealed class Win64StructFlow(MethodContract body, string type, int size)
{
    record Part(string Source, int Offset, int Width);
    record Address(string Source, int Offset = 0, int? ResultSlot = null, bool CallResult = false);

    readonly Dictionary<Register, Address> pointers = [];
    readonly Dictionary<Register, Part> values = [];
    readonly Dictionary<int, Part> stack = [];
    readonly Dictionary<int, Part> output = [];
    readonly InstructionInfoFactory info = new();
    readonly Win64 abi = new();

    void Start()
    {
        foreach (var input in body.Layout!.Inputs.Where(i => i.Type == type))
        {
            if (Win64.HiddenBuffer(size)) pointers[input.Register] = new(input.Origin);
            else values[input.Register] = new(input.Origin, 0, size);
        }
    }

    string? Whole(Dictionary<int, Part> parts, int start)
    {
        string? source = null;
        for (int n = 0; n < size;)
        {
            if (!parts.TryGetValue(start + n, out var part) || part.Width <= 0 || n + part.Width > size ||
                part.Source != "zero" && part.Offset != n || source != null && source != part.Source) return null;
            source = part.Source;
            n += part.Width;
        }
        return source;
    }

    string? At(Register reg)
    {
        if (!Win64.HiddenBuffer(size))
            return values.TryGetValue(reg, out var part) && part.Width >= size && part.Offset == 0 ? part.Source : null;
        if (!pointers.TryGetValue(reg, out var address)) return null;
        return address.Source switch
        {
            "stack" => Whole(stack, address.Offset),
            "result" => Whole(output, 0),
            _ => address.Source
        };
    }

    internal static string? Argument(MethodContract body, CallSite call, BoundArgument arg)
    {
        if (body.Layout?.Sizes.TryGetValue(arg.Type, out int size) != true || arg.Position is < 0 or >= 4 ||
            body.Blocks.FirstOrDefault(b => b.Instructions.Any(i => i.IP == call.Site)) is not { } use) return null;
        var parents = body.Blocks.SelectMany(b => b.Edges.Select(e => (e.Target, Block: b))).ToLookup(x => x.Target, x => x.Block);
        Stack<BasicBlock> path = [];
        HashSet<ulong> seen = [];
        var block = use;
        while (seen.Add(block.Start))
        {
            path.Push(block);
            if (block.Start == body.Entry) break;
            if (parents[block.Start].ToArray() is not [var parent]) return null;
            block = parent;
        }
        if (block.Start != body.Entry || parents.Contains(body.Entry)) return null;
        var flow = new Win64StructFlow(body, arg.Type, size);
        flow.Start();
        foreach (var step in path)
        foreach (var op in step.Instructions)
        {
            if (op.IP == call.Site) return flow.At(flow.abi.Argument(arg.Position, false).Register);
            flow.Apply(op);
        }
        return null;
    }

    internal static string? Returned(MethodContract body, ulong arm, string type, int size)
    {
        var flow = new Win64StructFlow(body, type, size);
        flow.Start();
        var blocks = body.Blocks.ToDictionary(b => b.Start);
        HashSet<ulong> seen = [];
        ulong next = body.Entry;
        while (seen.Add(next) && blocks.TryGetValue(next, out var block))
        {
            foreach (var op in block.Instructions)
            {
                if (op.Mnemonic == Mnemonic.Ret)
                {
                    if (!seen.Contains(arm) || Win64.HiddenBuffer(size) &&
                        flow.pointers.GetValueOrDefault(Register.RAX)?.Source != "result") return null;
                    return flow.At(Register.RAX);
                }
                flow.Apply(op);
            }
            if (next == body.Entry && block.Edges.Any(e => e.Target == arm)) next = arm;
            else if (block.Edges is [var edge]) next = edge.Target;
            else return null;
        }
        return null;
    }

    void Apply(Instruction op)
    {
        if (op.Mnemonic == Mnemonic.Call)
        {
            // An escaped stack address can alias any spill. Keep no copied bytes across a call.
            var buffer = pointers.GetValueOrDefault(abi.HiddenBufferRegister);
            stack.Clear();
            output.Clear();
            values.Clear();
            foreach (var reg in abi.VolatileRegisters) pointers.Remove(reg);
            foreach (var reg in pointers.Where(p => p.Value.Source != "result").Select(p => p.Key).ToArray()) pointers.Remove(reg);
            if (body.Calls.FirstOrDefault(c => c.Site == op.IP) is { Result: { } result } call &&
                result.Type == type && Target(call) is string name && result.Indirect == Win64.HiddenBuffer(size))
            {
                if (!result.Indirect) values[result.Register] = new(name, 0, size);
                else if (buffer?.Source == "result")
                {
                    pointers[Register.RAX] = buffer;
                    output[0] = new(name, 0, size);
                }
                else if (buffer?.Source == "stack")
                {
                    pointers[Register.RAX] = new(name, ResultSlot: buffer.Offset, CallResult: true);
                    stack[buffer.Offset] = new(name, 0, size);
                }
                else if (result.Buffer?.Kind == "buffer") pointers[Register.RAX] = new(name, CallResult: true);
            }
            return;
        }

        bool copy = op.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Movaps or
            Mnemonic.Movups or Mnemonic.Movdqu or Mnemonic.Movdqa or Mnemonic.Movq;
        bool plain = op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None && op.MemoryDisplacement64 <= int.MaxValue - 256;
        int offset = (int)op.MemoryDisplacement64;
        var address = op.MemoryBase == Register.RSP ? new Address("stack") : pointers.GetValueOrDefault(op.MemoryBase);
        int width = op.Op0Kind == OpKind.Memory || op.Op1Kind == OpKind.Memory ? op.MemorySize.GetSize() :
            op.Mnemonic switch { Mnemonic.Movss => 4, Mnemonic.Movsd or Mnemonic.Movq => 8, _ => op.Op0Register.GetSize() };
        Part? value = null;
        Address? pointer = null;
        if (op.Mnemonic == Mnemonic.Lea && plain && op.MemoryBase == Register.RSP && op.Op0Register.GetSize() == 8)
            pointer = new("stack", offset);
        else if (op.Mnemonic is Mnemonic.Xor or Mnemonic.Xorps or Mnemonic.Pxor or Mnemonic.Xorpd &&
            op.Op0Kind == OpKind.Register && op.Op0Register == op.Op1Register)
            value = new("zero", 0, width);
        else if (copy && op.Op1Kind == OpKind.Register && op.Op1Register is not (Register.AH or Register.BH or Register.CH or Register.DH))
        {
            var source = op.Op1Register.GetFullRegister();
            if (width == 8 && op.Mnemonic == Mnemonic.Mov) pointer = pointers.GetValueOrDefault(source);
            if (values.TryGetValue(source, out var part) && part.Width >= width) value = part with { Width = width };
        }
        else if (copy && op.Op1Kind == OpKind.Memory && plain && address != null)
        {
            if (address.Source == "stack")
            {
                if (stack.TryGetValue(address.Offset + offset, out var part) && part.Width == width) value = part;
            }
            else if (address.Source != "result" && offset + width <= size) value = new(address.Source, offset, width);
        }
        else if (op.Mnemonic == Mnemonic.Mov && op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or
            OpKind.Immediate32 or OpKind.Immediate32to64 or OpKind.Immediate64 && op.GetImmediate(1) == 0)
            value = new("zero", 0, width);

        var used = info.GetInfo(op);
        foreach (var r in used.GetUsedRegisters())
        {
            if (r.Access is OpAccess.Read or OpAccess.CondRead) continue;
            var reg = r.Register.GetFullRegister();
            pointers.Remove(reg);
            values.Remove(reg);
            if (reg == Register.RSP)
            {
                stack.Clear();
                foreach (var key in pointers.Where(p => p.Value.Source == "stack" || p.Value.CallResult)
                    .Select(p => p.Key).ToArray()) pointers.Remove(key);
            }
        }
        if (op.Mnemonic == Mnemonic.Push) return;
        if (used.GetUsedMemory().Any(m => m.Access is not (OpAccess.Read or OpAccess.CondRead)))
        {
            if (!plain || op.Op0Kind != OpKind.Memory || width <= 0 || op.MemoryBase != Register.RSP && address?.Source != "result")
            {
                output.Clear();
                stack.Clear();
                pointers.Clear();
                return;
            }
            if (op.MemoryBase == Register.RSP)
            {
                foreach (var (reg, pointerValue) in pointers.ToArray())
                    if (pointerValue.CallResult && (pointerValue.ResultSlot is not int slot ||
                        offset < slot + size && slot < offset + width)) pointers.Remove(reg);
            }
            var parts = op.MemoryBase == Register.RSP ? stack : output;
            foreach (int key in parts.Where(p => p.Key < offset + width && offset < p.Key + p.Value.Width).Select(p => p.Key).ToArray())
                parts.Remove(key);
            if (value != null) parts[offset] = value;
        }
        if (op.Op0Kind != OpKind.Register || op.Op0Register is Register.AH or Register.BH or Register.CH or Register.DH) return;
        var dest = op.Op0Register.GetFullRegister();
        if (pointer != null) pointers[dest] = pointer;
        if (value != null) values[dest] = value;
    }
}

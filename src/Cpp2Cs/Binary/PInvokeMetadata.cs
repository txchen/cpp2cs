using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Iced.Intel;

namespace Cpp2Cs;

public sealed record PInvokeInfo(string Module, string EntryPoint, CallingConvention CallingConvention, CharSet CharSet, bool? SetLastError)
{
    public bool ExactSpelling { get; init; }

    internal MethodImportAttributes Attributes => (MethodImportAttributes)((int)CallingConvention << 8) |
        (CharSet switch
        {
            CharSet.Ansi => MethodImportAttributes.CharSetAnsi,
            CharSet.Unicode => MethodImportAttributes.CharSetUnicode,
            _ => 0
        }) |
        (ExactSpelling ? MethodImportAttributes.ExactSpelling : 0) |
        ((SetLastError ?? throw new InvalidDataException("P/Invoke last-error behavior is unresolved.")) ? MethodImportAttributes.SetLastError : 0);

    internal bool Matches(PInvokeInfo declared) =>
        (this with { SetLastError = declared.SetLastError }) == declared &&
        (SetLastError == null || SetLastError == declared.SetLastError);

    internal static PInvokeInfo? From(Microsoft.CodeAnalysis.IMethodSymbol? method) =>
        method?.GetDllImportData() is { ModuleName: { } module } data
            ? new(module, data.EntryPointName ?? method.Name, data.CallingConvention, data.CharacterSet, data.SetLastError)
                { ExactSpelling = data.ExactSpelling }
            : null;

    internal string Describe() => $"P/Invoke {JsonSerializer.Serialize(Module)}!{JsonSerializer.Serialize(EntryPoint)} " +
        $"CallingConvention={CallingConvention} CharSet={CharSet} ExactSpelling={ExactSpelling} SetLastError={SetLastError?.ToString() ?? "unresolved"}";
}

static class PInvokeMetadata
{
    static readonly Encoding WideString = new UnicodeEncoding(false, false, true);
    static readonly Encoding NarrowString = new UTF8Encoding(false, true);
    static readonly Register[] Win64Volatile = [Register.RAX, Register.RCX, Register.RDX, Register.R8, Register.R9, Register.R10, Register.R11];
    static readonly Register[] SysVVolatile = [Register.RAX, Register.RCX, Register.RDX, Register.RSI, Register.RDI, Register.R8, Register.R9, Register.R10, Register.R11];

    public static PInvokeInfo? For(IBinaryImage image, Instruction[] instructions, Func<ulong, bool?> storesLastError) =>
        image.Format == BinaryFormat.Elf64SysV
            ? Read(image, instructions, new SysV().Argument(0, false).Register, SysVVolatile, NarrowString, storesLastError)
            : Read(image, instructions, new Win64().Argument(0, false).Register, Win64Volatile, WideString, storesLastError);

    public static PInvokeInfo? Win64(IBinaryImage image, Instruction[] instructions, Func<ulong, bool?> storesLastError) =>
        Read(image, instructions, new Win64().Argument(0, false).Register, Win64Volatile, WideString, storesLastError);

    static PInvokeInfo? Read(IBinaryImage image, Instruction[] instructions, Register argument, Register[] volatileRegisters,
        Encoding moduleEncoding, Func<ulong, bool?> storesLastError)
    {
        if (instructions.Length is 0 or > 1024) return null;
        var byAddress = instructions.ToDictionary(op => op.IP);
        var branchTargets = instructions.Where(op => op.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch)
            .Select(op => op.NearBranchTarget).ToHashSet();
        var info = new InstructionInfoFactory();
        Dictionary<Register, byte[]> values = [];
        Dictionary<Register, long> pointers = [];
        Dictionary<long, byte> stack = [];
        ulong next = 0;
        PInvokeInfo? result = null;

        long? Address(Instruction op) =>
            op.SegmentPrefix == Register.None && op.MemoryIndex == Register.None && pointers.TryGetValue(op.MemoryBase, out long offset)
                ? offset + (int)op.MemoryDisplacement64 : null;
        bool ReadStack(long offset, Span<byte> bytes)
        {
            for (int i = 0; i < bytes.Length; i++)
                if (!stack.TryGetValue(offset + i, out bytes[i])) return false;
            return true;
        }

        foreach (var op in instructions)
        {
            if (next != op.IP || branchTargets.Contains(op.IP))
            {
                values.Clear();
                pointers.Clear();
                pointers[Register.RSP] = 0;
                stack.Clear();
            }
            next = op.NextIP;
            if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
            {
                if (op.FlowControl == FlowControl.Call && pointers.TryGetValue(argument, out long position) && Executable(image, op.NearBranchTarget))
                {
                    // The two StringView fields use 64-bit pointers and lengths. The final bool is one byte.
                    Span<byte> fields = new byte[45];
                    if (ReadStack(position, fields) && Arguments(image, fields, moduleEncoding) is { } import &&
                        Invocation(image, op.NextIP, byAddress, volatileRegisters) is { } nativeCall)
                    {
                        import = import with { SetLastError = LastErrorAfter(nativeCall, byAddress, storesLastError) };
                        if (result != null && result != import) return null;
                        result = import;
                    }
                }
                values.Clear();
                foreach (var register in pointers.Keys.Where(register => register != Register.RSP && register != Register.RBP).ToArray()) pointers.Remove(register);
                stack.Clear();
                continue;
            }

            var instruction = info.GetInfo(op);
            long? address = Address(op);
            var destination = op.Op0Kind == OpKind.Register ? op.Op0Register.GetFullRegister() : Register.None;
            int width = op.Op0Kind == OpKind.Memory ? op.MemorySize.GetSize() : op.Op0Register.GetSize();
            byte[]? value = null;
            long? pointer = null;
            if (op.Mnemonic is Mnemonic.Mov or Mnemonic.Movaps or Mnemonic.Movups or Mnemonic.Movdqa or Mnemonic.Movdqu &&
                width is 1 or 2 or 4 or 8 or 16)
            {
                if (op.Op1Kind == OpKind.Register)
                {
                    value = values.GetValueOrDefault(op.Op1Register.GetFullRegister());
                    if (op.Op1Register is not (Register.AH or Register.BH or Register.CH or Register.DH) &&
                        value?.Length >= width) value = value[..width];
                    else value = null;
                    if (width == 8 && pointers.TryGetValue(op.Op1Register, out long source)) pointer = source;
                }
                else if (Immediate(op.Op1Kind)) value = Integer(op.GetImmediate(1), width);
                else if (op.Op1Kind == OpKind.Memory)
                {
                    value = new byte[width];
                    if (op.IsIPRelativeMemoryOperand && op.SegmentPrefix == Register.None)
                    {
                        try { image.Read(op.IPRelativeMemoryAddress, width, SectionCharacteristics.MemRead, true).CopyTo(value); }
                        catch (InvalidDataException) { value = null; }
                    }
                    else if (address is not long source || !ReadStack(source, value)) value = null;
                }
            }
            else if (op.Mnemonic == Mnemonic.Lea && width == 8)
            {
                if (op.IsIPRelativeMemoryOperand && op.SegmentPrefix == Register.None) value = Integer(op.IPRelativeMemoryAddress, 8);
                else pointer = address;
            }
            else if ((op.Mnemonic is Mnemonic.Xor or Mnemonic.Pxor or Mnemonic.Xorps) && destination != Register.None &&
                op.Op1Kind == OpKind.Register && op.Op0Register == op.Op1Register && width is 4 or 8 or 16)
                value = new byte[width];

            long? updatedStack = null;
            if (pointers.TryGetValue(Register.RSP, out long rsp))
            {
                if (op.Op0Register == Register.RSP && op.Mnemonic is Mnemonic.Add or Mnemonic.Sub && Immediate(op.Op1Kind))
                    updatedStack = rsp + (op.Mnemonic == Mnemonic.Sub ? -1L : 1L) * (int)op.GetImmediate(1);
                else if (op.Mnemonic == Mnemonic.Push) updatedStack = rsp - 8;
                else if (op.Mnemonic == Mnemonic.Pop && op.Op0Register != Register.RSP) updatedStack = rsp + 8;
            }

            foreach (var used in instruction.GetUsedRegisters())
            {
                if (!Writes(used.Access)) continue;
                values.Remove(used.Register.GetFullRegister());
                pointers.Remove(used.Register.GetFullRegister());
            }
            if (updatedStack is long sp) pointers[Register.RSP] = sp;
            if (destination != Register.None)
            {
                if (value != null && (width >= 4 || destination.GetSize() == 8 && op.Op0Register is not (Register.AH or Register.BH or Register.CH or Register.DH)))
                {
                    if (width == 4 && destination.GetSize() == 8) Array.Resize(ref value, 8);
                    values[destination] = value;
                }
                if (pointer is long offset) pointers[destination] = offset;
            }
            if (op.Mnemonic == Mnemonic.Push && updatedStack is long pushed)
                for (int i = 0; i < 8; i++) stack.Remove(pushed + i);
            else if (instruction.GetUsedMemory().Any(used => Writes(used.Access)))
            {
                if (address is long start && op.Op0Kind == OpKind.Memory && width > 0)
                    for (int i = 0; i < width; i++)
                    {
                        if (value != null) stack[start + i] = value[i];
                        else stack.Remove(start + i);
                    }
                else if (!op.IsIPRelativeMemoryOperand) stack.Clear();
            }
            if (op.FlowControl is not (FlowControl.Next or FlowControl.ConditionalBranch)) next = 0;
        }
        return result;
    }

    static PInvokeInfo? Arguments(IBinaryImage image, ReadOnlySpan<byte> fields, Encoding moduleEncoding)
    {
        uint convention = BinaryPrimitives.ReadUInt32LittleEndian(fields[32..]);
        uint charset = BinaryPrimitives.ReadUInt32LittleEndian(fields[36..]);
        int size = BinaryPrimitives.ReadInt32LittleEndian(fields[40..]);
        if (convention > 4 || charset > 2 || size < -1 || fields[44] > 1) return null;
        try
        {
            string? module = StringView(image, fields, moduleEncoding);
            string? entry = StringView(image, fields[16..], NarrowString);
            if (module == null || entry == null) return null;
            return new(module, entry, (CallingConvention)(convention + 1),
                charset switch { 0 => CharSet.Ansi, 1 => CharSet.Unicode, _ => CharSet.None }, false)
            { ExactSpelling = fields[44] == 1 };
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException) { return null; }
    }

    static string? StringView(IBinaryImage image, ReadOnlySpan<byte> fields, Encoding encoding)
    {
        ulong address = BinaryPrimitives.ReadUInt64LittleEndian(fields);
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(fields[8..]);
        if (length is 0 or > 4096) return null;
        int width = encoding == WideString ? 2 : 1;
        var bytes = image.Read(address, (int)length * width, SectionCharacteristics.MemRead, true);
        string text = encoding.GetString(bytes);
        return text.Any(char.IsControl) || string.IsNullOrWhiteSpace(text) ? null : text;
    }

    static Instruction? Invocation(IBinaryImage image, ulong ip, Dictionary<ulong, Instruction> instructions, Register[] volatileRegisters)
    {
        var info = new InstructionInfoFactory();
        HashSet<Register> resolved = [Register.RAX];
        HashSet<ulong> cache = [];
        for (int n = 0; n < 64 && instructions.TryGetValue(ip, out var op); n++)
        {
            ip = op.NextIP;
            bool fromCache = op.IsIPRelativeMemoryOperand && op.SegmentPrefix == Register.None && cache.Contains(op.IPRelativeMemoryAddress);
            if (op.FlowControl is FlowControl.IndirectCall or FlowControl.IndirectBranch &&
                (op.Op0Kind == OpKind.Register && resolved.Contains(op.Op0Register) || op.Op0Kind == OpKind.Memory && fromCache))
                return op;
            if (op.FlowControl == FlowControl.UnconditionalBranch) { ip = op.NearBranchTarget; continue; }
            if (op.FlowControl is not (FlowControl.Next or FlowControl.Call or FlowControl.IndirectCall)) break;
            bool fromResult = op.Mnemonic == Mnemonic.Mov && op.Op1Kind == OpKind.Register && resolved.Contains(op.Op1Register);
            if (op.Code == Code.Mov_rm64_r64 && op.IsIPRelativeMemoryOperand && op.SegmentPrefix == Register.None)
            {
                cache.Remove(op.IPRelativeMemoryAddress);
                if (fromResult && image.IsWritableRange(op.IPRelativeMemoryAddress, 8)) cache.Add(op.IPRelativeMemoryAddress);
            }
            foreach (var used in info.GetInfo(op).GetUsedRegisters())
                if (Writes(used.Access)) resolved.Remove(used.Register.GetFullRegister());
            if (op.Code is Code.Mov_r64_rm64 or Code.Mov_rm64_r64 && op.Op0Kind == OpKind.Register &&
                (fromResult || op.Op1Kind == OpKind.Memory && fromCache)) resolved.Add(op.Op0Register);
            if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall) resolved.ExceptWith(volatileRegisters);
        }
        return null;
    }

    static bool? LastErrorAfter(Instruction call, Dictionary<ulong, Instruction> instructions, Func<ulong, bool?> storesLastError)
    {
        if (call.FlowControl == FlowControl.IndirectBranch) return false;
        var info = new InstructionInfoFactory();
        int budget = 32;
        Dictionary<(ulong, bool), bool?> answers = [];
        bool? Follow(ulong ip, bool stored)
        {
            var key = (ip, stored);
            if (answers.TryGetValue(key, out var answer)) return answer;
            if (--budget < 0 || !instructions.TryGetValue(ip, out var op)) return null;
            answers[key] = null;
            answer = op.FlowControl switch
            {
                FlowControl.Return when op.Mnemonic == Mnemonic.Ret => stored,
                FlowControl.Next when op.SegmentPrefix is not (Register.GS or Register.FS) =>
                    stored && WritesNonStackMemory(info, op) ? null : Follow(op.NextIP, stored),
                FlowControl.Call => storesLastError(op.NearBranchTarget) is bool stores
                    ? stored ? (stores ? null : Follow(op.NextIP, true)) : Follow(op.NextIP, stores)
                    : null,
                FlowControl.UnconditionalBranch => instructions.ContainsKey(op.NearBranchTarget)
                    ? Follow(op.NearBranchTarget, stored)
                    : stored
                        ? (storesLastError(op.NearBranchTarget) == false ? true : null)
                        : storesLastError(op.NearBranchTarget),
                FlowControl.ConditionalBranch => Agree(Follow(op.NextIP, stored), Follow(op.NearBranchTarget, stored)),
                _ => null
            };
            return answers[key] = answer;
        }
        return Follow(call.NextIP, false);
    }

    static bool WritesNonStackMemory(InstructionInfoFactory info, Instruction op) =>
        info.GetInfo(op).GetUsedMemory().Any(memory => Writes(memory.Access) &&
            (memory.Base != Register.RSP || memory.Index != Register.None || memory.Segment != Register.SS));

    static bool? Agree(bool? first, bool? second) => first == second ? first : null;

    enum TlsValue { Unknown, Error, Vector, Index, Root, PageIndex, SlotIndex, Page, Data }

    static ulong? ImportSlot(IBinaryImage image, ulong[] entries, Instruction call)
    {
        if (call.FlowControl == FlowControl.Call)
        {
            if (RuntimeExports.Instructions(image, call.NearBranchTarget, entries, limit: 1) is not
                [{ Code: Code.Jmp_rm64 } thunk]) return null;
            call = thunk;
        }
        return call.IsIPRelativeMemoryOperand && call.SegmentPrefix == Register.None ? call.IPRelativeMemoryAddress : null;
    }

    internal static bool? StoresWin64LastError(IBinaryImage image, ulong[] entries, ulong address,
        HashSet<ulong> lastErrorImports, HashSet<ulong> tlsImports)
    {
        var info = new InstructionInfoFactory();
        int blocks = 12;
        bool? Follow(ulong start, Dictionary<Register, (TlsValue Kind, ulong Source)> values, bool stored, bool tlsLookup)
        {
            if (--blocks < 0) return null;
            var code = RuntimeExports.Instructions(image, start, entries, indirectCalls: true, limit: 24);
            foreach (var op in code)
            {
                (TlsValue Kind, ulong Source) Value(Register register) => values.GetValueOrDefault(register.GetFullRegister());
                if (op.FlowControl == FlowControl.Return && op.Mnemonic == Mnemonic.Ret) return stored;
                if (op.FlowControl == FlowControl.UnconditionalBranch) return Follow(op.NearBranchTarget, values, stored, tlsLookup);
                if (op.FlowControl == FlowControl.ConditionalBranch)
                {
                    bool? fallthrough = Follow(op.NextIP, new(values), stored, tlsLookup);
                    return fallthrough.HasValue ? Agree(fallthrough, Follow(op.NearBranchTarget, values, stored, tlsLookup)) : null;
                }
                if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
                {
                    if (ImportSlot(image, entries, op) is not ulong slot) return null;
                    foreach (var register in Win64Volatile) values.Remove(register);
                    if (lastErrorImports.Contains(slot))
                    {
                        if (!tlsLookup) values[Register.RAX] = (TlsValue.Error, 0);
                    }
                    else if (tlsImports.Contains(slot) && !tlsLookup && values.ContainsValue((TlsValue.Error, 0)))
                    {
                        tlsLookup = true;
                        values[Register.RAX] = (TlsValue.Root, 0);
                    }
                    else return null;
                    continue;
                }
                if (op.FlowControl != FlowControl.Next) return null;
                var use = info.GetInfo(op);
                if (use.GetUsedMemory().Any(memory => Writes(memory.Access) &&
                    (memory.Base != Register.RSP || memory.Index != Register.None || memory.Segment != Register.SS)))
                {
                    if (stored || op.Code != Code.Mov_rm32_r32 || op.Op0Kind != OpKind.Memory || op.MemoryIndex != Register.None ||
                        op.SegmentPrefix != Register.None || op.MemoryBase.GetSize() != 8 ||
                        Value(op.MemoryBase).Kind is not (TlsValue.Data or TlsValue.Root) || Value(op.Op1Register).Kind != TlsValue.Error)
                        return null;
                    stored = true;
                    continue;
                }
                if (use.GetUsedRegisters().Any(register => Writes(register.Access) && register.Register.GetFullRegister() == Register.RSP) &&
                    !AdjustsStack(op)) return null;
                if (op.Code == Code.Mov_rm64_r64 && op.Op0Kind == OpKind.Memory && op.MemoryBase == Register.RSP &&
                    op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None) continue;
                (TlsValue Kind, ulong Source) value = default;
                if (op.Mnemonic == Mnemonic.Mov && op.Op0Kind == OpKind.Register)
                {
                    if (op.Op1Kind == OpKind.Register && op.Op1Register.GetSize() >= 4)
                    {
                        value = Value(op.Op1Register);
                        if (op.Op0Register.GetSize() != 8 && value.Kind is TlsValue.Vector or TlsValue.Root or TlsValue.Page or TlsValue.Data)
                            value = default;
                    }
                    else if (op.SegmentPrefix == Register.GS && op.MemoryBase == Register.None && op.MemoryIndex == Register.None)
                    {
                        // The Windows TEB holds the TLS vector at GS:58h and LastErrorValue at GS:68h.
                        value = (op.MemoryDisplacement64, op.Op0Register.GetSize()) switch
                        {
                            (0x68, 4) when !tlsLookup => (TlsValue.Error, 0),
                            (0x58, 8) => (TlsValue.Vector, 0),
                            _ => default
                        };
                    }
                    else if (op.IsIPRelativeMemoryOperand && op.SegmentPrefix == Register.None && op.Op0Register.GetSize() == 4)
                        value = (TlsValue.Index, op.IPRelativeMemoryAddress);
                    else if (op.Code == Code.Mov_r64_rm64 && op.SegmentPrefix == Register.None && op.MemoryDisplacement64 == 0 &&
                        op.MemoryBase.GetSize() == 8 && op.MemoryIndexScale == 8)
                        value = (Value(op.MemoryBase), Value(op.MemoryIndex)) switch
                        {
                            ((TlsValue.Vector, _), (TlsValue.Index, _)) => (TlsValue.Data, 0),
                            ((TlsValue.Root, _), (TlsValue.PageIndex, var source)) => (TlsValue.Page, source),
                            ((TlsValue.Page, var page), (TlsValue.SlotIndex, var slot)) when page == slot => (TlsValue.Data, 0),
                            _ => default
                        };
                }
                // Unity splits the thread-static index into two 16-bit indexes.
                else if (op.Code == Code.Movzx_r32_rm16 && op.Op1Kind == OpKind.Register &&
                    Value(op.Op1Register) is (TlsValue.Index, var low))
                    value = (TlsValue.SlotIndex, low);
                else if (op.Code == Code.Shr_rm32_imm8 && op.Op0Kind == OpKind.Register && op.Immediate8 == 16 &&
                    Value(op.Op0Register) is (TlsValue.Index, var high))
                    value = (TlsValue.PageIndex, high);
                else if (op.Mnemonic is not (Mnemonic.Nop or Mnemonic.Endbr64 or Mnemonic.Add or Mnemonic.Sub or
                    Mnemonic.Push or Mnemonic.Pop or Mnemonic.Lea or Mnemonic.Xor or Mnemonic.Cmp or Mnemonic.Test)) return null;
                foreach (var register in use.GetUsedRegisters())
                    if (Writes(register.Access)) values.Remove(register.Register.GetFullRegister());
                if (value.Kind != TlsValue.Unknown) values[op.Op0Register.GetFullRegister()] = value;
            }
            return null;
        }
        return Follow(address, [], false, false);
    }

    static bool AdjustsStack(Instruction op) => op.Mnemonic == Mnemonic.Push ||
        op.Mnemonic == Mnemonic.Pop && op.Op0Kind == OpKind.Register && op.Op0Register != Register.RSP ||
        op.Op0Register == Register.RSP &&
            (op.Mnemonic is Mnemonic.Add or Mnemonic.Sub && Immediate(op.Op1Kind) ||
             op.Mnemonic == Mnemonic.Lea && op.MemoryBase == Register.RSP && op.MemoryIndex == Register.None);

    static bool Writes(OpAccess access) => access is not (OpAccess.Read or OpAccess.CondRead or OpAccess.NoMemAccess or OpAccess.None);
    static bool Immediate(OpKind kind) => kind is >= OpKind.Immediate8 and <= OpKind.Immediate32to64;
    static bool Executable(IBinaryImage image, ulong address)
    {
        try { image.Read(address, 1, SectionCharacteristics.MemExecute); return true; }
        catch (InvalidDataException) { return false; }
    }

    static byte[] Integer(ulong bits, int width)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, bits);
        return bytes[..width];
    }
}

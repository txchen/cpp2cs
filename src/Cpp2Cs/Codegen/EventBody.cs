using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

record EventProof(string BackingField, bool IsFieldLike, string? ExplicitBody);

static class EventBody
{
    public static EventProof? Prove(
        MethodContract contract,
        IMethodSymbol method,
        IBinaryImage pe,
        ulong? mark,
        ulong[] entries,
        RuntimeTypes runtime,
        ulong? staticFieldsOffset,
        Func<INamedTypeSymbol, ulong, IFieldSymbol?> fieldAt,
        Func<INamedTypeSymbol, ulong, IFieldSymbol?> staticFieldAt)
    {
        if (pe.Format != BinaryFormat.Pe64Win64 || !contract.CompleteExtent || contract.OpaqueHandler ||
            method.MethodKind is not (MethodKind.EventAdd or MethodKind.EventRemove) ||
            method.AssociatedSymbol is not IEventSymbol ev ||
            method.Parameters is not [{ RefKind: RefKind.None } valueParam] ||
            !SymbolEqualityComparer.Default.Equals(valueParam.Type, ev.Type) ||
            contract.Blocks.Length != 3 || contract.Calls.Length != 2)
            return null;

        bool isAdd = method.MethodKind == MethodKind.EventAdd;
        string operation = isAdd ? "Combine" : "Remove";
        string suffix = $"!System.Delegate::{operation}(System.Delegate,System.Delegate)->System.Delegate";
        var blocks = contract.Blocks.ToDictionary(b => b.Start);
        if (!blocks.TryGetValue(contract.Entry, out var setup) ||
            setup.Edges is not [{ Kind: "next", Target: var header }] ||
            !blocks.TryGetValue(header, out var loop) || loop.Edges.Length != 2 ||
            loop.Instructions is not [.., var compare, var branch] ||
            branch.Mnemonic != Mnemonic.Jne || branch.NearBranchTarget != header ||
            !loop.Edges.Any(e => e.Kind == "taken" && e.Target == header) ||
            !loop.Edges.Any(e => e.Kind == "otherwise" && e.Target == branch.NextIP) ||
            !blocks.TryGetValue(branch.NextIP, out var exit) || exit.Edges.Length != 0 ||
            exit.Instructions is not [.., var ret] || !TypedReturn.IsReturn(ret) ||
            compare.Mnemonic != Mnemonic.Cmp || compare.Op0Register.GetSize() != 8 ||
            compare.Op1Kind != OpKind.Register)
            return null;

        if (contract.Calls.OrderBy(c => c.Site).ToArray() is not
            [{ Candidates: [var signature] } combine, { Candidates.Length: 0, IsRuntimeHelper: false } cas] ||
            !signature.EndsWith(suffix, StringComparison.Ordinal) ||
            contract.Unknowns.Any(u => u.Site != cas.Site || u.Reason != "unresolved native effect"))
            return null;

        var origins = new Dictionary<Register, string> { [Register.RCX] = method.IsStatic ? "value" : "this" };
        if (!method.IsStatic) origins[Register.RDX] = "value";
        Stack<Register> saves = [];
        int frame = 0;
        ulong? address = null, read = null;
        ulong readSite = 0;
        bool Storage(Register reg) => origins.GetValueOrDefault(reg) == (method.IsStatic ? "static" : "this");

        foreach (var op in setup.Instructions)
        {
            if (op.SegmentPrefix != Register.None || op.MemoryIndex != Register.None) return null;
            if (op.Mnemonic == Mnemonic.Nop) continue;
            if (op.Mnemonic == Mnemonic.Push && TypedReturn.IsNonvolatile(op.Op0Register) && frame == 0)
            {
                saves.Push(op.Op0Register);
                continue;
            }
            if (op.Code == Code.Sub_rm64_imm8 && op.Op0Register == Register.RSP && frame == 0 && op.Immediate8 is >= 32 and <= 120)
            {
                frame = op.Immediate8;
                continue;
            }
            if (frame == 0 || op.Op0Register.GetSize() != 8 || op.Op0Register == Register.RSP ||
                TypedReturn.IsNonvolatile(op.Op0Register) && !saves.Contains(op.Op0Register)) return null;
            var dest = op.Op0Register;
            if (op.Mnemonic == Mnemonic.Mov && op.Op1Kind == OpKind.Register && origins.TryGetValue(op.Op1Register, out var value))
                origins[dest] = value;
            else if (method.IsStatic && op.Code == Code.Mov_r64_rm64 && op.IsIPRelativeMemoryOperand &&
                runtime.Slot(op.IPRelativeMemoryAddress) is { Kind: 1 } type && type.Value == DeclarationJoin.NativeName(method.ContainingType))
                origins[dest] = "type";
            else if (method.IsStatic && op.Code == Code.Mov_r64_rm64 && origins.GetValueOrDefault(op.MemoryBase) == "type" &&
                op.MemoryDisplacement64 == staticFieldsOffset)
                origins[dest] = "static";
            else if (address == null && op.Code == Code.Lea_r64_m && Storage(op.MemoryBase))
            {
                address = op.MemoryDisplacement64;
                origins[dest] = "address";
            }
            else if (address == null && op.Code is Code.Add_rm64_imm8 or Code.Add_rm64_imm32 && Storage(dest))
            {
                address = op.GetImmediate(1);
                origins[dest] = "address";
            }
            else if (read == null && op.Code == Code.Mov_r64_rm64 && op.Op1Kind == OpKind.Memory)
            {
                if (Storage(op.MemoryBase)) read = op.MemoryDisplacement64;
                else if (origins.GetValueOrDefault(op.MemoryBase) == "address" && op.MemoryDisplacement64 == 0) read = address;
                else return null;
                readSite = op.IP;
                origins[dest] = "current";
            }
            else return null;
        }
        if (address is not ulong disp || read != disp || frame < 32 || (frame + 8 * saves.Count) % 16 != 8 ||
            exit.Instructions.Length != saves.Count + 2 || exit.Instructions[0] is not
            { Code: Code.Add_rm64_imm8, Op0Register: Register.RSP } restore || restore.Immediate8 != frame)
            return null;
        if (!exit.Instructions[1..^1].Select(op => op.Mnemonic == Mnemonic.Pop ? op.Op0Register : Register.None)
            .SequenceEqual(saves)) return null;

        // Intersect the entry facts with each retry until every live input is invariant.
        while (true)
        {
            var regs = new Dictionary<Register, string>(origins);
            bool combined = false, exchanged = false;
            foreach (var op in loop.Instructions[..^2])
            {
                if (op.Mnemonic == Mnemonic.Nop) continue;
                if (op.Mnemonic == Mnemonic.Mov && op.Op0Register.GetSize() == 8 && op.Op0Register != Register.RSP &&
                    (!TypedReturn.IsNonvolatile(op.Op0Register) || saves.Contains(op.Op0Register)) &&
                    regs.TryGetValue(op.Op1Register, out var source))
                {
                    regs[op.Op0Register] = source;
                    continue;
                }
                if (op.Code == Code.Xor_rm32_r32 && op.Op0Register == op.Op1Register &&
                    (op.Op0Register == Register.R8D && !combined || op.Op0Register == Register.R9D && combined && !exchanged))
                {
                    regs.Remove(op.Op0Register.GetFullRegister());
                    continue;
                }
                if (op.Code != Code.Call_rel32_64) return null;
                if (op.IP == combine.Site && !combined && regs.GetValueOrDefault(Register.RCX) == "current" &&
                    regs.GetValueOrDefault(Register.RDX) == "value")
                    combined = true;
                else if (op.IP == cas.Site && combined && !exchanged &&
                    regs.GetValueOrDefault(Register.RCX) == "address" && regs.GetValueOrDefault(Register.RDX) == "replacement" &&
                    regs.GetValueOrDefault(Register.R8) == "current" &&
                    RuntimeExports.IsCompareExchangeHelper(pe, op.NearBranchTarget, mark, entries))
                    exchanged = true;
                else return null;
                foreach (var reg in regs.Keys.Where(r => !TypedReturn.IsNonvolatile(r)).ToArray()) regs.Remove(reg);
                regs[Register.RAX] = exchanged ? "previous" : "replacement";
            }
            if (!exchanged || (regs.GetValueOrDefault(compare.Op0Register), regs.GetValueOrDefault(compare.Op1Register))
                is not (("current", "previous") or ("previous", "current"))) return null;
            int count = origins.Count;
            foreach (var (reg, origin) in origins.ToArray())
                if (regs.GetValueOrDefault(reg) != (origin == "current" ? "previous" : origin)) origins.Remove(reg);
            if (count == origins.Count) break;
        }

        var backingSymbol = method.IsStatic ? staticFieldAt(method.ContainingType, disp) : fieldAt(method.ContainingType, disp);
        if (backingSymbol != null && (backingSymbol.IsStatic != method.IsStatic || backingSymbol.IsReadOnly ||
            backingSymbol.IsVolatile || backingSymbol.IsConst || !SymbolEqualityComparer.Default.Equals(backingSymbol.Type, ev.Type)))
            return null;
        if (contract.Fields.Any(f => f.Site != readSite || f.Access != OpAccess.Read || f.Coalesced ||
            f.Field != (backingSymbol?.Name ?? ev.Name) || f.Type != DeclarationJoin.NativeName(ev.Type) ||
            !method.IsStatic && f.Receiver != "this")) return null;
        if (backingSymbol == null && (method.IsStatic || contract.Fields.Length != 1)) return null;
        if (backingSymbol == null || backingSymbol.Name == ev.Name)
            return new(ev.Name, IsFieldLike: true, ExplicitBody: null);

        if (!SyntaxFacts.IsValidIdentifier(backingSymbol.Name)) return null;
        string storage = method.IsStatic ? Declarations.Type(method.ContainingType) + ".@" + backingSymbol.Name : "this.@" + backingSymbol.Name;
        string delegateType = Declarations.Type(ev.Type);
        string valName = Declarations.Id(valueParam.Name);
        string prevVar = valueParam.Name == "_prev" ? "_evPrev" : "_prev";
        string curVar = valueParam.Name == "_cur" ? "_evCur" : "_cur";
        string nextVar = valueParam.Name == "_next" ? "_evNext" : "_next";
        string body = $" {{ var {prevVar} = {storage}; {delegateType} {curVar}; do {{ {curVar} = {prevVar}; var {nextVar} = ({delegateType})global::System.Delegate.{operation}({curVar}, {valName}); {prevVar} = global::System.Threading.Interlocked.CompareExchange(ref {storage}, {nextVar}, {curVar}); }} while (!global::System.Object.ReferenceEquals({prevVar}, {curVar})); }}";
        return new(backingSymbol.Name, IsFieldLike: false, ExplicitBody: body);
    }
}

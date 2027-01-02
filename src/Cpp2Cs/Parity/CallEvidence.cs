using System.Globalization;
using System.Text.Json;
using Iced.Intel;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static class CallEvidence
{
    internal static bool BeforeHandlers(MethodContract cil, CilBody il, ulong site) =>
        cil.CompleteExtent && !cil.OpaqueHandler || il.Regions.Length != 0 &&
        il.Regions.All(r => r.Kind == System.Reflection.Metadata.ExceptionRegionKind.Finally &&
            site < (ulong)Math.Min(r.TryOffset, r.HandlerOffset)) &&
        cil.Unknowns.All(u => il.Regions.Any(r => (ulong)r.HandlerOffset == u.Site));

    internal static bool OutsideHandlers(MethodContract native, ulong site) =>
        !native.OpaqueHandler || native.TryBlocks.Length != 0 && native.TryBlocks.All(t =>
            t.Ranges.Length != 0 && t.Ranges.All(r => site < r.Start));

    internal static ContractBlock[]? Prefix(MethodContract body, ulong site)
    {
        var sink = body.Flow.FirstOrDefault(b => b.Sites.Contains(site));
        if (sink == null) return null;
        var parents = body.Flow.SelectMany(b => b.Edges.Where(e => e.Kind != "tail call")
            .Select(e => (b, e.Target))).ToLookup(x => x.Target, x => x.b);
        Dictionary<ulong, int> degree = [];
        Stack<ContractBlock> pending = new([sink]);
        while (pending.TryPop(out var b))
        {
            if (!degree.TryAdd(b.Start, parents[b.Start].Count())) continue;
            foreach (var parent in parents[b.Start]) pending.Push(parent);
        }
        if (!degree.TryGetValue(body.Entry, out int count) || count != 0) return null;
        var blocks = body.Flow.ToDictionary(b => b.Start);
        if (body.Flow.Any(b => degree.ContainsKey(b.Start) &&
            b.Edges.Any(e => e.Kind != "tail call" && !blocks.ContainsKey(e.Target)))) return null;
        List<ContractBlock> ordered = [];
        pending.Push(blocks[body.Entry]);
        while (pending.TryPop(out var b))
        {
            ordered.Add(b);
            foreach (var e in b.Edges)
                if (e.Kind != "tail call" && degree.ContainsKey(e.Target) && --degree[e.Target] == 0)
                    pending.Push(blocks[e.Target]);
        }
        return ordered.Count == degree.Count ? [.. ordered] : null;
    }

    internal static bool SameArm(MethodContract native, CallSite call, MethodContract cil, CallSite peer)
    {
        var a = TruthArms.At(native, call.Site);
        var b = TruthArms.At(cil, peer.Site);
        if (a == b) return true;
        if (a != null && b != null) return false;
        var body = a == null ? native : cil;
        var known = a ?? b!;
        var tests = body.Predicates.Where(p => p.BoolCall == known.Predicate).ToArray();
        return tests.Length == 1 && TruthArms.At(body with { Predicates = tests }, a == null ? call.Site : peer.Site) == known;
    }

    internal static bool Direct(CallSite call) => call is { Result: not null, Dispatch: null, GenericArguments.Length: 0 } &&
        Target(call) is string name && !name.Contains("::op_", StringComparison.Ordinal) &&
        !name.Contains("::.ctor(", StringComparison.Ordinal) && !name.Contains("::get_", StringComparison.Ordinal);

    internal static bool Unambiguous(MethodContract body, CallSite[] calls, string name)
    {
        var unknown = body.Calls.Where(c => !c.IsRuntimeHelper && c.Candidates.Length == 0).ToArray();
        return !body.Calls.Any(c => c.Candidates.Length > 1 && c.Candidates.Any(t => CallSite.Signature(t) == name)) &&
            (unknown.Length == 0 || AlignedCallParity.DistinctDirectTargets(body, calls, unknown));
    }

    internal static string? Literal(BoundArgument arg, bool isEnum) => arg.Value switch
    {
        { Kind: "usage", Text: var s } when arg.Type == "System.String" => JsonSerializer.Serialize(s),
        { Kind: "integer" } v when arg.Type is "System.Boolean" or "System.Int32" or "System.UInt32" =>
            IntegralValue.Read(arg.Type, v.Text)?.ToString(CultureInfo.InvariantCulture),
        { Kind: "integer", Bits: <= int.MaxValue } v when isEnum => v.Bits.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    internal static string? Input(MethodContract body, BoundArgument arg, bool isEnum) =>
        arg.Type.EndsWith('&') || arg.Type.EndsWith('*') ? null :
        Literal(arg, isEnum) ?? Path(body, arg.Value, ordered: true);

    internal static bool SameSlot(BoundArgument a, BoundArgument b) =>
        a.Role == "receiver" ? b.Role == "receiver" : b.Role != "receiver" && a.Type == b.Type;

    internal static bool Immediate(MethodContract body, CallSite call, BoundArgument arg)
    {
        if (arg.Value is not { Kind: "integer" } value || arg.Position is < 0 or >= 4) return false;
        var block = body.Blocks.FirstOrDefault(b => b.Instructions.Any(i => i.IP == call.Site));
        if (block == null) return false;
        var reg = new Win64().Argument(arg.Position, false).Register;
        var info = new InstructionInfoFactory();
        int width = arg.Type == "System.Boolean" ? 1 : 4;
        for (int n = Array.FindIndex(block.Instructions, i => i.IP == call.Site) - 1; n >= 0; n--)
        {
            var op = block.Instructions[n];
            if (op.FlowControl != FlowControl.Next) return false;
            if (!info.GetInfo(op).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == reg &&
                r.Access is not (OpAccess.Read or OpAccess.CondRead))) continue;
            if (op.Op0Kind != OpKind.Register || op.Op0Register.GetFullRegister() != reg || op.Op0Register.GetSize() < width ||
                op.Op0Register is Register.AH or Register.BH or Register.CH or Register.DH) return false;
            return op.Mnemonic == Mnemonic.Mov && op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate32 or OpKind.Immediate32to64 or OpKind.Immediate64 &&
                (uint)op.GetImmediate(1) == (uint)value.Bits || op.Mnemonic == Mnemonic.Xor &&
                op.Op1Kind == OpKind.Register && op.Op0Register == op.Op1Register && value.Bits == 0;
        }
        return false;
    }
}

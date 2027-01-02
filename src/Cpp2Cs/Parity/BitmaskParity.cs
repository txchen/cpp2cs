using Iced.Intel;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class PredicateEffectParity
{
    static IEnumerable<Test> BitTests(MethodContract body)
    {
        foreach (var p in body.Predicates)
        {
            if (p.Bits is not { Mask: not 0 } bits || p.Condition is not (Mnemonic.Je or Mnemonic.Jne) ||
                body.Flow.FirstOrDefault(b => b.Sites.Contains(p.Site)) is not { Edges.Length: 2 } block ||
                p.Taken == p.Fallthrough || !block.Edges.Any(e => e.Target == p.Taken) ||
                !block.Edges.Any(e => e.Target == p.Fallthrough)) continue;
            string? source = bits.Parameter;
            if (bits.FieldRead is ulong read)
            {
                if (!block.Sites.Contains(read) || body.Fields.Where(f => f.Site == read).ToArray() is not
                    [{ Access: OpAccess.Read, Receiver: "this" or "static", DeclaringType: not null } field] ||
                    field.StorageType is not (null or "System.UInt32" or "System.Int32") ||
                    body.Fields.Any(f => f.IsWrite && f.Field == field.Field && f.DeclaringType == field.DeclaringType)) continue;
                source = Root(body, field.Receiver + "." + field.Field);
            }
            if (source == null) continue;
            bool set = (p.Condition == Mnemonic.Jne) != bits.Inverted;
            yield return new(p.Site, block.Start, $"({source} & 0x{bits.Mask:X})", "!= 0",
                set ? p.Taken : p.Fallthrough, set ? p.Fallthrough : p.Taken);
        }
    }

    static (string Type, string? Value, ulong Block)? EarlyExit(MethodContract body,
        Dictionary<ulong, ContractBlock> blocks, ulong start, CilBody? il)
    {
        HashSet<ulong> visited = [];
        while (visited.Add(start) && blocks.TryGetValue(start, out var b))
        {
            if (body.Fields.Any(f => f.IsWrite && b.Sites.Contains(f.Site)) ||
                body.ElementWrites.Any(e => b.Sites.Contains(e.Site))) return null;
            var calls = body.Calls.Where(c => b.Sites.Contains(c.Site)).ToArray();
            if (b.Edges is [var edge] && calls.Length == 0) { start = edge.Target; continue; }
            if (b.Edges.Length != 0 || b.Sites is not [.., var last] ||
                body.Returns.FirstOrDefault(r => r.Site == last) is not { } result ||
                il != null && !CallEvidence.BeforeHandlers(body, il, last)) return null;
            if (calls.Length != 0 && !(calls is [var ctor] && result.SourceCall == ctor.Site &&
                il?.Instructions.Any(i => (ulong)i.Offset == ctor.Site && i.Op.Name == "newobj") == true &&
                Target(ctor)?.EndsWith($"!{result.Type}::.ctor()->System.Void", StringComparison.Ordinal) == true)) return null;
            return (result.Type, result.Value, start);
        }
        return null;
    }

    static IEnumerable<string> ExitGuards(MethodContract body, Dictionary<ulong, ContractBlock> blocks,
        Test mask, (string Type, string? Value, ulong Block) exit, CilBody? il)
    {
        foreach (var p in body.Predicates)
        {
            if (p.Site == mask.Site || p.Condition is not (Mnemonic.Je or Mnemonic.Jne) ||
                body.Flow.FirstOrDefault(b => b.Sites.Contains(p.Site)) is not { } block ||
                body.Fields.Where(f => block.Sites.Contains(f.Site) && f.Type == "System.Boolean").ToArray() is not
                    [{ Access: OpAccess.Read, DeclaringType: not null, Receiver: "this" or "static" } field]) continue;
            string key = field.DeclaringType + "::" + field.Field;
            if (p.Flags?.IP != field.Site && !body.BoolGuardBranches.Any(g => g.Site == p.Site && g.Kind == "field" && g.Key == key)) continue;
            if (!block.Edges.Any(e => EarlyExit(body, blocks, e.Target, il) is { } other &&
                (other.Block == exit.Block || other.Type == "System.Void" && exit.Type == other.Type))) continue;
            if (CallEvidence.Prefix(body, p.Site) == null ||
                !BranchPolarityParity.MayReach(blocks, block.Start, mask.Site, exit.Block) &&
                !BranchPolarityParity.MayReach(blocks, mask.Block, p.Site, exit.Block)) continue;
            yield return $"{field.Receiver}:{key}";
        }
    }

    static string? ReversedReturns(MethodContract native, Dictionary<ulong, ContractBlock> blocks, Test x, CilBody il, Test y)
    {
        if (EarlyExit(native, blocks, x.Yes, null) is not { } yes || EarlyExit(native, blocks, x.No, null) is not { } no ||
            yes.Type != no.Type || yes.Type is not ("System.Int32" or "System.Boolean") ||
            !int.TryParse(yes.Value, out int a) || !int.TryParse(no.Value, out int b) || a == b) return null;
        var indices = il.Instructions.Select((i, n) => (i.Offset, n)).ToDictionary();
        return indices.TryGetValue((int)y.Yes, out int first) && indices.TryGetValue((int)y.No, out int second) &&
            CilContract.TryResolveCilConstReturnArm(il, indices, first, out int c) &&
            CilContract.TryResolveCilConstReturnArm(il, indices, second, out int d) && a == d && b == c ? $"return {a}" : null;
    }

    internal static Finding? Bitmask(MethodContract native, MethodContract cil, CilBody il, ulong imageBase, Action<string>? compared = null)
    {
        if (!native.CompleteExtent || !native.Predicates.Any(p => p.Bits != null) || !cil.Predicates.Any(p => p.Bits != null)) return null;
        var a = BitTests(native).ToLookup(t => t.Source);
        var b = BitTests(cil).ToLookup(t => t.Source);
        var left = native.Flow.ToDictionary(t => t.Start);
        var right = cil.Flow.ToDictionary(t => t.Start);
        foreach (var group in a)
        {
            if (group.ToArray() is not [var x] || b[group.Key].ToArray() is not [var y] ||
                !CallEvidence.OutsideHandlers(native, x.Site) || !CallEvidence.BeforeHandlers(cil, il, y.Site) || CallEvidence.Prefix(native, x.Site) == null ||
                CallEvidence.Prefix(cil, y.Site) == null) continue;
            Finding Flip(bool set, string effect) => Difference(native, imageBase, x.Site, Code,
                $"{x.Source} {(set ? "!=" : "==")} 0 reaches {effect}", $"{x.Source} {(set ? "==" : "!=")} 0 reaches {effect}");
            if (cil.CompleteExtent && !cil.OpaqueHandler && ReversedReturns(native, left, x, il, y) is string result)
            {
                compared?.Invoke(Code);
                return Flip(true, result);
            }
            var peers = Effects(cil).ToLookup(e => e.Name);
            foreach (var effects in Effects(native).GroupBy(e => e.Name))
            {
                if (effects.ToArray() is not [var first] || peers[effects.Key].ToArray() is not [var second] ||
                    !CallEvidence.OutsideHandlers(native, first.Site) || !CallEvidence.BeforeHandlers(cil, il, second.Site)) continue;
                if (native.Calls.FirstOrDefault(c => c.Site == first.Site) is { } call &&
                    (Target(call) is not string target || !CallEvidence.Unambiguous(native, [call], target) ||
                    native.Calls.Count(c => Target(c) == target) != 1 || cil.Calls.Count(c => Target(c) == target) != 1)) continue;
                foreach (bool set in new[] { true, false })
                {
                    if (!Forced(native, left, set ? x.Yes : x.No, first.Site) || !Never(native, left, x, set ? x.No : x.Yes, first.Site) ||
                        !Forced(cil, right, set ? y.No : y.Yes, second.Site) || !Never(cil, right, y, set ? y.Yes : y.No, second.Site) ||
                        CallEvidence.Prefix(native, first.Site) == null || CallEvidence.Prefix(cil, second.Site) == null) continue;
                    compared?.Invoke(Code);
                    return Flip(set, first.Name);
                }
            }
            foreach (bool set in new[] { true, false })
            {
                if (EarlyExit(native, left, set ? x.Yes : x.No, null) is not { } before ||
                    EarlyExit(cil, right, set ? y.No : y.Yes, il) is not { } after || before.Type != after.Type ||
                    EarlyExit(native, left, set ? x.No : x.Yes, null) != null || EarlyExit(cil, right, set ? y.Yes : y.No, il) != null ||
                    before.Type is "System.Int32" or "System.Boolean" && before.Value != after.Value ||
                    !ExitGuards(native, left, x, before, null).Intersect(ExitGuards(cil, right, y, after, il)).Any()) continue;
                compared?.Invoke(Code);
                return Flip(set, $"early return {before.Type}");
            }
        }
        return null;
    }
}

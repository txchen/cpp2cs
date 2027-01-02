using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace Cpp2Cs;

static class ForeachCleanup
{
    public static bool Only(CilBody body, MethodContract contract, CallNames names)
    {
        if (body.Regions.Length == 0 || contract.Unknowns.Length != body.Regions.Length ||
            contract.Calls.Any(c => c.Candidates.Length != 1 || c.Result == null)) return false;
        var calls = contract.Calls.ToDictionary(c => c.Site, c => c.Candidates[0]);
        string? Target(CilInstruction i) => calls.GetValueOrDefault((ulong)i.Offset);
        var ops = body.Instructions.Where(i => i.Op != OpCodes.Nop).ToArray();
        foreach (var region in body.Regions)
        {
            if (region.Kind != ExceptionRegionKind.Finally ||
                !contract.Unknowns.Any(u => u.Site == (ulong)region.HandlerOffset)) return false;
            int start = Array.FindIndex(ops, i => i.Offset >= region.TryOffset);
            if (start < 2 || ops[start - 1].StoredLocal is not int local ||
                (uint)local >= body.Locals.Length || Target(ops[start - 2]) is not string factory ||
                !factory.EndsWith("::GetEnumerator()->" + body.Locals[local], StringComparison.Ordinal)) return false;

            var loop = ops.Skip(start).TakeWhile(i => i.Offset < region.TryOffset + region.TryLength).ToArray();
            bool Enumerator(CilInstruction i) => (i.LoadedLocal ?? i.AddressedLocal) == local;
            bool Reads(string member) => loop.Skip(1).Index().Any(p => Enumerator(loop[p.Index]) &&
                Target(p.Item)?.Contains(member, StringComparison.Ordinal) == true);
            if (loop.Any(i => i.StoredLocal == local) || !Reads("::MoveNext()->System.Boolean") || !Reads("::get_Current()->")) return false;

            var handler = ops.Where(i => i.Offset >= region.HandlerOffset && i.Offset < region.HandlerOffset + region.HandlerLength).ToArray();
            if (handler.Length < 3 || handler[^1].Op != OpCodes.Endfinally || Target(handler[^2]) is not string dispose) return false;
            bool Guard(CilInstruction i) => i.Op.Name is "brfalse" or "brfalse.s" && i.Targets is [var end] && end == handler[^1].Offset;
            bool viaInterface = CalleeEquivalence.NormalizeBcl(dispose) == "mscorlib.dll!System.IDisposable::Dispose()->System.Void"
                && handler[^2].Op == OpCodes.Callvirt;
            bool direct = dispose.EndsWith("!" + body.Locals[local] + "::Dispose()->System.Void", StringComparison.Ordinal) &&
                names.Signature(handler[^2].Member)?.Header.IsInstance == true;
            bool valid = handler[..^2] switch
            {
                [var address, var prefix] => address.AddressedLocal == local && prefix.Op == OpCodes.Constrained &&
                    names.Owner(prefix.Member) == body.Locals[local] && viaInterface,
                [var value] => Enumerator(value) && (viaInterface || direct),
                [var test, var branch, var value] => test.LoadedLocal == local && Guard(branch) && value.LoadedLocal == local && (viaInterface || direct),
                [var load, var cast, var store, var test, var branch, var value] => load.LoadedLocal == local &&
                    cast.Op == OpCodes.Isinst && names.Owner(cast.Member) == "System.IDisposable" &&
                    store.StoredLocal is int temp && temp != local && test.LoadedLocal == temp && Guard(branch) &&
                    value.LoadedLocal == temp && viaInterface,
                _ => false
            };
            if (!valid) return false;
        }
        return true;
    }
}

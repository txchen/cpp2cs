using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class ExpressionParity
{
    const string OrderCode = "EFFECT_ORDER_MISMATCH";

    static Dictionary<ulong, int>? LinearOrder(Flow flow, ulong entry)
    {
        Dictionary<ulong, int> order = [];
        while (flow.Blocks.TryGetValue(entry, out var block))
        {
            if (block.Sites.Length == 0) return null;
            foreach (var site in block.Sites)
                if (!order.TryAdd(site, order.Count)) return null;
            if (block.Edges.Length == 0 && flow.Facts.Returns.Contains(block.Sites[^1])) return order;
            if (block.Edges is not [{ Kind: not "tail call" } next]) break;
            entry = next.Target;
        }
        return null;
    }

    static bool Mutates(PEReader pe, CilBody caller, ulong site)
    {
        var member = caller.Instructions.First(i => (ulong)i.Offset == site).Member;
        if (member.Kind != HandleKind.MethodDefinition) return false;
        var reader = pe.GetMetadataReader();
        var method = reader.GetMethodDefinition((MethodDefinitionHandle)member);
        if (method.RelativeVirtualAddress == 0) return false;
        var body = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
        return body.Regions.Length == 0 && body.Instructions.Any(i => i.Op.Name is "stfld" or "stsfld") &&
            body.Instructions.All(i => i.Op.FlowControl is System.Reflection.Emit.FlowControl.Next or System.Reflection.Emit.FlowControl.Return);
    }

    static Finding? EffectOrder(MethodContract native, MethodContract cil, Flow a, Flow b, Anchor[] calls,
        PEReader pe, CilBody il, ulong imageBase, Action<string>? compared)
    {
        if (calls.Length == 0 || calls.Length == 1 && a.Facts.Stores.Count == 0 ||
            calls.Length != native.Calls.Length || calls.Length != cil.Calls.Length ||
            native.Signature.Contains("::.ctor(", StringComparison.Ordinal) || cil.Signature.Contains("::.ctor(", StringComparison.Ordinal) ||
            native.Unknowns.Length != 0 || il.Instructions.Any(i => i.Op.Name is "ldflda" or "ldsflda") ||
            LinearOrder(a, native.Entry) is not { } left || LinearOrder(b, cil.Entry) is not { } right ||
            calls.Any(c => !left.ContainsKey(c.Left.Site) || !right.ContainsKey(c.Right.Site) ||
                c.Left.Result!.Type != "System.Void" || c.Before.Any(v => v?.Op is not ("arg" or "number" or "literal")) ||
                c.Right.Arguments.Any(p => p.Type.EndsWith('&') || p.Type.EndsWith('*'))) ||
            a.Facts.Barriers.Count != calls.Length || b.Facts.Barriers.Count != calls.Length) return null;

        var direct = native.Blocks.SelectMany(block => block.Instructions).Where(i => i.Code == Code.Call_rel32_64).ToArray();
        if (direct.Length != calls.Length || direct.Select(i => i.NearBranchTarget).Distinct().Count() != calls.Length) return null;
        var sequence = calls.OrderBy(c => left[c.Left.Site]).ToArray();
        static string Describe(string first, string second) => first + " before " + second;
        foreach (var store in a.Facts.Stores)
        {
            var field = store.Field;
            if (field.A is not { Op: "arg", Name: "this" } || field.Name.Contains('<') ||
                store.Data?.Op is not ("arg" or "number") || !left.TryGetValue(store.Site, out int at) ||
                native.Fields.Where(f => f.IsWrite && f.DeclaringType + "::" + f.Field == field.Name).ToArray() is not
                    [{ Receiver: "this", Coalesced: false, Access: OpAccess.Write } write] || write.Site != store.Site || write.Type != field.Type) continue;
            var matches = cil.Fields.Where(f => f.IsWrite && f.DeclaringType + "::" + f.Field == field.Name).ToArray();
            var peers = b.Facts.Stores.Where(s => s.Field.Name == field.Name).ToArray();
            int? position = null;
            if (matches.Length != 0 || peers.Length != 0)
            {
                if (matches is not [{ Receiver: "this", Access: OpAccess.Write } access] || access.Type != field.Type ||
                    peers is not [var peer] || peer.Site != access.Site || peer.Data?.Text != store.Data.Text ||
                    !right.TryGetValue(peer.Site, out int slot)) continue;
                position = slot;
            }
            string effect = "write " + field.Text;
            foreach (var call in sequence)
            {
                compared?.Invoke(OrderCode);
                bool before = at < left[call.Left.Site];
                if (position != null && before == (position < right[call.Right.Site])) continue;
                return Difference(native, imageBase, store.Site, OrderCode,
                    before ? Describe(effect, call.Name) : Describe(call.Name, effect),
                    position == null ? call.Name + " without " + effect : before ? Describe(call.Name, effect) : Describe(effect, call.Name));
            }
        }
        Anchor? latest = null;
        foreach (var call in sequence)
        {
            if (!Mutates(pe, il, call.Right.Site)) continue;
            if (latest != null)
            {
                compared?.Invoke(OrderCode);
                if (right[latest.Right.Site] > right[call.Right.Site])
                    return Difference(native, imageBase, latest.Left.Site, OrderCode,
                        Describe(latest.Name, call.Name), Describe(call.Name, latest.Name));
            }
            latest = call;
        }
        return null;
    }
}

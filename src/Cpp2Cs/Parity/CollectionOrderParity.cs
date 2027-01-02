using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static class CollectionOrderParity
{
    const string Code = "COLLECTION_ORDER_MISMATCH";
    const string ListType = "System.Collections.Generic.List`1<";

    static string? Member(CallSite call)
    {
        if (Target(call) is not string name) return null;
        int bang = name.IndexOf('!');
        return name[(bang + 1)..];
    }

    static bool Ordering(string name) =>
        name.StartsWith(ListType, StringComparison.Ordinal) && name.Contains(">::Sort(", StringComparison.Ordinal) ||
        name.StartsWith("System.Linq.Enumerable::OrderBy", StringComparison.Ordinal) ||
        name.StartsWith("System.Linq.Enumerable::ThenBy", StringComparison.Ordinal);

    static bool MissingSort(MethodContract native, MethodContract cil, CallSite sort, string name,
        PEReader? pe, MethodDefinitionHandle method)
    {
        bool secondary = name.StartsWith("System.Linq.Enumerable::ThenBy", StringComparison.Ordinal);
        var targets = native.Calls.Select(Target).OfType<string>().Select(CalleeEquivalence.NormalizeBcl).ToHashSet();
        bool Matched(string signature) => targets.Contains(CalleeEquivalence.NormalizeBcl(signature));
        if (cil.Calls.Any(c => Target(c) is not string target || !Matched(target) &&
            (pe == null || !target.StartsWith(cil.Identity.Image + "!", StringComparison.Ordinal)))) return false;
        if (!secondary && cil.Calls.Any(c => Member(c) is not string target || Ordering(target) || target.Contains("::Sort", StringComparison.Ordinal) ||
            target.Contains("::Reverse(", StringComparison.Ordinal) || target.Contains("::Compare(", StringComparison.Ordinal))) return false;
        if (!cil.CompleteExtent && (!cil.OpaqueHandler || pe == null)) return false;
        if (pe != null)
        {
            var bodies = CilClosure.Read(pe, method, targets, inspectFinallyCalls: true, inspectDelegates: true).ToArray();
            if (bodies.Length == 0 || cil.OpaqueHandler && !ForeachCleanup.Only(bodies[0].Decoded, cil, new(pe.GetMetadataReader()))) return false;
            foreach (var body in bodies)
            {
                if (body.Path.Any(p => Matched(p.Target))) continue;
                if (body.Path.Length != 0 && !body.Contract.CompleteExtent ||
                    body.Decoded.Regions.Any(r => r.Kind != ExceptionRegionKind.Finally) ||
                    body.Decoded.Instructions.Any(i => i.Op.Name is "calli" or "jmp")) return false;
                bool Expanded(ulong site) => bodies.Any(child => child.Path.Length > 0 &&
                    ReferenceEquals(child.Path[^1].Caller, body.Contract) && (ulong)child.Path[^1].Offset == site);
                if (body.Decoded.Instructions.Any(i => i.Op.Name is "ldvirtftn" ||
                    i.Op.Name == "ldftn" && !Expanded((ulong)i.Offset))) return false;
                foreach (var c in body.Contract.Calls)
                {
                    if (Target(c) is not string target || target.Contains("::Invoke(", StringComparison.Ordinal)) return false;
                    if (secondary && body.Path.Length == 0 && Matched(target)) continue;
                    if (Ordering(Member(c)!) || !Matched(target) && !Expanded(c.Site)) return false;
                }
            }
        }
        if (secondary)
        {
            if (sort.Arguments.FirstOrDefault()?.Value is not { } ordered || Producer(native, ordered.Origin) is not { } primary ||
                Member(primary) is not string key || !key.StartsWith("System.Linq.Enumerable::OrderBy", StringComparison.Ordinal) ||
                native.Calls.Count(c => Member(c) == key) != 1 || native.Returns is not [var original] || original.SourceCall != sort.Site ||
                cil.Calls.Where(c => Member(c) == key).ToArray() is not [var peer] || cil.Returns is not [var result] ||
                result.SourceCall != peer.Site || !cil.CompleteExtent || cil.Calls.Any(c => Member(c) == name)) return false;
            return primary.Arguments.FirstOrDefault()?.Value is { } input && Path(native, input) is string path &&
                Path(cil, peer.Arguments.FirstOrDefault()?.Value) == path;
        }
        if (sort.Arguments.FirstOrDefault()?.Value is { } source && Path(native, source) is string origin &&
            (cil.Calls.Any(c => c.Arguments.Any(a => Path(cil, a.Value) == origin)) ||
             cil.Returns.Any(r => r.Value == source.Origin) ||
             name.StartsWith(ListType, StringComparison.Ordinal) && cil.Calls.Length == 0 && cil.Fields.Length == 0 &&
             cil.Flow is [{ Sites.Length: 1 }] && cil.Returns is [{ Type: "System.Void" }])) return true;
        if (!name.StartsWith(ListType, StringComparison.Ordinal)) return false;
        string type = name[..name.IndexOf("::", StringComparison.Ordinal)];
        if (!type.EndsWith('>') || type.Contains("!0", StringComparison.Ordinal)) return false;
        return native.Fields.Any(f => f.IsWrite && f.Type == type && f.Receiver == "this" &&
            cil.Fields.Any(g => g.IsWrite && g.Type == type && g.Receiver == "this" &&
                g.DeclaringType == f.DeclaringType && g.Field == f.Field)) &&
            cil.Calls.Any(c => Member(c) == type + "::.ctor()->System.Void");
    }

    record Insertion(ulong Site, string Target, string Receiver, string Item);

    static IEnumerable<Insertion> Sequence(MethodContract body, ulong start, bool win64)
    {
        HashSet<ulong> seen = [];
        ContractBlock? previous = null;
        while (seen.Count < 8 && seen.Add(start) && body.Flow.FirstOrDefault(b => b.Start == start) is { } block)
        {
            foreach (ulong site in block.Sites)
            {
                if (body.Calls.FirstOrDefault(c => c.Site == site) is not { } call) continue;
                if (Member(call) is not string target || !target.StartsWith(ListType, StringComparison.Ordinal)) yield break;
                if (target.Contains(">::.ctor(", StringComparison.Ordinal)) continue;
                if (!(target.Contains(">::Add(", StringComparison.Ordinal) || target.Contains(">::AddRange(", StringComparison.Ordinal)) ||
                    call.Arguments is not [{ Role: "receiver", Value: { } receiver }, { Value: { } arg }]) yield break;
                string? list = Root(body, receiver.Origin);
                if (list == null && (receiver.Origin.StartsWith("new:", StringComparison.Ordinal) ||
                    Producer(body, receiver.Origin) is { } ctor && Member(ctor)?.Contains(">::.ctor(", StringComparison.Ordinal) == true) &&
                    body.Calls.Count(c => Member(c)?.StartsWith(target[..target.IndexOf("::", StringComparison.Ordinal)] + "::.ctor(", StringComparison.Ordinal) == true) == 1)
                    list = "new list";
                string? item = Root(body, arg.Origin);
                if (win64 && item == null && previous != null && arg.Origin == $"join:{block.Start:X}:RDX")
                    item = JoinedItem(body, previous, block, site);
                if (item == null || list == null) yield break;
                yield return new(site, target, list, item);
            }
            previous = block;
            if (block.Edges is [var edge]) start = edge.Target;
            else if (body.Predicates.FirstOrDefault(p => block.Sites.Contains(p.Site)) is { IsNullTrap: true, Condition: Mnemonic.Je } trap)
                start = trap.Fallthrough;
            else yield break;
        }
    }

    static string? JoinedItem(MethodContract body, ContractBlock previous, ContractBlock join, ulong call)
    {
        if (body.Blocks.FirstOrDefault(b => b.Start == previous.Start)?.Instructions is not
            [.., { Code: Iced.Intel.Code.Mov_r64_rm64, Op0Register: Register.RDX, Op1Kind: OpKind.Memory } load] ||
            body.Blocks.FirstOrDefault(b => b.Start == join.Start)?.Instructions is not { } instructions ||
            !instructions.Any(i => i.IP == call) || instructions.TakeWhile(i => i.IP != call).Any(i =>
                i.Mnemonic != Mnemonic.Mov || i.Op0Kind != OpKind.Register || i.Op0Register.GetFullRegister() == Register.RDX) ||
            body.Fields.FirstOrDefault(f => f.Site == load.IP && f.Access == OpAccess.Read) is not { } field) return null;
        return Root(body, field.Receiver + "." + field.Field);
    }

    internal static Finding? Compare(MethodContract native, MethodContract cil, ulong imageBase, PEReader? pe = null,
        MethodDefinitionHandle method = default, bool win64 = false, Action<string>? compared = null)
    {
        if (!native.CompleteExtent || native.Calls.Length == 0 || cil.Flow.Length == 0) return null;
        foreach (var call in native.Calls)
        {
            if (Member(call) is not string name || !Ordering(name)) continue;
            compared?.Invoke(Code);
            if (MissingSort(native, cil, call, name, pe, method))
                return Difference(native, imageBase, call.Site, Code, name, "missing ordering step");
        }

        static bool Adds(CallSite c) => Member(c) is string name && name.StartsWith(ListType, StringComparison.Ordinal) &&
            (name.Contains(">::Add(", StringComparison.Ordinal) || name.Contains(">::AddRange(", StringComparison.Ordinal));
        if (native.Calls.Count(Adds) < 2 || cil.Calls.Count(Adds) < 2) return null;

        IEnumerable<(string Arm, ulong Start)> Starts(MethodContract body)
        {
            yield return ("entry", body.Entry);
            foreach (var g in body.BoolGuardBranches)
                if (PredicateEffectParity.GuardKey(body, g) is string name)
                {
                    yield return (name + " true", g.TrueTarget);
                    yield return (name + " false", g.FalseTarget);
                }
        }
        foreach (var (arm, start) in Starts(native))
        {
            if (Starts(cil).Where(x => x.Arm == arm).ToArray() is not [var peer]) continue;
            var left = Sequence(native, start, win64).Take(2).ToArray();
            var right = Sequence(cil, peer.Start, false).Take(2).ToArray();
            if (left is not [var a, var b] || right is not [var c, var d] || a.Item == b.Item ||
                left.Concat(right).Any(x => x.Target != a.Target || x.Receiver != a.Receiver)) continue;
            compared?.Invoke(Code);
            if (a.Item == d.Item && b.Item == c.Item)
                return Difference(native, imageBase, a.Site, Code, $"{arm}: {a.Target} {a.Item} then {b.Item}", $"{arm}: {c.Item} then {d.Item}");
        }
        return null;
    }
}

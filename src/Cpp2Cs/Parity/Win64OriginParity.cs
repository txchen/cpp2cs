using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static class Win64OriginParity
{
    const string Code = "VALUE_ORIGIN_PATH_MISMATCH";

    internal static Finding? Compare(MethodContract native, MethodContract cil, CilBody decoded, ulong imageBase, Action<string>? compared)
    {
        if (!native.CompleteExtent || native.OpaqueHandler || native.Calls.Length == 0 || cil.Calls.Length == 0) return null;
        if (!cil.CompleteExtent || cil.OpaqueHandler)
        {
            if (decoded.Regions.Length == 0 || cil.Unknowns.Length != decoded.Regions.Length ||
                decoded.Regions.Any(r => r.Kind != System.Reflection.Metadata.ExceptionRegionKind.Finally ||
                    !cil.Unknowns.Any(u => u.Site == (ulong)r.HandlerOffset))) return null;
        }
        else if (native.Layout is { Sizes.Count: > 0 } && !ControlFlow.HasCycle(cil.Flow))
        {
            foreach (var call in native.Calls)
            {
                if (!call.Arguments.Any(a => a.Role is not ("receiver" or "result") && native.Layout.Sizes.ContainsKey(a.Type)) ||
                    Target(call) is not string target || call.Dispatch != null ||
                    native.Calls.Count(c => c.Candidates.Any(n => CallSite.Signature(n) == target)) != 1 ||
                    cil.Calls.Where(c => Target(c) == target).ToArray() is not [var peer]) continue;
                var args = call.Arguments.Where(a => a.Role != "result").ToArray();
                if (args.Length != peer.Arguments.Length) continue;
                foreach (var (index, arg) in args.Index())
                {
                    var actual = peer.Arguments[index];
                    if (arg.Role == "receiver" || actual.Role == "receiver" || actual.Type != arg.Type ||
                        !native.Layout.Sizes.ContainsKey(arg.Type) || actual.Value == null) continue;
                    string? after = Producer(cil, actual.Value.Origin) is { } producer && producer.Result?.Type == arg.Type
                        ? Target(producer) : actual.Value.Origin.StartsWith("arg", StringComparison.Ordinal) ? Root(cil, actual.Value.Origin) : null;
                    if (after == null || Win64StructFlow.Argument(native, call, arg) is not string before || before == "zero") continue;
                    compared?.Invoke(Code);
                    if (CalleeEquivalence.NormalizeBcl(before) == CalleeEquivalence.NormalizeBcl(after) ||
                        before.StartsWith("arg", StringComparison.Ordinal) && after.StartsWith("arg", StringComparison.Ordinal)) continue;
                    string label = $"{target} argument {index - (args[0].Role == "receiver" ? 1 : 0)}";
                    return Difference(native, imageBase, call.Site, Code, $"{label}: {before}", $"{label}: {after}");
                }
            }
        }
        return Chain(native, cil, decoded, imageBase, compared);
    }

    static Finding? Chain(MethodContract native, MethodContract cil, CilBody decoded, ulong imageBase, Action<string>? compared)
    {
        foreach (var group in cil.Calls.GroupBy(Target))
        {
            if (group.Key is not string target || group.First().Arguments is not [{ Role: "receiver", Value: { } receiver }, var key] ||
                receiver.Origin.Length == 0 ||
                group.Any(c => c.Arguments.Length != 2 || c.Arguments[0].Value != receiver)) continue;
            var calls = native.Calls.Where(c => c.Candidates.Any(n => CallSite.Signature(n) == target)).ToArray();
            if (calls.Length < 2 || calls.Length > 64 || group.Count() != 1 && group.Count() != calls.Length) continue;
            static BoundArgument[] Args(CallSite c) => c.Candidates.Length == 1 ? c.Arguments : c.SharedArguments ?? [];
            if (calls.Any(c => Args(c) is not [{ Role: "receiver", Value: not null }, { Value: not null }] ||
                Args(c)[1].Type != key.Type || !c.Candidates.SequenceEqual(calls[0].Candidates))) continue;
            if (calls[0].Candidates.Length > 1)
            {
                var sites = calls.Select(c => c.Site).ToHashSet();
                var ops = native.Blocks.SelectMany(b => b.Instructions).Where(i => sites.Contains(i.IP)).ToArray();
                if (ops.Length != sites.Count || ops.Any(i => i.FlowControl != Iced.Intel.FlowControl.Call ||
                    i.NearBranchTarget != ops[0].NearBranchTarget)) continue;
            }
            CallSite? Parent(CallSite c) => Producer(native, Args(c)[0].Value!.Origin);
            if (calls.Where(c => !calls.Contains(Parent(c))).ToArray() is not [var first]) continue;
            var root = Args(first)[0].Value!;
            if (Parent(first) is { } source)
            {
                if (Target(source) is not string name || Producer(cil, receiver.Origin) is not { } peer || Target(peer) != name ||
                    native.Calls.Count(c => Target(c) == name) != 1 || cil.Calls.Count(c => Target(c) == name) != 1) continue;
            }
            else if (Path(native, root) is not string path || Path(cil, receiver) != path) continue;

            List<CallSite> chain = [first];
            while (chain.Count < calls.Length && calls.Where(c => Parent(c) == chain[^1]).ToArray() is [var next] &&
                Follows(native, chain[^1], next)) chain.Add(next);
            if (chain.Count != calls.Length) continue;
            var keys = chain.Select(c => Key(native, Args(c)[1].Value, key.Type)).ToArray();
            if (keys.Contains(null) || keys.Distinct().Count() != keys.Length) continue;
            if (group.Count() == 1)
            {
                if (key.Type is not ("System.String" or "System.Int32") || !CilIteration.Matches(cil, decoded, group.Single(), keys)) continue;
            }
            else if (TruthArms.UnavoidableOrder(cil, [.. group]) is not { } ordered ||
                !ordered.Select(c => Key(cil, c.Arguments[1].Value, key.Type)).SequenceEqual(keys)) continue;
            compared?.Invoke(Code);
            return Difference(native, imageBase, chain[1].Site, Code, $"{target}({keys[1]}) on result of lookup({keys[0]})",
                $"{target}({keys[1]}) on original receiver");
        }
        return null;
    }

    static string? Key(MethodContract body, FrameValue? value, string type) => (type, value?.Kind) switch
    {
        ("System.String", "usage") or ("System.Int32", "integer") => value.Text,
        _ => Path(body, value)
    };

    static bool Follows(MethodContract body, CallSite first, CallSite next)
    {
        var block = body.Flow.FirstOrDefault(b => b.Sites.Contains(first.Site));
        HashSet<ulong> seen = [];
        while (block != null && seen.Add(block.Start))
        {
            if (block.Sites.Contains(next.Site))
                return !block.Sites.Contains(first.Site) || Array.IndexOf(block.Sites, first.Site) < Array.IndexOf(block.Sites, next.Site);
            ulong successor;
            if (block.Edges is [var edge]) successor = edge.Target;
            else if (body.Predicates.FirstOrDefault(p => block.Sites.Contains(p.Site)) is { IsNullTrap: true } trap)
                successor = trap.Condition == Iced.Intel.Mnemonic.Je ? trap.Fallthrough : trap.Taken;
            else return false;
            block = body.Flow.FirstOrDefault(b => b.Start == successor);
        }
        return false;
    }
}

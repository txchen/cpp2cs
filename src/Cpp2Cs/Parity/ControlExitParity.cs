using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static class ControlExitParity
{
    const string Code = "CONTROL_EXIT_MISMATCH";

    internal static Finding? Compare(MethodContract native, MethodContract cil, CilBody decoded, ulong imageBase,
        PEReader? pe = null, MethodDefinitionHandle method = default, Action<string>? compared = null)
    {
        if (!native.CompleteExtent || !cil.CompleteExtent || native.OpaqueHandler || cil.OpaqueHandler ||
            native.Fields.Any(f => f.IsWrite && f.Receiver == "static") ||
            native.Flow.Length == 0 || cil.Flow.Length == 0) return null;
        if (native.Signature.EndsWith("::MoveNext()->System.Boolean", StringComparison.Ordinal) &&
            cil.Signature.EndsWith("::MoveNext()->System.Boolean", StringComparison.Ordinal) &&
            StateDispatch.TryExtractNative(native, false) is { } left && StateDispatch.TryExtractCil(cil, decoded, false) is { } right)
            return Retry(native, left, cil, right, imageBase, compared);

        if (cil.Returns.Length != 1 || cil.Flow.Any(b => b.Edges.Length > 1) || ControlFlow.HasCycle(cil.Flow) ||
            cil.Predicates.Length != 0 || native.Predicates.Length != 1 ||
            native.Fields.Any(f => f.IsWrite) || cil.Fields.Any(f => f.IsWrite) || decoded.Instructions.Any(i => i.Op.Name is "calli" or "jmp")) return null;
        foreach (var guard in NullGuards(native))
        {
            var nonNull = native.Flow.FirstOrDefault(b => b.Start == guard.NonNullTarget);
            var fallback = native.Flow.FirstOrDefault(b => b.Start == guard.NullTarget);
            if (nonNull == null || fallback == null || nonNull == fallback ||
                native.Calls.Where(c => nonNull.Sites.Contains(c.Site)).ToArray() is not [var use] ||
                Target(use) is not string target || use.Arguments.FirstOrDefault(a => a.Role == "receiver")?.Value?.Origin != guard.Origin ||
                cil.Calls.Where(c => Target(c) == target).ToArray() is not [{ Callvirt: true } peer] ||
                peer.Arguments.FirstOrDefault(a => a.Role == "receiver")?.Value is not { } receiver ||
                cil.Returns[0].SourceCall != peer.Site || !DefaultExit(native, fallback, nonNull, use, out string value)) continue;
            var source = Producer(native, guard.Origin);
            if (source == null)
            {
                if (Root(native, guard.Origin) is not string origin || Path(cil, receiver) != origin || cil.Calls.Length != 1) continue;
            }
            else
            {
                if (Target(source) is not string producer || Producer(cil, receiver.Origin) is not { } actual || cil.Calls.Length != 2) continue;
                var owner = cil;
                if (Target(actual) != producer)
                {
                    if (pe == null || CilClosure.Read(pe, method, new HashSet<string> { target, producer })
                        .Where(b => b.Path.Length == 1 && (ulong)b.Path[0].Offset == actual.Site).ToArray() is not [{ SmallHelper: true } helper] ||
                        helper.Contract.Calls is not [var forwarded] || helper.Contract.Returns is not [var ret] || ret.SourceCall != forwarded.Site) continue;
                    owner = helper.Contract;
                    actual = forwarded;
                }
                if (Target(actual) != producer || Path(native, new("result", producer, Origin: guard.Origin)) is not string before ||
                    Path(owner, new("result", producer, Origin: $"call:{actual.Site}")) != before) continue;
            }
            compared?.Invoke(Code);
            return Difference(native, imageBase, guard.Site, Code, $"return {value} on null before {target}", $"unconditional callvirt {target}");
        }
        return null;
    }

    static IEnumerable<NullBranch> NullGuards(MethodContract body)
    {
        foreach (var g in body.NullBranches)
            if (!g.Unity && body.Flow.Any(b => b.Start == body.Entry && b.Sites.Contains(g.Site))) yield return g;
        var p = body.Predicates[0];
        if (p.IsNullTrap || p.Condition is not (Mnemonic.Je or Mnemonic.Jne) ||
            !RuntimeGuards.IsNullTest(p.Flags, out var reg) || reg != Register.RAX ||
            body.Blocks.FirstOrDefault(b => b.Start == body.Entry) is not { } entry ||
            p.Flags is not { } test || !entry.Instructions.Any(i => i.IP == test.IP) ||
            !entry.Instructions.Any(i => i.IP == p.Site) ||
            body.Calls.Where(c => entry.Instructions.Any(i => i.IP == c.Site)).ToArray() is not [var source] ||
            source.Site >= test.IP || test.IP >= p.Site) yield break;
        var info = new InstructionInfoFactory();
        if (entry.Instructions.Where(i => i.IP > source.Site && i.IP < test.IP).Any(i =>
            info.GetInfo(i).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == reg &&
                r.Access is not (OpAccess.Read or OpAccess.CondRead)))) yield break;
        bool zero = p.Condition == Mnemonic.Je;
        yield return new(p.Site, $"result:{source.Site:X}", zero ? p.Taken : p.Fallthrough, zero ? p.Fallthrough : p.Taken);
    }

    static bool DefaultExit(MethodContract body, ContractBlock fallback, ContractBlock nonNull, CallSite use, out string value)
    {
        value = "0";
        var calls = body.Calls.Where(c => fallback.Sites.Contains(c.Site)).ToArray();
        if (calls.Length == 0 && fallback.Edges.Length == 0 &&
            (use.Result == null || body.Layout?.Sizes.ContainsKey(use.Result.Type) != true) &&
            body.Returns.Any(r => fallback.Sites.Contains(r.Site) && r.Value is "0" or "null")) return true;
        if (body.Layout == null || use.Result is not { } result || Target(use) is not string target ||
            !body.Layout.Sizes.TryGetValue(result.Type, out int size) || body.Returns.Length == 0 || body.Returns.Any(r => r.Type != result.Type) ||
            Win64StructFlow.Returned(body, nonNull.Start, result.Type, size) != target) return false;
        string? origin = Win64StructFlow.Returned(body, fallback.Start, result.Type, size);
        if (calls.Length == 0 && origin == "zero")
        {
            value = $"default({result.Type})";
            return true;
        }
        if (calls is not [var getter] || Target(getter) is not string name || origin != name ||
            getter.Result?.Type != result.Type || getter.Arguments.Any(a => a.Role != "result" || !a.IsImplicit) ||
            !new[] { "zero", "default" }.Any(property =>
                name.EndsWith($"::get_{property}()->{result.Type}", StringComparison.OrdinalIgnoreCase))) return false;
        value = name;
        return true;
    }

    internal static Finding? Retry(MethodContract native, StateDispatch left, MethodContract cil, StateDispatch right,
        ulong imageBase, Action<string>? compared = null)
    {
        if (left.OrderedStates is not [0, 1] || right.OrderedStates is not [0, 1]) return null;
        static ContractBlock[]? Active(MethodContract body, StateDispatch dispatch)
        {
            var blocks = body.Flow.ToDictionary(b => b.Start);
            HashSet<ulong> visited = [];
            Stack<ulong> pending = new(dispatch.Entries.Values);
            List<ContractBlock> exits = [];
            while (pending.TryPop(out ulong address))
            {
                if (!visited.Add(address)) continue;
                if (!blocks.TryGetValue(address, out var block) || dispatch.HeaderBlocks.Contains(address)) return null;
                if (block.Edges.Length == 0) exits.Add(block);
                foreach (var e in block.Edges)
                {
                    if (body.Predicates.Any(p => p.IsNullTrap && block.Sites.Contains(p.Site) &&
                        (p.Condition == Mnemonic.Je ? p.Taken : p.Fallthrough) == e.Target)) continue;
                    pending.Push(e.Target);
                }
            }
            return [.. exits];
        }

        static bool Yield(MethodContract body, ContractBlock block) =>
            body.Returns.Any(r => block.Sites.Contains(r.Site) && r.Value == "1") &&
            body.Fields.Where(f => f.IsWrite && f.Receiver == "this" && block.Sites.Contains(f.Site) && f.Field == "<>1__state")
                .ToArray() is [{ Value: "1" }] && body.Fields.Any(f => f.IsWrite && f.Field == "<>2__current" && f.Receiver == "this" && block.Sites.Contains(f.Site));

        if (Active(native, left) is not [var retry] || !Yield(native, retry) || Active(cil, right) is not { } exits ||
            !exits.Any(b => Yield(cil, b))) return null;
        compared?.Invoke(Code);
        if (!exits.Any(b => cil.Returns.Any(r => b.Sites.Contains(r.Site) && r.Value == "0") &&
            cil.Predicates.Any(p => !right.HeaderBlocks.Any(h => cil.Flow.Any(x => x.Start == h && x.Sites.Contains(p.Site))) &&
                (p.Taken == b.Start || p.Fallthrough == b.Start)))) return null;
        return Difference(native, imageBase, retry.Start, Code, "active states yield and resume at state 1", "active branch returns false");
    }
}

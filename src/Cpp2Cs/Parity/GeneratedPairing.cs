using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

record GeneratedBody(string Key, string Owner, string Kind, string Signature, HashSet<string> Callees, HashSet<string> Witnesses)
{
    public string Modes { get; init; } = "";
    public CapturedField[] Captures { get; init; } = [];
}
record CapturedField(string Scope, string Type, string Name);
record GeneratedPair(GeneratedBody Original, GeneratedBody Candidate);

static class GeneratedPairing
{
    public static Dictionary<(string Owner, string Scope, string Field), (string Original, string Candidate)> CaptureAliases(GeneratedBody[] originals, GeneratedBody[] candidates)
    {
        static Dictionary<(string Owner, string Scope, string Name), string> Unique(GeneratedBody[] bodies) => bodies.SelectMany(b => b.Captures.Select(c => (b.Owner, c.Scope, c.Name, c.Type))).Distinct().GroupBy(p => (p.Owner, p.Scope, p.Name)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Type);
        var right = Unique(candidates);
        return Unique(originals).Where(p => right.ContainsKey(p.Key)).ToDictionary(p => p.Key, p => (p.Value, right[p.Key]));
    }

    internal static Dictionary<string, MethodContract> PrivateHelpers(PEReader pe, IEnumerable<CilFamily> families,
        Func<string, bool> originalMethod)
    {
        var reader = pe.GetMetadataReader();
        var names = new CallNames(reader);
        var targets = families.SelectMany(f => f.Bodies.Where(b => b.Identity.OwnerKey == null))
            .SelectMany(b => b.Delegates.Where(d => d.DirectPointer).Select(d => d.Method)).ToHashSet();
        var candidates = reader.MethodDefinitions.Where(h =>
        {
            var method = reader.GetMethodDefinition(h);
            string member = reader.GetString(method.Name);
            return !member.Contains('<') && !member.Contains("__metadata_", StringComparison.Ordinal) &&
                method.RelativeVirtualAddress != 0 && method.GetGenericParameters().Count == 0 &&
                (method.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Virtual | MethodAttributes.SpecialName)) == MethodAttributes.Private &&
                names.Method(h) is { } name && targets.Contains(name) && !originalMethod(name);
        }).ToHashSet();
        Dictionary<string, MethodContract> result = [];
        if (candidates.Count == 0) return result;
        Dictionary<MethodDefinitionHandle, int> uses = [];
        foreach (var handle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0 || (method.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL) continue;
            foreach (var op in CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader).Instructions)
                if (op.Member.Kind == HandleKind.MethodDefinition && candidates.Contains((MethodDefinitionHandle)op.Member))
                {
                    var target = (MethodDefinitionHandle)op.Member;
                    uses[target] = uses.GetValueOrDefault(target) + 1;
                }
        }
        foreach (var group in candidates.GroupBy(h => names.Method(h)!))
            if (group.ToArray() is [var h] && uses.GetValueOrDefault(h) == 1 && CilFamilies.Modes(reader, h) == CilFamilies.NoModes)
                result.Add(group.Key, CilContract.Read(pe, h));
        return result;
    }

    record Registration(string Slot, string Constructor, string Method);

    static (string Signature, string Origin, string Pointer)? SharedConstructor(MethodContract body, CallSite ctor)
    {
        if (ctor.Candidates.Length < 2 || !ctor.Candidates.All(n =>
            n.EndsWith("::.ctor(System.Object,System.IntPtr)->System.Void", StringComparison.Ordinal))) return null;
        var block = body.Blocks.FirstOrDefault(b => b.Instructions.Any(i => i.IP == ctor.Site && i.Code == Code.Call_rel32_64));
        if (block == null) return null;
        var setup = block.Instructions.TakeWhile(i => i.IP != ctor.Site).Reverse().TakeWhile(i => i.Mnemonic != Mnemonic.Call).ToArray();
        if (setup.Length == 0 || setup.Any(i => i.Code != Code.Mov_r64_rm64 &&
                !(i.Mnemonic == Mnemonic.Xor && i.Op0Register == Register.R9D && i.Op1Register == Register.R9D)) ||
            setup.Any(i => i.Op0Register == Register.RAX) ||
            setup.Count(i => i.Op0Register == Register.RDX) != 1 ||
            setup.Where(i => i.Op0Register == Register.RCX).ToArray() is not [{ Op1Register: Register.RAX }] ||
            setup.Where(i => i.Op0Register == Register.R8).ToArray() is not [{ IsIPRelativeMemoryOperand: true } load] ||
            body.Usages.Where(u => u.Site == load.IP).ToArray() is not [{ Usage: { Kind: 3 } usage }] ||
            body.Usages.Count(u => u.Usage == usage) != 1) return null;
        var allocation = block.Instructions.TakeWhile(i => i.IP != ctor.Site).LastOrDefault(i => i.Mnemonic == Mnemonic.Call);
        if (allocation.Code != Code.Call_rel32_64 ||
            body.Calls.FirstOrDefault(c => c.Site == allocation.IP)?.RuntimeHelper is not { } helper ||
            ctor.Candidates.Where(n => helper == $"helper il2cpp_object_new({n[(n.IndexOf('!') + 1)..n.IndexOf("::", StringComparison.Ordinal)]})")
                .ToArray() is not [var signature]) return null;
        return (signature, $"new:{allocation.IP:X}", usage.Value);
    }

    static IEnumerable<Registration> Slots(MethodContract body, MethodContract[] children, bool native)
    {
        static string Name(string s) => CalleeEquivalence.NormalizeBcl(CallSite.Signature(s));
        foreach (var ctor in body.Calls)
        {
            var shared = native ? SharedConstructor(body, ctor) : null;
            string? signature = shared?.Signature ?? ValueOriginParity.Target(ctor);
            if (signature == null || !signature.EndsWith("::.ctor(System.Object,System.IntPtr)->System.Void", StringComparison.Ordinal)) continue;
            string type = signature[(signature.IndexOf('!') + 1)..signature.IndexOf("::", StringComparison.Ordinal)];
            string method, origin;
            if (shared is { } bindingSite)
            {
                if (children.Where(c => bindingSite.Pointer == $"{c.Signature} [0x{c.Identity.Token:X8}]").ToArray() is not [var target]) continue;
                method = target.Signature;
                origin = bindingSite.Origin;
            }
            else if (native)
            {
                if (ctor.Arguments is not [{ Role: "receiver", Value: { } instance }, _,
                    { Value: { Kind: "method" or "method pointer" } pointer }] ||
                    children.Where(c => pointer.Text == c.Signature || pointer.Text == $"{c.Signature} [0x{c.Identity.Token:X8}]")
                        .ToArray() is not [var target] ||
                    body.Calls.SelectMany(c => c.Arguments).Count(a => a.Value?.Kind is "method" or "method pointer" &&
                        (a.Value.Text == target.Signature || a.Value.Text == $"{target.Signature} [0x{target.Identity.Token:X8}]")) != 1) continue;
                method = target.Signature;
                origin = instance.Origin;
                if (!origin.StartsWith("new:", StringComparison.Ordinal) || instance.Kind != "receiver" || instance.Text != type) continue;
            }
            else
            {
                if (body.Delegates.Where(d => d.Site == ctor.Site).ToArray() is not [{ DirectPointer: true } binding] ||
                    body.Delegates.Count(d => d.Method == binding.Method) != 1) continue;
                method = binding.Method;
                origin = $"call:{ctor.Site}";
            }
            bool Bound(FrameValue? value) => value?.Origin == origin ||
                native && value is { Kind: "delegate" } && value.Text == method &&
                body.Delegates.Any(d => d.Site == ctor.Site && d.Method == method);
            var uses = body.Calls.Where(c => c != ctor).SelectMany(c => c.Arguments
                .Where(p => Bound(p.Value)).Select(p => (Call: c, Arg: p))).ToArray();
            var stores = body.Fields.Where(f => f.IsWrite && (native ? f.Value : f.StoredOrigin) == origin).ToArray();
            if (uses.Length + stores.Length != 1) continue;
            ulong site = uses.Length == 1 ? uses[0].Call.Site : stores[0].Site;
            if (CallEvidence.Prefix(body, site) is not { } path ||
                path.FirstOrDefault(b => b.Sites.Contains(ctor.Site)) is not { } creation ||
                !path.SelectMany(b => b.Sites).TakeWhile(s => s != site).Contains(ctor.Site) ||
                BranchPolarityParity.MayReach(body.Flow.ToDictionary(b => b.Start), body.Entry, site, creation.Start)) continue;
            if (stores is [{ Receiver: "this", DeclaringType: { } owner, Coalesced: false, Access: Iced.Intel.OpAccess.Write } field] &&
                field.Type == type && body.Fields.Count(f => f.IsWrite && f.DeclaringType == owner && f.Field == field.Field) == 1)
                yield return new($"field {owner}::{field.Field}", Name(signature), method);
            if (uses is not [(var call, var arg)] || arg.Role is "receiver" or "result" || arg.Type != type ||
                ValueOriginParity.Target(call) is not { } callee || call.Dispatch != null || call.Slot != null ||
                body.Calls.Count(c => c.Candidates.Any(t => Name(t) == Name(callee))) != 1 ||
                !CallEvidence.Unambiguous(body, [call], callee)) continue;
            int slot = Array.IndexOf(call.Arguments.Where(p => p.Role is not ("receiver" or "result")).ToArray(), arg);
            yield return new($"call {Name(callee)} #{slot}", Name(signature), method);
        }
    }

    internal static (MethodContract Source, MethodContract Target)[] Registrations(MethodContract owner,
        MethodContract[] originals, GeneratedBody[] expected, CilFamily family, GeneratedPair[] paired,
        Func<string, bool>? eligible, Func<string, MethodContract?>? helper)
    {
        if (family.Bodies.Where(b => b.Identity.OwnerKey == null).ToArray() is not [var parent] ||
            owner.Signature != parent.Signature || eligible?.Invoke(owner.Key) == false) return [];
        var parents = paired.Where(p => p.Original.Kind == "state" && eligible?.Invoke(p.Original.Key) != false)
            .Select(p => (Source: originals.Single(c => c.Key == p.Original.Key), Target: family.Bodies.Single(c => c.Key == p.Candidate.Key)))
            .Prepend((Source: owner, Target: parent)).ToArray();
        IEnumerable<(int Parent, Registration Site)> Sites(bool native)
        {
            foreach (var (index, pair) in parents.Index())
            {
                if (pair.Target.Delegates.Length == 0 || !pair.Source.CompleteExtent ||
                    index == 0 && (pair.Source.OpaqueHandler || !pair.Target.CompleteExtent || pair.Target.OpaqueHandler) ||
                    index != 0 && !pair.Target.CompleteExtent && !pair.Target.OpaqueHandler ||
                    ControlFlow.HasCycle(pair.Source.Flow) || ControlFlow.HasCycle(pair.Target.Flow)) continue;
                foreach (var registration in Slots(native ? pair.Source : pair.Target, native ? originals : family.Bodies, native))
                    yield return (index, registration);
            }
        }
        var left = Sites(true).ToLookup(r => (r.Parent, r.Site.Slot, r.Site.Constructor), r => r.Site);
        var right = Sites(false).ToLookup(r => (r.Parent, r.Site.Slot, r.Site.Constructor), r => r.Site);
        List<(MethodContract Source, MethodContract Target)> proposals = [];
        foreach (var group in left)
        {
            if (group.ToArray() is not [var before] || right[group.Key].ToArray() is not [var after] ||
                originals.Where(b => b.Signature == before.Method).ToArray() is not [var source] ||
                eligible?.Invoke(source.Key) == false || paired.Any(p => p.Original.Key == source.Key) ||
                expected.SingleOrDefault(g => g.Key == source.Key) is not { Kind: "lambda" or "local" } x) continue;
            var targets = family.Bodies.Where(b => b.Signature == after.Method).ToArray();
            MethodContract target;
            if (targets is [var child])
            {
                if (paired.Any(p => p.Candidate.Key == child.Key) ||
                    family.Generated.SingleOrDefault(g => g.Key == child.Key) is not { Kind: "lambda" or "local" } y ||
                    x.Owner != y.Owner || x.Modes != y.Modes || x.Signature != y.Signature) continue;
                target = child;
            }
            else if (targets.Length == 0 && source.Identity.DeclaringType == owner.Identity.DeclaringType &&
                x.Modes == CilFamilies.NoModes && helper?.Invoke(after.Method) is { } local &&
                local.Identity.DeclaringType == parent.Identity.DeclaringType &&
                local.Signature[local.Signature.IndexOf('(')..] == x.Signature) target = local;
            else continue;
            if (source.Identity.GenericArity == target.Identity.GenericArity) proposals.Add((source, target));
        }
        return [.. proposals.Where(p => proposals.Count(q => q.Source.Key == p.Source.Key || q.Target.Key == p.Target.Key) == 1)];
    }

    internal static IEnumerable<GeneratedPair> Creations(MethodContract owner, MethodContract[] originals,
        GeneratedBody[] expected, CilFamily family, GeneratedPair[] matched)
    {
        if (family.Bodies.Where(b => b.Identity.OwnerKey == null).ToArray() is not [var parent] ||
            parent.Delegates.Length == 0) yield break;

        static string Constructor(string signature) => CalleeEquivalence.NormalizeBcl(CallSite.Signature(signature));

        string[]? Targets(MethodContract body, string ctor)
        {
            if (!body.CompleteExtent || body.OpaqueHandler || ControlFlow.HasCycle(body.Flow)) return null;
            var calls = body.Calls.Where(c => c.Candidates.Any(n => Constructor(n) == ctor)).ToArray();
            if (calls.Length == 0 || calls.Any(c => c.Candidates.Length != 1)) return null;
            if (calls.Length > 1)
            {
                if (TruthArms.UnavoidableOrder(body, calls) is not { } ordered) return null;
                calls = ordered;
            }
            List<string> targets = [];
            foreach (var call in calls)
            {
                var bindings = body.Delegates.Where(d => d.Site == call.Site && Constructor(d.Constructor) == ctor).ToArray();
                if (bindings is [var binding] && body.Delegates.Count(d => d.Method == binding.Method) == 1)
                    targets.Add(binding.Method);
                else if (ReferenceEquals(body, owner) && bindings.Length == 0 && call.Arguments is
                    [{ Role: "receiver" }, _, { Value: { Kind: "method" or "method pointer" } pointer }] &&
                    originals.Where(b => pointer.Text == b.Signature || pointer.Text == $"{b.Signature} [0x{b.Identity.Token:X8}]")
                        .ToArray() is [var target] &&
                    body.Calls.Count(c => c.Arguments.Any(a => a.Value == pointer)) == 1)
                    targets.Add(target.Signature);
                else return null;
            }
            return targets.Distinct().Count() == targets.Count ? [.. targets] : null;
        }

        List<GeneratedPair> proposals = [];
        foreach (string ctor in parent.Delegates.Select(d => Constructor(d.Constructor)).Distinct())
        {
            if (Targets(owner, ctor) is not { } left || Targets(parent, ctor) is not { } right || left.Length != right.Length) continue;
            List<GeneratedPair> pairs = [];
            foreach (var (before, after) in left.Zip(right))
            {
                if (originals.Where(b => b.Signature == before).ToArray() is not [var source] ||
                    family.Bodies.Where(b => b.Signature == after).ToArray() is not [var target] ||
                    expected.SingleOrDefault(g => g.Key == source.Key) is not { Kind: "lambda" or "local" } x ||
                    family.Generated.SingleOrDefault(g => g.Key == target.Key) is not { Kind: "lambda" or "local" } y ||
                    x.Owner != y.Owner || x.Signature != y.Signature || x.Modes != y.Modes ||
                    source.Identity.GenericArity != target.Identity.GenericArity ||
                    matched.Any(p => (p.Original == x) != (p.Candidate == y))) break;
                pairs.Add(new(x, y));
            }
            if (pairs.Count == left.Length) proposals.AddRange(pairs.Except(matched));
        }
        var outgoing = proposals.ToLookup(p => p.Original.Key);
        var incoming = proposals.ToLookup(p => p.Candidate.Key);
        foreach (var pair in proposals)
            if (outgoing[pair.Original.Key].Count() == 1 && incoming[pair.Candidate.Key].Count() == 1)
                yield return pair;
    }

    public static GeneratedPair[] Match(GeneratedBody[] originals, GeneratedBody[] candidates)
    {
        var aliases = CaptureAliases(originals, candidates);
        IEnumerable<string> Witnesses(GeneratedBody body) => body.Callees.Concat(body.Witnesses).Concat(body.Captures.Where(c => aliases.ContainsKey((body.Owner, c.Scope, c.Name))).Select(c => $"capture:{c.Scope}:{c.Name}"));
        static (string Owner, string Kind, string Signature) Group(GeneratedBody b) => (b.Owner, b.Kind, b.Signature);
        var groups = candidates.ToLookup(Group);
        List<GeneratedPair> result = [];
        foreach (var family in originals.GroupBy(Group))
        {
            var left = family.ToHashSet();
            var right = groups[family.Key].ToHashSet();
            void Accept(GeneratedPair pair)
            {
                result.Add(pair); left.Remove(pair.Original); right.Remove(pair.Candidate);
            }
            if (family.Key.Kind == "state")
            {
                if (left.Count == 1 && right.Count == 1) Accept(new(left.Single(), right.Single()));
                continue;
            }
            var comparer = HashSet<string>.CreateSetComparer();
            var exact = right.ToLookup(b => b.Callees, comparer);
            foreach (var group in left.GroupBy(b => b.Callees, comparer).ToArray())
                if (group.Key.Count != 0 && group.ToArray() is [var a] && exact[group.Key].ToArray() is [var b]) Accept(new(a, b));
            foreach (bool calleesOnly in new[] { true, false })
            {
                while (left.Count != 0 && right.Count != 0)
                {
                    ILookup<string, GeneratedBody> Index(IEnumerable<GeneratedBody> bodies) => bodies.SelectMany(b => (calleesOnly ? b.Callees : Witnesses(b)).Distinct().Select(w => (w, b))).ToLookup(p => p.w, p => p.b);
                    var peers = Index(right);
                    HashSet<GeneratedPair> edges = [];
                    foreach (var group in Index(left))
                        if (group.ToArray() is [var a] && peers[group.Key].ToArray() is [var b]) edges.Add(new(a, b));
                    var outgoing = edges.ToLookup(e => e.Original); var incoming = edges.ToLookup(e => e.Candidate);
                    var pairs = edges.Where(e => outgoing[e.Original].Count() == 1 && incoming[e.Candidate].Count() == 1).ToArray();
                    if (pairs.Length == 0) break;
                    foreach (var pair in pairs) Accept(pair);
                }
            }
        }
        return [.. result];
    }
}

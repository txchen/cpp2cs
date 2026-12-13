using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

static class LiteralParity
{
    static bool Diagnostic(string name, ParityOptions? options) => options?.LogCalls.Contains(name) == true || name is "UnityEngine.CoreModule.dll!UnityEngine.Debug::Log(System.Object)->System.Void" or "UnityEngine.CoreModule.dll!UnityEngine.Debug::LogWarning(System.Object)->System.Void" or "UnityEngine.CoreModule.dll!UnityEngine.Debug::LogError(System.Object)->System.Void" or "UnityEngine.CoreModule.dll!UnityEngine.Debug::LogFormat(System.String,System.Object[])->System.Void" or "System.Console.dll!System.Console::WriteLine(System.String)->System.Void";

    static bool IsPureFloatStructCtor(CallSite call) => call.Candidates is [var name] && (
        name.Contains("!UnityEngine.Vector2::.ctor(", StringComparison.Ordinal) ||
        name.Contains("!UnityEngine.Vector3::.ctor(", StringComparison.Ordinal) ||
        name.Contains("!UnityEngine.Vector4::.ctor(", StringComparison.Ordinal) ||
        name.Contains("!UnityEngine.Quaternion::.ctor(", StringComparison.Ordinal) ||
        name.Contains("!UnityEngine.Color::.ctor(", StringComparison.Ordinal));

    static bool IsOpaqueCollectionPlumbing(string key)
    {
        string normalized = CalleeEquivalence.NormalizeBcl(key);
        return normalized.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.Pool.CollectionPool`", StringComparison.Ordinal) ||
            normalized.StartsWith("UnityEngine.CoreModule.dll!UnityEngine.Pool.PooledObject`", StringComparison.Ordinal) ||
            normalized.StartsWith("mscorlib.dll!System.Collections.Generic.List`1", StringComparison.Ordinal) ||
            normalized.StartsWith("mscorlib.dll!System.Collections.Generic.HashSet`1", StringComparison.Ordinal) ||
            normalized.StartsWith("mscorlib.dll!System.Collections.Generic.Queue`1", StringComparison.Ordinal) ||
            normalized.StartsWith("mscorlib.dll!System.Collections.Generic.Dictionary`2", StringComparison.Ordinal);
    }

    static (bool AddSub, bool MulDiv) ClassifySseUse(BasicBlock[] blocks, ulong site)
    {
        foreach (var block in blocks)
        {
            for (int k = 0; k < block.Instructions.Length; k++)
            {
                var ins = block.Instructions[k];
                if (ins.IP != site) continue;
                if (ins.Mnemonic is Mnemonic.Addss or Mnemonic.Addsd or Mnemonic.Subss or Mnemonic.Subsd)
                    return (true, false);
                if (ins.Mnemonic is Mnemonic.Mulss or Mnemonic.Mulsd or Mnemonic.Divss or Mnemonic.Divsd)
                    return (false, true);
                if (ins.Mnemonic is not (Mnemonic.Movss or Mnemonic.Movsd) || ins.Op0Kind != OpKind.Register)
                    return (false, false);
                var reg = ins.Op0Register.GetFullRegister();
                bool addSub = false, mulDiv = false;
                for (int m = k + 1; m < block.Instructions.Length; m++)
                {
                    var next = block.Instructions[m];
                    bool usesReg = (next.Op0Kind == OpKind.Register && next.Op0Register.GetFullRegister() == reg)
                        || (next.Op1Kind == OpKind.Register && next.Op1Register.GetFullRegister() == reg);
                    if (usesReg)
                    {
                        if (next.Mnemonic is Mnemonic.Addss or Mnemonic.Addsd or Mnemonic.Subss or Mnemonic.Subsd)
                            addSub = true;
                        else if (next.Mnemonic is Mnemonic.Mulss or Mnemonic.Mulsd or Mnemonic.Divss or Mnemonic.Divsd)
                            mulDiv = true;
                    }
                    if (next.FlowControl is FlowControl.Call or FlowControl.IndirectCall) break;
                    if (next.Op0Kind == OpKind.Register && next.Op0Register.GetFullRegister() == reg)
                        break;
                }
                return (addSub, mulDiv);
            }
        }
        return (false, false);
    }

    public static IEnumerable<Finding> Floats(MethodContract original, MethodContract candidate, ulong imageBase, bool multiplicity)
    {
        bool opaque = original.OpaqueHandler || candidate.OpaqueHandler;
        if (!candidate.CompleteExtent && (!candidate.OpaqueHandler || candidate.Unknowns.Any(u => u.Reason != "Check the exception handler paths."))) yield break;
        if (candidate.Calls.Length != 0)
        {
            var originalCounts = original.Calls
                .Where(c => c.Candidates.Length == 1)
                .GroupBy(c => CalleeEquivalence.NormalizeBcl(c.Candidates[0].Split(" slot ", 2)[0]), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            Dictionary<string, int> candidateCounts = new(StringComparer.Ordinal);
            foreach (var c in candidate.Calls)
            {
                if (IsPureFloatStructCtor(c)) continue;
                if (c.Candidates is not [var name]) yield break;
                string key = CalleeEquivalence.NormalizeBcl(name.Split(" slot ", 2)[0]);
                if (opaque && IsOpaqueCollectionPlumbing(key)) continue;
                int count = candidateCounts.GetValueOrDefault(key) + 1;
                candidateCounts[key] = count;
                if (count > originalCounts.GetValueOrDefault(key)) yield break;
            }
        }
        var available = candidate.Literals.Where(l => l.Width is 4 or 8 && (l.Text.EndsWith('f') || l.Text.EndsWith('d'))).ToList();
        static double Value(LiteralUse l) => l.Width == 4 ? BitConverter.UInt32BitsToSingle((uint)l.Bits) : BitConverter.UInt64BitsToDouble(l.Bits);
        static bool Near(LiteralUse left, LiteralUse right) => left.Width == right.Width && Math.Abs(Value(left) - Value(right)) <= Math.Abs(Value(left)) * 0.0001;
        var required = original.Literals.Where(l => l.Width is 4 or 8 && (l.Text.EndsWith('f') || l.Text.EndsWith('d')) && double.IsFinite(Value(l)) && Value(l) is not (0 or 1 or -1)).Where(l => original.CompleteExtent || l.Site >= imageBase && original.Fragments.Any(f => l.Site - imageBase >= f.Begin && l.Site - imageBase < f.End)).ToArray();
        HashSet<ulong> matchedSites = [];
        void Match(Func<LiteralUse, LiteralUse, bool> agrees)
        {
            foreach (var literal in required.Where(l => !matchedSites.Contains(l.Site)))
            {
                int index = available.FindIndex(peer => agrees(literal, peer));
                if (index < 0) continue;
                matchedSites.Add(literal.Site);
                available.RemoveAt(index);
            }
        }
        Match((a, b) => a.Width == b.Width && a.Bits == b.Bits);
        Match(Near);
        Match((a, b) => original.ScalarOperations.FirstOrDefault(op => (op.LiteralSite ?? op.Site) == a.Site) is { } operation && candidate.ScalarOperations.Any(op => op.LiteralSite == b.Site && ScalarMathParity.Equivalent(operation, op)));
        bool candHasAddSub = candidate.Operations.Any(op => op.Operator is "add" or "sub");
        bool candHasMulDiv = candidate.Operations.Any(op => op.Operator is "mul" or "div");
        if (original.Blocks.Length != 0 && (candHasAddSub || candHasMulDiv))
        {
            Match((a, b) =>
            {
                if (a.Width != b.Width) return false;
                var (usedInAddSub, usedInMulDiv) = ClassifySseUse(original.Blocks, a.Site);
                double va = Value(a), vb = Value(b);
                if (usedInAddSub && candHasAddSub && Math.Abs(va + vb) <= Math.Abs(va) * 0.0001)
                    return true;
                if (usedInMulDiv && candHasMulDiv && vb != 0 && Math.Abs(va - 1.0 / vb) <= Math.Abs(va) * 0.0001)
                    return true;
                return false;
            });
        }
        foreach (var group in required.GroupBy(l => (l.Width, l.Bits)))
        {
            int matched = group.Count(l => matchedSites.Contains(l.Site));
            if (matched == group.Count() || matched > 0 && (!multiplicity || original.Flow is not [var native] || native.Sites.Length > 120 || candidate.Flow is not [var il] || il.Sites.Length > 80)) continue;
            string code = matched != 0 ? "CONST_FLOAT_MULTIPLICITY" : original.CompleteExtent ? "CONST_FLOAT_MISSING" : "TRUNCATED_FLOAT_MISSING";
            var first = group.First();
            yield return new(code, "MEDIUM", $"0x{first.Site - imageBase:X8}", $"{first.Text}: {group.Count()}", $"{matched}", Reports.Fingerprint(new[] { original.Key, code, first.Text, group.Count().ToString(System.Globalization.CultureInfo.InvariantCulture), matched.ToString(System.Globalization.CultureInfo.InvariantCulture) }), false);
        }
    }

    [Flags]
    enum Use { None = 0, Functional = 1, Diagnostic = 2, Return = 4, Unaccounted = 8 }

    sealed record Summary(FrameValue? Return, Dictionary<FrameValue, ulong> Functional, Dictionary<FrameValue, ulong> Diagnostic, bool Complete, bool ReturnComplete)
    {
        public HashSet<int> Unaccounted { get; } = [];
        public bool DoesNotReturn { get; init; }
        public static readonly Summary Unresolved = new(null, [], [], false, false);
    }

    sealed class Sources
    {
        static readonly FrameValue Unknown = new("unknown", "");
        readonly List<HashSet<FrameValue>> choices = [];
        readonly Dictionary<HashSet<FrameValue>, FrameValue> ids = new(HashSet<FrameValue>.CreateSetComparer());

        readonly List<(string Target, FrameValue?[] Arguments, int Depth)> terms = [];

        public FrameValue? Call(string target, BoundArgument[] arguments)
        {
            var args = arguments.Select(a => Merge([a.Value])).ToArray();
            if (args.All(v => v == null)) return null;
            int depth = 1 + args.SelectMany(Alternatives).Where(v => v.Kind == "call term")
                .Select(v => terms[(int)v.Bits].Depth).DefaultIfEmpty().Max();
            if (depth > 3) return null;
            int id = terms.FindIndex(t => t.Target == target && t.Arguments.SequenceEqual(args));
            if (id < 0) { id = terms.Count; terms.Add((target, args, depth)); }
            return new("call term", "", (ulong)id);
        }

        public IEnumerable<FrameValue> Obligations(FrameValue expression)
        {
            if (expression.Kind != "call term") return [expression];
            return terms[(int)expression.Bits].Arguments.OfType<FrameValue>().SelectMany(Obligations);
        }

        public IEnumerable<FrameValue> Alternatives(FrameValue? value) => value?.Kind switch
        {
            "string choice" => choices[(int)value.Bits],
            "formal" or "call term" => [value],
            "string" or "usage" => [new("usage", value.Text)],
            _ => [Unknown]
        };

        public FrameValue? Bind(FrameValue? expression, BoundArgument[] args, bool includeLiterals = true) =>
            Merge(Alternatives(expression).Select(v => v.Kind == "formal" ? ((uint)v.Bits < (uint)args.Length ? args[(int)v.Bits].Value : Unknown) : includeLiterals ? v : null));

        public FrameValue? Merge(IEnumerable<FrameValue?> values)
        {
            var set = values.SelectMany(Alternatives).ToHashSet();
            if (set.Count == 0 || set.Contains(Unknown)) return null;
            if (set.Count == 1) return set.First();
            if (!ids.TryGetValue(set, out var id))
            {
                id = new("string choice", "", (ulong)choices.Count);
                choices.Add(set);
                ids.Add(set, id);
            }
            return id;
        }
    }

    static string TypeName(Type type) => type.IsGenericType
        ? type.GetGenericTypeDefinition().FullName + "<" + string.Join(',', type.GetGenericArguments().Select(TypeName)) + ">"
        : type.FullName!;

    static readonly HashSet<string> StringTypes = [typeof(string).FullName!, typeof(object).FullName!, .. typeof(string).GetInterfaces().Select(TypeName)];

    static bool StringParameter(string type)
    {
        if (!type.EndsWith("[]", StringComparison.Ordinal)) return StringTypes.Contains(type);
        string element = type[..^2];
        return StringTypes.Contains(element) || element.StartsWith('!');
    }

    static bool CarriesStrings(CallSite c) => c.Candidates.Length == 1 && (c.Result != null && StringTypes.Contains(c.Result.Type) ||
        c.Arguments.Any(a => a.Value?.Kind is "usage" or "string" || StringTypes.Contains(a.Type)));

    public static bool NeedsStrings(MethodContract body, bool hasReference) =>
        body.DiagnosticReloads.Length != 0 || body.StringReads.Length != 0 || body.StringSinks.Length != 0 ||
        body.Calls.Any(c => hasReference ? CarriesStrings(c) : c.Candidates.Length == 1 && c.Arguments.Any(a => a.Value?.Kind is "usage" or "string"));

    static BoundArgument[] Parameters(CallSite call) => [.. call.Arguments.Where(a => a.Role is not ("receiver" or "result")).OrderBy(a => a.Position)];

    static Use ParameterUse(Summary child, int i, Sources sources)
    {
        bool Includes(FrameValue? v) => sources.Alternatives(v).Any(a => a.Kind == "formal" && a.Bits == (ulong)i);
        return (child.Functional.Keys.Any(Includes) ? Use.Functional : Use.None) |
            (child.Diagnostic.Keys.Any(Includes) ? Use.Diagnostic : Use.None) |
            (Includes(child.Return) ? Use.Return : Use.None) | (child.Unaccounted.Contains(i) ? Use.Unaccounted : Use.None);
    }

    static HashSet<ulong> ConsumedResults(MethodContract body)
    {
        var sites = body.Returns.Where(r => r.SourceCall.HasValue).Select(r => r.SourceCall!.Value).ToHashSet();
        var operands = body.Calls.SelectMany(c => c.Arguments.Where(a => a.Role != "result").Select(a => a.Value))
            .Concat(body.StringSinks.Select(s => s.Value)).Concat(body.StringReads).Concat(body.Returns.Select(r => r.StringValue));
        foreach (var value in operands)
            if (ResultSite(value) is ulong site) sites.Add(site);
        return sites;
    }

    static ulong? ResultSite(FrameValue? value)
    {
        if (value == null) return null;
        ulong site;
        if (value.Origin.StartsWith("result:", StringComparison.Ordinal))
            return ulong.TryParse(value.Origin.AsSpan(7), System.Globalization.NumberStyles.HexNumber, null, out site) ? site : null;
        return value.Origin.StartsWith("call:", StringComparison.Ordinal) && ulong.TryParse(value.Origin.AsSpan(5), out site) ? site : null;
    }

    sealed record Sink(string Target, int Parameter, bool ArrayElement, FrameValue Expression);

    static Summary Summarize(MethodContract body, Sources sources, Func<CallSite, Summary?> callee, IReadOnlySet<string> nativeTargets,
        Func<string, int, bool> log, bool root, Func<FrameValue?, FrameValue?>? originalValue = null, ulong imageBase = 0, Func<Sink, bool>? terminal = null, HashSet<ulong>? consumed = null, BoundArgument[]? referenceFormals = null)
    {
        FrameValue? Resolve(FrameValue? v) => originalValue == null ? v : originalValue(v);
        bool complete = body.CompleteExtent && !body.OpaqueHandler;
        var summary = new Summary(sources.Merge(body.Returns.Select(r => Resolve(r.StringValue))), [], [], complete, complete && body.Returns.Length != 0);
        bool Deferred(CallSite c) => terminal != null && c.Result?.Type is "System.String" or "System.Object" && consumed?.Contains(c.Site) == true;
        void Record(FrameValue? value, Use use, ulong site)
        {
            if (sources.Merge([value]) is not { } expression) return;
            foreach (var obligation in sources.Obligations(expression))
            {
                if (use.HasFlag(Use.Functional)) summary.Functional.TryAdd(obligation, site);
                if (use.HasFlag(Use.Diagnostic)) summary.Diagnostic.TryAdd(obligation, site);
            }
        }
        bool Matched(string target, int parameter, FrameValue value, bool arrayElement = false) =>
            terminal != null && sources.Merge([value]) is { } expression && terminal(new(target, parameter, arrayElement, expression));
        foreach (var value in body.StringReads) Record(Resolve(value), Use.Functional, body.Entry);
        if (root)
            foreach (var exit in body.Returns)
            {
                var value = Resolve(exit.StringValue ?? (exit.SourceCall is ulong site ? new("result", "", Origin: $"result:{site:X}") : null));
                if (value != null && !Matched("return", 0, value)) Record(value, Use.Functional, exit.Site);
            }
        foreach (var call in body.Calls)
        {
            if (call.Candidates is not [var signature]) continue;
            if (originalValue != null && (call.Result == null || !body.CompleteExtent &&
                !(call.Site >= imageBase && body.Fragments.Any(f => call.Site - imageBase >= f.Begin && call.Site - imageBase < f.End)))) continue;
            string name = signature.Split(" slot ", 2)[0];
            var args = Parameters(call);
            var child = callee(call);
            foreach (var receiver in call.Arguments.Where(a => a.Role == "receiver")) Record(Resolve(receiver.Value), Use.Functional, call.Site);
            for (int i = 0; i < args.Length; i++)
            {
                var value = Resolve(args[i].Value);
                bool diagnostic = log(name, i);
                bool unaccounted = child != null && (child.Unaccounted.Contains(i) || referenceFormals != null &&
                    (child.DoesNotReturn || !child.Complete) && ParameterUse(child, i, sources) == Use.None);
                if (unaccounted && !diagnostic && referenceFormals != null)
                    foreach (var formal in sources.Alternatives(value).Where(v => v.Kind == "formal" && StringParameter(referenceFormals[(int)v.Bits].Type)))
                        summary.Unaccounted.Add((int)formal.Bits);
                if (value != null && (diagnostic || unaccounted && referenceFormals == null || child == null && !Deferred(call)) &&
                    !Matched(name, i, value)) Record(value, diagnostic ? Use.Diagnostic : Use.Functional, call.Site);
                args[i] = args[i] with { Value = diagnostic ? null : value };
            }
            foreach (var sink in body.StringSinks.Where(s => s.Call == call.Site))
            {
                var use = log(name, sink.Parameter) ? Use.Diagnostic : child == null ? Use.Functional : ParameterUse(child, sink.Parameter, sources);
                var value = Resolve(sink.Value);
                if (value == null) continue;
                if ((child == null || use.HasFlag(Use.Unaccounted)) && Matched(name, sink.Parameter, value, arrayElement: true))
                {
                    use &= ~Use.Unaccounted;
                    if (child == null || use == Use.None) continue;
                }
                Record(value, use == Use.Diagnostic ? use : Use.Functional | (use & Use.Diagnostic), call.Site);
            }
            if (child == null) continue;
            bool inlined = !nativeTargets.Contains(ParentingCall.Normalize(name));
            if (referenceFormals == null && !child.Complete && (inlined || args.Any(a => a.Value?.Kind is "formal" or "usage" or "string choice") || call.Result?.Type is "System.String" or "System.Object"))
                summary = summary with { Complete = false };
            foreach (var expression in child.Functional.Keys) Record(sources.Bind(expression, args, inlined), Use.Functional, call.Site);
            foreach (var expression in child.Diagnostic.Keys) Record(sources.Bind(expression, args, inlined), Use.Diagnostic, call.Site);
        }
        return summary;
    }

    static (Summary Root, Dictionary<ulong, Summary> Callees) Analyze(PEReader pe, ExpandedBody[] bodies, MethodDefinitionHandle entry, bool caller, Sources sources,
        IReadOnlySet<string> nativeTargets, ParityOptions? options, Func<string, int, bool> log)
    {
        var metadata = pe.GetMetadataReader();
        var names = new CallNames(metadata);
        var children = bodies.Where(b => b.Path.Length != 0).ToDictionary(b => (b.Path[^1].Caller, (ulong)b.Path[^1].Offset));
        Dictionary<ExpandedBody, Summary> summaries = [];
        foreach (var part in bodies.Reverse())
        {
            var method = part.Path.Length == 0 ? entry : part.Path[^1].Callee;
            var signature = metadata.GetMethodDefinition(method).DecodeSignature(names, (part.TypeArguments.ToImmutableArray(), part.MethodArguments.ToImmutableArray()));
            var bound = signature.ParameterTypes.Select((t, i) => new BoundArgument(i + (signature.Header.IsInstance ? 1 : 0), $"arg{i}", t, new("formal", "", (ulong)i))).ToArray();
            Summary? Callee(CallSite call)
            {
                if (call.Candidates is not [var name] || Diagnostic(name, options)) return null;
                if (children.TryGetValue((part.Contract, call.Site), out var child)) return summaries[child];
                return name.StartsWith(part.Contract.Identity.Image + "!", StringComparison.Ordinal) ? Summary.Unresolved : null;
            }
            FrameValue? Result(CallSite call) => Callee(call) is { ReturnComplete: true } child ? sources.Bind(child.Return, Parameters(call)) : null;
            bool Stops(CallSite call) => Callee(call) is { DoesNotReturn: true };
            var body = CilContract.Read(pe, method, arguments: bound, methodArguments: part.MethodArguments, typeArguments: part.TypeArguments, decoded: part.Decoded,
                stringResult: Result, stringJoin: (left, right) => sources.Merge([left, right]), stops: Stops);
            var summary = Summarize(body, sources, Callee, nativeTargets, log, caller && part.Path.Length == 0, referenceFormals: caller ? null : bound);
            if (summary.Return == null && signature.ReturnType is "System.String" or "System.Object" &&
                body.Returns.Any(r => r.SourceCall is ulong site && body.Calls.Any(c => c.Site == site && Callee(c) is { ReturnComplete: false })))
                summary = summary with { ReturnComplete = false };
            if (body.Returns.Length == 0 && body.CompleteExtent && !body.OpaqueHandler)
            {
                summary = summary with { DoesNotReturn = true };
            }
            summaries.Add(part, summary);
        }
        return (summaries[bodies[0]], bodies.Where(b => b.Path.Length == 1).ToDictionary(b => (ulong)b.Path[0].Offset, b => summaries[b]));
    }

    public static IEnumerable<Finding> Strings(MethodContract original, PEReader pe, MethodDefinitionHandle root, ExpandedBody[] expanded, ulong imageBase,
        ParityOptions? options, Func<string, int, bool>? diagnosticSlot, PEReader? originalPe)
    {
        var nativeTargets = original.Calls.SelectMany(c => c.Candidates).Select(n => ParentingCall.Normalize(n.Split(" slot ", 2)[0])).ToHashSet();
        var sources = new Sources();
        bool Log(string target, int i) => Diagnostic(target, options) || diagnosticSlot?.Invoke(target, i) == true;
        var (actual, candidates) = Analyze(pe, expanded, root, true, sources, nativeTargets, options, Log);
        Dictionary<string, Dictionary<MethodDefinitionHandle, Summary?>> originals = [];
        var referenceTargets = original.Calls.Where(CarriesStrings).SelectMany(c => c.Candidates).Concat(original.StringSinks.Select(s => s.Target)).Select(n => ParentingCall.Normalize(n.Split(" slot ", 2)[0])).ToHashSet();
        if (originalPe != null && referenceTargets.Any(n => n.StartsWith(original.Identity.Image + "!", StringComparison.Ordinal)))
        {
            var metadata = originalPe.GetMetadataReader();
            var names = new CallNames(metadata);
            bool referenceOnly = metadata.IsAssembly && metadata.GetAssemblyDefinition().GetCustomAttributes().Any(a =>
                names.Method(metadata.GetCustomAttribute(a).Constructor)?.EndsWith("!System.Runtime.CompilerServices.ReferenceAssemblyAttribute::.ctor()->System.Void", StringComparison.Ordinal) == true);
            var instantiations = original.Calls.Where(c => c.GenericArguments.Length != 0 && c.Candidates.Length == 1)
                .DistinctBy(c => c.Candidates[0]).ToArray();
            void Read(MethodDefinitionHandle h, string[] arguments)
            {
                string name = names.Method(h, [.. arguments])!;
                if (!referenceTargets.Contains(ParentingCall.Normalize(name)) || Diagnostic(name, options)) return;
                if (!originals.TryGetValue(name, out var definitions)) originals[name] = definitions = [];
                if (!definitions.TryAdd(h, null) || metadata.GetMethodDefinition(h).RelativeVirtualAddress == 0) return;
                var bodies = CilClosure.Read(originalPe, h, nativeTargets, initialDepth: 1, methodArguments: arguments).ToArray();
                if (bodies.Length == 0 || bodies[0].Contract.Returns.Length == 0) return;
                var (summary, _) = Analyze(originalPe, bodies, h, false, sources, nativeTargets, options, Log);
                if (!summary.DoesNotReturn && (summary.Complete || summary.ReturnComplete)) definitions[h] = summary;
            }
            if (!referenceOnly)
                foreach (var h in metadata.MethodDefinitions)
                {
                    int arity = metadata.GetMethodDefinition(h).GetGenericParameters().Count;
                    if (arity == 0) Read(h, []);
                    else foreach (var call in instantiations.Where(c => c.GenericArguments.Length == arity)) Read(h, call.GenericArguments);
                }
        }
        Summary? OriginalCallee(CallSite c)
        {
            if (c.Candidates is not [var name] || !originals.TryGetValue(name.Split(" slot ", 2)[0], out var definitions)) return null;
            var first = definitions.Values.First();
            if (first == null || definitions.Count == 1) return first;
            bool Agree(Dictionary<FrameValue, ulong> left, Dictionary<FrameValue, ulong> right) =>
                left.Keys.Where(v => sources.Alternatives(v).Any(a => a.Kind == "formal")).ToHashSet()
                    .SetEquals(right.Keys.Where(v => sources.Alternatives(v).Any(a => a.Kind == "formal")));
            return definitions.Values.All(s => s != null && s.Complete == first.Complete && s.ReturnComplete == first.ReturnComplete && s.Return == first.Return &&
                first.Unaccounted.SetEquals(s.Unaccounted) && Agree(first.Functional, s.Functional) && Agree(first.Diagnostic, s.Diagnostic)) ? first : null;
        }
        static string Target(CallSite call) => call.Candidates[0].Split(" slot ", 2)[0];
        FrameValue? Result(CallSite call, BoundArgument[] args, Summary? child, bool symbolic)
        {
            if (call.Candidates.Length != 1 || call.Result?.Type is null or "System.Void") return null;
            if (child != null) return child.ReturnComplete ? sources.Bind(child.Return, args) : null;
            return symbolic && call.Result.Type is "System.String" or "System.Object" ? sources.Call(Target(call), args) : null;
        }
        Summary? OriginalUses(CallSite call) => OriginalCallee(call) is { Complete: true } child ? child : null;
        HashSet<Sink> sinks = [];
        var consumed = ConsumedResults(expanded[0].Contract);
        void ReadSinks(Func<CallSite, FrameValue?> result)
        {
            var direct = CilContract.Read(pe, root, decoded: expanded[0].Decoded, stringResult: result, stringJoin: (a, b) => sources.Merge([a, b]),
                stops: c => candidates.GetValueOrDefault(c.Site) is { DoesNotReturn: true });
            Summarize(direct, sources, _ => null, nativeTargets, Log, true, terminal: sinks.Add, consumed: consumed);
        }
        ReadSinks(c => Result(c, Parameters(c), candidates.GetValueOrDefault(c.Site), OriginalCallee(c) == null));
        // Compare the call expression itself when the original implementation is unknown.
        if (candidates.Keys.Any(consumed.Contains))
            ReadSinks(c => OriginalCallee(c) == null ? Result(c, Parameters(c), null, true) : null);
        var calls = original.Calls.ToLookup(c => c.Site);
        Dictionary<ulong, FrameValue?> returns = [];
        FrameValue? Resolve(FrameValue? value)
        {
            if (ResultSite(value) is not ulong site) return value;
            if (!returns.TryGetValue(site, out var result))
            {
                returns[site] = null;
                if (calls[site].ToArray() is [var call]) result = Result(call, [.. Parameters(call).Select(a => a with { Value = Resolve(a.Value) })], OriginalCallee(call), true);
                returns[site] = result;
            }
            return result;
        }
        var expected = Summarize(original, sources, OriginalUses, nativeTargets, Log, true, Resolve, imageBase, sinks.Contains, ConsumedResults(original));
        return Differences(original, expected, actual, sources, imageBase);
    }

    public static IEnumerable<Finding> Strings(MethodContract original, MethodContract candidate, ulong imageBase, ParityOptions? options, Func<string, int, bool>? diagnosticSlot = null)
    {
        bool Log(string target, int i) => Diagnostic(target, options) || diagnosticSlot?.Invoke(target, i) == true;
        var sources = new Sources();
        var targets = new HashSet<string>();
        var expected = Summarize(original, sources, _ => null, targets, Log, true, v => v, imageBase);
        var actual = Summarize(candidate, sources, _ => null, targets, Log, true);
        return Differences(original, expected, actual, sources, imageBase);
    }

    static IEnumerable<Finding> Differences(MethodContract original, Summary expected, Summary actual, Sources sources, ulong imageBase)
    {
        if (!actual.Complete || original.OpaqueHandler) yield break;
        foreach (var reload in original.DiagnosticReloads) expected.Diagnostic.TryAdd(new("usage", reload.Text), reload.Reload);
        foreach (var (expression, site) in expected.Functional.Concat(expected.Diagnostic).DistinctBy(p => p.Key))
        {
            bool diagnostic = !expected.Functional.ContainsKey(expression);
            if (actual.Functional.ContainsKey(expression) || diagnostic && actual.Diagnostic.ContainsKey(expression)) continue;
            var arms = sources.Alternatives(expression).ToArray();
            if (arms.Any(v => v.Kind != "usage")) continue;
            string text = arms.Length == 1 ? arms[0].Text : System.Text.Json.JsonSerializer.Serialize(arms.Select(v => v.Text).Order(StringComparer.Ordinal));
            string code = diagnostic ? "LOG_STRING_MISSING" : original.CompleteExtent ? "CONST_STRING_MISSING" : "TRUNCATED_STRING_MISSING";
            yield return new(code, diagnostic ? "LOW" : "HIGH", $"0x{site - imageBase:X8}", text, "absent", Reports.Fingerprint([original.Key, code, arms.Length == 1 ? "literal" : "choice", .. arms.Select(v => v.Text).Order(StringComparer.Ordinal)]), false);
        }
    }
}

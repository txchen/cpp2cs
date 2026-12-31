using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class Reachability
{
    const string Game = "game_reachable_unrecovered", Intentional = "native_intentional", Other = "third_party_uncalled_roots";
    const string Conditional = "native_conditional_throw", Defensive = "third_party_defensive";
    const string Trimmed = "scope_trimmed", NotImplemented = "not_implemented_throws", NotSupported = "not_supported_throws";
    record Item(string Bucket, string Method, string[] Path, string? OriginalBucket = null, ScopeTrim? Rule = null);
    readonly record struct Method(string Owner, string Name, int Arity, bool Instance, int ParameterCount, string Parameters, string Result)
    {
        public string Signature => $"{Owner}::{Name}({Parameters})->{Result}";
        public override string ToString() => Arity == 0 ? Signature : $"{Owner}::{Name}``{Arity}({Parameters})->{Result}";
    }
    enum Site { None, Stub, DefensiveThrow, PackageEnumerator }
    enum NativeMatch { Absent, Present, Throws, Conditional }
    record Edge(Method Target, bool Dispatch = false, Method? Factory = null);
    record Node(MethodAttributes Flags, bool Root, string? Exception, Site Site, Edge[] Edges);
    record TypeInfo(string? Base, string[] Interfaces, Method[] Methods);

    sealed class Graph(bool zeroNie)
    {
        readonly List<(Method Method, string Owner)> throws = [];
        public readonly SortedSet<string> NotImplementedThrows = new(StringComparer.Ordinal);
        public readonly SortedSet<string> NotSupportedThrows = new(StringComparer.Ordinal);
        public readonly HashSet<string> Images = new(StringComparer.Ordinal);
        public readonly Dictionary<Method, Node> Methods = [];
        public readonly SortedDictionary<string, string> Digests = new(StringComparer.Ordinal);
        public readonly HashSet<Method> Hooks = [];
        public readonly SortedSet<string> Unresolved = new(StringComparer.Ordinal);
        public readonly SortedSet<string> Ambiguous = new(StringComparer.Ordinal);
        readonly Dictionary<string, TypeInfo> types = [];
        readonly Dictionary<Method, HashSet<Method>> overrides = [];
        readonly Dictionary<Method, string[]> concreteReturns = [];
        readonly HashSet<string> interfaces = [];

        void Bind(Method slot, Method body)
        {
            if (!overrides.TryGetValue(slot, out var targets)) overrides[slot] = targets = [];
            targets.Add(body);
        }

        static bool HasImplementedReturn(CilBody body, List<int> sites, Func<EntityHandle, Method> resolve)
        {
            var il = body.Instructions;
            if (body.Regions.Any(r => r.Kind != ExceptionRegionKind.Finally) || !il.Any(i => i.Op.Name == "ret")) return false;
            HashSet<ulong> pendingThrows = [];
            foreach (int site in sites)
            {
                if (il[site].Op.Name != "newobj" || site + 1 >= il.Length || il[site + 1].Op.Name != "throw") return false;
                pendingThrows.Add((ulong)il[site + 1].Offset);
            }

            var ops = il.ToDictionary(i => (ulong)i.Offset);
            var blocks = body.Blocks().ToDictionary(b => b.Start);
            IEnumerable<ulong> Targets(ContractBlock block)
            {
                var last = ops[block.Sites[^1]];
                if (last.Op.Name is "leave" or "leave.s" && last.Targets is [int target])
                    yield return (ulong)target;
                else
                    foreach (var edge in block.Edges) yield return edge.Target;
            }

            static bool InHandler(ExceptionRegion region, ulong start) =>
                start >= (ulong)region.HandlerOffset && start < (ulong)region.HandlerOffset + (ulong)region.HandlerLength;

            bool CanComplete(ExceptionRegion region)
            {
                HashSet<ulong> visited = [];
                Stack<ulong> remaining = new([(ulong)region.HandlerOffset]);
                while (remaining.TryPop(out ulong start))
                {
                    if (!visited.Add(start) || !InHandler(region, start) || !blocks.TryGetValue(start, out var block)) continue;
                    if (ops[block.Sites[^1]].Op.Name == "endfinally") return true;
                    foreach (ulong target in Targets(block)) remaining.Push(target);
                }
                return false;
            }

            // A leave resumes at its target only if the cleanup can finish.
            if (!body.Regions.All(CanComplete)) return false;

            bool FromLoopBody(ulong source, ContractBlock test)
            {
                if (test.Start <= source || test.Edges is not [var taken, _] || taken.Target > source ||
                    test.Sites is not [.., var call, var branch] || ops[branch].Op.Name is not ("brtrue" or "brtrue.s")) return false;
                var op = ops[call];
                return op.Op.Name is "call" or "callvirt" &&
                    resolve(op.Member) is { Name: "MoveNext", Instance: true, ParameterCount: 0, Result: "System.Boolean" } &&
                    body.Regions.Any(r => taken.Target >= (ulong)r.TryOffset && test.Start < (ulong)r.TryOffset + (ulong)r.TryLength);
            }

            HashSet<(ulong Start, bool Work)> seen = [];
            Stack<(ulong Start, bool Work)> pending = new([(0, false)]);
            HashSet<(string Type, long Value, string? Text)> literals = [];
            bool implemented = false;
            while (pending.TryPop(out var state))
            {
                if (!seen.Add(state)) continue;
                if (body.Regions.Any(r => InHandler(r, state.Start))) return false;
                var block = blocks[state.Start];
                ulong last = block.Sites[^1];
                pendingThrows.Remove(last);
                // A guard and its setup do not implement the return arm.
                bool work = state.Work || block.Edges.Length <= 1 && block.Sites.Any(s => IsWork(ops[s].Op.Name));
                if (ops[last].Op.Name == "ret")
                {
                    implemented |= work;
                    if (block.Sites is [.., var load, _])
                    {
                        var value = ops[load];
                        if (value.Int32Constant is int number) literals.Add(("ldc.i4", number, null));
                        else if (value.Op.Name == "ldstr") literals.Add((value.Op.Name, 0, value.Text));
                        else if (value.Op.Name is "ldc.i8" or "ldc.r4" or "ldc.r8") literals.Add((value.Op.Name, value.Bits, null));
                    }
                }
                foreach (ulong target in Targets(block))
                {
                    if (!blocks.TryGetValue(target, out var next)) return false;
                    bool keep = work && (next.Edges.Length <= 1 || FromLoopBody(block.Start, next));
                    pending.Push((target, keep));
                }
            }
            return pendingThrows.Count == 0 && (implemented || literals.Count >= 2);
        }

        static bool IsWork(string? op) => op is
            "call" or "callvirt" or "newobj" or "ldfld" or "ldsfld" or "stfld" or "stsfld" or "ldlen" or
            "add" or "sub" or "mul" or "div" or "div.un" or "rem" or "rem.un" or "neg" or
            "and" or "or" or "xor" or "not" or "shl" or "shr" or "shr.un";

        static string[] ConcreteReturns(CilBody body, Func<EntityHandle, Method> resolve)
        {
            var ops = body.Instructions;
            if (body.Regions.Length != 0 || !ops.Any(i => i.Op.Name == "newobj") || ops.Any(i => i.Op.Name == "jmp")) return [];
            var targets = ops.SelectMany(i => i.Targets).ToHashSet();
            HashSet<string> owners = [];
            for (int i = 0; i < ops.Length; i++)
            {
                if (ops[i].Op.Name != "ret") continue;
                int n = i - 1;
                // Iterator factories can copy captured arguments into the new state machine.
                while (n >= 2 && ops[n].Op.Name == "stfld" && ops[n - 1].Op.Name!.StartsWith("ldarg", StringComparison.Ordinal) &&
                    ops[n - 2].Op.Name == "dup") n -= 3;
                if (n < 0 || ops[n].Op.Name != "newobj") return [];
                for (int j = n + 1; j <= i; j++)
                    if (targets.Contains(ops[j].Offset)) return [];
                owners.Add(resolve(ops[n].Member).Owner);
            }
            return [.. owners];
        }

        static bool PackageEnumerator(Method method, TypeInfo type, CilBody body, MetadataReader reader) =>
            method.Instance && method.Arity == 0 && method.ParameterCount == 0 &&
            method.Name is "GetEnumerator" or "System.Collections.IEnumerable.GetEnumerator" &&
            (method.Result == "System.Collections.IEnumerator" || method.Result.StartsWith("System.Collections.Generic.IEnumerator`1<", StringComparison.Ordinal)) &&
            (method.Owner == "UnityEngine.UI.dll!UnityEngine.UI.Collections.IndexedSet`1" ||
             method.Owner.StartsWith("Unity.TextMeshPro.dll!TMPro.", StringComparison.Ordinal)) &&
            type.Interfaces.Any(i => i.EndsWith("!System.Collections.IEnumerable", StringComparison.Ordinal) ||
                i.EndsWith("!System.Collections.Generic.IEnumerable`1", StringComparison.Ordinal)) &&
            body.Instructions is [{ Op.Name: "newobj" }, { Op.Name: "throw" }] && body.IsNotImplementedStub(reader);

        static bool IsFrameworkOrEngine(string name) =>
            name is "mscorlib" or "netstandard" or "System" or "UnityEngine" or "UnityEditor" ||
            name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Mono.", StringComparison.Ordinal) ||
            name.StartsWith("UnityEngine.", StringComparison.Ordinal) || name.StartsWith("Unity.", StringComparison.Ordinal) ||
            name.StartsWith("UnityEditor.", StringComparison.Ordinal);

        public void Load(string file)
        {
            byte[] bytes = File.ReadAllBytes(file);
            using var pe = new PEReader(new MemoryStream(bytes));
            if (!pe.HasMetadata) return;
            var reader = pe.GetMetadataReader();
            var names = new CallNames(reader);
            string assemblyName = reader.GetString(reader.GetAssemblyDefinition().Name);
            string image = assemblyName + ".dll";
            bool scanThrows = zeroNie && !IsFrameworkOrEngine(assemblyName);
            if (!Images.Add(image)) throw new InvalidDataException($"Duplicate assembly: {image}.");
            Digests.Add(image, Reports.Hash(bytes));
            Dictionary<EntityHandle, string> owners = [];
            string Owner(EntityHandle h)
            {
                var type = names.TypeInstance(h).Type;
                if (owners.TryGetValue(type, out string? id)) return id;
                return owners[type] = (type.Kind == HandleKind.TypeReference ? names.TypeImage(type) : image) + "!" + names.Owner(type);
            }
            ILookup<string, TypeReferenceHandle>? references = null;
            string LoadedOwner(string name)
            {
                references ??= reader.TypeReferences.ToLookup(h => names.Owner(h));
                return references[name].ToArray() is [var handle] ? Owner(handle) : image + "!" + name;
            }
            Dictionary<EntityHandle, Method> cache = [];
            Method Resolve(EntityHandle h)
            {
                if (h.Kind == HandleKind.MethodSpecification) h = reader.GetMethodSpecification((MethodSpecificationHandle)h).Method;
                if (cache.TryGetValue(h, out var key)) return key;
                EntityHandle owner;
                StringHandle name;
                System.Reflection.Metadata.MethodSignature<string> sig;
                if (h.Kind == HandleKind.MethodDefinition)
                {
                    var m = reader.GetMethodDefinition((MethodDefinitionHandle)h);
                    owner = m.GetDeclaringType(); name = m.Name; sig = m.DecodeSignature(names, default);
                }
                else
                {
                    var m = reader.GetMemberReference((MemberReferenceHandle)h);
                    owner = m.Parent; name = m.Name; sig = m.DecodeMethodSignature(names, default);
                }
                return cache[h] = new(Owner(owner), reader.GetString(name), sig.GenericParameterCount, sig.Header.IsInstance, sig.ParameterTypes.Length, string.Join(',', sig.ParameterTypes), sig.ReturnType);
            }
            foreach (var handle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(handle);
                string owner = Owner(handle);
                if (type.Attributes.HasFlag(TypeAttributes.Interface)) interfaces.Add(owner);
                types.Add(owner, new(type.BaseType.IsNil ? null : Owner(type.BaseType),
                    [.. type.GetInterfaceImplementations().Select(i => Owner(reader.GetInterfaceImplementation(i).Interface))],
                    [.. type.GetMethods().Select(h => Resolve(h))]));
                foreach (var impl in type.GetMethodImplementations())
                {
                    var binding = reader.GetMethodImplementation(impl);
                    Bind(Resolve(binding.MethodDeclaration), Resolve(binding.MethodBody));
                }
                foreach (var h in type.GetMethods())
                {
                    var def = reader.GetMethodDefinition(h);
                    var key = Resolve(h);
                    bool hook = def.GetCustomAttributes().Any(a => Resolve(reader.GetCustomAttribute(a).Constructor).Owner.EndsWith("!UnityEngine.RuntimeInitializeOnLoadMethodAttribute", StringComparison.Ordinal));
                    if (hook && !image.StartsWith("UnityEngine.", StringComparison.Ordinal) && !image.StartsWith("UnityEditor.", StringComparison.Ordinal))
                        Hooks.Add(key);
                    bool root = hook || def.Attributes.HasFlag(MethodAttributes.Virtual) || Callback(key.Name);
                    string? exception = null;
                    Site site = Site.None;
                    List<Edge> edges = [];
                    if (def.RelativeVirtualAddress != 0 && (def.ImplAttributes & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.IL)
                    {
                        var block = pe.GetMethodBody(def.RelativeVirtualAddress);
                        var body = CilBody.Read(block, reader);
                        if (scanThrows)
                        {
                            foreach (var source in body.ThrowSources(reader, names, block.MaxStack))
                            {
                                if (source.Op.Name == "newobj") throws.Add((key, Resolve(source.Member).Owner));
                                else if (body.LoadedType(source, reader, names, h) is string loaded) throws.Add((key, LoadedOwner(loaded)));
                            }
                        }
                        if (key.Result != "System.Void" && (!def.Attributes.HasFlag(MethodAttributes.Virtual) ||
                            def.Attributes.HasFlag(MethodAttributes.Final) || type.Attributes.HasFlag(TypeAttributes.Sealed)) &&
                            ConcreteReturns(body, Resolve) is { Length: > 0 } returns) concreteReturns[key] = returns;
                        HashSet<int>? branchTargets = null;
                        List<int>? sites = null;
                        void Record(int index, string? name)
                        {
                            if (name is not ("System.NotImplementedException" or "System.NotSupportedException" or "System.PlatformNotSupportedException")) return;
                            exception = exception == null || exception == name ? name : "";
                            (sites ??= []).Add(index);
                        }
                        for (int n = 0; n < body.Instructions.Length; n++)
                        {
                            var op = body.Instructions[n];
                            if (op.Op.Name == "throw" && n > 0)
                                Record(n, body.LoadedType(body.Instructions[n - 1], reader, names, h));
                            if (op.Op.Name is "ldsfld" or "stsfld" or "ldsflda")
                            {
                                var parent = op.Member.Kind == HandleKind.FieldDefinition ? reader.GetFieldDefinition((FieldDefinitionHandle)op.Member).GetDeclaringType() : reader.GetMemberReference((MemberReferenceHandle)op.Member).Parent;
                                edges.Add(new(Initializer(Owner(parent))));
                            }
                            if (op.Op.Name is not ("call" or "callvirt" or "jmp" or "newobj" or "ldftn" or "ldvirtftn")) continue;
                            var target = Resolve(op.Member);
                            if (op.Op.Name is "newobj" or "call" && target.Name == ".ctor")
                                Record(n, target.Owner[(target.Owner.IndexOf('!') + 1)..]);
                            Method? factory = null;
                            if (op.Op.Name == "callvirt" && target.ParameterCount == 0 && n > 0 &&
                                body.Instructions[n - 1] is { Op.Name: "call" or "callvirt" } producer &&
                                Resolve(producer.Member) is { Result: not "System.Void" } source &&
                                !(branchTargets ??= body.Instructions.SelectMany(i => i.Targets).ToHashSet()).Contains(op.Offset))
                                factory = source;
                            edges.Add(new(target, op.Op.Name is "callvirt" or "ldvirtftn", factory));
                        }
                        // The C# compiler emits an unsupported Reset for iterator state machines.
                        if (exception == "System.NotSupportedException" && key.Name == "System.Collections.IEnumerator.Reset" &&
                            type.GetCustomAttributes().Any(a => Resolve(reader.GetCustomAttribute(a).Constructor).Owner
                                .EndsWith("!System.Runtime.CompilerServices.CompilerGeneratedAttribute", StringComparison.Ordinal)) &&
                            body.Instructions is [{ Op.Name: "newobj" }, { Op.Name: "throw" }]) sites = null;
                        if (sites != null) site = PackageEnumerator(key, types[owner], body, reader) ? Site.PackageEnumerator :
                            HasImplementedReturn(body, sites, Resolve) ? Site.DefensiveThrow : Site.Stub;
                    }
                    Methods.Add(key, new(def.Attributes, root, exception, site, [.. edges.Distinct()]));
                }
            }
        }

        static Method Initializer(string owner) => new(owner, ".cctor", 0, false, 0, "", "System.Void");

        static readonly string[] CallbackPrefixes = ["OnTrigger", "OnCollision", "OnPointer", "OnAnimator", "OnApplication", "OnMouse", "OnTransform", "OnParticle", "OnAudio", "OnController"];
        static bool Callback(string name) => name is ".ctor" or ".cctor" or "Awake" or "Start" or "Update" or "FixedUpdate" or "LateUpdate" or
            "Reset" or "OnEnable" or "OnDisable" or "OnDestroy" or "OnGUI" or "OnValidate" or "OnBecameVisible" or "OnBecameInvisible" or
            "OnRenderObject" or "OnRenderImage" or "OnWillRenderObject" or "OnPreCull" or "OnPreRender" or "OnPostRender" or
            "OnDrawGizmos" or "OnDrawGizmosSelected" or "OnBeginDrag" or "OnDrag" or "OnEndDrag" or "OnDrop" or "OnScroll" or
            "OnSubmit" or "OnCancel" or "OnSelect" or "OnDeselect" or "OnMove" or "OnBeforeSerialize" or "OnAfterDeserialize" ||
            CallbackPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

        static bool MountedCallback(string name) => name is "CreatePlayable" or "CreateTrackMixer" or "OnBehaviourPlay" or
            "OnBehaviourPause" or "OnGraphStart" or "OnGraphStop" or "OnPlayableCreate" or "OnPlayableDestroy" or
            "PrepareData" or "PrepareFrame" or "ProcessFrame" or "ProcessAnimation" or "ProcessRootMotion" or
            "OnDidApplyAnimationProperties" or "OnCanvasGroupChanged" or "OnCanvasHierarchyChanged" or
            "OnRectTransformDimensionsChange" or "OnBeforeTransformParentChanged" or "OnInitializePotentialDrag" or
            "OnUpdateSelected" or "OnJointBreak" or "OnJointBreak2D" or "OnConnectedToServer" or "OnDisconnectedFromServer" ||
            name.StartsWith("OnBecame", StringComparison.Ordinal) || name.StartsWith("OnState", StringComparison.Ordinal);

        IEnumerable<TypeInfo> Hierarchy(string owner)
        {
            HashSet<string> seen = [];
            for (string? id = owner; id != null && seen.Add(id) && types.TryGetValue(id, out var type); id = type.Base)
                yield return type;
        }

        public void ClassifyThrows()
        {
            foreach (var (method, owner) in throws)
            {
                foreach (string? type in Hierarchy(owner).Select(t => t.Base).Prepend(owner))
                {
                    if (type == null) break;
                    string name = type[(type.IndexOf('!') + 1)..];
                    if (name == "System.NotImplementedException") NotImplementedThrows.Add(method.ToString());
                    else if (name is "System.NotSupportedException" or "System.PlatformNotSupportedException") NotSupportedThrows.Add(method.ToString());
                    else continue;
                    break;
                }
            }
        }

        public Dictionary<Method, string> AssetRoots(string project)
        {
            Dictionary<Method, string> roots = [];
            foreach (var mount in Assets.MountedScripts.Read(project, types.Keys, Unresolved, Ambiguous))
            {
                string description = $"{mount.Path}: {mount.Owner}::{mount.Method}";
                bool resolved = mount.Method == null;
                foreach (var type in Hierarchy(mount.Owner))
                {
                    if (mount.Method == null)
                    {
                        foreach (var method in type.Methods)
                            if (Methods[method].Root || MountedCallback(method.Name)) roots.TryAdd(method, mount.Path);
                        continue;
                    }
                    var listeners = type.Methods.Where(m => m.Name == mount.Method && m.Result == "System.Void" &&
                        m.Arity == 0 && (!mount.Static || !m.Instance) && (mount.Mode switch
                        {
                            "1" => m.ParameterCount == 0,
                            "2" => m.ParameterCount == 1,
                            "3" => m.Parameters == "System.Int32",
                            "4" => m.Parameters == "System.Single",
                            "5" => m.Parameters == "System.String",
                            "6" => m.Parameters == "System.Boolean",
                            _ => true
                        })).ToArray();
                    if (listeners.Length == 0) continue;
                    if (listeners is [var listener]) roots.TryAdd(listener, mount.Path);
                    else Ambiguous.Add(description);
                    resolved = true;
                    break;
                }
                if (!resolved) Unresolved.Add(description);
            }
            return roots;
        }

        public void IndexDispatch()
        {
            var externalSlots = Methods.Values.SelectMany(m => m.Edges).Where(e => e.Dispatch && !types.ContainsKey(e.Target.Owner))
                .Select(e => e.Target).Distinct().ToLookup(m => m.Owner);
            foreach (var (owner, type) in types)
            {
                var chain = Hierarchy(owner).ToArray();
                HashSet<string> seen = [owner];
                foreach (var body in type.Methods)
                {
                    if ((Methods[body].Flags & (MethodAttributes.Virtual | MethodAttributes.NewSlot)) != MethodAttributes.Virtual) continue;
                    foreach (var ancestor in chain.Skip(1))
                    {
                        var slots = ancestor.Methods.Where(m => Compatible(m, body) && Methods[m].Flags.HasFlag(MethodAttributes.Virtual)).ToArray();
                        foreach (var slot in slots) Bind(slot, body);
                        if (slots.Any(m => Methods[m].Flags.HasFlag(MethodAttributes.NewSlot))) break;
                    }
                }
                Queue<string> pending = new(chain.SelectMany(t => t.Interfaces));
                while (pending.TryDequeue(out var name))
                {
                    if (!seen.Add(name)) continue;
                    if (types.TryGetValue(name, out var contract))
                        foreach (var parent in contract.Interfaces) pending.Enqueue(parent);
                    foreach (var slot in contract?.Methods ?? externalSlots[name])
                        foreach (var body in chain.SelectMany(t => t.Methods))
                            if (Compatible(slot, body) && (Methods[body].Flags & MethodAttributes.MemberAccessMask) == MethodAttributes.Public) Bind(slot, body);
                }
            }
        }

        static bool Compatible(Method slot, Method body) => slot.Name == body.Name && slot.Instance == body.Instance && slot.Arity == body.Arity && slot.ParameterCount == body.ParameterCount &&
            (slot.Parameters == body.Parameters || slot.Parameters.Contains('!') || body.Parameters.Contains('!'));

        public Dictionary<Method, Method?> Walk(IEnumerable<Method> roots)
        {
            Dictionary<Method, Method?> parents = [];
            Queue<Method> queue = [];
            void Visit(Method target, Method? from)
            {
                if (Methods.ContainsKey(target) && parents.TryAdd(target, from)) queue.Enqueue(target);
            }
            foreach (var root in roots) Visit(root, null);
            HashSet<(Method Slot, Method? Factory)> dispatched = [];
            while (queue.TryDequeue(out var current))
            {
                if (!current.Instance || current.Name == ".ctor") Visit(Initializer(current.Owner), current);
                foreach (var (target, dispatch, factory) in Methods[current].Edges)
                {
                    Visit(target, current);
                    if (!dispatch || !overrides.TryGetValue(target, out var implementations)) continue;
                    var receivers = factory is Method source ? concreteReturns.GetValueOrDefault(source) : null;
                    if (!dispatched.Add((target, receivers == null ? null : factory))) continue;
                    if (receivers != null && receivers.All(types.ContainsKey))
                    {
                        var possible = receivers.SelectMany(Hierarchy).SelectMany(t => t.Methods).ToHashSet();
                        foreach (var body in implementations)
                            if (possible.Contains(body) || interfaces.Contains(body.Owner)) Visit(body, current);
                    }
                    else foreach (var body in implementations) Visit(body, current);
                }
            }
            return parents;
        }
    }

    static NativeMatch Classify(MethodContract contract, string exception)
    {
        string expected = $"helper il2cpp_raise_exception({exception})";
        if (!contract.Calls.Any(c => c.RuntimeHelper == expected)) return NativeMatch.Present;
        var raises = contract.Calls.Where(c => c.RuntimeHelper?.StartsWith("helper il2cpp_raise_", StringComparison.Ordinal) == true)
            .ToDictionary(c => c.Site, c => c.RuntimeHelper);
        var blocks = contract.RawBlocks.ToDictionary(b => b.Start);
        HashSet<ulong> seen = [];
        Stack<ulong> pending = new([contract.Entry]);
        bool threw = false, incomplete = !contract.CompleteExtent || contract.OpaqueHandler ||
            contract.TryBlocks.Length != 0 || contract.CallSites.Length != 0;
        while (pending.TryPop(out ulong start))
        {
            if (!seen.Add(start)) continue;
            if (!blocks.TryGetValue(start, out var block)) { incomplete = true; continue; }
            string? raise = block.Instructions.Select(i => raises.GetValueOrDefault(i.IP)).FirstOrDefault(r => r != null);
            if (raise != null)
            {
                if (raise == expected) threw = true;
                else incomplete = true;
                continue;
            }
            if (block.Edges.Length == 0) incomplete = true;
            foreach (var edge in block.Edges)
                if (edge.Kind == "tail call") incomplete = true;
                else pending.Push(edge.Target);
        }
        return !threw ? NativeMatch.Present : incomplete ? NativeMatch.Conditional : NativeMatch.Throws;
    }

    static Dictionary<Method, NativeMatch> NativeEvidence(Graph graph, Method[] stubs, string binary, string metadata, out string binaryHash, out string metadataHash)
    {
        using var native = new MappedFile(binary);
        using var data = new MappedFile(metadata);
        binaryHash = Reports.Hash(native.Bytes);
        metadataHash = Reports.Hash(data.Bytes);
        var image = BinaryImages.OpenAmd64(native);
        var catalog = new Metadata(data);
        var registration = Registrations.Find(image, catalog);
        var runtime = new RuntimeTypes(image, catalog, registration);
        var wanted = stubs.ToLookup(m => m.Signature);
        var names = stubs.Select(m => m.Name).ToHashSet();
        var slices = new Lazy<Slice>(() => new(image, catalog, registration, runtime));
        Dictionary<Method, NativeMatch> matches = [];
        foreach (int i in Enumerable.Range(0, catalog.Methods.Length))
        {
            var row = catalog.Methods[i];
            if (!names.Contains(row.Name)) continue;
            foreach (var stub in wanted[runtime.OpenMethod(i)])
            {
                if (stub.Instance == ((row.Flags & 16) != 0) || stub.Arity != (row.Container < 0 ? 0 : catalog.Containers[row.Container].Parameters.Count)) continue;
                if (!matches.TryAdd(stub, NativeMatch.Present))
                {
                    matches[stub] = NativeMatch.Present;
                    continue;
                }
                if (registration.Entries[i] == 0) continue;
                string key = $"{catalog.Images[catalog.TypeImages[row.Owner]].Name}!0x{row.Token:X8}";
                var contract = slices.Value.Extract(key)[0];
                matches[stub] = Classify(contract, graph.Methods[stub].Exception!);
            }
        }
        return matches;
    }

    public static int Run(string directory, List<string> games, string? binary, string? metadata, bool strict, string? json, string? tsv, string? project, string? rootsFile = null, string? scopeTrims = null, bool zeroNie = false)
    {
        if ((binary == null) != (metadata == null)) throw new InvalidDataException("Supply --binary and --metadata together.");
        if (games.Count == 0) games = ["Assembly-CSharp"];
        var images = games.Select(n => n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? n : n + ".dll").ToHashSet(StringComparer.Ordinal);
        byte[]? trimManifest = scopeTrims == null ? null : File.ReadAllBytes(scopeTrims);
        var trims = trimManifest == null ? null : ScopeTrims.Load(trimManifest);
        var graph = new Graph(zeroNie);
        var files = Directory.GetFiles(directory, "*.dll").Order(StringComparer.Ordinal).ToArray();
        var paths = files.Append(binary).Append(metadata).Append(rootsFile).Append(scopeTrims).Where(p => p != null).Select(p => Path.GetFullPath(p!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (project != null) project = Assets.AssetPaths.DirectoryInput(project);
        foreach (var path in new[] { json, tsv })
            if (path != null && (!paths.Add(Path.GetFullPath(path)) ||
                project != null && Assets.AssetPaths.Contains(Path.Combine(project, "Assets"), Assets.AssetPaths.Resolve(path))))
                throw new InvalidDataException("Use separate input and report files.");
        foreach (string file in files) graph.Load(file);
        foreach (string name in images)
            if (!graph.Images.Contains(name)) throw new InvalidDataException($"Missing game assembly: {name}. Use --game-assemblies.");
        if (zeroNie) graph.ClassifyThrows();
        graph.IndexDispatch();
        Dictionary<Method, string> mounts = project == null ? [] : graph.AssetRoots(project);
        bool IsGame(Method method) => images.Contains(method.Owner[..method.Owner.IndexOf('!')]);
        string? rootsSha256 = null;
        HashSet<Method> custom = [];
        if (rootsFile != null)
        {
            byte[] manifest = File.ReadAllBytes(rootsFile);
            rootsSha256 = Reports.Hash(manifest);
            var targets = graph.Methods.Keys.ToLookup(m => m.ToString());
            using var reader = new StreamReader(new MemoryStream(manifest));
            while (reader.ReadLine()?.Trim() is string line)
            {
                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (targets[line].ToArray() is [var target]) custom.Add(target);
                else graph.Unresolved.Add(line);
            }
        }
        var game = graph.Walk(mounts.Keys.Concat(graph.Hooks).Concat(custom).Concat(graph.Methods.Keys.Where(IsGame)));
        var other = graph.Walk(graph.Methods.Where(p => p.Value.Root).Select(p => p.Key));
        var stubs = graph.Methods.Where(p => p.Value.Site != Site.None).Select(p => p.Key).OrderBy(m => m.ToString(), StringComparer.Ordinal).ToArray();
        string? binarySha256 = null, metadataSha256 = null;
        var native = binary == null ? null : NativeEvidence(graph, stubs, binary, metadata!, out binarySha256, out metadataSha256);
        List<Item> defensive = [];
        List<Item> items = [];
        foreach (var stub in stubs)
        {
            bool reachable = game.ContainsKey(stub);
            var parents = reachable ? game : other;
            Stack<string> path = [];
            for (Method? node = stub; node.HasValue && parents.TryGetValue(node.Value, out var parent); node = parent)
            {
                path.Push(node.Value.ToString());
                if (parent == null && mounts.TryGetValue(node.Value, out string? asset)) path.Push("asset:" + asset);
            }
            var match = native?.GetValueOrDefault(stub);
            string label = stub.Owner.Split('!').Any(part =>
                part is "UnityEditor" or "UnityEngine.TestTools" or "UnityEngine.TestRunner" or "nunit.framework" ||
                part.StartsWith("UnityEditor.", StringComparison.Ordinal) || part.StartsWith("UnityEngine.TestTools.", StringComparison.Ordinal) ||
                part.StartsWith("NUnit.Framework.", StringComparison.Ordinal)) ? " [editor/test-framework]" : "";
            if (match == NativeMatch.Absent && reachable && !strict && !IsGame(stub) && graph.Methods[stub].Site is Site.DefensiveThrow or Site.PackageEnumerator)
            {
                defensive.Add(new(Defensive, stub.ToString(), [.. path]));
                Console.WriteLine($"[third-party-defensive]{label} {string.Join(" => ", path)}");
                continue;
            }
            bool intentional = match == NativeMatch.Throws ||
                match == NativeMatch.Conditional && graph.Methods[stub].Site == Site.DefensiveThrow;
            string bucket = intentional ? Intentional : !reachable ? Other : match == NativeMatch.Conditional ? Conditional : Game;
            string method = stub.ToString();
            string witness = path.Count == 0 ? method + " (no root path)" : string.Join(" => ", path);
            if (bucket != Intentional && trims?.Trims.FirstOrDefault(rule => rule.Matches(method, stub.Owner)) is { } trim)
            {
                items.Add(new(Trimmed, method, [.. path], bucket, trim));
                Console.WriteLine($"[{Trimmed}]{label} {bucket}: {witness} {trim.Reason}".TrimEnd());
                continue;
            }
            items.Add(new(bucket, method, [.. path]));
            Console.WriteLine($"[{(bucket == Intentional ? "native-intentional" : bucket)}]{label} {witness}");
        }
        var missing = graph.Methods.SelectMany(p => p.Value.Edges
            .Where(e => !graph.Images.Contains(e.Target.Owner[..e.Target.Owner.IndexOf('!')]))
            .Select(e => $"{p.Key} => {e.Target}")).Distinct().Order(StringComparer.Ordinal).ToArray();
        var counts = new[] { Game, Intentional, Conditional, Other }.ToDictionary(b => b, b => items.Count(i => i.Bucket == b));
        counts[Defensive] = defensive.Count;
        if (trims != null) counts[Trimmed] = items.Count(i => i.Bucket == Trimmed);
        if (zeroNie)
        {
            counts[NotImplemented] = graph.NotImplementedThrows.Count;
            counts[NotSupported] = graph.NotSupportedThrows.Count;
            foreach (var method in graph.NotImplementedThrows) Console.WriteLine($"[{NotImplemented}] {method}");
        }
        counts["unresolved_roots"] = graph.Unresolved.Count;
        counts["ambiguous_listeners"] = graph.Ambiguous.Count;
        counts["missing_assembly_edges"] = missing.Length;
        foreach (var (bucket, count) in counts) Console.WriteLine($"{bucket}: {count}");
        if (json != null)
        {
            var input = new Dictionary<string, object?>
            {
                ["binarySha256"] = binarySha256, ["metadataSha256"] = metadataSha256, ["rootsSha256"] = rootsSha256,
                ["gameAssemblies"] = images.Order(StringComparer.Ordinal), ["strict"] = strict,
                ["projectRootsSha256"] = project == null ? null : Reports.Digest(new
                {
                    roots = mounts.Select(p => $"{p.Value}: {p.Key}").Order(StringComparer.Ordinal), graph.Unresolved, graph.Ambiguous
                })
            };
            var report = new Dictionary<string, object>
            {
                ["schemaVersion"] = 1, ["counts"] = counts,
                ["items"] = items.Where(i => i.Bucket != Trimmed).Select(i => new { i.Bucket, i.Method, i.Path }),
                ["input"] = input, ["candidateAssemblies"] = graph.Digests,
                [Defensive] = defensive.Select(i => new { i.Bucket, i.Method, i.Path }),
                ["unresolved_roots"] = graph.Unresolved, ["ambiguous_listeners"] = graph.Ambiguous, ["missing_assembly_edges"] = missing
            };
            if (trims != null)
            {
                input["scopeTrimsSha256"] = Reports.Hash(trimManifest);
                report[Trimmed] = items.Where(i => i.Bucket == Trimmed);
            }
            if (zeroNie)
            {
                report[NotImplemented] = graph.NotImplementedThrows;
                report[NotSupported] = graph.NotSupportedThrows;
            }
            Reports.Save(json, report);
        }
        if (tsv != null)
        {
            static string Cell(string text) => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
            string header = "bucket\tmethod\tpath" + (trims == null ? "" : "\toriginal_bucket\treason");
            var rows = items.Select(i => $"{i.Bucket}\t{Cell(i.Method)}\t{Cell(string.Join(" => ", i.Path))}" +
                (trims == null ? "" : $"\t{i.OriginalBucket}\t{Cell(i.Rule?.Reason ?? "")}"));
            Workspace.WriteFile(tsv, System.Text.Encoding.UTF8.GetBytes(string.Join('\n', rows.Prepend(header)) + "\n"));
        }
        return counts[Game] != 0 || counts[Conditional] != 0 || strict && counts[Other] != 0 || graph.NotImplementedThrows.Count != 0 ? 2 : 0;
    }
}

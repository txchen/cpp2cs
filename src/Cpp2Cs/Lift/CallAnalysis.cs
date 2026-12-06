using Iced.Intel;

namespace Cpp2Cs;

record NativeTarget(int Method, int ClassInstance = -1, int MethodInstance = -1, int Spec = -1);

static class CallAnalysis
{
    public static CallSite[] Analyze(Metadata metadata, RuntimeTypes types, Registration reg, int method, BasicBlock[] blocks, Dictionary<ulong, LiteralUse> literals, ILookup<ulong, NativeTarget> targets, IReadOnlyDictionary<string, int> typeNames, Func<int, int[]> interfaceMethods, Action<Instruction, CallFrame> observe, ulong? staticFieldsOffset = null, IAbiLowering? abi = null)
    {
        if (blocks.Length == 0) return [];
        abi ??= new Win64();
        var methodRow = metadata.Methods[method];
        int[] Members(int t) => Enumerable.Range(Math.Max(0, metadata.Types[t].Methods.Start), metadata.Types[t].Methods.Count).ToArray();
        Dictionary<string, int[]> tables = [];
        Dictionary<string, int> interfaceInstances = [];
        foreach (var op in blocks.SelectMany(b => b.Instructions).Where(i => i.Code == Code.Mov_r64_rm64 && i.IsIPRelativeMemoryOperand))
        {
            if (types.Slot(op.IPRelativeMemoryAddress) is not { Kind: 1 } usage || types.InterfaceType(usage.Index) is not { } identity) continue;
            if (!typeNames.TryGetValue(types.Name(identity.Owner), out var owner) || owner != identity.Owner) continue;
            tables[usage.Value] = interfaceMethods(owner);
            interfaceInstances[usage.Value] = identity.Instance;
        }
        bool Compatible(string receiver, string expected)
        {
            Stack<string> work = new(); work.Push(receiver);
            HashSet<string> seen = [];
            while (work.TryPop(out var current))
            {
                if (current == expected) return true;
                if (!seen.Add(current) || !typeNames.TryGetValue(current, out int index)) continue;
                var t = metadata.Types[index];
                if (t.Parent >= 0) work.Push(types.Type(t.Parent));
                for (int n = 0; n < t.Interfaces.Count; n++) work.Push(types.Type(metadata.Interfaces[t.Interfaces.Start + n]));
            }
            return false;
        }
        IEnumerable<string> Bases(string name)
        {
            HashSet<string> seen = [];
            while (seen.Add(name))
            {
                yield return name;
                if (!typeNames.TryGetValue(name, out int t) || metadata.Types[t].Parent < 0) break;
                name = types.Type(metadata.Types[t].Parent);
            }
        }
        string? CommonBase(string left, string right) => Bases(left).Intersect(Bases(right)).FirstOrDefault();
        Dictionary<NativeTarget, MethodSignature> signaturesByTarget = [];
        MethodSignature Signature(NativeTarget t)
        {
            if (!signaturesByTarget.TryGetValue(t, out var sig)) signaturesByTarget.Add(t, sig = types.Signature(t.Method, t.ClassInstance, t.MethodInstance));
            return sig;
        }
        string? MethodAt(ulong ip) => targets[ip].ToArray() is [var target] ? types.Method(target.Method) : null;
        bool? Buffer(int id, MethodSignature sig)
        {
            bool? normal = types.NeedsBuffer(metadata.Methods[id].Result);
            if (normal.HasValue) return normal;
            return sig.Result switch
            {
                "System.Single" or "System.Double" or "System.Int32" or "System.Int64" or "System.Boolean" or "System.Byte" or "System.Object" or "System.String" => false,
                _ when typeNames.TryGetValue(sig.Result, out int t) => types.NeedsBuffer(metadata.Types[t].Self),
                _ => null
            };
        }
        static int Width(string type) => type switch
        {
            "System.Boolean" or "System.Byte" or "System.SByte" => 1,
            "System.Int16" or "System.UInt16" or "System.Char" => 2,
            "System.Single" or "System.Int32" or "System.UInt32" => 4,
            _ => 8
        };
        static bool IsPrimitiveScalar(string typeName) => typeName is
            "System.Boolean" or "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16" or
            "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Char" or
            "System.IntPtr" or "System.UIntPtr" or "System.String" or "System.Object";

        void ClassifyStructEightbytes(int structType, int baseOffset, int depth, ref bool lowInt, ref bool lowSse, ref bool highInt, ref bool highSse)
        {
            if (depth > 8) { lowInt = highInt = true; return; }
            var td = metadata.Types[structType];
            for (int n = 0; n < td.Fields.Count; n++)
            {
                var f = metadata.Fields[td.Fields.Start + n];
                if (types.IsStaticField(f.Type)) continue;
                int off = baseOffset + types.FieldOffset(structType, n);
                string ft = types.Type(f.Type);
                if (ft is "System.Single" or "System.Double")
                {
                    if (off < 8) lowSse = true; else highSse = true;
                }
                else if (IsPrimitiveScalar(ft) || types.IsReference(f.Type))
                {
                    if (off < 8) lowInt = true; else highInt = true;
                }
                else if (typeNames.TryGetValue(ft, out int nestedIdx) &&
                         nestedIdx != structType &&
                         (metadata.Types[nestedIdx].Bits & 1) != 0 &&
                         (metadata.Types[nestedIdx].Bits & 2) == 0 &&
                         metadata.Types[nestedIdx].Fields.Count > 0)
                {
                    ClassifyStructEightbytes(nestedIdx, off, depth + 1, ref lowInt, ref lowSse, ref highInt, ref highSse);
                }
                else
                {
                    if (off < 8) lowInt = true; else highInt = true;
                }
            }
        }

        (ParamClass Kind, int StackBytes) Classify(string type)
        {
            if (type is "System.Single" or "System.Double") return (ParamClass.Float, 8);
            if (!abi.PacksVector3InXmm) return (ParamClass.Integer, 8);
            if (type == "UnityEngine.Vector3") return (ParamClass.PackedVector3, 12);
            if (!typeNames.TryGetValue(type, out int structType)) return (ParamClass.Integer, 8);
            var td = metadata.Types[structType];
            if ((td.Bits & 1) == 0 || (td.Bits & 2) != 0 || types.ValueSize(structType) is not int sz)
                return (ParamClass.Integer, 8);
            if (sz > 16) return (ParamClass.Memory, sz);
            bool lowInt = false, lowSse = false, highInt = false, highSse = false;
            ClassifyStructEightbytes(structType, 0, 0, ref lowInt, ref lowSse, ref highInt, ref highSse);
            bool loIsSse = lowSse && !lowInt;
            if (sz <= 8) return (loIsSse ? ParamClass.Float : ParamClass.Integer, 8);
            bool hiIsSse = highSse && !highInt;
            return (loIsSse, hiIsSse) switch
            {
                (true, true) => (ParamClass.PackedVector3, sz),
                (false, true) => (ParamClass.IntThenFloat, sz),
                (true, false) => (ParamClass.FloatThenInt, sz),
                _ => (ParamClass.TwoIntegers, sz)
            };
        }

        var seed = new CallFrame();
        if (types.NeedsBuffer(methodRow.Result) is bool hasBuffer)
        {
            var cursor = new AbiCursor(abi);
            if (hasBuffer) seed.EntryLocation(cursor.Next(ParamClass.Integer).Location, new("buffer", "result"), 8);
            if ((methodRow.Flags & 16) == 0)
                seed.EntryLocation(cursor.Next(ParamClass.Integer).Location, new("receiver", types.Name(methodRow.Owner), Origin: "this"), 8);
            for (int n = 0; n < methodRow.Parameters.Count; n++)
            {
                string type = types.Type(metadata.Parameters[methodRow.Parameters.Start + n].Type);
                var (kind, stackBytes) = Classify(type);
                var slot = cursor.Next(kind, stackBytes);
                if (slot.Location.Register != Register.None && slot.SecondRegister != Register.None)
                {
                    seed.Assign(slot.Location.Register, new("parameter", kind == ParamClass.PackedVector3 ? $"arg{n}.xy" : $"arg{n}.lo"));
                    seed.Assign(slot.SecondRegister, new("parameter", kind == ParamClass.PackedVector3 ? $"arg{n}.z" : $"arg{n}.hi"));
                    continue;
                }
                bool reference = types.IsReference(metadata.Parameters[methodRow.Parameters.Start + n].Type);
                var value = reference ? new FrameValue("receiver", type, Origin: $"arg{n}") : new FrameValue("parameter", $"arg{n}");
                seed.EntryLocation(slot.Location, value, slot.StackBytes > 8 ? slot.StackBytes : Width(type));
            }
        }
        void Step(CallFrame frame, Instruction op)
        {
            FrameValue? returned = null;
            FrameValue? instance = null;
            FrameValue? callback = null;
            if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
            {
                returned = new("native result", "unknown", Origin: $"result:{op.IP:X}");
                if (op.FlowControl == FlowControl.Call && targets[op.NearBranchTarget].ToArray() is [{ Method: int id, ClassInstance: -1, MethodInstance: -1 }])
                {
                    var row = metadata.Methods[id];
                    string result = types.Type(row.Result);
                    if (types.NeedsBuffer(row.Result) == true) returned = frame.Value(abi.HiddenBufferRegister);
                    else if (typeNames.TryGetValue(result, out int t) && (metadata.Types[t].Bits & 1) == 0) returned = new("receiver", result, Origin: $"result:{op.IP:X}");
                    var owner = metadata.Types[row.Owner];
                    if (row.Name == ".ctor" && row.Parameters.Count == 2 && owner.Parent >= 0 && types.Type(owner.Parent) == "System.MulticastDelegate" && frame.Value(abi.Argument(2, false).Register) is { Kind: "method pointer" } pointer)
                    {
                        instance = frame.Value(abi.Argument(0, false).Register);
                        callback = new("delegate", pointer.Text, Origin: frame.Value(abi.Argument(1, false).Register)?.Origin ?? "unknown");
                    }
                }
            }
            FrameValue? fieldReceiver = null;
            if (op.Mnemonic is Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Mov && op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Memory && op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None && frame.Value(op.MemoryBase) is { Kind: "receiver" } source && typeNames.TryGetValue(source.Text, out int declaring) && metadata.Types[declaring].Container < 0)
            {
                if (types.FieldAt(declaring, op.MemoryDisplacement64, false) is { } field)
                {
                    string origin = source.Origin + "." + field.Name;
                    if (op.Code == Code.Mov_r64_rm64 && types.IsReference(field.Type)) fieldReceiver = new("receiver", types.Type(field.Type), Origin: origin);
                    else if (op.Mnemonic == Mnemonic.Movss && types.Type(field.Type) == "System.Single" || op.Mnemonic == Mnemonic.Movsd && types.Type(field.Type) == "System.Double") fieldReceiver = new("scalar field", types.Type(field.Type), op.IP, origin);
                }
            }
            if (op.Code == Code.Mov_r64_rm64 && op.Op1Kind == OpKind.Memory && op.SegmentPrefix == Register.None && op.MemoryIndex == Register.None && op.MemoryDisplacement64 == staticFieldsOffset && frame.Value(op.MemoryBase) is { Kind: "type" } klass) fieldReceiver = new("static fields", klass.Text, Origin: "static");
            frame.Step(op, types.Slot, literals.GetValueOrDefault(op.IP), MethodAt, abi);
            if (op.Mnemonic is Mnemonic.Xorps or Mnemonic.Xorpd && op.Op0Register == op.Op1Register) frame.Assign(op.Op0Register, new("zero vector", "0"));
            if (fieldReceiver != null) frame.Assign(op.Op0Register, fieldReceiver);
            if (instance is { Kind: "receiver" or "native result" } && callback != null) frame.Replace(instance, callback);
            if (returned != null) frame.Assign(Register.RAX, returned);
        }
        var byStart = blocks.ToDictionary(b => b.Start);
        var entry = reg.Entries[method];
        Dictionary<ulong, CallFrame> input = new() { [entry] = seed };
        Queue<ulong> work = new(); work.Enqueue(entry);
        Dictionary<ulong, (Instruction Op, CallFrame Frame)> sites = [];
        while (work.TryDequeue(out var start) && byStart.ContainsKey(start))
        {
            var state = input[start].Copy();
            var b = byStart[start];
            foreach (var i in b.Instructions)
            {
                if (i.FlowControl is FlowControl.Call or FlowControl.IndirectCall || i == b.Instructions[^1] && b.Edges.Any(e => e.Kind == "tail call")) sites[i.IP] = (i, state.Copy());
                Step(state, i);
            }
            foreach (var e in b.Edges.Where(e => e.Kind != "tail call" && byStart.ContainsKey(e.Target)))
            {
                if (!input.TryGetValue(e.Target, out var previous)) { input.Add(e.Target, state.Copy()); work.Enqueue(e.Target); }
                else if (previous.Meet(state, CommonBase, e.Target)) work.Enqueue(e.Target);
            }
        }
        foreach (var b in blocks)
        {
            if (!input.TryGetValue(b.Start, out var incoming)) continue;
            var state = incoming.Copy();
            foreach (var i in b.Instructions)
            {
                observe(i, state);
                Step(state, i);
            }
        }
        FrameValue? Function(Instruction op, CallFrame frame) => op.Op0Kind == OpKind.Register ? frame.Value(op.Op0Register) : frame.Memory(op);
        int[] VirtualMembers(string owner)
        {
            Dictionary<int, int> slots = [];
            foreach (string name in Bases(owner))
            {
                if (!typeNames.TryGetValue(name, out int t)) break;
                if (name != owner && metadata.Types[t].Interfaces.Count > 0) break;
                var declared = Members(t).Where(m => (metadata.Methods[m].Flags & 0x50) == 0x40 && metadata.Methods[m].Slot != ushort.MaxValue);
                foreach (var group in declared.GroupBy(m => metadata.Methods[m].Slot)) slots.TryAdd(group.Key, group.Count() == 1 ? group.Single() : -1);
                if (metadata.Types[t].Interfaces.Count > 0) break;
            }
            return slots.Values.Where(m => m >= 0).ToArray();
        }
        FrameValue? MethodInfo(CallFrame frame, FrameValue member, int m)
        {
            var row = metadata.Methods[m];
            if (types.NeedsBuffer(row.Result) is not bool hidden || hidden && frame.Value(abi.HiddenBufferRegister)?.Kind != "buffer") return null;
            var cursor = new AbiCursor(abi);
            if (hidden) cursor.Next(ParamClass.Integer);
            var recvSlot = cursor.Next(ParamClass.Integer);
            if (frame.LocationValue(recvSlot.Location) is not { Kind: "receiver" } receiver || receiver.Text != member.Text || receiver.Origin != member.Origin) return null;
            for (int n = 0; n < row.Parameters.Count; n++)
            {
                var (k, sb) = Classify(types.Type(metadata.Parameters[row.Parameters.Start + n].Type));
                cursor.Next(k, sb);
            }
            return frame.LocationValue(cursor.Next(ParamClass.Integer).Location);
        }
        var tails = blocks.Where(b => b.Edges is [{ Kind: "tail call" }]).ToDictionary(b => b.Instructions[^1].IP, b => b.Edges[0].Target);
        HashSet<ulong> bases = [];
        foreach (var (op, frame) in sites.Values)
        {
            if (op.FlowControl != FlowControl.IndirectCall || Function(op, frame) is not { Kind: "member" } member) continue;
            foreach (int m in VirtualMembers(member.Text))
            {
                if (MethodInfo(frame, member, m) is not { Kind: "method" } known || known.Bits != (uint)m) continue;
                ulong relative = 16UL * metadata.Methods[m].Slot;
                bases.Add(member.Bits >= relative ? member.Bits - relative : ulong.MaxValue);
            }
        }
        ulong? calibrated = bases.Count == 1 && (bases.Single() & 7) == 0 ? bases.Single() : null;
        List<CallSite> calls = [];
        foreach (var (op, frame) in sites.Values.OrderBy(s => s.Op.IP))
        {
            var signatures = op.FlowControl == FlowControl.IndirectCall ? [] : targets[tails.GetValueOrDefault(op.IP, op.NearBranchTarget)].Select(t => (Id: t.Method, Sig: Signature(t), t.Spec)).ToArray();
            var candidates = signatures.Select(s => s.Sig.ToString()).ToArray();
            int? slot = null;
            ResultBinding? result = null;
            DispatchWitness? witness = null;
            ResultBinding Result(string type, bool hidden) => new(type, type switch { "System.Void" => Register.None, "System.Single" or "System.Double" => Register.XMM0, _ => Register.RAX }, hidden, hidden ? frame.Value(abi.HiddenBufferRegister) : null);
            List<BoundArgument> arguments = [];
            string[] genericArguments = [];
            if (candidates.Length != 0)
            {
                if (signatures.Length > 1 || signatures[0].Spec >= 0)
                {
                    candidates = signatures.Select(s => types.Method(s.Id)).Distinct().ToArray();
                    signatures = signatures.Where(s =>
                    {
                        var row = metadata.Methods[s.Id];
                        if (Buffer(s.Id, s.Sig) is not bool hidden) return false;
                        var cursor = new AbiCursor(abi);
                        if (hidden) cursor.Next(ParamClass.Integer);
                        if ((row.Flags & 16) == 0) cursor.Next(ParamClass.Integer);
                        for (int n = 0; n < row.Parameters.Count; n++)
                        {
                            var (k, sb) = Classify(s.Sig.Parameters[n]);
                            cursor.Next(k, sb);
                        }
                        var evidence = frame.LocationValue(cursor.Next(ParamClass.Integer).Location);
                        return s.Spec >= 0 ? evidence is { Kind: "spec" } && evidence.Bits == (uint)s.Spec
                            : evidence is { Kind: "method" } && evidence.Bits == (uint)s.Id;
                    }).ToArray();
                }
                if (signatures is [var selected])
                {
                    candidates = [selected.Sig.ToString()];
                    genericArguments = selected.Sig.Arguments;
                    var row = metadata.Methods[selected.Id];
                    if (Buffer(selected.Id, selected.Sig) is bool hidden)
                    {
                        result = Result(selected.Sig.Result, hidden);
                        var cursor = new AbiCursor(abi);
                        int pos = 0;
                        void Bind(string role, string type, ParamClass kind, int width = 8, int stackBytes = 8)
                        {
                            var slot = cursor.Next(kind, stackBytes);
                            var val = frame.LocationValue(slot.Location, width);
                            var second = slot.SecondRegister != Register.None ? frame.Value(slot.SecondRegister) : null;
                            arguments.Add(new(pos++, role, type, val) { SecondValue = second });
                        }
                        if (hidden) Bind("result", selected.Sig.Result, ParamClass.Integer);
                        if ((row.Flags & 16) == 0) Bind("receiver", types.Name(row.Owner), ParamClass.Integer);
                        for (int n = 0; n < row.Parameters.Count; n++)
                        {
                            string type = selected.Sig.Parameters[n];
                            var (kind, sb) = Classify(type);
                            Bind(metadata.Parameters[row.Parameters.Start + n].Name, type, kind, sb > 8 ? sb : Width(type), sb);
                        }
                    }
                }
            }
            if (op.FlowControl == FlowControl.Call && candidates.Length == 0)
            {
                foreach (bool hidden in new[] { false, true })
                {
                    int shift = hidden ? 1 : 0;
                    var iface = frame.Argument(abi, shift + 1, false);
                    if (iface == null || !interfaceInstances.TryGetValue(iface.Text, out int inst)) continue;
                    var binding = frame.Interface(abi, hidden, tables, m => Buffer(m, types.Signature(m, inst)), Compatible);
                    if (binding == null) continue;
                    var row = metadata.Methods[binding.Method];
                    if (row.Slot != ushort.MaxValue && row.Slot != binding.Slot) continue;
                    slot = binding.Slot;
                    witness = new(iface.Text, binding.Slot, binding.Receiver, null, null, null);
                    var signature = types.Signature(binding.Method, inst);
                    genericArguments = signature.Arguments;
                    result = Result(signature.Result, hidden);
                    candidates = [$"{signature} slot {slot} receiver {binding.Receiver.Text}" + (binding.Buffer == null ? "" : $" result {binding.Buffer.Text}")];
                    if (hidden) arguments.Add(new(0, "result", signature.Result, binding.Buffer));
                    var ifaceCursor = new AbiCursor(abi);
                    if (hidden) ifaceCursor.Next(ParamClass.Integer);
                    ifaceCursor.Next(ParamClass.Integer);
                    ifaceCursor.Next(ParamClass.Integer);
                    ifaceCursor.Next(ParamClass.Integer);
                    arguments.Add(new(shift + 2, "receiver", iface.Text, binding.Receiver));
                    for (int n = 0; n < row.Parameters.Count; n++)
                    {
                        string type = signature.Parameters[n];
                        var (kind, sb) = Classify(type);
                        var argSlot = ifaceCursor.Next(kind, sb);
                        arguments.Add(new(shift + 3 + n, metadata.Parameters[row.Parameters.Start + n].Name, type, frame.LocationValue(argSlot.Location, sb > 8 ? sb : Width(type))));
                    }
                    break;
                }
            }
            if (calibrated is ulong tableBase && op.FlowControl == FlowControl.IndirectCall && Function(op, frame) is { Kind: "member" } member && member.Bits >= tableBase)
            {
                var matches = VirtualMembers(member.Text).Where(m =>
                {
                    var row = metadata.Methods[m];
                    if (member.Bits - tableBase != 16UL * row.Slot) return false;
                    var info = MethodInfo(frame, member, m);
                    return info == new FrameValue("member", member.Text, member.Bits + 8, member.Origin) || info is { Kind: "method" } && info.Bits == (uint)m;
                }).ToArray();
                if (matches is [int id])
                {
                    var row = metadata.Methods[id];
                    slot = row.Slot;
                    if (types.NeedsBuffer(row.Result) is bool hidden)
                    {
                        var vCursor = new AbiCursor(abi);
                        int pos = 0;
                        if (hidden) vCursor.Next(ParamClass.Integer);
                        var receiver = frame.LocationValue(vCursor.Next(ParamClass.Integer).Location)!;
                        result = Result(types.Type(row.Result), hidden);
                        witness = new(member.Text, row.Slot, receiver, tableBase, member, MethodInfo(frame, member, id));
                        if (hidden) arguments.Add(new(pos++, "result", result.Type, result.Buffer));
                        arguments.Add(new(pos++, "receiver", member.Text, receiver));
                        for (int n = 0; n < row.Parameters.Count; n++, pos++)
                        {
                            var parameter = metadata.Parameters[row.Parameters.Start + n];
                            string type = types.Type(parameter.Type);
                            var (kind, sb) = Classify(type);
                            var argSlot = vCursor.Next(kind, sb);
                            arguments.Add(new(pos, parameter.Name, type, frame.LocationValue(argSlot.Location, sb > 8 ? sb : Width(type))));
                        }
                    }
                    candidates = [$"{types.Method(id)} slot {slot}"];
                }
            }
            calls.Add(new(op.IP, candidates) { Arguments = [.. arguments.Select(a => typeNames.TryGetValue(a.Type, out int t) && (metadata.Types[t].Bits & 2) != 0 ? a with { IsEnum = true } : a)], Slot = slot, Dispatch = witness, Result = result, GenericArguments = genericArguments });
        }
        return calls.ToArray();
    }
}

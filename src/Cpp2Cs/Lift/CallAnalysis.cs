using Iced.Intel;

namespace Cpp2Cs;

record NativeTarget(int Method, int ClassInstance = -1, int MethodInstance = -1, int Spec = -1);

static class CallAnalysis
{
    internal static bool IsPrimitiveScalar(string typeName) => typeName is
        "System.Boolean" or "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16" or
        "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Char" or
        "System.IntPtr" or "System.UIntPtr" or "System.String" or "System.Object";

    internal static bool? NeedsBuffer(Metadata metadata, RuntimeTypes types, IReadOnlyDictionary<string, int> typeNames, int id, MethodSignature sig)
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

    internal static bool IsDelegateType(Metadata metadata, RuntimeTypes types, IReadOnlyDictionary<string, int> typeNames, string typeName)
    {
        int lt = typeName.IndexOf('<');
        string defName = lt > 0 ? typeName[..lt] : typeName;
        if (typeNames.TryGetValue(defName, out int idx))
        {
            int parent = metadata.Types[idx].Parent;
            if (parent >= 0 && types.Type(parent) is "System.MulticastDelegate" or "System.Delegate")
                return true;
        }
        return defName is "System.Delegate" or "System.MulticastDelegate" or "System.Action" or "System.EventHandler" ||
            defName.StartsWith("System.Action`", StringComparison.Ordinal) ||
            defName.StartsWith("System.Func`", StringComparison.Ordinal) ||
            defName.StartsWith("System.EventHandler`", StringComparison.Ordinal);
    }

    public static CallSite[] Analyze(Metadata metadata, RuntimeTypes types, Registration reg, int method, BasicBlock[] blocks, Dictionary<ulong, LiteralUse> literals, ILookup<ulong, NativeTarget> targets, IReadOnlyDictionary<string, int> typeNames, Func<int, int[]> interfaceMethods, Action<Instruction, CallFrame> observe, ulong? staticFieldsOffset = null, IAbiLowering? abi = null, ulong? vtableBase = null, Func<ulong, bool>? isRegisterOnlyHelper = null, Func<ulong, bool>? isKnownRuntimeHelper = null, Func<ulong, ulong, CallFrame, (string Label, FrameValue? Result)?>? resolveRuntimeHelper = null, ulong? resolvedEntry = null, MethodSignature? closedSig = null)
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
        bool? Buffer(int id, MethodSignature sig) => NeedsBuffer(metadata, types, typeNames, id, sig);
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
        if ((closedSig == null ? types.NeedsBuffer(methodRow.Result) : Buffer(method, closedSig)) is bool hasBuffer)
        {
            var cursor = new AbiCursor(abi);
            if (hasBuffer) seed.EntryLocation(cursor.Next(ParamClass.Integer).Location, new("buffer", "result"), 8);
            if ((methodRow.Flags & 16) == 0)
                seed.EntryLocation(cursor.Next(ParamClass.Integer).Location, new("receiver", types.Name(methodRow.Owner), Origin: "this"), 8);
            for (int n = 0; n < methodRow.Parameters.Count; n++)
            {
                int parameterType = metadata.Parameters[methodRow.Parameters.Start + n].Type;
                string type = closedSig?.Parameters[n] ?? types.Type(parameterType);
                var (kind, stackBytes) = Classify(type);
                var slot = cursor.Next(kind, stackBytes);
                if (slot.Location.Register != Register.None && slot.SecondRegister != Register.None)
                {
                    seed.Assign(slot.Location.Register, new("parameter", kind == ParamClass.PackedVector3 ? $"arg{n}.xy" : $"arg{n}.lo"));
                    seed.Assign(slot.SecondRegister, new("parameter", kind == ParamClass.PackedVector3 ? $"arg{n}.z" : $"arg{n}.hi"));
                    continue;
                }
                bool reference = types.IsReference(parameterType) || closedSig != null &&
                    (type is "System.Object" or "System.String" || type.EndsWith(']') ||
                     typeNames.TryGetValue(type, out int definition) && (metadata.Types[definition].Bits & 1) == 0);
                var value = reference ? new FrameValue("receiver", type, Origin: $"arg{n}") : new FrameValue("parameter", $"arg{n}");
                seed.EntryLocation(slot.Location, value, slot.StackBytes > 8 ? slot.StackBytes : RuntimeGuards.ValueWidth(type));
            }
        }
        FrameValue? TrailingEvidence(CallFrame frame, int methodId, MethodSignature sig, bool hidden)
        {
            var row = metadata.Methods[methodId];
            var cursor = new AbiCursor(abi);
            if (hidden) cursor.Next(ParamClass.Integer);
            if ((row.Flags & 16) == 0) cursor.Next(ParamClass.Integer);
            for (int n = 0; n < row.Parameters.Count; n++)
            {
                var (k, sb) = Classify(sig.Parameters[n]);
                cursor.Next(k, sb);
            }
            return frame.LocationValue(cursor.Next(ParamClass.Integer).Location);
        }

        (int Id, MethodSignature Sig, int Spec)[] ResolveTargets(CallFrame frame, NativeTarget[] directTargets)
        {
            var sigs = directTargets.Select(t => (Id: t.Method, Sig: Signature(t), t.Spec)).ToArray();
            if (sigs.Length == 0) return [];
            bool needsEvidence = sigs.Length > 1 || sigs[0].Spec >= 0 ||
                metadata.Methods[sigs[0].Id].Container >= 0 || metadata.Types[metadata.Methods[sigs[0].Id].Owner].Container >= 0;
            if (!needsEvidence) return sigs;
            var exact = sigs.Where(s =>
            {
                if (Buffer(s.Id, s.Sig) is not bool hidden) return false;
                var evidence = TrailingEvidence(frame, s.Id, s.Sig, hidden);
                return s.Spec >= 0 ? evidence is { Kind: "spec" } && evidence.Bits == (uint)s.Spec
                    : evidence is { Kind: "method" } && evidence.Bits == (uint)s.Id;
            }).ToArray();
            if (exact.Length != 0) return exact;
            List<(int Id, MethodSignature Sig, int Spec)> shared = [];
            HashSet<int> checkedMethods = [];
            foreach (var s in sigs)
            {
                if (!checkedMethods.Add(s.Id)) continue;
                var row = metadata.Methods[s.Id];
                if (row.Container < 0 && metadata.Types[row.Owner].Container < 0) continue;
                bool? knownHidden = Buffer(s.Id, s.Sig);
                foreach (bool probeHidden in knownHidden is bool h ? new[] { h } : new[] { false, true })
                {
                    var probe = TrailingEvidence(frame, s.Id, s.Sig, probeHidden);
                    if (probe is not { Kind: "spec" } || (uint)probe.Bits >= (uint)reg.Specs.Length) continue;
                    var spec = reg.Specs[probe.Bits];
                    if (spec.Method != s.Id) continue;
                    var closed = types.Signature(spec.Method, spec.ClassInst, spec.MethodInst);
                    if (Buffer(spec.Method, closed) is not bool actualHidden) continue;
                    var verified = TrailingEvidence(frame, spec.Method, closed, actualHidden);
                    if (verified is { Kind: "spec" } && verified.Bits == probe.Bits)
                    {
                        shared.Add((spec.Method, closed, (int)probe.Bits));
                        break;
                    }
                }
            }
            if (shared.Count != 0) return [.. shared];
            if (methodRow.Name == ".ctor" && (methodRow.Flags & 16) == 0)
            {
                var enclosingType = metadata.Types[methodRow.Owner];
                if ((enclosingType.Bits & 1) == 0 && enclosingType.Parent >= 0 &&
                    frame.LocationValue(abi.Argument(0, false)) is { Kind: "receiver", Origin: "this" })
                {
                    string parentName = types.Type(enclosingType.Parent);
                    var baseCtors = sigs.Where(s =>
                    {
                        var row = metadata.Methods[s.Id];
                        if (row.Name != ".ctor" || (row.Flags & 16) != 0) return false;
                        int bang = s.Sig.Name.IndexOf('!');
                        int sep = s.Sig.Name.IndexOf("::", StringComparison.Ordinal);
                        string ownerName = bang >= 0 && sep > bang ? s.Sig.Name[(bang + 1)..sep] : types.Name(row.Owner);
                        if (ownerName != parentName) return false;
                        if (Buffer(s.Id, s.Sig) is not false) return false;
                        var trailing = TrailingEvidence(frame, s.Id, s.Sig, false);
                        return trailing is null or { Kind: "integer", Bits: 0 };
                    }).ToArray();
                    if (baseCtors.Length == 1) return baseCtors;
                }
            }
            return [];
        }

        int OutgoingStackExtent(int methodId, MethodSignature sig, bool hidden)
        {
            var row = metadata.Methods[methodId];
            var cursor = new AbiCursor(abi);
            int maxEnd = abi is Win64 ? 0x20 : 0;
            void Track(ClassifiedSlot s)
            {
                if (s.Location.Register == Register.None)
                    maxEnd = Math.Max(maxEnd, s.Location.StackOffset + Math.Max(8, s.StackBytes));
            }
            if (hidden) Track(cursor.Next(ParamClass.Integer));
            if ((row.Flags & 16) == 0) Track(cursor.Next(ParamClass.Integer));
            for (int n = 0; n < row.Parameters.Count; n++)
            {
                var (k, sb) = Classify(sig.Parameters[n]);
                Track(cursor.Next(k, sb));
            }
            Track(cursor.Next(ParamClass.Integer)); // trailing MethodInfo*
            return maxEnd;
        }

        Dictionary<string, string> getterOrigins = [];
        string ResolveGetterOrigin(string origin)
        {
            string cur = origin;
            for (int depth = 0; depth < 4; depth++)
            {
                if (getterOrigins.TryGetValue(cur, out var mapped) && mapped != cur) cur = mapped;
                else break;
            }
            return cur;
        }

        void Step(CallFrame frame, Instruction op)
        {
            FrameValue? returned = null;
            FrameValue? instance = null;
            FrameValue? callback = null;
            int? outgoingStackBytes = null;
            List<(string Buffer, FrameValue Value, int Width, long Delta)>? outReceivers = null;
            if (op.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
            {
                returned = new("native result", "unknown", Origin: $"result:{op.IP:X}");
                var directTargets = op.FlowControl == FlowControl.Call ? targets[op.NearBranchTarget].ToArray() : [];
                if (directTargets.Length != 0)
                {
                    var resolved = ResolveTargets(frame, directTargets);
                    if (resolved is [var sel])
                    {
                        var row = metadata.Methods[sel.Id];
                        if (Buffer(sel.Id, sel.Sig) is bool hidden)
                        {
                            outgoingStackBytes = OutgoingStackExtent(sel.Id, sel.Sig, hidden);
                            if (hidden) returned = frame.Value(abi.HiddenBufferRegister);
                            else if (typeNames.TryGetValue(sel.Sig.Result, out int rt) && (metadata.Types[rt].Bits & 1) == 0)
                                returned = new("receiver", sel.Sig.Result, Origin: $"result:{op.IP:X}");
                            var outCursor = new AbiCursor(abi);
                            if (hidden) outCursor.Next(ParamClass.Integer);
                            FrameValue? callRecv = null;
                            if ((row.Flags & 16) == 0)
                            {
                                var recvSlot = outCursor.Next(ParamClass.Integer);
                                callRecv = frame.LocationValue(recvSlot.Location);
                            }
                            if (!hidden && row.Parameters.Count == 0 && row.Name.StartsWith("get_", StringComparison.Ordinal) &&
                                returned is { Kind: "receiver" } && returned.Origin.StartsWith("result:", StringComparison.Ordinal))
                            {
                                string recvOrig = callRecv is { Origin.Length: > 0 } ? ResolveGetterOrigin(callRecv.Origin) : "";
                                getterOrigins[returned.Origin] = recvOrig.Length != 0 ? recvOrig + "." + row.Name : row.Name;
                            }
                            if (hidden && sel.Sig.Result is "UnityEngine.Vector2" or "UnityEngine.Vector3" &&
                                returned is { Kind: "buffer" } vecBuf && vecBuf.Text.StartsWith("stack[", StringComparison.Ordinal))
                            {
                                frame.MarkBufferWidth(vecBuf.Text, 16);
                                string recvOrig = callRecv is { Origin.Length: > 0 } ? ResolveGetterOrigin(callRecv.Origin) : "";
                                string vecOrigin = recvOrig.Length != 0 ? recvOrig + "." + row.Name : row.Name;
                                outReceivers ??= [];
                                outReceivers.Add((vecBuf.Text, new("vector axis", "x", op.IP, vecOrigin), 4, 0));
                                outReceivers.Add((vecBuf.Text, new("vector axis", "y", op.IP, vecOrigin), 4, 4));
                                if (sel.Sig.Result == "UnityEngine.Vector3")
                                    outReceivers.Add((vecBuf.Text, new("vector axis", "z", op.IP, vecOrigin), 4, 8));
                            }
                            for (int n = 0; n < row.Parameters.Count; n++)
                            {
                                string pType = sel.Sig.Parameters[n];
                                var (k, sb) = Classify(pType);
                                var argLoc = outCursor.Next(k, sb);
                                if (pType.EndsWith('&') && typeNames.TryGetValue(pType[..^1], out int elemT) && (metadata.Types[elemT].Bits & 1) == 0 &&
                                    frame.LocationValue(argLoc.Location) is { Kind: "buffer" } buf && buf.Text.StartsWith("stack[", StringComparison.Ordinal))
                                {
                                    outReceivers ??= [];
                                    outReceivers.Add((buf.Text, new("receiver", pType[..^1], Origin: $"out:{op.IP:X}:{n}"), 8, 0));
                                }
                            }
                        }
                        var owner = metadata.Types[row.Owner];
                        if (sel.Spec < 0 && row.Name == ".ctor" && row.Parameters.Count == 2 && owner.Parent >= 0 && types.Type(owner.Parent) == "System.MulticastDelegate" && frame.Value(abi.Argument(2, false).Register) is { Kind: "method pointer" } pointer)
                        {
                            instance = frame.Value(abi.Argument(0, false).Register);
                            callback = new("delegate", pointer.Text, Origin: frame.Value(abi.Argument(1, false).Register)?.Origin ?? "unknown");
                        }
                        else if (row.Name == ".ctor" && (row.Flags & 16) == 0 && (owner.Bits & 1) == 0 && frame.Value(abi.Argument(0, false).Register) is { Kind: "native result" } allocated)
                        {
                            instance = allocated;
                            callback = new("receiver", types.Name(row.Owner), Origin: allocated.Origin);
                        }
                    }
                    if (!outgoingStackBytes.HasValue)
                    {
                        int maxExtent = abi is Win64 ? 0x20 : 0;
                        foreach (var t in directTargets)
                        {
                            var sig = Signature(t);
                            bool? knownHidden = Buffer(t.Method, sig);
                            if (knownHidden is bool h)
                                maxExtent = Math.Max(maxExtent, OutgoingStackExtent(t.Method, sig, h));
                            else
                                maxExtent = Math.Max(maxExtent, Math.Max(OutgoingStackExtent(t.Method, sig, false), OutgoingStackExtent(t.Method, sig, true)));
                        }
                        outgoingStackBytes = maxExtent;
                    }
                }
                else if (op.FlowControl == FlowControl.Call)
                {
                    if (resolveRuntimeHelper?.Invoke(op.IP, op.NearBranchTarget, frame) is { Result: { } helperResult })
                        returned = helperResult;
                    if (isRegisterOnlyHelper?.Invoke(op.NearBranchTarget) == true)
                        outgoingStackBytes = abi is Win64 ? 0x20 : 0;
                }
            }
            FrameValue? fieldReceiver = null;
            if (op.Mnemonic is Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Mov or Mnemonic.Movsxd && op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Memory && op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None)
            {
                var memBase = frame.Value(op.MemoryBase);
                if (op.Code == Code.Mov_r64_rm64 && op.MemoryDisplacement64 is 0x10 or 0x18 && memBase is { Kind: "receiver", Origin.Length: > 0 } delSource && IsDelegateType(metadata, types, typeNames, delSource.Text))
                {
                    fieldReceiver = new("delegate invoke", delSource.Text, Origin: delSource.Origin);
                }
                else if (memBase is { Kind: "receiver" or "static fields" } source && typeNames.TryGetValue(source.Text, out int declaring) && metadata.Types[declaring].Container < 0)
                {
                    if (types.FieldAt(declaring, op.MemoryDisplacement64, source.Kind == "static fields") is { } field)
                    {
                        string origin = source.Origin + "." + field.Name;
                        if (op.Code == Code.Mov_r64_rm64 && types.IsReference(field.Type)) fieldReceiver = new("receiver", types.Type(field.Type), Origin: origin);
                        else if (op.Mnemonic == Mnemonic.Movss && types.Type(field.Type) == "System.Single" || op.Mnemonic == Mnemonic.Movsd && types.Type(field.Type) == "System.Double") fieldReceiver = new("scalar field", types.Type(field.Type), op.IP, origin);
                        else if ((op.Mnemonic == Mnemonic.Mov && op.Op0Register.GetSize() == 4 || op.Mnemonic == Mnemonic.Movsxd) && types.Type(field.Type) == "System.Int32") fieldReceiver = new("scalar field", "System.Int32", op.IP, origin);
                    }
                    if (fieldReceiver == null && op.Mnemonic is Mnemonic.Movss or Mnemonic.Movsd &&
                        types.VectorComponentAt(declaring, op.MemoryDisplacement64, source.Kind == "static fields") is { } vec)
                    {
                        string baseOrigin = ResolveGetterOrigin(source.Origin);
                        string vecSource = vec.FieldName == null ? baseOrigin : baseOrigin + "." + vec.FieldName;
                        if (op.Mnemonic == Mnemonic.Movss) fieldReceiver = new("vector axis", vec.Axis, op.IP, vecSource);
                        else if (vec.Axis == "x") fieldReceiver = new("vector xy", "xy", op.IP, vecSource);
                    }
                }
                else if (memBase is { Kind: "parameter" } paramBase && paramBase.Text.StartsWith("arg", StringComparison.Ordinal) &&
                    int.TryParse(paramBase.Text.AsSpan(3), out int paramIdx) && (uint)paramIdx < methodRow.Parameters.Count &&
                    (closedSig?.Parameters[paramIdx] ?? types.Type(metadata.Parameters[methodRow.Parameters.Start + paramIdx].Type)) == "UnityEngine.Vector3")
                {
                    if (op.Mnemonic == Mnemonic.Movss && op.MemoryDisplacement64 is 0 or 4 or 8)
                        fieldReceiver = new("vector axis", op.MemoryDisplacement64 switch { 0 => "x", 4 => "y", _ => "z" }, op.IP, paramBase.Text);
                    else if (op.Mnemonic == Mnemonic.Movsd && op.MemoryDisplacement64 == 0)
                        fieldReceiver = new("vector xy", "xy", op.IP, paramBase.Text);
                }
            }
            else if (op.Mnemonic == Mnemonic.Lea && op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Memory &&
                op.MemoryIndex == Register.None && op.SegmentPrefix == Register.None &&
                frame.Value(op.MemoryBase) is { Kind: "receiver" or "static fields" } leaRecv &&
                typeNames.TryGetValue(leaRecv.Text, out int leaOwner) &&
                types.ReferenceFieldAt(leaOwner, op.MemoryDisplacement64, leaRecv.Kind == "static fields") is (var leaDecl, var leaField))
            {
                bool isStatic = leaRecv.Kind == "static fields";
                fieldReceiver = new("field address", leaField.Name, (ulong)(uint)leaDecl | (isStatic ? 1UL << 32 : 0UL), leaRecv.Origin);
            }
            else if (Amd64.FieldOffset(op) is ulong displacement &&
                frame.Value(op.Op0Register) is { Kind: "receiver" or "static fields" } addRecv &&
                typeNames.TryGetValue(addRecv.Text, out int addOwner) &&
                types.ReferenceFieldAt(addOwner, displacement, addRecv.Kind == "static fields") is (var addDecl, var addField))
            {
                bool isStatic = addRecv.Kind == "static fields";
                fieldReceiver = new("field address", addField.Name, (ulong)(uint)addDecl | (isStatic ? 1UL << 32 : 0UL), addRecv.Origin);
            }
            else if (op.Mnemonic == Mnemonic.Shufps && op.Op0Kind == OpKind.Register && op.Op1Kind == OpKind.Register && op.Op0Register == op.Op1Register && op.Immediate8 == 0x55 &&
                frame.Value(op.Op0Register) is { Kind: "vector xy" } vecPair)
            {
                fieldReceiver = new("vector axis", "y", op.IP, vecPair.Origin);
            }
            if (op.Code == Code.Mov_r64_rm64 && op.Op1Kind == OpKind.Memory && op.SegmentPrefix == Register.None && op.MemoryIndex == Register.None && op.MemoryDisplacement64 == staticFieldsOffset && frame.Value(op.MemoryBase) is { Kind: "type" } klass) fieldReceiver = new("static fields", klass.Text, Origin: "static");
            frame.Step(op, types.Slot, literals.GetValueOrDefault(op.IP), MethodAt, abi, outgoingStackBytes);
            if (fieldReceiver != null) frame.Assign(op.Op0Register, fieldReceiver);
            if (instance is { Kind: "receiver" or "native result" } && callback != null) frame.Replace(instance, callback);
            if (returned != null) frame.Assign(Register.RAX, returned);
            if (outReceivers != null)
            {
                foreach (var (buf, val, width, delta) in outReceivers)
                {
                    frame.AssignBuffer(buf, val, width, delta);
                    if (val.Kind == "vector axis") frame.UnescapeBuffer(buf);
                }
            }
        }
        var byStart = blocks.ToDictionary(b => b.Start);
        var entry = resolvedEntry ?? reg.Entries[method];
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
        (int Slot, int Method)[] VirtualMembers(string owner)
        {
            if (typeNames.TryGetValue(owner, out int ownerType) && metadata.Types[ownerType].Vtable.Count > 0)
            {
                var vtable = metadata.Types[ownerType].Vtable;
                List<(int Slot, int Method)> entries = [];
                for (int s = 0; s < vtable.Count; s++)
                {
                    uint raw = metadata.Vtable[vtable.Start + s];
                    if (metadata.CanonicalUsageKind((int)(raw >> 29)) != 3) continue;
                    int target = (int)((raw & 0x1ffffffe) >> 1);
                    if ((uint)target >= (uint)metadata.Methods.Length) continue;
                    var row = metadata.Methods[target];
                    if (row.Container < 0 && metadata.Types[row.Owner].Container < 0)
                        entries.Add((s, target));
                }
                return [.. entries];
            }
            Dictionary<int, int> slots = [];
            foreach (string name in Bases(owner))
            {
                if (!typeNames.TryGetValue(name, out int t)) break;
                if (name != owner && metadata.Types[t].Interfaces.Count > 0) break;
                var declared = Members(t).Where(m => (metadata.Methods[m].Flags & 0x50) == 0x40 && metadata.Methods[m].Slot != ushort.MaxValue);
                foreach (var group in declared.GroupBy(m => metadata.Methods[m].Slot)) slots.TryAdd(group.Key, group.Count() == 1 ? group.Single() : -1);
                if (metadata.Types[t].Interfaces.Count > 0) break;
            }
            return slots.Where(p => p.Value >= 0).Select(p => (p.Key, p.Value)).ToArray();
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
            foreach (var (vslot, m) in VirtualMembers(member.Text))
            {
                if (MethodInfo(frame, member, m) is not { Kind: "method" } known || known.Bits != (uint)m) continue;
                ulong relative = 16UL * (uint)vslot;
                bases.Add(member.Bits >= relative ? member.Bits - relative : ulong.MaxValue);
            }
        }
        ulong? calibrated = bases.Count == 1 && (bases.Single() & 7) == 0 ? bases.Single() : bases.Count == 0 ? vtableBase : null;
        List<CallSite> calls = [];
        NativeTarget? FoldedGetter(Instruction op, CallFrame frame, NativeTarget[] aliases, CallSite producer)
        {
            if (abi is not Win64 || op.FlowControl != FlowControl.Call || aliases.Length < 2 ||
                frame.Value(Register.RCX) is not { Kind: "buffer" } receiver ||
                frame.Value(Register.RDX) is not { Kind: "integer", Bits: 0 } ||
                producer is not { Candidates.Length: 1, Result: { Indirect: true, Buffer.Kind: "buffer", Type: var type } } ||
                !typeNames.TryGetValue(type, out int owner) || metadata.Types[owner].Container >= 0 ||
                types.ValueSize(owner) is not int size) return null;

            if (aliases.Where(t => metadata.Methods[t.Method].Owner == owner).ToArray() is not [{ Spec: < 0 } getter] ||
                metadata.Methods[getter.Method] is not { Container: < 0, Parameters.Count: 0 } property ||
                (property.Flags & 16) != 0 || !property.Name.StartsWith("get_", StringComparison.Ordinal) ||
                Buffer(getter.Method, Signature(getter)) != false) return null;
            if (aliases.Any(t => (metadata.Methods[t.Method].Flags & 16) != 0 &&
                Signature(t).Parameters is [var first, ..] && (first == type || first == type + "&"))) return null;

            foreach (var block in blocks)
            {
                int end = Array.FindIndex(block.Instructions, i => i.IP == op.IP);
                if (end < 0) continue;
                int start = Array.FindIndex(block.Instructions, i => i.IP == producer.Site);
                if (start < 0 || start >= end) return null;
                return StructReturn.ReachesReceiver(sites[producer.Site].Frame, block.Instructions.AsSpan(start, end - start), size, receiver)
                    ? getter : null;
            }
            return null;
        }

        foreach (var (op, frame) in sites.Values.OrderBy(s => s.Op.IP))
        {
            var directTargets = op.FlowControl == FlowControl.IndirectCall ? [] : targets[tails.GetValueOrDefault(op.IP, op.NearBranchTarget)].ToArray();
            var signatures = directTargets.Select(t => (Id: t.Method, Sig: Signature(t), t.Spec)).ToArray();
            var candidates = signatures.Select(s => s.Sig.ToString()).ToArray();
            BoundArgument[]? shared = null;
            if (abi is Win64 && signatures is [var first, _, ..] && first.Sig.Parameters is [var key] &&
                signatures.All(s => (metadata.Methods[s.Id].Flags & 16) == 0 &&
                    metadata.Methods[s.Id].Owner == metadata.Methods[first.Id].Owner &&
                    s.Sig.Parameters is [var arg] && arg == key && s.Sig.Result == first.Sig.Result &&
                    types.Name(metadata.Methods[s.Id].Owner) == s.Sig.Result && (metadata.Types[metadata.Methods[s.Id].Owner].Bits & 1) == 0))
                shared = [new(0, "receiver", first.Sig.Result, frame.Value(Register.RCX)),
                    new(1, "arg0", key, frame.Value(Register.RDX))];
            int? slot = null;
            ResultBinding? result = null;
            ulong? structProducer = null;
            DispatchWitness? witness = null;
            ResultBinding Result(string type, bool hidden) => new(type, type == "System.Void" ? Register.None : !hidden && Classify(type).Kind is ParamClass.Float or ParamClass.PackedVector3 ? Register.XMM0 : Register.RAX, hidden, hidden ? frame.Value(abi.HiddenBufferRegister) : null);
            List<BoundArgument> arguments = [];
            string[] genericArguments = [];
            string? genericDefinition = null;
            if (candidates.Length != 0)
            {
                if (signatures.Length > 1 || signatures[0].Spec >= 0 ||
                    metadata.Methods[signatures[0].Id].Container >= 0 || metadata.Types[metadata.Methods[signatures[0].Id].Owner].Container >= 0)
                {
                    candidates = signatures.Select(s => types.Method(s.Id)).Distinct().ToArray();
                    signatures = ResolveTargets(frame, directTargets);
                    if (signatures.Length == 0 && calls.LastOrDefault() is { } producer &&
                        FoldedGetter(op, frame, directTargets, producer) is { } getter)
                    {
                        signatures = [(getter.Method, Signature(getter), getter.Spec)];
                        structProducer = producer.Site;
                    }
                }
                if (signatures is [var selected])
                {
                    candidates = [selected.Sig.ToString()];
                    genericArguments = selected.Sig.Arguments;
                    if (genericArguments.Length != 0) genericDefinition = types.Method(selected.Id);
                    var row = metadata.Methods[selected.Id];
                    if (Buffer(selected.Id, selected.Sig) is bool hidden)
                    {
                        result = Result(selected.Sig.Result, hidden);
                        var cursor = new AbiCursor(abi);
                        int pos = 0;
                        void Bind(string role, string type, ParamClass kind, int width = 8, int stackBytes = 8, bool isImplicit = false)
                        {
                            var slot = cursor.Next(kind, stackBytes);
                            var val = frame.LocationValue(slot.Location, width);
                            if (role == "receiver" && type == "System.Int32" && val is { Kind: "buffer" })
                                val = val with { IntegerValue = frame.IntegerAt(val) };
                            var second = slot.SecondRegister != Register.None ? frame.Value(slot.SecondRegister) : null;
                            arguments.Add(new(pos++, role, type, val) { IsImplicit = isImplicit, SecondValue = second });
                        }
                        if (hidden) Bind("result", selected.Sig.Result, ParamClass.Integer, isImplicit: true);
                        if ((row.Flags & 16) == 0) Bind("receiver", types.Name(row.Owner), ParamClass.Integer, isImplicit: true);
                        for (int n = 0; n < row.Parameters.Count; n++)
                        {
                            string type = selected.Sig.Parameters[n];
                            var (kind, sb) = Classify(type);
                            Bind(metadata.Parameters[row.Parameters.Start + n].Name, type, kind, sb > 8 ? sb : RuntimeGuards.ValueWidth(type), sb);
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
                    if (hidden) arguments.Add(new(0, "result", signature.Result, binding.Buffer) { IsImplicit = true });
                    var ifaceCursor = new AbiCursor(abi);
                    if (hidden) ifaceCursor.Next(ParamClass.Integer);
                    ifaceCursor.Next(ParamClass.Integer);
                    ifaceCursor.Next(ParamClass.Integer);
                    ifaceCursor.Next(ParamClass.Integer);
                    arguments.Add(new(shift + 2, "receiver", iface.Text, binding.Receiver) { IsImplicit = true });
                    for (int n = 0; n < row.Parameters.Count; n++)
                    {
                        string type = signature.Parameters[n];
                        var (kind, sb) = Classify(type);
                        var argSlot = ifaceCursor.Next(kind, sb);
                        arguments.Add(new(shift + 3 + n, metadata.Parameters[row.Parameters.Start + n].Name, type, frame.LocationValue(argSlot.Location, sb > 8 ? sb : RuntimeGuards.ValueWidth(type))));
                    }
                    break;
                }
            }
            if (calibrated is ulong tableBase && op.FlowControl == FlowControl.IndirectCall && Function(op, frame) is { Kind: "member" } member && member.Bits >= tableBase)
            {
                var matches = VirtualMembers(member.Text).Where(entry =>
                {
                    if (member.Bits - tableBase != 16UL * (uint)entry.Slot) return false;
                    var info = MethodInfo(frame, member, entry.Method);
                    return info == new FrameValue("member", member.Text, member.Bits + 8, member.Origin) || info is { Kind: "method" } && info.Bits == (uint)entry.Method;
                }).ToArray();
                if (matches is [(int vslot, int id)])
                {
                    var row = metadata.Methods[id];
                    slot = vslot;
                    if (types.NeedsBuffer(row.Result) is bool hidden)
                    {
                        var vCursor = new AbiCursor(abi);
                        int pos = 0;
                        if (hidden) vCursor.Next(ParamClass.Integer);
                        var receiver = frame.LocationValue(vCursor.Next(ParamClass.Integer).Location)!;
                        result = Result(types.Type(row.Result), hidden);
                        witness = new(member.Text, vslot, receiver, tableBase, member, MethodInfo(frame, member, id));
                        if (hidden) arguments.Add(new(pos++, "result", result.Type, result.Buffer) { IsImplicit = true });
                        arguments.Add(new(pos++, "receiver", member.Text, receiver) { IsImplicit = true });
                        for (int n = 0; n < row.Parameters.Count; n++, pos++)
                        {
                            var parameter = metadata.Parameters[row.Parameters.Start + n];
                            string type = types.Type(parameter.Type);
                            var (kind, sb) = Classify(type);
                            var argSlot = vCursor.Next(kind, sb);
                            arguments.Add(new(pos, parameter.Name, type, frame.LocationValue(argSlot.Location, sb > 8 ? sb : RuntimeGuards.ValueWidth(type))));
                        }
                    }
                    candidates = [$"{types.Method(id)} slot {slot}"];
                }
            }
            ulong resolvedCallTarget = tails.GetValueOrDefault(op.IP, op.NearBranchTarget);
            string? runtimeHelper = candidates.Length == 0 && op.FlowControl != FlowControl.IndirectCall
                ? resolveRuntimeHelper?.Invoke(op.IP, resolvedCallTarget, frame)?.Label
                : null;
            bool isRuntimeHelper = runtimeHelper != null || (candidates.Length == 0 && op.FlowControl != FlowControl.IndirectCall &&
                isKnownRuntimeHelper?.Invoke(resolvedCallTarget) == true);
            calls.Add(new(op.IP, candidates) { SharedArguments = shared, StructProducer = structProducer, DirectTarget = signatures is [var direct] ? (direct.Id, direct.Spec) : null,
                Arguments = [.. arguments.Select(a => typeNames.TryGetValue(a.Type, out int t) && (metadata.Types[t].Bits & 2) != 0 ? a with { IsEnum = true } : a)], Slot = slot, Dispatch = witness, Result = result, GenericArguments = genericArguments, GenericDefinition = genericDefinition, IsRuntimeHelper = isRuntimeHelper, RuntimeHelper = runtimeHelper });
        }
        // A spilled receiver can lose its type. Reuse only the target identity, not the argument bindings.
        var invokers = calls.Where(c => c is { Dispatch.TableBase: null, Result.Type: "System.Void", Candidates.Length: 1 })
            .GroupBy(c => (sites[c.Site].Op.NearBranchTarget, c.Dispatch!.Owner, c.Dispatch.Slot))
            .ToDictionary(g => g.Key, g => g.Select(c => CallSite.Signature(c.Candidates[0])).Distinct().ToArray());
        if (invokers.Count != 0)
        {
            var writes = new InstructionInfoFactory();
            bool CheckedReceiver(ulong site)
            {
                var receiver = abi.Argument(2, false).Register;
                var block = blocks.First(b => b.Instructions.Any(i => i.IP == site));
                if (blocks.Where(b => b.Edges.Any(e => e.Target == block.Start)).ToArray() is not
                    [{ Instructions: [.., var load, var test, { Mnemonic: Mnemonic.Je } jump] }] ||
                    jump.NextIP != block.Start || !RuntimeGuards.IsNullTest(test, out var tested) || tested != receiver ||
                    load.Code != Code.Mov_r64_rm64 || load.Op0Register != receiver || load.MemoryBase != Register.RSP ||
                    load.MemoryIndex != Register.None || load.SegmentPrefix != Register.None) return false;
                return block.Instructions.TakeWhile(i => i.IP != site).All(i => i.FlowControl == FlowControl.Next &&
                    !writes.GetInfo(i).GetUsedRegisters().Any(r => r.Register.GetFullRegister() == receiver &&
                        r.Access is not (OpAccess.Read or OpAccess.CondRead)));
            }
            for (int n = 0; n < calls.Count; n++)
            {
                var (op, frame) = sites[calls[n].Site];
                if (calls[n] is not { IsRuntimeHelper: false, Candidates.Length: 0 } || op.FlowControl != FlowControl.Call ||
                    frame.Argument(abi, 0, false) is not { Kind: "integer", Bits: <= int.MaxValue } slot ||
                    frame.Argument(abi, 1, false) is not { Kind: "type" } type ||
                    frame.Argument(abi, 2, false) != null) continue;
                if (invokers.GetValueOrDefault((op.NearBranchTarget, type.Text, (int)slot.Bits)) is [var target] && CheckedReceiver(op.IP))
                    calls[n] = calls[n] with { RepeatedInterfaceTarget = target };
            }
        }
        return calls.ToArray();
    }
}

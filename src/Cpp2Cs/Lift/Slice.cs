using System.Buffers.Binary;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Text;
using Iced.Intel;

namespace Cpp2Cs;

sealed class Slice(PeImage image, Metadata metadata, Registration reg, RuntimeTypes types)
{
    readonly Dictionary<string, int> indices = Enumerable.Range(0, metadata.Methods.Length).ToDictionary(m => Key(metadata, m));
    readonly ILookup<ulong, NativeTarget> targets = reg.Entries.Select((address, m) => (address, target: new NativeTarget(m)))
        .Concat(reg.Specs.Select((s, n) => (address: reg.SpecEntries[n], target: new NativeTarget(s.Method, s.ClassInst, s.MethodInst, n))))
        .Where(p => p.address != 0).ToLookup(p => p.address, p => p.target);
    readonly HashSet<ulong> entries = reg.Entries.Concat(reg.SpecEntries).Where(a => a != 0).ToHashSet();
    readonly ulong[] sorted = reg.Entries.Concat(reg.SpecEntries).Where(a => a != 0).Distinct().Order().ToArray();
    readonly Dictionary<string, int> owners = Enumerable.Range(0, metadata.Types.Length).GroupBy(types.Name).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
    readonly ILookup<(int Owner,string Name),int> generated = Generated(metadata,types);

    static ILookup<(int,string),int> Generated(Metadata metadata, RuntimeTypes types)
    {
        IEnumerable<((int,string) Parent,int Child)> Pairs()
        {
            for (int m = 0; m < metadata.Methods.Length; m++)
            {
                var child = metadata.Methods[m];
                string type = metadata.Types[child.Owner].Name;
                bool state = child.Name == "MoveNext";
                string name = state ? type : child.Name;
                if (!name.StartsWith('<')) continue;
                int end = name.LastIndexOf('>');
                if (end < 1) continue;
                string suffix = name[(end + 1)..], parent = name[1..end];
                int declaring = types.Declaring(child.Owner);
                if (state && suffix.StartsWith("d__",StringComparison.Ordinal) && declaring >= 0) yield return ((declaring,parent),m);
                if (state || !(suffix.StartsWith("g__",StringComparison.Ordinal) || suffix.StartsWith("b__",StringComparison.Ordinal))) continue;
                yield return ((child.Owner,parent),m);
                if (declaring >= 0 && (type == "<>c" || type.StartsWith("<>c__",StringComparison.Ordinal) || type.StartsWith("<>c`",StringComparison.Ordinal))) yield return ((declaring,parent),m);
            }
        }
        return Pairs().ToLookup(p => p.Parent,p => p.Child);
    }

    readonly Lazy<ulong?> nullThrow = new(() => RuntimeExports.Entry(image, "il2cpp_codegen_raise_null_reference_exception"));
    readonly Lazy<ulong?> classInit = new(() => RuntimeExports.Entry(image, "il2cpp_runtime_class_init"));

    public bool HasGeneratedChildren(int index) => generated.Contains((metadata.Methods[index].Owner,metadata.Methods[index].Name));

    static string Key(Metadata metadata, int m) => $"{metadata.Images[metadata.TypeImages[metadata.Methods[m].Owner]].Name}!0x{metadata.Methods[m].Token:X8}";
    public static string? Immediate(string type, ulong bits, int width) => (type, width) switch
    {
        ("System.Single", 4) => BitConverter.Int32BitsToSingle((int)bits).ToString("R", CultureInfo.InvariantCulture) + "f",
        ("System.Double", 8) => BitConverter.Int64BitsToDouble((long)bits).ToString("R", CultureInfo.InvariantCulture) + "d",
        ("System.Int32", 4) => ((int)bits).ToString(CultureInfo.InvariantCulture),
        ("System.Int16", 2) => ((short)bits).ToString(CultureInfo.InvariantCulture),
        ("System.SByte", 1) => ((sbyte)bits).ToString(CultureInfo.InvariantCulture),
        ("System.Int64", 8) => ((long)bits).ToString(CultureInfo.InvariantCulture),
        ("System.Boolean", 1) when bits <= 1 => bits == 0 ? "false" : "true",
        ("System.UInt64", 8) => bits.ToString(CultureInfo.InvariantCulture),
        ("System.UInt32", 4) => ((uint)bits).ToString(CultureInfo.InvariantCulture),
        ("System.UInt16", 2) => ((ushort)bits).ToString(CultureInfo.InvariantCulture),
        ("System.Byte", 1) => ((byte)bits).ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    public static MethodContract[] Extract(PeImage image, Metadata metadata, Registration reg, RuntimeTypes types, string key) => new Slice(image, metadata, reg, types).Extract(key);

    public MethodContract[] Extract(string key)
    {
        if (!indices.TryGetValue(key, out int index)) throw new InvalidDataException("Unknown method key.");
        List<MethodContract> contracts = [];
        void Body(int m)
        {
            var method = metadata.Methods[m];
            var identity = new BodyIdentity(metadata.Images[metadata.TypeImages[method.Owner]].Name, types.Name(method.Owner), method.Token, method.Container < 0 ? 0 : metadata.Containers[method.Container].Parameters.Count, m == index ? null : key);
            ulong entry = reg.Entries[m];
            if (entry == 0)
            {
                contracts.Add(new(Key(metadata, m), types.Method(m), 0, identity) { Unknowns = [new(0, "no native entry")] });
                return;
            }
            var physical = PhysicalMethods.Trace(image, entry, sorted);
            var rawBlocks = ControlFlow.Split(physical, entry, entries);
            var blocks = rawBlocks.ToArray();
            SparseSwitch.Annotate(blocks);
            List<LiteralUse> literals = [];
            List<FieldAccess> fields = [];
            List<ReturnSite> returns = [];
            List<SlotUse> usages = [];
            List<VectorUse> vectors = [];
            List<Obligation> unknowns = [];
            List<Predicate> predicates = [];
            HashSet<ulong> receiverTests = [];
            var info = new InstructionInfoFactory();
            foreach (var block in blocks)
            {
                foreach (var i in block.Instructions)
                {
                    if (i.Code == Code.Mov_r64_rm64 && i.IsIPRelativeMemoryOperand && types.Slot(i.IPRelativeMemoryAddress) is { } usage) usages.Add(new(i.IP, usage));
                    int width = i.MemorySize.GetSize();
                    if (i.Mnemonic is Mnemonic.Movsd or Mnemonic.Addsd or Mnemonic.Movss or Mnemonic.Addss && i.Op1Kind == OpKind.Memory && i.IsIPRelativeMemoryOperand && i.SegmentPrefix == Register.None && width is 4 or 8)
                    {
                        try
                        {
                            var data = image.Read(i.IPRelativeMemoryAddress, width, SectionCharacteristics.MemRead, true);
                            ulong bits = width == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt64LittleEndian(data);
                            literals.Add(new(i.IP, width, bits, Immediate(width == 4 ? "System.Single" : "System.Double", bits, width)!));
                        }
                        catch (InvalidDataException) { unknowns.Add(new(i.IP, "unreadable scalar literal")); }
                    }

                }
            }
            var branches = blocks.Where(b => b.Instructions[^1].FlowControl == FlowControl.ConditionalBranch).ToDictionary(b => b.Instructions[^1].IP, b => b.Edges);
            var calls = CallAnalysis.Analyze(metadata, types, reg, m, blocks, literals.ToDictionary(l => l.Site), targets, (i, frame) =>
            {
                if (branches.TryGetValue(i.IP, out var edges))
                {
                    var flags = frame.Flags;
                    if (flags is { } f && ((f.RflagsWritten | f.RflagsSet | f.RflagsCleared) & i.RflagsRead) != i.RflagsRead) flags = null;
                    predicates.Add(new(i.IP, flags, i.Mnemonic, i.NearBranchTarget, i.NextIP, edges));
                }
                if (i.Mnemonic == Mnemonic.Test && frame.Value(i.Op0Register)?.Kind == "receiver") receiverTests.Add(i.IP);
                if (i.FlowControl == FlowControl.Return)
                {
                    string result = types.Type(method.Result);
                    var returned = frame.Value(result is "System.Double" or "System.Single" ? Register.XMM0 : Register.RAX);
                    string? expression = result == "System.Void" ? "" : returned?.Kind switch
                    {
                        "scalar" when result == "System.Double" && returned.Text.EndsWith('d') || result == "System.Single" && returned.Text.EndsWith('f') => returned.Text,
                        "integer" when result == "System.Int32" => Immediate(result, returned.Bits, 4),
                        "integer" when result == "System.Int64" => Immediate(result, returned.Bits, 8),
                        _ => null
                    };
                    returns.Add(new(i.IP, result, expression));
                    if (expression == null) unknowns.Add(new(i.IP, "return value"));
                }
                if (frame.Value(i.MemoryBase) is not { Kind: "receiver" } receiver || !owners.TryGetValue(receiver.Text, out int t) || i.MemoryIndex != Register.None || i.SegmentPrefix != Register.None) return;
                var owner = metadata.Types[t];
                if (owner.Container >= 0 && i.MemoryDisplacement64 == 0) return;
                var matches = Enumerable.Range(0, owner.Fields.Count).Where(f => (ulong)reg.FieldOffsets[t][f] == i.MemoryDisplacement64 && !types.IsStaticField(metadata.Fields[owner.Fields.Start + f].Type)).ToArray();
                if (matches is not [int member]) return;
                var memory = info.GetInfo(i).GetUsedMemory().ToArray();
                if (memory.Length != 1) return;
                var field = metadata.Fields[owner.Fields.Start + member];
                string? value = null;
                if (i.Mnemonic == Mnemonic.Mov && i.Op0Kind == OpKind.Memory && i.Op1Kind is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate32to64)
                    value = Immediate(types.StorageType(field.Type), i.GetImmediate(1), i.MemorySize.GetSize());
                fields.Add(new(i.IP, receiver.Origin, field.Name, types.Type(field.Type), memory[0].Access, value));
            });
            if (owners.TryGetValue("UnityEngine.Vector3", out int vector) && types.ValueSize(vector) == 12)
            {
                var getters = calls.Where(c => c.Result is { Type: "UnityEngine.Vector3", Indirect: true, Buffer.Kind: "buffer" }).Select(c => c.Site).ToHashSet();
                foreach (var block in blocks)
                    for (int n = 0; n < block.Instructions.Length; n++)
                        if (getters.Contains(block.Instructions[n].IP) && VectorLanes.Read(block.Instructions.AsSpan(n + 1)) is string axis) vectors.Add(new(block.Instructions[n].IP, axis));
            }
            var memoryFacts = fields.Select(f => f.Site).Concat(literals.Select(l => l.Site)).Concat(usages.Select(s => s.Site)).ToHashSet();
            foreach (var i in physical.Instructions.Where(i => i.FlowControl == FlowControl.Next))
            {
                if (i.Mnemonic == Mnemonic.Nop || memoryFacts.Contains(i.IP)) continue;
                if (info.GetInfo(i).GetUsedMemory().Any(m => m.Base != Register.RSP)) unknowns.Add(new(i.IP, "unresolved memory access"));
                else if (i.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movsx or Mnemonic.Movsxd or Mnemonic.Movzx or Mnemonic.Lea or Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Bt or Mnemonic.Add or Mnemonic.Sub or Mnemonic.Inc or Mnemonic.Dec or Mnemonic.And or Mnemonic.Or or Mnemonic.Xor or Mnemonic.Sete or Mnemonic.Setne or Mnemonic.Push or Mnemonic.Pop)) unknowns.Add(new(i.IP, "unresolved native effect"));
            }
            var guards = RuntimeGuards.Find(blocks, physical.Handler, a => !entries.Contains(a), types.Slot, i => receiverTests.Contains(i.IP), classInit.Value, nullThrow.Value);
            var projected = RuntimeGuards.Project(blocks, guards, entry);
            var live = projected.SelectMany(b => b.Instructions).Select(i => i.IP).ToHashSet();
            calls = calls.Where(c => live.Contains(c.Site)).ToArray();
            fields.RemoveAll(f => !live.Contains(f.Site));
            predicates.RemoveAll(p => !live.Contains(p.Site));
            usages.RemoveAll(u => !live.Contains(u.Site));
            returns.RemoveAll(r => !live.Contains(r.Site));
            literals.RemoveAll(l => !live.Contains(l.Site));
            vectors.RemoveAll(v => !live.Contains(v.Site));
            unknowns.RemoveAll(u => !live.Contains(u.Site));
            var delegates = calls.Where(c => c.Candidates.Length == 1 && c.Arguments.Any(a => a.Value?.Kind == "method pointer")).SelectMany(c =>
            {
                var constructor = indices.Values.FirstOrDefault(id => metadata.Methods[id].Name == ".ctor" && types.Method(id) == c.Candidates[0], -1);
                if (constructor < 0) return Array.Empty<DelegateBinding>();
                var parent = metadata.Types[metadata.Methods[constructor].Owner].Parent;
                if (parent < 0 || types.Type(parent) != "System.MulticastDelegate" || c.Arguments is not [_, var target, { Value.Kind: "method pointer" } function]) return [];
                return [new DelegateBinding(c.Site, c.Candidates[0], target.Value, function.Value!.Text)];
            }).ToArray();
            unknowns.AddRange(calls.SelectMany(c => c.Arguments.Where(a => a.Value == null).Select(a => new Obligation(c.Site, $"unknown {a.Role} at position {a.Position}"))));
            unknowns.AddRange(calls.Where(c => c.Candidates.Length != 1 || c.Result == null).Select(c => new Obligation(c.Site, "unresolved call")));
            if (physical.Handler) unknowns.Add(new(entry, "opaque exception handler"));
            if (!physical.Complete) unknowns.Add(new(entry, "incomplete native extent"));
            contracts.Add(new(Key(metadata, m), types.Method(m), entry, identity)
            {
                RawBlocks = rawBlocks,
                Blocks = projected,
                Switches = SwitchArms.Read(blocks, physical.Tables),
                Guards = guards,
                ValueSwitches = SparseSwitch.Values(projected),
                Literals = literals.ToArray(),
                Usages = usages.ToArray(),
                Fields = fields.ToArray(),
                Calls = calls,
                Delegates = delegates,
                Predicates = predicates.ToArray(),
                Vectors = vectors.ToArray(),
                Returns = returns.ToArray(),
                Unknowns = unknowns.ToArray(),
                Fragments = physical.Fragments,
                CompleteExtent = physical.Complete,
                OpaqueHandler = physical.Handler,
                Transitions = method.Name == "MoveNext" ? fields.Where(f => f.Field == "<>1__state" && f.Value != null && f.Receiver == "this").Select(f => new StateTransition(f.Site, f.Value!)).ToArray() : []
            });
        }
        Body(index);
        var parent = metadata.Methods[index];
        var siblings = metadata.Types[parent.Owner].Methods;
        bool unique = Enumerable.Range(siblings.Start, siblings.Count).Count(m => metadata.Methods[m].Name == parent.Name) == 1;
        var root = contracts[0];
        foreach (int m in generated[(parent.Owner,parent.Name)])
        {
            var child = metadata.Methods[m];
            bool state = child.Name == "MoveNext";
            bool witnessed = root.Usages.Any(u => u.Usage.Kind == 3 && u.Usage.Index == m || state && u.Usage.Kind is 1 or 2 && u.Usage.Value == types.Name(child.Owner))
                || root.Calls.Any(c => c.Candidates is [var target] && target == types.Method(m)) || root.Delegates.Any(d => d.Method == types.Method(m));
            if (unique || witnessed) Body(m);
        }
        return contracts.ToArray();
    }

    static string PredicateText(Predicate p)
    {
        if (p.Flags is not { } flags || flags.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test)) return $"if ({p.Condition} flags)";
        string Operand(int n)
        {
            var output = new StringOutput();
            new IntelFormatter().FormatOperand(flags, output, n);
            return output.ToString();
        }
        string left = Operand(0), right = Operand(1);
        if (flags.Mnemonic == Mnemonic.Test) { left = $"({left} & {right})"; right = "0"; }
        string relation = p.Condition switch
        {
            Mnemonic.Je => "==",
            Mnemonic.Jne => "!=",
            Mnemonic.Ja or Mnemonic.Jg => ">",
            Mnemonic.Jae or Mnemonic.Jge => ">=",
            Mnemonic.Jb or Mnemonic.Jl => "<",
            Mnemonic.Jbe or Mnemonic.Jle => "<=",
            _ => ""
        };
        if (relation.Length == 0) return $"if ({p.Condition} flags)";
        if (p.Condition is Mnemonic.Ja or Mnemonic.Jae or Mnemonic.Jb or Mnemonic.Jbe) { left = $"unsigned({left})"; right = $"unsigned({right})"; }
        return $"if ({left} {relation} {right})";
    }

    public static string Render(PeImage image, Metadata metadata, Registration reg, RuntimeTypes types, string key) => Render(image.Base, key, Extract(image, metadata, reg, types, key));

    public static string Render(ulong imageBase, string key, MethodContract[] contracts)
    {
        var output = new StringBuilder();
        string Site(ulong ip) => $"0x{ip - imageBase:X8}";
        foreach (var c in contracts)
        {
            if (c.Key != key) output.AppendLine("generated child");
            output.AppendLine(c.Key).AppendLine(c.Signature);
            var notes = new Dictionary<ulong, string>();
            void Note(ulong ip, string note) => notes[ip] = notes.TryGetValue(ip, out var prior) ? prior + "; " + note : note;
            foreach (var l in c.Literals) Note(l.Site, $"{l.Text} bits 0x{l.Bits:X}");
            foreach (var f in c.Fields) Note(f.Site, f.Value != null ? $"{f.Receiver}.{f.Field} = {f.Value};" : $"{f.Access} {f.Receiver}.{f.Field}: {f.Type}");
            foreach (var call in c.Calls)
            {
                Note(call.Site, call.Candidates.Length == 1 ? $"call {call.Candidates[0]}" : "unknown call");
                if (call.Result is { } result && result.Register != Register.None) Note(call.Site, $"{result.Type} in {result.Register}" + (result.Indirect ? $" via {result.Buffer?.Text ?? "unknown buffer"}" : ""));
                foreach (var a in call.Arguments) Note(call.Site, $"{a.Role}@{a.Position}={a.Value?.Text ?? "unknown"}");
            }
            foreach (var u in c.Usages) Note(u.Site, System.Text.Json.JsonSerializer.Serialize(u.Usage.Value));
            foreach (var v in c.ValueSwitches) Note(v.Site, $"{v.Destination} = switch {{ case {string.Join(", ", v.Cases)} => {v.CaseValue}, default => {!v.CaseValue} }}");
            foreach (var v in c.Vectors) Note(v.Site, $"Vector3.{v.Axis}");
            foreach (var r in c.Returns) Note(r.Site, $"return {r.Value ?? "unknown"};");
            foreach (var state in c.Transitions) Note(state.Site, $"state = {state.State}");
            foreach (var p in c.Predicates) Note(p.Site, $"{PredicateText(p)} goto {Site(p.Taken)}; else goto {Site(p.Fallthrough)};");
            foreach (var d in c.Delegates) Note(d.Site, $"bind {d.Method}");
            foreach (var b in c.Blocks)
            {
                output.AppendLine($"block {Site(b.Start)}:");
                foreach (var i in b.Instructions)
                    output.AppendLine(notes.TryGetValue(i.IP, out var note) ? $"  {Site(i.IP)} {note}  // {i}" : $"  {Site(i.IP)} native({i});");
                foreach (var edge in b.Edges) output.AppendLine($"  {edge.Kind} {string.Join(",", edge.Cases)} -> {Site(edge.Target)}");
            }
            foreach (var g in c.Guards) output.AppendLine($"projected {g.Reason} {Site(g.Test)} -> {Site(g.UserPath)}");
            foreach (var map in c.Switches)
            {
                output.AppendLine($"switch at {Site(map.Site)} {{");
                foreach (var arm in map.Arms) output.AppendLine($"  case {string.Join(", ", arm.Cases)}: goto {Site(arm.Target)};");
                output.AppendLine($"  default: goto {Site(map.Default)};\n}}");
            }
            foreach (var group in c.Literals.GroupBy(l => (l.Width, l.Bits))) output.AppendLine($"literal {group.First().Text} count {group.Count()}");
            foreach (var u in c.Unknowns) output.AppendLine($"unknown: {u.Reason}" + (u.Site == 0 ? "" : $" at {Site(u.Site)}"));
        }
        return output.ToString();
    }
}

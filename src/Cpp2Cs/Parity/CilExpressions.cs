using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Reflection.Emit;

namespace Cpp2Cs;

static partial class ExpressionParity
{
    static Value? Field(Value? receiver, string owner, string name, string type, ulong site) =>
        receiver == null || receiver.Type != owner ? null : Node("field", type, receiver, name: owner + "::" + name, site: site);

    static Value? Argument(int index, string owner, System.Reflection.Metadata.MethodSignature<string> sig)
    {
        if (sig.Header.IsInstance && --index < 0) return new("arg", owner, "this");
        return (uint)index < sig.ParameterTypes.Length ? new("arg", sig.ParameterTypes[index], $"arg{index}") : null;
    }

    static Flow? ManagedFlow(PEReader pe, MethodDefinitionHandle method, CilBody il, MethodContract body, bool replay = false)
    {
        var reader = pe.GetMetadataReader();
        var names = new CallNames(reader);
        var def = reader.GetMethodDefinition(method);
        var sig = def.DecodeSignature(names, default);
        var owner = names.Owner(def.GetDeclaringType());
        var code = il.Instructions.ToDictionary(i => (ulong)i.Offset);
        var fields = body.Fields.ToDictionary(f => f.Site);
        var blocks = il.Blocks();
        if (blocks.Length > 400 || code.Count == 0 || il.Instructions.Any(i => i.Op.Name is "calli" or "jmp")) return null;
        if (!replay && ForeachCleanup.Only(il, body, names) && il.Regions.All(r =>
            !il.Instructions.Any(i => i.Offset >= r.HandlerOffset && i.Offset < r.HandlerOffset + r.HandlerLength && i.StoredLocal != null)))
        {
            // A verified enumerator cleanup cannot assign a different local on normal exit.
            foreach (var (index, block) in blocks.Index())
                if (code[block.Sites[^1]] is { Op.Name: "leave" or "leave.s", Targets: [var target] })
                    blocks[index] = block with { Edges = [new("goto", (ulong)target, [])] };
        }
        State initial = new();
        var assigned = il.Instructions.Where(i => i.Op.Name is "starg" or "starg.s").Select(i => (int)i.Bits).ToHashSet();
        foreach (int i in assigned) initial[~i] = Argument(i, owner, sig);
        Dictionary<EntityHandle, FieldAccess?> getters = [];
        FieldAccess? Getter(EntityHandle token)
        {
            if (token.Kind != HandleKind.MethodDefinition) return null;
            if (getters.TryGetValue(token, out var found)) return found;
            var h = (MethodDefinitionHandle)token;
            var d = reader.GetMethodDefinition(h);
            getters[token] = null;
            if (d.RelativeVirtualAddress == 0 || d.Attributes.HasFlag(System.Reflection.MethodAttributes.Virtual)) return null;
            var getter = CilBody.Read(pe.GetMethodBody(d.RelativeVirtualAddress), reader);
            if (getter.Regions.Length > 0 || getter.Instructions.Any(i => i.Op.Name is not ("ldarg.0" or "ldfld" or "nop" or "ret") &&
                i.LoadedLocal == null && i.StoredLocal == null && i.Op.FlowControl != FlowControl.Branch) ||
                getter.Instructions.Count(i => i.Op.Name == "ldarg.0") != 1 || getter.Instructions.Count(i => i.Op.Name == "ret") != 1 ||
                ControlFlow.HasCycle(getter.Blocks())) return null;
            return getters[token] = CilContract.Read(pe, h, decoded: getter).Fields is [{ Receiver: "this" } f] ? f : null;
        }

        void Step(ContractBlock block, State s, Facts? facts)
        {
            void Push(Value? v) => s.Stack.Add(v);
            foreach (ulong site in block.Sites)
            {
                var i = code[site];
                string op = i.Op.Name!;
                if (i.StoredLocal is int slot) { s[slot] = s.Pop(); continue; }
                if (i.LoadedLocal is int local) { Push(s[local]); continue; }
                if (i.Int32Constant is int n) { Push(Number(n)); continue; }
                if (i.AddressedLocal is int address)
                {
                    Push(new("address", "", address.ToString(), s[address]));
                    s[address] = null;
                    continue;
                }
                switch (op)
                {
                    case "nop": case "br": case "br.s": case "constrained.": case "readonly.": break;
                    case "leave": case "leave.s": s.Stack.Clear(); break;
                    case "dup": Push(s.Stack.LastOrDefault()); break;
                    case "pop": s.Pop(); break;
                    case "starg": case "starg.s":
                        s[~(int)i.Bits] = s.Pop();
                        break;
                    case "ldarg": case "ldarg.s": case "ldarg.0": case "ldarg.1": case "ldarg.2": case "ldarg.3":
                    case "ldarga": case "ldarga.s":
                        int arg = char.IsDigit(op[^1]) ? op[^1] - '0' : (int)i.Bits;
                        var input = assigned.Contains(arg) ? s[~arg] : Argument(arg, owner, sig);
                        Push(op.StartsWith("ldarga", StringComparison.Ordinal) ? new("address", "", "", input) : input);
                        break;
                    case "ldnull": Push(Number(0)); break;
                    case "ldc.i8": Push(Number(i.Bits, Long)); break;
                    case "ldc.r4": Push(Real(BitConverter.Int32BitsToSingle((int)i.Bits), Float)); break;
                    case "ldc.r8": Push(Real(BitConverter.Int64BitsToDouble(i.Bits), Double)); break;
                    case "ldstr": Push(new("literal", "System.String", System.Text.Json.JsonSerializer.Serialize(i.Text))); break;
                    case "neg":
                        var operand = s.Pop();
                        Push(operand == null ? null : Node("neg", operand.Type, operand));
                        break;
                    case "ldlen":
                        var items = s.Pop();
                        Push(items?.Type.EndsWith("[]", StringComparison.Ordinal) == true ? Node("length", Int, items) : null);
                        break;
                    case "add": case "mul": case "sub": case "div": case "div.un": case "shl":
                        var b = s.Pop();
                        Push(Binary(op switch { "add" => "+", "mul" => "*", "sub" => "-", "shl" => "<<", _ => "/" }, s.Pop(), b));
                        break;
                    case "conv.i4": case "conv.i8": case "conv.r4": case "conv.r8":
                        string t = op switch { "conv.i4" => Int, "conv.i8" => Long, "conv.r4" => Float, _ => Double };
                        var source = s.Pop();
                        Push(source?.Type == t ? source : Node(t, t, source));
                        break;
                    case "ldelem.ref": case "ldelem.i4":
                        var index = s.Pop();
                        var array = s.Pop();
                        Push(array != null && array.Type.EndsWith("[]", StringComparison.Ordinal) && index != null ?
                            Node("at", array.Type[..^2], array, index, site: site) : null);
                        break;
                    case "ldfld": case "ldflda": case "ldsfld": case "stfld": case "stsfld":
                        bool write = op.StartsWith("st", StringComparison.Ordinal);
                        var data = write ? s.Pop() : null;
                        var r = op.Contains("sfld", StringComparison.Ordinal) ? null : s.Pop();
                        var f = fields.GetValueOrDefault(site);
                        Value? field = f?.DeclaringType is string decl ?
                            Field(r?.Op == "address" ? r.A : r, decl, f.Field, f.Type, site) : null;
                        if (replay && op == "ldfld" && f != null)
                        {
                            string root = f.Receiver;
                            if (ValueOriginParity.Producer(body, root) is { Arguments: [{ Role: "receiver", Value: { } receiver }] } getterCall &&
                                code.TryGetValue(getterCall.Site, out var load) && Getter(load.Member) is { } member)
                                root = receiver.Origin + "." + member.Field;
                            field = BoundRead(f, root);
                        }
                        if (write)
                        {
                            if (field != null) facts?.Stores.Add(new(site, field, data));
                            else facts?.Barriers.Add(site);
                            facts?.Uses.Add(new(site, "write " + field?.Text, data));
                        }
                        else if (op == "ldsfld" && f?.DeclaringType == Decimal && f.Field is "One" or "Zero")
                            Push(Number(f.Field == "One" ? 1 : 0, Decimal));
                        else Push(op == "ldflda" ? new("address", "", "", field) : field);
                        break;
                    case "call": case "callvirt": case "newobj":
                        if (names.Signature(i.Member) is not { } shape || names.Method(i.Member) is not string raw)
                            throw new BadImageFormatException("Invalid call signature.");
                        string target = CalleeEquivalence.NormalizeBcl(raw);
                        if (facts != null) facts.Calls[site] = target;
                        int first = shape.Header.IsInstance && op != "newobj" ? 1 : 0;
                        Value?[] args = new Value?[shape.ParameterTypes.Length + first];
                        for (int k = args.Length - 1; k >= 0; k--)
                        {
                            var v = s.Pop();
                            args[k] = v?.Op == "address" ? v.A : v;
                            if (k >= first) facts?.Uses.Add(new(site, target + " #" + (k - first), args[k]));
                        }
                        if (facts != null) facts.Inputs[site] = args;
                        facts?.Barriers.Add(site);
                        if (op == "newobj")
                        {
                            int start = target.IndexOf('!') + 1, end = target.IndexOf("::", StringComparison.Ordinal);
                            Push(args.Length == 0 && end > start ? new("allocation", target[start..end], target, Site: site) : null);
                        }
                        else if (shape.ReturnType != "System.Void")
                        {
                            if (first == 1 && args.Length == 1 && target.Contains("::get_", StringComparison.Ordinal) &&
                                Getter(i.Member) is { DeclaringType: string parent } get)
                                Push(Field(args[0], parent, get.Field, get.Type, site));
                            else Push(Call(target, shape.ReturnType, args, site));
                        }
                        break;
                    case "ret":
                        facts?.Returns.Add(site);
                        if (sig.ReturnType != "System.Void") facts?.Uses.Add(new(site, "return", s.Pop()));
                        break;
                    case "brfalse": case "brfalse.s": case "brtrue": case "brtrue.s":
                        var test = Test(op.StartsWith("brtrue", StringComparison.Ordinal) ? "!=" : "==", s.Pop(), Number(0));
                        facts?.Branch(block, test);
                        break;
                    default:
                        string relation = op.Split('.')[0] switch
                        {
                            "ceq" or "beq" => "==", "bne" => "!=", "bgt" or "cgt" => ">", "blt" or "clt" => "<",
                            "ble" => "<=", "bge" => ">=", _ => ""
                        };
                        if (relation != "")
                        {
                            var right = s.Pop();
                            var left = s.Pop();
                            if (op == "cgt.un" && right is { Op: "number", Name: "0" } && left is { Type: not (Float or Double) } && (left.Op == "call" || left.Type is "System.Object" or "System.String"))
                                relation = "!=";
                            var condition = Test(relation, left, right, op.Contains(".un", StringComparison.Ordinal));
                            if (op[0] == 'c') Push(condition); else facts?.Branch(block, condition);
                            break;
                        }
                        if (i.Op.StackBehaviourPop != StackBehaviour.Pop0)
                            foreach (var _ in i.Op.StackBehaviourPop.ToString().Split('_')) s.Pop();
                        if (i.Op.StackBehaviourPush != StackBehaviour.Push0) Push(null);
                        if (op.StartsWith("st", StringComparison.Ordinal) || op is "initobj" or "cpobj" or "cpblk" or "initblk")
                            facts?.Barriers.Add(site);
                        break;
                }
            }
        }
        Flow flow = new(blocks, 0, Step);
        return replay || flow.Solve(initial) ? flow : null;
    }
}

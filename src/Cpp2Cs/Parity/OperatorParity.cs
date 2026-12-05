using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class OperatorParity
{
    public static Finding[] Compare(string key, PEReader pe, int token)
    {
        var reader = pe.GetMetadataReader();
        var root = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var owner = reader.GetMethodDefinition(root).GetDeclaringType();
        var names = new CallNames(reader);
        var methods = new Dictionary<MethodDefinitionHandle, CilBody>();
        foreach (var handle in reader.GetTypeDefinition(owner).GetMethods())
        {
            var method = reader.GetMethodDefinition(handle);
            if (reader.GetString(method.Name) is not ("op_Equality" or "op_Inequality") || method.RelativeVirtualAddress == 0) continue;
            var signature = method.DecodeSignature(names, default);
            if (signature.Header.IsInstance || signature.ReturnType != "System.Boolean" || !signature.ParameterTypes.SequenceEqual(new[] { names.Owner(owner), names.Owner(owner) })) continue;
            var body = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
            if (body.Regions.Length == 0) methods.Add(handle, body);
        }
        if (!methods.ContainsKey(root)) return [];
        const string code = "RECURSIVE_OPERATOR_CYCLE";
        foreach (var (left, right) in new[] { (0, 0), (1, 0), (0, 1), (1, 1), (1, 2) })
        {
            HashSet<(MethodDefinitionHandle, int, int)> active = [];
            bool cycle = false;
            int budget = 2048;
            Evaluate(root, left, right);
            if (cycle) return [new(code, "HIGH", null, "terminating reference comparison", $"cycle for reference pair ({left}, {right})", Reports.Fingerprint(new[] { key, code }), false)];

            int? Evaluate(MethodDefinitionHandle handle, int a, int b)
            {
                if (!active.Add((handle, a, b))) { cycle = true; return null; }
                try
                {
                    var instructions = methods[handle].Instructions;
                    Stack<int> stack = [];
                    for (int pc = 0; pc < instructions.Length && budget-- > 0; pc++)
                    {
                        var i = instructions[pc];
                        switch (i.Op.Name)
                        {
                            case "nop": break;
                            case "ldarg.0": stack.Push(a); break;
                            case "ldarg.1": stack.Push(b); break;
                            case "ldnull": case "ldc.i4.0": stack.Push(0); break;
                            case "ldc.i4.1": stack.Push(1); break;
                            case "dup" when stack.Count != 0: stack.Push(stack.Peek()); break;
                            case "pop" when stack.Count != 0: stack.Pop(); break;
                            case "cgt.un" when stack.Count >= 2 && stack.Peek() == 0: stack.Pop(); stack.Push(stack.Pop() == 0 ? 0 : 1); break;
                            case "call" when names.Method(i.Member) is "System.Private.CoreLib.dll!System.Object::ReferenceEquals(System.Object,System.Object)->System.Boolean" or "System.Runtime.dll!System.Object::ReferenceEquals(System.Object,System.Object)->System.Boolean" or "mscorlib.dll!System.Object::ReferenceEquals(System.Object,System.Object)->System.Boolean":
                            case "ceq":
                                if (stack.Count < 2) return null;
                                stack.Push(stack.Pop() == stack.Pop() ? 1 : 0); break;
                            case "call" when stack.Count >= 2 && i.Member.Kind == HandleKind.MethodDefinition && methods.ContainsKey((MethodDefinitionHandle)i.Member):
                                int y = stack.Pop();
                                if (Evaluate((MethodDefinitionHandle)i.Member, stack.Pop(), y) is not int value) return null;
                                stack.Push(value);
                                break;
                            case "beq": case "beq.s": case "bne.un": case "bne.un.s":
                                if (stack.Count < 2) return null;
                                if ((stack.Pop() == stack.Pop()) != (i.Op == OpCodes.Beq || i.Op == OpCodes.Beq_S)) break;
                                goto case "br";
                            case "brtrue": case "brtrue.s": case "brfalse": case "brfalse.s":
                                if (!stack.TryPop(out int condition)) return null;
                                if ((condition != 0) != (i.Op == OpCodes.Brtrue || i.Op == OpCodes.Brtrue_S)) break;
                                goto case "br";
                            case "br": case "br.s": pc = Array.FindIndex(instructions, op => op.Offset == i.Targets[0]) - 1; break;
                            case "ret" when stack.Count == 1: return stack.Pop();
                            default: return null;
                        }
                    }
                    return null;
                }
                finally { active.Remove((handle, a, b)); }
            }
        }
        return [];
    }
}

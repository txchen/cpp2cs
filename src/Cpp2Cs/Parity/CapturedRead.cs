using System.Reflection.Metadata;

namespace Cpp2Cs;

static class CapturedRead
{
    public static bool Matches(ExpandedBody[] bodies, FieldAccess read, MetadataReader reader,
        MethodDefinitionHandle method, IReadOnlySet<string> nativeCalls, MethodContract? native = null)
    {
        var root = bodies[0];
        if (!read.Receiver.StartsWith("arg", StringComparison.Ordinal) || !int.TryParse(read.Receiver.AsSpan(3), out int index) ||
            root.Decoded.Regions.Length != 0 || !root.Decoded.Locals.Any(IsDisplayClass)) return false;
        if (read.IsWrite && (native == null || !read.Field.StartsWith('<') ||
            !read.Field.EndsWith(">k__BackingField", StringComparison.Ordinal) || native.Fields.Count(f => f.IsWrite && f.Receiver == read.Receiver &&
                f.Field == read.Field && f.DeclaringType == read.DeclaringType) != 1 ||
            !native.Blocks.Any(b => b.Instructions.Any(i => i.IP == read.Site &&
                i is { Code: Iced.Intel.Code.Mov_rm64_imm32, Op0Kind: Iced.Intel.OpKind.Memory, Immediate32: 0 })))) return false;
        var names = new CallNames(reader);
        var signature = reader.GetMethodDefinition(method).DecodeSignature(names, default);
        if ((uint)index >= signature.ParameterTypes.Length || signature.ParameterTypes[index] != read.DeclaringType) return false;
        int argument = index + (signature.Header.IsInstance ? 1 : 0);
        var ops = root.Decoded.Instructions;
        if (root.Contract.Flow.Length == 0) return false;
        var targets = ops.SelectMany(i => i.Targets).ToHashSet();
        int firstLoop = ops.SelectMany(i => i.Targets.Where(t => t <= i.Offset)).DefaultIfEmpty(int.MaxValue).Min();
        for (int i = 2; i < ops.Length && root.Contract.Flow[0].Sites.Contains((ulong)ops[i].Offset); i++)
        {
            if (ops[i] is not { Op.Name: "stfld", Member.Kind: HandleKind.FieldDefinition } store ||
                Argument(ops[i - 1]) != argument || (ops[i - 2].LoadedLocal ?? ops[i - 2].AddressedLocal) is not int local ||
                (uint)local >= root.Decoded.Locals.Length || !IsDisplayClass(root.Decoded.Locals[local])) continue;
            var field = reader.GetFieldDefinition((FieldDefinitionHandle)store.Member);
            string type = names.Owner(field.GetDeclaringType());
            if (type != root.Decoded.Locals[local] || field.DecodeSignature(names, default) != read.DeclaringType) continue;
            var display = reader.GetTypeDefinition(field.GetDeclaringType());
            if (display.GetDeclaringType() != reader.GetMethodDefinition(method).GetDeclaringType() ||
                display.Attributes.HasFlag(System.Reflection.TypeAttributes.ExplicitLayout)) continue;
            bool valueType = names.Owner(display.BaseType) == "System.ValueType";
            if (valueType != (ops[i - 2].AddressedLocal != null)) continue;
            if (!valueType && (ops is not [{ Op.Name: "newobj" }, var save, ..] || save.StoredLocal != local ||
                Child(ops[0])?.Decoded.Instructions is not [{ Op.Name: "ldarg.0" }, { Op.Name: "call" } init, { Op.Name: "ret" }] ||
                names.Method(init.Member)?.EndsWith("!System.Object::.ctor()->System.Void", StringComparison.Ordinal) != true)) continue;
            if (Trace(local, valueType, i, type)) return true;
        }
        return false;

        ExpandedBody? Child(CilInstruction call) => bodies.FirstOrDefault(b => b.Path is [var edge] && edge.Offset == call.Offset);

        bool Reads(ExpandedBody body, CilInstruction op) => op.Op.Name == "ldfld" && body.Contract.Fields.Any(f =>
            f.Site == (ulong)op.Offset && !f.IsWrite && f.DeclaringType == read.DeclaringType && f.Field == read.Field && f.Type == read.Type);

        bool ReadOnlyHelper(ExpandedBody helper, int slot, EntityHandle capture, out bool matched)
        {
            matched = false;
            var code = helper.Decoded.Instructions;
            for (int k = 0; k < code.Length; k++)
            {
                if (code[k].Op.Name is "ldarga" or "ldarga.s" or "starg" or "starg.s") return false;
                if (Argument(code[k]) != slot) continue;
                if (k + 1 >= code.Length || code[k + 1].Op.Name != "ldfld") return false;
                if (k + 2 < code.Length && code[k + 1].Member == capture && Reads(helper, code[k + 2]) &&
                    !code.Any(b => b.Targets.Contains(code[k + 1].Offset) || b.Targets.Contains(code[k + 2].Offset))) matched = true;
            }
            return true;
        }

        bool Trace(int local, bool valueType, int store, string type)
        {
            // Until the read, every use must leave the captured reference intact.
            for (int j = valueType ? 0 : 2; j < ops.Length; j++)
            {
                var op = ops[j];
                if (op.StoredLocal == local || op.Op.Name is "starg" or "starg.s" or "ldarga" or "ldarga.s" ||
                    op.Offset >= firstLoop) return false;
                if (op.LoadedLocal != local && op.AddressedLocal != local) continue;
                if (j + 1 >= ops.Length || targets.Contains(ops[j + 1].Offset)) return false;
                var next = ops[j + 1];
                if (next.Op.Name == "ldfld")
                {
                    if (j < store || next.Member != ops[store].Member || j + 2 >= ops.Length || targets.Contains(ops[j + 2].Offset)) continue;
                    var use = ops[j + 2];
                    if (read.IsWrite)
                    {
                        if (use.Op.Name != "ldnull" || j + 3 >= ops.Length || targets.Contains(ops[j + 3].Offset) ||
                            ops[j + 3].Op.Name != "callvirt" || Child(ops[j + 3]) is not { Path: [var setterEdge] } setter ||
                            nativeCalls.Contains(ParentingCall.Normalize(setterEdge.Target)) ||
                            !setterEdge.Target.EndsWith($"!{read.DeclaringType}::set_{read.Field[1..^16]}({read.Type})->System.Void", StringComparison.Ordinal)) continue;
                        if (setter.Decoded.Instructions is [{ Op.Name: "ldarg.0" }, { Op.Name: "ldarg.1" }, { Op.Name: "stfld" }, { Op.Name: "ret" }] &&
                            setter.Contract.Fields is [{ IsWrite: true, Value: "null" } clear] &&
                            clear.DeclaringType == read.DeclaringType && clear.Field == read.Field && clear.Type == read.Type) return true;
                        continue;
                    }
                    if (Reads(root, use)) return true;
                    if (use.Op.Name is "call" or "callvirt" && Child(use) is { Path: [var edge] } getter &&
                        !nativeCalls.Contains(ParentingCall.Normalize(edge.Target)) &&
                        getter.Decoded.Instructions is [{ Op.Name: "ldarg.0" }, var load, { Op.Name: "ret" }] &&
                        reader.GetMethodDefinition(edge.Callee).DecodeSignature(names, default) is { Header.IsInstance: true, ParameterTypes.Length: 0 } &&
                        Reads(getter, load)) return true;
                    continue;
                }
                if (valueType && op.AddressedLocal == local && next.Op.Name == "call" && Child(next) is { Path: [var path] } helper)
                {
                    var sig = reader.GetMethodDefinition(path.Callee).DecodeSignature(names, default);
                    if (sig.ParameterTypes.LastOrDefault() != type + "&") return false;
                    int slot = sig.ParameterTypes.Length - (sig.Header.IsInstance ? 0 : 1);
                    if (!ReadOnlyHelper(helper, slot, ops[store].Member, out bool matched)) return false;
                    if (!read.IsWrite && matched && j > store && !nativeCalls.Contains(ParentingCall.Normalize(path.Target))) return true;
                    continue;
                }
                if (Argument(next) == null) return false;
                int end = j + 2;
                while (end < ops.Length && ops[end].Op.Name == "ldfld") end++;
                if (end >= ops.Length || ops[end] is not { Op.Name: "stfld", Member.Kind: HandleKind.FieldDefinition } ||
                    end != store && ops[end].Member == ops[store].Member ||
                    ops[(j + 1)..(end + 1)].Any(x => targets.Contains(x.Offset))) return false;
            }
            return false;
        }
    }

    static bool IsDisplayClass(string type) => type.Contains("+<>c__DisplayClass", StringComparison.Ordinal);

    static int? Argument(CilInstruction op) => op.Op.Name switch
    {
        "ldarg.0" => 0, "ldarg.1" => 1, "ldarg.2" => 2, "ldarg.3" => 3,
        "ldarg" or "ldarg.s" => (int)op.Bits,
        _ => null
    };
}

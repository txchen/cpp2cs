using System.Globalization;
using System.Text;
using Iced.Intel;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

sealed partial class Slice
{
    readonly Lazy<Dictionary<int, DefaultRow>> fieldDefaults = new(() => metadata.FieldDefaults.ToDictionary(d => d.Member));
    readonly Lazy<Dictionary<int, DefaultRow>> parameterDefaults = new(() => metadata.ParameterDefaults.ToDictionary(d => d.Member));
    ILookup<int, (int Owner, string Name)>? parents;

    public string View(ulong imageBase, string key, MethodContract[] family, bool compact, bool pseudo, bool context)
    {
        string body = pseudo ? PseudoView.Render(imageBase, key, family, compact) : Render(imageBase, key, family, compact);
        return context ? body + Context(family) : body;
    }

    static string Identifier(string name) => SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;

    static string TypeName(string type)
    {
        if (type.EndsWith('&')) return "ref " + TypeName(type[..^1]);
        if (type.EndsWith("[]", StringComparison.Ordinal)) return TypeName(type[..^2]) + "[]";
        int tick = type.IndexOf('`');
        while (tick >= 0)
        {
            int end = tick + 1;
            while (end < type.Length && char.IsAsciiDigit(type[end])) end++;
            type = type.Remove(tick, end - tick);
            tick = type.IndexOf('`');
        }
        return type switch
        {
            "System.Void" => "void", "System.Object" => "object", "System.Boolean" => "bool",
            "System.Byte" => "byte", "System.SByte" => "sbyte", "System.Int16" => "short", "System.UInt16" => "ushort",
            "System.Int32" => "int", "System.UInt32" => "uint", "System.Int64" => "long", "System.UInt64" => "ulong",
            "System.String" => "string", "System.Char" => "char", "System.Single" => "float", "System.Double" => "double",
            _ => type.Replace('+', '.')
        };
    }

    MethodSignature Signature(int index, int spec) => spec < 0 ? types.Signature(index) :
        types.Signature(index, reg.Specs[spec].ClassInst, reg.Specs[spec].MethodInst);

    string Declaration(int index, int spec = -1)
    {
        var method = metadata.Methods[index];
        var sig = Signature(index, spec);
        string Parameter(string type, int n)
        {
            int member = method.Parameters.Start + n;
            var parameter = metadata.Parameters[member];
            string mode = "";
            if (type.EndsWith('&'))
            {
                mode = (types.Attributes(parameter.Type) & 3) switch { 1 => "in ", 2 => "out ", _ => "ref " };
                type = type[..^1];
            }
            string result = mode + TypeName(type) + " " + Identifier(parameter.Name);
            if (parameterDefaults.Value.TryGetValue(member, out var row))
            {
                object? value = types.Default(row);
                string literal = value != null ? Declarations.Literal(value) : types.IsReference(parameter.Type) ? "null" : "default";
                if (value != null && EnumOwner(type) != null) literal = $"({TypeName(type)})({literal})";
                result += " = " + literal;
            }
            return result;
        }
        string name = sig.Name[(metadata.Images[metadata.TypeImages[method.Owner]].Name.Length + 1)..];
        int separator = name.IndexOf("::", StringComparison.Ordinal);
        string owner = TypeName(name[..separator]);
        string member = Identifier(name[(separator + 2)..]);
        string head = method.Name is ".ctor" or ".cctor" ? owner : $"{TypeName(sig.Result)} {owner}.{member}";
        return $"{Key(metadata, index)} {((method.Flags & 16) != 0 ? "static " : "")}{head}({string.Join(", ", sig.Parameters.Select(Parameter))})";
    }

    string Context(MethodContract[] family)
    {
        var output = new StringBuilder().AppendLine("context:");
        HashSet<int> declared = [];
        Dictionary<int, string> fields = [];
        int root = indices[family[0].Key];
        foreach (var body in family)
        {
            int m = indices[body.Key];
            declared.Add(m);
            output.AppendLine($"  {(m == root ? "target" : "child")} {Declaration(m, body.Specialization?.SpecIndex ?? -1)}");
            int owner = metadata.Methods[m].Owner;
            fields.TryAdd(owner, FieldGroup(owner, m == root));
        }
        var selected = metadata.Methods[root];
        if (selected.Name.StartsWith('<') || selected.Name == "MoveNext")
        {
            parents ??= generated.SelectMany(g => g.Select(child => (child, g.Key))).ToLookup(p => p.child, p => p.Key);
            foreach (var parent in parents[root])
            {
                var members = metadata.Types[parent.Owner].Methods;
                if (Enumerable.Range(Math.Max(0, members.Start), members.Count).Where(m => metadata.Methods[m].Name == parent.Name).Take(2).ToArray() is not [int owner]) continue;
                if (declared.Add(owner)) output.AppendLine("  owner " + Declaration(owner));
                foreach (int sibling in generated[parent])
                {
                    if (!declared.Add(sibling)) continue;
                    output.AppendLine("  sibling " + Declaration(sibling));
                    int type = metadata.Methods[sibling].Owner;
                    fields.TryAdd(type, FieldGroup(type, false));
                }
            }
        }
        var used = family.SelectMany(c => c.Fields).ToLookup(f => f.DeclaringType);
        foreach (var group in used)
            if (group.Key != null && owners.TryGetValue(group.Key, out int owner)) fields.TryAdd(owner, "foreign");
        foreach (var (owner, kind) in fields)
        {
            var type = metadata.Types[owner];
            string name = types.Name(owner);
            var references = used[name].ToLookup(f => f.Field, f => f.Type);
            bool scoped = kind == "foreign" || kind == "fields" && type.Fields.Count > 32;
            int omitted = 0;
            for (int n = 0; n < type.Fields.Count; n++)
            {
                int index = type.Fields.Start + n;
                var field = metadata.Fields[index];
                if (scoped && (!references.Contains(field.Name) || !references[field.Name].Contains(types.Type(field.Type))))
                {
                    omitted++;
                    continue;
                }
                bool constant = (types.Attributes(field.Type) & 0x40) != 0;
                bool shared = types.IsStaticField(field.Type);
                int offset = constant ? -1 : types.FieldOffset(owner, n);
                bool missing = offset < 0 || offset == 0 && (!shared && (type.Bits & 1) == 0 || type.Container >= 0);
                string location = constant ? "const" : missing ? "offset?" : $"+0x{offset:X}";
                string storage = shared && !constant ? "static " : "";
                output.AppendLine($"  {kind} {storage}{TypeName(types.Type(field.Type))} {name}.{field.Name} {location}");
            }
            if (omitted != 0 && kind != "foreign") output.AppendLine($"  {name}: {omitted} fields omitted");
        }
        foreach (var target in family.SelectMany(DirectTargets).Distinct())
            output.AppendLine("  callee " + Declaration(target.Method, target.Spec));
        foreach (string line in family.SelectMany(EnumLiterals).Distinct()) output.AppendLine("  " + line);
        return output.ToString();
    }

    IEnumerable<(int Method, int Spec)> DirectTargets(MethodContract body)
    {
        foreach (var call in body.Calls)
            if (call.DirectTarget is { } direct) yield return direct;
        if (body.HandlerTraces == null) yield break;
        var sites = body.TryBlocks.SelectMany(t => t.Handlers).SelectMany(h => h.Calls).Select(c => c.Site).ToHashSet();
        foreach (var op in body.HandlerTraces.Values.SelectMany(t => t.Instructions))
            if (sites.Contains(op.IP) && targets[op.NearBranchTarget].Take(2).ToArray() is [var resolved])
                yield return (resolved.Method, -1);
    }

    string FieldGroup(int owner, bool current)
    {
        string name = metadata.Types[owner].Name;
        if (name.Contains(">d__", StringComparison.Ordinal)) return "hoisted";
        if (name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal)) return "capture";
        return current ? "fields" : "foreign";
    }

    int? EnumOwner(string name) => owners.TryGetValue(name, out int t) && (metadata.Types[t].Bits & 2) != 0 ? t : null;

    IEnumerable<string> EnumLiterals(MethodContract body)
    {
        Dictionary<int, HashSet<string>> observed = [];
        void Observe(string? type, ulong bits, int width = 0)
        {
            if (type == null || EnumOwner(type) is not int owner || metadata.Types[owner].Element < 0) return;
            string storage = types.Type(metadata.Types[owner].Element);
            int size = RmwIntegerWidth(storage);
            if (width != 0 && width < size || Immediate(storage, bits, size) is not string value) return;
            if (width > size)
            {
                bool unsigned = storage is "System.Byte" or "System.UInt16" or "System.UInt32";
                string widened = $"System.{(unsigned ? "U" : "")}Int{width * 8}";
                if (Immediate(widened, bits, width) != value) return;
            }
            if (!observed.TryGetValue(owner, out var values)) observed.Add(owner, values = []);
            values.Add(value);
        }
        foreach (var result in body.Returns)
        {
            if (ulong.TryParse(result.Value, CultureInfo.InvariantCulture, out ulong bits)) Observe(result.Type, bits);
            else if (long.TryParse(result.Value, CultureInfo.InvariantCulture, out long signed)) Observe(result.Type, unchecked((ulong)signed));
        }
        foreach (var arg in body.Calls.SelectMany(c => c.Arguments))
            if (!arg.IsImplicit && arg.Value is { Kind: "integer" } value) Observe(arg.Type, value.Bits);
        foreach (var merge in body.TailMergeCallArgs)
        {
            var call = body.Calls.FirstOrDefault(c => c.Site == merge.Site);
            var formal = call?.Arguments.Where(a => !a.IsImplicit).ElementAtOrDefault(merge.ArgSlot);
            foreach (int value in merge.DistinctNativeImmediates) Observe(formal?.Type, unchecked((ulong)value), 4);
        }
        string? resultType = body.Returns.FirstOrDefault()?.Type;
        foreach (int value in body.TailMergeReturnValues) Observe(resultType, unchecked((ulong)value), 4);
        foreach (var choice in body.GuardReturnChoices)
        {
            Observe(resultType, unchecked((ulong)choice.TrueValue), 4);
            Observe(resultType, unchecked((ulong)choice.FalseValue), 4);
        }
        var fields = body.Fields.ToLookup(f => f.Site);
        int method = indices[body.Key];
        var parameters = metadata.Methods[method].Parameters;
        var closedSig = body.Specialization is { } spec ? Signature(method, spec.SpecIndex) : null;
        foreach (var block in body.Blocks)
        for (int n = 0; n < block.Instructions.Length; n++)
        {
            var op = block.Instructions[n];
            if (op.Mnemonic is not (Mnemonic.Cmp or Mnemonic.Test)) continue;
            var (left, right) = body.Comparisons?.GetValueOrDefault(op.IP) ?? default;
            int operand = left?.Kind == "integer" ? 1 : 0;
            var source = operand == 0 ? left : right;
            var other = operand == 0 ? right : left;
            ulong bits;
            if (op.Mnemonic == Mnemonic.Test && op.Op0Kind == OpKind.Register && op.Op0Register == op.Op1Register) bits = 0;
            else if (Amd64.TryGetImmediate(op, 1, out ulong immediate)) bits = immediate;
            else if (other?.Kind == "integer") bits = other.Bits;
            else continue;
            string? type = null;
            var register = op.GetOpRegister(operand);
            if (register is Register.AH or Register.BH or Register.CH or Register.DH) continue;
            if (op.GetOpKind(operand) == OpKind.Memory) type = fields[op.IP].FirstOrDefault()?.Type;
            else if (source is { Kind: "parameter" } && source.Text.StartsWith("arg", StringComparison.Ordinal) && int.TryParse(source.Text.AsSpan(3), out int p) && (uint)p < parameters.Count)
                type = closedSig?.Parameters[p] ?? types.Type(metadata.Parameters[parameters.Start + p].Type);
            else if (source is { Kind: "native result" } && source.Origin.StartsWith("result:", StringComparison.Ordinal) && ulong.TryParse(source.Origin.AsSpan(7), NumberStyles.HexNumber, null, out ulong site))
                type = body.Calls.FirstOrDefault(c => c.Site == site)?.Result?.Type;
            else if (n > 0 && block.Instructions[n - 1] is { Mnemonic: Mnemonic.Mov or Mnemonic.Movzx or Mnemonic.Movsx, Op1Kind: OpKind.Memory } load && load.Op0Register == register)
                type = fields[load.IP].FirstOrDefault()?.Type;
            Observe(type, bits, op.GetOpKind(operand) == OpKind.Memory ? op.MemorySize.GetSize() : register.GetSize());
        }
        foreach (var (owner, values) in observed)
        {
            var members = metadata.Types[owner].Fields;
            for (int n = 0; n < members.Count; n++)
            {
                int index = members.Start + n;
                var field = metadata.Fields[index];
                if ((types.Attributes(field.Type) & 0x40) == 0 || !fieldDefaults.Value.TryGetValue(index, out var row)) continue;
                string? number = Convert.ToString(types.Default(row), CultureInfo.InvariantCulture);
                if (number != null && values.Contains(number)) yield return $"enum {number} = {types.Name(owner)}.{field.Name}";
            }
        }
    }
}

using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

record CilFamily(string Owner, MethodContract[] Bodies, GeneratedBody[] Generated)
{
    public ILookup<string, (string Key, CallSite Site)> Calls => Bodies.SelectMany(b => b.Calls.Select(c => (b.Key, Site: c))).Where(p => p.Site.Candidates.Length == 1).ToLookup(p => p.Site.Candidates[0]);
    public ILookup<string, (string Key, FieldAccess Site)> Fields => Bodies.SelectMany(b => b.Fields.Select(f => (b.Key, Site: f))).ToLookup(p => p.Site.DeclaringType + "::" + p.Site.Field);
    public ILookup<string, (string Key, LiteralUse Site)> Literals => Bodies.SelectMany(b => b.Literals.Select(v => (b.Key, Site: v))).ToLookup(p => p.Site.Text);
}

static class CilFamilies
{
    public static string OwnerKey(MetadataReader reader, MethodDefinitionHandle handle)
    {
        var names = new CallNames(reader);
        return $"{names.Method(handle)} {Modes(reader, handle)}";
    }

    internal const string NoModes = "arity 0 modes ";

    internal static string Modes(MetadataReader reader, MethodDefinitionHandle handle)
    {
        var method = reader.GetMethodDefinition(handle);
        var modes = method.GetParameters().Select(reader.GetParameter).Where(p => (p.Attributes & (System.Reflection.ParameterAttributes.In | System.Reflection.ParameterAttributes.Out)) != 0).Select(p => $"{p.SequenceNumber}:{(int)(p.Attributes & (System.Reflection.ParameterAttributes.In | System.Reflection.ParameterAttributes.Out))}");
        return $"arity {method.GetGenericParameters().Count} modes {string.Join(',', modes)}";
    }

    public static CilFamily[] Read(PEReader pe, IReadOnlySet<string>? selected = null, Func<string, int?>? slot = null)
    {
        var metadata = pe.GetMetadataReader();
        var names = new CallNames(metadata);
        var methods = metadata.MethodDefinitions.ToDictionary(h => h, h => metadata.GetMethodDefinition(h));
        var owners = methods.ToLookup(p => (p.Value.GetDeclaringType(), metadata.GetString(p.Value.Name)), p => p.Key);
        List<(string Owner, MethodContract Contract, GeneratedBody? Generated)> bodies = [];
        foreach (var (handle, method) in methods)
        {
            var type = method.GetDeclaringType();
            var declaration = metadata.GetTypeDefinition(type);
            string typeName = metadata.GetString(declaration.Name);
            string name = metadata.GetString(method.Name);
            string pattern = name == "MoveNext" ? typeName : name;
            string? kind = name == "MoveNext" && GeneratedAliases.TryParseStateMachineTypeName(names.Owner(type), out _, out _, out _) ? "state" : name.Contains(">b__", StringComparison.Ordinal) ? "lambda" : name.Contains(">g__", StringComparison.Ordinal) ? "local" : null;
            string owner = OwnerKey(metadata, handle);
            if (kind != null && pattern.StartsWith('<') && pattern.IndexOf('>') is > 1 and var end)
            {
                var parent = kind == "state" || typeName.StartsWith("<>c", StringComparison.Ordinal) ? declaration.GetDeclaringType() : type;
                var matches = owners[(parent, pattern[1..end].TrimStart('<'))].ToArray();
                if (matches.Length > 1)
                {
                    matches = matches.Where(h =>
                    {
                        var parentMethod = methods[h];
                        if (kind == "state")
                        {
                            foreach (var attributeHandle in parentMethod.GetCustomAttributes())
                            {
                                var attribute = metadata.GetCustomAttribute(attributeHandle);
                                string? constructor = names.Method(attribute.Constructor);
                                if (constructor == null || !(constructor.Contains("!System.Runtime.CompilerServices.AsyncStateMachineAttribute::") || constructor.Contains("!System.Runtime.CompilerServices.IteratorStateMachineAttribute::") || constructor.Contains("!System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute::"))) continue;
                                var blob = metadata.GetBlobReader(attribute.Value);
                                if (blob.ReadUInt16() == 1 && blob.ReadSerializedString()?.Split(',')[0] == names.Owner(type)) return true;
                            }
                        }
                        return parentMethod.RelativeVirtualAddress != 0 && CilBody.Read(pe.GetMethodBody(parentMethod.RelativeVirtualAddress), metadata).Instructions.Any(i => i.Member == handle && i.Op.Name is "ldftn" or "ldvirtftn" or "call");
                    }).ToArray();
                }
                if (matches.Length == 1) owner = OwnerKey(metadata, matches[0]);
                else kind = null;
            }
            if (selected != null && !selected.Contains(owner)) continue;
            var contract = CilContract.Read(pe, handle, kind == null ? null : owner, slot: slot);
            GeneratedBody? generated = null;
            if (kind != null)
            {
                var signature = method.DecodeSignature(names, default);
                generated = Describe(contract, owner, kind, name, signature.ParameterTypes.Length) with { Modes = Modes(metadata, handle) };
            }
            bodies.Add((owner, contract, generated));
        }
        return bodies.GroupBy(b => b.Owner).Select(g => new CilFamily(g.Key, [.. g.Select(b => b.Contract)], [.. g.Select(b => b.Generated).OfType<GeneratedBody>()])).ToArray();
    }

    public static GeneratedBody Describe(MethodContract contract, string owner, string kind, string name, int parameterCount)
    {
        HashSet<string> callees = [], witnesses = [];
        foreach (string callee in contract.Calls.Where(c => c.Candidates.Length == 1).Select(c => CallSite.Signature(c.Candidates[0])))
        {
            if (!callee.Contains("::") || !callee.Contains('(')) continue;
            int pos = callee.IndexOf("::", StringComparison.Ordinal) + 2;
            string member = callee[pos..callee.IndexOf('(', pos)];
            if (member.StartsWith("get_", StringComparison.Ordinal) || member.StartsWith("set_", StringComparison.Ordinal)) witnesses.Add("property:" + callee[(callee.IndexOf('!') + 1)..pos] + member[4..]);
            else if (!member.StartsWith('<') && !callee.Contains("+<", StringComparison.Ordinal)) callees.Add(callee);
        }
        List<CapturedField> captures = [];
        foreach (var field in contract.Fields)
            if (field.Field.StartsWith('<') && field.Field.EndsWith(">k__BackingField", StringComparison.Ordinal)) witnesses.Add("property:" + field.DeclaringType + "::" + field.Field[1..^16]);
            else if (field.DeclaringType is string display && display.Contains("+<>c__DisplayClass", StringComparison.Ordinal) && !field.Field.Contains('<'))
                captures.Add(new(System.Text.RegularExpressions.Regex.Replace(display, @"<>c__DisplayClass\d+(?:_\d+)?", "<>c__DisplayClass"), display, field.Field));
            else if (!field.Field.Contains('<')) witnesses.Add("field:" + field.Field);
        foreach (var arg in contract.Calls.Where(c => c.Candidates is [var name] && !name.Contains("!System.Console::") && !name.Contains("!System.Diagnostics.Debug::") && !name.Contains("!UnityEngine.Debug::")).SelectMany(c => c.Arguments))
        {
            if (arg.Type == "System.String" && arg.Value is { Kind: "string" or "usage" } s) witnesses.Add("string:" + s.Text);
            if (arg.Value is { Kind: "scalar" } f && double.TryParse(f.Text.TrimEnd('f', 'd'), CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) && Math.Abs(value) != 1 && value != 0) witnesses.Add("float:" + value.ToString("F4", CultureInfo.InvariantCulture));
        }
        foreach (var literal in contract.Literals)
            if (literal.Width is 4 or 8 && literal.Text.EndsWith(literal.Width == 4 ? 'f' : 'd') && double.TryParse(literal.Text[..^1], CultureInfo.InvariantCulture, out double scalar) && double.IsFinite(scalar) && Math.Abs(scalar) != 1 && scalar != 0) witnesses.Add("float:" + scalar.ToString("F4", CultureInfo.InvariantCulture));
        foreach (var text in contract.Returns.Where(r => r.Type == "System.String").Select(r => r.Value).Concat(contract.Fields.Where(f => f.Type == "System.String").Select(f => f.Value)))
            if (text != null && contract.Usages.Any(u => u.Usage.Kind == 5 && u.Usage.Value == text)) witnesses.Add("string:" + text);
        witnesses.Add("parameters:" + parameterCount);
        if (kind == "local") witnesses.Add("local:" + name.Split(">g__")[1].Split('|')[0]);
        string signature = System.Text.RegularExpressions.Regex.Replace(contract.Signature[contract.Signature.IndexOf('(')..], @"(<>c__DisplayClass|>d__)\d+(?:_\d+)?", "$1");
        if (kind == "state" && GeneratedAliases.TryParseStateMachineTypeName(contract.Identity.DeclaringType, out var enclosing, out var prefix, out var arity))
            signature = enclosing + "+" + prefix + arity + "::MoveNext" + signature;
        return new(contract.Key, owner, kind, signature, callees, witnesses) { Captures = [.. captures.Distinct()] };
    }

    static string? Literal(BoundArgument? argument) => argument?.Value switch
    {
        { Kind: "usage" or "string" } v when argument.Type == "System.String" => "string:" + v.Text,
        { Kind: "scalar" } v when argument.Type is "System.Double" or "System.Single" => "scalar:" + v.Text.TrimEnd('d', 'f'),
        { Kind: "integer" } v when argument.Type == "System.Int32" => "integer:" + unchecked((int)v.Bits).ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    public static IEnumerable<(string Callee, int Slot, string? Code, string Expected, string Actual)> LiteralBagDifferences(IEnumerable<MethodContract> originals, IEnumerable<MethodContract> candidates)
    {
        var before = originals.SelectMany(b => b.Calls).ToArray();
        var after = candidates.SelectMany(b => b.Calls).ToArray();
        if (before.Concat(after).Any(c => c.Candidates.Length != 1)) yield break;
        static ILookup<string, CallSite> Calls(CallSite[] sites) => sites.ToLookup(c => CallSite.Signature(c.Candidates[0]));
        var right = Calls(after);
        foreach (var group in Calls(before))
        {
            var peers = right[group.Key].ToArray();
            if (group.Count() != peers.Length) continue;
            static BoundArgument[] Formals(CallSite c) => c.Arguments.Where(a => a.Role != "result").ToArray();
            var formals = Formals(group.First());
            if (group.Concat(peers).Any(c => !Formals(c).Select(a => a.Role == "receiver" ? "this" : a.Type).SequenceEqual(formals.Select(a => a.Role == "receiver" ? "this" : a.Type)))) continue;
            for (int slot = 0; slot < formals.Length; slot++)
            {
                string?[] Bag(IEnumerable<CallSite> sites) => sites.Select(c => Literal(Formals(c)[slot])).Order(StringComparer.Ordinal).ToArray();
                var leftBag = Bag(group); var rightBag = Bag(peers);
                if (leftBag.Contains(null) || rightBag.Contains(null) || leftBag.SequenceEqual(rightBag)) continue;
                string? code = formals[slot].Type switch { "System.String" => "CALL_STRING_ARG_MISMATCH", "System.Int32" => null, _ => "CALL_FLOAT_ARG_MISMATCH" };
                if (formals[slot].Type == "System.Int32")
                {
                    var missing = leftBag.GroupBy(v => v).Where(g => g.Count() > rightBag.Count(v => v == g.Key)).Select(g => int.Parse(g.Key![8..], CultureInfo.InvariantCulture)).ToArray();
                    if (missing.Any(v => v is >= 0 and <= 99)) code = "CALL_SMALL_INT_ARG_MISMATCH";
                    else if (missing.Any(v => v is >= 100 and <= 0x0fffffff)) code = "CALL_INT_ID_MISSING";
                }
                yield return (group.Key, slot, code, System.Text.Json.JsonSerializer.Serialize(leftBag), System.Text.Json.JsonSerializer.Serialize(rightBag));
            }
        }
    }
}

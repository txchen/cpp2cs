using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class FieldParity
{
    internal static Dictionary<string, string> BackingFields(PEReader pe, TypeDefinitionHandle owner, bool includeInternal = false)
    {
        var reader = pe.GetMetadataReader();
        var type = reader.GetTypeDefinition(owner);
        var names = new CallNames(reader);
        var fields = type.GetFields().ToDictionary(h => reader.GetString(reader.GetFieldDefinition(h).Name));
        FieldDefinitionHandle Accessor(MethodDefinitionHandle handle, bool setter)
        {
            if (handle.IsNil) return default;
            var method = reader.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0 || method.GetDeclaringType() != owner) return default;
            var body = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
            if (body.Regions.Length != 0) return default;
            var ops = body.Instructions.Where(i => i.Op.Name != "nop").ToArray();
            var member = (setter, ops) switch
            {
                (false, [{ Op.Name: "ldarg.0" }, { Op.Name: "ldfld" } load, { Op.Name: "ret" }]) => load.Member,
                (false, [{ Op.Name: "ldsfld" } load, { Op.Name: "ret" }]) => load.Member,
                (true, [{ Op.Name: "ldarg.0" }, { Op.Name: "ldarg.1" }, { Op.Name: "stfld" } store, { Op.Name: "ret" }]) => store.Member,
                (true, [{ Op.Name: "ldarg.0" }, { Op.Name: "stsfld" } store, { Op.Name: "ret" }]) => store.Member,
                _ => default
            };
            if (member.Kind == HandleKind.MemberReference)
            {
                var reference = reader.GetMemberReference((MemberReferenceHandle)member);
                if (names.TypeInstance(reference.Parent).Type != owner ||
                    !fields.TryGetValue(reader.GetString(reference.Name), out var definition)) return default;
                member = definition;
            }
            if (member.Kind != HandleKind.FieldDefinition) return default;
            var field = reader.GetFieldDefinition((FieldDefinitionHandle)member);
            var visibility = field.Attributes & FieldAttributes.FieldAccessMask;
            return field.GetDeclaringType() == owner && (visibility == FieldAttributes.Private || includeInternal && visibility == FieldAttributes.Assembly)
                ? (FieldDefinitionHandle)member : default;
        }

        Dictionary<string, string> aliases = [];
        foreach (var handle in type.GetProperties())
        {
            var property = reader.GetPropertyDefinition(handle);
            if (property.DecodeSignature(names, default).ParameterTypes.Length != 0) continue;
            string before = $"<{reader.GetString(property.Name)}>k__BackingField";
            if (fields.ContainsKey(before)) continue;
            var access = property.GetAccessors();
            var field = Accessor(access.Getter, false);
            if (field.IsNil || !access.Setter.IsNil && Accessor(access.Setter, true) != field) continue;
            if (includeInternal && access.Setter.IsNil &&
                (reader.GetFieldDefinition(field).Attributes & FieldAttributes.FieldAccessMask) == FieldAttributes.Assembly) continue;
            aliases[before] = reader.GetString(reader.GetFieldDefinition(field).Name);
        }
        var shared = aliases.Values.CountBy(name => name).Where(p => p.Value > 1).Select(p => p.Key).ToHashSet();
        return shared.Count == 0 ? aliases : aliases.Where(p => !shared.Contains(p.Value)).ToDictionary();
    }

    public static Finding? MissingSetterStore(string key, ulong rva, PEReader expected, int expectedToken, PEReader candidate, int candidateToken)
    {
        string? Store(PEReader pe, int token)
        {
            var reader = pe.GetMetadataReader();
            var method = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(token & 0xffffff));
            if (method.RelativeVirtualAddress == 0) return null;
            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            if (body.ExceptionRegions.Length != 0) return null;
            var ops = CilBody.Read(body, reader).Instructions.Where(i => i.Op.Name != "nop").ToArray();
            if (ops is [{ Op.Name: "ret" }]) return "absent";
            return ops is [{ Op.Name: "ldarg.0" }, { Op.Name: "ldarg.1" }, { Op.Name: "stfld" } store, { Op.Name: "ret" }] ? new CallNames(reader).Field(store.Member) : null;
        }
        if (Store(expected, expectedToken) is not string before || before == "absent" || Store(candidate, candidateToken) is not string after || before == after) return null;
        var metadata = candidate.GetMetadataReader();
        var owner = metadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(candidateToken & 0xffffff)).GetDeclaringType();
        var names = new CallNames(metadata);
        if (!metadata.GetTypeDefinition(owner).GetFields().Any(h => names.Field(h) == before)) return null;
        return new("FIELD_MISSING", "HIGH", $"0x{rva:X8}", before, after, Reports.Fingerprint(new[] { key, "FIELD_MISSING", before, after }), false);
    }

    public static Finding[] Compare(MethodContract contract, ulong imageBase, PEReader pe, int token, IReadOnlyDictionary<(string Type, string Field), string>? captureTypes = null, Func<string, MethodContract?>? resolveOriginal = null, IAbiLowering? abi = null)
    {
        if (!contract.CompleteExtent) return [];
        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var reader = pe.GetMetadataReader();
        var method = reader.GetMethodDefinition(handle);
        var names = new CallNames(reader);
        string owner = names.Owner(method.GetDeclaringType());
        if (owner != contract.Identity.DeclaringType && owner == RewrittenMembers.EncodedOwner(contract.Identity.DeclaringType))
        {
            var fields = reader.GetTypeDefinition(method.GetDeclaringType()).GetFields().Select(h => reader.GetString(reader.GetFieldDefinition(h).Name)).ToHashSet();
            FieldAccess AlignCapture(FieldAccess field)
            {
                string name = Declarations.Identifier(field.Field);
                if (field.DeclaringType == contract.Identity.DeclaringType && !fields.Contains(field.Field) && fields.Contains(name))
                    field = field with { Field = name };
                if (!field.Receiver.StartsWith("this.", StringComparison.Ordinal)) return field;
                string[] path = field.Receiver.Split('.');
                string encoded = Declarations.Identifier(path[1]);
                if (fields.Contains(path[1]) || !fields.Contains(encoded)) return field;
                path[1] = encoded;
                return field with { Receiver = string.Join('.', path) };
            }
            contract = contract with { Fields = [.. contract.Fields.Select(AlignCapture)] };
        }
        var backing = contract.Fields.Where(f => f.Field.EndsWith(">k__BackingField", StringComparison.Ordinal)).ToArray();
        Dictionary<string, FieldAccess> parents = [];
        if (backing.Length != 0)
        {
            Dictionary<string, Dictionary<string, string>> aliases = [];
            FieldAccess Resolve(FieldAccess field)
            {
                if (field.DeclaringType is not string type || !field.Field.EndsWith(">k__BackingField", StringComparison.Ordinal)) return field;
                if (!aliases.TryGetValue(type, out var fields))
                {
                    var definition = type == contract.Identity.DeclaringType ? method.GetDeclaringType() :
                        reader.TypeDefinitions.FirstOrDefault(h => names.Owner(h) == type);
                    aliases[type] = fields = definition.IsNil ? [] : BackingFields(pe, definition);
                }
                return fields.TryGetValue(field.Field, out var name) ? field with { Field = name } : field;
            }
            foreach (var group in backing.Where(f => !f.IsWrite).GroupBy(f => f.Receiver + "." + f.Field))
            {
                var first = group.First();
                var alias = Resolve(first);
                if (alias.Field != first.Field && group.All(f => f.DeclaringType == first.DeclaringType && f.Type == first.Type))
                    parents.Add(group.Key, alias);
            }
            contract = contract with { Fields = [.. contract.Fields.Select(Resolve)] };
        }
        bool RootAccessor(FieldAccess access, ExpandedBody root)
        {
            if (access.Receiver != "this" || access.DeclaringType != owner ||
                !access.Field.StartsWith('<') || !access.Field.EndsWith(">k__BackingField", StringComparison.Ordinal) ||
                root.Contract.Fields is not [var actual] || actual.Type != access.Type || actual.Receiver != "this" ||
                actual.DeclaringType != owner || actual.Access != access.Access) return false;
            string name = access.Field[1..^16];
            var type = method.GetDeclaringType();
            return reader.GetTypeDefinition(type).GetProperties().Any(h =>
            {
                var property = reader.GetPropertyDefinition(h);
                if (!reader.StringComparer.Equals(property.Name, name)) return false;
                var pair = property.GetAccessors();
                return (access.IsWrite ? pair.Setter : pair.Getter) == handle &&
                    BackingFields(pe, type, includeInternal: true).GetValueOrDefault(access.Field) == actual.Field;
            });
        }
        bool BackingWrite(FieldAccess field) => backing.Length != 0 && backing.Any(f => f.Site == field.Site && f.IsWrite);
        var sig = method.DecodeSignature(names, default);
        bool constructor = reader.StringComparer.Equals(method.Name, ".ctor") || reader.StringComparer.Equals(method.Name, ".cctor");
        bool lifecycle = sig.Header.IsInstance && sig.ReturnType == "System.Void" && sig.ParameterTypes.Length == 0 && reader.GetString(method.Name) is "Awake" or "Start" or "OnEnable" or "OnDisable" or "OnDestroy";
        IEnumerable<FieldAccess> CandidateFields()
        {
            foreach (var f in contract.Fields)
            {
                if (f.Receiver == "static" && f.DeclaringType?.EndsWith("+<>c", StringComparison.Ordinal) == true &&
                    f.Field.StartsWith("<>9__", StringComparison.Ordinal) && f.Field.Length > 5 && char.IsAsciiDigit(f.Field[5]) &&
                    f.Field.AsSpan(5).IndexOfAnyExcept("0123456789_") < 0) continue;
                if (f.DeclaringType?.Contains("+<>c__DisplayClass", StringComparison.Ordinal) == true)
                {
                    if (captureTypes != null && captureTypes.TryGetValue((f.DeclaringType, f.Field), out var type)) yield return f with { DeclaringType = type };
                }
                else yield return f.DeclaringType == contract.Identity.DeclaringType ? f with { DeclaringType = owner } : f;
            }
        }
        if (contract.OpaqueHandler)
            return method.RelativeVirtualAddress == 0 ? [] : CompareOpaqueReads(contract, imageBase, pe, handle, reader, names, lifecycle, CandidateFields(), resolveOriginal);
        var reads = CandidateFields().Where(f => f.Access == Iced.Intel.OpAccess.Read && f.DeclaringType != null && (f.Receiver is "this" or "static" || f.Receiver.StartsWith("arg", StringComparison.Ordinal) ||
            f.Receiver.StartsWith("this.", StringComparison.Ordinal) || f.Receiver.StartsWith("static.", StringComparison.Ordinal))).DistinctBy(f => (f.Field, f.DeclaringType, f.Receiver)).ToArray();
        bool ForeignWrite(FieldAccess field)
        {
            if (field.DeclaringType == null || field.DeclaringType.StartsWith("System.", StringComparison.Ordinal) ||
                field.DeclaringType.StartsWith("UnityEngine.", StringComparison.Ordinal)) return false;
            bool SameBlock(ulong site) => site < field.Site && contract.Blocks.Any(b =>
                b.Instructions.Any(i => i.IP == site) && b.Instructions.Any(i => i.IP == field.Site));
            return contract.Calls.Any(c => field.Receiver == $"result:{c.Site:X}" && c.Candidates.Length == 1 &&
                c.Result?.Type == field.DeclaringType && SameBlock(c.Site)) ||
                contract.Fields.Any(f => !f.IsWrite && f.Type == field.DeclaringType &&
                    field.Receiver == f.Receiver + "." + f.Field && SameBlock(f.Site));
        }
        var declaredFields = constructor ? reader.GetTypeDefinition(method.GetDeclaringType()).GetFields()
            .Select(h => reader.GetString(reader.GetFieldDefinition(h).Name)).ToHashSet(StringComparer.Ordinal) : [];
        var defaults = constructor ? CandidateFields().Where(f => f.DeclaringType == owner && declaredFields.Contains(f.Field) &&
            f.Receiver == (reader.StringComparer.Equals(method.Name, ".cctor") ? "static" : "this") &&
            f.Access == Iced.Intel.OpAccess.Write && NonDefault(f)).DistinctBy(f => f.Field).ToArray() : [];
        var writes = constructor ? [] : CandidateFields()
            .Where(f => f.IsWrite && f.DeclaringType != null &&
                (f.Receiver is "this" or "static" || f.Receiver.StartsWith("this.", StringComparison.Ordinal) || f.Receiver.StartsWith("arg", StringComparison.Ordinal) || ForeignWrite(f)) &&
                (!IsCompilerGeneratedField(f.DeclaringType, f.Field) || f.Field.EndsWith(">k__BackingField", StringComparison.Ordinal)))
            .GroupBy(f => (f.Field, f.DeclaringType, Receiver: BackingWrite(f) || f.Receiver == "static" ? f.Receiver : "instance"))
            .Select(g => g.OrderByDescending(f => f.Access == Iced.Intel.OpAccess.ReadWrite || f.Coalesced).ThenBy(f => f.Site).First())
            .ToArray();
        var rmwWrites = CandidateFields()
            .Where(f => f.RmwOp != null && f.DeclaringType != null &&
                (f.Receiver is "this" or "static" || f.Receiver.StartsWith("this.", StringComparison.Ordinal) || f.Receiver.StartsWith("arg", StringComparison.Ordinal)) &&
                !IsCompilerGeneratedField(f.DeclaringType, f.Field))
            .GroupBy(f => (f.Field, DeclaringType: f.DeclaringType!, f.Receiver))
            .Select(g => (Key: g.Key, Directions: g.Select(f => f.RmwOp!).Distinct(StringComparer.Ordinal).ToArray(), Sample: g.OrderBy(f => f.Site).First()))
            .Where(g => g.Directions.Length == 1)
            .ToArray();
        List<Finding> findings = [];
        if ((defaults.Length != 0 || reads.Length != 0 || writes.Length != 0 || rmwWrites.Length != 0) && method.RelativeVirtualAddress != 0)
        {
            var nativeCalls = contract.Calls.SelectMany(c => c.Candidates).Select(s => ParentingCall.Normalize(CallSite.Signature(s))).ToHashSet(StringComparer.Ordinal);
            var expanded = CilClosure.Read(pe, handle, nativeCalls).ToArray();
            bool complete = expanded.All(b => b.Contract.CompleteExtent);
            if (!complete && expanded.FirstOrDefault()?.Contract is { CompleteExtent: true } root)
            {
                // A separately matched call cannot account for an additional store in its caller.
                var matched = CilClosure.MatchedSites(contract, root, exactReceiver: true);
                var inline = expanded.Where(b => b.Path.Length == 0 || !matched.Contains((ulong)b.Path[0].Offset)).ToArray();
                var edges = inline.Where(b => b.Path.Length != 0).Select(b => (b.Path[^1].Caller, (ulong)b.Path[^1].Offset)).ToHashSet();
                foreach (var write in writes.Where(w => w.Value != null && w.Access == Iced.Intel.OpAccess.Write &&
                    (w.Receiver == "this" && w.DeclaringType != owner || w.Receiver.StartsWith("arg", StringComparison.Ordinal) && !w.Receiver.Contains('.'))))
                {
                    bool OnReceiver(CallSite c) => c.Arguments.Any(a => a.Value?.Origin == write.Receiver);
                    if (!root.Calls.Any(c => matched.Contains(c.Site) && OnReceiver(c) && c.Candidates is [var target] &&
                        contract.Calls.Any(n => OnReceiver(n) && n.Candidates is [var name] && CallSite.Signature(name) == target))) continue;
                    bool UncheckedCall(ExpandedBody body, CallSite call)
                    {
                        if (call.Candidates.Length != 1) return true;
                        if (edges.Contains((body.Contract, call.Site))) return false;
                        if (body.Path.Length != 0) return true;
                        return !matched.Contains(call.Site) &&
                            (OnReceiver(call) || call.Arguments.Any(a => a.Value?.Origin is null or "" or "?"));
                    }
                    if (inline.Any(b => !b.Contract.CompleteExtent || b.Contract.Calls.Any(c => UncheckedCall(b, c)))) continue;
                    if (CilClosure.ExplainsWrite(inline, write) || Setter(inline, write)) continue;
                    string expected = $"{write.Receiver}: {write.DeclaringType}::{write.Field} = {write.Value}";
                    findings.Add(new("FIELD_WRITE_MISSING", "HIGH", $"0x{write.Site - imageBase:X8}", expected, "absent",
                        Reports.Fingerprint(new[] { contract.Key, "FIELD_WRITE_MISSING", expected }), false));
                }
            }
            if (complete)
            {
                var forwarded = expanded is [var wrapper] ? CilClosure.FieldHelpers(pe, handle, wrapper, nativeCalls) : [];
                bool Forwarded(FieldAccess field) => forwarded.Any(b => b.Contract.Fields.Any(f =>
                    f.Receiver == field.Receiver && f.DeclaringType == field.DeclaringType &&
                    f.Field == field.Field && f.Type == field.Type && f.Access == field.Access));
                foreach (var read in reads.Where(r => !CilClosure.ExplainsRead(expanded, r) && !Forwarded(r) && !ExplainedByStringLengthCall(expanded, r) &&
                    !ExplainedByConstant(expanded, r) && !ExplainedByEngineGetter(expanded, r, resolveOriginal) && !ExplainedByGetterChain(expanded, r, parents, reads, nativeCalls) &&
                    !InternalPropertyRead(pe, expanded, r) && !RootAccessor(r, expanded[0]) &&
                    (abi is not Win64 || !sig.Header.IsInstance || !StoredReceiver.Matches(contract, expanded[0], r, sig.ParameterTypes)) &&
                    (abi is not Win64 || !RedundantGuard.Matches(contract, r)) &&
                    !EncodedSingleton(expanded[0], r, reader, method.GetDeclaringType(), owner) &&
                    !CapturedRead.Matches(expanded, r, reader, handle, nativeCalls)))
                {
                    string expected = $"{read.Receiver}: {read.DeclaringType}::{read.Field}";
                    string? chain = MissingStringChain(contract, expanded[0].Contract, read);
                    if (chain != null) expected += $" in {chain}";
                    findings.Add(new("FIELD_MISSING", chain != null || reads.Length > 1 || lifecycle || pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader().Length <= 20 || contract.FieldTests.Any(t => t.Read == read.Site) ? "HIGH" : "MEDIUM", $"0x{read.Site - imageBase:X8}", expected, "absent", Reports.Fingerprint(new[] { contract.Key, "FIELD_MISSING", expected }), false));
                }
                foreach (var field in defaults)
                {
                    if (expanded.Any(b => b.Contract.Fields.Any(f => f.IsWrite && f.Field == field.Field && f.DeclaringType == owner &&
                        f.Receiver == field.Receiver && f.Value != "null")) || !BackingWrite(field) && Setter(expanded, field)) continue;
                    if (expanded.Any(b => b.Contract.Calls.Any(c => c.Candidates is [var target] &&
                        target.Contains($"!{owner}::.ctor(", StringComparison.Ordinal) && c.Arguments.Any(a => a.Value?.Origin == "this") &&
                        !expanded.Any(child => child.Path.Length > 0 && child.Path[^1].Caller == b.Contract && child.Path[^1].Offset == (int)c.Site)))) continue;
                    findings.Add(MissingInitializer(contract, field, imageBase));
                }
                bool MatchesEnumFormatting(FieldAccess write)
                {
                    var stores = CandidateFields().Where(f => f.IsWrite && f.Field == write.Field && f.DeclaringType == write.DeclaringType).ToArray();
                    if (stores.Any(f => !f.EnumStringCopyBack || f.Receiver != write.Receiver || f.Type != write.Type)) return false;
                    var body = expanded[0];
                    if (body.Decoded.Instructions is [{ Op.Name: "ldarg.0" }, { Op.Name: "ldarg.1" },
                            { Op.Name: "call" } call, { Op.Name: "ret" }] &&
                        sig.Header.IsInstance && sig.ParameterTypes.Length == 1 && write.Receiver == "this" &&
                        expanded.FirstOrDefault(b => b.Path is [var edge] && edge.Offset == call.Offset &&
                            !nativeCalls.Contains(ParentingCall.Normalize(edge.Target))) is { } helper &&
                        reader.GetMethodDefinition(helper.Path[0].Callee).GetDeclaringType() == method.GetDeclaringType() &&
                        names.Signature(call.Member) is { Header.IsInstance: true } forwardedSignature &&
                        forwardedSignature.ParameterTypes.SequenceEqual(sig.ParameterTypes) && forwardedSignature.ReturnType == sig.ReturnType)
                        body = helper;
                    var ops = body.Decoded.Instructions;
                    int count = 0;
                    for (int i = 0; i + 2 < ops.Length; i++)
                    {
                        if (ops[i].Op.Name != "ldflda" || ops[i + 1].Op.Name != "constrained." || ops[i + 2].Op.Name != "callvirt" ||
                            names.Owner(ops[i + 1].Member) != write.Type ||
                            names.Method(ops[i + 2].Member)?.EndsWith("!System.Object::ToString()->System.String", StringComparison.Ordinal) != true) continue;
                        if (body.Contract.Fields.Any(f => f.Site == (ulong)ops[i].Offset && f.Field == write.Field &&
                            f.DeclaringType == write.DeclaringType && f.Receiver == write.Receiver && f.Type == write.Type)) count++;
                    }
                    return count == stores.Length;
                }
                if (writes.Length != 0)
                {
                    var expandedCalls = expanded.Concat(forwarded).SelectMany(b => b.Path).Select(p => (p.Caller.Key, p.Offset)).ToHashSet();
                    var unexpandedNonNative = expanded
                        .SelectMany(b => b.Contract.Calls
                            .Where(c => !expandedCalls.Contains((b.Contract.Key, (int)c.Site)))
                            .SelectMany(c => c.Candidates)
                            .Select(s => ParentingCall.Normalize(CallSite.Signature(s))))
                        .Where(t => !nativeCalls.Contains(t))
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    foreach (var write in writes)
                    {
                        if (Forwarded(write) || RootAccessor(write, expanded[0]) || write.EnumStringCopyBack && MatchesEnumFormatting(write)) continue;
                        bool foreign = ForeignWrite(write);
                        if (!foreign && BackingWrite(write))
                        {
                            if (abi is Win64 && CapturedRead.Matches(expanded, write, reader, handle, nativeCalls, contract)) continue;
                            if (expanded.Any(b => b.Contract.Fields.Any(f => f.IsWrite && f.Receiver == write.Receiver &&
                                f.DeclaringType == write.DeclaringType && f.Field == write.Field && f.Type == write.Type))) continue;
                        }
                        else
                        {
                            if (foreign ? expanded.Any(b => b.Contract.Fields.Any(f => f.IsWrite && f.Receiver is not ("static" or "this") &&
                                    f.DeclaringType == write.DeclaringType && f.Field == write.Field))
                                : CilClosure.ExplainsWrite(expanded, write)) continue;
                            if (foreign && Setter(expanded, write)) continue;
                            if (ExplainedByInlinedHelper(write, foreign ? [.. unexpandedNonNative.Where(t => !t.Contains("::get_", StringComparison.Ordinal))] : unexpandedNonNative, resolveOriginal)) continue;
                        }
                        string expected = $"{write.Receiver}: {write.DeclaringType}::{write.Field}";
                        string code = foreign ? "FIELD_MISSING" : "FIELD_WRITE_MISSING";
                        findings.Add(new(code, "HIGH", $"0x{write.Site - imageBase:X8}", expected, "absent", Reports.Fingerprint(new[] { contract.Key, code, expected }), false));
                    }
                }
                if (rmwWrites.Length != 0)
                {
                    var candidateRmw = expanded
                        .SelectMany(b => b.Contract.Fields)
                        .Where(f => f.RmwOp != null && f.DeclaringType != null)
                        .GroupBy(f => (f.Field, DeclaringType: f.DeclaringType!, f.Receiver))
                        .ToDictionary(g => g.Key, g => g.Select(f => f.RmwOp!).Distinct(StringComparer.Ordinal).ToArray());
                    foreach (var (key, nativeDirs, sample) in rmwWrites)
                    {
                        if (!candidateRmw.TryGetValue(key, out var candDirs) || candDirs.Length != 1) continue;
                        string nativeDir = nativeDirs[0];
                        string candDir = candDirs[0];
                        if (nativeDir == candDir) continue;
                        string expectedOp = nativeDir == "add" ? "+=" : "-=";
                        string actualOp = candDir == "add" ? "+=" : "-=";
                        string fieldRef = $"{sample.Receiver}: {sample.DeclaringType}::{sample.Field}";
                        findings.Add(new("FIELD_RMW_SIGN_MISMATCH", "HIGH", $"0x{sample.Site - imageBase:X8}", $"{fieldRef} ({expectedOp})", $"{fieldRef} ({actualOp})", Reports.Fingerprint(new[] { contract.Key, "FIELD_RMW_SIGN_MISMATCH", sample.Receiver, $"{sample.DeclaringType}::{sample.Field}", nativeDir, candDir }), false));
                    }
                }
            }
        }
        if (contract.Predicates.Any(p => p.BoolCall != null) && contract.Fields.Any(f => f.Access == Iced.Intel.OpAccess.Write) && method.RelativeVirtualAddress != 0)
            findings.AddRange(BranchWrites.Compare(contract, CilContract.Read(pe, handle), imageBase));
        if (contract.Blocks.Length == 1) findings.AddRange(CompareStores(contract, imageBase, pe, token, defaults));
        return [.. findings];
    }

    static bool EncodedSingleton(ExpandedBody root, FieldAccess read, MetadataReader reader, TypeDefinitionHandle enclosing, string owner)
    {
        if (read.Receiver != "static" || read.Field != "<>9" || read.DeclaringType != owner + "+<>c" ||
            read.Type != read.DeclaringType) return false;
        var nested = reader.GetTypeDefinition(enclosing).GetNestedTypes();
        if (nested.Any(h => reader.StringComparer.Equals(reader.GetTypeDefinition(h).Name, "<>c"))) return false;
        string type = owner + "+" + Declarations.Identifier("<>c");
        string name = Declarations.Identifier(read.Field);
        var ops = root.Decoded.Instructions;
        for (int i = 0; i + 2 < ops.Length; i++)
        {
            if (ops[i] is not { Op.Name: "ldsfld", Member.Kind: HandleKind.FieldDefinition } load ||
                ops[i + 1] is not { Op.Name: "ldftn", Member.Kind: HandleKind.MethodDefinition } target ||
                ops[i + 2].Op.Name != "newobj") continue;
            var field = reader.GetFieldDefinition((FieldDefinitionHandle)load.Member);
            var method = reader.GetMethodDefinition((MethodDefinitionHandle)target.Member);
            if (field.Attributes.HasFlag(FieldAttributes.Static | FieldAttributes.InitOnly) &&
                !method.Attributes.HasFlag(MethodAttributes.Static) && field.GetDeclaringType() == method.GetDeclaringType() &&
                root.Contract.Delegates.Any(d => d.Site == (ulong)ops[i + 2].Offset) &&
                root.Contract.Fields.Any(f => f.Site == (ulong)load.Offset && f.Receiver == "static" &&
                    f.DeclaringType == type && f.Field == name && f.Type == type)) return true;
        }
        return false;
    }

    static bool InternalPropertyRead(PEReader pe, ExpandedBody[] bodies, FieldAccess read)
    {
        if (!read.Field.StartsWith('<') || !read.Field.EndsWith(">k__BackingField", StringComparison.Ordinal)) return false;
        foreach (var body in bodies)
        {
            if (body.Path is not [var site] || body.Contract.Fields is not [var load] || load.IsWrite ||
                load.Receiver != read.Receiver || load.Type != read.Type || load.DeclaringType != read.DeclaringType ||
                !site.Target.EndsWith($"!{read.DeclaringType}::get_{read.Field[1..^16]}()->{read.Type}", StringComparison.Ordinal)) continue;
            var owner = pe.GetMetadataReader().GetMethodDefinition(site.Callee).GetDeclaringType();
            if (BackingFields(pe, owner, includeInternal: true).GetValueOrDefault(read.Field) == load.Field) return true;
        }
        return false;
    }

    static bool ExplainedByGetterChain(ExpandedBody[] bodies, FieldAccess read, Dictionary<string, FieldAccess> parents, FieldAccess[] reads, IReadOnlySet<string> nativeCalls)
    {
        if (!read.Receiver.Contains('.')) return false;
        var parent = parents.GetValueOrDefault(read.Receiver);
        static bool Getter(ExpandedBody body) =>
            body.Path.Length == 1 && body.Decoded.Regions.Length == 0 &&
            body.Decoded.Instructions is [{ Op.Name: "ldarg.0" }, { Op.Name: "ldfld" }, { Op.Name: "ret" }] or
                [{ Op.Name: "ldsfld" }, { Op.Name: "ret" }];
        foreach (var first in bodies)
        {
            if (first.Contract.Fields is not [var source] || source.Type != read.DeclaringType || !Getter(first)) continue;
            if (source.Receiver + "." + source.Field != read.Receiver &&
                (parent == null || source.Receiver != parent.Receiver || source.Field != parent.Field ||
                 source.DeclaringType != parent.DeclaringType || source.Type != parent.Type)) continue;
            string result = $"call:{first.Path[0].Offset}";
            foreach (var next in bodies)
                if (next.Contract.Fields.Any(f => !f.IsWrite && f.Receiver == result && f.Field == read.Field &&
                    f.DeclaringType == read.DeclaringType && f.Type == read.Type) && (next.Path.Length == 0 || Getter(next))) return true;
        }
        // A two-load getter and a getter on an explicit child load have the same typed path.
        foreach (var last in bodies.Where(b => Getter(b) && !nativeCalls.Contains(ParentingCall.Normalize(b.Path[0].Target))))
        {
            if (last.Contract.Fields is not [var leaf] || leaf.Field != read.Field ||
                leaf.DeclaringType != read.DeclaringType || leaf.Type != read.Type) continue;
            foreach (var first in bodies.Where(b => b.Path.Length == 1 && b.Decoded.Regions.Length == 0 && !nativeCalls.Contains(ParentingCall.Normalize(b.Path[0].Target))))
            {
                string result = $"call:{first.Path[0].Offset}";
                if (first.Decoded.Instructions is [{ Op.Name: "ldarg.0" }, { Op.Name: "ldfld" }, { Op.Name: "ldfld" }, { Op.Name: "ret" }] &&
                    first.Contract.Fields is [var a, var b] && leaf.Receiver == result &&
                    b.Receiver == a.Receiver + "." + a.Field && b.DeclaringType == a.Type && b.Type == read.DeclaringType &&
                    b.Receiver + "." + b.Field == read.Receiver &&
                    reads.Any(f => f.Receiver == a.Receiver && f.DeclaringType == a.DeclaringType && f.Field == a.Field && f.Type == a.Type) &&
                    reads.Any(f => f.Receiver == b.Receiver && f.DeclaringType == b.DeclaringType && f.Field == b.Field && f.Type == b.Type)) return true;
                if (Getter(first) && first.Contract.Fields is [var start] && bodies[0].Contract.Fields.Any(f =>
                    !f.IsWrite && f.Receiver == result && f.DeclaringType == start.Type && f.Type == leaf.DeclaringType &&
                    leaf.Receiver == result + "." + f.Field && read.Receiver == start.Receiver + "." + start.Field + "." + f.Field &&
                    reads.Any(r => r.Receiver + "." + r.Field == read.Receiver && r.DeclaringType == f.DeclaringType && r.Type == f.Type))) return true;
            }
        }
        // Bind both getter results at their call sites before accepting the final load.
        foreach (var second in bodies.Where(Getter))
        {
            if (second.Contract.Fields is not [var child] || child.Type != read.DeclaringType ||
                !bodies[0].Contract.Fields.Any(f => f.Receiver == $"call:{second.Path[0].Offset}" && f.Access == Iced.Intel.OpAccess.Read &&
                    f.DeclaringType == read.DeclaringType && f.Field == read.Field && f.Type == read.Type)) continue;
            foreach (var middle in reads.Where(f => f.Receiver + "." + f.Field == read.Receiver &&
                f.Field == child.Field && f.DeclaringType == child.DeclaringType && f.Type == child.Type))
            {
                var root = parents.GetValueOrDefault(middle.Receiver);
                if (root != null && bodies.Any(b => Getter(b) && child.Receiver == $"call:{b.Path[0].Offset}" &&
                    b.Contract.Fields is [var start] && start.Receiver == root.Receiver && start.Field == root.Field &&
                    start.DeclaringType == root.DeclaringType && start.Type == middle.DeclaringType)) return true;
            }
        }
        return false;
    }

    public static IEnumerable<Finding> MissingConstructor(MethodContract contract, ulong imageBase, bool isStatic)
    {
        if (!contract.CompleteExtent || contract.OpaqueHandler) yield break;
        foreach (var field in contract.Fields.Where(f => f.DeclaringType == contract.Identity.DeclaringType &&
            f.Receiver == (isStatic ? "static" : "this") && f.Access == Iced.Intel.OpAccess.Write && NonDefault(f)).DistinctBy(f => f.Field))
            yield return MissingInitializer(contract, field, imageBase);
    }

    static Finding MissingInitializer(MethodContract contract, FieldAccess field, ulong imageBase)
    {
        string value = field.Value!.StartsWith("new:", StringComparison.Ordinal) ? "allocation" : field.Value;
        return new("CTOR_MISSING_INIT", "HIGH", $"0x{field.Site - imageBase:X8}", $"{field.DeclaringType}::{field.Field} = {value}", "absent",
            Reports.Fingerprint(new[] { contract.Key, "CTOR_MISSING_INIT", field.Field, value }), false);
    }

    static bool NonDefault(FieldAccess field) => field.Value is string value &&
        (value.StartsWith("new:", StringComparison.Ordinal) || value == "true" ||
         IntegralValue.Read(field.StorageType ?? field.Type, value) is decimal integer && integer != 0 ||
         field.Type is "System.Single" or "System.Double" && double.TryParse(value.TrimEnd('f', 'd'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number != 0);

    static bool Setter(IEnumerable<ExpandedBody> bodies, FieldAccess field)
    {
        const string suffix = ">k__BackingField";
        string name = field.Field;
        if (name.StartsWith('<') && name.EndsWith(suffix, StringComparison.Ordinal)) name = name[1..^suffix.Length];
        else if (name.StartsWith("m_", StringComparison.Ordinal)) name = name[2..];
        else name = name.TrimStart('_');
        if (name.Length == 0) return false;
        string SetterName(string property) => $"!{field.DeclaringType}::set_{property}({field.Type})->System.Void";
        string capitalized = SetterName(char.ToUpperInvariant(name[0]) + name[1..]);
        return bodies.SelectMany(b => b.Contract.Calls).Any(c => c.Candidates is [var target] &&
            (target.EndsWith(capitalized, StringComparison.Ordinal) || target.EndsWith(SetterName(name), StringComparison.Ordinal)));
    }

    static Finding[] CompareOpaqueReads(
        MethodContract contract,
        ulong imageBase,
        PEReader pe,
        MethodDefinitionHandle handle,
        MetadataReader reader,
        CallNames names,
        bool lifecycle,
        IEnumerable<FieldAccess> candidateFields,
        Func<string, MethodContract?>? resolveOriginal)
    {
        var reads = candidateFields
            .Where(f => f.Access == Iced.Intel.OpAccess.Read && f.DeclaringType != null &&
                !IsCompilerGeneratedField(f.DeclaringType, f.Field) &&
                (f.Receiver is "this" or "static" || f.Receiver.StartsWith("this.", StringComparison.Ordinal) || f.Receiver.StartsWith("arg", StringComparison.Ordinal)))
            .DistinctBy(f => (f.DeclaringType, f.Field))
            .ToArray();
        if (reads.Length == 0) return [];

        var method = reader.GetMethodDefinition(handle);
        var body = pe.GetMethodBody(method.RelativeVirtualAddress);
        var decoded = CilBody.Read(body, reader);
        string image = reader.GetString(reader.GetModuleDefinition().Name);
        var nativeCalls = contract.Calls
            .SelectMany(c => c.Candidates)
            .Select(s => ParentingCall.Normalize(CallSite.Signature(s)))
            .ToHashSet(StringComparer.Ordinal);

        HashSet<(string DeclaringType, string Field)> candidateReads = [];
        List<string> unexpandedNonNative = [];
        var directOpaque = CilContract.Read(pe, handle, decoded: decoded);
        List<FieldAccess> helperLoads = [];
        List<ExpandedBody> opaqueBodies = [new([], directOpaque, [], decoded, [], [])];
        foreach (var ins in decoded.Instructions)
        {
            if (ins.Op == System.Reflection.Emit.OpCodes.Calli) return [];
            string opName = ins.Op.Name ?? "";
            if (opName is "ldfld" or "ldflda" or "ldsfld" or "ldsflda")
            {
                if (ins.Member.Kind == HandleKind.FieldDefinition)
                {
                    var f = reader.GetFieldDefinition((FieldDefinitionHandle)ins.Member);
                    candidateReads.Add((names.GetTypeFromDefinition(reader, f.GetDeclaringType(), 0), reader.GetString(f.Name)));
                }
                else if (ins.Member.Kind == HandleKind.MemberReference)
                {
                    var f = reader.GetMemberReference((MemberReferenceHandle)ins.Member);
                    candidateReads.Add((names.Owner(f.Parent), reader.GetString(f.Name)));
                }
            }
            else if (ins.Op == System.Reflection.Emit.OpCodes.Call || ins.Op == System.Reflection.Emit.OpCodes.Callvirt || ins.Op == System.Reflection.Emit.OpCodes.Newobj)
            {
                if (names.Method(ins.Member) is not { } target) return [];
                string normalized = ParentingCall.Normalize(target);
                if (nativeCalls.Contains(normalized) || IlCalls.IsArrayIntrinsic(normalized)) continue;
                if (ins.Member.Kind == HandleKind.MethodDefinition && (MethodDefinitionHandle)ins.Member != handle)
                {
                    var callSite = directOpaque.Calls.FirstOrDefault(c => c.Site == (ulong)ins.Offset);
                    var expanded = CilClosure.Read(pe, (MethodDefinitionHandle)ins.Member, nativeCalls, initialDepth: 1).ToArray();
                    // An opaque sibling cannot supply evidence, but it does not erase a separate trivial getter.
                    if (ins.Op.Name == "call" && callSite?.Arguments is [{ Role: "receiver", Value.Origin: "this" }] &&
                        reader.GetMethodDefinition((MethodDefinitionHandle)ins.Member).GetDeclaringType() == method.GetDeclaringType() &&
                        expanded is [{ Contract.CompleteExtent: true }, ..])
                    {
                        foreach (var part in expanded)
                            if (part.Path is [var edge] && !nativeCalls.Contains(ParentingCall.Normalize(edge.Target)) &&
                                part.Decoded.Instructions is [{ Op.Name: "ldarg.0" }, { Op.Name: "ldfld" }, { Op.Name: "ret" }] &&
                                part.Contract is { CompleteExtent: true, Fields: [var load] } &&
                                expanded[0].Contract.Fields.Any(f => !f.IsWrite && f.Receiver == "this" &&
                                    f.Type == load.DeclaringType && load.Receiver == "this." + f.Field)) helperLoads.Add(load);
                    }
                    if (expanded.Length != 0 && expanded.All(b => b.Contract.CompleteExtent))
                    {
                        foreach (var part in expanded)
                        {
                            foreach (var f in part.Contract.Fields)
                                if (f.Access is Iced.Intel.OpAccess.Read or Iced.Intel.OpAccess.ReadWrite && f.DeclaringType != null)
                                    candidateReads.Add((f.DeclaringType, f.Field));
                        }
                        if (callSite != null)
                        {
                            var rebound = CilContract.Read(pe, (MethodDefinitionHandle)ins.Member, arguments: callSite.Arguments, decoded: expanded[0].Decoded);
                            opaqueBodies.Add(expanded[0] with { Contract = rebound });
                        }
                        continue;
                    }
                }
                unexpandedNonNative.Add(normalized);
            }
        }

        var forwarded = CilClosure.FieldHelpers(pe, handle, opaqueBodies[0], nativeCalls);
        string[] nonNative = unexpandedNonNative.Distinct(StringComparer.Ordinal).ToArray();
        int ilLen = body.GetILReader().Length;
        List<Finding> findings = [];
        foreach (var read in reads)
        {
            if (candidateReads.Contains((read.DeclaringType!, read.Field)) ||
                read.Receiver == "static" && CilClosure.ExplainsRead(forwarded, read) ||
                helperLoads.Any(f => f.Receiver == read.Receiver && f.DeclaringType == read.DeclaringType &&
                    f.Field == read.Field && f.Type == read.Type)) continue;
            if (ExplainedByConstant(opaqueBodies, read) || ExplainedByStringLengthCall(opaqueBodies, read) || ExplainedByEngineGetter(opaqueBodies, read)) continue;
            if (ExplainedByInlinedReadHelper(read, nonNative, resolveOriginal)) continue;
            string? chain = MissingStringChain(contract, directOpaque, read);
            string expected = $"{read.Receiver}: {read.DeclaringType}::{read.Field}";
            if (chain != null) expected += $" in {chain}";
            findings.Add(new(
                "FIELD_MISSING",
                chain != null || reads.Length > 1 || lifecycle || ilLen <= 20 || contract.FieldTests.Any(t => t.Read == read.Site) ? "HIGH" : "MEDIUM",
                $"0x{read.Site - imageBase:X8}",
                expected,
                "absent",
                Reports.Fingerprint(new[] { contract.Key, "FIELD_MISSING", expected }),
                false));
        }
        return [.. findings];
    }

    internal static string? MissingStringChain(MethodContract native, MethodContract cil, FieldAccess read)
    {
        if (!cil.CompleteExtent || read.Receiver != "this" || native.Calls.Length < 3 ||
            !native.Calls.Any(c => c.Result?.Type == "System.String" && c.Arguments.Any(a => a.Type == read.Type && a.Value?.Origin == read.Receiver + "." + read.Field))) return null;
        var stages = native.Calls.Where(c => c.Result?.Type == "System.String" && c.Candidates is [var name] &&
            name.StartsWith(native.Identity.Image + "!", StringComparison.Ordinal) &&
            c.Arguments is [{ Type: "System.String" }, ..]).ToArray();
        foreach (var middle in stages.Where(c => c.Arguments.Any(a => a.Type == read.Type && a.Value?.Origin == read.Receiver + "." + read.Field)))
        {
            if (stages.FirstOrDefault(c => middle.Arguments[0].Value?.Origin == $"result:{c.Site:X}") is not { } first ||
                first.Arguments[0].Value?.Origin is not { } source || !source.StartsWith("arg", StringComparison.Ordinal) ||
                stages.FirstOrDefault(c => c.Arguments[0].Value?.Origin == $"result:{middle.Site:X}") is not { } last ||
                !cil.Calls.Any(c => c.Arguments.Any(a => a.Type == "System.String" && a.Value?.Origin == source))) continue;
            string[] names = [CallSite.Signature(first.Candidates[0]), CallSite.Signature(middle.Candidates[0]), CallSite.Signature(last.Candidates[0])];
            if (names.Distinct().Count() == 3 && !cil.Calls.Any(c => c.Candidates.Any(n => names.Contains(CallSite.Signature(n)))))
                return string.Join(" => ", names);
        }
        return null;
    }

    internal static bool UnityValueGetter(FieldAccess field, string call)
    {
        if (field.Receiver != "static" || field.IsWrite || field.DeclaringType != field.Type ||
            !(call.StartsWith("UnityEngine.", StringComparison.Ordinal) || call.StartsWith("UnityEngine.dll!", StringComparison.Ordinal))) return false;
        string? property = (field.Type, field.Field) switch
        {
            ("UnityEngine.Vector2" or "UnityEngine.Vector3", "zeroVector") => "zero",
            ("UnityEngine.Vector2" or "UnityEngine.Vector3", "oneVector") => "one",
            ("UnityEngine.Vector3", "upVector") => "up",
            ("UnityEngine.Vector3", "rightVector") => "right",
            ("UnityEngine.Vector3", "forwardVector") => "forward",
            ("UnityEngine.Quaternion", "identityQuaternion") or ("UnityEngine.Matrix4x4", "identityMatrix") => "identity",
            ("UnityEngine.Color", "white" or "black" or "clear") => field.Field,
            _ => null
        };
        return property != null && call.EndsWith($"!{field.Type}::get_{property}()->{field.Type}", StringComparison.Ordinal);
    }

    static bool ExplainedByConstant(IEnumerable<ExpandedBody> bodies, FieldAccess field)
    {
        if (field.Receiver != "static" || field.Type != field.DeclaringType) return false;
        if (field is { Type: "System.String", Field: "Empty" })
            return bodies.Any(b => b.Contract.Usages.Any(u => u.Usage is { Kind: 5, Value: "" }));
        if (field.Type != "System.Decimal" || field.Field is not ("Zero" or "One")) return false;
        ulong value = field.Field == "Zero" ? 0UL : 1UL;
        return bodies.SelectMany(b => b.Contract.Calls).Any(c => c.Candidates is [var target] &&
            CalleeEquivalence.NormalizeBcl(target) == "mscorlib.dll!System.Decimal::.ctor(System.Int32)->System.Void" &&
            c.Arguments is [{ Value: { Kind: "integer", Bits: var bits } }] && bits == value);
    }

    internal static bool ExplainedByEngineGetter(IEnumerable<ExpandedBody> bodies, FieldAccess field, Func<string, MethodContract?>? resolveOriginal = null)
    {
        if (field.Access != Iced.Intel.OpAccess.Read || field.DeclaringType == null || field.Receiver == "?") return false;
        bool tmp = field.DeclaringType.StartsWith("TMPro.", StringComparison.Ordinal);
        if (!tmp && !field.DeclaringType.StartsWith("UnityEngine.", StringComparison.Ordinal))
        {
            if (resolveOriginal == null) return false;
            foreach (var body in bodies)
            {
                if (body.Path is not [.., var site] || body.Contract.Fields is not [var load] || load.IsWrite ||
                    load.Receiver != field.Receiver || load.Type != field.Type || load.DeclaringType != field.DeclaringType ||
                    body.Decoded.Instructions is not ([{ Op.Name: "ldarg.0" }, { Op.Name: "ldfld" }, { Op.Name: "ret" }] or
                        [{ Op.Name: "ldsfld" }, { Op.Name: "ret" }]) ||
                    !load.Field.StartsWith('<') || !load.Field.EndsWith(">k__BackingField", StringComparison.Ordinal) ||
                    !site.Target.EndsWith($"!{field.DeclaringType}::get_{load.Field[1..^16]}()->{field.Type}", StringComparison.Ordinal)) continue;
                if (resolveOriginal(site.Target) is { CompleteExtent: true, OpaqueHandler: false, Calls.Length: 0, Fields: [var original] } &&
                    !original.IsWrite && original.Field == field.Field && original.Type == field.Type && original.DeclaringType == field.DeclaringType &&
                    original.Receiver == (field.Receiver == "static" ? "static" : "this")) return true;
            }
            return false;
        }
        if (field.Receiver == "static")
            return bodies.SelectMany(b => b.Contract.Calls).Any(c => c.Candidates is [var target] && UnityValueGetter(field, target));
        const string suffix = ">k__BackingField";
        string name = field.Field;
        if (name.StartsWith('<') && name.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length + 1)
            name = name[1..^suffix.Length];
        else if (name.StartsWith("m_", StringComparison.Ordinal) && name.Length > 2)
            name = char.ToLowerInvariant(name[2]) + name[3..];
        else return false;
        if (tmp && name == "fontColor") name = "color";
        string getter = $"!{field.DeclaringType}::get_{name}()->{field.Type}";
        return bodies.SelectMany(b => b.Contract.Calls).Any(c => c.Candidates is [var target] &&
            (tmp ? target.StartsWith("Unity.TextMeshPro.dll!", StringComparison.Ordinal) :
                target.StartsWith("UnityEngine.", StringComparison.Ordinal) || target.StartsWith("Unity.RenderPipelines.", StringComparison.Ordinal)) &&
            target.EndsWith(getter, StringComparison.Ordinal) &&
            c.Arguments is [{ Role: "receiver", Value.Origin: { } origin }] && origin == field.Receiver);
    }

    static bool ExplainedByInlinedReadHelper(FieldAccess read, string[] unexpandedNonNative, Func<string, MethodContract?>? resolveOriginal)
    {
        foreach (var target in unexpandedNonNative)
        {
            if (resolveOriginal?.Invoke(target) is { } helper)
            {
                if (!helper.CompleteExtent) return true;
                if (helper.Fields.Any(hf => hf.Access is Iced.Intel.OpAccess.Read or Iced.Intel.OpAccess.ReadWrite && hf.Field == read.Field && (read.DeclaringType == null || hf.DeclaringType == null || hf.DeclaringType == read.DeclaringType)))
                    return true;
            }
            else if (read.DeclaringType != null)
            {
                int bang = target.IndexOf('!');
                int sep = target.IndexOf("::", StringComparison.Ordinal);
                if (bang >= 0 && sep > bang && target[(bang + 1)..sep] == read.DeclaringType)
                    return true;
            }
        }
        return false;
    }

    static bool IsStringLengthField(FieldAccess read) =>
        read.DeclaringType == "System.String" && read.Field is "_stringLength" or "m_stringLength";

    static bool IsStringLengthCallee(string bclCallee) => bclCallee is
        "mscorlib.dll!System.String::get_Length()->System.Int32" or
        "mscorlib.dll!System.String::IsNullOrEmpty(System.String)->System.Boolean" or
        "mscorlib.dll!System.String::IsNullOrWhiteSpace(System.String)->System.Boolean";

    static bool ExplainedByStringLengthCall(IEnumerable<ExpandedBody> bodies, FieldAccess read)
    {
        if (!IsStringLengthField(read) || read.Receiver is "" or "?") return false;
        foreach (var b in bodies)
        {
            foreach (var c in b.Contract.Calls)
            {
                if (c.Candidates is not [var raw]) continue;
                string norm = CalleeEquivalence.NormalizeBcl(CallSite.Signature(raw));
                if (!IsStringLengthCallee(norm)) continue;
                string role = norm.Contains("::get_Length(", StringComparison.Ordinal) ? "receiver" : "arg0";
                var arg = c.Arguments.FirstOrDefault(a => a.Role == role)?.Value;
                string? origin = arg is { Origin.Length: > 0 } ? arg.Origin : arg?.Text;
                if (origin == read.Receiver)
                    return true;
            }
        }
        return false;
    }

    static bool IsCompilerGeneratedField(string declaringType, string field) =>
        field.Length == 0 || field.StartsWith('<') || field.Contains('$') ||
        declaringType.StartsWith('<') || declaringType.Contains("+<", StringComparison.Ordinal) || declaringType.Contains('$');

    static bool ExplainedByInlinedHelper(FieldAccess write, string[] unexpandedNonNative, Func<string, MethodContract?>? resolveOriginal)
    {
        if (unexpandedNonNative.Length == 0) return false;
        bool writeStatic = write.Receiver == "static";
        foreach (var target in unexpandedNonNative)
        {
            if (resolveOriginal?.Invoke(target) is { } helper)
            {
                if (!helper.CompleteExtent || helper.OpaqueHandler) return true;
                if (helper.Fields.Any(hf => hf.IsWrite && (hf.Receiver == "static") == writeStatic && hf.Field == write.Field && (write.DeclaringType == null || hf.DeclaringType == null || hf.DeclaringType == write.DeclaringType)))
                    return true;
            }
            else if (write.DeclaringType != null)
            {
                int bang = target.IndexOf('!');
                int sep = target.IndexOf("::", StringComparison.Ordinal);
                if (bang >= 0 && sep > bang && target[(bang + 1)..sep] == write.DeclaringType)
                    return true;
            }
        }
        return false;
    }

    static Finding[] CompareStores(MethodContract contract, ulong imageBase, PEReader pe, int token, FieldAccess[] defaults)
    {
        var reader = pe.GetMetadataReader();
        var method = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(token & 0xffffff));
        if (method.RelativeVirtualAddress == 0) return [];
        var body = pe.GetMethodBody(method.RelativeVirtualAddress);
        if (body.ExceptionRegions.Length != 0) return [];
        Dictionary<string, List<string>> stores = [];
        bool staticConstructor = reader.StringComparer.Equals(method.Name, ".cctor");
        bool constructor = staticConstructor || reader.StringComparer.Equals(method.Name, ".ctor");
        string receiver = staticConstructor ? "static" : "this";
        if (constructor)
        {
            var expanded = CilClosure.Read(pe, MetadataTokens.MethodDefinitionHandle(token & 0xffffff), new HashSet<string>()).ToArray();
            foreach (var part in expanded)
            {
                if (!part.Contract.CompleteExtent || part.Contract.Flow.Length != 1) return [];
                foreach (var call in part.Contract.Calls)
                    if ((staticConstructor || call.Arguments.Any(a => a.Value?.Origin == "this")) && !(call.Candidates is [var target] && target.EndsWith("!System.Object::.ctor()->System.Void", StringComparison.Ordinal)) && !expanded.Any(child => child.Path.Length == part.Path.Length + 1 && child.Path.Take(part.Path.Length).SequenceEqual(part.Path) && child.Path[^1].Offset == (int)call.Site)) return [];
                foreach (var write in part.Contract.Fields.Where(f => f.Access == Iced.Intel.OpAccess.Write && f.Receiver == receiver && f.DeclaringType == contract.Identity.DeclaringType))
                {
                    if (write.Value == null || !stores.TryAdd(write.Field, [write.Value])) return [];
                }
            }
        }
        else
        {
            var decoded = CilBody.Read(body, reader);
            if (decoded.Instructions.Any(i => i.Op.Name is not ("ldarg.0" or "stfld" or "ret" or "nop") && !i.Op.Name!.StartsWith("ldc.", StringComparison.Ordinal))) return [];
            var candidate = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(token & 0xffffff), decoded: decoded);
            foreach (var field in candidate.Fields)
            {
                if (field.Receiver != "this" || field.DeclaringType != candidate.Identity.DeclaringType || field.Value == null) return [];
                if (!stores.TryGetValue(field.Field, out var values)) stores.Add(field.Field, values = []);
                values.Add(field.Value);
            }
        }
        List<Finding> findings = [];
        foreach (var group in contract.Fields.Where(f => f.Receiver == receiver && (f.DeclaringType == null && !staticConstructor || f.DeclaringType == contract.Identity.DeclaringType) && f.Access == Iced.Intel.OpAccess.Write).GroupBy(f => f.Field))
        {
            var actual = stores.GetValueOrDefault(group.Key) ?? [];
            var expected = group.OrderBy(f => f.Site).ToArray();
            if (expected.Length != actual.Count && actual.Count != 0) continue;
            if (!constructor && actual.Count == 0) continue;
            for (int n = 0; n < expected.Length; n++)
            {
                var field = expected[n];
                if (field.Value == null || constructor && actual.Count == 0 && defaults.Any(f => f.Field == field.Field)) continue;
                string? value = actual.Count == 0 ? null : actual[n];
                string code;
                if (field.Type == "System.Boolean" && bool.TryParse(field.Value, out bool flag))
                {
                    if (value == null ? constructor && !flag : !bool.TryParse(value, out bool peer) || peer == flag) continue;
                    code = "BOOL_FIELD_WRITE_MISMATCH";
                }
                else if (field.Type is "System.Single" or "System.Double" && double.TryParse(field.Value.TrimEnd('f', 'd'), NumberStyles.Float, CultureInfo.InvariantCulture, out double scalar))
                {
                    if (value == null ? constructor && scalar == 0 : !double.TryParse(value.TrimEnd('f', 'd'), NumberStyles.Float, CultureInfo.InvariantCulture, out double peer) || scalar.Equals(peer) || Math.Abs(scalar - peer) <= 0.001) continue;
                    code = "FLOAT_FIELD_WRITE_MISMATCH";
                }
                else if (IntegralValue.Read(field.StorageType ?? field.Type, field.Value) is decimal integer)
                {
                    if (value == null ? constructor && integer == 0 : IntegralValue.Read(field.StorageType ?? field.Type, value) is not decimal peer || peer == integer) continue;
                    code = "INT_FIELD_WRITE_MISMATCH";
                }
                else continue;
                string after = value ?? "absent";
                findings.Add(new(code, "HIGH", $"0x{field.Site - imageBase:X8}", field.Value, after, Reports.Fingerprint(new[] { contract.Key, code, field.Field, n.ToString(CultureInfo.InvariantCulture), field.Value, after }), false));
            }
        }
        return findings.ToArray();
    }
}

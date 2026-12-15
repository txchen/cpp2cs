using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class FieldParity
{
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

    public static Finding[] Compare(MethodContract contract, ulong imageBase, PEReader pe, int token, IReadOnlyDictionary<(string Type, string Field), string>? captureTypes = null, Func<string, MethodContract?>? resolveOriginal = null)
    {
        if (!contract.CompleteExtent) return [];
        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var reader = pe.GetMetadataReader();
        var method = reader.GetMethodDefinition(handle);
        var names = new CallNames(reader);
        string owner = names.Owner(method.GetDeclaringType());
        var sig = method.DecodeSignature(names, default);
        bool constructor = reader.StringComparer.Equals(method.Name, ".ctor") || reader.StringComparer.Equals(method.Name, ".cctor");
        bool lifecycle = sig.Header.IsInstance && sig.ReturnType == "System.Void" && sig.ParameterTypes.Length == 0 && reader.GetString(method.Name) is "Awake" or "Start" or "OnEnable" or "OnDisable" or "OnDestroy";
        IEnumerable<FieldAccess> CandidateFields()
        {
            foreach (var f in contract.Fields)
            {
                if (f.DeclaringType?.Contains("+<>c__DisplayClass", StringComparison.Ordinal) == true)
                {
                    if (captureTypes != null && captureTypes.TryGetValue((f.DeclaringType, f.Field), out var type)) yield return f with { DeclaringType = type };
                }
                else yield return f.DeclaringType == contract.Identity.DeclaringType ? f with { DeclaringType = owner } : f;
            }
        }
        if (contract.OpaqueHandler)
            return method.RelativeVirtualAddress == 0 ? [] : CompareOpaqueReads(contract, imageBase, pe, handle, reader, names, lifecycle, CandidateFields(), resolveOriginal);
        var reads = CandidateFields().Where(f => f.Access == Iced.Intel.OpAccess.Read && f.DeclaringType != null && (f.Receiver is "this" or "static" || f.Receiver.StartsWith("arg", StringComparison.Ordinal))).DistinctBy(f => (f.Field, f.DeclaringType, f.Receiver)).ToArray();
        var writes = constructor ? [] : CandidateFields()
            .Where(f => f.IsWrite && f.DeclaringType != null &&
                (f.Receiver is "this" or "static" || f.Receiver.StartsWith("this.", StringComparison.Ordinal) || f.Receiver.StartsWith("arg", StringComparison.Ordinal)) &&
                !IsCompilerGeneratedField(f.DeclaringType, f.Field))
            .GroupBy(f => (f.Field, f.DeclaringType, IsStatic: f.Receiver == "static"))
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
        if ((reads.Length != 0 || writes.Length != 0 || rmwWrites.Length != 0) && method.RelativeVirtualAddress != 0)
        {
            var nativeCalls = contract.Calls.SelectMany(c => c.Candidates).Select(s => ParentingCall.Normalize(s.Split(" slot ")[0])).ToHashSet(StringComparer.Ordinal);
            var expanded = CilClosure.Read(pe, handle, nativeCalls).ToArray();
            if (expanded.All(b => b.Contract.CompleteExtent))
            {
                foreach (var read in reads.Where(r => !CilClosure.ExplainsRead(expanded, r) && !ExplainedByStringLengthCall(expanded, r) && !ExplainedByEngineGetter(expanded, r)))
                {
                    string expected = $"{read.Receiver}: {read.DeclaringType}::{read.Field}";
                    findings.Add(new("FIELD_MISSING", reads.Length > 1 || lifecycle || pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader().Length <= 20 || contract.FieldTests.Any(t => t.Read == read.Site) ? "HIGH" : "MEDIUM", $"0x{read.Site - imageBase:X8}", expected, "absent", Reports.Fingerprint(new[] { contract.Key, "FIELD_MISSING", expected }), false));
                }
                if (writes.Length != 0)
                {
                    var expandedCalls = expanded.SelectMany(b => b.Path).Select(p => (p.Caller.Key, p.Offset)).ToHashSet();
                    var unexpandedNonNative = expanded
                        .SelectMany(b => b.Contract.Calls
                            .Where(c => !expandedCalls.Contains((b.Contract.Key, (int)c.Site)))
                            .SelectMany(c => c.Candidates)
                            .Select(s => ParentingCall.Normalize(s.Split(" slot ")[0])))
                        .Where(t => !nativeCalls.Contains(t))
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    foreach (var write in writes)
                    {
                        if (CilClosure.ExplainsWrite(expanded, write)) continue;
                        if (ExplainedByInlinedHelper(write, unexpandedNonNative, resolveOriginal)) continue;
                        string expected = $"{write.Receiver}: {write.DeclaringType}::{write.Field}";
                        findings.Add(new("FIELD_WRITE_MISSING", "HIGH", $"0x{write.Site - imageBase:X8}", expected, "absent", Reports.Fingerprint(new[] { contract.Key, "FIELD_WRITE_MISSING", expected }), false));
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
        if (contract.Blocks.Length == 1) findings.AddRange(CompareStores(contract, imageBase, pe, token));
        return [.. findings];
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
            .Select(s => ParentingCall.Normalize(s.Split(" slot ", 2)[0]))
            .ToHashSet(StringComparer.Ordinal);

        HashSet<(string DeclaringType, string Field)> candidateReads = [];
        List<string> unexpandedNonNative = [];
        var directOpaque = CilContract.Read(pe, handle, decoded: decoded);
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

        string[] nonNative = unexpandedNonNative.Distinct(StringComparer.Ordinal).ToArray();
        int ilLen = body.GetILReader().Length;
        List<Finding> findings = [];
        foreach (var read in reads)
        {
            if (candidateReads.Contains((read.DeclaringType!, read.Field))) continue;
            if (ExplainedByStringLengthCall(opaqueBodies, read) || ExplainedByEngineGetter(opaqueBodies, read)) continue;
            if (ExplainedByInlinedReadHelper(read, nonNative, resolveOriginal)) continue;
            string expected = $"{read.Receiver}: {read.DeclaringType}::{read.Field}";
            findings.Add(new(
                "FIELD_MISSING",
                reads.Length > 1 || lifecycle || ilLen <= 20 || contract.FieldTests.Any(t => t.Read == read.Site) ? "HIGH" : "MEDIUM",
                $"0x{read.Site - imageBase:X8}",
                expected,
                "absent",
                Reports.Fingerprint(new[] { contract.Key, "FIELD_MISSING", expected }),
                false));
        }
        return [.. findings];
    }

    internal static bool ExplainedByEngineGetter(IEnumerable<ExpandedBody> bodies, FieldAccess field)
    {
        if (field.Access != Iced.Intel.OpAccess.Read || field.DeclaringType?.StartsWith("UnityEngine.", StringComparison.Ordinal) != true ||
            field.Receiver is "?" or "static") return false;
        const string suffix = ">k__BackingField";
        string name = field.Field;
        if (name.StartsWith('<') && name.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length + 1)
            name = name[1..^suffix.Length];
        else if (name.StartsWith("m_", StringComparison.Ordinal) && name.Length > 2)
            name = char.ToLowerInvariant(name[2]) + name[3..];
        else return false;
        string getter = $"!{field.DeclaringType}::get_{name}()->{field.Type}";
        return bodies.SelectMany(b => b.Contract.Calls).Any(c => c.Candidates is [var target] &&
            (target.StartsWith("UnityEngine.", StringComparison.Ordinal) || target.StartsWith("Unity.RenderPipelines.", StringComparison.Ordinal)) &&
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
                string norm = CalleeEquivalence.NormalizeBcl(raw.Split(" slot ", 2)[0]);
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

    static Finding[] CompareStores(MethodContract contract, ulong imageBase, PEReader pe, int token)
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
        foreach (var group in contract.Fields.Where(f => f.Receiver == receiver && (!staticConstructor || f.DeclaringType == contract.Identity.DeclaringType) && f.Access == Iced.Intel.OpAccess.Write).GroupBy(f => f.Field))
        {
            var actual = stores.GetValueOrDefault(group.Key) ?? [];
            var expected = group.OrderBy(f => f.Site).ToArray();
            if (expected.Length != actual.Count && actual.Count != 0) continue;
            if (!constructor && actual.Count == 0) continue;
            for (int n = 0; n < expected.Length; n++)
            {
                var field = expected[n];
                if (field.Value == null) continue;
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

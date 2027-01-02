using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

record ExpansionSite(MethodContract Caller, int Offset, MethodDefinitionHandle Callee, string Target)
{
    public bool InEntry => Caller.Flow.FirstOrDefault()?.Sites.Contains((ulong)Offset) == true;
}
record CopiedField(string Parameter, string StructType, string Field);
record ExpandedBody(ExpansionSite[] Path, MethodContract Contract, CopiedField[] CopiedFields, CilBody Decoded, string[] MethodArguments, string[] TypeArguments)
{
    public bool SmallHelper => Path.Length == 1 && Contract.CompleteExtent && Decoded.Instructions.Length <= 24 &&
        Decoded.Instructions is [.., { Op.Name: "ret" }] &&
        Decoded.Instructions.SkipLast(1).All(i => i.Op.Name is "nop" or "ldarg.0" or "ldarg.1" or "ldarg.2" or "ldarg.3" or
            "ldarg.s" or "ldarg" or "ldstr" or "ldfld" or "ldsfld" or "call" or "callvirt");
}

static class CilClosure
{
    internal static HashSet<ulong> MatchedSites(MethodContract native, MethodContract cil, bool exactReceiver)
    {
        string? Receiver(MethodContract body, CallSite call, bool managed)
        {
            var receiver = call.Arguments.FirstOrDefault(a => a.Role == "receiver" && (a.Position == 0 || a.IsImplicit));
            if (!exactReceiver) return receiver?.Value?.Origin == "this" ? "this" : "other";
            if (receiver == null) return "static";
            if (receiver.Value?.Origin is not { Length: > 0 } origin || origin == "?") return null;
            if (origin is "this" || origin.StartsWith("arg", StringComparison.Ordinal) ||
                origin.StartsWith("this.", StringComparison.Ordinal) || origin.StartsWith("static.", StringComparison.Ordinal)) return origin;
            var producer = body.Calls.FirstOrDefault(c => origin == (managed ? $"call:{c.Site}" : $"result:{c.Site:X}"));
            if (producer?.Candidates is not [var target]) return null;
            string signature = CallSite.Signature(target);
            return body.Calls.Count(c => c.Candidates is [var name] && CallSite.Signature(name) == signature) == 1 ? signature : null;
        }

        var counts = native.Calls.Where(c => c.Candidates.Length == 1 && c.Result != null)
            .CountBy(c => (CallSite.Signature(c.Candidates[0]), Receiver(native, c, false))).ToDictionary();
        return cil.Calls.Where(c => c.Candidates.Length == 1)
            .GroupBy(c => (CallSite.Signature(c.Candidates[0]), Receiver: Receiver(cil, c, true)))
            .Where(g => g.Key.Receiver != null && counts.GetValueOrDefault(g.Key) >= g.Count())
            .SelectMany(g => g.Select(c => c.Site)).ToHashSet();
    }

    internal static bool CoversHelpers(MethodContract native, MethodContract cil, ExpandedBody[]? expanded,
        Func<CallSite, bool, bool> needsBody, Func<CallSite, bool> suppliesEffect)
    {
        var matched = MatchedSites(native, cil, exactReceiver: false);
        bool Covered(MethodContract body, bool root)
        {
            if (!body.CompleteExtent || body.OpaqueHandler) return false;
            foreach (var call in body.Calls)
            {
                if (call.Candidates.Length != 1 || !root && suppliesEffect(call)) return false;
                if (root && matched.Contains(call.Site)) continue;
                var child = expanded?.FirstOrDefault(b => b.Path.Length != 0 &&
                    ReferenceEquals(b.Path[^1].Caller, body) && (ulong)b.Path[^1].Offset == call.Site);
                if (child != null ? !Covered(child.Contract, false) : needsBody(call, root)) return false;
            }
            return true;
        }
        return Covered(expanded is [var root, ..] ? root.Contract : cil, true);
    }

    public static bool ExplainsRead(IEnumerable<ExpandedBody> bodies, FieldAccess field) => bodies.Any(b =>
        b.Contract.Fields.Any(f => f.Access is Iced.Intel.OpAccess.Read or Iced.Intel.OpAccess.ReadWrite &&
            f.Receiver == field.Receiver && f.Field == field.Field && f.Type == field.Type &&
            (field.DeclaringType == null || f.DeclaringType == field.DeclaringType)) ||
        b.CopiedFields.Any(f => f.Field == field.Field && f.StructType == field.DeclaringType &&
            f.Parameter == field.Receiver && f.Parameter != "?"));

    public static bool ExplainsWrite(IEnumerable<ExpandedBody> bodies, FieldAccess field)
    {
        bool isStatic = field.Receiver == "static";
        return bodies.Any(b => b.Contract.Fields.Any(f => f.IsWrite && (f.Receiver == "static") == isStatic && f.Field == field.Field && (field.DeclaringType == null || f.DeclaringType == field.DeclaringType))) ||
            !isStatic && field.Receiver == "this" && bodies.Any(b => b.Contract.WritesReceiver && (field.DeclaringType == null || b.Contract.Identity.DeclaringType == field.DeclaringType));
    }

    public static ExpandedBody[] FieldHelpers(PEReader pe, MethodDefinitionHandle root, ExpandedBody wrapper, IReadOnlySet<string> nativeCalls)
    {
        if (wrapper.Decoded.Regions.Length != 0 ||
            wrapper.Decoded.Instructions is not [.., { Op.Name: "call", Member.Kind: HandleKind.MethodDefinition } call, { Op.Name: "ret" }] args ||
            !args.SkipLast(2).All(i => i.Op.Name is "ldarg.0" or "ldarg.1" or "ldarg.2" or "ldarg.3" or "ldarg.s" or "ldarg" or "ldc.i4.0" or "ldc.i4.1"))
            return [];
        var reader = pe.GetMetadataReader();
        var helper = reader.GetMethodDefinition((MethodDefinitionHandle)call.Member);
        if (helper.GetDeclaringType() != reader.GetMethodDefinition(root).GetDeclaringType() || helper.RelativeVirtualAddress == 0) return [];

        var bodies = Expand(pe, root, nativeCalls, 0, null, null, 256).Skip(1).ToArray();
        if (bodies.Any(b => !b.Contract.CompleteExtent || b.Contract.OpaqueHandler)) return [];
        return [.. bodies.Where(b => b.Path.All(s => !nativeCalls.Contains(ParentingCall.Normalize(s.Target))))];
    }

    public static IEnumerable<ExpandedBody> Read(PEReader pe, MethodDefinitionHandle root, IReadOnlySet<string> nativeCalls,
        int initialDepth = 0, string[]? methodArguments = null, string[]? typeArguments = null, bool inspectFinallyCalls = false, bool inspectDelegates = false) =>
        Expand(pe, root, nativeCalls, initialDepth, methodArguments, typeArguments, 160, inspectFinallyCalls, inspectDelegates);

    static IEnumerable<ExpandedBody> Expand(PEReader pe, MethodDefinitionHandle root, IReadOnlySet<string> nativeCalls,
        int initialDepth, string[]? methodArguments, string[]? typeArguments, int sameTypeLimit, bool inspectFinallyCalls = false, bool inspectDelegates = false)
    {
        var metadata = pe.GetMetadataReader();
        if (metadata.GetMethodDefinition(root).RelativeVirtualAddress == 0) return [];
        var names = new CallNames(metadata);
        var cache = new Dictionary<MethodDefinitionHandle, CilBody>();
        CilBody Decode(MethodDefinitionHandle method)
        {
            if (!cache.TryGetValue(method, out var body)) cache[method] = body = CilBody.Read(pe.GetMethodBody(metadata.GetMethodDefinition(method).RelativeVirtualAddress), metadata);
            return body;
        }
        bool Fits(MethodDefinitionHandle target, int depth, bool absent, bool sameType)
        {
            string name = metadata.GetString(metadata.GetMethodDefinition(target).Name);
            int limit = depth switch { 1 when absent && sameType => sameTypeLimit, 1 => absent ? 120 : 60, 2 => absent ? 90 : 45, _ => absent ? 75 : 35 };
            return name.StartsWith("get_", StringComparison.Ordinal) || name.StartsWith("set_", StringComparison.Ordinal) || Decode(target).Instructions.Length <= limit;
        }
        if (initialDepth != 0 && !Fits(root, initialDepth, false, false)) return [];
        var structs = metadata.TypeDefinitions.Select(h => (Handle: h, Type: metadata.GetTypeDefinition(h))).Where(p => p.Type.BaseType.Kind == HandleKind.TypeReference && names.GetTypeFromReference(metadata, (TypeReferenceHandle)p.Type.BaseType, 0) == "System.ValueType").ToDictionary(p => names.GetTypeFromDefinition(metadata, p.Handle, 0), p => p.Type);
        IEnumerable<CopiedField> Copies(string type, string parameter)
        {
            string definition = type.Contains('<') && type.EndsWith('>') ? type[..type.IndexOf('<')] : type;
            if (!structs.TryGetValue(definition, out var declaration)) yield break;
            foreach (var handle in declaration.GetFields())
            {
                var field = metadata.GetFieldDefinition(handle);
                if (!field.Attributes.HasFlag(System.Reflection.FieldAttributes.Static)) yield return new(parameter, type, metadata.GetString(field.Name));
            }
        }
        return Visit(root, [], null, methodArguments ?? [], typeArguments ?? [], null);

        IEnumerable<ExpandedBody> Visit(MethodDefinitionHandle method, ExpansionSite[] path, BoundArgument[]? arguments, string[] genericArguments, string[] classArguments, IReadOnlyDictionary<string, (string DeclaringType, string Field, string FieldType)>? inheritedFieldReads)
        {
            var body = Decode(method);
            var boundNames = new CallNames(metadata, [.. genericArguments], [.. classArguments]);
            var contract = CilContract.Read(pe, method, arguments: arguments, methodArguments: genericArguments, typeArguments: classArguments, decoded: body, inheritedFieldReads: inheritedFieldReads);
            var signature = metadata.GetMethodDefinition(method).DecodeSignature(boundNames, default);
            string Origin(int n)
            {
                var value = arguments?.FirstOrDefault(a => a.Position == n + (signature.Header.IsInstance ? 1 : 0))?.Value;
                return arguments == null ? $"arg{n}" : value is { Origin.Length: > 0 } ? value.Origin : value?.Text ?? "?";
            }
            var copied = signature.ParameterTypes.SelectMany((p, n) =>
            {
                string source = Origin(n);
                if (p.EndsWith('&') && contract.Returns.Any(r => r.Type == p[..^1] && r.Value == source)) return Copies(p[..^1], source);
                return arguments != null || contract.Returns.Any(r => r.Type == p && r.Value == source) ? Copies(p, source) : [];
            });
            yield return new(path, contract, [.. copied], body, genericArguments, classArguments);
            if (initialDepth + path.Length >= 3 || body.Regions.Length != 0 &&
                (!inspectFinallyCalls || path.Length != 0 || body.Regions.Any(r => r.Kind != ExceptionRegionKind.Finally))) yield break;
            foreach (var instruction in body.Instructions)
            {
                bool function = inspectDelegates && instruction.Op == OpCodes.Ldftn;
                if (!function && instruction.Op != OpCodes.Call && instruction.Op != OpCodes.Newobj && instruction.Op != OpCodes.Callvirt) continue;
                var handle = instruction.Member;
                if (handle.Kind == HandleKind.MethodSpecification) handle = metadata.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
                string[] ownerArguments = [];
                if (handle.Kind == HandleKind.MemberReference)
                {
                    var reference = metadata.GetMemberReference((MemberReferenceHandle)handle);
                    var instance = boundNames.TypeInstance(reference.Parent);
                    if (instance.Type.Kind != HandleKind.TypeDefinition || boundNames.Signature(instruction.Member) is not { } wanted) continue;
                    var methodArgs = instruction.Member.Kind == HandleKind.MethodSpecification ? metadata.GetMethodSpecification((MethodSpecificationHandle)instruction.Member).DecodeSignature(boundNames, default) : [];
                    var matches = metadata.GetTypeDefinition((TypeDefinitionHandle)instance.Type).GetMethods().Where(h =>
                    {
                        var def = metadata.GetMethodDefinition(h);
                        if (!metadata.StringComparer.Equals(def.Name, metadata.GetString(reference.Name))) return false;
                        var sig = def.DecodeSignature(boundNames, (instance.Arguments, methodArgs));
                        return sig.Header == wanted.Header && sig.GenericParameterCount == wanted.GenericParameterCount && sig.ReturnType == wanted.ReturnType && sig.ParameterTypes.SequenceEqual(wanted.ParameterTypes);
                    }).ToArray();
                    if (matches is not [var resolved]) continue;
                    handle = resolved; ownerArguments = [.. instance.Arguments];
                }
                if (handle.Kind != HandleKind.MethodDefinition) continue;
                var target = (MethodDefinitionHandle)handle;
                if (target == root || path.Any(p => p.Callee == target)) continue;
                var definition = metadata.GetMethodDefinition(target);
                if (definition.RelativeVirtualAddress == 0) continue;
                if (instruction.Op == OpCodes.Callvirt && definition.Attributes.HasFlag(System.Reflection.MethodAttributes.Virtual) && !definition.Attributes.HasFlag(System.Reflection.MethodAttributes.Final) && !metadata.GetTypeDefinition(definition.GetDeclaringType()).Attributes.HasFlag(System.Reflection.TypeAttributes.Sealed)) continue;
                bool absent = !nativeCalls.Contains(ParentingCall.Normalize(boundNames.Method(instruction.Member)!));
                if (!Fits(target, initialDepth + path.Length + 1, absent, definition.GetDeclaringType() == metadata.GetMethodDefinition(method).GetDeclaringType())) continue;
                var call = contract.Calls.FirstOrDefault(c => c.Site == (ulong)instruction.Offset);
                if (function)
                {
                    var args = instruction.Member.Kind == HandleKind.MethodSpecification
                        ? metadata.GetMethodSpecification((MethodSpecificationHandle)instruction.Member).DecodeSignature(boundNames, default) : [];
                    var site = new ExpansionSite(contract, instruction.Offset, target, boundNames.Method(instruction.Member)!);
                    foreach (var child in Visit(target, [.. path, site], [], [.. args], ownerArguments, null)) yield return child;
                    continue;
                }
                if (call == null) continue;
                Dictionary<string, (string DeclaringType, string Field, string FieldType)>? childFieldReads = inheritedFieldReads == null ? null : new(inheritedFieldReads, StringComparer.Ordinal);
                foreach (var f in contract.Fields)
                {
                    if (f.Access == Iced.Intel.OpAccess.Read && f.DeclaringType != null)
                    {
                        childFieldReads ??= new(StringComparer.Ordinal);
                        childFieldReads[f.Receiver + "." + f.Field] = (f.DeclaringType, f.Field, f.Type);
                    }
                }
                BoundArgument[] bound = instruction.Op == OpCodes.Newobj ? [ new(0, "receiver", "", new("receiver", names.GetTypeFromDefinition(metadata, definition.GetDeclaringType(), 0), Origin: $"new:{method}:{instruction.Offset}")), .. call.Arguments.Select(a => a with { Position = a.Position + 1 }) ] : call.Arguments;
                foreach (var child in Visit(target, [.. path, new(contract, instruction.Offset, target, call.Candidates.Single())], bound, call.GenericArguments, ownerArguments, childFieldReads)) yield return child;
            }
        }
    }
}

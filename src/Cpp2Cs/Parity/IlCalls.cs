using System.Collections.Immutable;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

record IlTokens(OpCode Op, EntityHandle Member, string? Text, int Integer);

static class IlCalls
{
    static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields().Select(f => (OpCode)f.GetValue(null)!).ToDictionary(op => op.Value);

    static List<IlTokens>? Read(MethodBodyBlock body, MetadataReader reader)
    {
        if (body.ExceptionRegions.Length != 0) return null;
        var il = body.GetILReader();
        List<IlTokens> values = [];
        while (il.RemainingBytes > 0)
        {
            int value = il.ReadByte();
            if (value == 0xfe) value = value << 8 | il.ReadByte();
            if (!Codes.TryGetValue(unchecked((short)value), out var op) || op == OpCodes.Jmp) return null;
            EntityHandle member = default;
            string? text = null;
            int integer = 0;
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineVar: case OperandType.ShortInlineI: integer = il.ReadByte(); break;
                case OperandType.InlineVar: integer = il.ReadUInt16(); break;
                case OperandType.InlineField: case OperandType.InlineMethod: case OperandType.InlineType: case OperandType.InlineTok: member = MetadataTokens.EntityHandle(il.ReadInt32()); break;
                case OperandType.InlineString: text = reader.GetUserString(MetadataTokens.UserStringHandle(il.ReadInt32() & 0xffffff)); break;
                case OperandType.InlineI: case OperandType.ShortInlineR: integer = il.ReadInt32(); break;
                case OperandType.InlineI8: case OperandType.InlineR: il.ReadInt64(); break;
                default: return null;
            }
            values.Add(new(op, member, text, integer));
            if (op.FlowControl is FlowControl.Throw or FlowControl.Return && il.RemainingBytes != 0) return null;
        }
        return values;
    }

    public static Finding[] Compare(MethodContract contract, ulong imageBase, PEReader pe, int token, RegistrationTable? table = null)
    {
        if (!contract.CompleteExtent || contract.OpaqueHandler) return [];
        var reader = pe.GetMetadataReader();
        var method = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(token & 0xffffff));
        if (method.RelativeVirtualAddress == 0 || Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader) is not { } il) return [];
        var names = new CallNames(reader);
        var calls = il.Where(i => i.Op == OpCodes.Call || i.Op == OpCodes.Callvirt || i.Op == OpCodes.Newobj).Select(i => names.Method(i.Member)).ToArray();
        var functions = il.Where(i => i.Op == OpCodes.Ldftn || i.Op == OpCodes.Ldvirtftn).Select(i => names.Method(i.Member)).ToArray();
        if (calls.Contains(null) || functions.Contains(null)) return [];
        List<Finding> findings = [];
        void Add(string code, string severity, ulong ip, string expected, string actual) => findings.Add(new(code, severity, $"0x{ip - imageBase:X8}", expected, actual, Reports.Digest(new[] { contract.Key, code, expected, actual }), false));
        bool stub = il.Count == 1 && il[0].Op == OpCodes.Ret || il.Count == 2 && il[^1].Op == OpCodes.Throw;
        foreach (var group in contract.Calls.Where(c => c.Candidates.Length == 1 && c.Result != null).GroupBy(c => c.Candidates[0].Split(" slot ", StringSplitOptions.None)[0]))
            if ((stub || calls.Length == 0) && !calls.Contains(group.Key)) Add("CALLEE_MISSING", stub ? "HIGH" : "MEDIUM", group.First().Site, group.Key, "absent");
        if (contract.Blocks.Length != 1 && table == null) return findings.ToArray();
        var expected = contract.Delegates.Where(d => d.Target != null).OrderBy(d => d.Site).ToArray();
        if (expected.Length == 0 && table == null || functions.Any(f => f!.Contains("::<", StringComparison.Ordinal))) return findings.ToArray();
        foreach (var group in expected.GroupBy(d => d.Method))
            if (!functions.Contains(group.Key)) Add("DELEGATE_MISSING", "HIGH", group.First().Site, group.Key, "absent");
        if ((table?.Entries ?? RegistrationOrder.Native(contract)) is { } native && RegistrationOrder.Managed(il, names, native) is { } managed && !native.SequenceEqual(managed))
            Add(native.Length == managed.Length ? "DELEGATE_ORDER_MISMATCH" : "DELEGATE_MISSING", "HIGH", contract.Entry, System.Text.Json.JsonSerializer.Serialize(native), System.Text.Json.JsonSerializer.Serialize(managed));
        return findings.ToArray();
    }
}

sealed class CallNames(MetadataReader reader) : ISignatureTypeProvider<string, (ImmutableArray<string> Class, ImmutableArray<string> Method)>
{
    string Image => reader.GetString(reader.GetModuleDefinition().Name);
    readonly HashSet<EntityHandle> path = [];
    string Owner(EntityHandle handle)
    {
        if (path.Count >= 128 || !path.Add(handle)) throw new InvalidDataException("Recursive managed type reference.");
        try
        {
            return handle.Kind switch
            {
                HandleKind.TypeDefinition => GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
                HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
                HandleKind.TypeSpecification => GetTypeFromSpecification(reader, default, (TypeSpecificationHandle)handle, 0),
                _ => "?"
            };
        }
        finally { path.Remove(handle); }
    }
    public (int Parameters, bool Instance)? Shape(EntityHandle handle)
    {
        if (handle.Kind == HandleKind.MethodSpecification) handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
        var signature = handle.Kind switch { HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)handle).Signature, HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)handle).Signature, _ => default };
        if (signature.IsNil) return null;
        var blob = reader.GetBlobReader(signature);
        var header = blob.ReadSignatureHeader();
        if (header.IsGeneric) blob.ReadCompressedInteger();
        return (blob.ReadCompressedInteger(), header.IsInstance);
    }
    public string? Field(EntityHandle handle)
    {
        if (handle.Kind != HandleKind.FieldDefinition) return null;
        var field = reader.GetFieldDefinition((FieldDefinitionHandle)handle);
        return $"{Image}!{Owner(field.GetDeclaringType())}::{reader.GetString(field.Name)}";
    }
    public string? Method(EntityHandle handle)
    {
        ImmutableArray<string> args = [];
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            var spec = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
            args = spec.DecodeSignature(this, default);
            handle = spec.Method;
        }
        EntityHandle owner;
        string name;
        System.Reflection.Metadata.MethodSignature<string> signature;
        if (handle.Kind == HandleKind.MethodDefinition)
        {
            var method = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            owner = method.GetDeclaringType(); name = reader.GetString(method.Name); signature = method.DecodeSignature(this, ([], args));
        }
        else if (handle.Kind == HandleKind.MemberReference)
        {
            var member = reader.GetMemberReference((MemberReferenceHandle)handle);
            owner = member.Parent; name = reader.GetString(member.Name); signature = member.DecodeMethodSignature(this, ([], args));
        }
        else return null;
        string image = Image;
        if (owner.Kind == HandleKind.TypeReference && reader.GetTypeReference((TypeReferenceHandle)owner).ResolutionScope is { Kind: HandleKind.AssemblyReference } scope) image = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name) + ".dll";
        return $"{image}!{Owner(owner)}::{name}{(args.Length == 0 ? "" : "<" + string.Join(',', args) + ">")}({string.Join(',', signature.ParameterTypes)})->{signature.ReturnType}";
    }
    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind)
    {
        var type = r.GetTypeDefinition(h); string ns = r.GetString(type.Namespace);
        return (type.IsNested ? Owner(type.GetDeclaringType()) + "+" : ns.Length == 0 ? "" : ns + ".") + r.GetString(type.Name);
    }
    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind)
    {
        var type = r.GetTypeReference(h); string ns = r.GetString(type.Namespace);
        return (type.ResolutionScope.Kind == HandleKind.TypeReference ? Owner(type.ResolutionScope) + "+" : ns.Length == 0 ? "" : ns + ".") + r.GetString(type.Name);
    }
    public string GetTypeFromSpecification(MetadataReader r, (ImmutableArray<string>, ImmutableArray<string>) c, TypeSpecificationHandle h, byte kind) => r.GetTypeSpecification(h).DecodeSignature(this, c);
    public string GetPrimitiveType(PrimitiveTypeCode code) => "System." + code;
    public string GetSZArrayType(string element) => element + "[]";
    public string GetArrayType(string element, ArrayShape shape) => element + "[" + new string(',', shape.Rank - 1) + "]";
    public string GetPointerType(string element) => element + "*";
    public string GetByReferenceType(string element) => element + "&";
    public string GetGenericInstantiation(string type, ImmutableArray<string> args) => type + "<" + string.Join(',', args) + ">";
    public string GetGenericTypeParameter((ImmutableArray<string> Class, ImmutableArray<string> Method) c, int i) => !c.Class.IsDefault && i < c.Class.Length ? c.Class[i] : "!" + i;
    public string GetGenericMethodParameter((ImmutableArray<string> Class, ImmutableArray<string> Method) c, int i) => !c.Method.IsDefault && i < c.Method.Length ? c.Method[i] : "!!" + i;
    public string GetModifiedType(string modifier, string type, bool required) => type;
    public string GetPinnedType(string type) => type;
    public string GetFunctionPointerType(System.Reflection.Metadata.MethodSignature<string> signature) => "?";
}

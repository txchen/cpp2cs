using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Cpp2Cs;

sealed class CallNames(MetadataReader reader, ImmutableArray<string> methodArguments = default, ImmutableArray<string> typeArguments = default) : ISignatureTypeProvider<string, (ImmutableArray<string> Class, ImmutableArray<string> Method)>
{
    string Image => reader.GetString(reader.GetModuleDefinition().Name);
    readonly HashSet<EntityHandle> path = [];
    public string Owner(EntityHandle handle)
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
    public (EntityHandle Type, ImmutableArray<string> Arguments) TypeInstance(EntityHandle type)
    {
        if (type.Kind != HandleKind.TypeSpecification) return (type, []);
        var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)type).Signature);
        if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance || blob.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle) return (type, []);
        var handle = blob.ReadTypeHandle();
        int count = blob.ReadCompressedInteger();
        if (count < 0 || count > blob.RemainingBytes) throw new BadImageFormatException("Invalid generic type argument count.");
        var decoder = new SignatureDecoder<string, (ImmutableArray<string>, ImmutableArray<string>)>(this, reader, (typeArguments, methodArguments));
        var args = ImmutableArray.CreateBuilder<string>(count);
        for (int i = 0; i < count; i++) args.Add(decoder.DecodeType(ref blob));
        return (handle, args.MoveToImmutable());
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
    public System.Reflection.Metadata.MethodSignature<string>? Signature(EntityHandle handle)
    {
        ImmutableArray<string> args = [];
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            var spec = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
            args = spec.DecodeSignature(this, default);
            handle = spec.Method;
        }
        return handle.Kind switch
        {
            HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)handle).DecodeSignature(this, ([], args)),
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)handle).DecodeMethodSignature(this, (TypeInstance(reader.GetMemberReference((MemberReferenceHandle)handle).Parent).Arguments, args)),
            _ => null
        };
    }
    public string? Field(EntityHandle handle)
    {
        if (handle.Kind != HandleKind.FieldDefinition) return null;
        var field = reader.GetFieldDefinition((FieldDefinitionHandle)handle);
        return $"{Image}!{Owner(field.GetDeclaringType())}::{reader.GetString(field.Name)}";
    }
    public string? Method(EntityHandle handle) => Method(handle, []);

    public string? Method(EntityHandle handle, ImmutableArray<string> args)
    {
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
            owner = member.Parent; name = reader.GetString(member.Name); signature = member.DecodeMethodSignature(this, (TypeInstance(owner).Arguments, args));
        }
        else return null;
        string image = TypeImage(owner);
        return $"{image}!{Owner(owner)}::{name}{(args.Length == 0 ? "" : "<" + string.Join(',', args) + ">")}({string.Join(',', signature.ParameterTypes)})->{signature.ReturnType}";
    }
    public string TypeImage(EntityHandle owner)
    {
        string image = Image;
        var reference = TypeInstance(owner).Type;
        for (int depth = 0; reference.Kind == HandleKind.TypeReference && reader.GetTypeReference((TypeReferenceHandle)reference).ResolutionScope.Kind == HandleKind.TypeReference; depth++)
        {
            if (depth >= 128) throw new BadImageFormatException("Recursive managed type reference.");
            reference = reader.GetTypeReference((TypeReferenceHandle)reference).ResolutionScope;
        }
        if (reference.Kind == HandleKind.TypeReference && reader.GetTypeReference((TypeReferenceHandle)reference).ResolutionScope is { Kind: HandleKind.AssemblyReference } scope) image = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name) + ".dll";
        return image;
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
    public string GetGenericTypeParameter((ImmutableArray<string> Class, ImmutableArray<string> Method) c, int i) => !c.Class.IsDefault && i < c.Class.Length ? c.Class[i] : !typeArguments.IsDefault && i < typeArguments.Length ? typeArguments[i] : "!" + i;
    public string GetGenericMethodParameter((ImmutableArray<string> Class, ImmutableArray<string> Method) c, int i) => !c.Method.IsDefault && i < c.Method.Length ? c.Method[i] : !methodArguments.IsDefault && i < methodArguments.Length ? methodArguments[i] : "!!" + i;
    public string GetModifiedType(string modifier, string type, bool required) => type;
    public string GetPinnedType(string type) => type + " pinned";
    public string GetFunctionPointerType(System.Reflection.Metadata.MethodSignature<string> signature) => $"method {signature.Header.CallingConvention} *({string.Join(',', signature.ParameterTypes)})->{signature.ReturnType}";
}

using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace Cpp2Cs;

sealed class CandidateIlHash(MetadataReader reader) : ISignatureTypeProvider<object, object?>
{
    readonly Dictionary<EntityHandle, object> identities = [];
    int depth;

    public static string Compute(PEReader pe, int token)
    {
        var reader = pe.GetMetadataReader();
        var names = new CandidateIlHash(reader);
        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var method = reader.GetMethodDefinition(handle);
        var parameters = method.GetParameters().Select(h =>
        {
            var parameter = reader.GetParameter(h);
            var value = parameter.GetDefaultValue();
            return new { parameter.SequenceNumber, parameter.Attributes, constant = value.IsNil ? null : names.Constant(value) };
        });
        var declaration = new { name = names.Identity(handle), method.Attributes, method.ImplAttributes, parameters,
            custom = names.Attributes(method.GetCustomAttributes()) };
        if (method.RelativeVirtualAddress == 0) return Reports.Digest(declaration);

        var block = pe.GetMethodBody(method.RelativeVirtualAddress);
        var body = CilBody.Read(block, reader);
        var locals = block.LocalSignature.IsNil ? [] : reader.GetStandaloneSignature(block.LocalSignature).DecodeLocalSignature(names, null);
        var instructions = body.Instructions.Select(i => new
        {
            i.Op.Value, i.Targets,
            operand = !i.Member.IsNil ? names.Identity(i.Member) : i.Text == null ? (object)i.Bits :
                Convert.ToHexString(MemoryMarshal.AsBytes(i.Text.AsSpan()))
        });
        var regions = block.ExceptionRegions.Select(r => new
        {
            r.Kind, r.TryOffset, r.TryLength, r.HandlerOffset, r.HandlerLength, r.FilterOffset,
            type = r.CatchType.IsNil ? null : names.Identity(r.CatchType)
        });
        return Reports.Digest(new { declaration, block.LocalVariablesInitialized, block.MaxStack, locals, instructions, regions });
    }

    public static string Type(MetadataReader reader, int token)
    {
        var names = new CandidateIlHash(reader);
        var handle = MetadataTokens.TypeDefinitionHandle(token & 0xffffff);
        var type = reader.GetTypeDefinition(handle);
        var fields = type.GetFields().Select(h =>
        {
            var field = reader.GetFieldDefinition(h);
            var value = field.GetDefaultValue();
            return new { field = names.Identity(h), field.Attributes, constant = value.IsNil ? null :
                reader.GetBlobBytes(reader.GetConstant(value).Value), custom = names.Attributes(field.GetCustomAttributes()) };
        });
        var properties = type.GetProperties().Select(h =>
        {
            var property = reader.GetPropertyDefinition(h);
            return new { name = reader.GetString(property.Name), signature = Signature(property.DecodeSignature(names, null)),
                attributes = names.Attributes(property.GetCustomAttributes()) };
        });
        return Reports.Digest(new { name = names.Identity(handle), type.Attributes, baseType = type.BaseType.IsNil ? null : names.Identity(type.BaseType),
            custom = names.Attributes(type.GetCustomAttributes()), fields, properties });
    }

    object Constant(ConstantHandle handle)
    {
        var constant = reader.GetConstant(handle);
        return new { constant.TypeCode, value = reader.GetBlobBytes(constant.Value) };
    }

    IEnumerable<object> Attributes(CustomAttributeHandleCollection handles) => handles.Select(h =>
    {
        var attribute = reader.GetCustomAttribute(h);
        return new { constructor = Identity(attribute.Constructor), value = reader.GetBlobBytes(attribute.Value) };
    });

    object Identity(EntityHandle handle)
    {
        if (identities.TryGetValue(handle, out var known)) return known;
        if (++depth > 128) throw new BadImageFormatException("Recursive CIL metadata reference.");
        object value = handle.Kind switch
        {
            HandleKind.TypeDefinition => Definition(reader.GetTypeDefinition((TypeDefinitionHandle)handle)),
            HandleKind.TypeReference => Reference(reader.GetTypeReference((TypeReferenceHandle)handle)),
            HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, null),
            HandleKind.MethodDefinition => Method(reader.GetMethodDefinition((MethodDefinitionHandle)handle)),
            HandleKind.MethodSpecification => Specification(reader.GetMethodSpecification((MethodSpecificationHandle)handle)),
            HandleKind.FieldDefinition => Field(reader.GetFieldDefinition((FieldDefinitionHandle)handle)),
            HandleKind.MemberReference => Member(reader.GetMemberReference((MemberReferenceHandle)handle)),
            HandleKind.StandaloneSignature => Signature(reader.GetStandaloneSignature((StandaloneSignatureHandle)handle).DecodeMethodSignature(this, null)),
            HandleKind.AssemblyReference => reader.GetAssemblyReference((AssemblyReferenceHandle)handle).GetAssemblyName().FullName,
            HandleKind.ModuleDefinition => reader.GetAssemblyDefinition().GetAssemblyName().FullName,
            HandleKind.ModuleReference => reader.GetString(reader.GetModuleReference((ModuleReferenceHandle)handle).Name),
            _ => throw new BadImageFormatException($"Unsupported CIL reference: {handle.Kind}.")
        };
        depth--;
        return identities[handle] = value;
    }

    object Definition(TypeDefinition type) => new
    {
        scope = type.IsNested ? Identity(type.GetDeclaringType()) : reader.GetAssemblyDefinition().GetAssemblyName().FullName,
        ns = reader.GetString(type.Namespace), name = reader.GetString(type.Name)
    };
    object Reference(TypeReference type) => new
    {
        scope = Identity(type.ResolutionScope), ns = reader.GetString(type.Namespace), name = reader.GetString(type.Name)
    };
    object Method(MethodDefinition method) => new
    {
        owner = Identity(method.GetDeclaringType()), name = reader.GetString(method.Name), signature = Signature(method.DecodeSignature(this, null))
    };
    object Field(FieldDefinition field) => new
    {
        owner = Identity(field.GetDeclaringType()), name = reader.GetString(field.Name), fieldType = field.DecodeSignature(this, null)
    };
    object Specification(MethodSpecification spec) => new { method = Identity(spec.Method), arguments = spec.DecodeSignature(this, null) };
    object Member(MemberReference member) => new
    {
        owner = Identity(member.Parent), name = reader.GetString(member.Name), kind = member.GetKind(),
        signature = member.GetKind() == MemberReferenceKind.Field ? member.DecodeFieldSignature(this, null) : Signature(member.DecodeMethodSignature(this, null))
    };
    static object Signature(MethodSignature<object> signature) => new
    {
        signature.Header.RawValue, signature.GenericParameterCount, signature.RequiredParameterCount, signature.ReturnType, signature.ParameterTypes
    };

    public object GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind) => new { kind, type = Identity(h) };
    public object GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind) => new { kind, type = Identity(h) };
    public object GetTypeFromSpecification(MetadataReader r, object? context, TypeSpecificationHandle h, byte kind) => new { kind, type = Identity(h) };
    public object GetPrimitiveType(PrimitiveTypeCode code) => code;
    public object GetSZArrayType(object element) => new { vector = element };
    public object GetArrayType(object element, ArrayShape shape) => new { element, shape.Rank, shape.Sizes, shape.LowerBounds };
    public object GetPointerType(object element) => new { pointer = element };
    public object GetByReferenceType(object element) => new { byRef = element };
    public object GetGenericInstantiation(object type, ImmutableArray<object> arguments) => new { type, arguments };
    public object GetGenericTypeParameter(object? context, int index) => new { typeParameter = index };
    public object GetGenericMethodParameter(object? context, int index) => new { methodParameter = index };
    public object GetModifiedType(object modifier, object type, bool required) => new { modifier, type, required };
    public object GetPinnedType(object element) => new { pinned = element };
    public object GetFunctionPointerType(MethodSignature<object> signature) => new { function = Signature(signature) };
}

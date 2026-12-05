using System.Reflection;
using System.Reflection.Metadata;

namespace Cpp2Cs;

record StorageDefinition(MetadataReader Reader, TypeDefinitionHandle Handle, bool Dummy = false);

static class StorageDeclarations
{
    internal static bool StorageFields(MetadataReader reader, TypeDefinition type, TypeRow owner, Metadata catalog, RuntimeTypes runtime, ImageRow image, int index, bool dummy, Func<int, StorageDefinition?>? resolve)
    {
        if (!type.GetLayout().IsDefault || type.GetFields().Count != owner.Fields.Count) return false;
        int n = 0;
        foreach (var h in type.GetFields())
        {
            var field = reader.GetFieldDefinition(h);
            var native = catalog.Fields[owner.Fields.Start + n];
            var signature = reader.GetBlobReader(field.Signature);
            if (signature.ReadByte() != 6 || !ReadType(ref signature, reader, catalog, runtime, native.Type, resolve, dummy) || signature.RemainingBytes != 0 || field.Attributes != (FieldAttributes)runtime.Attributes(native.Type) ||
                field.GetOffset() >= 0 || field.GetRelativeVirtualAddress() != 0 ||
                !field.GetMarshallingDescriptor().IsNil || !SameDefault(reader, field, catalog, runtime, owner.Fields.Start + n) || !Attributes(reader, field.GetCustomAttributes(), catalog, image, native.Token, dummy) ||
                !reader.StringComparer.Equals(field.Name, native.Name) ||
                !runtime.IsStaticField(native.Type) && runtime.FieldAt(index, (ulong)runtime.FieldOffset(index, n), false) != native) return false;
            n++;
        }
        return true;
    }

    static bool SameDefault(MetadataReader reader, FieldDefinition field, Metadata catalog, RuntimeTypes runtime, int index)
    {
        var handle = field.GetDefaultValue();
        if (!field.Attributes.HasFlag(FieldAttributes.Literal)) return handle.IsNil;
        if (handle.IsNil || !field.Attributes.HasFlag(FieldAttributes.Static)) return false;
        var expected = catalog.FieldDefaults.FirstOrDefault(d => d.Member == index);
        if (expected == null) return false;
        var constant = reader.GetConstant(handle);
        var value = reader.GetBlobReader(constant.Value).ReadConstant(constant.TypeCode);
        return (runtime.Default(expected), value) switch
        {
            (float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b),
            (double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b),
            (var a, var b) => Equals(a, b)
        };
    }

    internal static bool ReadType(ref BlobReader signature, MetadataReader reader, Metadata catalog, RuntimeTypes runtime, int native, Func<int, StorageDefinition?>? resolve = null, bool dummy = false)
    {
        return runtime.StorageSignature(native) is { } storage && ReadStorage(ref signature, reader, catalog, runtime, storage, true, resolve, dummy);
    }

    static bool ReadStorage(ref BlobReader signature, MetadataReader reader, Metadata catalog, RuntimeTypes runtime, StorageType storage, bool inline, Func<int, StorageDefinition?>? resolve, bool dummy)
    {
        if (signature.ReadByte() != storage.Code) return false;
        if (storage.Code is 0x1d or 0x14)
        {
            if (!ReadStorage(ref signature, reader, catalog, runtime, storage.Arguments![0], false, resolve, dummy)) return false;
            if (storage.Code == 0x1d) return true;
            if (signature.ReadCompressedInteger() != storage.Rank || signature.ReadCompressedInteger() != storage.Sizes!.Length) return false;
            foreach (int size in storage.Sizes)
                if (signature.ReadCompressedInteger() != size) return false;
            if (signature.ReadCompressedInteger() != storage.LowerBounds!.Length) return false;
            foreach (int bound in storage.LowerBounds)
                if (signature.ReadCompressedSignedInteger() != bound) return false;
            return true;
        }
        if (storage.Definition < 0) return true;
        var expected = catalog.Types[storage.Definition];
        bool value = (expected.Bits & 1) != 0;
        if (storage.Code != 0x15 && value != (storage.Code == 0x11)) return false;
        if (storage.Code == 0x15 && signature.ReadByte() != (value ? 0x11 : 0x12) || (expected.Container >= 0) != (storage.Code == 0x15)) return false;
        var handle = signature.ReadTypeHandle();
        if (!SameDefinition(reader, handle, catalog, runtime, storage.Definition, storage.Arguments?.Length ?? 0)) return false;
        if (inline && value)
        {
            var definition = handle.Kind == HandleKind.TypeDefinition ? new StorageDefinition(reader, (TypeDefinitionHandle)handle) : resolve?.Invoke(storage.Definition);
            if (definition == null || !SameDefinition(definition.Reader, definition.Handle, catalog, runtime, storage.Definition, storage.Arguments?.Length ?? 0) ||
                !InlineLayout(definition.Reader, definition.Handle, catalog, runtime, storage.Definition, handle.Kind == HandleKind.TypeDefinition ? dummy : definition.Dummy)) return false;
        }
        if (storage.Code != 0x15) return true;
        var args = storage.Arguments!;
        if (signature.ReadCompressedInteger() != args.Length) return false;
        foreach (var arg in args)
            if (!ReadStorage(ref signature, reader, catalog, runtime, arg, false, resolve, dummy)) return false;
        return true;
    }

    static bool SameDefinition(MetadataReader reader, EntityHandle handle, Metadata catalog, RuntimeTypes runtime, int index, int arity)
    {
        var identity = catalog.Assemblies[catalog.Images[catalog.TypeImages[index]].Assembly];
        for (int depth = 0; depth < 128; depth++)
        {
            var expected = catalog.Types[index];
            int parent = runtime.Declaring(index);
            if (handle.Kind == HandleKind.TypeDefinition)
            {
                var type = reader.GetTypeDefinition((TypeDefinitionHandle)handle);
                if (!reader.StringComparer.Equals(type.Name, expected.Name) || !reader.StringComparer.Equals(type.Namespace, expected.Namespace) ||
                    depth == 0 && type.GetGenericParameters().Count != arity || type.IsNested != (parent >= 0)) return false;
                if (parent < 0) return SameAssembly(reader.GetAssemblyDefinition().GetAssemblyName(), identity);
                handle = type.GetDeclaringType();
            }
            else if (handle.Kind == HandleKind.TypeReference)
            {
                var type = reader.GetTypeReference((TypeReferenceHandle)handle);
                if (!reader.StringComparer.Equals(type.Name, expected.Name) || !reader.StringComparer.Equals(type.Namespace, expected.Namespace)) return false;
                handle = type.ResolutionScope;
                if (parent < 0) return handle.Kind == HandleKind.AssemblyReference && SameAssembly(reader.GetAssemblyReference((AssemblyReferenceHandle)handle).GetAssemblyName(), identity);
                if (handle.Kind != HandleKind.TypeReference) return false;
            }
            else return false;
            index = parent;
        }
        return false;
    }

    static bool InlineLayout(MetadataReader reader, TypeDefinitionHandle handle, Metadata catalog, RuntimeTypes runtime, int index, bool dummy)
    {
        var native = catalog.Types[index];
        var type = reader.GetTypeDefinition(handle);
        bool enumeration = (native.Bits & 2) != 0;
        if (native.Container >= 0 || type.BaseType.Kind != HandleKind.TypeReference || (uint)type.Attributes != native.Flags ||
            type.GetFields().Count != native.Fields.Count || !type.GetLayout().IsDefault ||
            !Attributes(reader, type.GetCustomAttributes(), catalog, catalog.Images[catalog.TypeImages[index]], native.Token, dummy)) return false;
        var parent = reader.GetTypeReference((TypeReferenceHandle)type.BaseType);
        if (!reader.StringComparer.Equals(parent.Namespace, "System") || !reader.StringComparer.Equals(parent.Name, enumeration ? "Enum" : "ValueType") ||
            native.Parent < 0 || runtime.StorageSignature(native.Parent) is not { Definition: >= 0 } parentType ||
            !SameDefinition(reader, type.BaseType, catalog, runtime, parentType.Definition, 0)) return false;
        if (!enumeration && (type.Attributes & TypeAttributes.LayoutMask) != TypeAttributes.SequentialLayout) return false;
        int n = 0, offset = 0, alignment = 1;
        foreach (var h in type.GetFields())
        {
            var field = reader.GetFieldDefinition(h);
            var row = catalog.Fields[native.Fields.Start + n];
            if (!reader.StringComparer.Equals(field.Name, row.Name) || (ushort)field.Attributes != runtime.Attributes(row.Type) ||
                !field.GetMarshallingDescriptor().IsNil || field.GetOffset() >= 0 || field.GetRelativeVirtualAddress() != 0 ||
                !Attributes(reader, field.GetCustomAttributes(), catalog, catalog.Images[catalog.TypeImages[index]], row.Token, dummy)) return false;
            if (field.Attributes.HasFlag(FieldAttributes.Static))
            {
                if (!enumeration || !SameDefault(reader, field, catalog, runtime, native.Fields.Start + n) ||
                    runtime.StorageSignature(row.Type) is not { Code: 0x11, Definition: var self } || self != index) return false;
                var sig = reader.GetBlobReader(field.Signature);
                if (sig.ReadByte() != 6 || sig.ReadByte() != 0x11 || sig.ReadTypeHandle() != handle || sig.RemainingBytes != 0) return false;
            }
            else
            {
                if (reader.GetBlobBytes(field.Signature) is not [6, var code] || runtime.StorageSignature(row.Type)?.Code != code ||
                    enumeration && (row.Name != "value__" || runtime.Type(row.Type) != runtime.Type(native.Element))) return false;
                int size = code switch { 2 or 4 or 5 => 1, 3 or 6 or 7 => 2, 8 or 9 or 12 => 4, 10 or 11 or 13 => 8, _ => 0 };
                if (size == 0) return false;
                alignment = Math.Max(alignment, size);
                offset = (offset + size - 1) & -size;
                if (runtime.FieldOffset(index, n) != offset) return false;
                offset += size;
            }
            n++;
        }
        return offset > 0 && runtime.ValueSize(index) == ((offset + alignment - 1) & -alignment);
    }

    static bool SameAssembly(AssemblyName assembly, AssemblyRow identity)
    {
        var key = assembly.GetPublicKeyToken();
        return assembly.Name == identity.Name && assembly.Version == identity.Version && (assembly.CultureName ?? "") == identity.Culture &&
            (key is not { Length: > 0 } ? 0UL : System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(key)) == identity.PublicKeyToken;
    }

    internal static IEnumerable<CustomAttributeHandle> VisibleAttributes(MetadataReader reader, CustomAttributeHandleCollection attributes, bool dummy)
    {
        if (!dummy) return attributes;
        return attributes.Where(h =>
        {
            var constructor = reader.GetCustomAttribute(h).Constructor;
            var owner = constructor.Kind == HandleKind.MethodDefinition
                ? reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType()
                : reader.GetMemberReference((MemberReferenceHandle)constructor).Parent;
            return owner.Kind switch
            {
                HandleKind.TypeDefinition => !reader.StringComparer.Equals(reader.GetTypeDefinition((TypeDefinitionHandle)owner).Namespace, "Il2CppDummyDll"),
                HandleKind.TypeReference => !reader.StringComparer.Equals(reader.GetTypeReference((TypeReferenceHandle)owner).Namespace, "Il2CppDummyDll"),
                _ => true
            };
        });
    }

    internal static bool Attributes(MetadataReader reader, CustomAttributeHandleCollection attributes, Metadata catalog, ImageRow image, uint token, bool dummy)
    {
        var visible = VisibleAttributes(reader, attributes, dummy).Take(2).ToArray();
        if (!catalog.HasCustomAttributes(image, token)) return visible.Length == 0;
        if (catalog.MarkerConstructor(image, token) is not int index) return false;
        if (dummy && visible.Length == 0) return true;
        if (visible.Length != 1) return false;
        var ctor = catalog.Methods[index];
        var native = catalog.Types[ctor.Owner];
        if (native.Container >= 0 || native.Declaring >= 0) return false;
        var identity = catalog.Assemblies[catalog.Images[catalog.TypeImages[ctor.Owner]].Assembly];
        var attribute = reader.GetCustomAttribute(visible[0]);
        if (!reader.GetBlobBytes(attribute.Value).AsSpan().SequenceEqual((ReadOnlySpan<byte>)[1, 0, 0, 0])) return false;
        System.Reflection.AssemblyName assembly;
        StringHandle name, space, methodName;
        BlobHandle signature;
        if (attribute.Constructor.Kind == HandleKind.MemberReference)
        {
            var member = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (member.Parent.Kind != HandleKind.TypeReference) return false;
            var type = reader.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (type.ResolutionScope.Kind != HandleKind.AssemblyReference) return false;
            assembly = reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).GetAssemblyName();
            (name, space, methodName, signature) = (type.Name, type.Namespace, member.Name, member.Signature);
        }
        else if (attribute.Constructor.Kind == HandleKind.MethodDefinition)
        {
            var method = reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor);
            var type = reader.GetTypeDefinition(method.GetDeclaringType());
            if (type.IsNested) return false;
            assembly = reader.GetAssemblyDefinition().GetAssemblyName();
            (name, space, methodName, signature) = (type.Name, type.Namespace, method.Name, method.Signature);
        }
        else return false;
        return SameAssembly(assembly, identity) && reader.StringComparer.Equals(name, native.Name) && reader.StringComparer.Equals(space, native.Namespace) && reader.StringComparer.Equals(methodName, ".ctor") &&
            reader.GetBlobBytes(signature).AsSpan().SequenceEqual((ReadOnlySpan<byte>)[0x20, 0, 1]);
    }
}

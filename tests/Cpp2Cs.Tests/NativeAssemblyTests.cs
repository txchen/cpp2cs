using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

public class NativeAssemblyTests
{
    [Fact]
    public void PreserveGenericOwnersConstraintsAndThrowingBody()
    {
        var sample = new BinarySample();
        sample.Generic(16, 88, false);
        sample.Set(12, 8, 1 << 16);
        sample.Tables[13].AddRange(BinarySample.Words(2));
        sample.Set(21, 20, sample.Name("en"));
        sample.Set(21, 40, 2);
        sample.Read((pe, catalog) =>
        {
            var runtime = new RuntimeTypes(pe, catalog, Registrations.Find(pe, catalog));
            byte[] Emit() => NativeAssembly.Emit(catalog.Images[0], catalog, runtime);
            var bytes = Emit();
            Assert.Equal(bytes, Emit());
            using var output = new PEReader(new MemoryStream(bytes));
            var reader = output.GetMetadataReader();
            Assert.Equal("en", reader.GetString(reader.GetAssemblyDefinition().Culture));
            Assert.Equal(new Version(2, 0, 0, 0), reader.GetAssemblyDefinition().Version);
            var method = reader.GetMethodDefinition(Assert.Single(reader.MethodDefinitions));
            Assert.Equal(new byte[] { 0x10, 1, 1, 0x1e, 0, 0x1d, 0x13, 0 }, reader.GetBlobBytes(method.Signature));
            Assert.Equal(new byte[] { 0x14, 0x7a }, output.GetMethodBody(method.RelativeVirtualAddress).GetILBytes());
            var owner = reader.GetTypeDefinition(method.GetDeclaringType());
            var formal = reader.GetGenericParameter(Assert.Single(owner.GetGenericParameters()));
            var constraint = reader.GetGenericParameterConstraint(Assert.Single(formal.GetConstraints()));
            Assert.Equal(owner.BaseType, constraint.Type);
            Assert.Single(method.GetGenericParameters());
            return 0;
        });
    }

    [Fact]
    public void DeriveWriteOnlyIndexerSignatureFromAbstractSetter()
    {
        var sample = new BinarySample();
        sample.Set(19, 28, (int)(TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract));
        sample.Set(19, 16, -1);
        sample.Set(5, 0, sample.Name("set_Item"));
        sample.Set(5, 8, 3);
        sample.Set(5, 12, 0);
        sample.Set(5, 24, 0x0dc6);
        sample.Tables[5][30] = 2;
        sample.Tables[4].AddRange(BinarySample.Words(sample.Name("Item"), -1, 0, (int)PropertyAttributes.SpecialName, 0x17000009));
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("index"), 0x08000003, 0, sample.Name("value"), 0x08000008, 2));
        sample.Set(19, 64, 0x10003);
        sample.Set(19, 68, 1 << 16);
        sample.Tables[3].AddRange(BinarySample.Words(sample.Name("Changed"), 2, 1, 2, -1, 0x14000001));
        foreach (var (i, name) in new[] { "add_Changed", "remove_Changed" }.Index())
        {
            sample.Tables[5].AddRange(sample.Tables[5].Take(32).ToArray());
            int row = (i + 1) * 32;
            sample.Set(5, row, sample.Name(name));
            sample.Set(5, row + 12, 2 + i);
            sample.Set(5, row + 20, 0x06000002 + i);
            sample.Tables[5][row + 30] = 1;
            sample.Tables[10].AddRange(BinarySample.Words(sample.Name("handler"), 0x08000009 + i, 2));
        }
        sample.Pointer(360, 416);
        sample.Data(416, 0, 0, 0x010000);
        sample.Read((pe, catalog) =>
        {
            var runtime = new RuntimeTypes(pe, catalog, new(0, 0, pe.Base + 8192 + 336, 4, 0, 0, [], [], [], [], 30, 0, 0));
            using var output = new PEReader(new MemoryStream(NativeAssembly.Emit(catalog.Images[0], catalog, runtime)));
            var reader = output.GetMetadataReader();
            var property = reader.GetPropertyDefinition(Assert.Single(reader.PropertyDefinitions));
            Assert.Equal(PropertyAttributes.SpecialName, property.Attributes);
            Assert.Equal(new byte[] { 0x28, 1, 0x1c, 0x0d }, reader.GetBlobBytes(property.Signature));
            Assert.True(property.GetAccessors().Getter.IsNil);
            var accessors = reader.GetEventDefinition(Assert.Single(reader.EventDefinitions)).GetAccessors();
            Assert.Equal("add_Changed", reader.GetString(reader.GetMethodDefinition(accessors.Adder).Name));
            Assert.Equal("remove_Changed", reader.GetString(reader.GetMethodDefinition(accessors.Remover).Name));
            var setter = reader.GetMethodDefinition(property.GetAccessors().Setter);
            Assert.Equal(0, setter.RelativeVirtualAddress);
            Assert.Equal(new byte[] { 0x20, 2, 1, 0x0d, 0x1c }, reader.GetBlobBytes(setter.Signature));
            return 0;
        });
    }

    [Fact]
    public void PreserveFieldDataAndExplicitValueLayout()
    {
        var sample = new BinarySample();
        sample.Set(19, 28, (int)(TypeAttributes.Public | TypeAttributes.ExplicitLayout));
        sample.Set(19, 68, 2);
        sample.Set(19, 80, 1 | (3 << 13));
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("Data"), 1, 0x04000003, sample.Name("Part"), 3, 0x04000007));
        sample.Tables[7].AddRange(BinarySample.Words(0, 1, 0));
        sample.Tables[8].AddRange([1, 2, 3, 4, 5, 6, 7, 8]);
        sample.Data(304, 24);
        sample.Data(368, 0, 0, 0x110116);
        sample.Pointer(360, 416);
        sample.Data(416, 0, 0, 0x060006);
        sample.Read((pe, catalog) =>
        {
            var runtime = new RuntimeTypes(pe, catalog, new(pe.Base + 8192 + 128, 0, pe.Base + 8192 + 336, 4, 0, 0, [], [], [], [[0, 18]], 30, 0, 0, TypeSizes: pe.Base + 8192 + 288));
            using var output = new PEReader(new MemoryStream(NativeAssembly.Emit(catalog.Images[0], catalog, runtime)));
            var reader = output.GetMetadataReader();
            var type = reader.GetTypeDefinition(reader.TypeDefinitions.Last());
            Assert.Equal(8, type.GetLayout().Size);
            Assert.Equal(4, type.GetLayout().PackingSize);
            var fields = type.GetFields().Select(reader.GetFieldDefinition).ToArray();
            Assert.True(fields[0].GetDefaultValue().IsNil);
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, output.GetSectionData(fields[0].GetRelativeVirtualAddress()).GetContent(0, 8).ToArray());
            Assert.Equal(2, fields[1].GetOffset());
            return 0;
        });
    }

    [Fact]
    public void InterleaveFieldAndParameterConstantsByCodedParent()
    {
        var sample = new BinarySample();
        sample.Set(19, 68, 2);
        sample.Set(5, 12, 0);
        sample.Tables[5][30] = 1;
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("limit"), 0x08000001, 3));
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("Low"), 4, 0x04000001, sample.Name("High"), 4, 0x04000002));
        sample.Tables[6].AddRange(BinarySample.Words(0, 3, 8));
        sample.Tables[7].AddRange(BinarySample.Words(0, 4, 0, 1, 4, 4));
        sample.Tables[8].AddRange(BinarySample.Words(10, 30, 20));
        foreach (var (i, offset) in new[] { 264, 368, 384, 416, 432 }.Index()) sample.Pointer(640 + 8 * i, offset);
        sample.Data(416, 0, 0, 0x081010);
        sample.Data(432, 0, 0, 0x088056);
        sample.Read((pe, catalog) =>
        {
            var runtime = new RuntimeTypes(pe, catalog, new(0, 0, pe.Base + 8192 + 640, 5, 0, 0, [], [], [], [], 30, 0, 0));
            using var output = new PEReader(new MemoryStream(NativeAssembly.Emit(catalog.Images[0], catalog, runtime)));
            var reader = output.GetMetadataReader();
            var fields = reader.FieldDefinitions.Select(reader.GetFieldDefinition).ToArray();
            var parameter = reader.GetParameter(Assert.Single(reader.GetMethodDefinition(Assert.Single(reader.MethodDefinitions)).GetParameters()));
            ConstantHandle[] ordered = [fields[0].GetDefaultValue(), parameter.GetDefaultValue(), fields[1].GetDefaultValue()];
            Assert.Equal(Enumerable.Range(1, 3).Select(MetadataTokens.ConstantHandle), ordered);
            Assert.Equal([10, 20, 30], ordered.Select(h => reader.GetBlobReader(reader.GetConstant(h).Value).ReadInt32()));
            return 0;
        });
    }

    [Fact]
    public void UseForeignConstructorSignatureAndOriginalAttributeParentToken()
    {
        var sample = new BinarySample(31);
        sample.Set(19, 84, 0x02000007);
        sample.Tables[19].AddRange(sample.Tables[19].ToArray());
        sample.Set(19, 88, sample.Name("LabelAttribute"));
        sample.Set(19, 124, 1);
        sample.Tables[20].AddRange(sample.Tables[20].ToArray());
        sample.Set(20, 40, sample.Name("Labels.dll"));
        sample.Set(20, 44, 1);
        sample.Set(20, 48, 1);
        sample.Tables[21].AddRange(sample.Tables[21].ToArray());
        sample.Set(21, 64, 1);
        sample.Set(21, 80, sample.Name("Labels"));
        sample.Tables[5].AddRange(sample.Tables[5].ToArray());
        sample.Set(5, 32, sample.Name(".ctor"));
        sample.Set(5, 36, 1);
        sample.Set(5, 40, 0);
        sample.Set(5, 56, 0x1886);
        sample.Data(272, 0x010000);
        sample.Set(20, 32, 0);
        sample.Set(20, 36, 2);
        sample.Tables[24].AddRange([1, 1, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 0, 0]);
        sample.Tables[25].AddRange(BinarySample.Words(0x02000007, 0, 0x06000001, 8));
        sample.Read((pe, catalog) =>
        {
            var runtime = new RuntimeTypes(pe, catalog, new(0, 0, pe.Base + 8192 + 336, 3, 0, 0, [], [], [], [], 29, 0, 0));
            using var output = new PEReader(new MemoryStream(NativeAssembly.Emit(catalog.Images[0], catalog, runtime)));
            var reader = output.GetMetadataReader();
            var method = reader.GetMethodDefinition(Assert.Single(reader.MethodDefinitions));
            Assert.Equal(reader.CustomAttributes.First(), Assert.Single(method.GetCustomAttributes()));
            var type = reader.GetTypeDefinition(reader.TypeDefinitions.Last());
            Assert.Equal(reader.CustomAttributes.Last(), Assert.Single(type.GetCustomAttributes()));
            var attribute = reader.GetCustomAttribute(reader.CustomAttributes.Last());
            Assert.Equal(reader.TypeDefinitions.Last(), (TypeDefinitionHandle)attribute.Parent);
            var ctor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            Assert.Equal(".ctor", reader.GetString(ctor.Name));
            Assert.Equal(new byte[] { 0x20, 0, 1 }, reader.GetBlobBytes(ctor.Signature));
            var owner = reader.GetTypeReference((TypeReferenceHandle)ctor.Parent);
            Assert.Equal("LabelAttribute", reader.GetString(owner.Name));
            Assert.Equal("Labels", reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)owner.ResolutionScope).Name));
            return 0;
        });
    }
}

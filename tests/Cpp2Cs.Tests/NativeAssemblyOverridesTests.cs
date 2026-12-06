using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

public class NativeAssemblyOverridesTests
{
    [Theory]
    [InlineData(0x60000003u, true, false)]
    [InlineData(0xc0000001u, true, true)]
    [InlineData(0x60000003u, false, false)]
    public void JoinInterfaceSlotToLocalBody(uint entry, bool explicitBody, bool constructed)
    {
        var s = new BinarySample();
        s.Tables[19].AddRange(s.Tables[19].ToArray());
        s.Set(19, 0, s.Name("IReader"));
        s.Set(19, 16, -1);
        s.Set(19, 28, 0xa1);
        s.Set(19, 88, s.Name("Reader"));
        s.Set(19, 96, 3);
        s.Set(19, 116, 1);
        s.Set(19, 124, 1);
        s.Set(19, 160, 2 << 16);
        s.Set(19, 164, 1 << 16 | 1);
        s.Set(19, 172, 0x02000002);
        s.Set(20, 12, 2);
        s.Tables[5].AddRange(s.Tables[5].ToArray());
        s.Set(5, 24, 0x5c6);
        s.Set(5, 28, 0);
        s.Set(5, 32, s.Name(explicitBody ? "ReadValue" : "Read"));
        s.Set(5, 36, 1);
        s.Set(5, 52, 0x06000002);
        s.Set(5, 56, explicitBody ? 0x1e1 : 0x1e6);
        s.Set(5, 60, 1);
        int contract = constructed ? 4 : 1;
        s.Tables[16].AddRange(BinarySample.Words(contract));
        s.Tables[17].AddRange(BinarySample.Words(0, unchecked((int)entry)));
        s.Tables[18].AddRange(BinarySample.Words(contract, 1));
        int[] descriptors = [264, 368, 384, 400, 416, 512];
        foreach (var (i, address) in descriptors.Index()) s.Pointer(640 + 8 * i, address);
        if (constructed)
        {
            s.Tables[19].AddRange(s.Tables[19].Skip(88).ToArray());
            s.Set(19, 176, s.Name("SecondReader"));
            s.Set(19, 212, 2);
            s.Set(19, 228, 1);
            s.Set(19, 232, 2);
            s.Set(19, 236, 1);
            s.Set(19, 260, 0x02000003);
            s.Set(20, 12, 3);
            s.Tables[5].AddRange(s.Tables[5].Skip(32).ToArray());
            s.Set(5, 68, 2);
            s.Set(5, 84, 0x06000003);
            s.Tables[16].AddRange(BinarySample.Words(contract));
            s.Tables[17].AddRange(BinarySample.Words(0, 0x60000005));
            s.Tables[18].AddRange(BinarySample.Words(contract, 1));
            s.Set(19, 0, s.Name("IReader`1"));
            s.Set(19, 24, 0);
            s.Set(5, 8, 5);
            s.Tables[14].AddRange(BinarySample.Words(0, 1, 0, 0));
            s.Tables[12].AddRange(BinarySample.Words(0, s.Name("T"), 65535, 0));
            s.Pointer(416, 448);
            s.Data(424, 0x150000);
            s.Pointer(448, 368);
            s.Pointer(456, 480);
            s.Word(480, 1);
            s.Pointer(488, 504);
            s.Pointer(504, 264);
            s.Data(512, 0, 0, 0x130000);
        }
        s.Data(400, 1, 0, 0x120000);
        s.Read((pe, catalog) =>
        {
            var runtime = new RuntimeTypes(pe, catalog, new(0, 0, pe.Base + 8192 + 640, 6, 0, 0, [new(1, -1, -1)], [], [], [], 29, 0, 0));
            using var output = new PEReader(new MemoryStream(NativeAssembly.Emit(catalog.Images[0], catalog, runtime)));
            var reader = output.GetMetadataReader();
            var owner = reader.GetTypeDefinition(reader.TypeDefinitions.Last());
            var rows = owner.GetMethodImplementations();
            if (!explicitBody) Assert.Empty(rows);
            else
            {
                var row = reader.GetMethodImplementation(Assert.Single(rows));
                Assert.Equal(reader.MethodDefinitions.Last(), (MethodDefinitionHandle)row.MethodBody);
                if (constructed)
                {
                    var first = reader.GetTypeDefinition(reader.TypeDefinitions.ElementAt(2));
                    Assert.Equal(row.MethodDeclaration, reader.GetMethodImplementation(Assert.Single(first.GetMethodImplementations())).MethodDeclaration);
                    Assert.Single(reader.MemberReferences);
                    Assert.Equal(1, reader.GetTableRowCount(TableIndex.TypeSpec));
                    var declaration = reader.GetMemberReference((MemberReferenceHandle)row.MethodDeclaration);
                    Assert.Equal("Read", reader.GetString(declaration.Name));
                    Assert.Equal(new byte[] { 0x20, 0, 0x13, 0 }, reader.GetBlobBytes(declaration.Signature));
                    var contractType = reader.GetTypeSpecification((TypeSpecificationHandle)declaration.Parent);
                    Assert.Equal(new byte[] { 0x15, 0x12, 8, 1, 13 }, reader.GetBlobBytes(contractType.Signature));
                }
                else Assert.Equal(reader.MethodDefinitions.First(), (MethodDefinitionHandle)row.MethodDeclaration);
            }
            return 0;
        });
    }
}

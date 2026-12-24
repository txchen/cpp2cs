using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

public class NativeAssemblyOverridesTests
{
    [Theory]
    [InlineData(0, true, false)]
    [InlineData(0, true, true)]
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
        if (entry == 0)
        {
            s.Tables[18].Clear();
            for (int i = 1; i < s.Tables[19].Count / 88; i++)
            {
                s.Set(19, i * 88 + 16, -1);
                s.Set(19, i * 88 + 28, 0xa1);
                s.Set(19, i * 88 + 60, 0);
                s.Set(19, i * 88 + 76, 1);
                s.Set(5, i * 32, s.Name(constructed ? "IReader<T>.Read" : "IReader.Read"));
                s.Set(5, i * 32 + 24, 0xe1);
                if (!constructed) continue;
                s.Set(19, i * 88 + 24, i);
                s.Tables[14].AddRange(BinarySample.Words(i, 1, 0, i));
                s.Tables[12].AddRange(BinarySample.Words(i, s.Name("T"), 65535, 0));
                s.Set(5, i * 32 + 8, 5);
                s.Pointer(504, 512);
            }
        }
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
                    Assert.Equal(entry == 0 ? new byte[] { 0x15, 0x12, 8, 1, 0x13, 0 } : [0x15, 0x12, 8, 1, 13], reader.GetBlobBytes(contractType.Signature));
                }
                else Assert.Equal(reader.MethodDefinitions.First(), (MethodDefinitionHandle)row.MethodDeclaration);
            }
            return 0;
        });
    }

    [Theory]
    [InlineData(false, "Outer.IReader.Read")]
    [InlineData(true, "Outer<T>.IReader<U>.Read")]
    public void JoinNestedInterfaceToItsDefaultImplementation(bool generic, string methodName)
    {
        var s = new BinarySample();
        s.Tables[19].Clear();
        s.Tables[19].AddRange(BinarySample.Words(s.Name(generic ? "Outer`1" : "Outer"), 0, 1, -1, -1, -1,
            generic ? 0 : -1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0x02000001));
        s.Tables[19].AddRange(BinarySample.Words(s.Name(generic ? "IReader`1" : "IReader"), 0, 2, 1, -1, -1,
            generic ? 1 : -1, 0xa2, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0x02000002));
        s.Tables[19].AddRange(BinarySample.Words(s.Name(generic ? "IView`2" : "IView"), 0, 3, -1, -1, -1,
            generic ? 2 : -1, 0xa1, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0x02000003));
        s.Set(20, 12, 3);
        s.Tables[15].AddRange(BinarySample.Words(1));
        s.Tables[16].AddRange(BinarySample.Words(generic ? 4 : 2));
        s.Set(5, 4, 1);
        s.Set(5, 24, 0x5c6);
        s.Tables[5].AddRange(BinarySample.Words(s.Name(methodName), 2, 0, -1, -1, 0x06000002, 0xe1, 0xffff));
        int[] descriptors = [264, 368, 384, 400, 416];
        foreach (var (i, address) in descriptors.Index()) s.Pointer(640 + 8 * i, address);
        s.Data(384, 1, 0, 0x120000);
        s.Data(400, 2, 0, 0x120000);
        if (generic)
        {
            s.Tables[14].AddRange(BinarySample.Words(0, 1, 0, 0, 1, 2, 0, 1, 2, 2, 0, 3));
            for (int i = 0; i < 3; i++)
            {
                s.Tables[12].AddRange(BinarySample.Words(i, s.Name("T"), 65535, 0));
                if (i != 0) s.Tables[12].AddRange(BinarySample.Words(i, s.Name("U"), 65535, 1));
            }
            s.Pointer(416, 448);
            s.Data(424, 0x150000);
            s.Pointer(448, 384);
            s.Pointer(456, 480);
            s.Word(480, 2);
            s.Pointer(488, 504);
            s.Pointer(504, 528);
            s.Pointer(512, 544);
            s.Data(528, 3, 0, 0x130000);
            s.Data(544, 4, 0, 0x130000);
        }
        s.Read((pe, catalog) =>
        {
            var runtime = new RuntimeTypes(pe, catalog, new(0, 0, pe.Base + 8192 + 640, 5, 0, 0, [], [], [], [], 29, 0, 0));
            using var output = new PEReader(new MemoryStream(NativeAssembly.Emit(catalog.Images[0], catalog, runtime)));
            var reader = output.GetMetadataReader();
            var owner = reader.GetTypeDefinition(reader.TypeDefinitions.Last());
            var row = reader.GetMethodImplementation(Assert.Single(owner.GetMethodImplementations()));
            Assert.Equal(reader.MethodDefinitions.Last(), (MethodDefinitionHandle)row.MethodBody);
            if (generic) Assert.Equal("Read", reader.GetString(reader.GetMemberReference((MemberReferenceHandle)row.MethodDeclaration).Name));
            else Assert.Equal(reader.MethodDefinitions.First(), (MethodDefinitionHandle)row.MethodDeclaration);
            return 0;
        });
    }

    [Fact]
    public void CrossImageInterfaceOverrideReadsIsReadOnlyParameterFromDeclaringImage()
    {
        var s = new BinarySample(version: 29);
        // Type 0 (Image 0): System.Runtime.CompilerServices.IsReadOnlyAttribute with .ctor (method 0)
        // Type 1 (Image 0): IReader`1 with Read(in double value) (method 1, param 0 token 0x08000001 with IsReadOnlyAttribute in Image 0)
        // Type 2 (Image 1): Reader : IReader<double> with explicit ReadValue(in double value) (method 2, param 1 token 0x08000001, NO attributes in Image 1)
        s.Tables[19].AddRange(s.Tables[19].ToArray());
        s.Tables[19].AddRange(s.Tables[19].Take(88).ToArray());
        // Type 0: IsReadOnlyAttribute
        s.Set(19, 0, s.Name("IsReadOnlyAttribute"));
        s.Set(19, 4, s.Name("System.Runtime.CompilerServices"));
        s.Set(19, 8, 1);
        s.Set(19, 16, -1);
        s.Set(19, 28, 1);
        s.Set(19, 36, 0);
        s.Set(19, 64, 1);
        s.Set(19, 84, 0x02000001);
        // Type 1: IReader`1
        s.Set(19, 88, s.Name("IReader`1"));
        s.Set(19, 88 + 4, 0);
        s.Set(19, 88 + 8, 2);
        s.Set(19, 88 + 16, -1);
        s.Set(19, 88 + 24, 0);
        s.Set(19, 88 + 28, 0xa1);
        s.Set(19, 88 + 36, 1);
        s.Set(19, 88 + 64, 1);
        s.Set(19, 88 + 84, 0x02000002);
        // Type 2: Reader (in Image 1)
        s.Set(19, 176, s.Name("Reader"));
        s.Set(19, 176 + 4, 0);
        s.Set(19, 176 + 8, 3);
        s.Set(19, 176 + 16, -1);
        s.Set(19, 176 + 24, -1);
        s.Set(19, 176 + 28, 1);
        s.Set(19, 176 + 36, 2);
        s.Set(19, 176 + 52, 0);
        s.Set(19, 176 + 56, 0);
        s.Set(19, 176 + 60, 0);
        s.Set(19, 176 + 64, 1);
        s.Set(19, 176 + 72, 2 << 16);
        s.Set(19, 176 + 76, 1 << 16 | 1);
        s.Set(19, 176 + 84, 0x02000001);

        // Image 0 (Types 0..1, 1 attribute range) and Image 1 (Type 2, 0 attributes)
        s.Tables[20].AddRange(s.Tables[20].ToArray());
        s.Set(20, 0, s.Name("Contracts.dll"));
        s.Set(20, 8, 0); s.Set(20, 12, 2); s.Set(20, 32, 0); s.Set(20, 36, 1);
        s.Set(20, 40, s.Name("Impl.dll"));
        s.Set(20, 44, 1); s.Set(20, 48, 2); s.Set(20, 52, 1); s.Set(20, 72, 1); s.Set(20, 76, 0);
        s.Tables[21].AddRange(s.Tables[21].ToArray());
        s.Set(21, 0, 0); s.Set(21, 4, 0x20000001); s.Set(21, 16, s.Name("Contracts"));
        s.Set(21, 64, 1); s.Set(21, 68, 0x20000001); s.Set(21, 80, s.Name("Impl"));

        // Methods: 0 = IsReadOnlyAttribute..ctor, 1 = IReader`1.Read(in double), 2 = Reader.ReadValue(in double)
        s.Tables[5].AddRange(s.Tables[5].ToArray());
        s.Tables[5].AddRange(s.Tables[5].Take(32).ToArray());
        s.Set(5, 0, s.Name(".ctor")); s.Set(5, 4, 0); s.Set(5, 8, 5); s.Set(5, 20, 0x06000001); s.Set(5, 24, 0x1886); s.Set(5, 28, 0x0000ffff);
        s.Set(5, 32, s.Name("Read")); s.Set(5, 36, 1); s.Set(5, 40, 5); s.Set(5, 44, 0); s.Set(5, 52, 0x06000002); s.Set(5, 56, 0x5c6); s.Set(5, 60, 0x00010000);
        s.Set(5, 64, s.Name("ReadValue")); s.Set(5, 68, 2); s.Set(5, 72, 5); s.Set(5, 76, 1); s.Set(5, 84, 0x06000001); s.Set(5, 88, 0x1e1); s.Set(5, 92, 0x00010001);

        // Parameters: 0 (on IReader`1.Read) token 0x08000001 type 6 (double&), 1 (on Reader.ReadValue) token 0x08000001 type 6 (double&)
        s.Tables[10].AddRange(BinarySample.Words(s.Name("value"), 0x08000001, 6));
        s.Tables[10].AddRange(BinarySample.Words(s.Name("value"), 0x08000001, 6));

        // Generics: IReader`1<T>
        s.Tables[14].AddRange(BinarySample.Words(1, 1, 0, 0));
        s.Tables[12].AddRange(BinarySample.Words(0, s.Name("T"), 65535, 0));

        // Interface impl & vtable on Reader (Type 2) -> IReader<double> (type index 4)
        s.Tables[16].AddRange(BinarySample.Words(4));
        s.Tables[17].AddRange(BinarySample.Words(0, unchecked((int)0x60000005)));
        s.Tables[18].AddRange(BinarySample.Words(4, 1));

        // Attributes (v29): token 0x08000001 in Image 0 has 1 attribute: method 0 (IsReadOnlyAttribute..ctor), 0 args, 0 fields, 0 props
        s.Tables[24].AddRange([1, 0, 0, 0, 0, 0, 0, 0]);
        s.Tables[25].AddRange(BinarySample.Words(0x08000001, 0, 0, s.Tables[24].Count));

        // Type descriptors: 0=double(264), 1=IsReadOnlyAttribute(368), 2=IReader`1(384), 3=Reader(400), 4=IReader<double>(416), 5=void(512), 6=double&(528)
        int[] descriptors = [264, 368, 384, 400, 416, 512, 528];
        foreach (var (i, address) in descriptors.Index()) s.Pointer(640 + 8 * i, address);
        s.Data(368, 0, 0, 0x120000);
        s.Data(384, 1, 0, 0x120000);
        s.Data(400, 2, 0, 0x120000);
        s.Pointer(416, 448); s.Data(424, 0x150000);
        s.Pointer(448, 384); s.Pointer(456, 480);
        s.Word(480, 1); s.Pointer(488, 504); s.Pointer(504, 264);
        s.Data(512, 0, 0, 0x010000); // void
        s.Pointer(528, 264); s.Data(536, 0x200d0001); // double byref + In

        s.Read((pe, catalog) =>
        {
            var runtime = new RuntimeTypes(pe, catalog, new(0, 0, pe.Base + 8192 + 640, 7, 0, 0, [new(2, -1, -1)], [], [], [], 29, 0, 0));
            using var contractsPe = new PEReader(new MemoryStream(NativeAssembly.Emit(catalog.Images[0], catalog, runtime)));
            using var implPe = new PEReader(new MemoryStream(NativeAssembly.Emit(catalog.Images[1], catalog, runtime)));
            var contractsReader = contractsPe.GetMetadataReader();
            var implReader = implPe.GetMetadataReader();
            var ifaceMethodSig = contractsReader.GetBlobBytes(contractsReader.GetMethodDefinition(contractsReader.MethodDefinitions.Last()).Signature);
            var implOverride = implReader.GetMethodImplementation(Assert.Single(implReader.GetTypeDefinition(implReader.TypeDefinitions.Last()).GetMethodImplementations()));
            var memberRefSig = implReader.GetBlobBytes(implReader.GetMemberReference((MemberReferenceHandle)implOverride.MethodDeclaration).Signature);
            Assert.Contains((byte)0x1f, ifaceMethodSig);
            Assert.Contains((byte)0x1f, memberRefSig);
            return 0;
        });
    }
}

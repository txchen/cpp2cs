using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;
using static Cpp2Cs.Tests.BinarySample;

namespace Cpp2Cs.Tests;

public class Metadata39Tests
{
    static void Pack(BinarySample sample, int typeWidth = 1)
    {
        sample.Version = 39;
        var tables = sample.Tables;
        var counts = sample.SectionCounts = new int[31];
        void Rows(int table, int stride, Func<byte[], byte[]> pack)
        {
            counts[table] = tables[table].Count / stride;
            tables[table] = tables[table].Chunk(stride).SelectMany(pack).ToList();
        }
        byte[] Type(byte[] row, int offset) => row[offset..(offset + typeWidth)];
        int definitionWidth = Metadata.IndexSize(tables[19].Count / 88);
        int parameterWidth = Metadata.IndexSize(tables[10].Count / 12);
        int containerWidth = Metadata.IndexSize(tables[14].Count / 16);
        Rows(0, 8, r => r[4..]);
        counts[1] = counts[0];
        counts[0]++;
        tables[0].AddRange(Words(tables[1].Count));
        counts[2] = tables[2].Count(b => b == 0);
        Rows(3, 24, r => [.. r[..4], .. Type(r, 4), .. r[8..]]);
        Rows(5, 32, r => [.. r[..(4 + definitionWidth)], .. Type(r, 8), .. Words(0),
            .. r[12..(12 + parameterWidth)], .. r[16..(16 + containerWidth)], .. r[20..]]);
        Rows(6, 12, r => [.. r[..parameterWidth], .. Type(r, 4), .. r[8..]]);
        Rows(7, 12, r => [.. r[..4], .. Type(r, 4), .. r[8..]]);
        counts[8] = tables[8].Count;
        Rows(10, 12, r => r[..(8 + typeWidth)]);
        Rows(11, 12, r => [.. r[..4], .. Type(r, 4), .. r[8..]]);
        Rows(12, 16, r => [.. r[..containerWidth], .. r[4..]]);
        Rows(13, 4, r => Type(r, 0));
        counts[14] = tables[14].Count / 16;
        counts[15] = tables[15].Count / 4;
        Rows(16, 4, r => Type(r, 0));
        Rows(18, 8, r => [.. Type(r, 0), .. r[4..]]);
        Rows(19, 88, r => [.. r[..8], .. Type(r, 8), .. Type(r, 12), .. Type(r, 16), .. r[24..(24 + containerWidth)], .. r[28..]]);
        Rows(20, 40, r => [.. r[..(8 + definitionWidth)], .. r[12..(16 + definitionWidth)], .. r[20..]]);
        Rows(21, 64, r => [.. r[..8], .. Words(1), .. r[8..]]);
        counts[23] = tables[23].Count / 4;
        counts[24] = tables[24].Count;
        counts[25] = tables[25].Count / 8;
    }

    static void CheckDummy(BinarySample sample, Action<MetadataReader> check)
    {
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, Registrations.Find(pe, m));
            using var output = new PEReader(new MemoryStream(NativeAssembly.Emit(m.Images[0], m, runtime)));
            check(output.GetMetadataReader());
            return 0;
        });
    }

    [Fact]
    public void EmptyHeaderHasNoRuntimeTypeWidth()
    {
        var sample = new BinarySample(39) { SectionCounts = new int[31] };
        foreach (var table in sample.Tables) table.Clear();
        Assert.Equal(380, sample.Metadata().Length);
        Assert.Equal(0, sample.Read((_, m) => m.TypeIndexSize));
        sample.Files((_, path) =>
        {
            File.WriteAllBytes(path, sample.Metadata()[..379]);
            using var file = new MappedFile(path);
            Assert.Equal("Unsupported metadata header layout.", Assert.Throws<InvalidDataException>(() => new Metadata(file)).Message);
            return 0;
        });
    }

    [Fact]
    public void RejectOtherHeaderVersions()
    {
        var sample = new BinarySample();
        Pack(sample);
        foreach (int version in Enumerable.Range(32, 7).Append(108))
        {
            sample.Version = version;
            Assert.Equal("Unsupported metadata header layout.", Assert.Throws<InvalidDataException>(() => sample.Read((_, m) => m.Version)).Message);
        }
    }

    [Theory]
    [InlineData(255, 1)]
    [InlineData(256, 2)]
    [InlineData(65535, 2)]
    [InlineData(65536, 4)]
    public void ReserveAllOnesForAbsentIndexes(int count, int width) => Assert.Equal(width, Metadata.IndexSize(count));

    [Fact]
    public void ValidateSizesEvenForTablesWithoutDecodedRows()
    {
        var sample = new BinarySample();
        Pack(sample);
        sample.Tables[22].AddRange(new byte[6]);
        sample.SectionCounts![22] = 1;
        Assert.Contains("field references", Assert.Throws<InvalidDataException>(() => sample.Read((_, m) => m.TypeIndexSize)).Message);
    }

    [Fact]
    public void RejectCountThatOverflowsTheLastSectionSize()
    {
        var sample = new BinarySample();
        Pack(sample);
        sample.SectionCounts![30] = 1 << 30;
        Assert.Throws<InvalidDataException>(() => sample.Read((_, m) => m.TypeIndexSize));
    }

    [Theory]
    [InlineData(2, 1, 3)]
    [InlineData(1, 2, 4)]
    [InlineData(1, 2, 2)]
    public void RejectDecreasingOffsetsOrWrongLiteralSentinel(int firstEnd, int secondEnd, int sentinel)
    {
        var sample = new BinarySample();
        Pack(sample);
        sample.Tables[0].AddRange(Words(firstEnd, secondEnd, sentinel));
        sample.Tables[1].AddRange([65, 66, 67]);
        sample.SectionCounts![0] = 4;
        sample.SectionCounts[1] = 3;
        Assert.Contains("string literals", Assert.Throws<InvalidDataException>(() => sample.Read((_, m) => m.Literal(0))).Message);
    }

    [Fact]
    public void RejectRegistrationWithDifferentRuntimeTypeWidth()
    {
        var sample = new BinarySample();
        Pack(sample, 2);
        Assert.Contains("runtime types", Assert.Throws<InvalidDataException>(() => sample.Read(Registrations.Find)).Message);
    }

    [Fact]
    public void SliceGenericMethodWithLiteralAndClosedMethodSpec()
    {
        var sample = new BinarySample();
        sample.Generic(16, 104, false);
        sample.Set(12, 8, 1 << 16);
        sample.Tables[13].AddRange(Words(2));
        Pack(sample);
        new byte[] { 0x48, 0x8b, 0x05, 0, 0, 0, 0, 0x48, 0x8b, 0x15, 0, 0, 0, 0, 0xc3 }.CopyTo(sample.Image, 512);
        Put(sample.Image, 515, 8192 + 1288 - 4103);
        Put(sample.Image, 522, 8192 + 1296 - 4110);
        sample.Read((pe, m) =>
        {
            var registration = Registrations.Find(pe, m);
            var runtime = new RuntimeTypes(pe, m, registration);
            Assert.Contains("v39; method stride 24; registration unique; generic stride 16; pointer offset -104", Native.Inspect(pe, m, registration, runtime, "Sample.dll"));
            Assert.Equal(2, Assert.Single(m.Constraints));
            var body = Slice.Extract(pe, m, registration, runtime, Small.Key)[0];
            Assert.Equal("A\0B", Assert.Single(body.Usages, u => u.Usage.Kind == 5).Usage.Value);
            Assert.Contains("Read<DoubleConstReturnSample>(System.Double[])", Assert.Single(body.Usages, u => u.Usage.Kind == 6).Usage.Value);
            return 0;
        });
    }

    [Fact]
    public void TwoByteRuntimeTypesPreserveMemberIndexesAndOffsets()
    {
        var sample = new BinarySample();
        sample.Word(176, 256);
        sample.Pointer(184, 1024);
        for (int i = 0; i < 256; i++) sample.Pointer(1024 + i * 8, i == 1 ? 368 : i == 2 ? 384 : 264);
        sample.Set(5, 12, 0);
        sample.Tables[5][30] = 1;
        sample.Tables[10].AddRange(Words(sample.Name("limit"), 0x08000001, 255));
        sample.Tables[6].AddRange(Words(0, 255, 1));
        sample.Tables[8].AddRange([0, 42]);
        sample.Set(19, 68, 1 << 16);
        sample.Set(19, 76, 1 | (1 << 16));
        sample.Tables[3].AddRange(Words(sample.Name("Changed"), 255, 0, -1, -1, 0x14000001));
        sample.Tables[16].AddRange(Words(255));
        sample.Tables[18].AddRange(Words(255, 7));
        Pack(sample, 2);
        sample.Read((pe, m) =>
        {
            Assert.Equal(256, Registrations.Find(pe, m).TypeCount);
            Assert.Equal(new MemberRow("limit", 255, 0x08000001), Assert.Single(m.Parameters));
            Assert.Equal(new DefaultRow(0, 255, 1), Assert.Single(m.ParameterDefaults));
            Assert.Equal(new EventRow("Changed", 255, 0, -1, -1, 0x14000001), Assert.Single(m.Events));
            Assert.Equal(255, Assert.Single(m.Interfaces));
            Assert.Equal((255, 7), Assert.Single(m.InterfaceOffsets));
            return 0;
        });
    }

    [Fact]
    public void WideRuntimeTypeAndCompactDefinitionUseDifferentWidths()
    {
        var sample = new BinarySample();
        sample.Set(19, 64, 0);
        var row = sample.Tables[19].ToArray();
        int formal = sample.Name("T");
        for (int i = 0; i < 256; i++)
        {
            if (i != 0) sample.Tables[19].AddRange(row);
            sample.Set(19, i * 88 + 24, i);
            sample.Set(19, i * 88 + 84, 0x02000001 + i);
            sample.Tables[14].AddRange(Words(i, 1, 0, i));
            sample.Tables[12].AddRange(Words(i, formal, 65535, 0));
            sample.Tables[10].AddRange(Words(sample.Name("arg" + i), 0x08000001 + i, 0));
        }
        sample.Set(19, 255 * 88 + 64, 1);
        sample.Set(19, 72, 1);
        sample.Tables[15].AddRange(Words(255));
        sample.Set(20, 12, 256);
        sample.Set(5, 4, 255);
        sample.Set(5, 8, 70000);
        sample.Set(5, 12, 0);
        sample.Set(5, 28, (256 << 16) | 65535);
        sample.Tables[6].AddRange(Words(255, 70000, -1));
        Pack(sample, 4);
        sample.Read((_, m) =>
        {
            Assert.Equal(255, Assert.Single(m.Nested));
            Assert.Equal(255, m.Methods[0].Owner);
            Assert.Equal(70000, m.Methods[0].Result);
            Assert.Equal(255, m.GenericParameters[255].Container);
            Assert.Equal(new DefaultRow(255, 70000, -1), Assert.Single(m.ParameterDefaults));
            return 0;
        });
    }

    [Fact]
    public void EmitEnumBaseAndCompressedConstant()
    {
        var sample = NativeCoreCliTests.Create();
        sample.Set(19, 16, 9);
        sample.Set(19, 68, 1);
        sample.Set(19, 80, 3);
        sample.Data(376, 0x110000);
        sample.Word(176, 17);
        sample.Pointer(704 + 16 * 8, 2400);
        sample.Data(2400, 0, 0, 0x118056);
        sample.Pointer(1024, 2440);
        sample.Tables[11].AddRange(Words(sample.Name("Low"), 16, 0x04000001));
        sample.Tables[7].AddRange(Words(0, 16, 0));
        sample.Tables[8].Add(83);
        Pack(sample);
        CheckDummy(sample, reader =>
        {
            var type = reader.GetTypeDefinition(reader.TypeDefinitions.Last());
            var parent = reader.GetTypeReference((TypeReferenceHandle)type.BaseType);
            Assert.Equal("System.Enum", reader.GetString(parent.Namespace) + "." + reader.GetString(parent.Name));
            var field = reader.GetFieldDefinition(Assert.Single(type.GetFields()));
            Assert.Equal(-42, reader.GetBlobReader(reader.GetConstant(field.GetDefaultValue()).Value).ReadInt32());
        });
    }

    [Fact]
    public void EmitReturnAttributeWithoutNativeImplementationFlag()
    {
        var sample = NativeCoreCliTests.Create();
        sample.Set(20, 36, 1);
        sample.Tables[24].AddRange([1, 2, 0, 0, 0, 1, 0, 0, 8, 24]);
        sample.Tables[25].AddRange(Words(0x08000002, 0, 0, 10));
        Pack(sample);
        sample.Set(5, 6, 0x08000002);
        sample.Set(5, 16, unchecked((int)0x80080096));
        CheckDummy(sample, reader =>
        {
            var method = reader.GetMethodDefinition(Assert.Single(reader.MethodDefinitions));
            Assert.Equal(MethodImplAttributes.NoInlining, method.ImplAttributes);
            var result = reader.GetParameter(Assert.Single(method.GetParameters()));
            Assert.Equal(0, result.SequenceNumber);
            var attribute = reader.GetCustomAttribute(Assert.Single(result.GetCustomAttributes()));
            Assert.Equal(new byte[] { 1, 0, 12, 0, 0, 0, 0, 0 }, reader.GetBlobBytes(attribute.Value));
        });
    }

    [Theory]
    [InlineData((1 << 16) | (1 << 11), 0, 0)]
    [InlineData(1 << 12, 1, 8)]
    public void SeparateByRefLikeFromPackingAndDefaultSize(int bits, int pack, int size)
    {
        var sample = new BinarySample();
        sample.Set(19, 28, (int)(TypeAttributes.Public | TypeAttributes.SequentialLayout));
        sample.Set(19, 80, bits | 1);
        sample.Data(304, 24);
        Pack(sample);
        CheckDummy(sample, reader =>
        {
            var layout = reader.GetTypeDefinition(reader.TypeDefinitions.Last()).GetLayout();
            Assert.Equal(pack, layout.PackingSize);
            Assert.Equal(size, layout.Size);
        });
    }
}

using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Xunit;

namespace Cpp2Cs.Tests;

public class NativeAttributesTests
{
    [Theory]
    [InlineData(29)]
    [InlineData(31)]
    public void WritesSeparateAttributesForOneToken(int version)
    {
        var sample = new BinarySample(version);
        sample.Set(5, 0, sample.Name(".ctor"));
        sample.Set(5, 12, 0);
        sample.Tables[5][24] = 6;
        sample.Tables[5][30] = 1;
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("text"), 0x08000001, 0));
        sample.Data(272, 0x0e0000);
        sample.Tables[19][68] = 1;
        sample.Pointer(216, 800);
        sample.Pointer(800, 816);
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("Label"), 0, 0x04000001));
        sample.Set(20, 36, 1);
        sample.Tables[24].AddRange([2, 0,0,0,0, 0,0,0,0, 1,1,0, 14,2,65, 14,2,66,0, 1,0,0, 14,1]);
        sample.Tables[25].AddRange(BinarySample.Words(0x02000001, 0, 0, sample.Tables[24].Count));
        sample.Read((pe, catalog) =>
        {
            var builder = new MetadataBuilder();
            builder.AddModule(0, builder.GetOrAddString("Sample"), default, default, default);
            NativeAttributes.Emit(builder, catalog.Images[0], catalog, new(pe, catalog, Registrations.Find(pe, catalog)),
                (i, _) => MetadataTokens.MethodDefinitionHandle(i + 1), token => MetadataTokens.EntityHandle((int)token));
            var output = new BlobBuilder();
            new MetadataRootBuilder(builder).Serialize(output, 0, 0);
            using var provider = MetadataReaderProvider.FromMetadataImage(output.ToImmutableArray());
            var reader = provider.GetMetadataReader();
            var blobs = reader.CustomAttributes.Select(h => reader.GetBlobBytes(reader.GetCustomAttribute(h).Value)).ToArray();
            Assert.Equal<byte>([1,0,1,65,1,0,0x53,14,5,76,97,98,101,108,1,66], blobs[0]);
            Assert.Equal<byte>([1,0,255,0,0], blobs[1]);
            return 0;
        });
    }

    [Theory]
    [InlineData(false, "neutral", "null")]
    [InlineData(true, "en", "0102030405060708")]
    public void TypeArgumentCarriesAssemblyIdentity(bool signed, string culture, string token)
    {
        var sample = new BinarySample(31);
        sample.Set(19, 0, sample.Name("Type"));
        sample.Set(19, 4, sample.Name("System"));
        sample.Set(21, 40, 2);
        if (signed)
        {
            sample.Set(21, 20, sample.Name(culture));
            sample.Set(21, 56, 0x04030201);
            sample.Set(21, 60, 0x08070605);
        }
        sample.Set(5, 0, sample.Name(".ctor"));
        sample.Set(5, 12, 0);
        sample.Tables[5][24] = 6;
        sample.Tables[5][30] = 1;
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("target"), 0x08000001, 1));
        sample.Set(20, 36, 1);
        sample.Tables[24].AddRange([1, 0,0,0,0, 1,0,0, 0xff,2]);
        sample.Tables[25].AddRange(BinarySample.Words(0x02000001, 0));
        sample.Read((pe, catalog) =>
        {
            var builder = new MetadataBuilder();
            builder.AddModule(0, builder.GetOrAddString("Sample"), default, default, default);
            NativeAttributes.Emit(builder, catalog.Images[0], catalog, new(pe, catalog, Registrations.Find(pe, catalog)),
                (i, _) => MetadataTokens.MethodDefinitionHandle(i + 1), parent => MetadataTokens.EntityHandle((int)parent));
            var output = new BlobBuilder();
            new MetadataRootBuilder(builder).Serialize(output, 0, 0);
            using var provider = MetadataReaderProvider.FromMetadataImage(output.ToImmutableArray());
            var reader = provider.GetMetadataReader();
            var blob = reader.GetBlobReader(reader.GetCustomAttribute(Assert.Single(reader.CustomAttributes)).Value);
            Assert.Equal(1, blob.ReadUInt16());
            Assert.Equal($"System.Type, Sample, Version=2.0.0.0, Culture={culture}, PublicKeyToken={token}", blob.ReadSerializedString());
            Assert.Equal(0, blob.ReadUInt16());
            Assert.Equal(0, blob.RemainingBytes);
            return 0;
        });
    }

    static byte[] Decode(byte[] input)
    {
        var reader = new NativeAttributes.Reader(input);
        var value = reader.Argument(_ => new(0x55, "Level", new(8)), _ => "Sample");
        Assert.Equal(0, reader.Remaining);
        return value.Bytes.ToArray();
    }

    [Fact]
    public void ConvertsMixedBoxedArray()
    {
        Assert.Equal<byte>([2,0,0,0, 8,255,255,255,255, 14,1,65], Decode([0x1d,4,0x1c,1, 8,1, 14,2,65]));
        Assert.Equal<byte>([0,0,0,128], Decode([0x55,0,0xff]));
        Assert.Equal<byte>([6,83,97,109,112,108,101], Decode([0xff,0]));
    }

    [Fact]
    public void RejectsTruncatedOrInvalidValues()
    {
        Assert.Throws<InvalidDataException>(() => Decode([14,4,65]));
        Assert.Throws<InvalidDataException>(() => Decode([0x1d,8,9,0,1]));
        Assert.Throws<InvalidDataException>(() => Decode([8,0xe0]));
    }
}

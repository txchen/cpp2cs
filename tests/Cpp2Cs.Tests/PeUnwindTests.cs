using System.Buffers.Binary;
using Xunit;

namespace Cpp2Cs.Tests;

public class PeUnwindTests
{
    static byte[] Image(bool cycle)
    {
        var bytes = Small.Binary();
        void Put(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
        Put(152 + 112 + 3 * 8, 0x2190);
        Put(152 + 116 + 3 * 8, 36);
        void Row(int offset, int begin, int unwind)
        {
            Put(offset, begin);
            Put(offset + 4, begin + 9);
            Put(offset + 8, unwind);
        }
        Row(1424, 0x1000, 0x21bc);
        Row(1436, 0x1010, 0x21c4);
        Row(1448, 0x1020, 0x21c8);
        bytes[1468] = 9;
        Put(1472, 0x1040);
        bytes[1476] = 1;
        bytes[1480] = 34;
        bytes[1484] = 1;
        bytes[1485] = 6;
        bytes[1482] = 1;
        Row(1488, cycle ? 0x1020 : 0x1000, cycle ? 0x21c8 : 0x21bc);
        return bytes;
    }

    static FunctionExtent[] Read(bool cycle, int version = 2, bool oddAtEnd = false)
    {
        string path = Path.GetTempFileName();
        try
        {
            var bytes = Image(cycle);
            bytes[1480] = (byte)(32 | version);
            if (oddAtEnd)
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(432 + 8), 510);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1436 + 8), 0x21f8);
                bytes[1528] = 1;
                bytes[1530] = 1;
            }
            File.WriteAllBytes(path, bytes);
            using var mapped = new MappedFile(path);
            return new PeImage(mapped).Extents;
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ChainExcludesInterveningFunctionAndKeepsHandler()
    {
        var extents = Read(false);
        var root = Assert.Single(extents, extent => extent.HasHandler);
        Assert.Equal(new uint[] { 0x1000, 0x1020 }, root.Fragments.Select(row => row.Begin));
        Assert.Equal(0x1010u, Assert.Single(extents, extent => !extent.HasHandler).Root.Begin);
    }

    [Fact]
    public void HandlerlessOddSlotsEndWithoutPadding() => Assert.Equal(2, Read(false, oddAtEnd: true).Length);

    [Fact]
    public void UnsupportedVersionIdentifiesTheUnwindRecord()
    {
        var error = Assert.Throws<InvalidDataException>(() => Read(false, 3));
        Assert.Contains("row 2: unwind RVA 0x000021C8, version 3", error.Message);
    }

    [Fact]
    public void RejectChainCycle() => Assert.Throws<InvalidDataException>(() => Read(true));
}

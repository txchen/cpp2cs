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
        bytes[1480] = 33;
        bytes[1482] = 1;
        Row(1488, cycle ? 0x1020 : 0x1000, cycle ? 0x21c8 : 0x21bc);
        return bytes;
    }

    static FunctionExtent[] Read(bool cycle)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, Image(cycle));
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
    public void RejectChainCycle() => Assert.Throws<InvalidDataException>(() => Read(true));
}

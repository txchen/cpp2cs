using System.Buffers.Binary;
using System.Text;
using Cpp2Cs.Assets;
using Xunit;

namespace Cpp2Cs.Tests;

public class SpriteIndexTests
{
    internal const string Yaml = """
        --- !u!213 &1
        Sprite:
          m_Rect:
            serializedVersion: 2
            x: 1.25
            y: 0
            width: 7
            height: 8
          m_Offset: {x: 0, y: 0}
          m_Border: {x: 0, y: 0, z: 0, w: 0}
          m_Pivot: {x: 0, y: 0}
          m_RenderDataKey:
            21000000000000000000000000000000: -37
          m_RD:
            textureRect:
              serializedVersion: 2
              x: 1.25
              y: 0
              width: 7
              height: 8
            textureRectOffset: {x: 0, y: 0}
            settingsRaw: 65
        """;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RepairsOnlyMatchingSprite(bool bundle, bool directoryAtEnd)
    {
        var bytes = Serialized();
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bundle ? Bundle(bytes, directoryAtEnd) : bytes);
            var index = SpriteIndex.Load([path]);
            string unrelated = Yaml.Replace("!u!213", "!u!114"), yaml = unrelated + "\n" + Yaml;
            string expected = Yaml.Replace("    x: 1.25", "    x: 1").Replace("      x: 1", "      x: 1.25").Replace("    y: 0", "    y: 2").Replace("      y: 2", "      y: 0").Replace("    width: 7", "    width: 3").Replace("      width: 3", "      width: 7").Replace("    height: 8", "    height: 4").Replace("      height: 4", "      height: 8").Replace("m_Offset: {x: 0, y: 0}", "m_Offset: {x: 5, y: 6}").Replace("m_Border: {x: 0, y: 0, z: 0, w: 0}", "m_Border: {x: 7, y: 8, z: 9, w: 10}").Replace("m_Pivot: {x: 0, y: 0}", "m_Pivot: {x: 11, y: 12}").Replace("textureRectOffset: {x: 0, y: 0}", "textureRectOffset: {x: 13, y: 14}");
            Assert.Equal(yaml, index.Repair(yaml));
            string repaired = index.Repair(Yaml);
            Assert.Equal(expected, repaired);
            Assert.Equal(expected.ReplaceLineEndings("\r\n"), index.Repair(Yaml.ReplaceLineEndings("\r\n")));
            Assert.Equal(expected.Replace("1.25", "1"), index.Repair(Yaml.Replace("1.25", "1")));
            Assert.Equal(repaired, index.Repair(repaired));
            string missing = Yaml.Replace("-37", "-38"); Assert.Equal(missing, index.Repair(missing));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReadsBigEndianSpriteBeyondTwoGiB()
    {
        byte[] bytes = Serialized(true);
        int start = (int)BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(32));
        long offset = (1L << 31) + 128;
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), offset);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), offset + bytes.Length - start);
        string path = Path.GetTempFileName();
        try
        {
            using (var file = File.Create(path))
            {
                file.Write(bytes.AsSpan(0, start)); file.Position = offset; file.Write(bytes.AsSpan(start));
            }
            string yaml = Yaml.Replace("21000000000000000000000000000000", "21000000320000004300000054000000");
            Assert.Contains("m_Offset: {x: 5, y: 6}", SpriteIndex.Load([path]).Repair(yaml));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RepairsOffsetWhenBothRectsAndTrimAlreadyMatch()
    {
        byte[] bytes = Serialized();
        bytes.AsSpan(bytes.Length - 8).Clear();
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            var index = SpriteIndex.Load([path]);
            string correct = index.Repair(Yaml).Replace("      x: 1.25", "      x: 1").Replace("      y: 0", "      y: 2").Replace("      width: 7", "      width: 3").Replace("      height: 8", "      height: 4");
            string standalone = correct.Replace("    x: 1\n", "    x: 0\n").Replace("    y: 2\n", "    y: 0\n");
            Assert.Equal(standalone, index.Repair(standalone));
            string broken = standalone.Replace("m_Offset: {x: 5", "m_Offset: {x: 0");
            Assert.Equal(standalone, index.Repair(broken));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void IgnoresSerializedBytesInResourceNode()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, Bundle(Serialized(), false, false));
            Assert.Equal(Yaml, SpriteIndex.Load([path]).Repair(Yaml));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SkipsUnsupportedDirectoryAndContinuesWithNextOriginal()
    {
        string bundle = Path.GetTempFileName(), asset = Path.GetTempFileName();
        try
        {
            byte[] data = Serialized();
            File.WriteAllBytes(bundle, Bundle(data, false, directoryCodec: 1));
            File.WriteAllBytes(asset, data);
            Assert.Contains("m_Offset: {x: 5, y: 6}", SpriteIndex.Load([bundle, asset]).Repair(Yaml));
        }
        finally { File.Delete(bundle); File.Delete(asset); }
    }

    internal static byte[] Serialized(bool big = false)
    {
        using var memory = new MemoryStream(); using var w = new BinaryWriter(memory);
        void Int(int n) => w.Write(big ? BinaryPrimitives.ReverseEndianness(n) : n);
        void Long(long n) => w.Write(big ? BinaryPrimitives.ReverseEndianness(n) : n);
        void Float(float n) => Int(BitConverter.SingleToInt32Bits(n));
        w.Write(new byte[48]); w.Write("6000.0\0"u8); Int(19); w.Write(false); Int(1);
        Int(213); w.Write(new byte[19]); Int(1);
        while (memory.Position % 4 != 0) w.Write((byte)0);
        Long(1); Long(0); int objectSize = (int)memory.Position; Int(0); Int(0);
        int start = (int)memory.Position;
        Int(0); for (int i = 1; i <= 10; i++) Float(i);
        Float(100); Float(11); Float(12); w.Write(new byte[8]); Int(0x12); Int(big ? 0x23 : 0); Int(big ? 0x34 : 0); Int(big ? 0x45 : 0); Long(-37);
        w.Write(new byte[4 + 36 + 4 + 4 + 4 + 4 + 4 + 4 + 4 + 16]); Float(13); Float(14);
        byte[] data = memory.ToArray(); data[16] = (byte)(big ? 1 : 0);
        if (big) BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(objectSize), data.Length - start);
        else BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(objectSize), data.Length - start);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(8), 22); BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(20), start - 48);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(24), data.Length); BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(32), start);
        return data;
    }

    internal static byte[] Bundle(byte[] data, bool atEnd, bool serialized = true, int directoryCodec = 2)
    {
        using var memory = new MemoryStream(); using var w = new BinaryWriter(memory);
        void Int(int n) => w.Write(BinaryPrimitives.ReverseEndianness(n));
        void Long(long n) => w.Write(BinaryPrimitives.ReverseEndianness(n));
        void Align() { while (memory.Position % 16 != 0) w.Write((byte)0); }
        byte[] Literal(byte[] bytes)
        {
            List<byte> result = [0xf0]; int n = bytes.Length - 15;
            while (n >= 255) { result.Add(255); n -= 255; }
            result.Add((byte)n); result.AddRange(bytes); return result.ToArray();
        }
        // The first eight header bytes are zero. Rebuild them with an overlapping match.
        byte[] packed = [0x13, 0, 1, 0, .. Literal(data[8..^16])];
        w.Write(new byte[16]); Int(3);
        Int(1000); Int(1); w.Write((short)0x0100);
        Int(data.Length - 16); Int(packed.Length); w.Write((short)0x0300);
        Int(16); Int(16); w.Write((short)0);
        Int(2); Long(0); Long(1000); Int(0); w.Write("stream.resource\0"u8);
        Long(1000); Long(data.Length); Int(serialized ? 4 : 0); w.Write("fixture\0"u8);
        byte[] info = memory.ToArray(), directory = Literal(info);
        memory.SetLength(0); w.Write("UnityFS\0"u8); Int(7); w.Write("5.x\0fixture\0"u8);
        int size = (int)memory.Position; Long(0); Int(directory.Length); Int(info.Length); Int(0x240 | directoryCodec | (atEnd ? 128 : 0)); Align();
        if (!atEnd) { w.Write(directory); Align(); }
        w.Write((byte)0); w.Write(packed); w.Write(data.AsSpan(data.Length - 16)); if (atEnd) w.Write(directory);
        var bundle = memory.ToArray(); BinaryPrimitives.WriteInt64BigEndian(bundle.AsSpan(size), bundle.Length); return bundle;
    }
}

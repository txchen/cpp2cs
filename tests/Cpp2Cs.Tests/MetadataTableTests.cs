using Xunit;

namespace Cpp2Cs.Tests;

public class MetadataTableTests
{
    [Fact]
    public void InspectSecondImageWithSharedEntryAndDefaults()
    {
        var s = new BinarySample(29);
        int imageName = s.Name("Second.dll"), typeName = s.Name("SecondType");
        s.Tables[19].AddRange(s.Tables[19].ToArray());
        s.Set(19, 88, typeName);
        s.Set(19, 96, 3);
        s.Set(19, 124, 1);
        s.Tables[19][88 + 68] = 1;
        s.Tables[19][88 + 66] = 1;
        s.Tables[19][88 + 70] = 1;
        s.Tables[19][88 + 76] = 1;
        s.Tables[16].AddRange(BinarySample.Words(1));
        s.Tables[19].AddRange(s.Tables[19].Take(88).ToArray());
        s.Set(19, 176, s.Name("Item"));
        s.Set(19, 184, 5);
        s.Set(19, 188, 3);
        s.Tables[19][176 + 64] = 0;
        s.Set(19, 176 + 84, 0x02000002);
        s.Tables[19][88 + 72] = 1;
        s.Tables[15].AddRange(BinarySample.Words(2));
        s.Tables[5].AddRange(s.Tables[5].ToArray());
        s.Set(5, 36, 1);
        s.Set(5, 44, 0);
        s.Tables[5][62] = 1;
        s.Tables[10].AddRange(BinarySample.Words(s.Name("number"), 0x08000001, 4));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Limit"), 4, 0x04000001));
        s.Tables[4].AddRange(BinarySample.Words(s.Name("Value"), 0, -1, 0, 0x17000001));
        s.Tables[3].AddRange(BinarySample.Words(s.Name("Change"), 1, 0, -1, -1, 0x14000001));
        s.Tables[7].AddRange(BinarySample.Words(0, 4, 0));
        s.Tables[6].AddRange(BinarySample.Words(0, 4, 1));
        s.Tables[8].AddRange([83, 84]);
        s.Tables[20].AddRange(s.Tables[20].ToArray());
        s.Set(20, 40, imageName);
        s.Set(20, 44, 1);
        s.Set(20, 48, 1);
        s.Set(20, 52, 2);
        s.Tables[21].AddRange(s.Tables[21].ToArray());
        s.Set(21, 64, 1);
        s.Set(21, 80, s.Name("Second"));
        s.Word(16, 2);
        s.Pointer(24, 760);
        s.Pointer(760, 40);
        s.Pointer(768, 784);
        s.Pointer(784, 820);
        s.Word(792, 1);
        s.Pointer(800, 72);
        "Second.dll\0"u8.CopyTo(s.Image.AsSpan(1024 + 820));
        s.Word(176, 6);
        s.Pointer(184, 960);
        s.Pointer(960, 264);
        s.Pointer(968, 368);
        s.Pointer(976, 384);
        s.Pointer(984, 1040);
        s.Data(1040, 1, 0, 0x120000);
        s.Pointer(992, 1056);
        s.Data(1056, 0, 0, 0x080000);
        s.Pointer(1000, 1072);
        s.Data(1072, 2, 0, 0x120000);
        s.Word(208, 3);
        s.Pointer(216, 880);
        s.Pointer(888, 912);
        s.Data(912, 24);
        s.Word(224, 3);
        s.Pointer(232, 928);
        s.Pointer(928, 304);
        s.Pointer(936, 304);
        s.Pointer(944, 304);
        s.Read((pe, m) =>
        {
            var r = Registrations.Find(pe, m);
            var types = new RuntimeTypes(pe, m, r);
            string output = Native.Inspect(pe, m, r, types, "Second.dll");
            Assert.DoesNotContain("Sample.dll!", output);
            Assert.Contains("Second.dll!SecondType::Read(System.Int32)", output);
            Assert.Contains("aliases 2", output);
            Assert.Contains("SecondType+Item", output);
            Assert.Equal(24, Assert.Single(r.FieldOffsets[1]));
            object? Constant(DefaultRow d) => types.Default(d);
            Assert.Equal(-42, Constant(Assert.Single(m.FieldDefaults)));
            Assert.Equal(42, Constant(Assert.Single(m.ParameterDefaults)));
            Assert.Equal("Value", Assert.Single(m.Properties).Name);
            Assert.Equal("Change", Assert.Single(m.Events).Name);
            Assert.Equal("Second", m.Assemblies[1].Name);
            Assert.Equal(1, m.Types[1].Interfaces.Count);
            return 0;
        });
    }

    [Theory]
    [InlineData(32, 9)]
    [InlineData(36, 8)]
    public void SelectLayoutWhenBothStridesDivideMethodBytes(int stride, int count)
    {
        var s = new BinarySample(30, stride);
        var method = s.Tables[5].ToArray();
        for (int i = 1; i < count; i++)
        {
            s.Tables[5].AddRange(method);
            s.Set(5, stride * i + stride - 12, 0x06000001 + i);
        }
        s.Tables[19][64] = (byte)count;
        Assert.Equal(stride, s.Read((_, m) => m.MethodStride));
    }

    [Fact]
    public void DecodeByRefGenericInstanceWithValueTypeArgument()
    {
        var s = new BinarySample(27, 32);
        s.Generic(16, 88, false);
        s.Data(272, unchecked((int)0x800d0000));
        s.Data(376, 0x110000);
        s.Pointer(1920, 2000);
        s.Data(1928, 0x20150000);
        s.Pointer(2000, 368);
        s.Pointer(2008, 672);
        s.Read((pe, m) =>
        {
            var types = new RuntimeTypes(pe, m, Registrations.Find(pe, m));
            Assert.Equal("DoubleConstReturnSample<System.Double>&", types.Type(4));
            return 0;
        });
    }

    [Fact]
    public void RejectRecursiveGenericType()
    {
        var s = new BinarySample();
        s.Generic(16, 88, false);
        s.Pointer(1920, 2000);
        s.Data(1928, 0x150000);
        s.Pointer(2000, 368);
        s.Pointer(2008, 672);
        s.Pointer(704, 1920);
        Assert.Contains("cycle", Assert.Throws<InvalidDataException>(() => s.Read((pe, m) => new RuntimeTypes(pe, m, Registrations.Find(pe, m)).Method(0))).Message);
    }
}

using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using Xunit;
using static Cpp2Cs.Tests.BinarySample;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public class DynamicMachOTests
{
    const int Fixups = 4096;
    const int Segment = Fixups + 40;
    const ulong Entry = Base + 4096;

    static void Universal(BinarySample data, bool wide)
    {
        var slice = data.Image;
        data.Image = new byte[4096 + slice.Length];
        var file = data.Image.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(file, wide ? 0xcafebabf : 0xcafebabe);
        BinaryPrimitives.WriteUInt32BigEndian(file[4..], 2);
        void Arch(int index, uint cpu, int offset, int length)
        {
            var row = data.Image.AsSpan(8 + (wide ? 32 : 20) * index);
            BinaryPrimitives.WriteUInt32BigEndian(row, cpu);
            BinaryPrimitives.WriteInt32BigEndian(row[(wide ? 12 : 8)..], offset);
            BinaryPrimitives.WriteInt32BigEndian(row[(wide ? 20 : 12)..], length);
        }
        Arch(0, 0x01000007, 512, 512);
        Arch(1, 0x0100000c, 4096, slice.Length);
        slice.CopyTo(file[4096..]);
    }

    static void Chains(DynamicSample sample, int kind)
    {
        sample.Arm(true, 0xb0000008, 0xf9418108, 0xb9400100, 0xd65f03c0);
        var data = sample.Native;
        var bytes = data.Image;
        Put(bytes, 16, 3);
        Put(bytes, 20, 160);
        Words(unchecked((int)0x80000034), 16, Fixups, 72).CopyTo(bytes, 176);
        Words(0, 28, 0, 0, 0, 0, 0, 2, 0, 12).CopyTo(bytes, Fixups);
        Words(24, 4096 | kind << 16, 4096, 0, 0, 1 | 72 << 16).CopyTo(bytes, Segment);
        bool arm = kind is 1 or 9 or 12;
        ulong next = (768UL - 72) / (arm ? 8u : 4u);
        ulong target = kind is 1 or 2 ? Entry : 0;
        data.Word(72, target | next << 51);
        data.Word(768, arm ? (1UL << 63) | 4896 : target + 4896);
        data.Data(800, 37);
    }

    static void Inspect(BinarySample data, Action<IBinaryImage> check) => data.Files((file, _) =>
    {
        using var input = new MappedFile(file);
        check(BinaryImages.Open(input));
        return 0;
    });

    [Fact]
    public void DecodeRebasesForRegistrationAndMappedBytes()
    {
        using var sample = new DynamicSample(8, "int", "=> 37;");
        foreach (int kind in new[] { 1, 2, 6, 9, 12 })
        {
            Chains(sample, kind);
            Inspect(sample.Native, image =>
            {
                Assert.Equal(Entry, image.Word(Base + 8192 + 72));
                Assert.Equal(Entry + 4896, BitConverter.ToUInt64(image.Read(Base + 8192 + 768, 8, SectionCharacteristics.MemRead)));
            });
        }
        foreach (bool wide in new[] { false, true })
        {
            using var fat = new DynamicSample(8, "int", "=> 37;");
            Chains(fat, 6);
            Universal(fat.Native, wide);
            Assert.Equal(1, fat.Run(0, "--classify-only", "--require-coverage").GetProperty("eligible").GetInt32());
            fat.Native.Image[wide ? 48 : 36] = 0xff;
            Assert.Throws<InvalidDataException>(() => Inspect(fat.Native, _ => { }));
        }
    }

    [UnicornFact]
    public void ExecuteWithRebasedReadOnlyPointerTable()
    {
        using var sample = new DynamicSample(8, "int", "=> 37;");
        Chains(sample, 12);
        Universal(sample.Native, true);
        Assert.Equal(1, sample.Run(0, "--require-coverage").GetProperty("passed").GetInt32());
    }

    [UnicornFact]
    public void ReadRebasedDataConstAfterLoaderRemovesWritePermission()
    {
        using var sample = new DynamicSample(8, "int", "=> 37;");
        Chains(sample, 6);
        var bytes = sample.Native.Image;
        "__DATA_CONST"u8.CopyTo(bytes.AsSpan(112));
        Put(bytes, 164, 3);
        Put(bytes, 172, 0x10);
        Assert.Equal(1, sample.Run(0, "--require-coverage").GetProperty("passed").GetInt32());
    }

    [UnicornFact]
    public void OnlyUseChainedMathBindAsAnImport()
    {
        using var sample = new DynamicSample(12, "float", "=> System.MathF.Cos(x);");
        Chains(sample, 6);
        var data = sample.Native;
        Put(data.Image, 188, 96);
        Words(72, 76, 1, 1).CopyTo(data.Image, Fixups + 8);
        "_cosf\0"u8.CopyTo(data.Image.AsSpan(Fixups + 76));
        data.Word(768, 1UL << 63);
        Words(unchecked((int)0xaa1e03ef), unchecked((int)0x9400003f), unchecked((int)0xaa0f03fe), unchecked((int)0xd65f03c0))
            .CopyTo(data.Image, 512);
        Words(unchecked((int)0xb0000010), unchecked((int)0xf9418210), unchecked((int)0xd61f0200))
            .CopyTo(data.Image, 768);
        Assert.Equal(1, sample.Run(0, "--require-coverage").GetProperty("passed").GetInt32());
        Words(unchecked((int)0xb0000008), unchecked((int)0xf9418108), unchecked((int)0xd65f03c0)).CopyTo(data.Image, 512);
        var row = sample.Run(0, "--classify-only").GetProperty("methods")[0];
        Assert.Equal("skipped:global_access", row.GetProperty("status").GetString());
    }

    [Fact]
    public void RejectTruncatedOverlappingAndOutOfPageChains()
    {
        using var sample = new DynamicSample(8, "int", "=> 37;");
        var data = sample.Native;
        void Reject(Action corrupt)
        {
            Chains(sample, 6);
            corrupt();
            Assert.Throws<InvalidDataException>(() => Inspect(data, _ => { }));
        }
        Reject(() => Put(data.Image, 188, 40));
        Reject(() => Put(data.Image, Fixups + 4, -1));
        Reject(() => Put(data.Image, Segment + 20, unchecked((int)0xfffc0001)));
        Reject(() => data.Word(72, 0xfffUL << 51));
        Reject(() => data.Word(72, 1UL << 51));
        Reject(() =>
        {
            Put(data.Image, Segment, 28);
            Put(data.Image, Segment + 20, unchecked((int)0x80010001));
            Put(data.Image, Segment + 24, unchecked((int)0x80480048));
        });
    }
}

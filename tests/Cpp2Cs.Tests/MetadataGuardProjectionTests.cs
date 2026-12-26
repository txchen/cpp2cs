using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public class MetadataGuardProjectionTests
{
    static BasicBlock[] Split(string hex)
    {
        var ops = Decoder.Create(64, Convert.FromHexString(hex), 0x1000).ToArray();
        return ControlFlow.Split(new(ops, [], true, false), ops[0].IP, new HashSet<ulong>());
    }

    internal static BinarySample Guarded(string continuation, string gap = "", BinarySample? sample = null, string prefix = "")
    {
        sample ??= RepairFixture.Create(31, 36).Sample;
        ".data\0\0\0"u8.CopyTo(sample.Image.AsSpan(432));
        BinarySample.Put(sample.Image, 468, unchecked((int)0xc0000040));
        sample.Word(1800, 0x20000003);
        int shift = (prefix.Length + gap.Length) / 2;
        byte[] code = [
            .. Convert.FromHexString(prefix),
            0x80, 0x3d, .. BinarySample.Words(0x2718 - 0x1007 - prefix.Length / 2), 0, .. Convert.FromHexString(gap), 0x75, 19,
            0x48, 0x8d, 0x0d, .. BinarySample.Words(0x2708 - 0x1010 - shift),
            0xe8, .. BinarySample.Words(0x1190 - 0x1015 - shift),
            0xc6, 5, .. BinarySample.Words(0x2718 - 0x101c - shift), 1, .. Convert.FromHexString(continuation)
        ];
        code.CopyTo(sample.Image, 512);
        Convert.FromHexString("4883EC28E817000000F0830C24004883C428C3").CopyTo(sample.Image, 0x390);
        Convert.FromHexString("B201E909000000").CopyTo(sample.Image, 0x3b0);
        Convert.FromHexString("41564989CE31C9F0490FC10EF6C10175064889C8415EC389C8C1E81D49891E4889D8415EC3").CopyTo(sample.Image, 0x3c0);
        return sample;
    }

    static MethodContract Extract(BinarySample sample) => sample.Read((image, metadata) =>
    {
        var registration = Registrations.Find(image, metadata);
        return Slice.Extract(image, metadata, registration, new(image, metadata, registration), Small.Key)[0];
    });

    internal static MethodContract GuardedCache()
    {
        var sample = Guarded("48837B100075184889D94831D2E81A00000048894310488D4B10E83D000000488B43104883C4205BC3",
            "4889CB", prefix: "534883EC20");
        sample.Word(1032, BinarySample.Base + 0x1050);
        sample.Set(5, 8, 2);
        return Extract(sample);
    }

    [Fact]
    public void ProjectTheTaggedResolverAndKeepScheduledSaves()
    {
        var sample = Guarded("31C0C3", "410FB6F80F297424204889CB");
        var contract = Extract(sample);
        Assert.Equal("runtime metadata init", Assert.Single(contract.Guards).Reason);
        Assert.Equal([Mnemonic.Movzx, Mnemonic.Movaps, Mnemonic.Mov], contract.Blocks[0].Instructions.Select(i => i.Mnemonic));
        Assert.DoesNotContain(contract.Unknowns, u => u.Reason.Contains("metadata initialization"));
    }

    [Theory]
    [InlineData(0x3c0, 0xc3)]
    [InlineData(0x3c0 + 5, 0x89)]
    [InlineData(0x3c0 + 14, 3)]
    [InlineData(0x3c0 + 27, 28)]
    [InlineData(0x3c0 + 30, 0x1f)]
    [InlineData(0x390 + 13, 1)]
    public void RejectAnUnprovedResolverOrWrapper(int offset, byte replacement)
    {
        var sample = Guarded("31C0C3");
        sample.Image[offset] = replacement;
        Assert.Contains(Extract(sample).Unknowns, u => u.Reason.Contains("metadata initialization"));
    }

    [Theory]
    [InlineData("83C001")]
    [InlineData("C6050A17000001")]
    [InlineData("0F94C0")]
    public void RejectChangesToTheFlagOrUseOfCompareFlags(string gap)
    {
        var contract = Extract(Guarded("31C0C3", gap));
        Assert.Empty(RuntimeGuards.MetadataGuards(contract.RawBlocks, _ => true, _ => true, _ => true));
    }

    [Theory]
    [InlineData("B001C3", "System.Boolean", true)]
    [InlineData("85DB0F97C0C3", "System.Byte", true)]
    [InlineData("B401C3", "System.Boolean", false)]
    [InlineData("B0010FB6C4C3", "System.Int32", false)]
    [InlineData("66B80100C3", "System.Char", true)]
    [InlineData("66B80100C3", "System.Int32", false)]
    [InlineData("85DB740431C0EB02B001C3", "System.Int32", false)]
    [InlineData("85DB740431C0EB02B001C3", "System.Boolean", true)]
    [InlineData("FFD0C3", "System.Void", false)]
    public void RequireDefinedReturnAndOperandBytes(string hex, string result, bool safe)
    {
        Assert.Equal(safe, RuntimeGuards.MetadataContinuation(Split(hex), 0x1000, result, new Win64()));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(8, false)]
    public void UseTheManagedParameterWidth(int type, bool projected)
    {
        var sample = Guarded("31C9B201E81B000000C3");
        sample.Set(5, 36 + 28, 0x86);
        sample.Set(10, 20, 2);
        sample.Data(392, type << 16);
        Assert.Equal(projected, Extract(sample).Guards.Length == 1);
    }

    [Fact]
    public void RequireTheWidestArgumentOfAllAliases()
    {
        var sample = Guarded("31C9B201E81B000000C3");
        sample.Word(1040, BinarySample.Base + 0x1040);
        sample.Set(5, 36 + 28, 0x86);
        sample.Set(5, 72 + 16, 2);
        sample.Set(5, 72 + 28, 0x86);
        sample.Set(5, 72 + 32, 0x1ffff);
        sample.Set(10, 20, 2);
        sample.Data(392, 2 << 16);
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("count"), 0x08000003, 0));
        Assert.Empty(Extract(sample).Guards);
    }

    [Fact]
    public void UseTheClosedResultToLocateMethodInfo()
    {
        var sample = new BinarySample();
        sample.Generic(16, 88, false);
        sample.Pointer(712, 384);
        sample.Word(1200 + 3 * 8, BinarySample.Base + 0x1040);
        sample.Word(1200 + 4 * 8, BinarySample.Base + 0x1050);
        Convert.FromHexString("31C0C3").CopyTo(sample.Image, 576);
        var contract = Extract(Guarded("31C9488B15EB140000E816000000C3", sample: sample));
        Assert.Single(contract.Guards);
        Assert.Equal("System.Object", Assert.Single(contract.Calls).Result?.Type);
    }

    [Fact]
    public void IgnoreUnusedArgumentsOfAnAliasedReturnStub()
    {
        var sample = Guarded("E81F000000C3");
        sample.Word(1040, BinarySample.Base + 0x1040);
        sample.Image[576] = 0xc3;
        Assert.Single(Extract(sample).Guards);
        sample.Image[576] = 0x90;
        Assert.Empty(Extract(sample).Guards);
    }

    [Theory]
    [InlineData(0x1190, true)]
    [InlineData(0x11b0, true)]
    [InlineData(0x11c0, false)]
    [InlineData(0x11c0, true, false)]
    [InlineData(0x1170, false)]
    public void RequireTheResolverThunkToBindUsedDl(int target, bool projected, bool readsDl = true)
    {
        var sample = Guarded("31C9E8" + Convert.ToHexString(BinarySample.Words(target - 0x1023)) + "C3");
        if (readsDl)
        {
            Array.Copy(sample.Image, 0x3c0, sample.Image, 0x3c3, 40);
            Convert.FromHexString("0FB6C2").CopyTo(sample.Image, 0x3c0);
        }
        Convert.FromHexString("90E94A000000").CopyTo(sample.Image, 0x370);
        Assert.Equal(projected, Extract(sample).Guards.Length == 1);
    }

    [Fact]
    public void CheckAnIndirectTargetSeparatelyFromItsArguments()
    {
        const string setup = "31C931D24531C04531C90F57C00F57C90F57D20F57DB";
        Assert.Single(Extract(Guarded(setup + "FFD3C3")).Guards);
        Assert.Empty(Extract(Guarded(setup + "FFD0C3")).Guards);
    }

    [Theory]
    [InlineData("il2cpp_object_new", "31C9", true)]
    [InlineData("il2cpp_gc_wbarrier_set_field", "31C931D24531C0", true)]
    [InlineData("il2cpp_gc_wbarrier_set_field", "31C931D2", false)]
    [InlineData("il2cpp_array_new_specific", "31C931D2", true)]
    [InlineData("sample_helper", "31C931D24531C04531C90F57C00F57C90F57D20F57DB", true)]
    [InlineData("sample_helper", "31C931D24531C04531C90F57C00F57C90F57D2", false)]
    public void CheckOnlyWin64ArgumentRegisters(string export, string setup, bool projected)
    {
        bool array = export == "il2cpp_array_new_specific";
        int target = array ? 0x1180 : 0x1170;
        var sample = Guarded(setup + "E8" + Convert.ToHexString(BinarySample.Words(target - 0x1021 - setup.Length / 2)) + "C3");
        BinarySample.Put(sample.Image, 264, 0x2300);
        BinarySample.Put(sample.Image, 268, 64);
        sample.Data(788, 1, 1, 0x2340, 0x2350, 0x2360);
        sample.Data(832, 0x1170);
        sample.Data(848, 0x2380);
        sample.Data(864, 0);
        System.Text.Encoding.ASCII.GetBytes(export + "\0").CopyTo(sample.Image, 1920);
        Convert.FromHexString("4883EC28E86F0000004883C428C3").CopyTo(sample.Image, 0x370);
        Convert.FromHexString("89D2E961000000").CopyTo(sample.Image, 0x380);
        sample.Image[0x3e8] = 0xc3;
        var contract = Extract(sample);
        Assert.Equal(projected, contract.Guards.Length == 1);
        if (array) Assert.Equal("helper il2cpp_array_new_specific", Assert.Single(contract.Calls).RuntimeHelper);
    }

    [Fact]
    public void PreserveOnlyTheSameClassSlotReload()
    {
        var blocks = Split("488B050001000083B8E400000000750F4889C1E800010000488B05E8000000C3");
        var guard = Assert.Single(ClassGuards(blocks));
        Assert.Equal(Register.RAX, guard.PreservedRegister);
        Assert.False(RuntimeGuards.MetadataContinuation(blocks, guard.UserPath, "System.Object", new Win64()));
        Assert.True(RuntimeGuards.MetadataContinuation(blocks, guard.UserPath, "System.Object", new Win64(), preserved: [guard.PreservedRegister]));
        blocks[1].Instructions[^1].MemoryDisplacement64 += 8;
        Assert.Empty(ClassGuards(blocks));
    }

    static GuardProjection[] ClassGuards(BasicBlock[] blocks) => RuntimeGuards.Find(blocks, false, _ => true,
        _ => new(1, 0, "Sample"), _ => false, forwardsToClassInit: _ => true);

    [Theory]
    [InlineData("31DB", "4889F7", true)]
    [InlineData("BB00000000", "4889F7", true)]
    [InlineData("31DBEB00", "4889F7", true)]
    [InlineData("31DBEB00FEC3", "", false)]
    [InlineData("31DB89FB", "", false)]
    [InlineData("31DB", "4889D9", false)]
    [InlineData("31DB", "C781E400000001000000", false)]
    public void RequireAZeroRegisterAndUnchangedClass(string setup, string gap, bool projected)
    {
        var blocks = Split(setup + "488B0D000100003999E4000000" + gap + "7505E800010000C3");
        Assert.Equal(projected, ClassGuards(blocks).Length == 1);
    }
}

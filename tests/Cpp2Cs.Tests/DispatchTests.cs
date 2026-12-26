using Xunit;

namespace Cpp2Cs.Tests;

public class DispatchTests
{
    internal static BinarySample Dispatch(bool hidden, int slot)
    {
        var s = new BinarySample();
        s.Set(19, 0, s.Name("Stage"));
        s.Tables[5][24] = 0x86;
        byte[] method = s.Tables[5].ToArray();
        byte[] type = s.Tables[19].ToArray();
        s.Tables[16].AddRange(BinarySample.Words(3)); s.Tables[19][76] = 1;
        for (int t = 1; t <= 2; t++)
        {
            int p = t * 88;
            s.Tables[19].AddRange(type);
            s.Set(19, p, s.Name(t == 1 ? "IStageController" : "Bounds"));
            s.Set(19, p + 8, t + 2); s.Set(19, p + 28, t == 1 ? 0xa1 : 0x109);
            s.Set(19, p + 36, t == 1 ? 1 : 11); s.Tables[19][p + 64] = (byte)(t == 1 ? 10 : 0);
            s.Set(19, p + 80, t == 2 ? 1 : 0); s.Set(19, p + 84, 0x02000001 + t);
        }
        s.Set(20, 12, 3);
        for (int n = 0; n < 10; n++)
        {
            int p = (1 + n) * 32;
            s.Tables[5].AddRange(method);
            s.Set(5, p, s.Name($"Action{n}")); s.Set(5, p + 4, 1); s.Set(5, p + 8, hidden ? 4 : 1);
            s.Set(5, p + 20, 0x06000002 + n); s.Set(5, p + 24, 0x5c6); s.Set(5, p + 28, n);
        }
        s.Word(48, 11); s.Pointer(56, 1600); s.Word(1600, BinarySample.Base + 4096);
        s.Word(176, 5); s.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 912, 928 }.Index()) s.Pointer(800 + 8 * n, offset);
        s.Data(912, 1, 0, 0x120000); s.Data(928, 2, 0, 0x110000);
        s.Word(208, 3); s.Pointer(216, 1024); s.Word(224, 3); s.Pointer(232, 1056);
        for (int t = 0; t < 3; t++) s.Pointer(1056 + 8 * t, 1088 + 16 * t);
        s.Data(1120, 40); s.Word(1400, 0x20000007);
        List<byte> code = [];
        if (hidden) code.AddRange([0x49, 0x89, 0xc9, 0x48, 0x8d, 0x4c, 0x24, 0x38, 0xba, (byte)slot, 0, 0, 0, 0x4c, 0x8b, 5]);
        else code.AddRange([0x49, 0x89, 0xc8, 0xb9, (byte)slot, 0, 0, 0, 0x48, 0x8b, 0x15]);
        code.AddRange(BinarySample.Words(0x2000 + 1400 - (0x1000 + code.Count + 4)));
        code.AddRange([0xe8, 0x80, 0, 0, 0, 0xc3]); code.ToArray().CopyTo(s.Image, 512);
        return s;
    }

    static CallSite[] Calls(BinarySample s) => s.Read((pe, m) =>
    {
        var r = Registrations.Find(pe, m);
        return Slice.Extract(pe, m, r, new(pe, m, r), Small.Key)[0].Calls;
    });

    [Theory]
    [InlineData(false, 3)]
    [InlineData(false, 4)]
    [InlineData(true, 5)]
    public void InterfaceCallUsesTypeMethodList(bool hidden, int slot)
    {
        var call = Assert.Single(Calls(Dispatch(hidden, slot)));
        Assert.Equal(slot, call.Slot);
        Assert.Contains($"IStageController::Action{slot}", Assert.Single(call.Candidates));
        Assert.Equal(hidden, call.Candidates[0].Contains("result stack"));
    }

    [Theory]
    [InlineData("<Read>d__1", "MoveNext")]
    [InlineData("<>c", "<Read>b__1_0")]
    [InlineData("<>c__DisplayClass1_0", "<Read>b__0")]
    public void GeneratedTypeKeepsIndependentBody(string type, string method)
    {
        var s = Dispatch(false, 3);
        s.Set(19, 88, s.Name(type)); s.Set(19, 88 + 28, 1); s.Set(19, 88 + 12, 1);
        s.Tables[15].AddRange(BinarySample.Words(1)); s.Tables[19][72] = 1;
        s.Set(5, 32, s.Name(method)); s.Word(1608, BinarySample.Base + 0x1050);
        s.Image[512] = s.Image[592] = 0xc3;
        var bodies = s.Read((pe, m) => { var r = Registrations.Find(pe, m); return Slice.Extract(pe, m, r, new(pe, m, r), Small.Key); });
        Assert.Equal(2, bodies.Length);
        Assert.Equal(Small.Key, bodies[1].Identity.OwnerKey);
        Assert.Equal("Sample.dll!0x06000002", bodies[1].Key);
        Assert.NotEqual(bodies[0].Entry, bodies[1].Entry);
    }

    [Fact]
    public void IndirectVectorGetterBroadcastsY()
    {
        var s = Dispatch(true, 3);
        s.Set(19, 176, s.Name("Vector3")); s.Set(19, 180, s.Name("UnityEngine")); s.Data(1120, 28);
        int offset = Array.IndexOf(s.Image, (byte)0xc3, 512, 64);
        new byte[] { 0xf2, 0x0f, 0x10, 0, 0x0f, 0xc6, 0xc0, 0x55, 0xc3 }.CopyTo(s.Image, offset);
        var use = s.Read((pe, m) => { var r = Registrations.Find(pe, m); return Assert.Single(Slice.Extract(pe, m, r, new(pe, m, r), Small.Key)[0].Vectors); });
        Assert.Equal("y", use.Axis);
    }

    [Theory]
    [InlineData(false, 16, true)]
    [InlineData(true, 0, false)]
    public void EnumStoreUsesDeclaredWidthButNotOpenGenericOffsetZero(bool open, int offset, bool known)
    {
        var s = Dispatch(false, 3);
        s.Data(272, 8 << 16); s.Set(19, 176 + 80, 3); s.Set(19, 176 + 20, 0);
        s.Tables[19][68] = 1; s.Tables[11].AddRange(BinarySample.Words(s.Name("Mask"), 4, 0x04000001));
        s.Pointer(1024, 2500); s.Data(2500, offset);
        if (open)
        {
            s.Tables[14].AddRange(BinarySample.Words(0, 1, 0, 0));
            s.Tables[12].AddRange(BinarySample.Words(0, s.Name("T"), 65535, 0)); s.Set(19, 24, 0);
        }
        new byte[] { 0xc7, 0x41, (byte)offset, 255, 255, 255, 255, 0xc3 }.CopyTo(s.Image, 512);
        var fields = s.Read((pe, m) => { var r = Registrations.Find(pe, m); return Slice.Extract(pe, m, r, new(pe, m, r), Small.Key)[0].Fields; });
        if (known) Assert.Equal("-1", Assert.Single(fields).Value);
        else Assert.Empty(fields);
    }

    [Fact]
    public void EightByteStructNeedsNoReturnBuffer()
    {
        var s = Dispatch(false, 3);
        s.Data(1120, 24); s.Set(5, 4 * 32 + 8, 4);
        var result = Assert.Single(Calls(s)).Result!;
        Assert.False(result.Indirect);
        Assert.Equal(Iced.Intel.Register.RAX, result.Register);
    }

    [Fact]
    public void InterfaceGetterKeepsClosedRosterResult()
    {
        var s = Dispatch(false, 3);
        s.Set(19, 176, s.Name("Roster")); s.Set(19, 176 + 80, 0); s.Data(928, 2, 0, 0x120000);
        s.Tables[14].AddRange(BinarySample.Words(2, 1, 0, 0));
        s.Tables[12].AddRange(BinarySample.Words(0, s.Name("TItem"), 65535, 0)); s.Set(19, 176 + 24, 0);
        s.Word(176, 6); s.Pointer(840, 2000); s.Pointer(2000, 2032); s.Data(2008, 0x150000);
        s.Pointer(2032, 928); s.Pointer(2040, 2064); s.Word(2064, 1); s.Pointer(2072, 2096); s.Pointer(2096, 264);
        s.Set(5, 4 * 32 + 8, 5);
        var call = Assert.Single(Calls(s));
        Assert.Contains("->Roster<System.Double>", Assert.Single(call.Candidates));
        Assert.Equal(2, Assert.Single(call.Arguments, a => a.Role == "receiver").Position);
    }

    [Theory]
    [InlineData(0x140, true)]
    [InlineData(0x150, false)]
    public void VirtualPairRequiresCalibratedSlot(int infoOffset, bool resolves)
    {
        var s = Dispatch(false, 0);
        s.Set(19, 28, 1); s.Set(5, 24, 0x46); s.Set(5, 28, 0);
        s.Word(1400, 0x60000001);
        List<byte> code = [0x48, 0x89, 0xcb, 0x48, 0x8b, 1, 0x48, 0x8b, 0x15];
        code.AddRange(BinarySample.Words(0x2000 + 1400 - (0x1000 + code.Count + 4)));
        code.AddRange([0xff, 0x90, 0x38, 1, 0, 0, 0x48, 0x89, 0xd9, 0x48, 0x8b, 1, 0x48, 0x8b, 0x90]);
        code.AddRange(BinarySample.Words(infoOffset)); code.AddRange([0xff, 0x90, 0x38, 1, 0, 0, 0xc3]);
        code.ToArray().CopyTo(s.Image, 512);
        var calls = Calls(s);
        Assert.Equal(2, calls.Length);
        Assert.Equal(resolves, calls[1].Slot == 0);
    }
}

using System.Globalization;
using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public class PseudoViewTests
{
    static string Evidence(BinarySample sample, string key = Small.Key) => sample.Read((pe, metadata) =>
    {
        var registration = Registrations.Find(pe, metadata);
        var slicer = new Slice(pe, metadata, registration, new(pe, metadata, registration));
        var family = slicer.Extract(key, evidence: true);
        return ModelBody.Evidence(pe.Base, key, family, slicer);
    });

    [Fact]
    public void SecondaryDispatchCannotRelabelAStateOrItsSuccessors()
    {
        var body = new MethodContract(Small.Key, "MoveNext", 1, new("Sample.dll", "Worker", 1, 0, null))
        {
            Blocks = [
                new(1, [], [new("taken", 2, []), new("otherwise", 3, [])]),
                new(2, [], [new("taken", 4, []), new("otherwise", 3, [])]),
                new(3, [], []), new(4, [], [new("next", 5, [])]), new(5, [], []), new(6, [], [])
            ]
        };
        var phases = StatePhases.Classify(body, new([0, 1], new() { [0] = 3, [1] = 4 }, [1]));
        Assert.Equal(["dispatch", "unassigned", "state 0", "state 1", "state 1", "unassigned"],
            body.Blocks.Select(b => phases[b.Start]));
    }

    [Fact]
    public void FormatSignedOperandsAtTheirNativeWidthRegardlessOfCulture()
    {
        var sample = new BinarySample();
        Convert.FromHexString("B0FF66B8FEFFB8FDFFFFFF04FC6605FBFF05FAFFFFFF4883C0F9C3").CopyTo(sample.Image, 512);
        var original = CultureInfo.CurrentCulture;
        var culture = (CultureInfo)original.Clone();
        culture.NumberFormat.NegativeSign = "~";
        try
        {
            CultureInfo.CurrentCulture = culture;
            string view = Evidence(sample);
            Assert.Contains("AL = -1;", view);
            Assert.Contains("AX = -2;", view);
            Assert.Contains("EAX = -3;", view);
            Assert.Contains("AL += -4;", view);
            Assert.Contains("AX += -5;", view);
            Assert.Contains("EAX += -6;", view);
            Assert.Contains("RAX += -7;", view);
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Theory]
    [InlineData("80F901", "cl")]
    [InlineData("6683F901", "cx")]
    [InlineData("83F901", "ecx")]
    public void KeepPartialParameterComparisonsAtRegisterWidth(string compare, string register)
    {
        var sample = RepairFixture.Create().Sample;
        sample.Data(272, 10 << 16);
        Convert.FromHexString(compare + "7401C3C3").CopyTo(sample.Image, 576);
        string view = Evidence(sample, "Sample.dll!0x06000002");
        Assert.Contains($"if ({register} == 1)", view);
        Assert.DoesNotContain("if (arg0 == 1)", view);
    }

    [Fact]
    public void BindEnumComparisonsArgumentsAndReturnsOnlyToTheirDeclaredType()
    {
        var s = DispatchTests.Dispatch(false, 0);
        s.Data(272, 8 << 16);
        s.Data(1120, 20);
        s.Set(19, 176, s.Name("Mode"));
        s.Set(19, 176 + 80, 3);
        s.Set(19, 176 + 20, 0);
        s.Set(19, 176 + 68, 5);
        s.Pointer(1040, 2500);
        s.Data(2500, 0, 0, 0, 0, 0);
        s.Word(176, 6);
        s.Pointer(840, 1184);
        s.Data(1184, 2, 0, 0x118056);
        foreach (var (index, name) in new[] { "Negative", "Next", "Alias", "Done", "Unused" }.Index())
        {
            s.Tables[11].AddRange(BinarySample.Words(s.Name(name), 5, 0x04000001 + index));
            s.Tables[7].AddRange(BinarySample.Words(index, 0, index * 4));
        }
        s.Tables[8].AddRange(BinarySample.Words(-1, 2, 2, 3, 4));
        s.Tables[6].AddRange(BinarySample.Words(1, 0, 4));
        for (int n = 0; n < 2; n++)
        {
            s.Set(5, n * 32 + 8, 4);
            s.Set(5, n * 32 + 12, n);
            s.Set(5, n * 32 + 24, 0x96);
            s.Set(5, n * 32 + 28, 0x1ffff);
            s.Tables[10].AddRange(BinarySample.Words(s.Name("mode"), 0x08000001 + n, 4));
        }
        s.Word(1608, BinarySample.Base + 0x1040);
        Convert.FromHexString("83F9FFB902000000E833000000B803000000C3").CopyTo(s.Image, 512);
        s.Image[576] = 0xc3;
        string view = Evidence(s);
        Assert.Contains("callee Sample.dll!0x06000002 static Mode IStageController.Action0(Mode mode = (Mode)(2))", view);
        Assert.Contains("enum -1 = Mode.Negative", view);
        Assert.Contains("enum 2 = Mode.Next", view);
        Assert.Contains("enum 2 = Mode.Alias", view);
        Assert.Contains("enum 3 = Mode.Done", view);
        Assert.DoesNotContain("Mode.Unused", view);
        Assert.DoesNotContain("Action1", view);
        Assert.Contains("mode@0=2", view);
        Assert.DoesNotContain("\"Candidates\":", view);

        s.Set(10, 8, 0);
        Convert.FromHexString("83F9047407B802000000EB05B803000000C3").CopyTo(s.Image, 512);
        string merged = Evidence(s);
        Assert.Contains("return alternatives {2,3}", merged);
        Assert.Contains("enum 2 = Mode.Next", merged);
        Assert.Contains("enum 3 = Mode.Done", merged);
        Assert.DoesNotContain("Mode.Unused", merged);
    }

    [Fact]
    public void LimitForeignFieldsToTypedReferencesAndKeepCurrentOffsets()
    {
        var s = DispatchTests.Dispatch(false, 0);
        s.Set(19, 68, 2);
        s.Set(19, 88 + 32, 2);
        s.Set(19, 88 + 68, 2);
        s.Tables[11].AddRange(BinarySample.Words(s.Name("peer"), 3, 0x04000001, s.Name("other"), 0, 0x04000002,
            s.Name("position"), 0, 0x04000003, s.Name("unrelated"), 0, 0x04000004));
        s.Pointer(1024, 2500);
        s.Pointer(1032, 2512);
        s.Data(2500, 16, 24);
        s.Data(2512, 32, 40);
        Convert.FromHexString("488B4110F20F104020C3").CopyTo(s.Image, 512);
        string view = Evidence(s);
        Assert.Contains("fields IStageController Stage.peer +0x10", view);
        Assert.Contains("fields double Stage.other +0x18", view);
        Assert.Contains("foreign double IStageController.position +0x20", view);
        Assert.DoesNotContain("unrelated", view);
    }

    [Fact]
    public void IncludeCapturedFieldsFromTheLinkedDisplayClass()
    {
        var sample = DispatchTests.Dispatch(false, 0);
        sample.Set(19, 88, sample.Name("<>c__DisplayClass0_0"));
        sample.Set(19, 88 + 12, 1);
        sample.Set(19, 88 + 68, 1);
        sample.Set(5, 32, sample.Name("<Read>b__0"));
        sample.Set(5, 64, sample.Name("<Read>b__1"));
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("limit"), 0, 0x04000001));
        sample.Pointer(1032, 2500);
        sample.Data(2500, 16);
        sample.Image[512] = 0xc3;
        string view = Evidence(sample);
        Assert.Contains("capture double Stage+<>c__DisplayClass0_0.limit +0x10", view);
        Assert.Contains("<Read>b__1", view);
        Assert.Contains("unknown: no native entry", view);
        Assert.DoesNotContain("Action2", view);
    }

    [Fact]
    public void KeepGeneratedBodiesAndSiblingLinksWithoutRepeatingFacts()
    {
        var (s, _) = RepairFixture.Create();
        s.Set(5, 30 * 32, s.Name("<Read0>b__0"));
        string family = Evidence(s);
        Assert.Contains("generated child", family);
        Assert.Contains("child Sample.dll!0x0600001F", family);
        Assert.Contains("child Sample.dll!0x06000020", family);
        Assert.DoesNotContain("\"CompleteExtent\"", family);
        string child = Evidence(s, "Sample.dll!0x06000020");
        Assert.Contains("owner " + Small.Key, child);
        Assert.Contains("sibling Sample.dll!0x0600001F", child);
        Assert.DoesNotContain("Read2(", child);
        s.Set(5, 32, s.Name("Read0"));
        Assert.DoesNotContain("sibling ", Evidence(s, "Sample.dll!0x06000020"));
    }

    [Fact]
    public void KeepRawProjectedInstructionsUnknownCallsAndUnmappedControlFlow()
    {
        const ulong entry = BinarySample.Base + 0x1000;
        var ops = Decoder.Create(64, Convert.FromHexString("85C97402FFD0E8100000000F31FFE0"), entry).ToArray();
        var body = new MethodContract(Small.Key, "Test", entry, new("Sample.dll", "Test", 1, 0, null))
        {
            RawBlocks = [new(entry, ops, [])],
            Blocks = [new(entry, ops[2..], [])],
            Guards = [new(entry, ops[2].IP, "cold null fault")],
            Calls = [new(ops[2].IP, []), new(ops[3].IP, []) { IsRuntimeHelper = true }],
            Unknowns = [new(ops[4].IP, "opaque effect"), new(0, "missing ownership")],
            OpaqueHandler = true
        };
        string view = PseudoView.Render(BinarySample.Base, Small.Key, [body], true);
        Assert.Contains("[null-trap]", view);
        Assert.Contains("unknown call", view);
        Assert.Contains("unknown helper", view);
        Assert.Contains("unknown: opaque effect", view);
        Assert.Contains("unknown: missing ownership", view);
        Assert.Contains("extent=incomplete [opaque handler]", view);
        foreach (var op in ops)
            Assert.Single(view.Split('\n'), line => line.Contains($"{op.IP - BinarySample.Base:X} ") && line.Contains($"native({op})"));
    }

    [Fact]
    public void PreserveModelLiteralBitsAndAllUnresolvedSites()
    {
        string scalar = Evidence(new BinarySample());
        Assert.Contains("1d [8B 0x3FF0000000000000]", scalar);
        var sample = new BinarySample();
        Convert.FromHexString("FFD00F31C3").CopyTo(sample.Image, 512);
        string view = Evidence(sample);
        Assert.Contains("1000 unknown call", view);
        Assert.Contains("native(call rax)", view);
        Assert.Contains("unknown: unresolved call", view);
        Assert.Contains("1002 native(rdtsc) | unknown: unresolved native effect", view);
        Assert.Contains("1004 native(ret) | return unknown", view);
    }

    [Fact]
    public void ShowLoopAndConditionalArmsWithoutDuplicatingTheReturn()
    {
        string loop = Evidence(RepairFixture.Create(loop: true).Sample, "Sample.dll!0x06000002");
        Assert.Contains("loop {", loop);
        Assert.Contains("EAX -= 1;", loop);
        Assert.Contains("} else {", loop);
        Assert.Single(loop.Split('\n'), line => line.Contains("native(ret)"));
        string branch = Evidence(RepairFixture.Create().Sample, "Sample.dll!0x06000002");
        Assert.Contains("if (arg0 == 1)", branch);
        Assert.Contains("return 8;", branch);
    }
}

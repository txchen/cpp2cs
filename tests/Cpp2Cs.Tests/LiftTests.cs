using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public class LiftTests
{
    static Instruction[] Decode(params byte[] bytes)
    {
        List<Instruction> decoded = [];
        var decoder = new Amd64();
        for (int n = 0; n < bytes.Length;)
        {
            var i = decoder.Decode(bytes.AsSpan(n), (uint)n);
            Assert.False(i.IsInvalid);
            decoded.Add(i);
            n += i.Length;
        }
        return decoded.ToArray();
    }

    [Theory]
    [InlineData("System.Single", 0x3f000000u, "0.5f")]
    [InlineData("System.Int32", 1000u, "1000")]
    [InlineData("System.Int32", uint.MaxValue, "-1")]
    public void StoreUsesDestinationType(string type, uint bits, string expected) => Assert.Equal(expected, Slice.Immediate(type, bits, 4));

    [Theory]
    [InlineData(false, 3)]
    [InlineData(false, 4)]
    [InlineData(true, 3)]
    public void InterfaceSlotFollowsReturnBuffer(bool hidden, int slot)
    {
        var abi = new Win64();
        var frame = new CallFrame();
        int offset = hidden ? 1 : 0;
        if (hidden) frame.Assign(Register.RCX, new("buffer", "bounds"));
        frame.Assign(abi.Argument(offset, false).Register, new("integer", slot.ToString(), (uint)slot));
        frame.Assign(abi.Argument(offset + 1, false).Register, new("type", "IStage"));
        frame.Assign(abi.Argument(offset + 2, false).Register, new("receiver", "Stage"));
        var slots = new Dictionary<string, int[]> { ["IStage"] = Enumerable.Range(10, 10).ToArray() };
        var binding = frame.Interface(abi, hidden, slots, _ => Win64.HiddenBuffer(hidden ? 24 : 8), (r, t) => r == "Stage" && t == "IStage");
        Assert.Equal(10 + slot, binding!.Method);
        Assert.Equal(hidden, binding.Buffer != null);
        Assert.Equal("Stage", binding.Receiver.Text);
    }

    [Fact]
    public void PartialWriteKillsSlotAndStackPositionTracksRsp()
    {
        var frame = new CallFrame();
        foreach (var i in Decode(0xb9, 3, 0, 0, 0, 0x48, 0x89, 0x4c, 0x24, 0x20, 0x48, 0x83, 0xec, 8, 0x0f, 0x94, 0xc1)) frame.Step(i, _ => null, null);
        Assert.Null(frame.Value(Register.RCX));
        Assert.Equal(3ul, frame.Argument(new Win64(), 5, false)!.Bits);
        foreach (var i in Decode(0xb9, 3, 0, 0, 0, 0x89, 0x4c, 0x24, 0x28)) frame.Step(i, _ => null, null);
        Assert.NotNull(frame.Argument(new Win64(), 5, false, 4));
        Assert.Null(frame.Argument(new Win64(), 5, false, 8));
    }

    [Fact]
    public void RegisterWidthControlsSlotValidity()
    {
        var frame = new CallFrame();
        frame.Assign(Register.RCX, new("integer", "all bits", ulong.MaxValue));
        frame.Step(Decode(0x89, 0xc9)[0], _ => null, null);
        Assert.Equal((ulong)uint.MaxValue, frame.Value(Register.RCX)!.Bits);
        frame.Step(Decode(0x66, 0xb9, 1, 0)[0], _ => null, null);
        Assert.Null(frame.Value(Register.RCX));
    }

    [Theory]
    [InlineData(0x85, true)]
    [InlineData(0x39, false)]
    public void PredicateKeepsBitTestDistinctFromComparison(byte opcode, bool bitTest)
    {
        var s = new BinarySample(); new byte[] { opcode, 0xc9, 0x74, 1, 0xc3, 0xc3 }.CopyTo(s.Image, 512);
        string draft = s.Read((pe, m) => { var r = Registrations.Find(pe, m); return Slice.Render(pe, m, r, new(pe, m, r), Small.Key); });
        Assert.Equal(bitTest, draft.Contains(" & ", StringComparison.Ordinal));
        Assert.Contains("if (", draft);
    }

    [Fact]
    public void VectorLaneRequiresOneUnspilledAxis()
    {
        byte[] lane = [0xf2, 0x0f, 0x10, 0, 0x0f, 0xc6, 0xc0, 0x55];
        Assert.Equal("y", VectorLanes.Read(Decode([.. lane, 0xc3])));
        Assert.Null(VectorLanes.Read(Decode(lane)));
        Assert.Null(VectorLanes.Read(Decode([.. lane, 0x0f, 0x57, 0xc0])));
        Assert.Null(VectorLanes.Read(Decode([.. lane, 0xf3, 0x0f, 0x10, 0x48, 8])));
        Assert.Null(VectorLanes.Read(Decode(0xf2, 0x0f, 0x10, 0, 0xf2, 0x0f, 0x11, 4, 0x24)));
    }

    [Fact]
    public void InvertedMaskPreservesBranchPolarity()
    {
        var ops = Decode(0x83, 0xe8, 3, 0xa9, 0xfa, 0xff, 0xff, 0xff, 0x75, 1, 0xc3, 0xc3);
        var blocks = ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>());
        SparseSwitch.Annotate(blocks);
        var cases = Assert.Single(blocks[0].Edges, e => e.Kind == "case");
        Assert.Equal(new long[] { 3, 4, 7, 8 }, cases.Cases);
        Assert.Equal(10ul, cases.Target);
    }

    static MethodContract Contract(BinarySample sample) => sample.Read((pe, m) =>
    {
        var registration = Registrations.Find(pe, m);
        return Slice.Extract(pe, m, registration, new(pe, m, registration), Small.Key)[0];
    });

    [Fact]
    public void ConstructorStoresStopWhenReceiverChanges()
    {
        var s = new BinarySample();
        s.Set(5, 0, s.Name(".ctor")); s.Tables[5][24] = 0x86;
        s.Set(5, 8, 5); s.Tables[19][68] = 3;
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Count"), 3, 0x04000001, s.Name("Scale"), 4, 0x04000002, s.Name("Mask"), 3, 0x04000003));
        s.Word(176, 6); s.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 912, 928, 944 }.Index()) s.Pointer(800 + 8 * n, offset);
        s.Data(912, 0, 0, 8 << 16); s.Data(928, 0, 0, 12 << 16); s.Data(944, 0, 0, 1 << 16);
        s.Pointer(280, 960); s.Data(960, 16, 20, 24);
        new byte[] { 0xc7, 0x41, 16, 0xe8, 3, 0, 0, 0xc7, 0x41, 20, 0, 0, 0, 0x3f, 0xc7, 0x41, 24, 255, 255, 255, 255, 0x48, 0x89, 0xc1, 0xc7, 0x41, 16, 1, 0, 0, 0, 0xc3 }.CopyTo(s.Image, 512);
        Assert.Equal(new[] { "1000", "0.5f", "-1" }, Contract(s).Fields.Select(f => f.Value));
    }

    [Fact]
    public void CountScalarOccurrencesAtLastReadableWord()
    {
        var s = new BinarySample();
        for (int n = 0; n < 3; n++)
        {
            new byte[] { 0xf3, 0x0f, 0x58, 5 }.CopyTo(s.Image, 512 + 8 * n);
            BinarySample.Put(s.Image, 516 + 8 * n, 0x2ffc - (0x1008 + 8 * n));
        }
        s.Data(4092, 0x3f000000); s.Image[536] = 0xc3;
        Assert.Equal(new[] { "0.5f", "0.5f", "0.5f" }, Contract(s).Literals.Select(l => l.Text));
    }

    [Theory]
    [InlineData("table")]
    [InlineData("mask")]
    [InlineData("bits")]
    public void DispatchFormsAgreeOnCaseReturns(string form)
    {
        var sample = new BinarySample(); sample.Data(272, 8 << 16);
        List<byte> code = [0x83, 0xe9, 3];
        if (form == "table")
        {
            code.AddRange([0x83, 0xf9, 5, 0x77, 0x48, 0x48, 0x8d, 0x15]);
            code.AddRange(BinarySample.Words(-(0x1000 + code.Count + 4)));
            code.AddRange([0x8b, 0x84, 0x8a, 0, 0x26, 0, 0, 0x48, 1, 0xd0, 0xff, 0xe0]);
            sample.Data(1536, 0x1040, 0x1040, 0x1050, 0x1050, 0x1040, 0x1040);
        }
        else if (form == "mask") code.AddRange([0xf7, 0xc1, 0xfa, 0xff, 0xff, 0xff, 0x75, 0x45, 0xeb, 0x33]);
        else code.AddRange([0x83, 0xf9, 5, 0x77, 0x48, 0x48, 0xb8, 0x33, 0, 0, 0, 0, 0, 0, 0, 0x48, 0x0f, 0xa3, 0xc8, 0x73, 0x38, 0xeb, 0x26]);
        code.ToArray().CopyTo(sample.Image, 512);
        new byte[] { 0xb8, 1, 0, 0, 0, 0xc3 }.CopyTo(sample.Image, 512 + 64);
        new byte[] { 0xb8, 2, 0, 0, 0, 0xc3 }.CopyTo(sample.Image, 512 + 80);
        var contract = Contract(sample);
        var map = Assert.Single(contract.Switches);
        string? Value(ulong target)
        {
            var b = contract.Blocks.Single(b => b.Start == target);
            if (b.Edges is [{ Kind: "goto" } edge]) return Value(edge.Target);
            return Assert.Single(contract.Returns, r => r.Site == b.Instructions[^1].IP).Value;
        }
        Assert.Equal("2", Value(map.Default));
        Assert.Equal(new long[] { 3, 4, 7, 8 }, map.Arms.Where(a => Value(a.Target) == "1").SelectMany(a => a.Cases));
    }

    [Fact]
    public void BitTestRestoresBaseAndClipsMask()
    {
        var ops = Decode(0x83, 0xe9, 4, 0x83, 0xf9, 8, 0x77, 16, 0x48, 0xb8, 0x81, 0, 0, 0, 0, 0, 0, 0x80, 0x48, 0x0f, 0xa3, 0xc8, 0x72, 1, 0xc3, 0xc3);
        var blocks = ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>());
        SparseSwitch.Annotate(blocks);
        var map = Assert.Single(SwitchArms.Read(blocks, []));
        Assert.Equal(new long[] { 4, 11 }, Assert.Single(map.Arms).Cases);
    }

    [Fact]
    public void BoundsFaultRequiresTheTestedArrayAndIndex()
    {
        var ops = Decode(Convert.FromHexString("483B511873058B449120C3E820000000CC"));
        var target = ops[^2].NearBranchTarget;
        GuardProjection[] Guards(bool bounds) => RuntimeGuards.Find(ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>()),
            false, _ => true, _ => null, _ => false, arrayElementSize: _ => 4, boundsThrow: a => bounds && a == target);
        Assert.Empty(Guards(false));
        var guards = Guards(true);
        Assert.Equal("cold array bounds fault", Assert.Single(guards).Reason);
        Assert.Empty(RuntimeGuards.Project(ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>()), guards, 0)[0].Instructions);
        ops[2].MemoryIndex = Register.R8;
        Assert.Empty(Guards(true));
    }

    [Fact]
    public void ColdTrapRequiresTheTypedThrowTarget()
    {
        var ops = Decode(0x48, 0x85, 0xc9, 0x74, 4, 0x8b, 0x41, 16, 0xc3, 0x33, 0xc9, 0xe8, 0x20, 0, 0, 0, 0xcc);
        var blocks = ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>());
        Assert.Empty(RuntimeGuards.Find(blocks, false, _ => true, _ => null, _ => true));
        Assert.Single(RuntimeGuards.Find(blocks, false, _ => true, _ => null, _ => true, forwardsToNullThrow: a => a == ops[^2].NearBranchTarget));
    }

    [Fact]
    public void KeepOnlyDistinctNullBranchesAtLiveSites()
    {
        NullBranch guard = new(3, "arg0", 16, 5);
        NullBranch user = new(8, "arg1", 14, 10);
        Assert.Equal(user, Assert.Single(Slice.LiveNullBranches([guard, user, user], [5, 8, 10, 14])));
    }

    [Fact]
    public void NullFaultProjectionPreservesUserAndHandlerPaths()
    {
        var ops = Decode(0x48, 0x85, 0xc9, 0x74, 4, 0x8b, 0x41, 16, 0xc3, 0xe8, 0x20, 0, 0, 0, 0x0f, 0x0b);
        var blocks = ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>());
        Assert.Empty(RuntimeGuards.Find(blocks, false, _ => true, _ => null, _ => true));
        ulong target = ops[^2].NearBranchTarget;
        var guards = RuntimeGuards.Find(blocks, false, _ => true, _ => null, _ => true, nullThrow: target);
        Assert.Equal("cold null fault", Assert.Single(guards).Reason);
        Assert.Equal(2, RuntimeGuards.Project(blocks, guards, 0).Length);
        ops[2].Code = Code.Lea_r32_m;
        var addressOnly = ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>());
        Assert.Empty(RuntimeGuards.Find(addressOnly, false, _ => true, _ => null, _ => true, nullThrow: target));
        Assert.Empty(RuntimeGuards.Find(blocks, true, _ => true, _ => null, _ => true));
        Assert.Empty(RuntimeGuards.Find(blocks, false, _ => false, _ => null, _ => true));
    }

    [CatalogTheory]
    [InlineData("CONST_STRING_MISSING", "LOG_STRING_MISSING", "TRUNCATED_STRING_MISSING")]
    public void ClassifyTheCheckedDiagnosticArrayWithoutHidingAnotherUse(params string[] codes)
    {
        var ops = Decode(Convert.FromHexString("488b0d00000000ba01000000e800000000488bd8488b35000000004885f67400488b0b488b4940488b16e80000000084c07400488b350000000048897320488bd3488b0d00000000e800000000c30f0b"));
        ops[6].NearBranch64 = ops[13].IP;
        ops[12].NearBranch64 = ops[^1].IP;
        SlotUse[] slots = [new(ops[0].IP, new(1, 0, "System.Object")), new(ops[4].IP, new(5, 1, "detail")), new(ops[13].IP, new(5, 1, "detail")), new(ops[16].IP, new(5, 2, "{0}"))];
        CallSite log = new(ops[17].IP, ["UnityEngine.CoreModule.dll!UnityEngine.Debug::LogFormat(System.String,System.Object[])->System.Void"]);
        var reload = Assert.Single(DiagnosticArray.Read(ops, slots, [log], ops[2].NearBranchTarget, ops[10].NearBranchTarget));
        Assert.Empty(DiagnosticArray.Read(ops, slots[..^2], [log], ops[2].NearBranchTarget, ops[10].NearBranchTarget));
        MethodContract empty = new("Sample", "", 0, new("Sample.dll", "Logger", 1, 0, null)) { CompleteExtent = true };
        var partial = empty with { CompleteExtent = false, DiagnosticReloads = [reload], Fragments = [new(0, 256, 0)], Calls = [log] };
        Assert.Equal(codes[1], Assert.Single(LiteralParity.Strings(partial, empty, 0, null)).Code);
        CallSite work = new(128, ["Send"]) { Arguments = [new(0, "key", "System.String", new("usage", "detail"))], Result = new("System.Void", default, false, null) };
        Assert.Equal(codes[2], Assert.Single(LiteralParity.Strings(partial with { Calls = [log, work] }, empty, 0, null)).Code);
        Assert.Equal(codes[0], Assert.Single(LiteralParity.Strings(partial with { CompleteExtent = true, Calls = [log, work] }, empty, 0, null)).Code);
    }

    [Fact]
    public void SetccMaskUsesOriginalValueForExclusion()
    {
        var ops = Decode(0x8d, 0x51, 0xfd, 0xf7, 0xc2, 0xfa, 0xff, 0xff, 0xff, 0x0f, 0x94, 0xc0, 0x83, 0xf9, 7, 0x0f, 0x95, 0xc2, 0x20, 0xd0, 0xc3);
        var blocks = ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>());
        var result = Assert.Single(SparseSwitch.Values(blocks));
        Assert.True(result.CaseValue);
        Assert.Equal(new long[] { 3, 4, 8 }, result.Cases);
    }

    [Fact]
    public void ProjectTwoTaggedSlotsAndKeepTheRegisterSave()
    {
        var ops = Decode(Convert.FromHexString("803D0000000000488BF97500488D0D00000000E800000000488D0D00000000E800000000C6050000000001C3"));
        ops[0].MemoryDisplacement64 = ops[^2].MemoryDisplacement64 = 256;
        ops[2].NearBranch64 = ops[^1].IP;
        ops[3].MemoryDisplacement64 = 272;
        ops[5].MemoryDisplacement64 = 280;
        ops[4].NearBranch64 = ops[6].NearBranch64 = 512;
        BasicBlock[] Blocks() => ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>());
        MetadataGuard[] Matches() => RuntimeGuards.MetadataGuards(Blocks(), a => a == 256, a => a is 272 or 280, a => a == 512).ToArray();
        var guard = Assert.Single(Matches());
        Assert.True(guard.TaggedSlots);
        Assert.True(RuntimeGuards.MetadataContinuation(Blocks()[^1], "System.Void"));
        Assert.False(RuntimeGuards.MetadataContinuation(Blocks()[^1], "System.Int32"));
        Assert.Equal(new[] { ops[4].IP, ops[6].IP }, guard.Calls);
        var projected = RuntimeGuards.Project(Blocks(), [guard.Projection], 0);
        Assert.Equal(ops[1], Assert.Single(projected[0].Instructions));
        Assert.Equal(ops[^1].IP, Assert.Single(projected[0].Edges).Target);
        ops[6].NearBranch64++;
        Assert.Empty(Matches());
    }

    [Fact]
    public void MetadataFlagDoesNotProveHelperEffects()
    {
        var ops = Decode(0x80, 0x3d, 0x39, 0, 0, 0, 0, 0x75, 19, 0x48, 0x8d, 0x0d, 0x40, 0, 0, 0, 0xe8, 64, 0, 0, 0, 0xc6, 5, 0x24, 0, 0, 0, 1, 0xc3);
        var blocks = ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>());
        Assert.Equal(ops[3].IP, Assert.Single(Assert.Single(RuntimeGuards.MetadataGuards(blocks, _ => true, _ => true, _ => true)).Calls));
        Assert.Empty(RuntimeGuards.MetadataGuards(blocks, _ => false, _ => true, _ => true));
        Assert.Empty(RuntimeGuards.MetadataGuards(blocks, _ => true, _ => false, _ => true));
        Assert.Empty(RuntimeGuards.Find(blocks, false, _ => true, _ => new(1, 0, "Stage"), _ => true));
        Assert.Empty(RuntimeGuards.Find(blocks, false, _ => true, _ => null, _ => true));
    }

    [Fact]
    public void ClassInitRequiresTheSameClassAtTheHelper()
    {
        var ops = Decode(0x48, 0x8b, 0x0d, 64, 0, 0, 0, 0xf6, 0x81, 0x33, 1, 0, 0, 2, 0x74, 14, 0x83, 0xb9, 0xe0, 0, 0, 0, 0, 0x75, 5, 0xe8, 32, 0, 0, 0, 0xc3);
        var blocks = ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>());
        Assert.Empty(RuntimeGuards.Find(blocks, false, _ => true, _ => new(1, 0, "Stage"), _ => false));
        Assert.Equal("runtime class init", Assert.Single(RuntimeGuards.Find(blocks, false, _ => true, _ => new(1, 0, "Stage"), _ => false, ops[^2].NearBranchTarget)).Reason);
        Assert.Empty(RuntimeGuards.Find(blocks, false, _ => false, _ => new(1, 0, "Stage"), _ => false));
    }

    [Fact]
    public void MustJoinDropsSlotWrittenOnOnlyOneArm()
    {
        var left = new CallFrame();
        left.Assign(Register.RCX, new("receiver", "First", Origin: "first"));
        left.Assign(Register.RDX, new("member", "First", 0x140));
        var right = new CallFrame(); right.Assign(Register.RCX, new("receiver", "Second", Origin: "second"));
        Assert.True(left.Meet(right, (_, _) => "Shared", 16));
        Assert.Equal("Shared", left.Value(Register.RCX)!.Text);
        Assert.Null(left.Value(Register.RDX));
        Assert.False(left.Meet(right, (_, _) => "Shared", 16));
    }

    [Fact]
    public void AdjacentComparisonExcludesOneOriginalValue()
    {
        var ops = Decode(0x8d, 0x41, 0xfd, 0xa9, 0xfa, 0xff, 0xff, 0xff, 0x75, 6, 0x83, 0xf9, 7, 0x74, 1, 0xc3, 0xc3);
        var blocks = ControlFlow.Split(new(ops, [], true, false), 0, new HashSet<ulong>());
        SparseSwitch.Annotate(blocks);
        var map = Assert.Single(SwitchArms.Read(blocks, []));
        Assert.Equal(new long[] { 3, 4, 8 }, Assert.Single(map.Arms).Cases);
    }

    [Fact]
    public void SliceIncludesSeparateLocalFunction()
    {
        var sample = new BinarySample();
        sample.Tables[5].AddRange(sample.Tables[5].ToArray());
        sample.Set(5, 32, sample.Name("<Read>g__Child|0_0"));
        sample.Set(5, 52, 0x06000002);
        sample.Tables[19][64] = 2;
        sample.Word(48, 2); sample.Pointer(56, 1400);
        sample.Word(1400, BinarySample.Base + 4096); sample.Word(1408, BinarySample.Base + 4112);
        new byte[] { 0x85, 0xc9, 0x74, 1, 0xc3, 0xc3 }.CopyTo(sample.Image, 512);
        sample.Image[528] = 0xc3;
        string result = sample.Read((pe, m) => { var reg = Registrations.Find(pe, m); return Slice.Render(pe, m, reg, new(pe, m, reg), Small.Key); });
        Assert.Contains("block 0x00001005", result);
        Assert.Contains("generated child", result);
        Assert.Contains("Sample.dll!0x06000002", result);
    }

    static void ExportNullThrow(BinarySample sample, int rva)
    {
        BinarySample.Put(sample.Image, 264, 0x2300);
        BinarySample.Put(sample.Image, 268, 64);
        sample.Data(768 + 20, 1, 1, 0x2340, 0x2350, 0x2360);
        sample.Data(832, rva);
        sample.Data(848, 0x2380);
        sample.Data(864, 0);
        System.Text.Encoding.ASCII.GetBytes("il2cpp_codegen_raise_null_reference_exception\0").CopyTo(sample.Image, 1024 + 896);
    }

    [Fact]
    public void SliceAnnotatesNullTrapBranchesAndExcludesUserNullReturn()
    {
        var trapSample = new BinarySample();
        // test rcx, rcx; je +4 (trap); mov eax, [rcx+16]; ret; trap: call +0x20 (RVA 0x102E); int3
        new byte[] { 0x48, 0x85, 0xc9, 0x74, 4, 0x8b, 0x41, 16, 0xc3, 0xe8, 0x20, 0, 0, 0, 0xcc }.CopyTo(trapSample.Image, 512);
        ExportNullThrow(trapSample, 0x102e);
        string trapSlice = trapSample.Read((pe, m) =>
        {
            var reg = Registrations.Find(pe, m);
            var contracts = Slice.Extract(pe, m, reg, new(pe, m, reg), Small.Key);
            Assert.Contains(contracts[0].Predicates, p => p.IsNullTrap);
            return Slice.Render(pe.Base, Small.Key, contracts);
        });
        Assert.Contains("[null-trap]", trapSlice);
        Assert.Contains("block 0x00001009 [null-trap]:", trapSlice);

        // Unidentified cold call without null-throw proof must not be labeled [null-trap].
        var unknownSample = new BinarySample();
        new byte[] { 0x48, 0x85, 0xc9, 0x74, 4, 0x8b, 0x41, 16, 0xc3, 0xe8, 0x20, 0, 0, 0, 0xcc }.CopyTo(unknownSample.Image, 512);
        string unknownSlice = unknownSample.Read((pe, m) =>
        {
            var reg = Registrations.Find(pe, m);
            var contracts = Slice.Extract(pe, m, reg, new(pe, m, reg), Small.Key);
            Assert.DoesNotContain(contracts[0].Predicates, p => p.IsNullTrap);
            return Slice.Render(pe.Base, Small.Key, contracts);
        });
        Assert.DoesNotContain("[null-trap]", unknownSlice);

        var userSample = new BinarySample();
        // test rcx, rcx; je +4 (done); mov eax, [rcx+16]; ret; done: xor eax, eax; ret
        new byte[] { 0x48, 0x85, 0xc9, 0x74, 4, 0x8b, 0x41, 16, 0xc3, 0x31, 0xc0, 0xc3 }.CopyTo(userSample.Image, 512);
        string userSlice = userSample.Read((pe, m) =>
        {
            var reg = Registrations.Find(pe, m);
            var contracts = Slice.Extract(pe, m, reg, new(pe, m, reg), Small.Key);
            Assert.DoesNotContain(contracts[0].Predicates, p => p.IsNullTrap);
            return Slice.Render(pe.Base, Small.Key, contracts);
        });
        Assert.DoesNotContain("[null-trap]", userSlice);
        Assert.Contains("[null-trap]", RepairSession.SystemPrompt);
        Assert.Contains("Preserve what happens on null", RepairSession.SystemPrompt);
    }

    [Fact]
    public void NullTrapBlockRequiresProvenNullThrowAndActiveAbiRegister()
    {
        // Win64: xor ecx, ecx; call rel32; int3
        var win64Ops = Decode(0x31, 0xc9, 0xe8, 0x20, 0, 0, 0, 0xcc);
        var win64Block = ControlFlow.Split(new(win64Ops, [], true, false), 0, new HashSet<ulong>())[0];
        ulong win64Target = win64Ops[1].NearBranchTarget;
        Assert.True(RuntimeGuards.IsNullTrapBlock(win64Block, _ => true, Register.RCX, nullThrow: win64Target));
        Assert.False(RuntimeGuards.IsNullTrapBlock(win64Block, _ => true, Register.RCX, nullThrow: win64Target + 4));
        Assert.False(RuntimeGuards.IsNullTrapBlock(win64Block, _ => true, Register.RDI, nullThrow: win64Target));

        // SysV64: xor edi, edi; call rel32; ud2
        var sysvOps = Decode(0x31, 0xff, 0xe8, 0x20, 0, 0, 0, 0x0f, 0x0b);
        var sysvBlock = ControlFlow.Split(new(sysvOps, [], true, false), 0, new HashSet<ulong>())[0];
        ulong sysvTarget = sysvOps[1].NearBranchTarget;
        Assert.True(RuntimeGuards.IsNullTrapBlock(sysvBlock, _ => true, Register.RDI, nullThrow: sysvTarget));
        Assert.False(RuntimeGuards.IsNullTrapBlock(sysvBlock, _ => true, Register.RDI, nullThrow: sysvTarget + 4));
        Assert.False(RuntimeGuards.IsNullTrapBlock(sysvBlock, _ => true, Register.RCX, nullThrow: sysvTarget));
    }

    [Fact]
    public void NullTrapCapturesOriginAtTestSiteNotOverwrittenRegister()
    {
        var sample = new BinarySample();
        // Instance method with 2 reference parameters (arg0 in RDX, arg1 in R8):
        // test rdx, rdx; mov rdx, r8; je trap; mov eax, 1; ret; trap: call +0x20 (RVA 0x1033); int3
        sample.Set(5, 12, 0); sample.Set(5, 24, 0x86); sample.Set(5, 28, 0x2ffff);
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("first"), 0x08000001, 1));
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("second"), 0x08000002, 1));
        new byte[] { 0x48, 0x85, 0xd2, 0x4c, 0x89, 0xc2, 0x74, 6, 0xb8, 1, 0, 0, 0, 0xc3, 0xe8, 0x20, 0, 0, 0, 0xcc }.CopyTo(sample.Image, 512);
        ExportNullThrow(sample, 0x1033);
        var contract = sample.Root();
        var trap = Assert.Single(contract.NullTraps);
        Assert.Equal("arg0", trap.Origin);
    }

    [Fact]
    public void UnityEqualityBetweenTwoLiveObjectsDoesNotSuppressNullTraps()
    {
        var sample = new BinarySample();
        sample.Set(19, 0, sample.Name("Object"));
        sample.Set(19, 4, sample.Name("UnityEngine"));
        sample.Set(19, 28, 1);
        sample.Tables[19][64] = 2;
        sample.Set(5, 0, sample.Name("Check"));
        sample.Set(5, 12, 0); sample.Set(5, 24, 0x86); sample.Set(5, 28, 0x2ffff);
        sample.Tables[5].AddRange(sample.Tables[5].ToArray());
        sample.Set(5, 32, sample.Name("op_Equality"));
        sample.Set(5, 40, 3); sample.Set(5, 44, 2); sample.Set(5, 52, 0x06000002); sample.Set(5, 56, 0x96); sample.Set(5, 60, 0x2ffff);
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("a"), 0x08000001, 1));
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("b"), 0x08000002, 1));
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("x"), 0x08000003, 1));
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("y"), 0x08000004, 1));
        sample.Word(48, 2); sample.Pointer(56, 1400);
        sample.Word(1400, BinarySample.Base + 4096); sample.Word(1408, BinarySample.Base + 4208);
        sample.Word(176, 4); sample.Pointer(184, 720);
        foreach (var (n, offset) in new[] { 264, 368, 384, 800 }.Index()) sample.Pointer(720 + 8 * n, offset);
        sample.Data(808, 2 << 16); // System.Boolean
        // Check(Object a [rdx], Object b [r8]):
        // mov rcx, rdx; mov rdx, r8; call op_Equality (RVA 0x1070); test al, al; je done;
        // test rcx, rcx; je trap; done: ret; trap: call nullThrow (RVA 0x1090); int3
        List<byte> code = [0x48, 0x89, 0xd1, 0x4c, 0x89, 0xc2, 0xe8];
        code.AddRange(BinarySample.Words(0x1070 - (0x1000 + code.Count + 4)));
        code.AddRange([0x84, 0xc0, 0x74, 5, 0x48, 0x85, 0xc9, 0x74, 1, 0xc3, 0xe8]);
        code.AddRange(BinarySample.Words(0x1090 - (0x1000 + code.Count + 4)));
        code.Add(0xcc);
        code.ToArray().CopyTo(sample.Image, 512);
        sample.Image[512 + 0x70] = 0xc3;
        ExportNullThrow(sample, 0x1090);
        // Because op_Equality compared two live objects (a == b, neither is null), it must NOT suppress the null-trap on arg0 (saved in rcx -> note rcx is volatile across call, so use rdi to preserve arg0 across the call).
        // Let's preserve arg0 in rdi across the call:
        code.Clear();
        code.AddRange([0x48, 0x89, 0xd7, 0x48, 0x89, 0xd1, 0x4c, 0x89, 0xc2, 0xe8]);
        code.AddRange(BinarySample.Words(0x1070 - (0x1000 + code.Count + 4)));
        code.AddRange([0x84, 0xc0, 0x74, 5, 0x48, 0x85, 0xff, 0x74, 1, 0xc3, 0xe8]);
        code.AddRange(BinarySample.Words(0x1090 - (0x1000 + code.Count + 4)));
        code.Add(0xcc);
        code.ToArray().CopyTo(sample.Image, 512);
        var contract = sample.Root();
        Assert.Equal("arg0", Assert.Single(contract.NullTraps).Origin);
    }

    [Fact]
    public void ClobberedAlBetweenUnityNullCheckAndBranchDoesNotSuppressNullTraps()
    {
        var sample = new BinarySample();
        sample.Set(19, 0, sample.Name("Object"));
        sample.Set(19, 4, sample.Name("UnityEngine"));
        sample.Set(19, 28, 1);
        sample.Tables[19][64] = 3;
        sample.Set(5, 0, sample.Name("Check"));
        sample.Set(5, 12, 0); sample.Set(5, 24, 0x86); sample.Set(5, 28, 0x1ffff);
        sample.Tables[5].AddRange(sample.Tables[5].ToArray());
        sample.Tables[5].AddRange(sample.Tables[5].Take(32).ToArray());
        sample.Set(5, 32, sample.Name("op_Equality"));
        sample.Set(5, 40, 3); sample.Set(5, 44, 1); sample.Set(5, 52, 0x06000002); sample.Set(5, 56, 0x96); sample.Set(5, 60, 0x2ffff);
        sample.Set(5, 64, sample.Name("OtherBool"));
        sample.Set(5, 72, 3); sample.Set(5, 76, 3); sample.Set(5, 84, 0x06000003); sample.Set(5, 88, 0x96); sample.Set(5, 92, 0x0ffff);
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("a"), 0x08000001, 1));
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("x"), 0x08000002, 1));
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("y"), 0x08000003, 1));
        sample.Word(48, 3); sample.Pointer(56, 1400);
        sample.Word(1400, BinarySample.Base + 4096); sample.Word(1408, BinarySample.Base + 4208); sample.Word(1416, BinarySample.Base + 4224);
        sample.Word(176, 4); sample.Pointer(184, 720);
        foreach (var (n, offset) in new[] { 264, 368, 384, 800 }.Index()) sample.Pointer(720 + 8 * n, offset);
        sample.Data(808, 2 << 16); // System.Boolean
        // mov rdi, rdx; mov rcx, rdx; xor edx, edx; call op_Equality(arg0, null); call OtherBool(); test al, al; je done;
        // test rdi, rdi; je trap; done: ret; trap: call nullThrow; int3
        List<byte> code = [0x48, 0x89, 0xd7, 0x48, 0x89, 0xd1, 0x31, 0xd2, 0xe8];
        code.AddRange(BinarySample.Words(0x1070 - (0x1000 + code.Count + 4)));
        code.Add(0xe8);
        code.AddRange(BinarySample.Words(0x1080 - (0x1000 + code.Count + 4)));
        code.AddRange([0x84, 0xc0, 0x74, 5, 0x48, 0x85, 0xff, 0x74, 1, 0xc3, 0xe8]);
        code.AddRange(BinarySample.Words(0x1090 - (0x1000 + code.Count + 4)));
        code.Add(0xcc);
        code.ToArray().CopyTo(sample.Image, 512);
        sample.Image[512 + 0x70] = 0xc3;
        sample.Image[512 + 0x80] = 0xc3;
        ExportNullThrow(sample, 0x1090);
        var contract = sample.Root();
        Assert.Equal("arg0", Assert.Single(contract.NullTraps).Origin);
    }
}

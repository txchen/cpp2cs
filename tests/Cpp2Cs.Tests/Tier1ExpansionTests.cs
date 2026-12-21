using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Cpp2Cs.Tests;

public class Tier1ExpansionTests
{
    const string Source = """
        namespace UnityEngine
        {
            public class Object
            {
                public static bool operator ==(Object a, Object b) => false;
                public static bool operator !=(Object a, Object b) => true;
                public static implicit operator bool(Object a) => true;
            }
            public class Component : Object { public T GetComponent<T>() => default; }
            public class MonoBehaviour : Component { }
            public struct Vector2 { public float x, y; }
        }
        public class SampleBase<T> { protected SampleBase() { } protected SampleBase(T value) { } }
        public class Derived : SampleBase<int> { public Derived() { } }
        public class SourceValue { public static implicit operator TargetValue(SourceValue value) => null; }
        public class TargetValue { public static explicit operator TargetValue(SourceValue value) => null; }
        public class Converted
        {
            public static implicit operator Converted(int value) => null;
            public static explicit operator int(Converted value) => 1;
        }
        public class Helper : UnityEngine.Object { public int Count; }
        public enum Choice { First, Second, Third, Last }
        public class Sample : UnityEngine.MonoBehaviour
        {
            public bool Flag, Other;
            public int X, Y;
            public Helper Cached;
            public UnityEngine.Vector2 Point;
            public UnityEngine.Vector2 ReadPoint() => default;
            public void WritePoint(UnityEngine.Vector2 point) { }
            public void Assign(Helper value) { }
            public void Run() { }
            public void Trigger() { }
            public void Set(bool value) { }
            public bool Ready() => false;
            public int Read() => 0;
            public Helper Lookup() => null;
            public static int Pick(int id) => 0;
            public void Select(Choice id) { }
            public int ReadOther(Sample other) => 0;
            public void Send(int x, int y, int z) { }
            public void Scale(float factor) { }
            public void Resize(double factor) { }
            public static Converted Pack(int value) => null;
            public static int Unpack(Converted value) => 0;
        }
        """;
    static readonly CSharpCompilation Compilation = CSharpCompilation.Create("Synthetic", [CSharpSyntaxTree.ParseText(Source)],
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    static IMethodSymbol Method(string name) => Compilation.GetTypeByMetadataName(name switch
    {
        "op_Implicit" or "op_Explicit" => "Converted", "GetComponent" => "UnityEngine.Component", "op_Inequality" => "UnityEngine.Object", _ => "Sample"
    })!.GetMembers(name).OfType<IMethodSymbol>().Single();
    static Instruction[] Decode(string hex) => Decoder.Create(64, Convert.FromHexString(hex), 0x1000).ToArray();
    static BasicBlock[] Split(Instruction[] ops) => ControlFlow.Split(new(ops, [], true, false), ops[0].IP, new HashSet<ulong>());
    static MethodContract Contract(Instruction[] ops, FieldAccess[]? fields = null, CallSite[]? calls = null) =>
        new("Synthetic.dll!0x06000001", "", ops[0].IP, new("Synthetic.dll", "Sample", 0x06000001, 0, null))
        {
            CompleteExtent = true, Fields = fields ?? [], Calls = calls ?? [],
            Blocks = ControlFlow.Split(new(ops, [], true, false), ops[0].IP, new HashSet<ulong>(),
                target => ops.Any(op => op.NearBranchTarget == target && calls?.Any(c => c.Site == op.IP) == true))
        };
    static FieldAccess Field(Instruction op, string name, bool write = false) =>
        new(op.IP, "this", name, name switch { "Flag" or "Other" => "System.Boolean", "Cached" => "Helper", "Point" => "UnityEngine.Vector2", _ => "System.Int32" },
            write ? OpAccess.Write : OpAccess.Read, null) { DeclaringType = "Sample" };
    static CSharpCompilation Compile(string method, string body)
    {
        var tree = Compilation.SyntaxTrees.Single();
        var root = tree.GetRoot();
        var original = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == method);
        var replacement = original.WithExpressionBody(null).WithSemicolonToken(default).WithBody((BlockSyntax)SyntaxFactory.ParseStatement(body));
        var edited = Compilation.ReplaceSyntaxTree(tree, root.ReplaceNode(original, replacement).SyntaxTree);
        Assert.Empty(edited.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return edited;
    }

    static string Check(MethodContract contract, string method, string tier)
    {
        var proof = StructuredBody.Prove(contract, Method(method), Method, Compilation.GetTypeByMetadataName);
        Assert.NotNull(proof);
        Assert.Equal(tier, proof.Value.TierTag);
        Compile(method, proof.Value.Body);
        return proof.Value.Body;
    }

    [Fact]
    public void CheckVolatileReadsOnEveryContinuationPath()
    {
        bool Safe(string hex, string result = "System.Int32") => RuntimeGuards.MetadataContinuation(Split(Decode(hex)), 0x1000, result, new Win64());
        Assert.True(Safe("4889D9E81000000085C0740231C0C3"));
        Assert.True(Safe("85DB740431C0EB0231C0C3"));
        Assert.False(Safe("85DB740289D0C3"));
        Assert.False(Safe("85DB740231C0C3"));
        Assert.False(Safe("B001C3"));
        Assert.False(Safe("740231C0C3"));
        Assert.True(Safe("0F57C0C3", "System.Single"));
        Assert.True(Safe("660F57C0C3", "System.Double"));
        var call = Split(Decode("4889D9E810000000C3"));
        Assert.False(RuntimeGuards.MetadataContinuation(call, 0x1000, "System.Void", new Win64(), _ => [(Register.RCX, 8), (Register.RDX, 8)]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProjectOnlyProvenInitBeforeBindingTheManagedCall(bool valid)
    {
        var (sample, _) = RepairFixture.Create(31, 36);
        ".data\0\0\0"u8.CopyTo(sample.Image.AsSpan(432));
        BinarySample.Put(sample.Image, 468, unchecked((int)0xc0000040));
        sample.Word(1800, 0x40000001);
        byte[] code = [
            0x53, 0x48, 0x83, 0xec, 0x20,
            0x80, 0x3d, .. BinarySample.Words(8192 + 1816 - 0x100c), 0, 0x89, 0xcb, 0x75, 19,
            0x48, 0x8d, 0x0d, .. BinarySample.Words(8192 + 1800 - 0x1017),
            0xe8, .. BinarySample.Words(0x1190 - 0x101c),
            0xc6, 5, .. BinarySample.Words(8192 + 1816 - 0x1023), 1,
            .. Convert.FromHexString("85DB740B89D931D2E810000000EB0231C04883C4205BC3")
        ];
        code.CopyTo(sample.Image, 512);
        byte[] helper = Convert.FromHexString("488B01A8017415D1E825FFFFFF0F488D1500000000488B04C2488901C3");
        BinarySample.Put(helper, 17, 8192 + 336 - (0x1190 + 21));
        if (!valid) helper[^2] = 2;
        helper.CopyTo(sample.Image, 912);
        sample.Read((image, metadata) =>
        {
            var registration = Registrations.Find(image, metadata);
            var contract = Slice.Extract(image, metadata, registration, new RuntimeTypes(image, metadata, registration), Small.Key)[0];
            if (!valid)
            {
                Assert.Contains(contract.Unknowns, u => u.Reason.Contains("metadata initialization"));
                return 0;
            }
            Assert.Equal("runtime metadata init", Assert.Single(contract.Guards).Reason);
            Assert.True(contract.RawBlocks.Length > contract.Blocks.Length);
            Assert.NotNull(Assert.Single(Assert.Single(contract.Calls).Arguments).Value);
            Assert.DoesNotContain(contract.Unknowns, u => u.Reason != "return value");
            return 0;
        });
    }

    [Theory]
    [InlineData("488B7B30", true)]
    [InlineData("488BCB", false)]
    [InlineData("B101", false)]
    public void PreserveInterleavedClassGuardLoads(string middle, bool accepted)
    {
        var ops = Decode("488B0D00010000" + middle + "83B9E4000000007505E800010000C3");
        var blocks = Split(ops);
        var guards = RuntimeGuards.Find(blocks, false, _ => true, _ => new(2, 0, "Sample"), _ => false,
            forwardsToClassInit: a => a == ops[^2].NearBranchTarget);
        if (!accepted) { Assert.Empty(guards); return; }
        Assert.Equal(ops[2].IP, Assert.Single(guards).CompareSite);
        Assert.Equal(ops[..2], RuntimeGuards.Project(blocks, guards, ops[0].IP)[0].Instructions);
    }

    [Theory]
    [InlineData("C6411001", true)]
    [InlineData("F30F104110", true)]
    [InlineData("83791000", true)]
    [InlineData("488D49108B01", true)]
    [InlineData("488D4910", false)]
    [InlineData("31C98B01", false)]
    [InlineData("488B03488901", false)]
    public void RequireFirstLiveAccessToFaultOnNull(string live, bool accepted)
    {
        var ops = Decode("4885C974" + (live.Length / 2 + 1).ToString("X2") + live + "C3E800010000CC");
        var guards = RuntimeGuards.Find(Split(ops), false, _ => true, _ => null, _ => true, nullThrow: ops[^2].NearBranchTarget);
        Assert.Equal(accepted, guards.Length == 1);
    }

    [Fact]
    public void BindOnlyTheProvenWidthOfAnImmediate()
    {
        var frame = new CallFrame();
        var abi = new Win64();
        foreach (var op in Decode("66BA3412")) frame.Step(op, _ => null, null);
        Assert.Equal(0x1234UL, frame.Argument(abi, 1, false, 2)?.Bits);
        Assert.Null(frame.Argument(abi, 1, false, 4));
        foreach (var op in Decode("B201")) frame.Step(op, _ => null, null);
        Assert.Equal(1UL, frame.Argument(abi, 1, false, 1)?.Bits);
        Assert.Null(frame.Argument(abi, 1, false, 2));
    }

    [Fact]
    public void PreserveUnorderedFloatOutcomes()
    {
        var single = Compilation.GetSpecialType(SpecialType.System_Single);
        var flags = new FlagsState(new("x", single, 4), new("y", single, 4), true);
        Assert.Equal("!(x >= y)", BlockEvaluator.DecodeCondition(flags, Mnemonic.Jb));
        Assert.Equal("x > y", BlockEvaluator.DecodeCondition(flags, Mnemonic.Ja));
        Assert.Equal("!(x < y || x > y)", BlockEvaluator.DecodeCondition(flags, Mnemonic.Je));
    }

    [Fact]
    public void RequireABoundReceiverBeforeRemovingACallTrap()
    {
        var ops = Decode("4885DB74094889D9E800010000C3E800020000CC");
        GuardProjection[] Guards(bool bound) => RuntimeGuards.Find(Split(ops), false, _ => true, _ => null, _ => true,
            nullThrow: ops[^2].NearBranchTarget, receiverCall: call => bound && call.IP == ops[3].IP);
        Assert.Empty(Guards(false));
        Assert.Equal("cold null fault", Assert.Single(Guards(true)).Reason);
    }

    [Theory]
    [InlineData("0F29742420", "0F28742420")]
    [InlineData("440F297C2420", "440F287C2420")]
    public void BalanceXmmSpillsAndBindOnlyTheLowByte(string save, string restore)
    {
        var ops = Decode("4883EC38" + save + "B2014531C0E800010000" + restore + "4883C438C3");
        var call = new CallSite(ops[4].IP, ["Set"]) { Arguments = [new(0, "receiver", "Sample", new("receiver", "Sample")),
            new(1, "value", "System.Boolean", new("integer", "1", 1))], Result = new("System.Void", Register.None, false, null) };
        var contract = Contract(ops, calls: [call]);
        Assert.Equal(" { this.@Set(true); }", StraightCalls.Prove(contract, Method("Run"), Method));
        Assert.Null(StraightCalls.Prove(Contract([.. ops[..5], .. ops[6..]], calls: [call]), Method("Run"), Method));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmitDefaultsBeforeAParameterlessBaseConstructor(bool scaffold)
    {
        var sample = new BinarySample();
        int ctor = sample.Name(".ctor");
        sample.Set(19, 0, sample.Name("Parent"));
        sample.Set(19, 28, 1);
        sample.Tables[19].AddRange(BinarySample.Words(sample.Name("Child"), 0, 4, -1, 1, -1, -1, 1,
            0, 1, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0x02000002));
        sample.Set(20, 12, 2);
        sample.Set(5, 0, ctor);
        sample.Set(5, 8, 3);
        sample.Set(5, 24, 0x1886);
        sample.Tables[5].AddRange(BinarySample.Words(ctor, 1, 3, 0, -1, 0x06000002, 0x1886, 65535));
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("Value"), 0, 0x04000001));
        sample.Data(272, (8 << 16) | 6);
        sample.Word(176, 5);
        sample.Pointer(184, 1840);
        foreach (var (i, offset) in new[] { 264, 368, 384, 1904, 1920 }.Index()) sample.Pointer(1840 + 8 * i, offset);
        sample.Data(1904, 0, 0, 1 << 16);
        sample.Data(1920, 1, 0, 0x12 << 16);
        sample.Word(208, 2); sample.Pointer(216, 2300);
        sample.Pointer(2300, 2320); sample.Pointer(2308, 2324);
        sample.Data(2324, 16);
        sample.Word(224, 2); sample.Pointer(232, 2360);
        sample.Pointer(2360, 2376); sample.Pointer(2368, 2392);
        sample.Data(2376, 16, 0, 0, 0); sample.Data(2392, 24, 0, 0, 0);
        sample.Word(48, 2); sample.Pointer(56, 2100);
        sample.Word(2100, BinarySample.Base + 0x1000); sample.Word(2108, BinarySample.Base + 0x1020);
        sample.Image[512] = 0xC3;
        Convert.FromHexString("C7411005000000E9D4FFFFFF").CopyTo(sample.Image, 544);
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference"), "--out", work];
            if (scaffold) Assert.Equal(0, Program.Main(["scaffold", .. args]));
            int exit = Program.Main(["lift", "--tier", "1", .. args]);
            Assert.True(exit is 0 or 2);
            string child = File.ReadAllText(Path.Combine(work, "src", "Sample.dll", "Child.cs"));
            Assert.Contains("@Value = 5;", child);
            Assert.Contains(": base()", child);
            Assert.DoesNotContain("NotImplementedException", child);
            Assert.Equal(exit, Program.Main(["lift", "--tier", "1", .. args]));
            return 0;
        });
    }

    [Fact]
    public void MatchNegativeBarrierOffsetAndPlainStructCopies()
    {
        var ops = Decode("488991800000004883E980E900010000");
        var method = Method("Assign");
        Assert.Equal(" { this.@Cached = @value; }", FieldBarrier.TailSetter(new(ops, [], true, false), ops[0].IP,
            a => a == ops[^1].NearBranchTarget, method, (type, offset) => offset == 128 ? type.GetMembers("Cached").OfType<IFieldSymbol>().Single() : null));
        var get = Decode("488B4110C3");
        Assert.Equal(" { return this.@Point; }", FieldBody.Prove(Contract(get, [Field(get[0], "Point")]), Method("ReadPoint")));
        var set = Decode("48895110C3");
        Assert.Equal(" { this.@Point = @point; }", FieldBody.Prove(Contract(set, [Field(set[0], "Point", true)]), Method("WritePoint")));
    }

    [Fact]
    public void FormGuardChainAndRejectCyclesOrCrossArmJumps()
    {
        var ops = Decode("80791000740D807911007407C7411405000000C3");
        var c = Contract(ops, [Field(ops[0], "Flag"), Field(ops[2], "Other"), Field(ops[4], "X", true)]);
        Assert.True(StructuredCfg.Build(c) is [BlockRegion, EarlyReturnRegion { Continuation: [BlockRegion, EarlyReturnRegion] }, ReturnRegion]);
        Assert.Contains("return;", Check(c, "Run", "T1a"));
        Assert.Null(StructuredCfg.Build(Contract(Decode("85C975FCC3"))));
        Assert.Null(StructuredCfg.Build(Contract(Decode("85C9740485D27402C3C3C3"))));
    }

    [Fact]
    public void PreserveRawNullChecksAndUnityOperatorIdentity()
    {
        var raw = Decode("48837910007407C7411401000000C3");
        Assert.Contains("(object)", Check(Contract(raw, [Field(raw[0], "Cached"), Field(raw[2], "X", true)]), "Run", "T1a"));
        var ops = Decode("4883EC28488B491031D24531C0E80001000034014883C428C3");
        var site = new CallSite(ops[4].IP, ["op_Inequality"]) { Arguments = [new(0, "a", "UnityEngine.Object", null), new(1, "b", "UnityEngine.Object", null)],
            Result = new("System.Boolean", Register.RAX, false, null) };
        string? body = StraightCalls.Prove(Contract(ops, [Field(ops[1], "Cached")], [site]), Method("Ready"), Method);
        Assert.Contains(" != null", body);
        Assert.Contains("return !(", body);
    }

    [Fact]
    public void PreserveShortCircuitAndMergeTypedReturns()
    {
        var ops = Decode("8079100075050FB64111C3B001C3");
        Assert.Contains("return true;", Check(Contract(ops, [Field(ops[0], "Flag"), Field(ops[2], "Other")]), "Ready", "T1b"));
        ops = Decode("8079100074058B4114EB038B4118C3");
        var ternary = Contract(ops, [Field(ops[0], "Flag"), Field(ops[2], "X"), Field(ops[4], "Y")]);
        Assert.Contains("return _phi", Check(ternary, "Read", "T1b"));
    }

    [Fact]
    public void JoinBothArmsBeforeTheCommonWrite()
    {
        var ops = Decode("807910007409C7411401000000EB07C7411402000000C7411803000000C3");
        var c = Contract(ops, [Field(ops[0], "Flag"), Field(ops[2], "X", true), Field(ops[4], "X", true), Field(ops[5], "Y", true)]);
        Assert.True(StructuredCfg.Build(c) is [BlockRegion, IfElseRegion, ReturnRegion]);
        Assert.Contains("else", Check(c, "Run", "T1c"));
    }

    [Fact]
    public void ResolveClosedCacheCallAndMarkTheSameField()
    {
        var ops = Decode("534883EC204889CB488379100075154831D2E80001000048894310488D4B10E800010000488B43104883C4205BC3");
        var call = new CallSite(ops[6].IP, ["GetComponent"]) { Arguments = [new(0, "receiver", "Sample", new("receiver", "Sample"))],
            GenericArguments = ["Helper"], Result = new("Helper", Register.RAX, false, null) };
        var mark = new CallSite(ops[9].IP, []) { IsRuntimeHelper = true, RuntimeHelper = "helper il2cpp_gc_wbarrier_mark(this.Cached)" };
        var c = Contract(ops, [Field(ops[3], "Cached"), Field(ops[7], "Cached", true), Field(ops[10], "Cached")], [call, mark]);
        Assert.Contains("@GetComponent<global::Helper>()", Check(c, "Lookup", "T1d"));
        Assert.Null(StructuredBody.Prove(c with { Calls = [call, mark with { RuntimeHelper = "helper il2cpp_gc_wbarrier_mark(this.Other)" }] },
            Method("Lookup"), Method, Compilation.GetTypeByMetadataName));
    }

    [Fact]
    public void RecoverACacheAfterTheInternalResolver()
    {
        var projected = MetadataGuardProjectionTests.GuardedCache();
        Assert.Equal("runtime metadata init", Assert.Single(projected.Guards).Reason);
        var ops = projected.Blocks.SelectMany(b => b.Instructions).ToArray();
        var call = new CallSite(ops[7].IP, ["GetComponent"]) { Arguments = [new(0, "receiver", "Sample", new("receiver", "Sample"))],
            GenericArguments = ["Helper"], Result = new("Helper", Register.RAX, false, null) };
        var mark = new CallSite(ops[10].IP, []) { IsRuntimeHelper = true, RuntimeHelper = "helper il2cpp_gc_wbarrier_mark(this.Cached)" };
        var contract = Contract(ops, [Field(ops[3], "Cached"), Field(ops[8], "Cached", true), Field(ops[11], "Cached")], [call, mark])
            with { Blocks = projected.Blocks };
        Assert.Contains("@GetComponent<global::Helper>()", Check(contract, "Lookup", "T1d"));
    }

    [Fact]
    public void KeepTheGuardedCallAndTheFollowingCallSeparate()
    {
        var ops = Decode("534883EC204889CB80791000740731D2E8000100004889D931D2E8000100004883C4205BC3");
        CallSite Call(Instruction op) => new(op.IP, ["Trigger"])
        {
            Arguments = [new(0, "receiver", "Sample", new("receiver", "Sample", Origin: "this"))],
            Result = new("System.Void", Register.None, false, null)
        };
        var c = Contract(ops, [Field(ops[3], "Flag")], [Call(ops[6]), Call(ops[9])]);
        Assert.True(StructuredCfg.Build(c) is [BlockRegion, IfThenRegion, ReturnRegion]);
        Assert.Contains("this.@Trigger(); } this.@Trigger();", Check(c, "Run", "T1c"));
    }

    [Theory]
    [InlineData("4C8D0500000000418B1480")]
    [InlineData("4C8D05000000004898418B1480")]
    [InlineData("4C63C84C8D0500000000438B1488")]
    public void GroupEnumCasesAndKeepTheirFieldWrites(string dispatch)
    {
        var ops = Decode("89D083F80377" + (dispatch.Length / 2 + 5).ToString("X2") + dispatch + "4C01C2FFE2" +
            "C7411400000000C3C7411401000000C3C7411802000000C3C7411803000000C3C7411404000000C3");
        var arms = ops[^10..];
        var table = new TableDispatch(ops[^11].IP, [arms[2].IP, arms[4].IP, arms[6].IP, arms[8].IP], 0, arms[0].IP);
        var blocks = ControlFlow.Split(new(ops, [], true, false) { Tables = [table] }, ops[0].IP, new HashSet<ulong>());
        var c = Contract(ops, [Field(arms[0], "X", true), Field(arms[2], "X", true), Field(arms[4], "Y", true),
            Field(arms[6], "Y", true), Field(arms[8], "X", true)]) with { Blocks = blocks, Switches = SwitchArms.Read(blocks, [table]) };
        Assert.True(StructuredCfg.Build(c) is [BlockRegion, SwitchRegion { Arms.Length: 5 }]);
        string proof = Check(c, "Select", "T1e");
        Assert.Contains("case (global::Choice)2:", proof);
        Assert.Contains("this.@Y = 3;", proof);
    }

    [Fact]
    public void DischargeBothPolaritiesOfASharedTrapBeforeReturning()
    {
        MethodContract WithLoad(string load)
        {
            var ops = Decode("8079100074094885D27409" + load + "C34885D27506E800010000CC8B4218C3");
            var raise = new CallSite(ops[8].IP, []) { IsRuntimeHelper = true, RuntimeHelper = "helper il2cpp_raise_null_reference_exception" };
            return Contract(ops, [Field(ops[0], "Flag"), Field(ops[4], "X"), Field(ops[10], "Y")], [raise]) with
            {
                Unknowns = [new(ops[9].IP, "identify the cold fault")]
            };
        }
        var contract = WithLoad("8B4214");
        Assert.Contains("@other.@X", Check(contract, "ReadOther", "T1b"));
        Assert.Null(StructuredBody.Prove(WithLoad("8B4114"), Method("ReadOther"), Method, Compilation.GetTypeByMetadataName));
        Assert.Null(StructuredBody.Prove(contract with { Unknowns = [new(contract.Entry, "identify the cold fault")] },
            Method("ReadOther"), Method, Compilation.GetTypeByMetadataName));
    }

    [Fact]
    public void CompileSharedFieldReturnsInNestedScopes()
    {
        var ops = Decode("80791000740D80791100740BC74118010000008B4114C331C0C3");
        var c = Contract(ops, [Field(ops[0], "Flag"), Field(ops[2], "Other"), Field(ops[4], "Y", true), Field(ops[5], "X")]);
        Assert.Equal(2, Check(c, "Read", "T1a").Split("this.@X").Length - 1);
    }

    [Theory]
    [InlineData("C3", "Run")]
    [InlineData("31C0C3", "Read")]
    public void RepeatOnlyAPureReturnForEarlyExits(string epilogue, string owner)
    {
        var ops = Decode("80791000741480791100740E4883EC28E8000100004883C428C3" + epilogue);
        var call = new CallSite(ops[5].IP, ["Read"]) { Arguments = [new(0, "receiver", "Sample", null)],
            Result = new("System.Int32", Register.RAX, false, null) };
        var c = Contract(ops, [Field(ops[0], "Flag"), Field(ops[2], "Other")], [call]);
        Assert.Contains("this.@Read()", Check(c, owner, "T1a"));
    }

    [Theory]
    [InlineData("F3", "Scale", "System.Single", 4)]
    [InlineData("F2", "Resize", "System.Double", 8)]
    public void MergeScalarArgumentsBeforeACall(string prefix, string name, string type, int width)
    {
        string load = prefix + "0F100D00010000";
        var ops = Decode("4883EC2880791000740A" + load + "EB08" + load + "E8000100004883C428C3");
        var call = new CallSite(ops[6].IP, [name]) { Arguments = [new(0, "receiver", "Sample", null), new(1, "factor", type, null)],
            Result = new("System.Void", Register.None, false, null) };
        var contract = Contract(ops, [Field(ops[1], "Flag")], [call]) with
        {
            Literals = [new(ops[3].IP, width, 0, width == 4 ? "0f" : "0d"), new(ops[5].IP, width, 0, width == 4 ? "1f" : "1d")]
        };
        Assert.Contains("@" + name + "(_phi", Check(contract, "Run", "T1c"));
    }

    [Theory]
    [InlineData("4883EC28", "00", "4883C428", true)]
    [InlineData("4883EC28", "01", "4883C428", false)]
    [InlineData("4883EC20", "00", "4883C420", false)]
    [InlineData("534883EC20", "00", "4883C4205B", false)]
    [InlineData("4883EC380F29742420", "00", "0F287424204883C438", false)]
    public void AcceptOnlyAFreeStackSlotForTheHiddenMethod(string setup, string value, string restore, bool accepted)
    {
        var ops = Decode(setup + "31D24531C04531C948C7442420" + value + "000000E800010000" + restore + "C3");
        var call = new CallSite(ops.Single(o => o.FlowControl == FlowControl.Call).IP, ["Send"])
        {
            Arguments = [new(0, "receiver", "Sample", null), new(1, "x", "System.Int32", null),
                new(2, "y", "System.Int32", null), new(3, "z", "System.Int32", null)],
            Result = new("System.Void", Register.None, false, null)
        };
        Assert.Equal(accepted ? " { this.@Send(0, 0, 0); }" : null, StraightCalls.Prove(Contract(ops, calls: [call]), Method("Run"), Method));
    }

    [Fact]
    public void DiscardATailResultOnlyForAVoidOwner()
    {
        var ops = Decode("807910007405E900010000C3");
        var call = new CallSite(ops[2].IP, ["Read"]) { Arguments = [new(0, "receiver", "Sample", null)],
            Result = new("System.Int32", Register.RAX, false, null) };
        var contract = Contract(ops, [Field(ops[0], "Flag")], [call]);
        Assert.Contains("this.@Read(); return;", Check(contract, "Run", "T1a"));
    }

    [Fact]
    public void RejectCompetingConversionsOnSourceAndTarget()
    {
        var source = Compilation.GetTypeByMetadataName("SourceValue")!;
        var conversion = source.GetMembers("op_Implicit").OfType<IMethodSymbol>().Single();
        Assert.Null(StraightCalls.FormatInvocation("", conversion, ["value"], source, false));
    }

    [Theory]
    [InlineData("Pack", "op_Implicit")]
    [InlineData("Unpack", "op_Explicit")]
    [InlineData("Unpack", "op_Explicit", true)]
    public void BindTheDeclaredConversion(string owner, string name, bool passNull = false)
    {
        var ops = Decode(passNull ? "31C9E900010000" : "E900010000");
        var target = Method(name);
        var call = new CallSite(ops[^1].IP, [name])
        {
            Arguments = [new(0, "value", DeclarationJoin.NativeName(target.Parameters[0].Type), null)],
            Result = new(DeclarationJoin.NativeName(target.ReturnType), Register.RAX, false, null)
        };
        var body = StraightCalls.Prove(Contract(ops, calls: [call]), Method(owner), Method);
        Assert.NotNull(body);
        var edited = Compile(owner, body);
        var syntax = edited.SyntaxTrees.Single();
        var cast = syntax.GetRoot().DescendantNodes().OfType<CastExpressionSyntax>().First();
        Assert.Equal(name, edited.GetSemanticModel(syntax).GetSymbolInfo(cast).Symbol?.Name);
    }

    [Theory]
    [InlineData(3, "488B15", "Synthetic.dll!SampleBase`1<System.Int32>::.ctor()->System.Void", true)]
    [InlineData(6, "488B15", "Synthetic.dll!SampleBase`1<System.Int32>::.ctor()->System.Void", true)]
    [InlineData(6, "4C8B05", "Synthetic.dll!SampleBase`1<System.Int32>::.ctor(System.Int32)->System.Void", true)]
    [InlineData(6, "4C8B05", "Synthetic.dll!SampleBase`1<System.Int32>::.ctor(System.Byte)->System.Void", false)]
    [InlineData(6, "488B1D", "Synthetic.dll!SampleBase`1<System.Int32>::.ctor()->System.Void", false)]
    [InlineData(6, "488B15", "Synthetic.dll!SampleBase`1<System.Byte>::.ctor()->System.Void", false)]
    public void ResolveOnlyTheConstructedBaseConstructor(int kind, string load, string signature, bool accepted)
    {
        bool parameter = load == "4C8B05";
        var ops = Decode((parameter ? "BA07000000" : "") + load + "00010000E900010000");
        BoundArgument receiver = new(0, "receiver", "Derived", new("receiver", "Derived", Origin: "this"));
        var call = new CallSite(ops[^1].IP, [signature])
        {
            Arguments = parameter ? [receiver, new(1, "value", "System.Int32", new("integer", "7", 7))] : [receiver]
        };
        var contract = Contract(ops, calls: [call]) with { Usages = [new(ops[^2].IP, new(kind, 0, signature))] };
        var ctor = Compilation.GetTypeByMetadataName("Derived")!.InstanceConstructors.Single();
        new BinarySample().Read((pe, metadata) =>
        {
            var runtime = new RuntimeTypes(pe, metadata, Registrations.Find(pe, metadata));
            var result = ConstructorBody.Prove(contract, ctor, metadata, runtime);
            Assert.Equal(!accepted ? null : parameter ? " : base(7)" : " : base()", result?.Initializer);
            return 0;
        });
    }

    [Fact]
    public void CarryTheBoundedCdqeThroughNativeExtraction()
    {
        var (sample, _) = RepairFixture.Create(31, 36, table: true);
        Array.Copy(sample.Image, 526, sample.Image, 528, 12);
        Convert.FromHexString("4898").CopyTo(sample.Image, 526);
        sample.Read((image, metadata) =>
        {
            var registration = Registrations.Find(image, metadata);
            var contract = Slice.Extract(image, metadata, registration, new(image, metadata, registration), Small.Key)[0];
            Assert.Contains("switch", Check(contract, "Pick", "T1e"));
            return 0;
        });
    }

    [Fact]
    public void LowerASequenceOfEnumComparisons()
    {
        var ops = Decode("83FA00740B83FA01740E83FA027411C3C7411401000000C3C7411402000000C3C7411403000000C3");
        var c = Contract(ops, [Field(ops[7], "X", true), Field(ops[9], "X", true), Field(ops[11], "X", true)]);
        Assert.Contains("(global::Choice)2", Check(c, "Select", "T1e"));
    }

    [Fact]
    public void PreserveTheNormalizedBitmaskIndex()
    {
        var ops = Decode("8D41FF A9FAFFFFFF 7506 B801000000C3 31C0C3".Replace(" ", ""));
        var blocks = Split(ops);
        SparseSwitch.Annotate(blocks);
        var c = Contract(ops) with { Blocks = blocks, Switches = SwitchArms.Read(blocks, []) };
        var body = Check(c, "Pick", "T1e");
        Assert.Contains("switch (unchecked(@id + -1))", body);
        Assert.Contains("case 5:", body);
        Assert.DoesNotContain("case 6:", body);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IsolateACompilerErrorFromValidSiblings(bool fillStubs)
    {
        var (sample, _) = RepairFixture.Create(31, 36);
        sample.Set(10, 0, sample.Name("_phi0"));
        Convert.FromHexString("9085C97407B801000000EB05B802000000C3").CopyTo(sample.Image, 512);
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference"), "--out", work];
            if (fillStubs) Assert.Equal(0, Program.Main(["scaffold", .. args]));
            Assert.Equal(2, Program.Main(fillStubs ? ["lift", "--tier", "1", "--fill-stubs", .. args] : ["lift", "--tier", "1", .. args]));
            Assert.Equal(2, Program.Main(["verify", .. args]));
            string path = Directory.GetFiles(Path.Combine(work, "src", "Sample.dll"), "*.cs").Single();
            var methods = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();
            Assert.Equal("Read0", Assert.Single(methods, m => m.ToString().Contains("NotImplementedException")).Identifier.ValueText);
            Assert.Contains("if (", methods.Single(m => m.Identifier.ValueText == "Read1").ToString());
            Assert.Contains("return 2;", methods.Single(m => m.Identifier.ValueText == "Read2").ToString());
            return 0;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiftAndVerifyOfflineWithoutOpeningAProvider(bool table)
    {
        var (sample, _) = RepairFixture.Create(31, 36, table: table);
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference"), "--out", work];
            int Run(params string[] command) => Program.Execute([.. command, .. args], _ => throw new InvalidOperationException());
            Assert.Equal(0, Run("lift", "--tier", "1"));
            var path = Directory.GetFiles(Path.Combine(work, "src", "Sample.dll"), "*.cs").Single();
            string text = File.ReadAllText(path);
            string provenance = $"// cpp2cs: Sample.dll!0x02000002 | method=lift-t1 | tool={SourceHeader.ToolVersion}";
            Assert.Equal(provenance, File.ReadLines(path).First());
            Assert.Contains(table ? "switch" : "if (", text);
            Assert.Equal(0, Run("verify"));
            var root = CSharpSyntaxTree.ParseText(text).GetRoot();
            var first = root.DescendantNodes().OfType<MethodDeclarationSyntax>().First();
            string stub = "{ throw new global::System.NotImplementedException(); }";
            var type = root.DescendantNodes().OfType<ClassDeclarationSyntax>().Single();
            string header = type.Modifiers + " partial class " + type.Identifier.Text;
            string primary = "// keep\n" + text.Replace(type.Modifiers + " class " + type.Identifier.Text, header, StringComparison.Ordinal)
                .Replace(first.ToString(), "", StringComparison.Ordinal);
            string part = Path.Combine(Path.GetDirectoryName(path)!, "Part.cs");
            File.WriteAllText(path, primary);
            File.WriteAllText(part, header + " { // note\n#region Methods\n public static int @Read0(int @value) " + stub + "\n#endregion\n}");
            Assert.Equal(0, Run("lift", "--tier", "1", "--fill-stubs"));
            Assert.Equal(primary, File.ReadAllText(path));
            Assert.Equal(provenance, File.ReadLines(part).First());
            Assert.Contains("#region Methods", File.ReadAllText(part));
            Assert.Contains("#endregion", File.ReadAllText(part));
            Assert.Contains("// note", File.ReadAllText(part));
            Assert.DoesNotContain("NotImplementedException", File.ReadAllText(part));
            return 0;
        });
    }
}

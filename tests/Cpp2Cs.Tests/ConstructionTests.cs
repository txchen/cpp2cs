using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class GateParityTests
{
    static BinarySample ScheduledClassCheck(string operation)
    {
        const string prefix = "534883EC204889C8488B0DF11400004889C3F6813301000002";
        const string direct = "740E83B9E0000000007505E85701000031C9E8D0000000";
        const string storage = "741583B9E000000000750CE857010000488B0DD0140000488B4140";
        var sample = Native("Run", prefix + (operation == "call" ? direct : storage + operation) + "4883C4205BC3");
        sample.Set(19, 80, 8);
        sample.Word(1280, 0x20000003);
        AddCall(sample, "Update", 3);
        sample.Set(5, 56, 0x96);
        SliceIdiomTests.WriteExports(sample, ("il2cpp_runtime_class_init", 0x1180), ("il2cpp_class_get_static_field_data", 0x1140));
        sample.Image[896] = 0xc3;
        Convert.FromHexString("488B4140C3").CopyTo(sample.Image, 832);
        if (operation != "call")
        {
            sample.Set(19, 68, 1);
            sample.Tables[11].AddRange(BinarySample.Words(sample.Name("Count"), 5, 0x04000001));
            sample.Pointer(280, 2300);
            sample.Data(2300, 0);
            sample.Data(1936, 0, 0, 8 << 16 | 0x10);
            if (operation == "8B00") sample.Set(5, 8, 5);
        }
        return sample;
    }

    [Theory]
    [InlineData("call", "void", "@Update()")]
    [InlineData("8B00", "int", "@Count")]
    [InlineData("C70005000000", "void", "@Count = 5")]
    public void KeepScheduledMoveBeforeStrictClassUse(string operation, string result, string expected)
    {
        var native = ScheduledClassCheck(operation).Root();
        Assert.Equal("runtime class init", Assert.Single(native.Guards).Reason);
        byte[] Compile(string body) => Emit("Sample", "public class Sample { static Sample() {} public static int Count; " +
            "public static void Update() {} public " + result + " Run() " + body + " }");
        var owner = Type(Compile("{ throw null; }"));
        IMethodSymbol Method(string name) => owner.GetMembers(name).OfType<IMethodSymbol>().Single();
        var body = StraightCalls.Prove(native, Method("Run"), _ => Method("Update"), _ => owner, true, 64,
            (_, offset) => offset == 0 ? owner.GetMembers("Count").OfType<IFieldSymbol>().Single() : null);
        Assert.NotNull(body);
        Assert.Contains(expected, body);
        Assert.Empty(Compare(native, Compile(body), "Run"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreventClassInitReadReordering(bool loadInGuard)
    {
        if (loadInGuard)
        {
            var invalid = ScheduledClassCheck("call");
            Convert.FromHexString("488B18").CopyTo(invalid.Image, 527);
            Assert.Empty(invalid.Root().Guards);
            return;
        }

        var sample = ScheduledClassCheck("8918");
        Convert.FromHexString("8B4110").CopyTo(sample.Image, 517);
        sample.Word(176, 7);
        sample.Pointer(1888, 1952);
        sample.Data(1952, 0, 0, 8 << 16);
        sample.Set(19, 68, 2);
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("Value"), 6, 0x04000002));
        sample.Data(2304, 16);
        var native = sample.Root();
        Assert.Equal("runtime class init", Assert.Single(native.Guards).Reason);
        byte[] Compile(string body) => Emit("Sample", "public class Sample { static Sample() {} public static int Count; public int Value; public void Run() " + body + " }");
        var owner = Type(Compile("{}"));
        var proof = StraightCalls.Prove(native, owner.GetMembers("Run").OfType<IMethodSymbol>().Single(), _ => null, _ => owner,
            true, 64, (_, _) => owner.GetMembers("Count").OfType<IFieldSymbol>().Single());
        Assert.NotNull(proof);
        Assert.Matches(@"var (_read\w+) = this\.@Value; global::Sample\.@Count = \1;", proof);
        Assert.Empty(Compare(native, Compile(proof), "Run"));
    }

    [Fact]
    public void RejectRelaxedInitializationAndUnrelatedOrClobberedTargets()
    {
        var beforeFieldInit = ScheduledClassCheck("call");
        beforeFieldInit.Set(19, 28, 0x100001);
        Assert.Empty(beforeFieldInit.Root().Guards);
        var instance = ScheduledClassCheck("call");
        instance.Set(5, 56, 0x86);
        Assert.Empty(instance.Root().Guards);
        var wrong = ScheduledClassCheck("call");
        wrong.Word(1280, 0x20000005);
        Assert.Empty(wrong.Root().Guards);
        var clobber = ScheduledClassCheck("call");
        clobber.Image[529] = 0xc1;
        Assert.Empty(clobber.Root().Guards);
        var effect = ScheduledClassCheck("call");
        Convert.FromHexString("8918").CopyTo(effect.Image, 553);
        Assert.Empty(effect.Root().Guards);
        var reload = ScheduledClassCheck("8B00");
        reload.Image[556] += 8;
        Assert.Empty(reload.Root().Guards);
    }

    const string CreatePrefix = "48895C2408574883EC204889CF488B0D00010000E800010000";
    const string CreateArgs = "4531C0BA040000004889C14889C3";
    const string Restore = "488B5C24304883C4205F";
    const string ItemSource = "public class Item { public Item(int n) {} public void Run() {} }";
    static byte[] Factory(string body) => Emit("Sample", ItemSource + "public class Sample { public Item Current; public Item Make() " + body + " }");

    static MethodContract Creation(string use, string setup = CreateArgs)
    {
        var ops = Decoder.Create(64, Convert.FromHexString(CreatePrefix + setup + "E800020000" + use + "4889D8" + Restore + "C3"), 128).ToArray();
        var calls = ops.Where(i => i.FlowControl == FlowControl.Call).ToArray();
        string origin = $"new:{calls[0].IP:X}";
        var receiver = new BoundArgument(0, "receiver", "Item", new("receiver", "Item", Origin: origin)) { IsImplicit = true };
        List<CallSite> sites = [new(calls[0].IP, []) { IsRuntimeHelper = true, RuntimeHelper = "helper il2cpp_object_new(Item)" },
            new(calls[1].IP, ["Sample.dll!Item::.ctor(System.Int32)->System.Void"])
            {
                Arguments = [receiver, new(1, "n", "System.Int32", new("integer", "4", 4))], Result = new("System.Void", Register.None, false, null)
            }];
        if (calls.Length == 3) sites.Add(new(calls[2].IP, ["Sample.dll!Item::Run()->System.Void"])
            { Arguments = [receiver], Result = new("System.Void", Register.None, false, null) });
        return Body() with
        {
            Signature = "Sample.dll!Sample::Make()->Item", Blocks = [new(128, ops, [])], Calls = [.. sites],
            Usages = [new(ops[4].IP, new(1, 0, "Item"))],
            Fields = use == "48895F10" ? [new(ops[^6].IP, "this", "Current", "Item", OpAccess.Write, origin) { DeclaringType = "Sample" }] : []
        };
    }

    static string? Make(MethodContract contract, bool plain = true)
    {
        var owner = Type(Factory("=> null;"));
        var item = owner.ContainingAssembly.GetTypeByMetadataName("Item")!;
        return StraightCalls.Prove(contract, owner.GetMembers("Make").OfType<IMethodSymbol>().Single(),
            _ => item.GetMembers("Run").OfType<IMethodSymbol>().Single(), owner.ContainingAssembly.GetTypeByMetadataName, plainStores: plain);
    }

    [Theory]
    [InlineData("", "return _created")]
    [InlineData("48895F10", "this.@Current = _created")]
    [InlineData("4889D931D2E800030000", ".@Run();")]
    public void KeepOneConstructedObjectThroughStoreCallAndReturn(string use, string expected)
    {
        var native = Creation(use);
        var body = Make(native);
        Assert.NotNull(body);
        Assert.Contains(expected, body);
        Assert.Single(body.Split("new global::Item(4)").Skip(1));
        Assert.Empty(Compare(native, Factory(body), "Make"));
    }

    [Fact]
    public void AllocateOnlyOnTheTakenPath()
    {
        var native = Creation("");
        var create = native.Blocks.Single().Instructions;
        byte length = checked((byte)(create[^1].NextIP - native.Entry));
        var branch = Decoder.Create(64, new byte[] { 0x84, 0xd2, 0x74, length }, native.Entry - 4);
        var other = Decoder.Create(64, Convert.FromHexString("31C0C3"), create[^1].NextIP);
        Instruction[] ops = [.. branch, .. create, .. other];
        native = native with
        {
            Signature = "Sample.dll!Sample::Make(System.Boolean)->Item", Entry = ops[0].IP,
            Blocks = ControlFlow.Split(new(ops, [], true, false), ops[0].IP, new HashSet<ulong>())
        };
        byte[] Compile(string body) => Emit("Sample", ItemSource + "public class Sample { public Item Make(bool enabled) " + body + " }");
        var owner = Type(Compile("=> null;"));
        var proof = StructuredBody.Prove(native, owner.GetMembers("Make").OfType<IMethodSymbol>().Single(),
            _ => null, owner.ContainingAssembly.GetTypeByMetadataName);
        Assert.NotNull(proof);
        var body = proof.Value.Body;
        Assert.Contains("if (", body);
        Assert.True(body.IndexOf("new global::Item(4)", StringComparison.Ordinal) > body.IndexOf("if (", StringComparison.Ordinal));
        Assert.Empty(Compare(native, Compile(body), "Make"));
    }

    [Fact]
    public void KeepClosedConstructionAndConstantInFieldOrderBeforeBase()
    {
        const string types = "public class Parent {} public class Box<T> {} ";
        const string sample = "public class Sample : Parent { public readonly Box<int> First; public int Second; public Sample() {} }";
        var owner = Type(Emit("Sample", types + sample));
        var method = owner.InstanceConstructors.Single();
        const string closedType = "Box`1<System.Int32>";
        const string signature = "Sample.dll!" + closedType + "::.ctor()->System.Void";
        var ops = Decoder.Create(64, Convert.FromHexString(CreatePrefix +
            "488B15000100004889C14889C3E80002000048895F10C747180500000031D24889F9" + Restore + "E900030000"), 128).ToArray();
        string origin = $"new:{ops[5].IP:X}";
        var native = Body() with
        {
            Signature = "Sample.dll!Sample::.ctor()->System.Void",
            Blocks = [new(128, ops, [new("tail call", ops[^1].NearBranchTarget, [])])],
            Usages = [new(ops[4].IP, new(1, 0, closedType)), new(ops[6].IP, new(6, 0, signature + " [0x06000002]"))],
            Calls = [
                new(ops[5].IP, []) { IsRuntimeHelper = true, RuntimeHelper = "helper il2cpp_object_new(" + closedType + ")" },
                new(ops[9].IP, [signature]) { Result = new("System.Void", Register.None, false, null),
                    Arguments = [new(0, "receiver", "Box`1", new("receiver", closedType, Origin: origin)) { IsImplicit = true }] },
                new(ops[^1].IP, ["Sample.dll!Parent::.ctor()->System.Void"]) { Result = new("System.Void", Register.None, false, null),
                    Arguments = [new(0, "receiver", "Parent", new("receiver", "Sample", Origin: "this")) { IsImplicit = true }] }
            ],
            Fields = [new(ops[10].IP, "this", "First", closedType, OpAccess.Write, origin) { DeclaringType = "Sample" },
                      new(ops[11].IP, "this", "Second", "System.Int32", OpAccess.Write, "5") { DeclaringType = "Sample" }]
        };
        Dictionary<int, string> defaults = [];
        ConstructorBody? Prove(MethodContract contract, bool plain = true) => new BinarySample().Read((pe, metadata) =>
            ConstructorBody.Prove(contract, method, metadata, new(pe, metadata, Registrations.Find(pe, metadata)), defaults, plainStores: plain));
        Assert.Null(Prove(native, false));
        Assert.Null(Prove(native with { Usages = [native.Usages[0]] }));
        Assert.Null(Prove(native with { Usages = [native.Usages[0], new(ops[6].IP, new(6, 0, "Sample.dll!Parent::.ctor()->System.Void [0x06000001]"))] }));
        Assert.Null(Prove(native with { Fields = [native.Fields[0], native.Fields[1] with { Value = origin }] }));
        Assert.Null(Prove(native with { Fields = [native.Fields[0] with { Value = "new:1" }, native.Fields[1]] }));
        var reversed = Type(Emit("Sample", types + "public class Sample : Parent { public int Second; public Box<int> First; }"));
        Assert.Null(new BinarySample().Read((pe, metadata) => ConstructorBody.Prove(native, reversed.InstanceConstructors.Single(),
            metadata, new(pe, metadata, Registrations.Find(pe, metadata)), defaults, plainStores: true)));
        Assert.Empty(defaults);
        var proof = Prove(native);
        Assert.NotNull(proof);
        defaults.Add(method.MetadataToken, proof.Initializer);
        var source = Declarations.Source(owner, new Dictionary<int, string> { [method.MetadataToken] = proof.Body }, defaults).ToString();
        Assert.Contains("new global::Box<int>()", source);
        Assert.Contains("base()", source);
        Assert.Empty(Compare(native, Emit("Sample", types + source), ".ctor"));
        Assert.DoesNotContain("new global::Box", Declarations.Source(owner, initializers: defaults).ToString());
    }

    [Fact]
    public void RevertOnlyConstructorWithInvalidFieldInitializer()
    {
        var sample = Native(".ctor", "48895C2408574883EC204889CF488B0DEC140000E86701000031D24889C14889C3" +
            "E8DA00000048895F1031D24889F9" + Restore + "E982000000");
        AddCall(sample, "Keep", 3);
        sample.Set(19, 16, 6);
        sample.Set(19, 68, 1);
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("Value"), 7, 0x04000001));
        sample.Set(20, 12, 3);
        sample.Word(176, 8);
        sample.Word(208, 3);
        sample.Pointer(216, 2200);
        sample.Pointer(2200, 2300);
        sample.Data(2300, 16);
        sample.Word(224, 3);
        sample.Pointer(232, 2240);
        sample.Pointer(2240, 304);
        sample.Word(48, 4);
        sample.Word(2108, BinarySample.Base + 0x1080);
        sample.Image[640] = 0xc3;
        foreach (var (i, name) in new[] { "Parent", "Item" }.Index())
        {
            sample.Pointer(1888 + i * 8, 1952 + i * 16);
            sample.Data(1952 + i * 16, i + 1, 0, 0x12 << 16);
            sample.Pointer(2248 + i * 8, 304);
            sample.Tables[19].AddRange(BinarySample.Words(sample.Name(name), 0, 6 + i, -1, 2, -1, -1, 1,
                1, 2 + i, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0x02000003 + i));
            sample.Tables[5].AddRange(BinarySample.Words(sample.Name(".ctor"), i + 1, 3, 0, -1, 0x06000003 + i, 0x1886, 65535));
            sample.Word(2116 + i * 8, BinarySample.Base + 0x10c0 + (uint)i * 64);
            sample.Image[704 + i * 64] = 0xc3;
        }
        sample.Word(1280, 0x2000000f);
        SliceIdiomTests.WriteExports(sample, ("il2cpp_object_new", 0x1180), ("il2cpp_gc_has_strict_wbarriers", 0x1140),
            ("il2cpp_gc_wbarrier_set_field", 0x1160));
        sample.Image[896] = 0xc3;
        Convert.FromHexString("32C0C3").CopyTo(sample.Image, 832);
        Convert.FromHexString("4C8902C3").CopyTo(sample.Image, 864);

        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            string work = Path.Combine(root, "work");
            string dummy = Directory.CreateDirectory(Path.Combine(root, "dummy")).FullName;
            string refs = Path.Combine(AppContext.BaseDirectory, "reference");
            var declaration = CSharpCompilation.Create("Sample",
                [CSharpSyntaxTree.ParseText("""
                    public class Sample : Parent { public Item Value; public Sample() {} public void Keep() {} }
                    public class Parent {}
                    public class Item { [System.Obsolete("Unavailable", true)] public Item() {} }
                    """)], [MetadataReference.CreateFromFile(Path.Combine(refs, "System.Runtime.dll"))], Options);
            Assert.True(declaration.Emit(Path.Combine(dummy, "Sample.dll")).Success);
            Assert.Equal(2, Program.Main(["lift", "--stats", "--binary", binary, "--metadata", metadata,
                "--reference", refs, "--dummy", dummy, "--out", work]));
            var report = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            Assert.Equal(new KeyValuePair<string, int>("compile_reverted", 1), Assert.Single(report.LiftRejections!));
            string source = File.ReadAllText(Path.Combine(work, "src", "Sample.dll", "Sample.cs"));
            var nodes = CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes();
            Assert.Null(nodes.OfType<VariableDeclaratorSyntax>().Single().Initializer);
            Assert.IsType<ThrowStatementSyntax>(nodes.OfType<ConstructorDeclarationSyntax>().Single().Body!.Statements.Single());
            Assert.Empty(nodes.OfType<MethodDeclarationSyntax>().Single().Body!.Statements);
            return 0;
        });
    }

    [Fact]
    public void RejectUnprovedAllocationAndConstructorPairs()
    {
        var native = Creation("");
        var (allocation, ctor) = (native.Calls[0], native.Calls[1]);
        Assert.Null(Make(native with { Calls = [allocation with { RuntimeHelper = "helper il2cpp_object_new(Other)" }, ctor] }));
        Assert.Null(Make(native with { Calls = [allocation, ctor with { Candidates = ["Sample.dll!Other::.ctor(System.Int32)->System.Void"] }] }));
        Assert.Null(Make(native with { Calls = [allocation, ctor with { Arguments = [ctor.Arguments[0] with
            { Value = new("receiver", "Item", Origin: "new:7") }, ctor.Arguments[1]] }] }));
        Assert.Null(Make(native with { Guards = [new(128, 144, "runtime class init")] }));
        Assert.Null(Make(Creation("", CreateArgs + "4889F9")));
        Assert.Null(Make(Creation("", CreateArgs + "48894710")));
        Assert.Null(Make(Creation("", CreateArgs + "89C3")));
        Assert.Null(Make(Creation("", "4889C14889C3")));
        Assert.Null(Make(Creation("48895F10"), plain: false));
    }
}

using System.Reflection.PortableExecutable;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace Cpp2Cs.Tests;

public class GuardedCallerTests
{
    static CSharpCompilation Compile(string member) => CSharpCompilation.Create("Synthetic",
        [CSharpSyntaxTree.ParseText("public class Relay : Parent<int> { " + member + " public static int Count; public void Set(bool value) {} } public class Parent<T> {}")],
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));

    static void Parity(string expected, string generated)
    {
        static PEReader Emit(string member)
        {
            using var stream = new MemoryStream();
            var result = Compile(member).Emit(stream);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            return new PEReader(new MemoryStream(stream.ToArray()));
        }
        using var proof = Emit(expected);
        using var candidate = Emit(generated);
        Assert.True(IntegerParity.Matches(proof, 0x06000001, candidate, 0x06000001));
    }

    static Instruction[] Decode(string hex) => Decoder.Create(64, Convert.FromHexString(hex), 0x1000).ToArray();
    static MethodContract Contract(Instruction[] ops, params CallSite[] calls) =>
        new("Synthetic.dll!0x06000001", "", ops[0].IP, new("Synthetic.dll", "Relay", 0x06000001, 0, null))
        {
            CompleteExtent = true, Calls = calls,
            Blocks = ControlFlow.Split(new(ops, [], true, false), ops[0].IP, new HashSet<ulong>(),
                target => calls.Any(c => ops.Any(op => op.IP == c.Site && op.NearBranchTarget == target)))
        };

    [Theory]
    [InlineData("4889D9", true)]
    [InlineData("4889D1", false)]
    [InlineData("89D9", false)]
    [InlineData("4889CB4889D9", false)]
    public void RequireTheFullSavedReceiverAfterAClassLoad(string restore, bool accepted)
    {
        var ops = Decode("534883EC204889CB488B0D0001000031D2" + restore + "4883C4205BE900010000");
        var result = ProveConstructor(ops);
        if (!accepted) { Assert.Null(result); return; }
        Assert.NotNull(result);
        Assert.Equal(" : base()", result.Initializer);
        Parity("public Relay() {}", "public Relay()" + result.Initializer + result.Body);
    }

    [Fact]
    public void RejectAUseOfTheSecondIdenticalClassLoadBeforeRestore()
    {
        var ops = Decode("534883EC204889CB488B0D0001000031D24889D9" +
            "488B0DF40000004989CA4889D94883C4205BE900010000");
        Assert.Equal(ops[3].IPRelativeMemoryAddress, ops[6].IPRelativeMemoryAddress);
        Assert.Null(ProveConstructor(ops));
    }

    static ConstructorBody? ProveConstructor(Instruction[] ops)
    {
        var site = new CallSite(ops[^1].IP, ["Synthetic.dll!Parent`1<System.Int32>::.ctor()->System.Void"])
        {
            Arguments = [new(0, "receiver", "Relay", new("receiver", "Relay", Origin: "this"))]
        };
        var contract = Contract(ops, site) with
        {
            Usages = [.. ops.Where(op => op.IsIPRelativeMemoryOperand).Select(op => new SlotUse(op.IP, new(1, 0, "Relay")))]
        };
        var ctor = Compile("public Relay() {}").GetTypeByMetadataName("Relay")!.InstanceConstructors.Single();
        return new BinarySample().Read((pe, metadata) => ConstructorBody.Prove(contract, ctor, metadata,
            new(pe, metadata, Registrations.Find(pe, metadata))));
    }

    [Fact]
    public void RequireTheSameReloadAndTheStaticStorageOffset()
    {
        const string signature = "public static int Read()";
        var compilation = Compile(signature + " => 0;");
        var type = compilation.GetTypeByMetadataName("Relay")!;
        var ops = Decode("4883EC28488B0500010000F6803301000002741883B8E000000000750F4889C1E800010000488B05DF000000488B40408B004883C428C3");
        var contract = Contract(ops) with
        {
            Fields = [new(ops[^3].IP, "static", "Count", "System.Int32", OpAccess.Read, null)],
            Usages = [new(ops[1].IP, new(1, 0, "Relay"))]
        };
        GuardProjection[] Find(ulong offset) => RuntimeGuards.Find(contract.Blocks, false, _ => true, _ => new(1, 0, "Relay"),
            _ => false, classInit: ops[7].NearBranchTarget, staticFieldsOffset: offset);
        const ulong storage = 0x40;
        var guards = Find(storage);
        var guard = Assert.Single(guards);
        Assert.Equal(Register.RAX, guard.PreservedRegister);
        Assert.True(RuntimeGuards.MetadataContinuation(contract.Blocks, guard.UserPath, "System.Int32", new Win64(), preserved: [guard.PreservedRegister]));
        var projected = contract with { Blocks = RuntimeGuards.Project(contract.Blocks, guards, contract.Entry) };
        var body = StraightCalls.Prove(projected, type.GetMembers("Read").OfType<IMethodSymbol>().Single(), _ => null,
            compilation.GetTypeByMetadataName, true, storage, (_, offset) => offset == 0 ? type.GetMembers("Count").OfType<IFieldSymbol>().Single() : null);
        Assert.NotNull(body);
        Assert.Contains("@Count", body);
        Parity(signature + " => Count;", signature + body);
        Assert.Empty(Find(storage + 8));
        contract.Blocks[2].Instructions[^1].MemoryDisplacement64 += 8;
        Assert.Empty(Find(storage));
    }

    [Theory]
    [InlineData("4889C1", true, true)]
    [InlineData("4889D1", true, false)]
    [InlineData("4889C1", false, false)]
    [InlineData("488B0A", true, false)]
    public void ProveTheReceiverThroughTheTailEpilogue(string move, bool bound, bool accepted)
    {
        var ops = Decode("4883EC284889C84885C074114531C0B201" + move + "4883C428E900010000E800020000CC");
        var site = new CallSite(ops[^3].IP, ["Set"])
        {
            Arguments = [new(0, "receiver", "Relay", new("receiver", "Relay")) { IsImplicit = true }, new(1, "value", "System.Boolean", new("integer", "1", 1))],
            Result = new("System.Void", Register.None, false, null)
        };
        var contract = Contract(ops, site);
        var guards = RuntimeGuards.Find(contract.Blocks, false, _ => true, _ => null, _ => true,
            receiverCall: call => bound && call.IP == site.Site, forwardsToNullThrow: address => address == ops[^2].NearBranchTarget && SharedThrow("valid"));
        if (!accepted) { Assert.Empty(guards); return; }
        Assert.Equal("cold null fault", Assert.Single(guards).Reason);
        const string signature = "public static void Run(Relay value)";
        var type = Compile(signature + " {}").GetTypeByMetadataName("Relay")!;
        IMethodSymbol Resolve(string name) => type.GetMembers(name).OfType<IMethodSymbol>().Single();
        var body = StraightCalls.Prove(contract with { Blocks = RuntimeGuards.Project(contract.Blocks, guards, contract.Entry) }, Resolve("Run"), Resolve);
        Assert.Equal(" { @value.@Set(true); }", body);
        Parity(signature + " { value.Set(true); }", signature + body);
    }

    [Theory]
    [InlineData("32C0C3", "4C8902C3", true)]
    [InlineData("B001C3", "4C8902C3", false)]
    [InlineData("32C0C3", "4C8901C3", false)]
    [InlineData("32C0C3", "4C8902E800000000C3", false)]
    [InlineData("32C0C3", "654C8902C3", false)]
    public void RequireBothPlainStoreExports(string strict, string setter, bool accepted)
    {
        var sample = new BinarySample();
        SliceIdiomTests.WriteExports(sample, ("il2cpp_gc_has_strict_wbarriers", 0x1100), ("il2cpp_gc_wbarrier_set_field", 0x1120));
        Convert.FromHexString(strict).CopyTo(sample.Image, 512 + 0x100);
        Convert.FromHexString(setter).CopyTo(sample.Image, 512 + 0x120);
        sample.Read((pe, _) =>
        {
            Assert.Equal(accepted, RuntimeExports.PlainReferenceStores(pe, []));
            Assert.False(RuntimeExports.PlainReferenceStores(pe, [pe.Base + 0x1120]));
            return 0;
        });
    }

    [Fact]
    public void ProveOnlyTheExactReferenceSetter()
    {
        const string signature = "public void Store(string value)";
        const string fields = " public string Label; public object Other; public volatile string Shared;";
        var type = Compile(signature + " {}" + fields).GetTypeByMetadataName("Relay")!;
        var method = type.GetMembers("Store").OfType<IMethodSymbol>().Single();
        string? Body(string hex, string name = "Label") =>
            FieldBarrier.PlainSetter(new(Decode(hex), [], true, false), method,
                (owner, offset) => offset == 16 ? owner.GetMembers(name).OfType<IFieldSymbol>().Single() : null);
        const string store = "48895110C3";
        string? body = Body(store);
        Assert.Equal(" { this.@Label = @value; }", body);
        Parity(signature + " { Label = value; }" + fields, signature + body + fields);
        Assert.Null(Body(store, "Other"));
        Assert.Null(Body(store, "Shared"));
        Assert.Null(Body("48895118C3"));
        Assert.Null(Body("4C894110C3"));
        Assert.Null(Body("4889511048895118C3"));
        Assert.Null(Body("48895110C20800"));

        const string property = "public string Label { set";
        type = Compile(property + "; get; }").GetTypeByMetadataName("Relay")!;
        method = type.GetMembers("Label").OfType<IPropertySymbol>().Single().SetMethod!;
        var setter = Body(store, "<Label>k__BackingField");
        Assert.Equal(" { field = @value; }", setter);
        Parity(property + "; get; }", property + setter + " get; }");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RequireTheOwningClassAndStaticStorageForAPlainStore(bool property)
    {
        const string signature = "public static void Store(string value)";
        const string shared = " public static string Label;";
        var type = Compile(property ? "public static string Label { set; get; }" : signature + " {}" + shared)
            .GetTypeByMetadataName("Relay")!;
        var method = property ? type.GetMembers("Label").OfType<IPropertySymbol>().Single().SetMethod! :
            type.GetMembers("Store").OfType<IMethodSymbol>().Single();
        string name = property ? "<Label>k__BackingField" : "Label";
        var ops = Decode("534883EC204889CB488B0500010000488B4840488959084883C4205BC3");
        var contract = Contract(ops) with
        {
            Fields = [new(ops[5].IP, "static", name, "System.String", OpAccess.Write, null) { DeclaringType = "Relay" }],
            Usages = [new(ops[3].IP, new(1, 0, "Relay"))]
        };
        string? Body(MethodContract c, ulong offset = 64) => FieldBarrier.PlainStaticSetter(c, ops, method, offset,
            (owner, disp) => disp == 8 ? owner.GetMembers(name).OfType<IFieldSymbol>().Single() : null);
        var proof = Body(contract);
        Assert.NotNull(proof);
        if (property)
            Parity("public static string Label { set; get; }", "public static string Label { set" + proof + " get; }");
        else
            Parity(signature + " { Label = value; }" + shared, signature + proof + shared);
        Assert.Null(Body(contract, 72));
        Assert.Null(Body(contract with { Usages = [new(ops[3].IP, new(1, 0, "Other"))] }));
        Assert.Null(Body(contract with { Usages = [new(ops[3].IP, new(2, 0, "Relay"))] }));
        ops[5].MemoryBase = Register.RDX;
        Assert.Null(Body(contract));
    }

    [Fact]
    public void PreserveTheLiteralBeforeTheBaseCall()
    {
        var ops = Decode("534883EC204889CB488B050001000031D24889D948894310488943184883C4205BE900010000");
        var site = new CallSite(ops[^1].IP, ["Synthetic.dll!Parent`1<System.Int32>::.ctor()->System.Void"])
        {
            Arguments = [new(0, "receiver", "Relay", new("receiver", "Relay", Origin: "this"))]
        };
        var contract = Contract(ops, site) with
        {
            Fields = [new(ops[6].IP, "this", "Label", "System.String", OpAccess.Write, null) { DeclaringType = "Relay" },
                new(ops[7].IP, "this", "Other", "System.String", OpAccess.Write, null) { DeclaringType = "Relay" }],
            Usages = [new(ops[3].IP, new(5, 0, "blue"))]
        };
        using var bytes = new MemoryStream();
        var declaration = Compile("public string Label, Other; public Relay() {}");
        Assert.True(declaration.Emit(bytes).Success);
        var library = MetadataReference.CreateFromImage(bytes.ToArray());
        var reader = CSharpCompilation.Create("Reader", references: declaration.References.Append(library));
        var type = reader.GetTypeByMetadataName("Relay")!;
        var ctor = type.InstanceConstructors.Single();
        new BinarySample().Read((pe, metadata) =>
        {
            var runtime = new RuntimeTypes(pe, metadata, Registrations.Find(pe, metadata));
            Dictionary<int, string> defaults = [];
            ConstructorBody? Prove(MethodContract c, bool plain) =>
                ConstructorBody.Prove(c, ctor, metadata, runtime, defaults, plainStores: plain);
            Assert.Null(Prove(contract, false));
            Assert.Null(Prove(contract with { Usages = [] }, true));
            Assert.Null(ConstructorBody.Prove(contract, ctor, metadata, runtime, plainStores: true));
            Assert.Null(Prove(contract with
            {
                Fields = [contract.Fields[0] with { Field = "Other" }, contract.Fields[1] with { Field = "Label" }]
            }, true));
            Assert.Empty(defaults);
            var proof = Prove(contract, true);
            Assert.NotNull(proof);
            string Value(string field) => defaults[type.GetMembers(field).Single().MetadataToken];
            Parity("public string Label = \"blue\", Other = \"blue\"; public Relay() {}",
                $"public string Label = {Value("Label")}, Other = {Value("Other")}; public Relay()" + proof.Initializer + proof.Body);
            return 0;
        });
    }

    [Theory]
    [InlineData("4531C0", 0, "4889D9", true)]
    [InlineData("4C8B0500010000", 3, "4889D9", true, false)]
    [InlineData("4C8B0500010000", 3, "4889D9", true)]
    [InlineData("4C8B0500010000", 6, "4889D9", true)]
    [InlineData("4C8B0500010000", 5, "4889D9", false)]
    [InlineData("4C8B0500010000", 3, "89D9", false)]
    [InlineData("4C8B0500010000", 3, "4889D1", false)]
    [InlineData("4C8B02", 3, "4889D9", false)]
    public void FollowTheSavedReceiverPastAMethodSlot(string load, int kind, string copy, bool accepted, bool tail = true)
    {
        string live = load + "B201" + copy + (tail ? "4883C4205BE900010000" : "E8000100004883C4205BC3");
        var ops = Decode("534883EC204889CB4885DB74" + (live.Length / 2).ToString("X2") + live + "E800020000CC");
        var call = new CallSite(ops[tail ? ^3 : ^6].IP, ["Set"])
        {
            Arguments = [new(0, "receiver", "Relay", new("receiver", "Relay")) { IsImplicit = true },
                new(1, "value", "System.Boolean", new("integer", "1", 1))],
            Result = new("System.Void", Register.None, false, null)
        };
        var slot = new Usage(kind, 0, "Set");
        var contract = Contract(ops, call) with { Usages = kind == 0 ? [] : [new(ops[5].IP, slot)] };
        var guards = RuntimeGuards.Find(contract.Blocks, false, _ => true, _ => slot, _ => true,
            nullThrow: ops[^2].NearBranchTarget, receiverCall: op => op.IP == call.Site);
        if (!accepted) { Assert.Empty(guards); return; }
        Assert.Single(guards);
        const string signature = "public static void Run(Relay value)";
        var type = Compile(signature + " {}").GetTypeByMetadataName("Relay")!;
        IMethodSymbol Resolve(string name) => type.GetMembers(name).OfType<IMethodSymbol>().Single();
        var body = StraightCalls.Prove(contract with { Blocks = RuntimeGuards.Project(contract.Blocks, guards, contract.Entry) }, Resolve("Run"), Resolve);
        Assert.Equal(" { @value.@Set(true); }", body);
        Parity(signature + " { value.Set(true); }", signature + body);
    }

    [Theory]
    [InlineData("C3", true)]
    [InlineData("C20000", true)]
    [InlineData("C20800", false)]
    [InlineData("488901C3", false)]
    public void LiftOnlyAnEmptyStaticConstructor(string code, bool empty)
    {
        var sample = new BinarySample();
        sample.Set(5, 0, sample.Name(".cctor"));
        sample.Set(5, 24, 0x1891);
        sample.Data(272, 1 << 16);
        Convert.FromHexString(code).CopyTo(sample.Image, 512);
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            int exit = Program.Main(["lift", "--binary", binary, "--metadata", metadata, "--reference",
                Path.Combine(AppContext.BaseDirectory, "reference"), "--out", work, "--stats"]);
            Assert.Equal(2, exit);
            string file = Directory.GetFiles(Path.Combine(work, "src", "Sample.dll"), "*.cs").Single();
            var ctor = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot().DescendantNodes()
                .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax>().Single();
            Assert.Equal(empty, ctor.Body!.Statements.Count == 0);
            return 0;
        });
    }

    [Theory]
    [InlineData("type")]
    [InlineData("corlib")]
    [InlineData("factory")]
    [InlineData("length")]
    [InlineData("view")]
    public void RejectMismatchedExceptionEvidence(string change) => Assert.False(SharedThrow(change));

    static bool SharedThrow(string change)
    {
        var sample = new BinarySample();
        BinarySample.Put(sample.Image, 264, 0x2300);
        BinarySample.Put(sample.Image, 268, 64);
        sample.Data(788, 4, 4, 0x2340, 0x2350, 0x2360);
        sample.Data(832, 0x1010, 0x1020, 0x1100, 0x1030);
        sample.Data(848, 0x2380, 0x23B0, 0x23D0, 0x2400);
        sample.Data(864, 0x10000, 0x30002);
        void Text(int rva, string value) => System.Text.Encoding.ASCII.GetBytes(value + "\0").CopyTo(sample.Image, rva - 0x2000 + 1024);
        Text(0x2380, "il2cpp_raise_exception"); Text(0x23B0, "il2cpp_get_corlib");
        Text(0x23D0, "il2cpp_get_exception_argument_null"); Text(0x2400, "il2cpp_exception_from_name_msg");
        Text(0x2440, "System"); Text(0x2460, change == "type" ? "OtherException" : "NullReferenceException"); Text(0x2480, "ArgumentNullException");
        const ulong start = BinarySample.Base;
        void Emit(int rva, Action<Assembler> build)
        {
            var asm = new Assembler(64);
            build(asm);
            using var code = new MemoryStream();
            asm.Assemble(new StreamCodeWriter(code), start + (uint)rva);
            code.ToArray().CopyTo(sample.Image, 512 + rva - 0x1000);
        }
        void Load(Assembler a, Code code, Register reg, int rva) => a.AddInstruction(Instruction.Create(code, reg, new MemoryOperand(Register.RIP, (long)start + rva)));
        Emit(0x1020, a => { Load(a, Code.Mov_r64_rm64, Register.RAX, 0x24A0); a.ret(); });
        Emit(0x1040, a => { a.xor(eax, eax); a.mov(__qword_ptr[rcx], rax); a.mov(__qword_ptr[rcx + 8], rax); a.mov(rax, rcx); a.ret(); });
        Emit(0x1060, a => {
            a.sub(rsp, 56); a.lea(rcx, __[rsp + (change == "view" ? 16 : 32)]); a.call(start + 0x1040);
            a.mov(rcx, rax); a.call(start + 0x1090); a.int3();
        });
        Emit(0x1090, a => { a.sub(rsp, 40); a.call(start + 0x10C0); a.mov(rcx, rax); a.xor(edx, edx); a.call(start + 0x1010); a.int3(); });
        Emit(0x10C0, a => {
            a.mov(r9, rcx); Load(a, Code.Lea_r64_m, Register.R8, 0x2460);
            Load(a, Code.Mov_r64_rm64, Register.RCX, change == "corlib" ? 0x24A8 : 0x24A0);
            Load(a, Code.Lea_r64_m, Register.RDX, 0x2440); a.jmp(start + 0x11D0);
        });
        Emit(0x1100, a => {
            a.mov(r11, rsp); a.mov(__qword_ptr[r11 + 8], rbx); a.mov(__qword_ptr[r11 + 16], rsi);
            a.push(rdi); a.sub(rsp, 80); a.mov(rbx, rcx); a.xorps(xmm0, xmm0); a.movups(__[rsp + 48], xmm0);
            a.xor(esi, esi); a.mov(__qword_ptr[r11 - 24], rsi); a.mov(__qword_ptr[r11 - 16], 7); a.mov(__word_ptr[rsp + 48], si);
            a.lea(rax, __[r11 - 40]); a.mov(__qword_ptr[r11 - 56], rax); a.mov(__qword_ptr[r11 - 48], change == "length" ? rbx : rsi);
            a.lea(r9, __[r11 - 56]); Load(a, Code.Lea_r64_m, Register.R8, 0x2480); Load(a, Code.Lea_r64_m, Register.RDX, 0x2440);
            Load(a, Code.Mov_r64_rm64, Register.RCX, 0x24A0); a.call(start + (change == "factory" ? 0x11E0UL : 0x11D0UL)); a.mov(rdi, rax);
        });
        return sample.Read((pe, _) => new ExceptionExports(pe, []).NullThrow(start + 0x1060));
    }
}

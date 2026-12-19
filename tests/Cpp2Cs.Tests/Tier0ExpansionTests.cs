using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Cpp2Cs.Tests;

public class Tier0ExpansionTests
{
    static CSharpCompilation Compile(string source)
    {
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        return CSharpCompilation.Create("Synthetic", [CSharpSyntaxTree.ParseText(source)], [core],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    static MethodContract MakeContract(Instruction[] ops, FlowEdge[]? edges = null, FieldAccess[]? fields = null, CallSite[]? calls = null, LiteralUse[]? literals = null, Obligation[]? unknowns = null) =>
        new("Synthetic.dll!0x06000001", "", ops[0].IP, new("Synthetic.dll", "Widget", 0x06000001, 0, null))
        {
            CompleteExtent = true,
            Blocks = [new(ops[0].IP, ops, edges ?? [])],
            Fields = fields ?? [],
            Calls = calls ?? [],
            Literals = literals ?? [],
            Unknowns = unknowns ?? []
        };

    [Fact]
    public void PreserveOperandOrderAndRequireTwoExactInt32Reads()
    {
        var type = Compile("public class Widget { public int End, Start; public int Length => End - Start; }").GetTypeByMetadataName("Widget")!;
        var method = type.GetMembers("get_Length").OfType<IMethodSymbol>().Single();
        string? Body(string hex, string owner = "Widget")
        {
            var ops = Decoder.Create(64, Convert.FromHexString(hex), 0x1000).ToArray();
            return FieldBody.Prove(MakeContract(ops, fields: [
                new(ops[0].IP, "this", "End", "System.Int32", OpAccess.Read, null) { DeclaringType = "Widget" },
                new(ops[1].IP, "this", "Start", "System.Int32", OpAccess.Read, null) { DeclaringType = owner }
            ]), method);
        }
        Assert.Equal(" { return unchecked(this.@End - this.@Start); }", Body("8B41102B4114C3"));
        Assert.Null(Body("8B41102B4114C3", "Parent"));
        Assert.Null(Body("8B4110662B4114C3"));
        Assert.Null(Body("8B41102B440914C3"));
        Assert.Null(Body("8B41102B4114FFC0C3"));
    }

    [Theory]
    [InlineData("8D4489FFC3", "unchecked(@value + @value * 4 - 1)")]
    [InlineData("8D8100000080C3", "unchecked(@value + int.MinValue)")]
    public void FillIntArgumentExpressionButNotAnUnknownIndex(string hex, string expected)
    {
        var (sample, _) = RepairFixture.Create(31, 36);
        Convert.FromHexString(hex).CopyTo(sample.Image, 512);
        Convert.FromHexString("8D4491FFC3").CopyTo(sample.Image, 576);
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference",
                Path.Combine(AppContext.BaseDirectory, "reference"), "--out", work];
            Assert.Equal(0, Program.Main(["scaffold", .. args]));
            Assert.Equal(2, Program.Main(["lift", "--tier", "0", "--fill-stubs", .. args]));
            string path = Directory.GetFiles(Path.Combine(work, "src", "Sample.dll"), "*.cs").Single();
            var methods = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes()
                .OfType<MethodDeclarationSyntax>().ToDictionary(m => m.Identifier.ValueText);
            Assert.Contains(expected, methods["Read0"].ToString());
            Assert.Contains("NotImplementedException", methods["Read1"].ToString());
            return 0;
        });
    }

    [Fact]
    public void ProveEightBitBoolZeroFloatsAndRetZero()
    {
        var sample = new BinarySample();
        sample.Read((pe, _) =>
        {
            // xor al, al; ret
            var falseOps = Decoder.Create(64, new byte[] { 0x30, 0xc0, 0xc3 }, 0x1000).ToArray();
            Assert.Equal(0.0, ScalarReturn.Prove(pe, new(falseOps, [new(0x1000, 0x1003, 0)], true, false), "System.Boolean"));

            // mov al, 1; ret 0
            var trueOps = Decoder.Create(64, new byte[] { 0xb0, 0x01, 0xc2, 0x00, 0x00 }, 0x1000).ToArray();
            Assert.Equal(1.0, ScalarReturn.Prove(pe, new(trueOps, [new(0x1000, 0x1005, 0)], true, false), "System.Boolean"));

            // mov al, 2; ret -> must abstain (invalid bool immediate)
            var badBoolOps = Decoder.Create(64, new byte[] { 0xb0, 0x02, 0xc3 }, 0x1000).ToArray();
            Assert.Null(ScalarReturn.Prove(pe, new(badBoolOps, [new(0x1000, 0x1003, 0)], true, false), "System.Boolean"));

            // mov al, 1; ret 8 -> must abstain (non-zero stack pop)
            var badRetOps = Decoder.Create(64, new byte[] { 0xb0, 0x01, 0xc2, 0x08, 0x00 }, 0x1000).ToArray();
            Assert.Null(ScalarReturn.Prove(pe, new(badRetOps, [new(0x1000, 0x1005, 0)], true, false), "System.Boolean"));

            // xorps xmm0, xmm0; ret -> 0f
            var zeroFloatOps = Decoder.Create(64, new byte[] { 0x0f, 0x57, 0xc0, 0xc3 }, 0x1000).ToArray();
            Assert.Equal(0.0, ScalarReturn.Prove(pe, new(zeroFloatOps, [new(0x1000, 0x1004, 0)], true, false), "System.Single"));
            Assert.Null(ScalarReturn.Prove(pe, new(zeroFloatOps, [new(0x1000, 0x1004, 0)], true, false), "System.Double"));

            // xorpd xmm0, xmm0; ret -> 0d
            var zeroDoubleOps = Decoder.Create(64, new byte[] { 0x66, 0x0f, 0x57, 0xc0, 0xc3 }, 0x1000).ToArray();
            Assert.Equal(0.0, ScalarReturn.Prove(pe, new(zeroDoubleOps, [new(0x1000, 0x1005, 0)], true, false), "System.Double"));
            return 0;
        });
    }

    [Fact]
    public void ProveNegatedBoolAndExactFieldComparisonsAndAbstainOnAmbiguity()
    {
        var comp = Compile("""
            public enum Mode : int { Idle = 0, Active = 3 }
            public class CustomHandle
            {
                public static bool operator ==(CustomHandle a, CustomHandle b) => object.ReferenceEquals(a, b);
                public static bool operator !=(CustomHandle a, CustomHandle b) => !object.ReferenceEquals(a, b);
                public override bool Equals(object obj) => base.Equals(obj);
                public override int GetHashCode() => base.GetHashCode();
            }
            public class Widget
            {
                public bool Flag;
                public Mode CurrentMode;
                public int Count;
                public uint UnsignedCount;
                public object Tag;
                public CustomHandle Handle;
                public float Timer;
                public bool IsNotFlag() => !Flag;
                public bool IsActive() => CurrentMode == Mode.Active;
                public bool HasItems() => Count > 0;
                public bool HasUnsignedItems() => UnsignedCount > 0;
                public bool HasNoTag() => Tag == null;
                public bool HasNoHandle() => Handle is null;
                public bool IsTimerRunning() => Timer > 0f;
            }
            """);
        var widget = comp.GetTypeByMetadataName("Widget")!;

        // cmp byte ptr [rcx+10h], 0; sete al; ret -> !this.@Flag
        var negOps = Decoder.Create(64, Convert.FromHexString("807910000F94C0C3"), 0x1000).ToArray();
        var negContract = MakeContract(negOps, fields: [new(0x1000, "this", "Flag", "System.Boolean", OpAccess.Read, null)]);
        Assert.Equal(" { return !this.@Flag; }", FieldBody.Prove(negContract, widget.GetMembers("IsNotFlag").OfType<IMethodSymbol>().Single()));

        // cmp byte ptr [rcx+10h], 0; setne al; ret -> this.@Flag
        var posOps = Decoder.Create(64, Convert.FromHexString("807910000F95C0C3"), 0x1000).ToArray();
        var posContract = MakeContract(posOps, fields: [new(0x1000, "this", "Flag", "System.Boolean", OpAccess.Read, null)]);
        Assert.Equal(" { return this.@Flag; }", FieldBody.Prove(posContract, widget.GetMembers("IsNotFlag").OfType<IMethodSymbol>().Single()));

        // cmp dword ptr [rcx+14h], 3; sete al; ret -> enum equality with explicit cast
        var enumOps = Decoder.Create(64, Convert.FromHexString("837914030F94C0C3"), 0x1000).ToArray();
        var enumContract = MakeContract(enumOps, fields: [new(0x1000, "this", "CurrentMode", "Mode", OpAccess.Read, null)]);
        Assert.Equal(" { return this.@CurrentMode == (global::Mode)3; }", FieldBody.Prove(enumContract, widget.GetMembers("IsActive").OfType<IMethodSymbol>().Single()));

        // Signed int with setg -> valid; unsigned seta on signed int -> must abstain!
        var signedGtOps = Decoder.Create(64, Convert.FromHexString("837918000F9FC0C3"), 0x1000).ToArray();
        var signedContract = MakeContract(signedGtOps, fields: [new(0x1000, "this", "Count", "System.Int32", OpAccess.Read, null)]);
        Assert.Equal(" { return this.@Count > 0; }", FieldBody.Prove(signedContract, widget.GetMembers("HasItems").OfType<IMethodSymbol>().Single()));

        var wrongUnsignedOps = Decoder.Create(64, Convert.FromHexString("837918000F97C0C3"), 0x1000).ToArray();
        var wrongUnsignedContract = MakeContract(wrongUnsignedOps, fields: [new(0x1000, "this", "Count", "System.Int32", OpAccess.Read, null)]);
        Assert.Null(FieldBody.Prove(wrongUnsignedContract, widget.GetMembers("HasItems").OfType<IMethodSymbol>().Single()));

        // Unsigned uint with seta -> valid; signed setg on unsigned uint -> must abstain!
        var unsignedGtOps = Decoder.Create(64, Convert.FromHexString("83791C000F97C0C3"), 0x1000).ToArray();
        var unsignedContract = MakeContract(unsignedGtOps, fields: [new(0x1000, "this", "UnsignedCount", "System.UInt32", OpAccess.Read, null)]);
        Assert.Equal(" { return this.@UnsignedCount > 0u; }", FieldBody.Prove(unsignedContract, widget.GetMembers("HasUnsignedItems").OfType<IMethodSymbol>().Single()));

        var wrongSignedOps = Decoder.Create(64, Convert.FromHexString("83791C000F9FC0C3"), 0x1000).ToArray();
        var wrongSignedContract = MakeContract(wrongSignedOps, fields: [new(0x1000, "this", "UnsignedCount", "System.UInt32", OpAccess.Read, null)]);
        Assert.Null(FieldBody.Prove(wrongSignedContract, widget.GetMembers("HasUnsignedItems").OfType<IMethodSymbol>().Single()));

        // Plain ref null comparison uses == null; overloaded op_Equality uses `is null` to preserve raw pointer semantics!
        var nullOps = Decoder.Create(64, Convert.FromHexString("48837920000F94C0C3"), 0x1000).ToArray();
        var tagContract = MakeContract(nullOps, fields: [new(0x1000, "this", "Tag", "System.Object", OpAccess.Read, null)]);
        Assert.Equal(" { return this.@Tag == null; }", FieldBody.Prove(tagContract, widget.GetMembers("HasNoTag").OfType<IMethodSymbol>().Single()));

        var handleContract = MakeContract(nullOps, fields: [new(0x1000, "this", "Handle", "CustomHandle", OpAccess.Read, null)]);
        Assert.Equal(" { return this.@Handle is null; }", FieldBody.Prove(handleContract, widget.GetMembers("HasNoHandle").OfType<IMethodSymbol>().Single()));

        // IEEE-754 float: movss xmm1, [rcx+28h]; xorps xmm0, xmm0; comiss xmm1, xmm0; seta al; ret -> Timer > 0f
        var floatGtOps = Decoder.Create(64, Convert.FromHexString("F30F1049280F57C00F2FC80F97C0C3"), 0x1000).ToArray();
        var floatContract = MakeContract(floatGtOps, fields: [new(0x1000, "this", "Timer", "System.Single", OpAccess.Read, null)]);
        Assert.Equal(" { return this.@Timer > 0f; }", FieldBody.Prove(floatContract, widget.GetMembers("IsTimerRunning").OfType<IMethodSymbol>().Single()));

        // NaN-unsafe setb after comiss -> must abstain!
        var floatBadOps = Decoder.Create(64, Convert.FromHexString("F30F1049280F57C00F2FC80F92C0C3"), 0x1000).ToArray();
        var floatBadContract = MakeContract(floatBadOps, fields: [new(0x1000, "this", "Timer", "System.Single", OpAccess.Read, null)]);
        Assert.Null(FieldBody.Prove(floatBadContract, widget.GetMembers("IsTimerRunning").OfType<IMethodSymbol>().Single()));
    }

    [Fact]
    public void ProveEnumAccessorsMultiFieldWriteBarrierSettersAndAbstainOnMissingBarrier()
    {
        var comp = Compile("""
            public enum Mode : int { Idle = 0, Active = 1 }
            public class Holder
            {
                public Mode CurrentMode;
                public string First;
                public string Second;
                public Mode GetMode() => CurrentMode;
                public void SetMode(Mode value) { CurrentMode = value; }
                public void OnEvent(object sender, string text) { First = text; }
                public void SetPair(string a, string b) { First = a; Second = b; }
                public void WithOut(string a, out int count) { First = a; count = 0; }
            }
            """);
        var holder = comp.GetTypeByMetadataName("Holder")!;

        // Enum getter & setter
        var getOps = Decoder.Create(64, new byte[] { 0x8b, 0x41, 0x10, 0xc3 }, 0x1000).ToArray();
        var getContract = MakeContract(getOps, fields: [new(0x1000, "this", "CurrentMode", "Mode", OpAccess.Read, null)]);
        Assert.Equal(" { return this.@CurrentMode; }", FieldBody.Prove(getContract, holder.GetMembers("GetMode").OfType<IMethodSymbol>().Single()));

        var setOps = Decoder.Create(64, new byte[] { 0x89, 0x51, 0x10, 0xc3 }, 0x1000).ToArray();
        var setContract = MakeContract(setOps, fields: [new(0x1000, "this", "CurrentMode", "Mode", OpAccess.Write, null)]);
        Assert.Equal(" { this.@CurrentMode = @value; }", FieldBody.Prove(setContract, holder.GetMembers("SetMode").OfType<IMethodSymbol>().Single()));

        // Multi-parameter TailSetter storing arg1 (r8): add rcx, 0x18; mov rdx, r8; mov [rcx], r8; jmp mark
        var onEvent = holder.GetMembers("OnEvent").OfType<IMethodSymbol>().Single();
        var multiParamOps = Decoder.Create(64, Convert.FromHexString("4883C1184C89C24C8901E901000000"), 0x1000).ToArray();
        Assert.Equal(" { this.@First = @text; }", FieldBarrier.TailSetter(new(multiParamOps, [], true, false), 0x1000, a => a == multiParamOps[3].NearBranchTarget, onEvent, (t, off) => off == 0x18 ? t.GetMembers("First").OfType<IFieldSymbol>().Single() : null));

        // Two-field GC write-barrier setter with shadow-space save + tail jump to mark:
        // mov [rsp+8], rbx; push rdi; sub rsp, 20h; mov rbx, rcx; mov rdi, r8;
        // add rcx, 18h; mov [rcx], rdx; call 0x2000;
        // lea rcx, [rbx+20h]; mov rdx, rdi; mov [rcx], rdi;
        // mov rbx, [rsp+30h]; add rsp, 20h; pop rdi; jmp 0x2000
        var pairOps = Decoder.Create(64, Convert.FromHexString(
            "48895C2408574883EC204889CB4C89C74883C118488911E8E20F0000488D4B204889FA488939488B5C24304883C4205FE9C50F0000"), 0x1000).ToArray();
        var store1Site = pairOps[6].IP;
        var call1Site = pairOps[7].IP;
        var store2Site = pairOps[10].IP;
        var tailSite = pairOps[^1].IP;
        var pairContract = MakeContract(
            pairOps,
            edges: [new("tail call", 0x2000, [])],
            fields: [
                new(store1Site, "this", "First", "System.String", OpAccess.Write, "arg0"),
                new(store2Site, "this", "Second", "System.String", OpAccess.Write, "arg1"),
            ],
            calls: [
                new(call1Site, []) { IsRuntimeHelper = true, RuntimeHelper = "helper il2cpp_gc_wbarrier_mark(this.First)" },
                new(tailSite, []) { IsRuntimeHelper = true, RuntimeHelper = "helper il2cpp_gc_wbarrier_mark(this.Second)" },
            ]);
        Assert.Equal(" { this.@First = @a; this.@Second = @b; }", FieldBody.Prove(pairContract, holder.GetMembers("SetPair").OfType<IMethodSymbol>().Single()));

        // Negative: reference field store without matching write barrier must abstain!
        var noBarrierOps = Decoder.Create(64, new byte[] { 0x48, 0x89, 0x51, 0x18, 0xc3 }, 0x1000).ToArray();
        var noBarrierContract = MakeContract(noBarrierOps, fields: [new(0x1000, "this", "First", "System.String", OpAccess.Write, "arg0")]);
        Assert.Null(FieldBody.Prove(noBarrierContract, holder.GetMembers("SetPair").OfType<IMethodSymbol>().Single()));

        // Negative: void method with `out` parameter must abstain!
        Assert.Null(FieldBody.Prove(pairContract, holder.GetMembers("WithOut").OfType<IMethodSymbol>().Single()));
    }

    [Fact]
    public void ProveStraightLineForwardersWithTailCallAndNullTrapAndAbstainOnUnsafeCases()
    {
        var comp = Compile("""
            public class Worker
            {
                public bool Active { get; set; }
                public void Tick() { }
                public virtual void OpenVirtual() { }
            }
            public class Relay
            {
                public Worker Target;
                public void Run() { }
                public void Start() { Run(); }
                public void ForwardTick() { Target.Tick(); }
                public void ForwardVirtual() { Target.OpenVirtual(); }
                public bool GetActive() => Target.Active;
                public void SetActive(bool value) { Target.Active = value; }
            }
            """);
        var relay = comp.GetTypeByMetadataName("Relay")!;
        var worker = comp.GetTypeByMetadataName("Worker")!;
        var bySig = new Dictionary<string, IMethodSymbol>
        {
            ["Synthetic.dll!Relay::Run()->System.Void"] = relay.GetMembers("Run").OfType<IMethodSymbol>().Single(),
            ["Synthetic.dll!Worker::Tick()->System.Void"] = worker.GetMembers("Tick").OfType<IMethodSymbol>().Single(),
            ["Synthetic.dll!Worker::OpenVirtual()->System.Void"] = worker.GetMembers("OpenVirtual").OfType<IMethodSymbol>().Single(),
            ["Synthetic.dll!Worker::get_Active()->System.Boolean"] = worker.GetMembers("get_Active").OfType<IMethodSymbol>().Single(),
            ["Synthetic.dll!Worker::set_Active(System.Boolean)->System.Void"] = worker.GetMembers("set_Active").OfType<IMethodSymbol>().Single(),
        };
        IMethodSymbol? Resolve(string sig) => bySig.GetValueOrDefault(sig);

        // 1. Direct tail-call forwarder: xor edx, edx; jmp Run
        var tailOps = Decoder.Create(64, new byte[] { 0x31, 0xd2, 0xe9, 0x00, 0x10, 0x00, 0x00 }, 0x1000).ToArray();
        var tailContract = MakeContract(
            tailOps,
            edges: [new("tail call", tailOps[1].NearBranchTarget, [])],
            calls: [new(tailOps[1].IP, ["Synthetic.dll!Relay::Run()->System.Void"])
            {
                Arguments = [new(0, "receiver", "Relay", new("receiver", "Relay", Origin: "this"))],
                Result = new("System.Void", Register.None, false, null)
            }]);
        Assert.Equal(" { this.@Run(); }", StraightCalls.Prove(tailContract, relay.GetMembers("Start").OfType<IMethodSymbol>().Single(), Resolve));

        // 2. Field-receiver forwarder with [null-trap]:
        // block0 (0x1000): sub rsp, 28h; mov rcx, [rcx+10h]; test rcx, rcx; je 0x1018
        // block1 (0x100D): xor edx, edx; add rsp, 28h; jmp 0x2000 (Tick)
        // block2 (0x1018): call 0x3000 (null raise); int 3
        var b0 = Decoder.Create(64, Convert.FromHexString("4883EC28488B49104885C97409"), 0x1000).ToArray();
        var b1 = Decoder.Create(64, Convert.FromHexString("31D24883C428E9EB0F0000"), b0[^1].NextIP).ToArray();
        var b2 = Decoder.Create(64, Convert.FromHexString("E8E31F0000CC"), b0[^1].NearBranchTarget).ToArray();
        var fwdContract = new MethodContract("Synthetic.dll!0x06000002", "", b0[0].IP, new("Synthetic.dll", "Relay", 0x06000002, 0, null))
        {
            CompleteExtent = true,
            Blocks = [
                new(b0[0].IP, b0, [new("taken", b2[0].IP, []), new("otherwise", b1[0].IP, [])]),
                new(b1[0].IP, b1, [new("tail call", b1[^1].NearBranchTarget, [])]),
                new(b2[0].IP, b2, []),
            ],
            Fields = [new(b0[1].IP, "this", "Target", "Worker", OpAccess.Read, null)],
            Calls = [
                new(b1[^1].IP, ["Synthetic.dll!Worker::Tick()->System.Void"])
                {
                    Arguments = [new(0, "receiver", "Worker", new("receiver", "Worker"))],
                    Result = new("System.Void", Register.None, false, null)
                },
                new(b2[0].IP, []) { IsRuntimeHelper = true, RuntimeHelper = "helper il2cpp_raise_null_reference_exception" }
            ],
            Unknowns = [new(b2[^1].IP, "identify the cold fault")]
        };
        Assert.Equal(" { this.@Target.@Tick(); }", StraightCalls.Prove(fwdContract, relay.GetMembers("ForwardTick").OfType<IMethodSymbol>().Single(), Resolve));

        // 3. Property getter forwarder via [null-trap]
        var getActiveContract = fwdContract with
        {
            Calls = [
                new(b1[^1].IP, ["Synthetic.dll!Worker::get_Active()->System.Boolean"])
                {
                    Arguments = [new(0, "receiver", "Worker", new("receiver", "Worker"))],
                    Result = new("System.Boolean", Register.RAX, false, null)
                },
                fwdContract.Calls[1]
            ]
        };
        Assert.Equal(" { return this.@Target.@Active; }", StraightCalls.Prove(getActiveContract, relay.GetMembers("GetActive").OfType<IMethodSymbol>().Single(), Resolve));

        // 4. Negative abstention: unsealed virtual callee must abstain!
        var virtContract = fwdContract with
        {
            Calls = [
                new(b1[^1].IP, ["Synthetic.dll!Worker::OpenVirtual()->System.Void"])
                {
                    Arguments = [new(0, "receiver", "Worker", new("receiver", "Worker"))],
                    Result = new("System.Void", Register.None, false, null)
                },
                fwdContract.Calls[1]
            ]
        };
        Assert.Null(StraightCalls.Prove(virtContract, relay.GetMembers("ForwardVirtual").OfType<IMethodSymbol>().Single(), Resolve));

        // 5. Negative abstention: unknown memory access must abstain!
        var unknownContract = fwdContract with { Unknowns = [.. fwdContract.Unknowns, new(b0[0].IP, "unresolved memory access")] };
        Assert.Null(StraightCalls.Prove(unknownContract, relay.GetMembers("ForwardTick").OfType<IMethodSymbol>().Single(), Resolve));
    }

    [Fact]
    public void RejectSubregisterTestsAndNonCopyLoads()
    {
        var method = Compile("class Sample { int Count; bool Empty() => Count == 0; }")
            .GetTypeByMetadataName("Sample")!.GetMembers("Empty").OfType<IMethodSymbol>().Single();
        string? Body(string hex)
        {
            var ops = Decoder.Create(64, Convert.FromHexString(hex), 0x1000).ToArray();
            return FieldBody.Prove(MakeContract(ops, fields: [new(0x1000, "this", "Count", "System.Int32", OpAccess.Read, null)]), method);
        }
        Assert.NotNull(Body("8B411085C00F94C0C3"));
        Assert.Null(Body("8B411084C00F94C0C3"));
        Assert.Null(Body("8B41103C000F94C0C3"));
        Assert.Null(Body("03411085C00F94C0C3"));
    }

    [Fact]
    public void UseActualParameterBankAndRejectTruncatedValues()
    {
        var type = Compile("""
            class Sample {
                int Count;
                public void Set(int first, float fraction, int second) { }
                public void Run() { }
                public int Read() => Count;
            }
            """).GetTypeByMetadataName("Sample")!;
        IMethodSymbol Method(string name) => type.GetMembers(name).OfType<IMethodSymbol>().Single();
        MethodContract Setter(string bytes)
        {
            var ops = Decoder.Create(64, Convert.FromHexString(bytes), 0x1000).ToArray();
            return MakeContract(ops, fields: [new(ops[^2].IP, "this", "Count", "System.Int32", OpAccess.Write, "arg0")]);
        }
        Assert.Equal(" { this.@Count = @second; }", FieldBody.Prove(Setter("895710C3"), Method("Set"), abi: new SysV()));
        Assert.Equal(" { this.@Count = @first; }", FieldBody.Prove(Setter("895110C3"), Method("Set")));
        Assert.Null(FieldBody.Prove(Setter("0FB6D2895110C3"), Method("Set")));
        Assert.Null(FieldBody.Prove(Setter("30D2895110C3"), Method("Set")));

        CallSite Run(ulong site) => new(site, ["Run"])
        {
            Arguments = [new(0, "receiver", "Sample", new("receiver", "Sample", Origin: "this"))],
            Result = new("System.Void", Register.None, false, null)
        };
        var truncated = Decoder.Create(64, Convert.FromHexString("0FB6D2895110E900100000"), 0x1000).ToArray();
        var forward = MakeContract(truncated, edges: [new("tail call", truncated[^1].NearBranchTarget, [])],
            fields: [new(truncated[1].IP, "this", "Count", "System.Int32", OpAccess.Write, "arg0")],
            calls: [Run(truncated[^1].IP)]);
        Assert.Null(StraightCalls.Prove(forward, Method("Set"), Method));

        string? Read(bool overwrite)
        {
            var ops = Decoder.Create(64, Convert.FromHexString("534883EC204889CBE8001000008B4310" +
                (overwrite ? "C7431000000000" : "") + "4883C4205BC3"), 0x1000).ToArray();
            List<FieldAccess> fields = [new(ops[4].IP, "this", "Count", "System.Int32", OpAccess.Read, null)];
            if (overwrite) fields.Add(new(ops[5].IP, "this", "Count", "System.Int32", OpAccess.Write, "0"));
            return StraightCalls.Prove(MakeContract(ops, fields: [.. fields], calls: [Run(ops[3].IP)]), Method("Read"), Method);
        }
        Assert.NotNull(Read(false));
        Assert.Null(Read(true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BindIntegerArgumentsUsingTheImageAbi(bool comparison)
    {
        var type = Compile("""
            class Sample {
                public static int Read(int first, int second, int third) => 0;
                public int ReadInstance(int first, int second, int third) => 0;
            }
            """).GetTypeByMetadataName("Sample")!;
        var read = type.GetMembers("Read").OfType<IMethodSymbol>().Single();
        var instance = type.GetMembers("ReadInstance").OfType<IMethodSymbol>().Single();
        var trace = new PhysicalMethod([.. Decoder.Create(64, Convert.FromHexString("89D0C3"))], [], true, false);
        var sysv = Abi.For(BinaryFormat.Elf64SysV);
        var win64 = Abi.For(BinaryFormat.Pe64Win64);
        Assert.Equal(" { return unchecked(@third); }", IntegerBody.Prove(trace, 0, read, sysv, comparison));
        Assert.Equal(" { return unchecked(@second); }", IntegerBody.Prove(trace, 0, read, win64, comparison));
        Assert.Equal(" { return unchecked(@second); }", IntegerBody.Prove(trace, 0, instance, sysv, comparison));
        Assert.Equal(" { return unchecked(@first); }", IntegerBody.Prove(trace, 0, instance, win64, comparison));
    }

    [Fact]
    public void OnlyTreatThePropertyBackingFieldDiscardAsAStub()
    {
        var compilation = Compile("""
            using System;
            class Edited {
                int _, field;
                private void Update() { _ += field; throw new NotImplementedException(); }
                public int Value { get { _ = field; throw new NotImplementedException(); } }
            }
            class Sample {
                int field;
                private void Read() { _ = field; throw new NotImplementedException(); }
                public int Other { get { _ = @field; throw new NotImplementedException(); } }
                public int Value {
                    get { _ = field; throw new NotImplementedException(); }
                    set { _ = field; throw new NotImplementedException(); }
                }
            }
            """);
        Assert.DoesNotContain(compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var members = tree.GetRoot().DescendantNodes().Where(n => n is MethodDeclarationSyntax or AccessorDeclarationSyntax);
        var stubs = members.Where(n => StubFiller.IsExactStub(n, model)).ToArray();
        var property = tree.GetRoot().DescendantNodes().OfType<PropertyDeclarationSyntax>().Last();
        Assert.Equal(property.AccessorList!.Accessors.Cast<SyntaxNode>(), stubs);
    }

    [Fact]
    public void FillOnlyExactParameterIdentities()
    {
        var (sample, _) = RepairFixture.Create(31, 36);
        sample.Set(5, 32, 0x2ffff);
        sample.Set(5, 52, 2);
        sample.Set(5, 68, 0xffff);
        sample.Set(10, 0, sample.Name("first"));
        sample.Set(10, 12, sample.Name("second"));
        sample.Read((pe, metadata) =>
        {
            var runtime = new RuntimeTypes(pe, metadata, Registrations.Find(pe, metadata));
            CSharpCompilation Source(string name, string parameters) => Compile(
                $"static class Sample {{ public static int {name}({parameters}) {{ throw new System.NotImplementedException(); }} }}");
            var exact = Source("Read0", "int first, int second");
            var method = exact.GetTypeByMetadataName("Sample")!.GetMembers("Read0").OfType<IMethodSymbol>().Single();
            var candidate = new LiftedStub(0, Small.Key, "Sample", method, runtime.Signature(0), " { return @first; }", null, "T0g");
            int Count(CSharpCompilation source) => StubFiller.Plan(source, [.. source.SyntaxTrees], [candidate], [], metadata, _ => true).Count;
            Assert.Equal(1, Count(exact));
            Assert.Equal(0, Count(Source("Read0", "int second, int first")));
            Assert.Equal(0, Count(Source("Read0", "long first, int second")));
            Assert.Equal(0, Count(Source("Read0", "int first")));
            Assert.Equal(0, Count(Source("Read0<T>", "int first, int second")));
            return 0;
        });
    }

    [Theory]
    [InlineData("498BC0F0480FB1110F94C0C3")]
    [InlineData("498BC07502F0480FB111C3")]
    [InlineData("488BC2F0480FB111C3")]
    [InlineData("498BC0F0480FB111488BC2C3")]
    public void RejectUnprovedCompareExchangeResults(string bytes)
    {
        var sample = new BinarySample();
        Convert.FromHexString(bytes).CopyTo(sample.Image, 512);
        sample.Read((pe, _) =>
        {
            Assert.False(RuntimeExports.IsCompareExchangeHelper(pe, BinarySample.Base + 0x1000, BinarySample.Base + 0x1040, []));
            return 0;
        });
    }

    [Fact]
    public void RequireLoopCarriedPreviousReferenceAndCompareByIdentity()
    {
        var sample = new BinarySample();
        Convert.FromHexString("40534883EC20498BD8498BC0F0480FB111480F45D8E826000000488BC34883C4205BC3").CopyTo(sample.Image, 512);
        sample.Image[512 + 0x40] = 0xc3;
        var type = Compile("""
            class Sample {
                System.Action handlers;
                public event System.Action Changed { add { } remove { } }
            }
            """).GetTypeByMetadataName("Sample")!;
        var field = type.GetMembers("handlers").OfType<IFieldSymbol>().Single();
        var add = ((IEventSymbol)type.GetMembers("Changed").Single()).AddMethod!;
        sample.Read((pe, metadata) =>
        {
            var runtime = new RuntimeTypes(pe, metadata, Registrations.Find(pe, metadata));
            EventProof? Prove(string changes = "")
            {
                var setup = Decoder.Create(64, Convert.FromHexString("5356575541544883EC20488D5910488B3B488BF2"), BinarySample.Base + 0x1100).ToArray();
                var loop = Decoder.Create(64, Convert.FromHexString("488BEF488BCD488BD6E800000000488BD04C8BC5488BCBE800000000488BF8483BFD75DD"),
                    setup[^1].NextIP).ToArray();
                loop[7].NearBranch64 = BinarySample.Base + 0x1000;
                loop[^1].NearBranch64 = loop[0].IP;
                switch (changes)
                {
                    case "combine": loop[1].Op1Register = Register.RBX; break;
                    case "value": loop[2].Op1Register = Register.RBX; break;
                    case "replacement": loop[4].Op1Register = Register.RSI; break;
                    case "comparand": loop[5].Op1Register = Register.RSI; break;
                    case "address": loop[6].Op1Register = Register.RSI; break;
                    case "retry": loop[9].Op1Register = Register.RBX; break;
                    case "carry": loop[8].Op0Register = loop[9].Op0Register = Register.R12; break;
                    case "effect": loop[0] = Decoder.Create(64, Convert.FromHexString("488933"), loop[0].IP).First(); break;
                }
                var exit = Decoder.Create(64, Convert.FromHexString("4883C420415C5D5F5E5BC3"), loop[^1].NextIP).ToArray();
                var contract = MakeContract(setup, fields: [new(setup[^2].IP, "this", "handlers", "System.Action", OpAccess.Read, null)],
                    calls: [new(loop[3].IP, ["Core.dll!System.Delegate::Combine(System.Delegate,System.Delegate)->System.Delegate"]), new(loop[7].IP, [])]) with
                {
                    Blocks = [
                        new(setup[0].IP, setup, [new("next", loop[0].IP, [])]),
                        new(loop[0].IP, loop, [new("taken", loop[0].IP, []), new("otherwise", exit[0].IP, [])]),
                        new(exit[0].IP, exit, [])
                    ]
                };
                return EventBody.Prove(contract, add, pe, BinarySample.Base + 0x1040, [], runtime, null,
                    (_, offset) => offset == 16 ? field : null, (_, _) => null);
            }
            var proof = Assert.IsType<EventProof>(Prove());
            Assert.Contains("while (!global::System.Object.ReferenceEquals(_prev, _cur));", proof.ExplicitBody);
            foreach (string wrong in new[] { "combine", "value", "replacement", "comparand", "address", "retry", "carry", "effect" })
                Assert.Null(Prove(wrong));
            return 0;
        });
    }

    [Fact]
    public void ProveCompareExchangeHelperAndRejectNonCasHelper()
    {
        var sample = new BinarySample();
        // Place mark stub at 0x1040 (ret), real CAS helper at 0x1000, non-CAS helper at 0x1060.
        // 0x1000: push rbx; sub rsp,20h; mov rbx,r8; mov rax,r8; lock cmpxchg [rcx],rdx; cmovne rbx,rax; call 0x1040; mov rax,rbx; add rsp,20h; pop rbx; ret
        // call at 0x1015, next IP = 0x101A, rel = 0x1040 - 0x101A = 0x26
        byte[] casBytes = Convert.FromHexString("40534883EC20498BD8498BC0F0480FB111480F45D8E826000000488BC34883C4205BC3");
        casBytes.CopyTo(sample.Image, 512);
        sample.Image[512 + 0x40] = 0xc3; // mark stub
        // Non-CAS helper at 0x1060: mov rax, rdx; ret
        new byte[] { 0x48, 0x89, 0xd0, 0xc3 }.CopyTo(sample.Image, 512 + 0x60);

        sample.Read((pe, _) =>
        {
            ulong markAddr = BinarySample.Base + 0x1040;
            ulong casAddr = BinarySample.Base + 0x1000;
            ulong nonCasAddr = BinarySample.Base + 0x1060;
            Assert.True(RuntimeExports.IsCompareExchangeHelper(pe, casAddr, markAddr, []));
            Assert.False(RuntimeExports.IsCompareExchangeHelper(pe, nonCasAddr, markAddr, []));
            Assert.False(RuntimeExports.IsCompareExchangeHelper(pe, casAddr, null, []));
            return 0;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectPreBaseFieldWriteOnUnprovedBaseConstructor(bool engineBase)
    {
        var s = new BinarySample();
        int baseName = s.Name(engineBase ? "ScriptableObject" : "UserBase");
        if (engineBase) s.Set(19, 4, s.Name("UnityEngine"));
        int derivedName = s.Name("UserDerived");
        int ctorName = s.Name(".ctor");

        s.Set(19, 0, baseName);
        s.Set(19, 28, 0x181);
        s.Set(19, 32, 0);
        s.Set(19, 36, 0);
        s.Tables[19][64] = 1;
        s.Tables[19][68] = 0;

        int[] derivedType = new int[22];
        derivedType[0] = derivedName;
        derivedType[2] = 5;
        derivedType[3] = -1;
        derivedType[4] = 4;
        derivedType[5] = -1;
        derivedType[6] = -1;
        derivedType[7] = 0x181;
        derivedType[8] = 0;
        derivedType[9] = 1;
        derivedType[16] = 1;
        derivedType[17] = 1;
        derivedType[21] = 0x02000002;
        foreach (int w in derivedType) s.Tables[19].AddRange(BitConverter.GetBytes(w));
        s.Set(20, 12, 2);

        s.Data(272, 8 << 16);
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Level"), 0, 0x04000001));
        s.Word(208, 2); s.Pointer(216, 2300);
        s.Pointer(2300, 2320); s.Pointer(2308, 2324);
        s.Data(2324, 0x10);
        s.Word(224, 2); s.Pointer(232, 2360);
        s.Pointer(2360, 2376); s.Pointer(2368, 2392);
        s.Data(2376, 16, 0, 0, 0);
        s.Data(2392, 24, 0, 0, 0);

        s.Set(5, 0, ctorName); s.Set(5, 8, 3); s.Set(5, 12, 0); s.Set(5, 24, 0x1886); s.Tables[5][30] = 0;
        s.Tables[5].AddRange(BinarySample.Words(ctorName, 1, 3, 0, -1, 0x06000002, 0x1886, 65535));

        s.Word(176, 6); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1920, 1936 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 1 << 16);
        s.Data(1920, 0, 0, 0x12 << 16);
        s.Data(1936, 1, 0, 0x12 << 16);

        s.Word(48, 2); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1020);

        Convert.FromHexString("C7411000000000C3").CopyTo(s.Image, 512);
        // UserDerived::.ctor at 0x1020: mov dword ptr [rcx+10h], 5; jmp 0x1000 (pre-base write on non-pure user base!)
        // mov [rcx+10h], 5 is 7 bytes (0x1020..0x1027); jmp rel32 is 5 bytes (0x1027..0x102C), rel = 0x1000 - 0x102C = -0x2C = 0xFFFFFFD4
        byte[] preBaseCode = [0xc7, 0x41, 0x10, 0x05, 0x00, 0x00, 0x00, 0xe9, 0xd4, 0xff, 0xff, 0xff];
        preBaseCode.CopyTo(s.Image, 512 + 0x20);

        var comp = Compile(engineBase
            ? "namespace UnityEngine { public class ScriptableObject { } } public class UserDerived : UnityEngine.ScriptableObject { public int Level; public UserDerived() { } }"
            : "public class UserBase { public UserBase() { } } public class UserDerived : UserBase { public int Level; public UserDerived() { } }");
        var derivedCtor = comp.GetTypeByMetadataName("UserDerived")!.InstanceConstructors.Single();

        s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            var contract = Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0];
            Assert.Null(ConstructorBody.Prove(contract, derivedCtor, meta, rt));
            return 0;
        });

        Convert.FromHexString("534883EC204889CBE8D3FFFFFFC74310050000004883C4205BC3").CopyTo(s.Image, 512 + 0x20);
        s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            var contract = Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0];
            Assert.Equal(new ConstructorBody(" : base()", " { this.@Level = 5; }"), ConstructorBody.Prove(contract, derivedCtor, meta, rt));
            return 0;
        });

        // Pure tail-call with zero pre-base writes on UserBase IS safe!
        // xor edx, edx; jmp 0x1000 (rel = 0x1000 - 0x1027 = -0x27 = 0xFFFFFFD9)
        Array.Clear(s.Image, 512 + 0x20, 16);
        new byte[] { 0x31, 0xd2, 0xe9, 0xd9, 0xff, 0xff, 0xff }.CopyTo(s.Image, 512 + 0x20);
        s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            var contract = Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0];
            var proved = ConstructorBody.Prove(contract, derivedCtor, meta, rt);
            Assert.NotNull(proved);
            Assert.Equal(" : base()", proved!.Initializer);
            Assert.Equal(" { }", proved.Body);
            var narrowed = Decoder.Create(64, Convert.FromHexString("0FB6D2E9D8FFFFFF"), contract.Entry).ToArray();
            var bad = contract with
            {
                Blocks = [new(contract.Entry, narrowed, contract.Blocks[0].Edges)],
                Calls = [contract.Calls[0] with { Site = narrowed[1].IP }]
            };
            Assert.Null(ConstructorBody.Prove(bad, derivedCtor, meta, rt));
            return 0;
        });
    }

    [Theory]
    [InlineData("float", "System.Single", "F30F100500000000F30F114110C3", float.NegativeInfinity)]
    [InlineData("double", "System.Double", "F20F100500000000F20F114110C3", double.NaN)]
    public void RejectNonFiniteRipRelativeConstructorDefaults(string type, string nativeType, string code, double value)
    {
        var ctor = Compile($"public class Widget {{ public {type} Limit; }}")
            .GetTypeByMetadataName("Widget")!.InstanceConstructors.Single();
        var ops = Decoder.Create(64, Convert.FromHexString(code), 0x1000).ToArray();
        int width = ops[0].MemorySize.GetSize();
        string? Prove(double number)
        {
            ulong bits = width == 4 ? BitConverter.SingleToUInt32Bits((float)number) : BitConverter.DoubleToUInt64Bits(number);
            var contract = MakeContract(ops,
                fields: [new(ops[1].IP, "this", "Limit", nativeType, OpAccess.Write, null) { DeclaringType = "Widget" }],
                literals: [new(ops[0].IP, width, bits, Slice.Immediate(nativeType, bits, width)!)]);
            return FieldBody.Prove(contract, ctor);
        }
        Assert.NotNull(Prove(1.5));
        Assert.Null(Prove(value));
    }

    [Fact]
    public void LiftTypedDefaultsWhenTheObjectConstructorIsInlined()
    {
        var type = Compile("""
            public enum Mode { Active = 7 }
            public class Widget {
                public readonly bool Ready;
                public float Scale;
                public double Limit;
                public Mode State;
                public string Label;
                public int Unchanged;
            }
            """).GetTypeByMetadataName("Widget")!;
        var ctor = type.InstanceConstructors.Single();
        var ops = Decoder.Create(64, Convert.FromHexString(
            "C6411001" + "C741140000003F" + "48B80000000000000440" + "48894118" +
            "C7412007000000" + "488B0500000000" + "48894128" + "4883C128" + "E900000000"), 0x1000).ToArray();
        FieldAccess Store(int index, string name, string fieldType) =>
            new(ops[index].IP, "this", name, fieldType, OpAccess.Write, null) { DeclaringType = "Widget" };
        var contract = MakeContract(ops, edges: [new("tail call", ops[^1].NearBranchTarget, [])],
            fields: [Store(0, "Ready", "System.Boolean"), Store(1, "Scale", "System.Single"),
                Store(3, "Limit", "System.Double"), Store(4, "State", "Mode"), Store(6, "Label", "System.String")],
            calls: [new(ops[^1].IP, []) { IsRuntimeHelper = true, RuntimeHelper = "helper il2cpp_gc_wbarrier_mark(this.Label)" }])
            with { Usages = [new(ops[5].IP, new(5, 0, "a\"b"))] };
        Assert.Equal(""" { this.@Ready = true; this.@Scale = 0.5f; this.@Limit = 2.5d; this.@State = (global::Mode)7; this.@Label = "a\"b"; }""",
            FieldBody.Prove(contract, ctor));
        Assert.Null(FieldBody.Prove(contract with { Usages = [] }, ctor));
        var wrongMark = contract.Calls[0] with { RuntimeHelper = "helper il2cpp_gc_wbarrier_mark(this.Other)" };
        Assert.Null(FieldBody.Prove(contract with { Calls = [wrongMark] }, ctor));
        Assert.Null(FieldBody.Prove(contract with { Calls = [new(ops[^1].IP, ["Synthetic.dll!Widget::Run()->System.Void"])] }, ctor));
        Assert.Null(FieldBody.Prove(contract with { Blocks = [.. contract.Blocks, new(0x2000, [], [])] }, ctor));
    }

    [Fact]
    public void AcceptProvenConstructorWithoutPublishingMissingAttributesAndRejectExtraInitializer()
    {
        var sample = new BinarySample();
        sample.Set(19, 0, sample.Name("Sample"));
        sample.Set(19, 28, 0x100001);
        sample.Set(5, 0, sample.Name(".ctor"));
        sample.Set(5, 24, 0x1886);
        sample.Data(272, 1 << 16);
        sample.Tables[19][68] = 1;
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("Count"), 3, 0x04000001));
        sample.Word(176, 4);
        sample.Pointer(360, 912);
        sample.Data(912, 0, 0, (8 << 16) | 6);
        sample.Pointer(280, 960);
        sample.Data(960, 16);
        sample.Data(304, 24, 0, 0, 0);
        Convert.FromHexString("C741102A000000C3").CopyTo(sample.Image, 512);
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            string refs = Path.Combine(AppContext.BaseDirectory, "reference");
            string dummy = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(binary)!, "dummy")).FullName;
            var declaration = CSharpCompilation.Create("Sample",
                [CSharpSyntaxTree.ParseText("[assembly: System.CLSCompliant(true)] public class Sample { public int Count; public Sample() { } }")],
                [MetadataReference.CreateFromFile(Path.Combine(refs, "System.Runtime.dll"))],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Assert.True(declaration.Emit(Path.Combine(dummy, "Sample.dll")).Success);
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference", refs, "--dummy", dummy, "--out", work];
            Assert.Equal(0, Program.Main(["scaffold", .. args]));
            string path = Directory.GetFiles(Path.Combine(work, "src", "Sample.dll"), "*.cs").Single();
            string original = File.ReadAllText(path);
            Assert.Contains("NotImplementedException", original);
            Report Report() => Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            foreach (bool fill in new[] { false, true })
            {
                File.WriteAllText(path, original);
                Assert.Equal(2, Program.Main(fill ? ["lift", "--fill-stubs", .. args] : ["lift", .. args]));
                Assert.Contains("this.@Count = 42;", File.ReadAllText(path));
                var report = Report();
                Assert.Equal(0, report.Passed);
                var review = Assert.Single(report.Items, i => i.Method == Small.Key);
                Assert.Empty(review.Findings);
                Assert.Equal([BodyParity.DeclarationObligation], review.Unresolved);

                Assert.False(Directory.Exists(Path.Combine(work, "verified")));
            }

            string changed = original.Insert(original.LastIndexOf('}'), "private int extra = 1;");
            File.WriteAllText(path, changed);
            Assert.Equal(2, Program.Main(["lift", "--fill-stubs", .. args]));
            Assert.Equal(changed, File.ReadAllText(path));
            Assert.Contains(Report().Items, i => i.Method == Small.Key && i.Unresolved.Any(u => u.Contains("Prove the return paths")));
            return 0;
        });
    }

    [Fact]
    public void KeepProvenReturnWhenAssemblyPublicationIsPending()
    {
        var (sample, _) = RepairFixture.Create(31, 36);
        sample.Files((binary, metadata) =>
        {
            string work = Path.Combine(Path.GetDirectoryName(binary)!, "work");
            string[] args = ["--binary", binary, "--metadata", metadata, "--reference",
                Path.Combine(AppContext.BaseDirectory, "reference"), "--out", work];
            Assert.Equal(0, Program.Main(["scaffold", .. args]));
            string path = Directory.GetFiles(Path.Combine(work, "src", "Sample.dll"), "*.cs").Single();
            string original = File.ReadAllText(path);
            File.WriteAllText(path, original.Insert(original.LastIndexOf('}'), "static DoubleConstReturnSample() { }"));
            const string key = "Sample.dll!0x06000004";
            Assert.Equal(2, Program.Main(["lift", "--tier", "0", "--fill-stubs", "--method", key, .. args]));
            Assert.Contains("return 3;", File.ReadAllText(path));
            var review = Assert.Single(Reports.Load<Report>(Path.Combine(work, "needs-review.json")).Items, i => i.Method == key);
            Assert.Empty(review.Findings);
            Assert.Equal(["Check the complete assembly declaration set before publication."], review.Unresolved);
            return 0;
        });
    }

    [Fact]
    public void KeepUnresolvedNativeEffectsOpenAfterAnExpressionMatch()
    {
        var contract = MakeContract(Decoder.Create(64, new byte[] { 0xc3 }, 0x1000).ToArray(),
            unknowns: [new(0x1000, "unresolved memory access"), new(0x1000, "unresolved call")]);
        Assert.Equal(["unresolved memory access", "unresolved call"], OpenEvidence.For(contract, false, provenBody: true));
    }

    [Fact]
    public void FillStubsPreservesManualEditsCommentsAndMultiFilePartialClasses()
    {
        var (sample, _) = RepairFixture.Create(31, 36, loop: false, table: false, renumber: false);
        sample.Files((pe, metadata) =>
        {
            string root = Path.GetDirectoryName(pe)!;
            string workspace = Path.Combine(root, "work");
            string refs = Path.Combine(AppContext.BaseDirectory, "reference");

            // Validation: --fill-stubs without existing src fails with exit 1
            Assert.Equal(1, Program.Main(["lift", "--tier", "0", "--fill-stubs", "--binary", pe, "--metadata", metadata, "--reference", refs, "--out", workspace]));
            // Validation: --fill-stubs with --tier 1 fails with exit 1
            Assert.Equal(1, Program.Main(["lift", "--tier", "1", "--fill-stubs", "--chat-client", "ollama", "--model", "m", "--binary", pe, "--metadata", metadata, "--reference", refs, "--out", workspace]));

            // Scaffold first
            Assert.Equal(0, Program.Main(["scaffold", "--binary", pe, "--metadata", metadata, "--reference", refs, "--out", workspace]));

            string srcDir = Path.Combine(workspace, "src", "Sample.dll");
            string primaryPath = Directory.GetFiles(srcDir, "*.cs").Single();
            string originalText = File.ReadAllText(primaryPath);

            // Manually edit the primary file: add a using directive, add a comment, mark class partial,
            // recover Read2 by hand with a custom comment, and move Read3 (still a stub!) + Read4 (recovered!) into a sibling partial file.
            var parsed = CSharpSyntaxTree.ParseText(originalText);
            var rootNode = parsed.GetRoot();
            var read2 = rootNode.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Read2");
            var read3 = rootNode.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Read3");
            var read4 = rootNode.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Read4");

            string nsLine = originalText.Split('\n').FirstOrDefault(l => l.StartsWith("namespace ", StringComparison.Ordinal)) ?? "";
            var classDecl = rootNode.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().First();
            string typeName = classDecl.Identifier.Text;
            string mods = classDecl.Modifiers.ToString();

            string editedPrimary = "// Hand-edited header comment\nusing System;\n" +
                originalText
                    .Replace(mods + " class " + typeName, mods + " partial class " + typeName)
                    .Replace(read2.ToString(), "public static int @Read2()\n    {\n        // Custom manual recovery comment\n        return 2;\n    }")
                    .Replace(read3.ToString(), "")
                    .Replace(read4.ToString(), "");
            File.WriteAllText(primaryPath, editedPrimary);

            string partialPath = Path.Combine(srcDir, "Sample.Part2.cs");
            string partialBefore = "// Companion partial file\n" +
                (nsLine.Length == 0 ? "" : nsLine + "\n") +
                mods + " partial class " + typeName + "\n" +
                """
                {
                    public static int @Read3()
                    {
                        // Keep this note inside the stub.
                        throw new global::System.NotImplementedException(); // And this one.
                    }

                    public static int @Read4()
                    {
                        // Already recovered in partial file
                        return 4;
                    }
                }
                """;
            File.WriteAllText(partialPath, partialBefore);

            // Run incremental lift --tier 0 --fill-stubs
            int fillExit = Program.Main(["lift", "--tier", "0", "--fill-stubs", "--binary", pe, "--metadata", metadata, "--reference", refs, "--out", workspace]);
            Assert.Equal(2, fillExit); // 2 complex methods remain open

            // Verify companion partial file still exists, was not merged/deleted, kept Read4 untouched, and filled ONLY Read3!
            Assert.True(File.Exists(partialPath));
            string partialAfter = File.ReadAllText(partialPath);
            Assert.Contains("// Companion partial file", partialAfter);
            Assert.Contains("// Already recovered in partial file", partialAfter);
            Assert.Contains("return 4;", partialAfter);
            Assert.Contains("return 3;", partialAfter);
            Assert.Contains("// Keep this note inside the stub.", partialAfter);
            Assert.Contains("// And this one.", partialAfter);
            Assert.DoesNotContain("NotImplementedException", partialAfter);

            // Verify primary file kept header comment, using directive, manual Read2 body, and filled the other Tier-0 stubs!
            string primaryAfter = File.ReadAllText(primaryPath);
            Assert.Contains("// Hand-edited header comment", primaryAfter);
            Assert.Contains("using System;", primaryAfter);
            Assert.Contains("// Custom manual recovery comment", primaryAfter);
            Assert.Contains("return 5;", primaryAfter);

            // Verify full `verify` reports 0 parity findings!
            var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            Assert.Equal(0, report.Items.Sum(i => i.Findings.Length));
            return 0;
        });
    }
}

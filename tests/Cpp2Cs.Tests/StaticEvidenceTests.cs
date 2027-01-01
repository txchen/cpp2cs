using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    static (MethodContract Contract, CilBody Body) CandidateBody(PEReader pe, string name)
    {
        var handle = MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff);
        var reader = pe.GetMetadataReader();
        var decoded = CilBody.Read(pe.GetMethodBody(reader.GetMethodDefinition(handle).RelativeVirtualAddress), reader);
        return (CilContract.Read(pe, handle, decoded: decoded), decoded);
    }

    static Instruction[] DecodeAt(ulong address, string hex)
    {
        var decoder = Decoder.Create(64, Convert.FromHexString(hex));
        decoder.IP = address;
        return [.. decoder];
    }

    static BoundArgument Instance(string origin) => new(0, "receiver", "Sample", new("receiver", "Sample", Origin: origin));

    [Theory]
    [InlineData("this", "Meter", "Scale", "System.Single", "1.25f", "Scale = 1.25f;")]
    [InlineData("arg0", "Counter", "Count", "System.Int32", "0", "c.Count = 0;")]
    public void MatchedCallWithIncompleteBodyDoesNotHideExtraStore(string origin, string owner, string field, string type, string value, string fix)
    {
        using var pe = Compile($$"""
            class Meter { protected float Scale; protected void Poll() { try { Scale++; } catch {} } }
            class Counter { public int Count; public void Visit() { try { Count++; } catch {} } }
            class Sample : Meter {
                void Broken(Counter c) { Poll(); c.Visit(); }
                void Fixed(Counter c) { Poll(); c.Visit(); {{fix}} }
            }
            """);
        var native = Body(1) with
        {
            Calls = CandidateBody(pe, "Broken").Contract.Calls,
            Fields = [new(128, origin, field, type, OpAccess.Write, value) { DeclaringType = owner }]
        };
        Finding[] Check(string name) => FieldParity.Compare(native, 128, pe, Token(pe, name));
        Assert.Equal("FIELD_WRITE_MISSING", Assert.Single(Check("Broken")).Code);
        Assert.Empty(Check("Fixed"));
    }

    [Theory]
    [InlineData("Poll();")]
    [InlineData("Forward(other);")]
    [InlineData("(flag ? this : other).Poll();")]
    public void IncompleteReceiverStoreProofNeedsDistinctMatchedCalls(string extra)
    {
        using var pe = Compile($$"""
            class Meter { protected float Scale; }
            class Sample : Meter {
                void Check() { try { Scale++; } catch {} }
                protected virtual void Poll() { Scale = 2; }
                void Forward(Sample other) { other.Poll(); }
                void Original(Sample other) { Check(); }
                void Edited(Sample other, bool flag) { Check(); {{extra}} }
            }
            """);
        var original = CandidateBody(pe, "Original").Contract;
        var edited = CandidateBody(pe, "Edited").Contract;
        var poll = edited.Calls.Last() with { Arguments = [Instance("arg0")] };
        var native = Body(1) with
        {
            Calls = extra == "Forward(other);" ? original.Calls : [.. original.Calls, poll],
            Fields = [new(128, "this", "Scale", "System.Single", OpAccess.Write, "2f") { DeclaringType = "Meter" }]
        };
        Assert.Empty(FieldParity.Compare(native, 128, pe, Token(pe, "Edited")));
    }

    [Fact]
    public void ExtraCallOnTheSameReceiverCannotReuseAMatchedSite()
    {
        using var pe = Compile("""
            class Meter { protected float Scale; }
            class Sample : Meter {
                void Check() { try { Scale++; } catch {} }
                protected virtual void Poll() { Scale = 2; }
                void Edited() { Check(); Poll(); Poll(); }
            }
            """);
        var native = Body(1) with
        {
            Calls = CandidateBody(pe, "Edited").Contract.Calls[..2],
            Fields = [new(128, "this", "Scale", "System.Single", OpAccess.Write, "2f") { DeclaringType = "Meter" }]
        };
        Assert.Empty(FieldParity.Compare(native, 128, pe, Token(pe, "Edited")));
    }

    [Fact]
    public void BaseInitializerIsNotAMissingDerivedStore()
    {
        using var pe = Compile("class Meter { protected float scale = 1f; } class Sample : Meter {}");
        var reader = pe.GetMetadataReader();
        var ctor = reader.MethodDefinitions.Single(h => new CallNames(reader).Method(h)!.Contains("!Sample::.ctor(", StringComparison.Ordinal));
        int token = MetadataTokens.GetToken(ctor);
        var native = Body(token) with
        {
            Fields = [new(128, "this", "scale", "System.Single", OpAccess.Write, "1f") { DeclaringType = "Meter" }]
        };
        Assert.Empty(FieldParity.Compare(native, 128, pe, token));
    }

    [Fact]
    public void BooleanUsesLowByteAtEachNormalExit()
    {
        var native = TwoParameters("85D17403B001C330C0C3", 2, 8);
        using var pe = Compile("""
            class Sample {
                static bool Broken(int a, int b) => true;
                static bool Fixed(int a, int b) { if ((a & b) != 0) { Touch(); return true; } return false; }
                static void Touch() {}
            }
            """);
        Assert.Equal("BOOL_RETURN_MISMATCH", Assert.Single(ReturnParity.Compare(native, CandidateBody(pe, "Broken").Contract)).Code);
        var fixedBody = CandidateBody(pe, "Fixed").Contract;
        Assert.Equal(["0", "1"], fixedBody.Returns.Select(r => r.Value).Order());
        Assert.Empty(ReturnParity.Compare(native, fixedBody));
        Assert.Empty(ReturnParity.Compare(TwoParameters("85D17403B001C30F94C0C3", 2, 8), CandidateBody(pe, "Broken").Contract));
    }

    [Fact]
    public void InlinedClickEventRequiresRegistrationOnButton()
    {
        const string listener = "UnityEngine.CoreModule.dll!UnityEngine.Events.UnityEvent::AddListener(UnityEngine.Events.UnityAction)->System.Void";
        const string button = "UnityEngine.UI.Button";
        var root = new FieldAccess(128, "this", "Apply", button, OpAccess.Read, null) { DeclaringType = "Sample" };
        var click = new FieldAccess(130, "this.Apply", "m_OnClick", button + "+ButtonClickedEvent", OpAccess.Read, null) { DeclaringType = button };
        var registration = new CallSite(140, [listener]) { Arguments = [Instance("this.Apply.m_OnClick")], Result = new("System.Void", Register.None, false, null) };
        var native = Body(1) with { Fields = [root, click], Calls = [registration] };
        var cil = Body(1) with { Fields = [root] };
        Assert.Equal("BUTTON_LISTENER_MISSING", Assert.Single(ComponentParity.Compare(native, cil, new HashSet<string>(), 128)).Code);
        var helper = new CallSite(3, ["Example.dll!Sample::Connect()->System.Void"]) { Arguments = [Instance("this")] };
        foreach (bool complete in new[] { true, false })
            Assert.Empty(ComponentParity.Compare(native, cil with { Calls = [helper] }, new HashSet<string>(), 128, complete));
        Assert.Empty(ComponentParity.Compare(native, cil with { Calls = [registration] }, new HashSet<string> { listener }, 128, false));
        Assert.Empty(ComponentParity.Compare(native with { Fields = [root, click with { Receiver = "this.Cancel" }] }, cil, new HashSet<string>(), 128, false));
    }

    [Fact]
    public void OnlyMatchedCallsCanHideIncompleteListenerBodies()
    {
        using var pe = Compile("""
            namespace UnityEngine.UI { public class Button { public bool Active; } }
            class Sample {
                UnityEngine.UI.Button Apply;
                protected virtual void Connect() {}
                void Check() { try { Apply.Active = true; } catch {} }
                void Forward() { Connect(); }
                bool Broken() { Check(); return Apply.Active; }
                bool Unknown() { Check(); Forward(); return Apply.Active; }
            }
            """);
        var direct = CandidateBody(pe, "Broken").Contract;
        var native = Body(1) with
        {
            Fields = [direct.Fields.First(f => f.Field == "Apply"),
                new(130, "this.Apply", "m_OnClick", "UnityEngine.UI.Button+ButtonClickedEvent", OpAccess.Read, null) { DeclaringType = "UnityEngine.UI.Button" }],
            Calls = [.. direct.Calls, new(140, ["UnityEngine.CoreModule.dll!UnityEngine.Events.UnityEvent::AddListener(UnityEngine.Events.UnityAction)->System.Void"])
                { Arguments = [Instance("this.Apply.m_OnClick")], Result = new("System.Void", Register.None, false, null) }]
        };
        Finding[] Check(string method) => IlCalls.Compare(native, 0, pe, Token(pe, method), originalMethod: _ => true);
        Assert.Contains(Check("Broken"), f => f.Code == "BUTTON_LISTENER_MISSING");
        Assert.DoesNotContain(Check("Unknown"), f => f.Code == "BUTTON_LISTENER_MISSING");
    }

    [Fact]
    public void StackSingleZeroIsNotAFieldArgument()
    {
        using var pe = Compile("""
            class Sample {
                float delay;
                void Send(int a, int b, int c, float wait) {}
                void Broken() => Send(1, 2, 3, delay);
                void Fixed() => Send(1, 2, 3, 0f);
            }
            """);
        var frame = new CallFrame();
        var abi = new Win64();
        frame.Step(DecodeAt(125, "0F57D2").Single(), _ => null, null, abi: abi);
        frame.Step(DecodeAt(128, "F30F11542420").Single(), _ => null, null);
        frame.Step(DecodeAt(134, "F30F10CA").Single(), _ => null, null);
        Assert.Equal("scalar", frame.Value(Register.XMM1)?.Kind);
        var value = frame.Argument(abi, 4, true, 4);
        var fixedBody = CandidateBody(pe, "Fixed").Contract;
        var call = Assert.Single(fixedBody.Calls);
        var native = Body(1) with { Calls = [call with { Arguments = [.. call.Arguments.Take(4), call.Arguments[4] with { Value = value }] }] };
        Assert.Equal("CALL_FLOAT_ARG_MISMATCH", Assert.Single(AlignedCallParity.Compare(native, CandidateBody(pe, "Broken").Contract, 0)).Code);
        Assert.Empty(AlignedCallParity.Compare(native, fixedBody, 0));
        var unknown = new CallSite(200, []);
        var broken = CandidateBody(pe, "Broken").Contract;
        var ambiguous = native with { Calls = [.. native.Calls, unknown] };
        Assert.Empty(AlignedCallParity.Compare(ambiguous, broken, 0));
        var site = call.Site;
        var sameTarget = DecodeAt(200, "E800000000").Single();
        sameTarget.NearBranch64 = site + 5;
        ambiguous = ambiguous with { Blocks = [new(site, [.. DecodeAt(site, "E800000000"), sameTarget], [])] };
        Assert.Empty(AlignedCallParity.Compare(ambiguous, broken, 0));
        sameTarget.NearBranch64 += 8;
        ambiguous.Blocks[0].Instructions[1] = sameTarget;
        Assert.Single(AlignedCallParity.Compare(ambiguous, broken, 0));
        frame.Step(DecodeAt(134, "C644242101").Single(), _ => null, null, abi: abi);
        Assert.Null(frame.Argument(abi, 4, true, 4));
    }

    [Fact]
    public void CompareEqualitySetOnSameFieldAcrossBlocks()
    {
        using var pe = Compile("""
            class Sample {
                int state;
                bool Broken() => state == 3;
                bool Negative() => state == -1;
                void BeforeHandler() {
                    if (state != 3) return;
                    try { Touch(); } catch {}
                }
                void InsideHandler() {
                    try { if (state == 3) Touch(); } catch {}
                }
                static void Touch() {}
                bool Helper() => state == 3 || More();
                protected virtual bool More() => state == 12;
                bool Fixed() => state == 3 || state == 12;
            }
            """);
        var native = Body(1) with
        {
            Fields = [new(128, "this", "state", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample", StorageType = "System.Int32" }],
            Blocks = [
                new(128, DecodeAt(128, "8B411083F8037507"), [new("taken", 143, []), new("otherwise", 136, [])]),
                new(136, DecodeAt(136, "BF01000000EB07"), [new("goto", 150, [])]),
                new(143, DecodeAt(143, "83F80C400F94C7"), [new("next", 150, [])]),
                new(150, DecodeAt(150, "4084FF7501"), [new("taken", 156, []), new("otherwise", 155, [])])
            ]
        };
        Finding[] Check(string name)
        {
            var (cil, body) = CandidateBody(pe, name);
            return [.. FieldGuardParity.EqualitySet(native, cil, body, 128)];
        }
        Assert.Equal("FIELD_ID_COMPARE_MISSING", Assert.Single(Check("Broken")).Code);
        Assert.Empty(Check("Fixed"));
        Assert.Empty(Check("Helper"));
        var (cil, body) = CandidateBody(pe, "Broken");
        Assert.Empty(FieldGuardParity.EqualitySet(native, cil with { OpaqueHandler = true }, body, 128));
        var before = CandidateBody(pe, "BeforeHandler");
        var inside = CandidateBody(pe, "InsideHandler");
        Assert.Empty(Check("InsideHandler"));
        Assert.Empty(FieldGuardParity.EarlyEqualityExit(native, inside.Contract, inside.Body, 128));
        Assert.Empty(Check("BeforeHandler"));
        Assert.Single(FieldGuardParity.EarlyEqualityExit(native, before.Contract, before.Body, 128));
        native.Blocks[0] = native.Blocks[0] with { Instructions = DecodeAt(128, "8B411083F8FF7507") };
        Assert.Contains("-1 or 12", Assert.Single(Check("Negative")).Expected);
    }

    [Fact]
    public void CallResultScaleNeedsMatchedConsumerOrReturn()
    {
        using var pe = Compile("""
            class Sample {
                float factor;
                static float Read() => 1;
                static float Base() => 2;
                void Apply(float value) {}
                void Broken() => Apply(Read() * factor);
                void Fixed() => Apply(Read() * 7f * factor);
                float Raw() => Base() + Read();
                float Scaled() => (Base() + Read()) / 8f;
            }
            """);
        var broken = CandidateBody(pe, "Broken").Contract;
        var raw = CandidateBody(pe, "Raw").Contract;
        var product = DecodeAt(128, "E800000000F30F590500000000F30F5943100F28C8E800000000");
        var sum = DecodeAt(160, "E800000000F30F58C6F30F590500000000C3");
        var input = broken.Calls[0];
        MethodContract Native(Instruction[] ops, CallSite[] calls, ulong site, double scale) => Body(1) with
        {
            Blocks = [new(ops[0].IP, ops, [])], Calls = calls,
            ArithmeticOps = [new(site, "float-const", "muldiv", "mul", "", scale, 0, Managed.Number(scale))]
        };
        var argument = Native(product, [input with { Site = 128 }, broken.Calls[1] with { Site = product[^1].IP }], product[1].IP, 7) with
        {
            Fields = [broken.Fields.Single() with { Site = product[2].IP }]
        };
        var result = Native(sum, [raw.Calls[0] with { Site = 140 }, input with { Site = 160 }], sum[2].IP, 0.125) with
        {
            Returns = [new(sum[^1].IP, "System.Single", null)]
        };
        Finding[] Check(MethodContract native, string name)
        {
            var (cil, body) = CandidateBody(pe, name);
            return [.. ScalarMathParity.MissingScale(native, cil, body, 128, new Win64())];
        }
        Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(Check(argument, "Broken")).Code);
        Assert.Empty(Check(argument, "Fixed"));
        var sysvProduct = DecodeAt(128, "E800000000F30F590500000000F30F594310E800000000");
        var sysv = argument with
        {
            Blocks = [new(128, sysvProduct, [])],
            Calls = [argument.Calls[0], argument.Calls[1] with { Site = sysvProduct[^1].IP }]
        };
        var body = CandidateBody(pe, "Broken").Body;
        Assert.Single(ScalarMathParity.MissingScale(sysv, broken, body, 128, new SysV()));
        Assert.Empty(Check(sysv, "Broken"));
        Assert.Empty(ScalarMathParity.MissingScale(argument, broken, body, 128, new SysV()));
        Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(Check(result, "Raw")).Code);
        Assert.Empty(Check(result, "Scaled"));
    }

    [Fact]
    public void PredicateSelectsSpriteAtSharedSetter()
    {
        using var pe = Compile("""
            namespace UnityEngine {
                public class Sprite {}
                namespace UI { public class Image { public Sprite sprite { get; set; } } }
            }
            class Sample {
                UnityEngine.Sprite lit, dim;
                void Broken(string key, UnityEngine.UI.Image image) => image.sprite = key == "on" ? dim : lit;
                void Fixed(string key, UnityEngine.UI.Image image) => image.sprite = key == "on" ? lit : dim;
                void Other(string key, UnityEngine.UI.Image image) => image.sprite = key == "off" ? dim : lit;
            }
            """, "UnityEngine.UI");
        var fixedBody = CandidateBody(pe, "Fixed").Contract;
        var test = fixedBody.Calls[0] with { Site = 128, Candidates = ["mscorlib.dll!System.String::CompareTo(System.String)->System.Int32"] };
        BasicBlock[] blocks = [
            new(128, DecodeAt(128, "E80000000085C07406"), [new("taken", 143, []), new("otherwise", 137, [])]),
            new(137, DecodeAt(137, "488B5310EB04"), [new("goto", 147, [])]),
            new(143, DecodeAt(143, "488B5318"), [new("next", 147, [])]),
            new(147, DecodeAt(147, "E800000000C3"), [])
        ];
        var native = Body(1) with
        {
            Calls = [test, fixedBody.Calls[1] with { Site = 147 }],
            Fields = [.. fixedBody.Fields.Select(f => f with { Site = f.Field == "lit" ? 143ul : 137ul })],
            Blocks = blocks,
            Flow = [.. blocks.Select(b => new ContractBlock(b.Start, [.. b.Instructions.Select(i => i.IP)], b.Edges))]
        };
        Finding? Check(string name)
        {
            var (cil, body) = CandidateBody(pe, name);
            return BranchPolarityParity.SpriteChoice(native, cil, body, 128, new Win64());
        }
        Assert.Equal("BRANCH_POLARITY_MISMATCH", Check("Broken")?.Code);
        Assert.Null(Check("Fixed"));
        Assert.Null(Check("Other"));
        blocks[1] = blocks[1] with { Instructions = DecodeAt(137, "488B7310EB04") };
        blocks[2] = blocks[2] with { Instructions = DecodeAt(143, "488B7318") };
        Assert.Null(Check("Broken"));
        var (broken, decoded) = CandidateBody(pe, "Broken");
        Assert.NotNull(BranchPolarityParity.SpriteChoice(native, broken, decoded, 128, new SysV()));
    }

    [Fact]
    public void PositionWritesAreSeparatedByMatchedEffectAndReadback()
    {
        const string transform = "UnityEngine.CoreModule.dll!UnityEngine.Component::get_transform()->UnityEngine.Transform";
        const string setter = "UnityEngine.CoreModule.dll!UnityEngine.Transform::set_position(UnityEngine.Vector3)->System.Void";
        const string getter = "UnityEngine.CoreModule.dll!UnityEngine.Transform::get_position()->UnityEngine.Vector3";
        CallSite Call(ulong site, string name, string origin) => new(site, [name])
        {
            Arguments = [Instance(origin)], Result = new(name.Split("->")[1], Register.None, false, null)
        };
        var effect = Call(130, "Example.dll!Sample::Refresh()->System.Void", "this");
        var native = Body(1) with
        {
            CompleteExtent = false, Fragments = [new(0, 10, 0)],
            Calls = [Call(128, transform, "this"), Call(129, setter, "result:80"), effect,
                Call(131, transform, "this"), Call(132, getter, "result:83"), Call(133, setter, "result:83")],
            Flow = [new(128, [128, 129, 130, 131, 132, 133], [])]
        };
        var cil = Body(1) with { Calls = [Call(1, transform, "this"), Call(2, setter, "call:1"), effect] };
        Assert.Equal("CALLEE_MISSING", CallMultiplicity.PositionReadback(native, cil, 128)?.Code);
        Assert.Null(CallMultiplicity.PositionReadback(native, cil with { Calls = [.. cil.Calls, Call(134, setter, "call:1")] }, 128));
        var helper = Call(3, "Example.dll!Sample::Move()->System.Void", "this");
        var delegated = cil with { Calls = [.. cil.Calls, helper] };
        Assert.Null(CallMultiplicity.PositionReadback(native, delegated, 128));
        var edge = new ExpansionSite(delegated, 3, default, helper.Candidates[0]);
        var nested = Body(2) with { Calls = [Call(1, setter, "call:0")] };
        CilBody body = new([], [], []);
        ExpandedBody[] Expand() => [new([], delegated, [], body, [], []), new([edge], nested, [], body, [], [])];
        Assert.Null(CallMultiplicity.PositionReadback(native, delegated, 128, Expand));
        nested = nested with { Calls = [] };
        Assert.NotNull(CallMultiplicity.PositionReadback(native, delegated, 128, Expand));
        Assert.Null(CallMultiplicity.PositionReadback(native with { Fragments = [new(0, 4, 0)] }, cil, 128));
        Assert.Null(CallMultiplicity.PositionReadback(native, cil with { Calls = [Call(1, transform, "arg0"), .. cil.Calls.Skip(1)] }, 128));
    }

    [Fact]
    public void MissingBoundTransformsNeedMatchedInputs()
    {
        const string get = "Example.dll!Sample::get_Text()->System.String";
        const string set = "Example.dll!Sample::set_Text(System.String)->System.Void";
        const string count = "Example.dll!Sample::Count()->System.Int32";
        const string min = "UnityEngine.CoreModule.dll!UnityEngine.Mathf::Min(System.Int32,System.Int32)->System.Int32";
        const string slice = "mscorlib.dll!System.String::Substring(System.Int32,System.Int32)->System.String";
        BoundArgument Integer(int slot, ulong value) => new(slot, "number", "System.Int32", new("integer", Managed.Number(value), value));
        var read = new CallSite(128, [get]) { Arguments = [Instance("this.label")] };
        var write = new CallSite(127, [set]) { Arguments = [Instance("this.label"), new(1, "value", "System.String", null)] };
        var number = new CallSite(140, [count]) { Result = new("System.Int32", Register.EAX, false, null) };
        var cut = new CallSite(129, [slice]) { Arguments = [Instance("result:80"), Integer(1, 0), Integer(2, 4)] };
        var limit = new CallSite(141, [min]) { Arguments = [Integer(0, 72), new(1, "b", "System.Int32", new("index offset", "+1", Origin: "result:8C"))] };
        var native = Body(1) with
        {
            Calls = [write, read, cut, write with { Site = 130, Arguments = [Instance("this.label"), new(1, "value", "System.String", new("receiver", "System.String", Origin: "result:81"))] }, number, limit]
        };
        var format = new CallSite(142, ["mscorlib.dll!System.Int32::ToString()->System.String"])
        {
            Arguments = [new(0, "receiver", "System.Int32", new("buffer", "System.Int32") { IntegerValue = new("result", count, Origin: "call:140") })]
        };
        var broken = Body(1) with { Calls = [write, number, format] };
        Assert.Null(IlCalls.MissingTransform(limit, min, native, broken with { Calls = [write, number] }, []));
        Assert.Contains("(0, 4)", IlCalls.MissingTransform(cut, slice, native, broken, []));
        Assert.Contains("72", IlCalls.MissingTransform(limit, min, native, broken, []));
        Assert.Null(IlCalls.MissingTransform(cut, slice, native, native, [slice, min]));
        Assert.Null(IlCalls.MissingTransform(limit, min, native, native, [slice, min]));
    }

    [Fact]
    public void MissingFieldFeedsOrderedStringCalls()
    {
        var field = new FieldAccess(129, "this", "Style", "Format", OpAccess.Read, null) { DeclaringType = "Sample" };
        CallSite Stage(ulong site, string name, string source, params BoundArgument[] extra) =>
            new(site, [$"Example.dll!Format::{name}(System.String)->System.String"])
            {
                Result = new("System.String", Register.RAX, false, null),
                Arguments = [new BoundArgument(0, "value", "System.String", new("receiver", "System.String", Origin: source)), .. extra]
            };
        var native = Body(1) with
        {
            Fields = [field],
            Calls = [Stage(128, "Expand", "arg0"), Stage(130, "Apply", "result:80", new BoundArgument(1, "style", "Format", new("receiver", "Format", Origin: "this.Style"))),
                Stage(131, "Normalize", "result:82")]
        };
        var broken = Body(1) with { Calls = [Stage(1, "Trim", "arg0")] };
        Assert.Contains("Apply", FieldParity.MissingStringChain(native, broken, field));
        Assert.Null(FieldParity.MissingStringChain(native, native, field));
        var kept = native.Calls[0];
        native.Calls[0] = kept with { Candidates = [kept.Candidates[0] + " slot 4"] };
        Assert.Null(FieldParity.MissingStringChain(native, broken with { Calls = [kept] }, field));
        Assert.Null(FieldParity.MissingStringChain(native, broken, field with { Field = "Alternate" }));
    }
}

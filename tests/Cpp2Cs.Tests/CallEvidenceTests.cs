using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Fact]
    public void CheckExplicitStorageAndInlinedGettersAgainstTheActualAccess()
    {
        using var pe = Compile("""
            class Sample {
                int size, other;
                public int Size { get => size; set => size = value; }
                public int Other => other;
                int Read() => Size;
                int Wrong() => Other;
                int WrongReceiver(Sample next) => next.Size;
                void Write(int value) => Size = value;
                void WrongTarget(Sample next, int value) => next.Size = value;
                void Drop(int value) => other = value;
            }
            """);
        Finding[] Check(string method, OpAccess access, string field = "<Size>k__BackingField") =>
            FieldParity.Compare(Body(1) with { Fields = [new FieldAccess(128, "this", field, "System.Int32", access, null) { DeclaringType = "Sample" }] },
                128, pe, Token(pe, method));
        Assert.Empty(Check("Read", OpAccess.Read));
        Assert.Empty(Check("Read", OpAccess.Read, "size"));
        Assert.Empty(Check("Write", OpAccess.Write));
        Assert.Equal("FIELD_MISSING", Assert.Single(Check("Wrong", OpAccess.Read)).Code);
        Assert.Equal("FIELD_MISSING", Assert.Single(Check("WrongReceiver", OpAccess.Read)).Code);
        Assert.Equal("FIELD_WRITE_MISSING", Assert.Single(Check("Drop", OpAccess.Write)).Code);
        Assert.Equal("FIELD_WRITE_MISSING", Assert.Single(Check("WrongTarget", OpAccess.Write)).Code);
        Assert.Equal("FIELD_WRITE_MISSING", Assert.Single(Check("Read", OpAccess.Write)).Code);
    }

    [Fact]
    public void RequireOriginalGetterEvidenceForRenamedStorage()
    {
        using var pe = Compile("""
            class Sample {
                public int Size { get; }
                static int Read(Sample a, Sample b) => a.Size;
            }
            """);
        var read = new FieldAccess(128, "arg0", "length", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" };
        var getter = Body(2) with { Fields = [read with { Receiver = "this" }] };
        Finding[] Check(FieldAccess field) => FieldParity.Compare(Body(1) with { Fields = [field] }, 128, pe, Token(pe, "Read"),
            resolveOriginal: name => name == "Example.dll!Sample::get_Size()->System.Int32" ? getter : null);
        Assert.Empty(Check(read));
        Assert.Single(Check(read with { Receiver = "arg1" }));
        Assert.Single(Check(read with { Field = "width" }));
    }

    [Theory]
    [InlineData("m_text", "text")]
    [InlineData("m_fontColor", "color")]
    public void MatchTextGetterOnTheSameReceiver(string field, string property)
    {
        using var pe = Compile($$"""
            namespace TMPro {
                class Label {
                    public virtual int {{property}} => 0;
                    static int Read(Label a, Label b) => a.{{property}};
                }
            }
            """, "Unity.TextMeshPro");
        Finding[] Check(string receiver, string name) => FieldParity.Compare(Body(1) with
        {
            Fields = [new FieldAccess(128, receiver, name, "System.Int32", OpAccess.Read, null) { DeclaringType = "TMPro.Label" }]
        }, 128, pe, Token(pe, "Read"));
        Assert.Empty(Check("arg0", field));
        Assert.Single(Check("arg1", field));
        Assert.Single(Check("arg0", "m_other"));
    }

    [Fact]
    public void IgnoreOnlyNumberedLambdaCachesAndEquivalentConstants()
    {
        using var pe = Compile("""
            class Sample {
                static string Empty() => "";
                static decimal Zero() => 0m;
                static decimal One() => 1m;
                static decimal Construct() => new decimal(1);
                static int Number() => 1;
            }
            """);
        Finding[] Check(string method, string owner, string name) => FieldParity.Compare(Body(1) with
        {
            Fields = [new FieldAccess(128, "static", name, owner, OpAccess.Read, null) { DeclaringType = owner }]
        }, 128, pe, Token(pe, method));
        Assert.Empty(Check("Empty", "Sample+<>c", "<>9__12_0"));
        Assert.Single(Check("Empty", "Sample+<>c", "<>9"));
        Assert.Single(Check("Empty", "Sample", "<>9__12_0"));
        Assert.Empty(Check("Empty", "System.String", "Empty"));
        Assert.Single(Check("Number", "System.String", "Empty"));
        Assert.Empty(Check("Zero", "System.Decimal", "Zero"));
        Assert.Empty(Check("One", "System.Decimal", "One"));
        Assert.Empty(Check("Construct", "System.Decimal", "One"));
        Assert.Single(Check("Zero", "System.Decimal", "One"));
        Assert.Single(Check("Number", "System.Decimal", "One"));
    }

    [Fact]
    public void FollowOnlyDelegatesConstructedInTheComparedMethod()
    {
        using var pe = Compile("""
            class Sample {
                static System.Func<string> Cached() => () => "inside";
                static System.Func<string> Captured(string value) => () => value + "inside";
                static System.Func<string> Changed() => () => "outside";
            }
            """);
        var native = Body(1) with { StringReads = [new("usage", "inside")] };
        Finding[] Check(string name) => IlCalls.Compare(native, 128, pe, Token(pe, name));
        Assert.Empty(Check("Cached"));
        Assert.Empty(Check("Captured"));
        Assert.Equal("CONST_STRING_MISSING", Assert.Single(Check("Changed")).Code);
    }

    [Fact]
    public void ReplaceNeedsTheSameTwoCharactersInOrder()
    {
        using var pe = Compile("""
            class Sample {
                static string Text(string s) => s.Replace("a", "b");
                static string Characters(string s) => s.Replace('a', 'b');
                static string Changed(string s) => s.Replace('a', 'c');
                static string Reversed(string s) => s.Replace('b', 'a');
                static string Longer(string s) => s.Replace("aa", "b");
            }
            """);
        Finding[] Check(string original, string candidate) => IlCalls.Compare(
            CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, original) & 0xffffff)), 0, pe, Token(pe, candidate));
        Assert.Empty(Check("Text", "Characters"));
        Assert.Empty(Check("Characters", "Text"));
        Assert.Contains(Check("Text", "Changed"), f => f.Code == "CONST_STRING_MISSING" && f.Expected == "b");
        Assert.Contains(Check("Text", "Reversed"), f => f.Code == "CONST_STRING_MISSING");
        Assert.Contains(Check("Longer", "Characters"), f => f.Code == "CONST_STRING_MISSING" && f.Expected == "aa");
    }

    [Fact]
    public void CountOnlyUnavoidableCallsWithoutLoopsOrHelpers()
    {
        using var pe = Compile("""
            interface ISink { void Send(int value); }
            class Sample {
                static void Both(ISink s) { s.Send(1); s.Send(2); }
                static void Once(ISink s) => s.Send(1);
                static void Loop(ISink s) { for (int i = 1; i <= 2; ++i) s.Send(i); }
                static void Helper(ISink s) { s.Send(1); Once(s); }
            }
            """);
        var both = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Both") & 0xffffff));
        var native = both with { Calls = [.. both.Calls.Select(c => c with { Dispatch = new("ISink", 0, new("receiver", "ISink"), null, null, null) })] };
        Finding[] Check(string name, MethodContract? input = null) => IlCalls.Compare(input ?? native, 0, pe, Token(pe, name));
        var finding = Assert.Single(Check("Once"));
        Assert.Equal("CALLEE_MISSING", finding.Code);
        Assert.Contains("at least 2", finding.Expected);
        Assert.Empty(Check("Both"));
        Assert.Empty(Check("Loop"));
        Assert.Empty(Check("Helper"));
        Assert.Empty(Check("Once", both));
        Assert.Empty(Check("Once", native with { Calls = [.. native.Calls, new(50, [])] }));
        Assert.Empty(Check("Once", native with { Flow = [new(0, [], [new("taken", 1, []), new("otherwise", 2, [])]),
            new(1, [native.Calls[0].Site], []), new(2, [native.Calls[1].Site], [])] }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanupRegionsNeedMatchedFactoriesAndProvenRepeatedTargets(bool inheritedSibling)
    {
        using var pe = Compile($$"""
            interface ISink { void Submit(); void Flush(); }
            interface ILease : ISink, System.IDisposable { }
            class Sample {
                static ILease Open() => null;
                static void Work() {
                    using (var x = Open()) x.Submit();
                    using (var y = Open()) { y.Submit(); {{(inheritedSibling ? "y.Flush();" : "")}} }
                }
            }
            """);
        int token = Token(pe, "Work");
        var cil = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(token & 0xffffff));
        var factory = cil.Calls.First(c => c.Result?.Type == "ILease");
        var operation = cil.Calls.First(c => c.Candidates.Single().Contains("::Submit(", StringComparison.Ordinal));
        string target = operation.Candidates.Single();
        var witness = new DispatchWitness("ISink", 0, new("receiver", "ILease"), null, null, null);
        var repeated = new CallSite(41, []) { RepeatedInterfaceTarget = target };
        var cleanup = new EhHandler(60, [], null, [], false, 0) { IsFinallyLowering = true };
        var ret = new Amd64().Decode([0xc3], 50);
        var native = Body(1) with
        {
            Entry = 10, OpaqueHandler = true,
            Calls = [factory with { Site = 10 }, operation with { Site = 20, Dispatch = witness },
                factory with { Site = 30 }, operation with { Site = 40, Dispatch = witness }, repeated],
            TryBlocks = [new(1, 1, [new(20, 30)], [cleanup]), new(2, 2, [new(40, 50)], [cleanup])],
            Flow = [new(10, [10, 20, 30, 40, 41, 50], [])],
            Blocks = [new(10, [ret], [])]
        };
        Assert.Contains(IlCalls.Compare(native, 0, pe, token), f => f.Code == "CALLEE_MISSING" && f.Expected.Contains("at least 3", StringComparison.Ordinal));
        Assert.Empty(IlCalls.Compare(native with { Calls = [.. native.Calls[..^1], new(41, [])] }, 0, pe, token));
        Assert.Empty(IlCalls.Compare(native with { TryBlocks = [native.TryBlocks[0]] }, 0, pe, token));
    }

    [Fact]
    public void BindTrivialCrossTypeAndStaticReadsToTheCalledBody()
    {
        using var pe = Compile("""
            class Widget {
                int id, other;
                public int Id => id;
                public int Resolve() => id;
                public int Different() => other;
                public virtual int Virtual() => id;
            }
            class Holder {
                static Widget current, spare;
                public static Widget Current => current;
                public static Widget Resolved() => current;
                public static Widget Spare() => spare;
            }
            class Runner {
                Widget item;
                int Pick() => item.Resolve();
                static int Instance(Widget x) => x.Id;
                static int Wrong(Widget x) => x.Different();
                static int VirtualCall(Widget x) => x.Virtual();
                static int Property() => Holder.Current.Id;
                static int Method() => Holder.Resolved().Resolve();
                static int Other() => Holder.Spare().Resolve();
                static int Missing() => 0;
            }
            """);
        var root = new FieldAccess(128, "static", "current", "Widget", OpAccess.Read, null) { DeclaringType = "Holder" };
        var id = new FieldAccess(132, "static.current", "id", "System.Int32", OpAccess.Read, null) { DeclaringType = "Widget" };
        Finding[] Check(string method, params FieldAccess[] fields) =>
            FieldParity.Compare(Body(1) with { Fields = fields }, 0, pe, Token(pe, method));
        Assert.Empty(Check("Property", root, id));
        Assert.Empty(Check("Method", root, id));
        Assert.Empty(Check("Pick", id with { Receiver = "this.item" }));
        Assert.Empty(Check("Instance", id with { Receiver = "arg0" }));
        foreach (string name in new[] { "Wrong", "Missing", "VirtualCall" })
            Assert.Contains(Check(name, id with { Receiver = "arg0" }), f => f.Code == "FIELD_MISSING");
        Assert.Equal(2, Check("Other", root, id).Length);
        Assert.Contains(Check("Method", root, id with { Type = "System.Single" }), f => f.Code == "FIELD_MISSING");
    }

    [Fact]
    public void RequireAllWitnessesForOneHopManagedHelpers()
    {
        using var pe = Compile("""
            struct Widget {
                internal string Key() => "key";
                internal string WrongKey() => "other";
            }
            class Holder {
                protected string Label() => string.Concat("item", Name);
                protected string Name;
            }
            class Runner : Holder {
                static void Send(string value) {}
                static void Helper() => Send("key");
                static void Changed() => Send("other");
                static void Branch(bool ok) { if (ok) Send("key"); }
                static void Native() => Send("key");
                static void Run() => Helper();
                static void Wrong() => Changed();
                static void Conditional(bool ok) => Branch(ok);
                static void Missing() {}
                static string Read(Widget w) => w.Key();
                static string ChangedRead(Widget w) => w.WrongKey();
                string Original() => string.Concat("item", Name);
                string Derived() => Label();
            }
            """);
        MethodContract Read(string method) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, method) & 0xffffff));
        var policy = Reports.Policy(null, extraGameCalls: true) with { CriticalCalls = ["Example.dll!Holder::Label()->System.String"] };
        Finding[] Check(string native, string method) =>
            IlCalls.Compare(Read(native), 0, pe, Token(pe, method), options: policy, originalMethod: _ => true);
        Assert.Empty(Check("Native", "Run"));
        Assert.Contains(Check("Native", "Wrong"), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.Empty(Check("Key", "Read"));
        Assert.Empty(Check("Original", "Derived"));
        Assert.Contains(Check("Native", "Conditional"), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.Contains(Check("Missing", "Run"), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.Contains(Check("Missing", "Derived"), f => f.Code == "EXTRA_CRITICAL_CALL");
        foreach (var (native, method) in new[] { ("Native", "Wrong"), ("Key", "ChangedRead"), ("Native", "Missing") })
            Assert.Contains(Check(native, method), f => f.Code == "CONST_STRING_MISSING" && f.Expected == "key" && f.Severity == "HIGH");
    }

    [Fact]
    public void MatchHelperArgumentsByOriginLiteralAndExplicitPosition()
    {
        using var pe = Compile("""
            class Widget {
                string name, other;
                static void Activate(Widget value) {}
                static void First(Widget a, Widget b) => Activate(a);
                static void Second(Widget a, Widget b) => Activate(b);
                static void Keep(Widget a, Widget b) => First(a, b);
                static void Swap(Widget a, Widget b) => Second(a, b);
                static void Send(string result, string label) {}
                void Named() => Send(name, "label");
                void Changed() => Send(other, "label");
                void Constant() => Send("fixed", "label");
                void Forward() => Named();
                void Wrong() => Changed();
                void Literal() => Constant();
            }
            """);
        MethodContract Read(string method) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, method) & 0xffffff));
        bool Extra(MethodContract native, string method) =>
            IlCalls.Compare(native, 0, pe, Token(pe, method), options: Reports.Policy(null, extraGameCalls: true), originalMethod: _ => true)
                .Any(f => f.Code == "EXTRA_CRITICAL_CALL" && f.Severity == "HIGH");
        Assert.False(Extra(Read("First"), "Keep"));
        Assert.True(Extra(Read("First"), "Swap"));

        var named = Read("Named");
        var both = named with { Fields = [.. named.Fields, .. Read("Changed").Fields] };
        Assert.False(Extra(both, "Forward"));
        Assert.True(Extra(both, "Wrong"));
        var constant = Read("Constant") with { Fields = named.Fields };
        Assert.True(Extra(constant, "Forward"));
        Assert.True(Extra(named with { StringReads = [new("usage", "fixed")] }, "Literal"));

        var send = Assert.Single(named.Calls);
        var explicitResult = send.Arguments[0] with { Role = "result" };
        var label = send.Arguments[1];
        var buffer = new BoundArgument(0, "result", "Widget", null) { IsImplicit = true };
        Assert.False(Extra(named with { Calls = [send with { Arguments = [explicitResult, label] }] }, "Forward"));
        Assert.False(Extra(named with { Calls = [send with { Arguments = [buffer, explicitResult with { Position = 1 }, label with { Position = 2 }] }] }, "Forward"));
    }

    [Fact]
    public void MatchSeparateNativeStringCallsToOneMergedArgument()
    {
        using var pe = Compile("""
            class Runner {
                static void Sink(string value) {}
                static void Merged(bool a) => Sink(a ? "A" : "B");
                static void Changed(bool a) => Sink(a ? "A" : "C");
                static void Separate(bool a) { if (a) Sink("A"); else Sink("B"); }
            }
            """);
        var native = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Separate") & 0xffffff));
        Assert.DoesNotContain(IlCalls.Compare(native, 0, pe, Token(pe, "Merged")), f => f.Code == "CONST_STRING_MISSING");
        var missing = Assert.Single(IlCalls.Compare(native, 0, pe, Token(pe, "Changed")), f => f.Code == "CONST_STRING_MISSING");
        Assert.Equal(("HIGH", "B"), (missing.Severity, missing.Expected));
    }

    [Theory]
    [InlineData("Simple", "A", "B")]
    [InlineData("Nested", "A", "B", "C")]
    [InlineData("Concat", "A", ".json")]
    [InlineData("Local", "A", "B")]
    [InlineData("Returned", "A", "B")]
    public void RetainFunctionalLiteralsAcrossConditionalJoins(string method, params string[] literals)
    {
        using var pe = Compile("""
            class Runner {
                static string field;
                static void Simple(bool a) => field = a ? "A" : "B";
                static void Nested(bool a, bool b) => field = a ? "A" : b ? "B" : "C";
                static void Concat(bool a, string x) => field = a ? "A" : x + ".json";
                static void Send(string s) => field = s;
                static void Local(bool a) => Send(a ? "A" : "B");
                static string Returned(bool a) => a ? "A" : "B";
            }
            """);
        var native = Body(1) with {
            Flow = [new(128, [128], [new("taken", 132, []), new("otherwise", 136, [])])],
            StringReads = [.. literals.Select(text => new FrameValue("usage", text))]
        };
        Finding[] Compare(MethodContract input) => IlCalls.Compare(input, 0, pe, Token(pe, method));
        Assert.DoesNotContain(Compare(native), f => f.Code == "CONST_STRING_MISSING");
        var missing = Assert.Single(Compare(native with { StringReads = [.. native.StringReads, new("usage", "absent")] }),
            f => f.Code == "CONST_STRING_MISSING");
        Assert.Equal(("HIGH", "absent"), (missing.Severity, missing.Expected));
    }

    [Fact]
    public void InlineOnlyMatchingSimpleFieldAccesses()
    {
        using var pe = Compile("""
            class Sample {
                public int Value { get; set; }
                int count;
                int GetCount() => count;
                virtual protected int Read() => count;
                void SetCount(int x) => count = x;
                void Update(int x) => count = x + 1;
                void Property() => Value = 3;
                void Write() => SetCount(4);
                int Load() => GetCount();
                int Other(Sample x) => x.GetCount();
                int Virtual() => Read();
                void Complex() => Update(1);
            }
            """);
        Finding[] Check(string name, OpAccess access, string field = "count") => IlCalls.Compare(Body(1) with
        {
            Fields = [new FieldAccess(128, "this", field, "System.Int32", access, null) { DeclaringType = "Sample" }]
        }, 128, pe, Token(pe, name), options: Reports.Policy(null, extraGameCalls: true));
        Assert.Empty(Check("Property", OpAccess.Write, "<Value>k__BackingField"));
        Assert.Empty(Check("Write", OpAccess.Write));
        Assert.Empty(Check("Load", OpAccess.Read));
        Assert.Single(Check("Other", OpAccess.Read));
        Assert.Single(Check("Virtual", OpAccess.Read));
        Assert.Single(Check("Complex", OpAccess.Write));
        Assert.Single(Check("Load", OpAccess.Write));
        Assert.Single(Check("Property", OpAccess.Write));
    }

    [Theory]
    [InlineData("<size>k__BackingField")]
    [InlineData("m_Size")]
    public void MatchEngineBackingReadOnSameReceiverOnly(string field)
    {
        using var pe = Compile("namespace UnityEngine { class Sample { public int size { get; } static int Read(Sample a, Sample b) => a.size; } }", "UnityEngine.Sample");
        var handle = MetadataTokens.MethodDefinitionHandle(Token(pe, "Read") & 0xffffff);
        var root = CilClosure.Read(pe, handle, new HashSet<string>()).First();
        var read = new FieldAccess(1, "arg0", field, "System.Int32", OpAccess.Read, null) { DeclaringType = "UnityEngine.Sample" };
        Assert.True(FieldParity.ExplainedByEngineGetter([root], read));
        Assert.False(FieldParity.ExplainedByEngineGetter([root], read with { Receiver = "arg1" }));
        Assert.False(FieldParity.ExplainedByEngineGetter([root], read with { Type = "System.Single" }));
        Assert.False(FieldParity.ExplainedByEngineGetter([root], read with { Field = "m_Other" }));
    }

    [Fact]
    public void NestedInlineFieldNeedsBothReadsOnTheSameReceiver()
    {
        using var pe = Compile("""
            class Sample {
                static Sample current;
                static Sample Current => current;
                int count;
                int Read() => count;
                static int Work() => Current.Read();
            }
            """);
        var root = new FieldAccess(128, "static", "current", "Sample", OpAccess.Read, null) { DeclaringType = "Sample" };
        var count = new FieldAccess(132, "static.current", "count", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" };
        Finding[] Check(params FieldAccess[] fields) => IlCalls.Compare(Body(1), 128, pe, Token(pe, "Work"),
            options: Reports.Policy(null, extraGameCalls: true), staticRootedFields: _ => fields);
        Assert.Empty(Check(root, count));
        Assert.Single(Check(count));
        Assert.Single(Check(root, count with { Receiver = "static.other" }));
    }

    [Fact]
    public void RequireEveryLinkInInlinedStaticGetterAndSetterChains()
    {
        using var pe = Compile("""
            class Sample {
                static Sample current;
                static Sample Current => current;
                Sample child;
                Sample Child => child;
                public int Count { get; set; }
                void Store(int value) => Count = value;
                static void Work() => Current.Child.Store(4);
                static int total;
                static int Load() => total;
                static int ReadTotal() => Load();
            }
            """);
        FieldAccess Field(string receiver, string name, string type, OpAccess access = OpAccess.Read) =>
            new(128, receiver, name, type, access, null) { DeclaringType = "Sample" };
        var root = Field("static", "current", "Sample");
        var child = Field("static.current", "child", "Sample");
        var count = Field("static.current.child", "<Count>k__BackingField", "System.Int32", OpAccess.Write);
        Finding[] Check(string method, params FieldAccess[] fields) => IlCalls.Compare(Body(1), 128, pe, Token(pe, method),
            options: Reports.Policy(null, extraGameCalls: true), originalMethod: _ => true, staticRootedFields: _ => fields);
        Assert.Empty(Check("Work", root, child, count));
        Assert.Single(Check("Work", root, count));
        Assert.Single(Check("Work", root, child, count with { Access = OpAccess.Read }));
        Assert.Single(Check("Work", root, child, count with { Receiver = "static.current.other" }));
        Assert.Empty(Check("ReadTotal", Field("static", "total", "System.Int32")));
        Assert.Single(Check("ReadTotal", Field("this", "total", "System.Int32")));
    }

    [Fact]
    public void IntegerCallOffsetsFollowThePassedRegisterAndStackReceiver()
    {
        using var pe = Compile("""
            class Sample {
                static void Send(int value) {}
                static void Plain(int x, int y) => Send(x);
                static void Plus(int x, int y) => Send(x + 1);
                static void Other(int x, int y) => Send(y + 1);
                static string Display(int x) => x.ToString();
                static string Prior(int x) => (x - 1).ToString();
            }
            """);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        var frame = new CallFrame();
        frame.Assign(Register.RAX, new("parameter", "arg0"));
        void Step(string hex) => frame.Step(new Amd64().Decode(Convert.FromHexString(hex), 0), _ => null, null);
        var plain = Read("Plain");
        var call = Assert.Single(plain.Calls);
        MethodContract Input() => plain with { Calls = [call with { Arguments = [call.Arguments[0] with { Value = frame.Value(Register.RCX) }] }] };
        Step("8D4801");
        Assert.Empty(AlignedCallParity.Compare(Input(), Read("Plus"), 0));
        Assert.Empty(AlignedCallParity.Compare(Input(), Read("Other"), 0));
        Assert.Equal("CALL_SMALL_INT_ARG_MISMATCH", Assert.Single(AlignedCallParity.Compare(Input(), plain, 0)).Code);
        Step("89C1");
        Step("FFC2");
        Assert.Empty(AlignedCallParity.Compare(Input(), plain, 0));
        Assert.Single(AlignedCallParity.Compare(Input(), Read("Plus"), 0));
        Step("FFC0");
        Step("89C1");
        Assert.Single(AlignedCallParity.Compare(Input(), plain, 0));
        Assert.Empty(AlignedCallParity.Compare(Input() with { Flow = [new(0, [], [new("loop", 0, [])])] }, plain, 0));

        frame.Assign(Register.RAX, new("parameter", "arg0"));
        Step("FFC8");
        Step("89442420");
        Step("488D4C2420");
        var address = frame.Value(Register.RCX)!;
        var display = Read("Display");
        var format = Assert.Single(display.Calls);
        var receiver = address with { IntegerValue = frame.IntegerAt(address) };
        var prior = display with { Calls = [format with { Arguments = [format.Arguments[0] with { Value = receiver }] }] };
        Assert.Single(AlignedCallParity.Compare(prior, display, 0));
        Assert.Empty(AlignedCallParity.Compare(prior, Read("Prior"), 0));
    }

    [Fact]
    public void NestedInlineTailCallsRequireUnmodifiedForwarding()
    {
        using var pe = Compile("""
            class Sample {
                static void Work() => Send();
                static void First() => Second();
                static void Second() => Send();
                static void Send() {}
            }
            """);
        MethodContract Forwarder(string name)
        {
            var body = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
            var jump = new Amd64().Decode(Convert.FromHexString("E900010000"), body.Calls.Single().Site);
            return body with { RawBlocks = [new(jump.IP, [jump], [])] };
        }
        var first = Forwarder("First");
        var second = Forwarder("Second");
        var native = Body(1) with { Calls = [new CallSite(128, [first.Signature]) { Result = new("System.Void", Register.None, false, null) }] };
        var helpers = new Dictionary<string, MethodContract> { [first.Signature] = first, [second.Signature] = second };
        Finding[] Check() => IlCalls.Compare(native, 0, pe, Token(pe, "Work"), options: Reports.Policy(null, extraGameCalls: true),
            originalMethod: _ => true, resolveOriginal: name => helpers.GetValueOrDefault(name));
        Assert.Empty(Check());
        helpers[second.Signature] = second with { RawBlocks = [] };
        Assert.Contains(Check(), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void NestedInlineEvidenceStopsAtCyclesAndLargeHelpers()
    {
        using var pe = Compile("""
            class Sample {
                static void Work() => Outer();
                static void Outer() => Inner();
                static void Inner() => Send();
                static void Send() {}
            }
            """);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        var outer = Read("Outer");
        var inner = Read("Inner");
        var native = Body(1) with { Calls = inner.Calls };
        var helpers = new Dictionary<string, MethodContract> { [outer.Signature] = outer, [inner.Signature] = inner };
        Finding[] Check() => IlCalls.Compare(native, 0, pe, Token(pe, "Work"), options: Reports.Policy(null, extraGameCalls: true),
            originalMethod: _ => true, resolveOriginal: name => helpers.GetValueOrDefault(name));
        Assert.Empty(Check());
        helpers[inner.Signature] = inner with { Calls = [.. inner.Calls, .. Read("Work").Calls] };
        Assert.Contains(Check(), f => f.Code == "EXTRA_CRITICAL_CALL");
        helpers[inner.Signature] = inner with { Blocks = [new(0, new Instruction[91], [])] };
        Assert.Contains(Check(), f => f.Code == "EXTRA_CRITICAL_CALL");
    }

    [Fact]
    public void TypeSlotsAreNotLiterals()
    {
        var frame = new CallFrame();
        var load = new Amd64().Decode(Convert.FromHexString("488b0d00000000"), 0);
        foreach (int kind in new[] { 2, 5 })
        {
            frame.Step(load, _ => new(kind, 0, "Sample"), null);
            var call = new CallSite(128, ["Example.dll!Sample::Read(System.Object)->System.Void"])
            {
                Arguments = [new(0, "value", "System.Object", frame.Value(Register.RCX))]
            };
            Assert.Equal(kind == 5, LiteralParity.NeedsStrings(Body(1) with { Calls = [call] }, false));
        }
    }

    [Fact]
    public void FoldedGetterRequiresMatchingCodeAndData()
    {
        static PhysicalMethod Getter(ulong address, int displacement)
        {
            var decoder = new Amd64();
            byte[] bytes = [0x48, 0x8b, 0x05, .. BitConverter.GetBytes(displacement)];
            return new([decoder.Decode(bytes, address), decoder.Decode([0xc3], address + 7)], [], true, false);
        }
        var getter = Getter(100, 200);
        Assert.True(ConstantGetter.Matches(Getter(200, 100), getter));
        Assert.False(ConstantGetter.Matches(Getter(200, 200), getter));
        Assert.False(ConstantGetter.Matches(getter with { Complete = false }, getter));
    }

    [Fact]
    public void PrimarySourcePrecedesPartialFiles()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(dir, "src")).FullName;
            foreach (string name in new[] { "Sample.View.cs", "Sample.cs", "Sample.actions.cs" }) File.WriteAllText(Path.Combine(source, name), "");
            Assert.Equal(["Sample.cs", "Sample.View.cs", "Sample.actions.cs"], AssemblyRecovery.EnumerateVerifiedSourceFiles(dir, source).Select(Path.GetFileName));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CacheOrdinalsRequireCompleteLambdaPairsAndEqualFieldTypes()
    {
        static INamedTypeSymbol Closure(string extra, string type)
        {
            using var pe = Compile($"class Sample {{ {extra} public System.Func<{type}> Get() => () => 1; }}");
            var reference = MetadataReference.CreateFromImage(pe.GetEntireImage().GetContent());
            var reader = CSharpCompilation.Create("Reader", references: [Core, reference], options: Options.WithMetadataImportOptions(MetadataImportOptions.All));
            return reader.GetTypeByMetadataName("Sample+<>c")!;
        }
        var original = Closure("", "int");
        var changed = Closure("int number;", "int");
        string Pair(IMethodSymbol _) => changed.GetMembers().OfType<IMethodSymbol>().Single(m => m.Name.Contains(">b__", StringComparison.Ordinal)).Name;
        Assert.Contains(TypeParity.Compare("test", original, changed), f => f.Code == "META_FIELD_TYPE");
        Assert.Empty(TypeParity.Compare("test", original, changed, pairedLambda: Pair));
        Assert.Contains(TypeParity.Compare("test", original, Closure("int number;", "long"), pairedLambda: Pair), f => f.Code == "META_FIELD_TYPE");
        Assert.Contains(TypeParity.Compare("test", original, changed, pairedLambda: _ => null), f => f.Code == "META_FIELD_TYPE");
    }
}

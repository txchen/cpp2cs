using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    static readonly MetadataReference Core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
    static readonly CSharpCompilationOptions Options = new(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release);
    static PEReader Compile(string source, string image = "Example", OptimizationLevel optimization = OptimizationLevel.Release)
    {
        var compilation = CSharpCompilation.Create(image, [CSharpSyntaxTree.ParseText(source)], [Core], Options.WithOptimizationLevel(optimization));
        using var buffer = new MemoryStream();
        var emit = compilation.Emit(buffer);
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));
        return new(new MemoryStream(buffer.ToArray()));
    }
    static int Token(PEReader pe, string name)
    {
        var reader = pe.GetMetadataReader();
        return MetadataTokens.GetToken(reader.MethodDefinitions.Single(h => reader.StringComparer.Equals(reader.GetMethodDefinition(h).Name, name)));
    }
    static MethodContract Body(int token) => new($"Example.dll!0x{token:X8}", "", 128, new("Example.dll", "Sample", (uint)token, 0, null)) { CompleteExtent = true, Blocks = [new(128, [], [])] };

    [CatalogTheory]
    [InlineData("BOOL_SHORTCIRCUIT_INVERSION", "BOOL_GUARD_POLARITY_MISMATCH", "TEST_BITAND_VS_CMP_MISMATCH")]
    public void DistinguishBitTestsAndShortCircuitReturns(params string[] codes)
    {
        using var pe = Compile("class Channel { static bool A() => true; static bool B() => false; static bool Both() => A() && B(); static bool Either() => A() || B(); static bool Flipped() => !A() || B(); static bool Bits(bool a, bool b = true, float scale = 1f) => a & b; static bool Equal(bool a, bool b = true, float scale = 1f) => a == b; }");
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        var both = Read("Both");
        Assert.Empty(BoolTailParity.Compare(both, both));
        Assert.Equal(codes[0], Assert.Single(BoolTailParity.Compare(both, Read("Either"))).Code);
        Assert.Equal(codes[1], Assert.Single(BoolTailParity.Compare(both, Read("Flipped"))).Code);
        var sample = new BinarySample();
        sample.Data(272, 2 << 16); sample.Set(5, 12, 0); sample.Tables[5][30] = 3;
        sample.Word(176, 4); sample.Pointer(184, 800);
        foreach (var (n, offset) in new[] {264,368,384,900}.Index()) sample.Pointer(800 + 8*n, offset);
        sample.Data(900, 0, 0, 12 << 16);
        foreach (var (n, type) in new[] {0,0,3}.Index()) sample.Tables[10].AddRange(BinarySample.Words(sample.Name("p" + n), 0x08000001 + n, type));
        Convert.FromHexString("84d10f95c0c3").CopyTo(sample.Image, 512);
        var bits = sample.Root();
        Assert.Empty(BoolTailParity.Compare(bits, Read("Bits")));
        Assert.Equal(codes[2], Assert.Single(BoolTailParity.Compare(bits, Read("Equal"))).Code);
    }

    [CatalogTheory]
    [InlineData("FLOAT_ZERO_GUARD_MISSING", "FIELD_ID_COMPARE_MISSING", "EDGE_GUARD_MISSING", "NUMERIC_CMP_OP_MISMATCH")]
    public void CompareZeroRangeAndThePreWriteSnapshot(params string[] codes)
    {
        const string source = "class Query { float Range; int Kind; int Cone() { if (Range > 0f) return 7; return 9; } int Unordered() { if (!(Range <= 0f)) return 7; return 9; } void Notify() {} int Threshold(float limit) { float prior = Range; Range = 4f; if (prior > System.MathF.Round(limit / 4f)) { Notify(); return 7; } return 9; } int Late(float limit) { Range = 4f; if (Range > System.MathF.Round(limit * 4f)) { Notify(); return 7; } return 9; } int Id() { if (Kind == 325) return 7; return 9; } int Stub() => 0; }";
        using var pe = Compile(source);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        var cone = RangeSample();
        Assert.Empty(FieldGuardParity.Compare(cone, Read("Cone"), 0));
        Assert.Equal("DIV_OP_MISSING", Assert.Single(ScalarMathParity.Compare(Read("Threshold"), Read("Late"), 0)).Code);
        Assert.Empty(FieldGuardParity.Compare(cone, cone, 0));
        Assert.Equal(codes[3], Assert.Single(FieldGuardParity.Compare(cone, Read("Unordered"), 0)).Code);
        Assert.Equal(codes[0], Assert.Single(FieldGuardParity.Compare(cone, Read("Stub"), 0)).Code);
        Assert.Equal(codes[2], Assert.Single(FieldGuardParity.Compare(Read("Threshold"), Read("Late"), 0)).Code);
        Assert.Equal(codes[1], Assert.Single(FieldGuardParity.Compare(Read("Id"), Read("Stub"), 0)).Code);
    }

    [Fact]
    public void CompareAllIdsOnEachFieldIncludingTheFinalEquality()
    {
        using var pe = Compile("""
            enum Mode { First = 3, Second = 17, Third = 90 }
            class Query {
                Mode Current, Other;
                int Id;
                bool Match() => Current == Mode.First || Current == Mode.Second || Current == Mode.Third || Id == 400 || Id == 900;
                bool Changed() => Current == Mode.First || Other == Mode.Second || Current == Mode.Third || Id == 400 || Id == 901;
            }
            """);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        var expected = Body(1) with
        {
            FieldTests = [
                new(128, 0, "this.Current", "Mode", "17", 2),
                new(129, 0, "this.Current", "Mode", "90", 2),
                new(130, 0, "this.Id", "System.Int32", "900", 2)
            ]
        };
        Assert.Empty(FieldGuardParity.Compare(expected, Read("Match"), 0));
        Assert.Equal(["this.Current: compare with 17", "this.Id: compare with 900"],
            FieldGuardParity.Compare(expected, Read("Changed"), 0).Select(f => f.Expected));
    }

    [CatalogTheory]
    [InlineData("DIV_OP_MISSING", "ARITH_SIGN_MISMATCH")]
    public void MatchScalarOperationsAtTheObservedWidth(params string[] codes)
    {
        using var pe = Compile("class MathSample { static double Divide(double x) => x / 4d; static float Ratio(float x) => x / 4f; static float Reciprocal(float x) => x * 0.25f; static float Changed(float x) => x * 4f; static float Subtract(float x) => x - 4f; static float AddNegative(float x) => x + -4f; static float Add(float x) => x + 4f; }");
        MethodContract BodyOf(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        Assert.Empty(ScalarMathParity.Compare(BodyOf("Ratio"), BodyOf("Reciprocal"), 0));
        Assert.Equal(codes[0], Assert.Single(ScalarMathParity.Compare(BodyOf("Ratio"), BodyOf("Changed"), 0)).Code);
        Assert.Empty(ScalarMathParity.Compare(BodyOf("Subtract"), BodyOf("AddNegative"), 0));
        var subtract = BodyOf("Subtract"); var negative = BodyOf("AddNegative");
        Assert.Empty(LiteralParity.Floats(subtract, negative, 0, false));
        Assert.Empty(LiteralParity.Floats(BodyOf("Ratio"), BodyOf("Reciprocal"), 0, false));
        Assert.Empty(LiteralParity.Floats(BodyOf("Reciprocal"), BodyOf("Ratio"), 0, false));
        var sample = new BinarySample();
        sample.Set(5, 12, 0);
        sample.Tables[5][30] = 1;
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("x"), 0x08000001, 0));
        sample.Image[515] = 0x0d;
        Convert.FromHexString("F20F59C1C3").CopyTo(sample.Image, 520);
        sample.Word(0, BitConverter.DoubleToUInt64Bits(0.25));
        var product = sample.Root();
        Assert.Equal(Assert.Single(product.Literals).Site, Assert.Single(product.ScalarOperations).LiteralSite);
        Assert.Empty(LiteralParity.Floats(product, BodyOf("Divide"), BinarySample.Base, false));
        var surplus = subtract with { Literals = [.. subtract.Literals, negative.Literals.Single() with { Site = 100 }] };
        Assert.Equal("CONST_FLOAT_MISSING", Assert.Single(LiteralParity.Floats(surplus, negative, 0, false)).Code);
        Assert.Equal(codes[1], Assert.Single(ScalarMathParity.Compare(BodyOf("Subtract"), BodyOf("Add"), 0)).Code);
    }

    [CatalogTheory]
    [InlineData("BRANCH_CALL_POLARITY_MISMATCH")]
    public void CompareEffectsOnThePredicateTruthArm(string code)
    {
        const string source = "interface IStatus { bool Ready { get; } } class Hazard { IStatus Status; float Range; void Reset() {} void Update() { BODY } }";
        using var original = Compile(source.Replace("BODY", "if (Status.Ready) { Range = 3f; Reset(); } else Range = 5f;"));
        using var reordered = Compile(source.Replace("BODY", "if (!Status.Ready) Range = 5f; else { Range = 3f; Reset(); }"));
        using var changed = Compile(source.Replace("BODY", "if (!Status.Ready) { Range = 3f; Reset(); } else Range = 5f;"));
        var handle = MetadataTokens.MethodDefinitionHandle(Token(original, "Update") & 0xffffff);
        var expected = CilContract.Read(original, handle);
        var valid = CilContract.Read(reordered, handle);
        Assert.Empty(BranchWrites.Compare(expected, valid, 0));
        Assert.Empty(AlignedCallParity.Compare(expected, valid, 0));
        var mutation = CilContract.Read(changed, handle);
        Assert.Equal(2, BranchWrites.Compare(expected, mutation, 0).Count());
        Assert.Equal(code, Assert.Single(AlignedCallParity.Compare(expected, mutation, 0)).Code);
    }

    [CatalogTheory]
    [InlineData("STACK_BOOL_ARG_MISMATCH", "ENUM_ARG_MISMATCH")]
    public void AlignCameraCallsByPredicateTruthInsteadOfBlockOrder(params string[] codes)
    {
        const string source = "enum Mode { Near, Far } class Camera { static bool Active() => true; static void Apply(int x, int y, Mode mode, int z, bool keep = true) {} static void Run() { BODY } }";
        using var reordered = Compile(source.Replace("BODY", "if (!Active()) Apply(0,0,Mode.Far,0,false); else Apply(0,0,Mode.Near,0,true);"), "Sample");
        using var changed = Compile(source.Replace("BODY", "if (!Active()) Apply(0,0,Mode.Near,0,true); else Apply(0,0,Mode.Near,0,true);"), "Sample");
        using var optional = Compile(source.Replace("BODY", "if (!Active()) Apply(0,0,Mode.Far,0); else Apply(0,0,Mode.Near,0,true);"), "Sample");
        var body = CameraSample.Read();
        int token = Token(reordered, "Run");
        Assert.Empty(IlCalls.Compare(body, BinarySample.Base, reordered, token));
        var flipped = Assert.Single(IlCalls.Compare(body, BinarySample.Base, optional, token));
        Assert.Equal(codes[0], flipped.Code);
        Assert.Contains("is false", flipped.Expected);
        Assert.Equal([codes[1], codes[0]], IlCalls.Compare(body, BinarySample.Base, changed, token).Select(f => f.Code));
    }

    [CatalogTheory]
    [InlineData("RECURSIVE_OPERATOR_CYCLE")]
    public void DetectAReachableReferenceOperatorCycle(string code)
    {
        const string source = "class Handle { public static bool operator ==(Handle a, Handle b) => BODY; public static bool operator !=(Handle a, Handle b) => !(a == b); public override bool Equals(object obj) => ReferenceEquals(this, obj); public override int GetHashCode() => 0; }";
        using var valid = Compile(source.Replace("BODY", "ReferenceEquals(a, b)"));
        using var changed = Compile(source.Replace("BODY", "a != null && ReferenceEquals(a, b)"));
        Assert.Empty(OperatorParity.Compare("Handle", valid, Token(valid, "op_Equality")));
        Assert.Equal(code, Assert.Single(OperatorParity.Compare("Handle", changed, Token(changed, "op_Equality"))).Code);
    }

    [Fact]
    public void KeepTheReceiverThroughThreeHelperCalls()
    {
        using var pe = Compile("class Sample { int Count; int Read(Sample other) => One(other); static int One(Sample other) => other.Two(); int Two() => Three(); int Three() => Count + Four(); int Four() => Read(this); }");
        var bodies = CilClosure.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Read") & 0xffffff), new HashSet<string>()).ToArray();
        Assert.Equal([0, 1, 2, 3], bodies.Select(b => b.Path.Length));
        Assert.Equal("arg0", Assert.Single(bodies[^1].Contract.Fields).Receiver);
    }

    [Fact]
    public void KeepTheIteratorVirtualCallReceiverAndArguments()
    {
        using var pe = Compile("using System.Collections.Generic; class PileContainerBase { public virtual int InsertItem(int index, string item) => index; public IEnumerable<int> Items(bool full) { yield return InsertItem(full ? 1 : 2, \"item\"); } }");
        int? Slot(string name) => name == "Example.dll!PileContainerBase::InsertItem(System.Int32,System.String)->System.Int32" ? 7 : null;
        var family = CilFamilies.Read(pe, slot: Slot).Single(f => f.Owner.Contains("::Items("));
        const string target = "Example.dll!PileContainerBase::InsertItem(System.Int32,System.String)->System.Int32";
        var instance = new FrameValue("receiver", "PileContainerBase", Origin: "this.<>4__this");
        var nativeCall = new CallSite(128, [target + " slot 7"]) { Slot = 7, Dispatch = new("PileContainerBase", 7, instance, 256, null, null), Arguments = [new(0, "receiver", "PileContainerBase", instance), new(1, "index", "System.Int32", null), new(2, "item", "System.String", null)] };
        var expected = Body(1) with { Identity = Body(1).Identity with { DeclaringType = "PileContainerBase+<Items>d__99" }, Signature = "Example.dll!PileContainerBase+<Items>d__99::MoveNext()->System.Boolean", Calls = [nativeCall] };
        var original = CilFamilies.Describe(expected, family.Owner, "state", "MoveNext", 0);
        var child = Assert.Single(GeneratedPairing.Match([original], family.Generated)).Candidate;
        var moveNext = family.Bodies.Single(b => b.Key == child.Key);
        Assert.Equal(instance.Origin, Assert.Single(GeneratedDispatch.Match(expected, moveNext)).Receiver);
        var call = Assert.Single(family.Bodies.Single(b => b.Key == child.Key).Calls, c => c.Candidates[0].Contains("::InsertItem("));
        Assert.Equal("this.<>4__this", call.Arguments[0].Value?.Origin);
        Assert.Equal(7, call.Dispatch?.Slot);
        Assert.Equal(call.Arguments[0].Value, call.Dispatch?.Receiver);
        Assert.Null(call.Arguments[1].Value);
        Assert.Equal("item", call.Arguments[2].Value?.Text);
    }

    [CatalogTheory]
    [InlineData("CALL_FLOAT_ARG_MISMATCH")]
    public void PairRenumberedSiblingsWithoutUsingChangedDurations(string code)
    {
        const string prefix = "using System; using System.Threading.Tasks; class AsyncPickupSequence { void Capture(float duration, string key) {} Task Wait(float duration, string key) => Task.CompletedTask; public async Task RunExitAsync(float duration, string key) { ";
        const string a = "Func<Task> a = () => { Capture(duration, key); return Wait(0.25f, \"exit\"); };";
        const string b = "Func<Task> b = () => Wait(0.75f, \"pickup\");";
        const string end = "await a(); await b(); Capture(duration, key); } }";
        using var before = Compile(prefix + a + b + end);
        using var after = Compile(prefix.Replace("public async", "void Extra() {} public async") + b + a.Replace("0.25", "0.35") + end);
        CilFamily Family(PEReader pe) => CilFamilies.Read(pe).Single(f => f.Owner.Contains("::RunExitAsync("));
        var left = Family(before); var right = Family(after);
        var pairs = GeneratedPairing.Match(left.Generated, right.Generated);
        Assert.Equal(3, pairs.Length);
        var changed = pairs.Where(p => CilFamilies.LiteralBagDifferences(left.Bodies.Where(c => c.Key == p.Original.Key), right.Bodies.Where(c => c.Key == p.Candidate.Key)).Any()).ToArray();
        var duration = Assert.Single(changed);
        Assert.Contains("string:exit", duration.Original.Witnesses);
        var report = FamilyParity.Compare(left.Bodies.Single(b => b.Identity.OwnerKey == null), [.. left.Bodies.Where(b => b.Identity.OwnerKey != null)], left.Generated, right);
        var state = Assert.Single(report.Types, alias => alias.Key.Contains("<RunExitAsync>d__"));
        INamedTypeSymbol Type(PEReader pe, string name)
        {
            var reference = MetadataReference.CreateFromImage(pe.GetEntireImage().GetContent());
            var context = CSharpCompilation.Create("Reader", references: [Core, reference], options: Options.WithMetadataImportOptions(MetadataImportOptions.All));
            return ((IAssemblySymbol)context.GetAssemblyOrModuleSymbol(reference)!).GetTypeByMetadataName(name)!;
        }
        var oldState = Type(before, state.Key);
        var newState = Type(after, state.Value);
        Assert.Contains(TypeParity.Compare(state.Key, oldState, newState), f => f.Code == "META_FIELD_TYPE" && f.Expected.Contains("DisplayClass"));
        Assert.DoesNotContain(TypeParity.Compare(state.Key, oldState, newState, aliases: report.Types), f => f.Expected.Contains("DisplayClass"));
        Assert.Empty(report.Findings);
        var native = left.Bodies.Single(b => b.Key == duration.Original.Key);
        var paired = report.Pairs[native.Key];
        Assert.NotEqual(native.Signature, paired.Signature);
        Assert.Equal(code, Assert.Single(AlignedCallParity.Compare(native, paired, 0)).Code);
    }

    [CatalogTheory]
    [InlineData("OVERLOAD_PARITY")]
    public void ExplainOnlyTheSelectedOverloadsCallsAndReads(string code)
    {
        const string source = "class Sample { int count; static int Step() => 1; int Split() => count + Step(); int Read(int n) => Split(); int Read(string n) => count + Step(); }";
        using var valid = Compile(source); using var changed = Compile(source.Replace("=> Split();", "=> 0;"));
        var body = CilFamilies.Read(valid).Single(f => f.Owner.Contains("::Read(System.Int32)")).Bodies.Single();
        var original = body with { Fields = [new FieldAccess(0, "this", "count", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" }], Calls = [new CallSite(0, ["Example.dll!Sample::Step()->System.Int32"]) { Result = new("System.Int32", Register.EAX, false, null) }] };
        Assert.Empty(OverloadCoverage.Compare(valid, (int)body.Identity.Token, original));
        using var stub = Compile(source.Replace("=> Split();", "=> throw new System.NotImplementedException();"));
        Assert.Empty(OverloadCoverage.Compare(stub, (int)body.Identity.Token, original));
        var findings = OverloadCoverage.Compare(changed, (int)body.Identity.Token, original);
        Assert.Equal(2, findings.Length);
        Assert.All(findings, f => { Assert.Equal(code, f.Code); Assert.Contains("Read(System.Int32)", f.Expected); });
    }

    [Theory]
    [InlineData("First = value;", false)]
    [InlineData("Second = value;", true)]
    [InlineData("", true)]
    [InlineData("Save(value);", false)]
    public void CompareOnlyDirectSetterStores(string body, bool missing)
    {
        const string prefix = "class Reading { object First, Second; void Save(object value) { First = value; } public void Set(object value) { ";
        using var proof = Compile(prefix + "First = value; } }");
        using var actual = Compile(prefix + body + " } }");
        var finding = FieldParity.MissingSetterStore("Sample", 16, proof, Token(proof, "Set"), actual, Token(actual, "Set"));
        Assert.Equal(missing ? "FIELD_MISSING" : null, finding?.Code);
    }

    [Theory]
    [InlineData(0x9c, "left < right", "(uint)left < (uint)right")]
    [InlineData(0x96, "(uint)left <= (uint)right", "left <= right")]
    public void ReturnTheSetConditionAsABoolean(byte opcode, string correct, string wrong)
    {
        const string signature = "class Reading { public static bool Test(int left, int right) ";
        string Source(string expression) => signature + "=> " + expression + "; }";
        var compilation = CSharpCompilation.Create("Example", [CSharpSyntaxTree.ParseText(Source(correct))], [Core], Options);
        var method = compilation.GetTypeByMetadataName("Reading")!.GetMembers("Test").OfType<IMethodSymbol>().Single();
        byte[] code = [0x39, 0xd1, 0x0f, opcode, 0xc0, 0xc3];
        var proof = IntegerBody.Prove(new([.. Decoder.Create(64, code)], [], true, false), 0, method, new Win64());
        Assert.NotNull(proof);
        using var lifted = Compile(signature + proof + "}");
        using var expected = Compile(Source(correct));
        using var changed = Compile(Source(wrong));
        Assert.True(IntegerParity.Matches(expected, 0x06000001, lifted, 0x06000001));
        Assert.False(IntegerParity.Matches(changed, 0x06000001, lifted, 0x06000001));
    }

    [Fact]
    public void ReportOnlyTheChangedClockOverload()
    {
        const string source = "class ClockWindow { static bool IsInRange(int now, int start, int end) => start <= end ? start <= now && now <= end : start <= now || now <= end; static bool IsInRange(int now) => IsInRange(now, 22, 3); static bool IsInRange(string now) => IsInRange(int.Parse(now)); }";
        var compilation = CSharpCompilation.Create("Example", [CSharpSyntaxTree.ParseText(source)], [Core], Options);
        var method = compilation.GetTypeByMetadataName("ClockWindow")!.GetMembers("IsInRange").OfType<IMethodSymbol>().Single(m => m.Parameters.Length == 3);
        byte[] code = [0x44, 0x39, 0xC2, 0x7F, 0x0B, 0x39, 0xD1, 0x7C, 0x0D, 0x44, 0x39, 0xC1, 0x0F, 0x9E, 0xC0, 0xC3, 0x39, 0xD1, 0x7D, 0x05, 0xEB, 0xF3, 0x31, 0xC0, 0xC3, 0xB8, 1, 0, 0, 0, 0xC3];
        var decoder = Decoder.Create(64, code);
        var proof = IntegerBody.Prove(new([.. decoder], [], true, false), 0, method, new Win64());
        Assert.NotNull(proof);
        int begin = source.IndexOf("=>", StringComparison.Ordinal), end = source.IndexOf(';', begin);
        using var before = Compile(source[..begin] + proof + source[(end + 1)..]);
        using var after = Compile(source.Replace("|| now <= end", "|| now < end"));
        var methods = CilFamilies.Read(before).Where(f => f.Owner.Contains("::IsInRange(")).ToArray();
        Assert.Equal(3, methods.Length);
        using var valid = Compile(source);
        var clock = methods.Single(f => f.Owner.Contains("System.Int32,System.Int32,System.Int32")).Bodies.Single();
        Assert.Empty(ComparisonParity.Compare(clock.Key, before, (int)clock.Identity.Token, valid, (int)clock.Identity.Token, true));
        var findings = methods.SelectMany(f =>
        {
            var body = Assert.Single(f.Bodies);
            var peer = Assert.Single(CilFamilies.Read(after), other => other.Owner == f.Owner).Bodies.Single();
            return ComparisonParity.Compare(body.Key, before, (int)body.Identity.Token, after, (int)peer.Identity.Token, true);
        }).ToArray();
        using var partial = Compile(source.Replace("|| now <= end", "|| now < end")
            .Replace("IsInRange(now, 22, 3)", "throw new System.NotImplementedException()")
            .Replace("IsInRange(int.Parse(now))", "throw new System.NotImplementedException()"));
        Assert.Equal("NUMERIC_CMP_OP_MISMATCH", Assert.Single(ComparisonParity.Compare(clock.Key, before,
            (int)clock.Identity.Token, partial, (int)clock.Identity.Token, true)).Code);
        Assert.Equal(["NUMERIC_CMP_OP_MISMATCH", "OVERLOAD_PARITY"], findings.Select(f => f.Code));
        Assert.All(findings, f => Assert.Contains("IsInRange(System.Int32,System.Int32,System.Int32)->System.Boolean (0,1,0)", f.Expected));
    }

    [Fact]
    public void MatchLocalFunctionsByNameAfterReordering()
    {
        const string prefix = "class Sample { static int Run(int n) { ";
        const string a = "int First(int x) => x + 1; ", b = "int Second(int x) => x + 2; ", end = "return First(n) + Second(n); } }";
        using var before = Compile(prefix + a + b + end); using var after = Compile(prefix + b + a + end);
        GeneratedBody[] Local(PEReader pe) => CilFamilies.Read(pe).Single(f => f.Owner.Contains("::Run(")).Generated;
        var pairs = GeneratedPairing.Match(Local(before), Local(after));
        Assert.Equal(2, pairs.Length);
        Assert.All(pairs, p => Assert.Equal(Assert.Single(p.Original.Witnesses, w => w.StartsWith("local:")), Assert.Single(p.Candidate.Witnesses, w => w.StartsWith("local:"))));
    }

    [Fact]
    public void RequireReciprocalAndConsistentPairingWitnesses()
    {
        GeneratedBody Child(string key, string[] calls, string[] witnesses) => new(key, "Run", "lambda", "()->void", [.. calls], [.. witnesses]);
        var first = Child("a", ["Read", "Store"], ["field:x"]); var second = Child("b", ["Read", "Write"], ["field:y"]);
        var candidates = new[] { Child("c", ["Store"], ["field:y"]), Child("d", ["Write"], ["field:x"]) };
        var pairs = GeneratedPairing.Match([first, second], candidates);
        Assert.Equal("c", pairs.Single(p => p.Original == first).Candidate.Key);
        Assert.Equal("d", pairs.Single(p => p.Original == second).Candidate.Key);
        Assert.Empty(GeneratedPairing.Match([Child("a", [], ["field:x", "string:key"]), Child("b", [], ["field:y"])], [Child("c", [], ["field:x", "field:y"]), Child("d", [], ["string:key"])]));
    }

    [Fact]
    public void KeepOnlyCompleteUnpairedLiteralBags()
    {
        GeneratedBody Child(string key) => new(key, "Run", "lambda", "()->void", ["Wait"], ["parameters:0"]);
        Assert.Empty(GeneratedPairing.Match([Child("a"), Child("b")], [Child("c"), Child("d")]));
        MethodContract Call(int id, string? value) => Body(id) with { Calls = [new CallSite(0, ["Wait"]) { Arguments = [new(0, "duration", "System.Single", value == null ? null : new("scalar", value))] }] };
        MethodContract[] expected = [Call(1, "0.25"), Call(2, "0.5")];
        Assert.Empty(CilFamilies.LiteralBagDifferences(expected, expected.Reverse()));
        Assert.Single(CilFamilies.LiteralBagDifferences(expected, [Call(3, "0.5"), Call(4, "0.35")]));
        Assert.Empty(CilFamilies.LiteralBagDifferences(expected, [Call(3, "0.35"), Call(4, null)]));
        Assert.Empty(CilFamilies.LiteralBagDifferences(expected, [Call(3, "0.35")]));
    }

    [Fact]
    public void AliasOnlyUniqueCapturedFieldsInOneScope()
    {
        GeneratedBody Child(string type, string field) => new(type + field, "Run", "lambda", "()->void", [], []) { Captures = [new("Sequence", type, field)] };
        var first = Child("<>c__DisplayClass0_1", "duration");
        var second = Child("<>c__DisplayClass9_1", "duration");
        Assert.Single(GeneratedPairing.Match([first], [second]));
        Assert.Empty(GeneratedPairing.Match([first], [second, Child("<>c__DisplayClass9_2", "duration")]));
    }

    [Fact]
    public void MatchInlinedGetterResultsOnlyOnTheSameParameterAndField()
    {
        using var pe = Compile("""
            class Meter
            {
                int value, limit;
                public int Value => value;
                public int Limit => limit;
            }
            class Rack
            {
                Meter meter, spare;
                public Meter Meter => meter;
                public Meter Spare => spare;
                static int Read(Rack a, Rack b) => a.Meter.Value;
                static int Other(Rack a, Rack b) => b.Meter.Value;
                static int Changed(Rack a, Rack b) => a.Meter.Limit;
                static int Split(Rack a, Rack b) => a.Meter.Limit + a.Spare.Value;
                static int Missing(Rack a, Rack b) => 0;
            }
            """);
        var native = Body(1) with { Fields = [
            new(128, "arg0", "meter", "Meter", OpAccess.Read, null) { DeclaringType = "Rack" },
            new(129, "arg0.meter", "value", "System.Int32", OpAccess.Read, null) { DeclaringType = "Meter" }
        ] };
        Finding[] Compare(string method) => FieldParity.Compare(native, 128, pe, Token(pe, method));
        Assert.Empty(Compare("Read"));
        foreach (string method in new[] { "Other", "Changed", "Split", "Missing" })
            Assert.Contains(Compare(method), f => f.Code == "FIELD_MISSING" && f.Expected == "arg0.meter: Meter::value");
    }

    [Fact]
    public void ExpandConstructorsAndCopiedStructFieldsButStopCycles()
    {
        using var pe = Compile("struct Pair { public int A, B; public static int Count; } class Base { protected Base(Pair pair) {} } class Sample : Base { Sample(Pair pair) : base(pair) {} static Pair Blank() => default; static Pair Ignore(Pair pair) => Blank(); static Pair Copy(Pair pair) => pair; static Pair Load(ref Pair pair) => pair; static Sample Build(Pair pair) => new Sample(pair); static int Loop(int n) => n == 0 ? 0 : Loop(n - 1); }");
        ExpandedBody[] Expand(string method) => CilClosure.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, method) & 0xffffff), new HashSet<string>()).ToArray();
        var constructors = Expand("Build");
        Assert.Equal([0, 1, 2], constructors.Select(b => b.Path.Length));
        var field = new FieldAccess(0, "arg0", "A", "System.Int32", OpAccess.Read, null) { DeclaringType = "Pair" };
        Assert.False(CilClosure.ExplainsRead(Expand("Ignore"), field));
        Assert.True(CilClosure.ExplainsRead(Expand("Copy"), field));
        Assert.True(CilClosure.ExplainsRead(Expand("Load"), field));
        Assert.False(CilClosure.ExplainsRead(Expand("Load"), field with { Receiver = "arg1" }));
        Assert.All(constructors.Skip(1), b => Assert.Equal(["A", "B"], b.CopiedFields.Select(f => f.Field)));
        Assert.Single(Expand("Loop"));
    }

    [Fact]
    public void CompareBoundHelperArgumentsAndDiagnosticArrayUses()
    {
        using var pe = Compile("""
            class Sample
            {
                static void SetActive(bool value) { if (value) Send("active"); }
                static void Helper(bool value) => SetActive(value);
                static void Before() => SetActive(true);
                static void After() => Helper(false);

                static int Count;
                static string Value, Tag;
                static void Send(string key) => Count = key.Length;
                static void Store(string key) { Value = key; Tag = "detail"; }
                static void Stored() => Store("detail");
                static void Removed() => Store(null);
                static void Use(string message, string key) { Write(message); Write(key); Count = key.Length; }
                static void Used() => Use("logged", "read");
                static void LogFormat(string format, params object[] args) {}
                static void Work() => Send("detail");
                static void Original() => Work();
                static void Forward(string key) => Send(key);
                static void Kept() => Forward("detail");
                static void Twice() { Forward("detail"); Forward("detail"); }
                static void Write(string message) => LogFormat("{0}", message);
                static void Over<T>(string x) => Value = x;
                static void Over<T>(T x) {}
                static void Over<T>(T a, string b) => Value = b;
                static void Over<T>(string a, string b) => Write(b);
                static void OverLogged() => Over<string>(null, "detail");
                static void OverStored() => Over<string>("detail");
                static void OverRemoved() => Over<string>(null);
                static void WriteG<T>(string message) => Write(message);
                static void Generic() => WriteG<int>("detail");
                static void LiteralDisplay() => LogFormat("[\"detail\",\"other\"]");
                static void WriteArray(params object[] values) => LogFormat("{0}", values);
                static void FailArray(object[] values) => throw new System.NotImplementedException("stub");
                static void ForwardArray(params object[] values) { WriteArray(values); if (Bad) FailArray(values); }
                static void ForwardedArray() => ForwardArray("detail");
                static void LoggedInstead() { WriteArray("detail"); ForwardArray(); }
                static void WrittenArray() => WriteArray("detail");
                static void RemovedArray() => WriteArray((object)null);
                static void Wrapped() => Write("detail");
                static void Log() => LogFormat("{0}", "detail");

                static void Fail() => throw new System.InvalidOperationException();
                static string Message() { if (++Count == 0) Fail(); return "detail"; }
                static void SentWithKey() { Write("key"); Send(Message()); }
                static void RemovedMessage() { Write("key"); Send(null); }
                static string Echo(string s) => s;
                static string ReadEcho(string s) { Count = s.Length; return s; }
                static void NativeMessage() { Message(); Send("detail"); }
                static void NativeEcho() { Echo(null); Send("detail"); }
                static void NativeReadEcho() { ReadEcho(null); Send("detail"); }
                static void EchoSend() => Send(Echo("detail"));
                static void EchoChoice(bool flag) { var s = Echo("detail"); Send(flag ? s : null); }
                static void EchoWrite() => Write(Echo("detail"));
                static bool Bad;
                static void FailChars(System.Collections.Generic.IEnumerable<char> x) => throw new System.NotImplementedException("stub");
                static void ForwardChars(System.Collections.Generic.IEnumerable<char> x) { if (Bad) FailChars(x); }
                static void ForwardPair(string msg, string key) { Write(msg); if (Bad) FailChars(key); }
                static void CharsBefore() => ForwardChars("detail");
                static void CharsAfter() => ForwardChars(null);
                static void PairBefore() => ForwardPair("message", "key");
                static void PairNoMessage() => ForwardPair(null, "key");
                static void PairNoKey() => ForwardPair("message", null);
                static void ForwardNull() => Forward(null);
                static bool StoreKey(string key) { Value = key; return true; }
                static void StoreKeyBefore() => StoreKey("detail");
                static void StoreKeyAfter() => StoreKey(null);
                static void EchoDropped() => Echo("detail");
                static void Fail(bool b) => throw null;
                static string Choose(bool b) { if (b) Fail(b); return "detail"; }
                static string NormalMessage(bool b) { if (b) { Fail(); return null; } return "detail"; }
                static void Fail(string message) => throw new System.InvalidOperationException(message);
                static void FailAfterSend() { Send("detail"); throw null; }
                static void Extracted() => FailAfterSend();
                static void BeforeExtraction() { Send("detail"); throw null; }
                static void ConditionalSetter(bool b) { if (b) Fail(); System.Environment.SetEnvironmentVariable("key", "detail"); }
                static void UnreachableSetter() { Fail(); System.Environment.SetEnvironmentVariable("key", "detail"); }
                static void Tick() {}
                static void Frame() => Tick();
                static void Guarded(bool b) { if (b) Fail("bad"); Send("detail"); }
                static void GuardedNull(bool b) { if (b) Fail("bad"); Send(null); }
                static void NormalSend(bool b) => Send(NormalMessage(b));
                static System.Collections.Generic.IEnumerable<char> Characters() => "detail";
                static void Send(string key, System.Collections.Generic.IEnumerable<char> chars) { Value = key; Count = chars.GetHashCode(); }
                static void SendChars(System.Collections.Generic.IEnumerable<char> chars) => Count = chars.GetHashCode();
                static void SendOnlyCharacters() => SendChars(Characters());
                static void DropOnlyCharacters() { Characters(); SendChars(null); }
                static void SendCharacters() => Send("key", Characters());
                static void DropCharacters() { Characters(); Send("key", null); }
                static void Chosen(bool b) => Send(Choose(b));
                static void Dropped(bool b) { Choose(b); Send(null); }
                static void EnvironmentKey() => System.Environment.SetEnvironmentVariable("key", Message());
                static void EchoDiscard() { Echo("detail"); Send(null); }
                static void EchoLog() { Send(null); LogFormat("{0}", Echo("detail")); }
                static void ReadEchoLog() { Send(null); LogFormat("{0}", ReadEcho("detail")); }
                static void MissingWrite() => Write(null);
                static void NoCalls() {}
                static string Select(bool flag, string a, string b) => flag ? a : b;
                static void EqualArgs(bool flag) => Send(Select(flag, "detail", "detail"));
                static void DifferentArgs(bool flag) => Send(Select(flag, "detail", "other"));
                static void Pick(bool flag, string a, string b) => Send(flag ? a : b);
                static void PickEqual(bool flag) => Pick(flag, "detail", "detail");
                static void PickDifferent(bool flag) => Pick(flag, "detail", "other");
                static void Direct(bool flag) => Send(flag ? "detail" : "other");
                static void LogChoice(bool flag) => LogFormat(Select(flag, "detail", "other"));
                static string Same() => "detail";
                static string Different() => "other";
                static void Logged() => LogFormat("{0}", Message());
                static void Sent() => Send(Message());
                static void Joined(bool flag) => Send(flag ? Message() : Same());
                static void Mixed(bool flag) => Send(flag ? Message() : Different());
                static void Unknown(bool flag, string key) => Send(flag ? Message() : key);
            }
            """);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        Assert.Equal("BOOL_ARG_INVERSION", Assert.Single(IlCalls.Compare(Read("Before"), 0, pe, Token(pe, "After"))).Code);
        var log = Read("Log");
        var options = Reports.Policy(null) with { LogCalls = [Assert.Single(Assert.Single(log.Calls).Candidates)] };
        Assert.Contains(IlCalls.Compare(Read("Work"), 0, pe, Token(pe, "Wrapped"), options: options), f => f.Code == "CONST_STRING_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(Read("Work"), 0, pe, Token(pe, "Kept"), options: options), f => f.Code == "CONST_STRING_MISSING");
        Assert.Contains(IlCalls.Compare(Read("Work"), 0, pe, Token(pe, "Logged"), options: options), f => f.Code == "CONST_STRING_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(Read("Work"), 0, pe, Token(pe, "Sent"), options: options), f => f.Code == "CONST_STRING_MISSING");
        bool Missing(string name) => IlCalls.Compare(Read("Work"), 0, pe, Token(pe, name), options: options, originalMethod: _ => true).Any(f => f.Code == "CONST_STRING_MISSING");
        Assert.False(Missing("Work"));
        Assert.False(Missing("Original"));
        string[] MissingArguments(string native, string candidate) => [.. IlCalls.Compare(Read(native), 0, pe, Token(pe, candidate), options: options, originalPe: pe)
            .Where(f => f.Code == "CONST_STRING_MISSING").Select(f => f.Expected)];
        Assert.Empty(MissingArguments("Stored", "Stored"));
        Assert.Equal(["detail"], MissingArguments("Stored", "Removed"));
        Assert.Empty(MissingArguments("Used", "Used"));
        Assert.Empty(IlCalls.Compare(Read("Wrapped"), 0, pe, Token(pe, "Wrapped"), options: options, originalPe: pe));
        foreach (string changed in new[] { "MissingWrite", "NoCalls" })
            Assert.Contains(IlCalls.Compare(Read("Wrapped"), 0, pe, Token(pe, changed), options: options, originalPe: pe), f => f.Code == "LOG_STRING_MISSING");
        Assert.True(Missing("EchoLog"));
        Assert.False(Missing("ReadEchoLog"));
        Assert.Empty(MissingArguments("NativeMessage", "Sent"));
        Assert.Equal(["detail"], MissingArguments("NativeMessage", "Logged"));
        Assert.Empty(MissingArguments("NativeEcho", "EchoSend"));
        Assert.Equal(["detail"], MissingArguments("NativeEcho", "EchoLog"));
        Assert.Empty(MissingArguments("NativeReadEcho", "ReadEchoLog"));
        Assert.True(Missing("Wrapped"));
        Assert.False(Missing("Joined"));
        Assert.False(Missing("EqualArgs"));
        Assert.True(Missing("DifferentArgs"));
        Assert.False(Missing("PickEqual"));
        Assert.True(Missing("PickDifferent"));
        Assert.True(Missing("Direct"));
        Assert.Empty(IlCalls.Compare(Read("DifferentArgs"), 0, pe, Token(pe, "DifferentArgs"), originalPe: pe));
        Assert.Empty(IlCalls.Compare(Read("LogChoice"), 0, pe, Token(pe, "LogChoice"), options: options, originalPe: pe));
        Assert.Contains(IlCalls.Compare(Read("LogChoice"), 0, pe, Token(pe, "NoCalls"), options: options, originalPe: pe),
            f => f.Code == "LOG_STRING_MISSING" && f.Expected == "[\"detail\",\"other\"]");
        foreach (string unchanged in new[] { "Wrapped", "DifferentArgs" })
            Assert.Empty(IlCalls.Compare(Read(unchanged), 0, pe, Token(pe, unchanged), options: options));
        foreach (string stub in new[] {
            "[assembly:System.Runtime.CompilerServices.ReferenceAssembly] class Sample { static void Store(string key) {} }",
            "class Sample { static void Store(string key) => throw new System.NotImplementedException(\"stub\"); }",
            "class Sample { static void Store(string key) => throw null; }" })
        {
            using var reference = Compile(stub);
            Assert.Contains(IlCalls.Compare(Read("Stored"), 0, pe, Token(pe, "Removed"), originalPe: reference),
                f => f.Code == "CONST_STRING_MISSING" && f.Expected == "detail");
            Assert.Empty(MissingWithReference("Stored", "Stored", reference));
        }
        Finding[] MissingWithReference(string from, string to, PEReader reference) =>
            IlCalls.Compare(Read(from) with { Key = "same" }, 0, pe, Token(pe, to), options: options, originalPe: reference)
                .Where(f => f.Code.EndsWith("STRING_MISSING", StringComparison.Ordinal)).ToArray();
        Assert.Equal("LOG_STRING_MISSING", Assert.Single(MissingWithReference("Generic", "NoCalls", pe)).Code);
        Assert.Contains(IlCalls.Compare(Read("EchoSend"), 0, pe, Token(pe, "EchoLog"), options: options),
            f => f.Code == "CONST_STRING_MISSING" && f.Expected == "detail");
        Assert.Empty(IlCalls.Compare(Read("EchoLog"), 0, pe, Token(pe, "EchoLog"), options: options));
        Assert.Contains(IlCalls.Compare(Read("EchoSend"), 0, pe, Token(pe, "EchoDiscard"), options: options),
            f => f.Code == "CONST_STRING_MISSING" && f.Expected == "detail");
        Assert.Contains(IlCalls.Compare(Read("EchoSend"), 0, pe, Token(pe, "EchoChoice"), options: options),
            f => f.Code == "CONST_STRING_MISSING" && f.Expected == "detail");
        Assert.Empty(IlCalls.Compare(Read("EchoWrite"), 0, pe, Token(pe, "EchoWrite"), options: options));
        Assert.DoesNotContain(IlCalls.Compare(Read("EchoSend"), 0, pe, Token(pe, "Work"), options: options), f => f.Code == "CONST_STRING_MISSING");
        Assert.Empty(MissingWithReference("CharsBefore", "CharsBefore", pe));
        foreach (var (from, to, code, text) in new[] {
            ("CharsBefore", "CharsAfter", "CONST_STRING_MISSING", "detail"),
            ("PairBefore", "PairNoMessage", "LOG_STRING_MISSING", "message"),
            ("PairBefore", "PairNoKey", "CONST_STRING_MISSING", "key") })
        {
            var finding = Assert.Single(MissingWithReference(from, to, pe));
            Assert.Equal((code, text), (finding.Code, finding.Expected));
        }
        using var conditionalStub = Compile("""
            class Sample {
                static bool bad;
                static void Forward(string s) { if (bad) Fail(s); }
                static void Fail(string s) => throw new System.NotImplementedException("stub");
            }
            """);
        var lost = Assert.Single(MissingWithReference("Kept", "ForwardNull", conditionalStub));
        Assert.Equal(("CONST_STRING_MISSING", "detail"), (lost.Code, lost.Expected));
        Assert.Empty(MissingWithReference("ForwardedArray", "ForwardedArray", pe));
        var forwarded = Assert.Single(MissingWithReference("ForwardedArray", "LoggedInstead", pe));
        Assert.Equal(("CONST_STRING_MISSING", "detail"), (forwarded.Code, forwarded.Expected));
        var diagnostic = Assert.Single(MissingWithReference("WrittenArray", "RemovedArray", pe));
        Assert.Equal(("LOG_STRING_MISSING", "detail"), (diagnostic.Code, diagnostic.Expected));
        using var throwingSend = Compile("class Sample { static void Forward(string s) => Send(s); static void Send(string s) => throw null; }");
        Assert.Equal("detail", Assert.Single(MissingWithReference("Kept", "ForwardNull", throwingSend)).Expected);
        Assert.Contains(IlCalls.Compare(Read("StoreKeyBefore"), 0, pe, Token(pe, "StoreKeyAfter")),
            f => f.Code == "CONST_STRING_MISSING" && f.Expected == "detail");
        Assert.Contains(IlCalls.Compare(Read("EchoDropped"), 0, pe, Token(pe, "NoCalls")),
            f => f.Code == "CONST_STRING_MISSING" && f.Expected == "detail");
        Assert.Empty(MissingArguments("BeforeExtraction", "Extracted"));
        Assert.Contains("detail", MissingArguments("ConditionalSetter", "UnreachableSetter"));
        Assert.False(LiteralParity.NeedsStrings(Read("Frame"), hasReference: true));
        Assert.Equal(["detail"], MissingArguments("Guarded", "GuardedNull"));
        Assert.Equal(["detail"], MissingArguments("SendOnlyCharacters", "DropOnlyCharacters"));
        Assert.Empty(MissingWithReference("NormalSend", "NormalSend", pe));
        Assert.Equal("detail", Assert.Single(MissingWithReference("SendCharacters", "DropCharacters", pe)).Expected);
        Assert.Equal("detail", Assert.Single(MissingWithReference("Chosen", "Dropped", pe)).Expected);
        using var nullMessage = Compile("""
            class Sample {
                static string Message() => null;
                static void EnvironmentKey() => System.Environment.SetEnvironmentVariable("key", Message());
            }
            """);
        Assert.Contains(IlCalls.Compare(Read("EnvironmentKey"), 0, nullMessage, Token(nullMessage, "EnvironmentKey"), originalPe: pe),
            f => f.Code == "CONST_STRING_MISSING" && f.Expected == "detail");
        Assert.Empty(MissingWithReference("OverLogged", "OverLogged", pe));
        Assert.Equal("detail", Assert.Single(MissingWithReference("SentWithKey", "RemovedMessage", pe)).Expected);
        Assert.Equal("detail", Assert.Single(MissingWithReference("OverStored", "OverRemoved", pe)).Expected);
        var choice = Assert.Single(MissingWithReference("LogChoice", "NoCalls", pe));
        var literal = Assert.Single(MissingWithReference("LiteralDisplay", "NoCalls", pe));
        Assert.Equal(choice.Expected, literal.Expected);
        Assert.NotEqual(choice.Fingerprint, literal.Fingerprint);
        using var changedPe = Compile("class Sample { static int Count; static void Store(string key) { Count++; } static void Removed() => Store(null); }");
        foreach (var reference in new[] { pe, null })
            Assert.Contains(IlCalls.Compare(Read("Stored"), 0, changedPe, Token(changedPe, "Removed"), originalPe: reference),
                f => f.Code == "CONST_STRING_MISSING" && f.Expected == "detail");
        Assert.True(Missing("Mixed"));
        Assert.True(Missing("Unknown"));
        var twice = Read("Twice");
        var partial = twice with { Calls = [twice.Calls[0], Read("Work").Calls[0] with { Site = twice.Calls[1].Site }] };
        Assert.DoesNotContain(IlCalls.Compare(partial, 0, pe, Token(pe, "Twice")), f => f.Code == "CALLEE_MISSING");
        var target = Assert.Single(Read("Work").Calls).Candidates.Single();
        var wrapper = Assert.Single(Read("Kept").Calls).Candidates.Single();
        var critical = options with { CriticalCalls = [target] };
        var empty = Read("Work") with { Calls = [] };
        Assert.Contains(IlCalls.Compare(empty, 0, pe, Token(pe, "Kept"), options: critical, originalMethod: _ => false), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.DoesNotContain(IlCalls.Compare(empty, 0, pe, Token(pe, "Kept"), options: critical, originalMethod: name => name == wrapper), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.Single(log.StringSinks);
        Assert.Equal("CONST_STRING_MISSING", Assert.Single(LiteralParity.Strings(Read("Work"), log, 0, options)).Code);
        Assert.Empty(LiteralParity.Strings(Read("Work"), Read("Work"), 0, options));
    }

    [Theory]
    [InlineData(1, false, false, 60)]
    [InlineData(1, false, true, 60)]
    [InlineData(2, false, false, 45)]
    [InlineData(3, false, false, 35)]
    [InlineData(1, true, false, 120)]
    [InlineData(2, true, false, 90)]
    [InlineData(3, true, false, 75)]
    [InlineData(1, true, true, 160)]
    public void LimitEachExpansionByItsDepth(int depth, bool absent, bool sameType, int limit)
    {
        string helper = "static void Touch() {} public static void AtLimit() {" + string.Concat(Enumerable.Repeat("Touch();", limit - 1)) + "} public static void TooLarge() {" + string.Concat(Enumerable.Repeat("Touch();", limit)) + "}";
        string body = "Target.AtLimit(); Target.TooLarge();";
        string entry = depth switch { 1 => body, 2 => "Hop();", _ => "Step();" };
        using var pe = Compile("class Target {" + helper + (sameType ? "public static void Root(){" + entry + "}" : "") + "} class Other { static void Hop(){" + body + "} static void Step(){Hop();}" + (!sameType ? "public static void Root(){" + entry + "}" : "") + "}");
        HashSet<string> calls = absent ? [] : ["Example.dll!Target::AtLimit()->System.Void", "Example.dll!Target::TooLarge()->System.Void"];
        var expanded = CilClosure.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Root") & 0xffffff), calls).Where(b => b.Path.Length == depth).ToArray();
        Assert.Contains("::AtLimit(", Assert.Single(expanded).Contract.Signature);
    }

    [Fact]
    public void DecodeSwitchArmsMathAndVirtualFunctionPointers()
    {
        using var pe = Compile("using System; class Sample { int Field; virtual protected int Read(int n) => n; Func<int,int> Bind() => Read; int Select(int n) { switch(n) { case 0: return Field / n; case 1: return n & 3; case 2: return n ^ 17; case 3: return n + Field; default: return 9; } } }");
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        var body = Read("Select");
        Assert.Equal([0L, 1L, 2L, 3L], Assert.Single(body.Switches).Arms.SelectMany(a => a.Cases));
        Assert.Contains(body.Flow, block => block.Edges.Count(e => e.Kind == "case") == 4);
        Assert.Equal(new[] { "add", "and", "div", "xor" }, body.Operations.Select(o => o.Operator).Order());
        Assert.Equal(2, body.Fields.Count(f => f.Field == "Field" && f.Receiver == "this"));
        var callback = Assert.Single(Read("Bind").Delegates);
        Assert.Equal("this", callback.Target?.Origin);
        Assert.Contains("Sample::Read(System.Int32)", callback.Method);
    }

    [Fact]
    public void ExpandALargeAccessorWithoutPromotingItsPathEvidence()
    {
        string calls = string.Concat(Enumerable.Repeat("Touch();", 162));
        using var pe = Compile("class Sample { static int count; static void Touch() { count++; } static int Count { get {" + calls + "return count; } } static int Root(bool read) => read ? Count : 0; }");
        var expanded = CilClosure.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Root") & 0xffffff), new HashSet<string>()).Take(2).ToArray();
        Assert.Single(expanded[0].Contract.Predicates);
        Assert.Empty(expanded[0].Contract.Fields);
        Assert.Single(expanded[1].Path);
        Assert.Equal("count", Assert.Single(expanded[1].Contract.Fields).Field);
    }

    [Fact]
    public void DecodeGenericCallsAndDoNotTransferLocalsAcrossFinally()
    {
        using var pe = Compile("class Box<T> { public static V Pass<V>(T item, V value) => value; } class Sample { static double Read(int n) { try { return Box<string>.Pass(\"value\", 1.75); } finally { Box<int>.Pass(n, 2); } } }");
        var body = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Read") & 0xffffff));
        Assert.True(body.OpaqueHandler);
        Assert.False(body.CompleteExtent);
        Assert.Contains(body.Calls, c => c.GenericArguments is ["System.Double"] && c.Candidates[0].Contains("(System.String,System.Double)->System.Double"));
        Assert.Contains(body.Calls, c => c.GenericArguments is ["System.Int32"]);
        Assert.Contains(body.Literals, l => l.Width == 8 && l.Text == "1.75d");
    }

    [CatalogTheory]
    [InlineData("BOOL_FIELD_WRITE_MISMATCH")]
    public void RequireTheNonzeroInitializerOnTheParent(string code)
    {
        const string source = "class Sample { bool Ready; int Count; Sample(int count) { Ready = true; } Sample() BODY }";
        using var valid = Compile(source.Replace("BODY", ": this(0) {}"));
        using var child = Compile(source.Replace("BODY", "{ _ = new Sample(0); }"));
        var reader = valid.GetMetadataReader();
        int token = MetadataTokens.GetToken(reader.MethodDefinitions.Last());
        var contract = Body(token) with { Fields = [new(128, "this", "Ready", "System.Boolean", OpAccess.Write, "true"), new(129, "this", "Count", "System.Int32", OpAccess.Write, "0")] };
        Assert.Empty(FieldParity.Compare(contract, 128, valid, token));
        Assert.Equal(code, Assert.Single(FieldParity.Compare(contract, 128, child, token)).Code);
    }

    [CatalogTheory]
    [InlineData("INT_FIELD_WRITE_MISMATCH", "FLOAT_FIELD_WRITE_MISMATCH")]
    public void CompareTypedFieldStoresInEmittedIl(params string[] codes)
    {
        using var pe = Compile("class Sample { bool Enabled; int Count; float Rate; void Reset() { Enabled = false; Count = 10; Rate = 0.25f; } }");
        int token = Token(pe, "Reset");
        var contract = Body(token) with { Fields = [new(128, "this", "Enabled", "System.Boolean", OpAccess.Write, "true"), new(132, "this", "Count", "System.Int32", OpAccess.Write, "1000"), new(140, "this", "Rate", "System.Single", OpAccess.Write, "0.5f")] };
        Assert.Equal(["BOOL_FIELD_WRITE_MISMATCH", codes[0], codes[1]], FieldParity.Compare(contract, 128, pe, token).Select(f => f.Code));
    }

    [CatalogTheory]
    [InlineData("CALLEE_MISSING", "EXTRA_CRITICAL_CALL", "UNITY_LIFECYCLE_OVERLOAD_MISMATCH")]
    public void DistinguishParentingOverloadsFromTheSetterAlias(params string[] codes)
    {
        const string source = "namespace UnityEngine { public class Transform { public Transform parent { set {} } public void SetParent(Transform t) {} public void SetParent(Transform t, bool world) {} public virtual void Remove() {} public void Sync(Transform other) { BODY } } }";
        PEReader Candidate(string body) => Compile(source.Replace("BODY", body), "UnityEngine.CoreModule");
        using var removal = Candidate("other.Remove();");
        using var setter = Candidate("other.parent = this;");
        using var one = Candidate("other.SetParent(this);");
        using var two = Candidate("other.SetParent(this, false);");
        var token = Token(removal, "Sync");
        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var expected = CilContract.Read(removal, handle);
        Assert.Empty(IlCalls.Compare(expected, 0, removal, token));
        Assert.Equal([codes[0], codes[1]], IlCalls.Compare(expected, 0, setter, token).Select(f => f.Code));
        var parent = CilContract.Read(one, handle);
        Assert.Empty(IlCalls.Compare(parent, 0, setter, token));
        Assert.Contains(IlCalls.Compare(parent, 0, two, token), f => f.Code == codes[2]);
    }

    [CatalogTheory]
    [InlineData("TRUNCATED_CALLEE_MISSING")]
    public void ReportAbsentResolvedCallsButNotAnAmbiguousCall(string code)
    {
        using var pe = Compile("class Sample { int Read() => 17; }");
        int token = Token(pe, "Read");
        string[] signatures = ["Example.dll!Writer::Write()->System.Void", "Example.dll!Store::Write<System.Int32>(System.Int32)->System.Void", "Example.dll!IWriter::Write()->System.Void slot 3 receiver Writer", "Example.dll!Writer::WriteLater()->System.Void slot 4"];
        var body = Body(token) with { Calls = [.. signatures.Select((s, i) => new CallSite((ulong)(128 + i), [s]) { Result = new("System.Void", Register.None, false, null) }), new(140, ["first", "second"])] };
        var findings = IlCalls.Compare(body, 128, pe, token);
        Assert.Equal(signatures.Select(s => s.Split(" slot ")[0]), findings.Select(f => f.Expected));
        Assert.All(findings, f => Assert.Equal("CALLEE_MISSING", f.Code));
        var partial = body with { CompleteExtent = false, Fragments = [new(1, 2, 0)] };
        var fragment = Assert.Single(IlCalls.Compare(partial, 128, pe, token));
        Assert.Equal(code, fragment.Code);
        Assert.Equal(signatures[1], fragment.Expected);
        Assert.Empty(IlCalls.Compare(partial with { Fragments = [] }, 128, pe, token));
    }

    [CatalogTheory]
    [InlineData("DELEGATE_MISSING", "DELEGATE_ORDER_MISMATCH")]
    public void CompareEightRegistrationsAndAbstainOnUnknownTarget(params string[] codes)
    {
        string[] keys = Enumerable.Range(0, 8).Select(i => "k" + i).ToArray();
        string[] callbacks = keys.Select((_, i) => $"Example.dll!RecordSerializer::Read{i}(System.Object)->System.Int32").ToArray();
        const string register = "Example.dll!RecordSerializer::Register(System.String,System.Func`2<System.Object,System.Int32>)->System.Void";
        string methods = string.Join(' ', keys.Select((_, i) => $"static int Read{i}(object record) => {i};"));
        string Table(int[] order) => "using System; class RecordSerializer { static void Register(string key, Func<object,int> reader) {} " + methods + " static RecordSerializer() {" + string.Join(' ', order.Select(i => $"Register(\"{keys[i]}\", new Func<object,int>(Read{i}));")) + "} }";
        var order = Enumerable.Range(0, 8).ToArray();
        using var pe = Compile(Table(order));
        int token = Token(pe, ".cctor");
        var contract = Body(token) with
        {
            Delegates = keys.Select((_, i) => new DelegateBinding((ulong)(128 + 3 * i), "ctor", new("integer", "0"), callbacks[i])).ToArray(),
            Usages = keys.Select((s, i) => new SlotUse((ulong)(128 + 3 * i), new(5, i, s))).ToArray(),
            Calls = keys.Select((s, i) => new CallSite((ulong)(130 + 3 * i), [register]) { Arguments = [new(0, "key", "System.String", new("usage", s, (uint)i)), new(1, "reader", "System.Func`2<System.Object,System.Int32>", new("delegate", callbacks[i]))] }).ToArray()
        };
        Assert.Empty(IlCalls.Compare(contract, 128, pe, token));
        (order[2], order[4]) = (order[4], order[2]);
        using var swapped = Compile(Table(order));
        Assert.Equal(codes[1], Assert.Single(IlCalls.Compare(contract, 128, swapped, token)).Code);
        using var removed = Compile(Table(order[..^1]));
        Assert.Contains(IlCalls.Compare(contract, 128, removed, token), f => f.Code == codes[0]);
        var partial = contract with { Calls = [.. contract.Calls.SkipLast(1), contract.Calls[^1] with { Candidates = [] }] };
        Assert.Null(RegistrationOrder.Native(partial));
        Assert.Empty(IlCalls.Compare(partial, 128, swapped, token));
    }

    [Fact]
    public void ExtraCriticalCallRunsWithUnknownArgsAndRuntimeHelpersButAbstainsOnUnresolvedCall()
    {
        const string source = """
            namespace UnityEngine
            {
                public class GameObject { public void SetActive(bool value) {} }
            }
            class Sample
            {
                static void Work(int value) {}
                static void Run(UnityEngine.GameObject target, int value) { Work(value); target.SetActive(true); }
            }
            """;
        using var pe = Compile(source, "UnityEngine.CoreModule");
        int token = Token(pe, "Run");
        var resolvedCall = new CallSite(128, ["UnityEngine.CoreModule.dll!Sample::Work(System.Int32)->System.Void"])
        {
            Arguments = [new(0, "value", "System.Int32", null)],
            Result = new("System.Void", Register.None, false, null)
        };
        var runtimeHelper = new CallSite(132, []) { IsRuntimeHelper = true };
        var bounded = Body(token) with
        {
            Calls = [resolvedCall, runtimeHelper],
            Unknowns =
            [
                new(128, "unknown value at position 0"),
                new(132, "unresolved call"),
                new(134, "unresolved native effect")
            ]
        };
        var extra = Assert.Single(IlCalls.Compare(bounded, 128, pe, token), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.Equal("UnityEngine.CoreModule.dll!UnityEngine.GameObject::SetActive(System.Boolean)->System.Void", extra.Actual);

        var withIndirect = bounded with
        {
            Calls = [.. bounded.Calls, new CallSite(136, [])],
            Unknowns = [.. bounded.Unknowns, new(136, "unresolved call")]
        };
        Assert.DoesNotContain(IlCalls.Compare(withIndirect, 128, pe, token), f => f.Code == "EXTRA_CRITICAL_CALL");

        var opaque = bounded with { OpaqueHandler = true };
        Assert.DoesNotContain(IlCalls.Compare(opaque, 128, pe, token), f => f.Code == "EXTRA_CRITICAL_CALL");
    }

    [Fact]
    public void CheckExtraGameCallsCatchesFabricatedCallsAndReconcilesInlinedHelpers()
    {
        const string source = """
            using System;
            class Sample
            {
                int State;
                int Count => State;
                static void Keep() {}
                static void Fabricated() {}
                static void InlinedCalleeHelper() => Keep();
                void InlinedFieldHelper() { State = 7; }
                void WithFabricated() { Keep(); Fabricated(); }
                void WithInlinedCallee() { Keep(); InlinedCalleeHelper(); }
                void WithInlinedField() { Keep(); InlinedFieldHelper(); }
                int WithGetterAndArray() { Keep(); int[] data = [1, 2, 3, 4]; return Count + data[0]; }
            }
            """;
        using var pe = Compile(source);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        var callerContract = Body(Token(pe, "WithFabricated")) with
        {
            Calls = [new CallSite(128, ["Example.dll!Sample::Keep()->System.Void"]) { Result = new("System.Void", Register.None, false, null) }],
            Fields = [new FieldAccess(132, "this", "State", "System.Int32", OpAccess.Write, "7") { DeclaringType = "Sample" }]
        };
        var helpers = new Dictionary<string, MethodContract>(StringComparer.Ordinal)
        {
            ["Example.dll!Sample::Fabricated()->System.Void"] = Read("Fabricated"),
            ["Example.dll!Sample::InlinedCalleeHelper()->System.Void"] = Read("InlinedCalleeHelper"),
            ["Example.dll!Sample::InlinedFieldHelper()->System.Void"] = Read("InlinedFieldHelper"),
        };
        MethodContract? Resolve(string name) => helpers.GetValueOrDefault(name);
        var enabled = Reports.Policy(null, extraGameCalls: true);
        var disabled = Reports.Policy(null, extraGameCalls: false);

        var caught = Assert.Single(IlCalls.Compare(callerContract, 128, pe, Token(pe, "WithFabricated"), options: enabled, resolveOriginal: Resolve), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.Equal("Example.dll!Sample::Fabricated()->System.Void", caught.Actual);
        Assert.DoesNotContain(IlCalls.Compare(callerContract, 128, pe, Token(pe, "WithFabricated"), options: disabled, resolveOriginal: Resolve), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.DoesNotContain(IlCalls.Compare(callerContract, 128, pe, Token(pe, "WithInlinedCallee"), options: enabled, resolveOriginal: Resolve), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.DoesNotContain(IlCalls.Compare(callerContract, 128, pe, Token(pe, "WithInlinedField"), options: enabled, resolveOriginal: Resolve), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.DoesNotContain(IlCalls.Compare(callerContract, 128, pe, Token(pe, "WithGetterAndArray"), options: enabled, resolveOriginal: Resolve), f => f.Code == "EXTRA_CRITICAL_CALL");
    }

    [Fact]
    public void DenoiseCompilerGeneratedBclThrowHelperAndEmptyArrayAllocation()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            class Sample
            {
                public int ReadItem(List<int> items, int index) => items[index];
                public int Stub(List<int> items, int index) => 0;
                public int[] EmptyNew() => new int[0];
                public int[] NonEmptyNew() => new int[2];
                public int[] EmptyStub() => null;
            }
            """;
        using var pe = Compile(source);

        var throwHelperNative = Body(Token(pe, "ReadItem")) with
        {
            Calls =
            [
                new CallSite(128, ["mscorlib.dll!System.ThrowHelper::ThrowArgumentOutOfRangeException()->System.Void"])
                {
                    Result = new("System.Void", Register.None, false, null)
                }
            ]
        };
        Assert.DoesNotContain(IlCalls.Compare(throwHelperNative, 128, pe, Token(pe, "ReadItem")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(throwHelperNative, 128, pe, Token(pe, "Stub")), f => f.Code == "CALLEE_MISSING");

        var arrayEmptyNative = Body(Token(pe, "EmptyNew")) with
        {
            Calls =
            [
                new CallSite(128, ["mscorlib.dll!System.Array::Empty<System.Int32>()->System.Int32[]"])
                {
                    Result = new("System.Int32[]", Register.None, false, null)
                }
            ]
        };
        Assert.DoesNotContain(IlCalls.Compare(arrayEmptyNative, 128, pe, Token(pe, "EmptyNew")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(arrayEmptyNative, 128, pe, Token(pe, "NonEmptyNew")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(arrayEmptyNative, 128, pe, Token(pe, "EmptyStub")), f => f.Code == "CALLEE_MISSING");
    }

    [CatalogTheory]
    [InlineData("DELEGATE_INVOKE_MISSING")]
    public void DetectOmittedDelegateFieldInvocation(string code)
    {
        const string source = """
            using System;
            class Notifier
            {
                public Action<int> Started;
                public int Current;
                public void MarkDone() { Current++; }
                public void FireStarted() { MarkDone(); Started?.Invoke(Current); }
                public void StubHelper() { throw new NotImplementedException(); }
            }
            class Runner
            {
                Notifier _notifier;
                int _state;
                public void BrokenMarkOnly() { _notifier.MarkDone(); _state = 1; }
                public void FixedDirect() { _notifier.MarkDone(); _notifier.Started?.Invoke(_notifier.Current); _state = 1; }
                public void FixedViaHelper() { _notifier.FireStarted(); _state = 1; }
                public void FixedViaForwardedArg() { _notifier.MarkDone(); Fire(_notifier.Started, _notifier.Current); _state = 1; }
                public void FixedViaForwardedArgInTryFinally() { try { _notifier.MarkDone(); Fire(_notifier.Started, _notifier.Current); } finally { Cleanup(); } _state = 1; }
                public void FixedViaStubHelper() { _notifier.StubHelper(); _state = 1; }
                static void Fire(Action<int> callback, int value) { callback?.Invoke(value); }
                static void Cleanup() {}
            }
            """;
        using var pe = Compile(source);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        var native = Body(Token(pe, "BrokenMarkOnly")) with
        {
            Calls =
            [
                new CallSite(0x130, ["Example.dll!Notifier::MarkDone()->System.Void"])
                {
                    Result = new("System.Void", Register.None, false, null)
                }
            ],
            DelegateInvokes =
            [
                new DelegateInvokeSite(0x140, "Notifier", "Started", "System.Action`1<System.Int32>")
            ]
        };

        MethodContract? ResolveOriginal(string sig) => sig switch
        {
            "Example.dll!Notifier::MarkDone()->System.Void" => Body(Token(pe, "MarkDone")),
            "Example.dll!Notifier::StubHelper()->System.Void" => Body(Token(pe, "StubHelper")) with
            {
                DelegateInvokes = [new DelegateInvokeSite(0x200, "Notifier", "Started", "System.Action`1<System.Int32>")]
            },
            _ => null
        };

        var brokenFinding = Assert.Single(DelegateInvokeParity.Compare(native, Read("BrokenMarkOnly"), 0, pe, Token(pe, "BrokenMarkOnly"), ResolveOriginal));
        Assert.Equal(code, brokenFinding.Code);
        Assert.Equal("HIGH", brokenFinding.Severity);
        Assert.Equal("Notifier::Started.Invoke", brokenFinding.Expected);

        Assert.Empty(DelegateInvokeParity.Compare(native, Read("FixedDirect"), 0, pe, Token(pe, "FixedDirect"), ResolveOriginal));
        Assert.Empty(DelegateInvokeParity.Compare(native, Read("FixedViaHelper"), 0, pe, Token(pe, "FixedViaHelper"), ResolveOriginal));
        Assert.Empty(DelegateInvokeParity.Compare(native, Read("FixedViaForwardedArg"), 0, pe, Token(pe, "FixedViaForwardedArg"), ResolveOriginal));
        Assert.Empty(DelegateInvokeParity.Compare(native, Read("FixedViaForwardedArgInTryFinally"), 0, pe, Token(pe, "FixedViaForwardedArgInTryFinally"), ResolveOriginal));

        var stubNative = native with
        {
            Calls = []
        };
        var stubHelperContract = Read("FixedViaStubHelper") with
        {
            Calls = [new CallSite(0x10, ["Example.dll!Notifier::StubHelper()->System.Void"]) { Result = new("System.Void", Register.None, false, null) }]
        };
        Assert.Empty(DelegateInvokeParity.Compare(stubNative, stubHelperContract, 0, pe, Token(pe, "FixedViaStubHelper"), ResolveOriginal));
    }

    [Fact]
    public void MultidimensionalArrayIntrinsicsDoNotDisableCalleeMissing()
    {
        const string source = """
            class Sink { public static void Record() {} }
            class GridLoader
            {
                int[,] _grid;
                public void Broken(int r, int c) { var g = new int[r, c]; g[0, 0] = 1; _grid = g; }
                public void Fixed(int r, int c) { var g = new int[r, c]; g[0, 0] = 1; Sink.Record(); _grid = g; }
            }
            """;
        using var pe = Compile(source);
        var native = Body(Token(pe, "Broken")) with
        {
            Calls =
            [
                new CallSite(0x120, ["Example.dll!Sink::Record()->System.Void"])
                {
                    Result = new("System.Void", Register.None, false, null)
                }
            ]
        };

        Assert.Contains(IlCalls.Compare(native, 0, pe, Token(pe, "Broken")), f => f.Code == "CALLEE_MISSING" && f.Expected.Contains("Sink::Record", StringComparison.Ordinal));
        Assert.DoesNotContain(IlCalls.Compare(native, 0, pe, Token(pe, "Fixed")), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void IgnoreBoilerplateSinglesAndBitMasks()
    {
        float[] excluded = [0f, -0f, 1f, -1f, 0.5f, 2f, MathF.PI, float.Epsilon, float.NaN, float.PositiveInfinity,
            BitConverter.UInt32BitsToSingle(0x7fffffff)];
        var native = Body(1) with
        {
            Literals = [.. excluded.Append(90f).Select((v, n) => new LiteralUse((ulong)n, 4, BitConverter.SingleToUInt32Bits(v), FormattableString.Invariant($"{v:R}f")))]
        };
        var finding = Assert.Single(LiteralParity.Floats(native, Body(1), 0, false));
        Assert.StartsWith("90f:", finding.Expected);
    }

    [Fact]
    public void OpaqueHandlerChecksDirectCallsFloatLiteralsAndChainedFieldReads()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            class BoundsData { public float Limit; }
            class Worker
            {
                BoundsData _data;
                static void Notify() {}
                public float Broken(List<int> items, float x)
                {
                    using (var e = items.GetEnumerator())
                    {
                        return x;
                    }
                }
                public float Fixed(List<int> items, float x)
                {
                    using (var e = items.GetEnumerator())
                    {
                        Notify();
                        return x * 0.2f + _data.Limit;
                    }
                }
            }
            """;
        using var pe = Compile(source);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        var native = Body(Token(pe, "Broken")) with
        {
            OpaqueHandler = true,
            Calls =
            [
                new CallSite(0x110, ["Example.dll!Worker::Notify()->System.Void"]) { Result = new("System.Void", Register.None, false, null) },
                new CallSite(0x120, ["mscorlib.dll!System.IDisposable::Dispose()->System.Void"]) { Result = new("System.Void", Register.None, false, null) }
            ],
            Literals =
            [
                new LiteralUse(0x130, 4, BitConverter.SingleToUInt32Bits(0.2f), "0.2f")
            ],
            Fields =
            [
                new FieldAccess(0x140, "this._data", "Limit", "System.Single", OpAccess.Read, null) { DeclaringType = "BoundsData" },
                new FieldAccess(0x144, "this", "<>1__state", "System.Int32", OpAccess.Read, null) { DeclaringType = "Worker" }
            ]
        };

        Assert.Contains(IlCalls.Compare(native, 0, pe, Token(pe, "Broken")), f => f.Code == "CALLEE_MISSING" && f.Expected.Contains("Worker::Notify", StringComparison.Ordinal));
        Assert.Contains(LiteralParity.Floats(native, Read("Broken"), 0, false), f => f.Code == "CONST_FLOAT_MISSING");
        Assert.Contains(FieldParity.Compare(native, 0, pe, Token(pe, "Broken")), f => f.Code == "FIELD_MISSING" && f.Expected.Contains("BoundsData::Limit", StringComparison.Ordinal));

        Assert.DoesNotContain(IlCalls.Compare(native, 0, pe, Token(pe, "Fixed")), f => f.Code == "CALLEE_MISSING");
        Assert.Empty(LiteralParity.Floats(native, Read("Fixed"), 0, false));
        Assert.Empty(FieldParity.Compare(native, 0, pe, Token(pe, "Fixed")));
    }

    [Fact]
    public void CallFramePreservesMsvcFrameAliasAndCallerHomeAreaAcrossCalls()
    {
        // mov rax, rsp; mov [rax+8], rcx; push rbx; sub rsp, 0x20; call +0; mov rcx, [rsp+0x30]
        byte[] code = Convert.FromHexString("4889E048894808534883EC20E800000000488B4C2430");
        var decoder = Decoder.Create(64, code, 0x1000);
        var frame = new CallFrame();
        var thisVal = new FrameValue("receiver", "SampleStateMachine", Origin: "this");
        frame.Assign(Register.RCX, thisVal);
        while (decoder.IP < 0x1000UL + (ulong)code.Length)
        {
            decoder.Decode(out var ins);
            frame.Step(ins, _ => null, null);
        }
        Assert.Equal(thisVal, frame.Value(Register.RCX));
    }

    [Fact]
    public void CallFrameInvalidatesHomeSlotOnIndexedStackAliasWriteAndPartialOverlapEscape()
    {
        // (1) Indexed write through mov rax, rsp alias:
        // mov rax, rsp; mov [rax+8], rcx; mov [rax+rdx*8+8], r8; mov rcx, [rsp+8]
        byte[] indexedCode = Convert.FromHexString("4889E0488948084C8944D008488B4C2408");
        var indexedDecoder = Decoder.Create(64, indexedCode, 0x1000);
        var indexedFrame = new CallFrame();
        var thisVal = new FrameValue("receiver", "SampleStateMachine", Origin: "this");
        indexedFrame.Assign(Register.RCX, thisVal);
        while (indexedDecoder.IP < 0x1000UL + (ulong)indexedCode.Length)
        {
            indexedDecoder.Decode(out var ins);
            indexedFrame.Step(ins, _ => null, null);
        }
        Assert.Null(indexedFrame.Value(Register.RCX));

        // (2) Partial-slot overlap escape: [rsp+8] is 8-byte [8,16), lea rdx, [rsp+12] escapes [12,44):
        // mov [rsp+8], rcx; lea rdx, [rsp+12]; call +0; mov rcx, [rsp+8]
        byte[] overlapCode = Convert.FromHexString("48894C2408488D54240CE800000000488B4C2408");
        var overlapDecoder = Decoder.Create(64, overlapCode, 0x2000);
        var overlapFrame = new CallFrame();
        overlapFrame.Assign(Register.RCX, thisVal);
        while (overlapDecoder.IP < 0x2000UL + (ulong)overlapCode.Length)
        {
            overlapDecoder.Decode(out var ins);
            overlapFrame.Step(ins, _ => null, null);
        }
        Assert.Null(overlapFrame.Value(Register.RCX));
    }

    [Fact]
    public void SliceRecognizesRegisterAndMemoryOperandDelegateInvocations()
    {
        static MethodContract DelegateSlice(string hex)
        {
            var s = new BinarySample();
            s.Set(19, 0, s.Name("Notifier"));
            s.Set(19, 28, 1);
            s.Tables[19][68] = 1;
            // Add a second type definition: System.Action (index 1), cloning valid sentinel fields from Type 0
            byte[] actionType = [.. s.Tables[19].GetRange(0, 88)];
            s.Tables[19].AddRange(actionType);
            s.Set(19, 88 + 0, s.Name("Action"));
            s.Set(19, 88 + 4, s.Name("System"));
            s.Set(19, 88 + 8, 3); // Self = type-ref 3
            s.Set(19, 88 + 16, -1); // Parent = none
            s.Set(19, 88 + 32, -1); // FieldsStart
            s.Set(19, 88 + 36, -1); // MethodsStart
            s.Set(19, 88 + 84, 0x02000002); // Token
            s.Tables[19][88 + 64] = 0; // method count = 0
            s.Tables[19][88 + 68] = 0; // field count = 0
            s.Set(20, 12, 2); // image has 2 types
            s.Set(5, 0, s.Name("Run"));
            s.Set(5, 24, 0x86); // instance method
            s.Data(272, 1 << 16); // void return
            s.Tables[11].AddRange(BinarySample.Words(s.Name("Started"), 3, 0x04000001));
            s.Word(176, 4);
            s.Pointer(184, 800);
            foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index())
                s.Pointer(800 + 8 * n, offset);
            // Type-ref 3 = CLASS (0x12) pointing to TypeDef 1 (System.Action)
            s.Data(900, 1, 0, 0x12 << 16);
            s.Word(208, 2);
            s.Pointer(216, 2256);
            s.Pointer(2256, 920);
            s.Data(920, 16); // Started at offset 0x10
            s.Word(224, 2);
            s.Pointer(232, 2296);
            for (int n = 0; n < 2; n++) s.Pointer(2296 + 8 * n, 2344 + 16 * n);
            Convert.FromHexString(hex).CopyTo(s.Image, 512);
            return s.Root();
        }

        // Register-indirect: mov rcx, [rcx+10h]; mov rax, [rcx+18h]; call rax; ret
        var regNative = DelegateSlice("488B4910488B4118FFD0C3");
        var regInvoke = Assert.Single(regNative.DelegateInvokes);
        Assert.Equal("Notifier", regInvoke.DeclaringType);
        Assert.Equal("Started", regInvoke.Field);
        Assert.Equal("System.Action", regInvoke.DelegateType);

        // Memory-indirect call: mov rcx, [rcx+10h]; call qword ptr [rcx+18h]; ret
        var memCallNative = DelegateSlice("488B4910FF5118C3");
        var memCallInvoke = Assert.Single(memCallNative.DelegateInvokes);
        Assert.Equal("Notifier", memCallInvoke.DeclaringType);
        Assert.Equal("Started", memCallInvoke.Field);

        // Memory-indirect tail jmp: mov rcx, [rcx+10h]; jmp qword ptr [rcx+18h]
        var memJmpNative = DelegateSlice("488B4910FF6118");
        var memJmpInvoke = Assert.Single(memJmpNative.DelegateInvokes);
        Assert.Equal("Notifier", memJmpInvoke.DeclaringType);
        Assert.Equal("Started", memJmpInvoke.Field);
    }

    [Fact]
    public void OpaqueHandlerAbstainsOnUnexpandedExternalHelperAndUserDisposeFloat()
    {
        const string helperSource = """
            using System;
            public static class ExternalHelper { public static void Run() {} }
            public sealed class ExternalResource : IDisposable { public void Dispose() {} }
            """;
        var helperComp = CSharpCompilation.Create("ExternalLib", [CSharpSyntaxTree.ParseText(helperSource)], [Core], Options);
        using var helperStream = new MemoryStream();
        Assert.True(helperComp.Emit(helperStream).Success);
        var helperRef = MetadataReference.CreateFromImage(helperStream.ToArray());

        const string source = """
            using System;
            struct UserScope : IDisposable
            {
                public float Scale;
                public void Dispose() { Scale *= 0.25f; }
            }
            class Sink { public static void Record() {} }
            class Caller
            {
                public void CallExternal()
                {
                    using (new UserScope())
                    {
                        ExternalHelper.Run();
                    }
                }
                public void DisposeExternalResource(ExternalResource res)
                {
                    try { } finally { res.Dispose(); }
                }
                public float UseUserDispose(float x)
                {
                    using (new UserScope())
                    {
                        return x;
                    }
                }
            }
            """;
        var comp = CSharpCompilation.Create("Example", [CSharpSyntaxTree.ParseText(source)], [Core, helperRef], Options);
        using var buf = new MemoryStream();
        Assert.True(comp.Emit(buf).Success);
        using var pe = new PEReader(new MemoryStream(buf.ToArray()));
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        // Cross-assembly unexpanded helper in opaque handler must NOT emit false CALLEE_MISSING
        var externalNative = Body(Token(pe, "CallExternal")) with
        {
            OpaqueHandler = true,
            Calls =
            [
                new CallSite(0x110, ["Example.dll!Sink::Record()->System.Void"]) { Result = new("System.Void", Register.None, false, null) }
            ]
        };
        Assert.DoesNotContain(IlCalls.Compare(externalNative, 0, pe, Token(pe, "CallExternal")), f => f.Code == "CALLEE_MISSING");

        // External user-defined Resource.Dispose() in try/finally must NOT bypass directCoverage and emit false CALLEE_MISSING
        var externalDisposeNative = Body(Token(pe, "DisposeExternalResource")) with
        {
            OpaqueHandler = true,
            Calls =
            [
                new CallSite(0x110, ["Example.dll!Sink::Record()->System.Void"]) { Result = new("System.Void", Register.None, false, null) }
            ]
        };
        Assert.DoesNotContain(IlCalls.Compare(externalDisposeNative, 0, pe, Token(pe, "DisposeExternalResource")), f => f.Code == "CALLEE_MISSING");

        // User Dispose() inlining 0.25f must NOT emit false CONST_FLOAT_MISSING
        var disposeFloatNative = Body(Token(pe, "UseUserDispose")) with
        {
            OpaqueHandler = true,
            Literals =
            [
                new LiteralUse(0x130, 4, BitConverter.SingleToUInt32Bits(0.25f), "0.25f")
            ]
        };
        Assert.Empty(LiteralParity.Floats(disposeFloatNative, Read("UseUserDispose"), 0, false));
    }

    [Fact]
    public void KeepCodeReachableAfterUnrecoveredNotImplementedStubCall()
    {
        using var pe = Compile("""
            using System;
            public class BaseType
            {
                public static void InitBase() { }
                public BaseType() { InitBase(); }
            }
            public class DerivedStub : BaseType
            {
                public DerivedStub() : base() { throw new NotImplementedException(); }
            }
            public class IncrementalSample
            {
                public static int Counter;
                public static void PendingSibling(string tag) { throw new NotImplementedException(); }
                public static void IntentionalThrowHelper() { Counter++; throw new NotImplementedException("intentional"); }
                public static void RealThrowHelper() { throw new InvalidOperationException(); }
                public static void Commit(string payload) { }
                public static void Finish() { }

                public static void NativeModel()
                {
                    PendingSibling("before");
                    Commit("after");
                    Finish();
                }

                public static void CandidateRecovered()
                {
                    PendingSibling("before");
                    Commit("after");
                    Finish();
                }

                public static void CandidateDroppedAfterStub()
                {
                    PendingSibling("before");
                    Commit(null);
                    Finish();
                }

                public static void CandidateAfterRealThrow()
                {
                    RealThrowHelper();
                    Commit("after");
                    Finish();
                }

                public static void CandidateAfterIntentionalNotImpl()
                {
                    IntentionalThrowHelper();
                    Commit("after");
                    Finish();
                }

                public static DerivedStub ConstructDerived() => new DerivedStub();
            }
            """);

        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        var native = Read("NativeModel");

        // Recovered caller calling an unrecovered parameterless NotImplementedException sibling stub passes
        Assert.Empty(IlCalls.Compare(native, 0, pe, Token(pe, "CandidateRecovered")));

        // Dropping a string literal AFTER the stub call still triggers CONST_STRING_MISSING
        var dropped = IlCalls.Compare(native, 0, pe, Token(pe, "CandidateDroppedAfterStub"));
        Assert.Contains(dropped, f => f.Code == "CONST_STRING_MISSING" && f.Expected == "after");

        // Genuine non-returning InvalidOperationException throw helper still prunes trailing code
        var afterThrow = IlCalls.Compare(native, 0, pe, Token(pe, "CandidateAfterRealThrow"));
        Assert.Contains(afterThrow, f => f.Code == "CONST_STRING_MISSING" && f.Expected == "after");

        // Intentional throwing helper with side effect + message is NOT treated as a scaffold stub
        var afterIntentional = IlCalls.Compare(native, 0, pe, Token(pe, "CandidateAfterIntentionalNotImpl"));
        Assert.Contains(afterIntentional, f => f.Code == "CONST_STRING_MISSING" && f.Expected == "after");

        // Intermediate constructor stub preserves its genuine BaseType::.ctor() call in IlCalls
        var baseCtorCall = Body(Token(pe, "ConstructDerived")) with
        {
            Calls =
            [
                new CallSite(0x110, ["Example.dll!BaseType::.ctor()->System.Void"]) { Result = new("System.Void", Register.None, false, null) }
            ]
        };
        Assert.DoesNotContain(IlCalls.Compare(baseCtorCall, 0, pe, Token(pe, "ConstructDerived")), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void DenoiseStringLengthFieldProfilerMarkerCtorDoubleToUInt64AndGetValueOrDefault()
    {
        // Compile a separate UnityEngine.CoreModule.dll reference with Unity.Profiling.ProfilerMarker
        var unityComp = CSharpCompilation.Create(
            "UnityEngine.CoreModule",
            [CSharpSyntaxTree.ParseText("""
                namespace Unity.Profiling
                {
                    public struct ProfilerMarker
                    {
                        public ProfilerMarker(string name) { }
                    }
                }
                """)],
            [Core],
            Options);
        using var unityBuf = new MemoryStream();
        Assert.True(unityComp.Emit(unityBuf).Success);
        var unityRef = MetadataReference.CreateFromImage(unityBuf.ToArray());

        string source = """
            using System;
            using System.Collections.Generic;
            namespace LocalFake
            {
                public struct ProfilerMarker
                {
                    public ProfilerMarker(int id) { }
                }
            }
            public class DenoiseSample
            {
                static readonly Dictionary<string, string> Store = new();
                public static bool Flag;
                static int LenHelper(string s) => s.Length;
                public static int CheckLength(string a, string b) => a.Length;
                public static int CheckHelperA(string a, string b) => LenHelper(a);
                public static int CheckHelperB(string a, string b) => LenHelper(b);
                public static int CheckOtherLength(string a, string b) => b.Length;
                public static int CheckNoLength(string a, string b) => 0;
                public static bool CheckNullOrEmpty(string a) => string.IsNullOrEmpty(a);

                public static void CreateUnityProfiler()
                {
                    var marker = new Unity.Profiling.ProfilerMarker("SampleWork");
                }
                public static void CreateFakeProfiler()
                {
                    var marker = new LocalFake.ProfilerMarker(123);
                }
                public static void OmitProfiler() { }

                public static ulong ConvertDouble(double value) => (ulong)value;
                public static ulong IgnoreDouble(double value) => 0UL;

                public static T GetValueOrDefaultDual<T>(string key, T defaultValue)
                {
                    if (Store.TryGetValue(key, out string raw) && raw is T typed)
                        return typed;
                    return defaultValue;
                }

                public static T GetValueOrDefaultTernary<T>(string key, T defaultValue)
                {
                    return Store.TryGetValue(key, out string raw) && raw is T typed ? typed : defaultValue;
                }

                public static T GetValueOrDefaultOutLocal<T>(string key, T defaultValue)
                {
                    T result = default;
                    if (!Store.TryGetValue(key, out string raw) || raw is not T typed)
                        result = defaultValue;
                    else
                        result = typed;
                    return result;
                }

                // Counterexample 7a: local overwritten via out without reading "false"
                static void Overwrite(out string s) { s = "other"; }
                public static bool CallOverwrittenOut()
                {
                    string s = "false";
                    Overwrite(out s);
                    return bool.Parse(s);
                }

                // Counterexample 7b: helper joins b with unknown in dead temp, returns unrelated value
                static string UnknownStr() => Store.TryGetValue("x", out var v) ? v : "z";
                public static string DiscardingHelper(string key, string defaultValue)
                {
                    string tmp = Flag ? UnknownStr() : defaultValue;
                    _ = tmp;
                    return UnknownStr();
                }
                public static bool CallDiscardingHelper() => bool.Parse(DiscardingHelper("flag_key", "false"));

                public static bool CallDual() => bool.Parse(GetValueOrDefaultDual("flag_key", "false"));
                public static bool CallTernary() => bool.Parse(GetValueOrDefaultTernary("flag_key", "false"));
                public static bool CallOutLocal() => bool.Parse(GetValueOrDefaultOutLocal("flag_key", "false"));
                public static bool CallDroppedDefault() => bool.Parse(GetValueOrDefaultDual("flag_key", (string)null));
                public static void CallDiscardedReturn() { GetValueOrDefaultDual("flag_key", "false"); }
            }
            """;

        var comp = CSharpCompilation.Create("Example", [CSharpSyntaxTree.ParseText(source)], [Core, unityRef], Options);
        using var buf = new MemoryStream();
        Assert.True(comp.Emit(buf).Success, string.Join('\n', comp.GetDiagnostics()));
        using var pe = new PEReader(new MemoryStream(buf.ToArray()));

        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        // 1. System.String::_stringLength requires bound receiver identity (a.Length / LenHelper(a) pass; b.Length / LenHelper(b) fail!)
        var stringLengthNative = Body(Token(pe, "CheckLength")) with
        {
            Fields =
            [
                new FieldAccess(0x100, "arg0", "_stringLength", "System.Int32", Iced.Intel.OpAccess.Read, null) { DeclaringType = "System.String" }
            ]
        };
        Assert.Empty(FieldParity.Compare(stringLengthNative, 0, pe, Token(pe, "CheckLength")));
        Assert.Empty(FieldParity.Compare(stringLengthNative, 0, pe, Token(pe, "CheckHelperA")));
        Assert.Empty(FieldParity.Compare(stringLengthNative with { Key = "k2" }, 0, pe, Token(pe, "CheckNullOrEmpty")));
        Assert.Contains(FieldParity.Compare(stringLengthNative, 0, pe, Token(pe, "CheckHelperB")), f => f.Code == "FIELD_MISSING");
        Assert.Contains(FieldParity.Compare(stringLengthNative, 0, pe, Token(pe, "CheckOtherLength")), f => f.Code == "FIELD_MISSING");
        Assert.Contains(FieldParity.Compare(stringLengthNative, 0, pe, Token(pe, "CheckNoLength")), f => f.Code == "FIELD_MISSING");

        // 2. Unity.Profiling.ProfilerMarker::.ctor(string) requires trusted Unity module & string signature
        var profilerNative = Body(Token(pe, "CreateUnityProfiler")) with
        {
            Calls =
            [
                new CallSite(0x120, ["UnityEngine.CoreModule.dll!Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility::CreateMarker(System.String,System.UInt16,Unity.Profiling.LowLevel.MarkerFlags,System.Int32)->System.IntPtr"])
                {
                    Result = new("System.IntPtr", Register.RAX, false, null)
                }
            ]
        };
        Assert.Empty(IlCalls.Compare(profilerNative, 0, pe, Token(pe, "CreateUnityProfiler")));
        Assert.Contains(IlCalls.Compare(profilerNative, 0, pe, Token(pe, "CreateFakeProfiler")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(profilerNative, 0, pe, Token(pe, "OmitProfiler")), f => f.Code == "CALLEE_MISSING");

        // 3. Synthetic x86-64 double -> ulong 2^63 requires complete lowering (comisd/ucomisd + cond branch guarding subsd + 64-bit cvttsd2si + sign-bit 0x8000000000000000 flip)!
        const ulong TwoTo63Bits = 0x43E0000000000000UL;
        static BasicBlock Decode(ulong rip, byte[] code, FlowEdge[] edges)
        {
            var dec = Decoder.Create(64, code, rip);
            List<Instruction> list = [];
            while (dec.IP < rip + (ulong)code.Length) list.Add(dec.Decode());
            return new(rip, [.. list], edges);
        }
        // Complete Clang-style lowering:
        // Block 0x1000: movsd xmm1, [rip+0x100]; ucomisd xmm0, xmm1; jae 0x101C
        // Block 0x100E: cvttsd2si rax, xmm0; ret
        // Block 0x101C: subsd xmm0, xmm1; cvttsd2si rax, xmm0; bts rax, 63; ret
        var b0 = Decode(0x1000, [0xF2, 0x0F, 0x10, 0x0D, 0x00, 0x01, 0x00, 0x00, 0x66, 0x0F, 0x2E, 0xC1, 0x73, 0x0E],
            [new("taken", 0x101C, []), new("otherwise", 0x100E, [])]);
        var b1 = Decode(0x100E, [0xF2, 0x48, 0x0F, 0x2C, 0xC0, 0xC3], []);
        var b2 = Decode(0x101C, [0xF2, 0x0F, 0x5C, 0xC1, 0xF2, 0x48, 0x0F, 0x2C, 0xC0, 0x48, 0x0F, 0xBA, 0xE8, 0x3F, 0xC3], []);
        var doubleToUlongNative = Body(Token(pe, "ConvertDouble")) with
        {
            Blocks = [b0, b1, b2],
            Literals = [new LiteralUse(0x1000, 8, TwoTo63Bits, "9.223372036854776E+18d")]
        };
        Assert.Empty(LiteralParity.Floats(doubleToUlongNative, Read("ConvertDouble"), 0, false));
        Assert.Contains(LiteralParity.Floats(doubleToUlongNative, Read("IgnoreDouble"), 0, false), f => f.Code == "CONST_FLOAT_MISSING");

        // Complete MSVC-style merged lowering (comisd + jb -> subsd + comisd + jae -> mov rax, 0x8000000000000000; mov rcx, rax -> cvttsd2si rax, xmm0; add rax, rcx)
        var m0 = Decode(0x2000, [
            0xF2, 0x0F, 0x10, 0x0D, 0x00, 0x01, 0x00, 0x00, // movsd xmm1, [rip+0x100]
            0x33, 0xC9,                                     // xor ecx, ecx
            0x66, 0x0F, 0x2F, 0xC1,                         // comisd xmm0, xmm1
            0x72, 0x19                                      // jb 0x2029
        ], [new("taken", 0x2029, []), new("otherwise", 0x2010, [])]);
        var m1 = Decode(0x2010, [
            0xF2, 0x0F, 0x5C, 0xC1,                         // subsd xmm0, xmm1
            0x66, 0x0F, 0x2F, 0xC1,                         // comisd xmm0, xmm1
            0x73, 0x0F                                      // jae 0x2029
        ], [new("taken", 0x2029, []), new("otherwise", 0x201A, [])]);
        var m2 = Decode(0x201A, [
            0x48, 0xB8, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x80, // mov rax, 0x8000000000000000
            0x48, 0x8B, 0xC8                                            // mov rcx, rax
        ], [new("next", 0x2029, [])]);
        var m3 = Decode(0x2029, [
            0xF2, 0x48, 0x0F, 0x2C, 0xC0,                   // cvttsd2si rax, xmm0
            0x48, 0x03, 0xC1,                               // add rax, rcx
            0xC3                                            // ret
        ], []);
        var msvcDoubleToUlongNative = Body(Token(pe, "ConvertDouble")) with
        {
            Blocks = [m0, m1, m2, m3],
            Literals = [new LiteralUse(0x2000, 8, TwoTo63Bits, "9.223372036854776E+18d")]
        };
        Assert.Empty(LiteralParity.Floats(msvcDoubleToUlongNative, Read("ConvertDouble"), 0, false));

        // Counterexample 8c: genuine `mulsd xmm0, [rip+2^63]` in a method with `(ulong)value` MUST still fire CONST_FLOAT_MISSING
        var bMul = Decode(0x1040, [0xF2, 0x0F, 0x10, 0x0D, 0x00, 0x01, 0x00, 0x00, 0xF2, 0x0F, 0x59, 0xC1, 0xC3], []);
        var mulTwoTo63Native = doubleToUlongNative with
        {
            Blocks = [b0, b1, b2, bMul],
            Literals =
            [
                new LiteralUse(0x1000, 8, TwoTo63Bits, "9.223372036854776E+18d"),
                new LiteralUse(0x1040, 8, TwoTo63Bits, "9.223372036854776E+18d")
            ]
        };
        Assert.Contains(LiteralParity.Floats(mulTwoTo63Native, Read("ConvertDouble"), 0, false), f => f.Code == "CONST_FLOAT_MISSING");

        // Counterexample 8d: standalone unconditional `subsd xmm0, [rip+2^63]; cvttsd2si eax, xmm0` (32-bit dest) MUST fire CONST_FLOAT_MISSING
        var bSub32 = Decode(0x3000, [
            0xF2, 0x0F, 0x5C, 0x05, 0x00, 0x01, 0x00, 0x00, // subsd xmm0, [rip+0x100]
            0xF2, 0x0F, 0x2C, 0xC0,                         // cvttsd2si eax, xmm0
            0xC3
        ], []);
        var standaloneSub32Native = Body(Token(pe, "ConvertDouble")) with
        {
            Blocks = [bSub32],
            Literals = [new LiteralUse(0x3000, 8, TwoTo63Bits, "9.223372036854776E+18d")]
        };
        Assert.Contains(LiteralParity.Floats(standaloneSub32Native, Read("ConvertDouble"), 0, false), f => f.Code == "CONST_FLOAT_MISSING");

        // Counterexample 8e: standalone unconditional `subsd xmm0, [rip+2^63]; cvttsd2si rax, xmm0` (64-bit dest) MUST fire CONST_FLOAT_MISSING
        var bSub64 = Decode(0x3100, [
            0xF2, 0x0F, 0x5C, 0x05, 0x00, 0x01, 0x00, 0x00, // subsd xmm0, [rip+0x100]
            0xF2, 0x48, 0x0F, 0x2C, 0xC0,                   // cvttsd2si rax, xmm0
            0xC3
        ], []);
        var standaloneSub64Native = Body(Token(pe, "ConvertDouble")) with
        {
            Blocks = [bSub64],
            Literals = [new LiteralUse(0x3100, 8, TwoTo63Bits, "9.223372036854776E+18d")]
        };
        Assert.Contains(LiteralParity.Floats(standaloneSub64Native, Read("ConvertDouble"), 0, false), f => f.Code == "CONST_FLOAT_MISSING");

        // Counterexample 8f: guarded `subsd + cvttsd2si rax` WITHOUT sign-bit 0x8000000000000000 flip MUST fire CONST_FLOAT_MISSING
        var b2NoFlip = Decode(0x101C, [0xF2, 0x0F, 0x5C, 0xC1, 0xF2, 0x48, 0x0F, 0x2C, 0xC0, 0xC3], []);
        var noSignFlipNative = doubleToUlongNative with { Blocks = [b0, b1, b2NoFlip] };
        Assert.Contains(LiteralParity.Floats(noSignFlipNative, Read("ConvertDouble"), 0, false), f => f.Code == "CONST_FLOAT_MISSING");

        // Counterexample 8g: guarded `subsd + 32-bit cvttsd2si eax` MUST fire CONST_FLOAT_MISSING
        var b2Conv32 = Decode(0x101C, [0xF2, 0x0F, 0x5C, 0xC1, 0xF2, 0x0F, 0x2C, 0xC0, 0x48, 0x0F, 0xBA, 0xE8, 0x3F, 0xC3], []);
        var conv32Native = doubleToUlongNative with { Blocks = [b0, b1, b2Conv32] };
        Assert.Contains(LiteralParity.Floats(conv32Native, Read("ConvertDouble"), 0, false), f => f.Code == "CONST_FLOAT_MISSING");

        // Counterexample 8h: flag-clobbering instruction (`test edx, edx`) between `ucomisd` and `jae` MUST fire CONST_FLOAT_MISSING
        var b0FlagClobber = Decode(0x1000, [
            0xF2, 0x0F, 0x10, 0x0D, 0x00, 0x01, 0x00, 0x00, // movsd xmm1, [rip+0x100]
            0x66, 0x0F, 0x2E, 0xC1,                         // ucomisd xmm0, xmm1
            0x85, 0xD2,                                     // test edx, edx (clobbers RFLAGS!)
            0x73, 0x0C                                      // jae 0x101C
        ], [new("taken", 0x101C, []), new("otherwise", 0x1010, [])]);
        var b1Shifted = Decode(0x1010, [0xF2, 0x48, 0x0F, 0x2C, 0xC0, 0xC3], []);
        var flagClobberNative = doubleToUlongNative with { Blocks = [b0FlagClobber, b1Shifted, b2] };
        Assert.Contains(LiteralParity.Floats(flagClobberNative, Read("ConvertDouble"), 0, false), f => f.Code == "CONST_FLOAT_MISSING");

        // Counterexample 8i: complementary low-value arm WITHOUT 64-bit `cvttsd2si r64, xmm0` MUST fire CONST_FLOAT_MISSING
        var b1NoCvtt = Decode(0x100E, [0x31, 0xC0, 0xC3], []); // xor eax, eax; ret
        var lowNoCvttNative = doubleToUlongNative with { Blocks = [b0, b1NoCvtt, b2] };
        Assert.Contains(LiteralParity.Floats(lowNoCvttNative, Read("ConvertDouble"), 0, false), f => f.Code == "CONST_FLOAT_MISSING");
        var b1Conv32 = Decode(0x100E, [0xF2, 0x0F, 0x2C, 0xC0, 0xC3], []); // 32-bit cvttsd2si eax, xmm0; ret
        var lowConv32Native = doubleToUlongNative with { Blocks = [b0, b1Conv32, b2] };
        Assert.Contains(LiteralParity.Floats(lowConv32Native, Read("ConvertDouble"), 0, false), f => f.Code == "CONST_FLOAT_MISSING");

        // 4. ldstr "false" passed to 2-arg generic GetValueOrDefault<string>(string, string)
        var dualNative = Read("CallDual");
        var ternaryNative = Read("CallTernary");
        var outLocalNative = Read("CallOutLocal");
        Assert.DoesNotContain(IlCalls.Compare(dualNative, 0, pe, Token(pe, "CallDual")), f => f.Code == "CONST_STRING_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(ternaryNative, 0, pe, Token(pe, "CallTernary")), f => f.Code == "CONST_STRING_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(outLocalNative, 0, pe, Token(pe, "CallOutLocal")), f => f.Code == "CONST_STRING_MISSING");
        var mscorlibDualNative = dualNative with
        {
            Calls = [.. dualNative.Calls.Select(c => c with { Candidates = [.. c.Candidates.Select(CalleeEquivalence.NormalizeBcl)] })]
        };
        Assert.DoesNotContain(IlCalls.Compare(mscorlibDualNative, 0, pe, Token(pe, "CallDual")), f => f.Code == "CONST_STRING_MISSING");

        // Counterexamples 7a & 7b + dropped/discarded default MUST still fire CONST_STRING_MISSING!
        Assert.Contains(IlCalls.Compare(dualNative, 0, pe, Token(pe, "CallDroppedDefault")), f => f.Code == "CONST_STRING_MISSING" && f.Expected == "false");
        Assert.Contains(IlCalls.Compare(dualNative, 0, pe, Token(pe, "CallDiscardedReturn")), f => f.Code == "CONST_STRING_MISSING" && f.Expected == "false");
        Assert.Contains(IlCalls.Compare(dualNative, 0, pe, Token(pe, "CallOverwrittenOut")), f => f.Code == "CONST_STRING_MISSING" && f.Expected == "false");
        Assert.Contains(IlCalls.Compare(dualNative, 0, pe, Token(pe, "CallDiscardingHelper")), f => f.Code == "CONST_STRING_MISSING" && f.Expected == "false");
    }
}

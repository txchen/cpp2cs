using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using Cpp2Cs;

namespace Cpp2Cs.Tests;

public class AlignedCallTests
{
    static MethodContract Body() => new("Sample", "", 0, new("Sample.dll", "View", 1, 0, null)) { CompleteExtent = true };

    [Fact]
    public void AllowRoundingAtASingleArgument()
    {
        MethodContract Call(float value) => Body() with
        {
            Calls = [new(10, ["Scale"]) { Result = new("System.Void", default, false, null),
                Arguments = [new(0, "value", "System.Single", new("scalar", FormattableString.Invariant($"{value:R}f"), BitConverter.SingleToUInt32Bits(value)))] }]
        };
        Assert.Empty(AlignedCallParity.Compare(Call(0.2f), Call(0.20001f), 0));
        Assert.Equal("CALL_FLOAT_ARG_MISMATCH", Assert.Single(AlignedCallParity.Compare(Call(0.2f), Call(1f), 0)).Code);
    }

    [CatalogTheory]
    [InlineData("System.Int32", "integer", 20, 0, "CALL_SMALL_INT_ARG_MISMATCH")]
    [InlineData("System.Int32", "integer", 200, 0, "CALL_INT_ID_MISSING")]
    [InlineData("System.Boolean", "integer", 1, 0, "BOOL_ARG_INVERSION")]
    [InlineData("System.Boolean", "integer", 1, 4, "STACK_BOOL_ARG_MISMATCH")]
    [InlineData("System.String", "string", 1, 1, "CALL_STRING_ARG_MISMATCH")]
    [InlineData("System.Single", "scalar", 1073741824, 1, "CALL_FLOAT_ARG_MISMATCH")]
    public void RequireAlignedLiteralWitnesses(string type, string kind, ulong value, int position, string code)
    {
        MethodContract Call(FrameValue? argument) => Body() with { Calls = [new CallSite(10, ["Update"]) { Result = new("System.Void", default, false, null), Arguments = [new(position, "value", type, argument)] }] };
        var before = new FrameValue(kind, "before", value);
        if (kind == "scalar")
        {
            var left = new CallFrame();
            var right = new CallFrame();
            left.Assign(Iced.Intel.Register.XMM1, before with { LiteralSite = 10 });
            right.Assign(Iced.Intel.Register.XMM1, before with { LiteralSite = 20 });
            Assert.True(left.Meet(right));
            Assert.Equal(before, left.Value(Iced.Intel.Register.XMM1));
            Assert.False(left.Meet(right));
            before = left.Value(Iced.Intel.Register.XMM1)!;
        }
        var expected = Call(before);
        Assert.Empty(AlignedCallParity.Compare(expected, expected, 0));
        Assert.Equal(code, Assert.Single(AlignedCallParity.Compare(expected, Call(new(kind, "after", 0)), 0)).Code);
        Assert.Empty(AlignedCallParity.Compare(expected, Call(null), 0));
    }

    [Theory]
    [InlineData("this", true)]
    [InlineData("static", false)]
    public void SkipIntegerOffsetsWhenEitherBodyWritesTheSourceField(string receiver, bool nativeWrite)
    {
        string source = receiver + ".count";
        MethodContract Notify(FrameValue value) => Body() with
        {
            Calls = [new CallSite(10, ["Notify"]) { Result = new("System.Void", default, false, null),
                Arguments = [new(0, "value", "System.Int32", value)] }]
        };
        var native = Notify(new("index offset", "+1", Origin: source));
        var cil = Notify(new("scalar field", "System.Int32", Origin: source));
        var write = new FieldAccess(5, receiver, "count", "System.Int32", Iced.Intel.OpAccess.Write, null);
        Assert.Single(AlignedCallParity.Compare(native with { Fields = [write with { Field = "other" }] }, cil, 0));
        if (nativeWrite) native = native with { Fields = [write] };
        else cil = cil with { Fields = [write] };
        Assert.Empty(AlignedCallParity.Compare(native, cil, 0));
    }

    [CatalogTheory]
    [InlineData("INLINED_FOREIGN_FIELD_READ_MISSING")]
    public void CompareTheAnchorReceiverOfTheGetter(string code)
    {
        MethodContract Read(string origin) => Body() with
        {
            Fields = [new FieldAccess(5, "result:4", "Anchor", "View", Iced.Intel.OpAccess.Read, null) { DeclaringType = "Projection" }],
            Calls = [new CallSite(4, ["Sample.dll!Projection::get_Current()->Projection"]) { Result = new("Projection", default, false, null) }, new CallSite(8, ["Sample.dll!View::get_Position()->System.Single"]) { Result = new("System.Single", default, false, null), Arguments = [new(0, "receiver", "View", new("receiver", "View", Origin: origin))] }]
        };
        var anchor = Read("result:4.Anchor");
        Assert.Empty(AlignedCallParity.Compare(anchor, anchor, 0));
        Assert.Equal(code, Assert.Single(AlignedCallParity.Compare(anchor, Read("this"), 0)).Code);
        Assert.Empty(AlignedCallParity.Compare(anchor with { Fields = [] }, Read("this"), 0));
    }

    [CatalogTheory]
    [InlineData("ISIL_TRUNCATED_SIZE_GAP")]
    public void CountOwnedBytesOnceAcrossFragments(string code)
    {
        var partial = Body() with { CompleteExtent = false, Fragments = [new(100, 400, 0), new(200, 400, 0), new(500, 800, 0)] };
        Assert.Equal(code, Assert.Single(ExtentParity.Compare(partial, 30)).Code);
        Assert.Empty(ExtentParity.Compare(partial, 31));
        Assert.Empty(ExtentParity.Compare(partial with { CompleteExtent = true }, 30));
    }

    [Fact]
    public void FlagImplicitUnityObjectBoolPassedForLiteralConstant()
    {
        const string source = """
            namespace UnityEngine
            {
                public class Object
                {
                    public static implicit operator bool(Object exists) => exists != null;
                }
            }
            public class Grid {}
            public class Config : UnityEngine.Object {}
            public class Holder
            {
                public Holder(Grid grid, bool flag = false, Config cfg = null) {}
                public void Apply(int a, int b, int c, bool flag = false, Config cfg = null) {}
            }
            public class Caller
            {
                public Holder CtorBug(Grid grid, Config cfg) => new Holder(grid, cfg);
                public Holder CtorLiteral(Grid grid, Config cfg) => new Holder(grid, false, cfg);
                public Holder CtorExplicit(Grid grid, Config cfg) => new Holder(grid, (bool)cfg, null);
                public void MethodStackBug(Holder h, Config cfg) => h.Apply(1, 2, 3, cfg);
                public void MethodStackLiteral(Holder h, Config cfg) => h.Apply(1, 2, 3, false, cfg);
                public void GuardedStackBug(Holder h, Config cfg) { if (cfg) h.Apply(1, 2, 3, cfg); }
                public void GuardedStackLiteral(Holder h, Config cfg) { if (cfg) h.Apply(1, 2, 3, false, cfg); }
                public Holder BranchedLocalTrue(Grid grid, Config cfg) { bool valid = cfg; if (valid) return new Holder(grid, valid, cfg); return null; }
                public Holder GuardedLiteralTrue(Grid grid, Config cfg) { if (cfg) return new Holder(grid, true, cfg); return null; }
            }
            """;
        var syntax = CSharpSyntaxTree.ParseText(source);
        var refs = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        var compilation = CSharpCompilation.Create("Sample", [syntax], refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        stream.Position = 0;
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        MethodContract Read(string methodName)
        {
            var handle = reader.MethodDefinitions.Single(h => reader.GetString(reader.GetMethodDefinition(h).Name) == methodName);
            return CilContract.Read(pe, handle);
        }

        var nativeCtorLiteral = Read("CtorLiteral");
        var ctorBugFinding = Assert.Single(AlignedCallParity.Compare(nativeCtorLiteral, Read("CtorBug"), 0), f => f.Code == "STACK_BOOL_ARG_MISMATCH");
        Assert.Equal("HIGH", ctorBugFinding.Severity);
        Assert.Contains("false (0)", ctorBugFinding.Expected);
        Assert.Contains("UnityEngine.Object::op_Implicit(UnityEngine.Object)", ctorBugFinding.Actual);

        Assert.Empty(AlignedCallParity.Compare(nativeCtorLiteral, Read("CtorLiteral"), 0));
        Assert.Empty(AlignedCallParity.Compare(Read("CtorExplicit"), Read("CtorBug"), 0));

        var nativeNonConst = Body() with
        {
            Calls = [new CallSite(10, ["Sample.dll!Holder::.ctor(Grid,System.Boolean,Config)->System.Void"])
            {
                Result = new("System.Void", default, false, null),
                Arguments =
                [
                    new(0, "receiver", "Holder", new("receiver", "Holder")),
                    new(1, "grid", "Grid", new("receiver", "Grid")),
                    new(2, "flag", "System.Boolean", new("native result", "unknown", Origin: "result:8")),
                    new(3, "cfg", "Config", new("null", "null"))
                ]
            }]
        };
        Assert.Empty(AlignedCallParity.Compare(nativeNonConst, Read("CtorBug"), 0));

        var nativeTrue = nativeNonConst with
        {
            Calls = [nativeNonConst.Calls[0] with
            {
                Arguments = [nativeNonConst.Calls[0].Arguments[0], nativeNonConst.Calls[0].Arguments[1], new(2, "flag", "System.Boolean", new("integer", "1", 1)), nativeNonConst.Calls[0].Arguments[3]]
            }]
        };
        var trueFinding = Assert.Single(AlignedCallParity.Compare(nativeTrue, Read("CtorBug"), 0));
        Assert.Equal("STACK_BOOL_ARG_MISMATCH", trueFinding.Code);
        Assert.Contains("true (1)", trueFinding.Expected);

        var nativeMethodLiteral = Read("MethodStackLiteral");
        var methodBugFinding = Assert.Single(AlignedCallParity.Compare(nativeMethodLiteral, Read("MethodStackBug"), 0), f => f.Code == "STACK_BOOL_ARG_MISMATCH");
        Assert.Equal("HIGH", methodBugFinding.Severity);
        Assert.Contains("false (0)", methodBugFinding.Expected);
        Assert.Contains("UnityEngine.Object::op_Implicit(UnityEngine.Object)", methodBugFinding.Actual);

        Assert.Empty(AlignedCallParity.Compare(nativeMethodLiteral, Read("MethodStackLiteral"), 0));

        var guardedFinding = Assert.Single(AlignedCallParity.Compare(Read("GuardedStackLiteral"), Read("GuardedStackBug"), 0), f => f.Code == "STACK_BOOL_ARG_MISMATCH");
        Assert.Equal("HIGH", guardedFinding.Severity);
        Assert.Contains("false (0)", guardedFinding.Expected);
        Assert.Contains("UnityEngine.Object::op_Implicit(UnityEngine.Object)", guardedFinding.Actual);

        Assert.Empty(AlignedCallParity.Compare(Read("GuardedLiteralTrue"), Read("BranchedLocalTrue"), 0));
    }

    [Fact]
    public void TrackEightBitBoolArgumentRegistersWithoutCorruptingIntegers()
    {
        static Iced.Intel.Instruction Decode(params byte[] bytes)
        {
            var decoder = Iced.Intel.Decoder.Create(64, bytes, 0x1000);
            return decoder.Decode();
        }

        var win64 = new Win64();
        var frame = new CallFrame();
        // mov cl, 1; mov dl, 0; mov r8b, 1; mov r9b, 0
        frame.Step(Decode(0xB1, 0x01), _ => null, null, abi: win64);
        frame.Step(Decode(0xB2, 0x00), _ => null, null, abi: win64);
        frame.Step(Decode(0x41, 0xB0, 0x01), _ => null, null, abi: win64);
        frame.Step(Decode(0x41, 0xB1, 0x00), _ => null, null, abi: win64);

        Assert.Equal(new FrameValue("integer", "1", 1), frame.LocationValue(win64.Argument(0, false), 1));
        Assert.Equal(new FrameValue("integer", "0", 0), frame.LocationValue(win64.Argument(1, false), 1));
        Assert.Equal(new FrameValue("integer", "1", 1), frame.LocationValue(win64.Argument(2, false), 1));
        Assert.Equal(new FrameValue("integer", "0", 0), frame.LocationValue(win64.Argument(3, false), 1));

        // 32/64-bit integer reads must never see 8-bit-only writes.
        Assert.Null(frame.Value(Iced.Intel.Register.RCX));
        Assert.Null(frame.LocationValue(win64.Argument(0, false), 4));
        Assert.Null(frame.LocationValue(win64.Argument(2, false), 8));

        // Non-boolean immediate (>1) in low 8-bit register stays unknown.
        frame.Step(Decode(0xB2, 0x05), _ => null, null, abi: win64);
        Assert.Null(frame.LocationValue(win64.Argument(1, false), 1));

        // xor dl, dl sets low byte to 0 without populating 32-bit RDX.
        frame.Step(Decode(0x30, 0xD2), _ => null, null, abi: win64);
        Assert.Equal(new FrameValue("integer", "0", 0), frame.LocationValue(win64.Argument(1, false), 1));
        Assert.Null(frame.Value(Iced.Intel.Register.RDX));

        // SysV low 8-bit argument registers: mov dil, 1; mov sil, 0
        var sysv = new SysV();
        var sysvFrame = new CallFrame();
        sysvFrame.Step(Decode(0x40, 0xB7, 0x01), _ => null, null, abi: sysv);
        sysvFrame.Step(Decode(0x40, 0xB6, 0x00), _ => null, null, abi: sysv);
        Assert.Equal(new FrameValue("integer", "1", 1), sysvFrame.LocationValue(sysv.Argument(0, false), 1));
        Assert.Equal(new FrameValue("integer", "0", 0), sysvFrame.LocationValue(sysv.Argument(1, false), 1));
        Assert.Null(sysvFrame.LocationValue(sysv.Argument(0, false), 4));

        // CFG Meet preserves matching bool constants even across 32-bit vs 8-bit writes.
        var left = new CallFrame();
        left.Step(Decode(0x31, 0xD2), _ => null, null, abi: win64); // xor edx, edx
        var right = new CallFrame();
        right.Step(Decode(0xB2, 0x00), _ => null, null, abi: win64); // mov dl, 0
        Assert.True(left.Meet(right));
        Assert.Null(left.LocationValue(win64.Argument(1, false), 4));
        Assert.Equal(new FrameValue("integer", "0", 0), left.LocationValue(win64.Argument(1, false), 1));
    }

    [Fact]
    public void FlagRegisterAndOptionalBoolArgInversionsOnMultiBoolCalls()
    {
        const string source = """
            public class Target
            {
                public void Configure(bool primary, bool secondary = false, bool tertiary = false, bool stackFlag = false) {}
            }
            public class Caller
            {
                public void Expected(Target t) => t.Configure(true, false, true, false);
                public void FlipSecondRegister(Target t) => t.Configure(true, true, true, false);
                public void OmitOptionalRegister(Target t) => t.Configure(true, false);
                public void FlipStack(Target t) => t.Configure(true, false, true, true);
                public void MultiSite(Target t, bool cond)
                {
                    if (cond) t.Configure(true, false, true, false);
                    else t.Configure(false, false, true, false);
                }
            }
            """;
        var syntax = CSharpSyntaxTree.ParseText(source);
        var refs = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        var compilation = CSharpCompilation.Create("Sample", [syntax], refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        stream.Position = 0;
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        MethodContract Read(string methodName)
        {
            var handle = reader.MethodDefinitions.Single(h => reader.GetString(reader.GetMethodDefinition(h).Name) == methodName);
            return CilContract.Read(pe, handle);
        }

        var expected = Read("Expected");
        Assert.Empty(AlignedCallParity.Compare(expected, expected, 0));

        var secondFlip = Assert.Single(AlignedCallParity.Compare(expected, Read("FlipSecondRegister"), 0));
        Assert.Equal("BOOL_ARG_INVERSION", secondFlip.Code);
        Assert.Contains("argument 1: 0", secondFlip.Expected);
        Assert.Contains("argument 1: 1", secondFlip.Actual);

        var optionalFlip = Assert.Single(AlignedCallParity.Compare(expected, Read("OmitOptionalRegister"), 0));
        Assert.Equal("BOOL_ARG_INVERSION", optionalFlip.Code);
        Assert.Contains("argument 2: 1", optionalFlip.Expected);
        Assert.Contains("argument 2: 0", optionalFlip.Actual);

        var stackFlip = Assert.Single(AlignedCallParity.Compare(expected, Read("FlipStack"), 0));
        Assert.Equal("STACK_BOOL_ARG_MISMATCH", stackFlip.Code);

        // Multi-site unaligned calls abstain.
        Assert.Empty(AlignedCallParity.Compare(Read("MultiSite"), expected, 0));
    }

    [CatalogTheory]
    [InlineData("DROPPED_NULL_REF_ARG")]
    public void CatchDroppedNullReferenceAndSwappedDelegateArguments(string code)
    {
        const string source = """
            using System;
            public class Thing {}
            public class Service
            {
                public void Run(int a, int b, Thing thing = null) {}
                public void Hook(Action onStart, Action onDone) {}
                public void Collect(params int[] values) {}
                public void Label(string text = null) {}
            }
            public class Caller
            {
                void OnDone() {}
                public void WithThing(Service s, Thing t) => s.Run(1, 2, t);
                public void DroppedThing(Service s, Thing t) => s.Run(1, 2);
                public void NativeNullThing(Service s) => s.Run(1, 2, null);
                public void HookSecond(Service s) => s.Hook(null, OnDone);
                public void HookSwapped(Service s) => s.Hook(OnDone, null);
                public void CollectEmpty(Service s) => s.Collect(Array.Empty<int>());
                public void CollectNull(Service s) => s.Collect(null);
                public void LabelValue(Service s, string text) => s.Label(text);
                public void LabelNull(Service s) => s.Label(null);
            }
            """;
        var syntax = CSharpSyntaxTree.ParseText(source);
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p))
            .ToArray();
        var compilation = CSharpCompilation.Create("Sample", [syntax], refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        stream.Position = 0;
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        MethodContract Read(string methodName)
        {
            var handle = reader.MethodDefinitions.Single(h => reader.GetString(reader.GetMethodDefinition(h).Name) == methodName);
            return CilContract.Read(pe, handle);
        }

        // (a) Omitted optional Thing = null reference arg is caught.
        var omitted = Assert.Single(AlignedCallParity.Compare(Read("WithThing"), Read("DroppedThing"), 0));
        Assert.Equal(code, omitted.Code);
        Assert.Equal("HIGH", omitted.Severity);
        Assert.Contains("argument 2", omitted.Expected);
        Assert.Contains("null", omitted.Actual);

        // (b) Swapped (null, Action) vs (Action, null) is caught.
        var swapped = Assert.Single(AlignedCallParity.Compare(Read("HookSecond"), Read("HookSwapped"), 0));
        Assert.Equal(code, swapped.Code);
        Assert.Equal("HIGH", swapped.Severity);
        Assert.Contains("argument 1", swapped.Expected);
        Assert.Contains("null", swapped.Actual);

        // (c) params int[] (Array.Empty vs null), string = null, and native null/0/unknown never false-positive.
        Assert.Empty(AlignedCallParity.Compare(Read("CollectEmpty"), Read("CollectNull"), 0));
        Assert.Empty(AlignedCallParity.Compare(Read("LabelValue"), Read("LabelNull"), 0));
        Assert.Empty(AlignedCallParity.Compare(Read("NativeNullThing"), Read("DroppedThing"), 0));
        Assert.Empty(AlignedCallParity.Compare(Read("WithThing"), Read("WithThing"), 0));

        var nativeZeroAndUnknown = Body() with
        {
            Calls = [new CallSite(10, ["Sample.dll!Service::Run(System.Int32,System.Int32,Thing)->System.Void"])
            {
                Result = new("System.Void", default, false, null),
                Arguments =
                [
                    new(0, "receiver", "Service", new("receiver", "Service", Origin: "arg0")),
                    new(1, "a", "System.Int32", new("integer", "1", 1)),
                    new(2, "b", "System.Int32", new("integer", "2", 2)),
                    new(3, "thing", "Thing", new("integer", "0", 0))
                ]
            }]
        };
        Assert.Empty(AlignedCallParity.Compare(nativeZeroAndUnknown, Read("DroppedThing"), 0));
        var nativeUnknown = nativeZeroAndUnknown with
        {
            Calls = [nativeZeroAndUnknown.Calls[0] with
            {
                Arguments = [nativeZeroAndUnknown.Calls[0].Arguments[0], nativeZeroAndUnknown.Calls[0].Arguments[1], nativeZeroAndUnknown.Calls[0].Arguments[2], new(3, "thing", "Thing", new("native result", "unknown"))]
            }]
        };
        Assert.Empty(AlignedCallParity.Compare(nativeUnknown, Read("DroppedThing"), 0));
    }

    [Fact]
    public void AllowCommutativeNullEqualityOperandOrder()
    {
        const string source = """
            public class Handle
            {
                public static bool operator ==(Handle a, Handle b) => object.ReferenceEquals(a, b);
                public static bool operator !=(Handle a, Handle b) => !object.ReferenceEquals(a, b);
                public override bool Equals(object obj) => object.ReferenceEquals(this, obj);
                public override int GetHashCode() => 0;
            }
            public class Checks
            {
                public bool NullLeftEq(Handle h) => null == h;
                public bool NullRightEq(Handle h) => h == null;
                public bool NullLeftNeq(Handle h) => null != h;
                public bool NullRightNeq(Handle h) => h != null;
                public bool RefEqLeft(Handle h) => object.ReferenceEquals(null, h);
                public bool RefEqRight(Handle h) => object.ReferenceEquals(h, null);
                public bool ObjEqLeft(Handle h) => object.Equals(null, h);
                public bool ObjEqRight(Handle h) => object.Equals(h, null);
            }
            """;
        var syntax = CSharpSyntaxTree.ParseText(source);
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p))
            .ToArray();
        var compilation = CSharpCompilation.Create("Sample", [syntax], refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        stream.Position = 0;
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        MethodContract Read(string methodName)
        {
            var handle = reader.MethodDefinitions.Single(h => reader.GetString(reader.GetMethodDefinition(h).Name) == methodName);
            return CilContract.Read(pe, handle);
        }

        Assert.Empty(AlignedCallParity.Compare(Read("NullLeftEq"), Read("NullRightEq"), 0));
        Assert.Empty(AlignedCallParity.Compare(Read("NullLeftNeq"), Read("NullRightNeq"), 0));
        Assert.Empty(AlignedCallParity.Compare(Read("RefEqLeft"), Read("RefEqRight"), 0));
        Assert.Empty(AlignedCallParity.Compare(Read("ObjEqLeft"), Read("ObjEqRight"), 0));
    }

    [Fact]
    public void CatchEnumArgMismatchOnClosedGenericStaticCallDespiteUnrelatedCalls()
    {
        const string callee = "Lib.dll!StateHelper::Apply<Payload>(Slot,Payload,UpdateMode)->System.Void";
        var genericCall = new CallSite(20, [callee])
        {
            GenericArguments = ["Payload"],
            Result = new("System.Void", Iced.Intel.Register.None, false, null),
            Arguments =
            [
                new(0, "slot", "Slot", null),
                new(1, "payload", "Payload", null),
                new(2, "mode", "UpdateMode", new("integer", "0", 0)) { IsEnum = true }
            ]
        };
        var runtimeHelper = new CallSite(12, []) { IsRuntimeHelper = true, RuntimeHelper = "helper il2cpp_metadata_init(Payload)" };
        var unrelatedAliased = new CallSite(30, ["Lib.dll!Other::First()->System.Int32", "Lib.dll!Other::Second()->System.Int32"]);
        var unrelatedUnregistered = new CallSite(40, []);
        var nativeBody = Body() with
        {
            Calls = [runtimeHelper, genericCall, unrelatedAliased, unrelatedUnregistered],
            Usages = [new SlotUse(16, new(6, 1, callee + " [0x06000010]"))]
        };
        var candidateMismatch = Body() with
        {
            Calls = [genericCall with
            {
                Arguments = [genericCall.Arguments[0], genericCall.Arguments[1], new(2, "mode", "UpdateMode", new("integer", "11", 11)) { IsEnum = true }]
            }]
        };
        var candidateMatch = Body() with { Calls = [genericCall] };

        var finding = Assert.Single(AlignedCallParity.Compare(nativeBody, candidateMismatch, 0));
        Assert.Equal("ENUM_ARG_MISMATCH", finding.Code);
        Assert.Contains("argument 2: 0", finding.Expected);
        Assert.Equal("argument 2: 11", finding.Actual);
        Assert.Empty(AlignedCallParity.Compare(nativeBody, candidateMatch, 0));

        // Abstain if an aliased direct call could share the same generic method definition.
        var potentiallyAliased = nativeBody with
        {
            Calls = [.. nativeBody.Calls, new CallSite(50, ["Lib.dll!StateHelper::Apply(Slot,T,UpdateMode)->System.Void", "Lib.dll!Other::Third()->System.Void"])]
        };
        Assert.Empty(AlignedCallParity.Compare(potentiallyAliased, candidateMismatch, 0));

        // Abstain if the MethodSpec usage slot appears more than once (could feed an unresolved second call).
        var duplicateSpec = nativeBody with
        {
            Usages = [.. nativeBody.Usages, new SlotUse(36, new(6, 1, callee + " [0x06000010]"))]
        };
        Assert.Empty(AlignedCallParity.Compare(duplicateSpec, candidateMismatch, 0));
    }

    [Fact]
    public void DelegateInvokeMissingNormalizesCompilerGeneratedOrdinalsWithoutWeakeningRecall()
    {
        const string source = """
            using System;
            public class Host
            {
                public sealed class Dummy { public void Run() {} }
            }
            """;
        var syntax = CSharpSyntaxTree.ParseText(source);
        var refs = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        var compilation = CSharpCompilation.Create("Sample", [syntax], refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var stream = new MemoryStream();
        Assert.True(compilation.Emit(stream).Success);
        stream.Position = 0;
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var runHandle = reader.MethodDefinitions.Single(h => reader.GetString(reader.GetMethodDefinition(h).Name) == "Run");
        int token = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(runHandle);

        MethodContract WithInvokes(params DelegateInvokeSite[] invokes) =>
            Body() with { DelegateInvokes = invokes };

        // Display-class ordinal drift (<>c__DisplayClass19_0 vs <>c__DisplayClass42_0) matches cleanly.
        var natDisplay = WithInvokes(new DelegateInvokeSite(0x100, "Demo.Runner+<>c__DisplayClass19_0", "onStarted", "System.Action"));
        var candDisplay = WithInvokes(new DelegateInvokeSite(0x10, "Demo.Runner+<>c__DisplayClass42_0", "onStarted", "System.Action"));
        Assert.Empty(DelegateInvokeParity.Compare(natDisplay, candDisplay, 0, pe, token));

        var sibling = new DelegateInvokeSite(0x101, "Demo.Runner+<>c__DisplayClass19_1", "onStarted", "System.Action");
        var both = WithInvokes(natDisplay.DelegateInvokes[0], sibling);
        var missing = Assert.Single(DelegateInvokeParity.Compare(both, candDisplay, 0, pe, token));
        Assert.Contains("DisplayClass19_1", missing.Expected);
        Assert.Single(DelegateInvokeParity.Compare(WithInvokes(sibling), candDisplay, 0, pe, token));
        var ambiguous = WithInvokes(natDisplay.DelegateInvokes[0], sibling with { DeclaringType = "Demo.Runner+<>c__DisplayClass20_0" });
        Assert.Equal(2, DelegateInvokeParity.Compare(ambiguous, candDisplay, 0, pe, token).Length);

        // State-machine ordinal drift (<ExecuteAsync>d__18 vs <ExecuteAsync>d__54) and hoisted local drift (<cb>5__2 vs <cb>5__7) match cleanly.
        var natState = WithInvokes(
            new DelegateInvokeSite(0x110, "Demo.Runner+<ExecuteAsync>d__18", "callback", "System.Action"),
            new DelegateInvokeSite(0x120, "Demo.Runner+<ExecuteAsync>d__18", "<cb>5__2", "System.Action"));
        var candState = WithInvokes(
            new DelegateInvokeSite(0x20, "Demo.Runner+<ExecuteAsync>d__54", "callback", "System.Action"),
            new DelegateInvokeSite(0x30, "Demo.Runner+<ExecuteAsync>d__54", "<cb>5__7", "System.Action"));
        Assert.Empty(DelegateInvokeParity.Compare(natState, candState, 0, pe, token));

        // Recall preserved: different delegate field name or omitted invoke is still flagged.
        var wrongField = WithInvokes(new DelegateInvokeSite(0x10, "Demo.Runner+<>c__DisplayClass42_0", "onFinished", "System.Action"));
        var wrongFinding = Assert.Single(DelegateInvokeParity.Compare(natDisplay, wrongField, 0, pe, token));
        Assert.Equal("DELEGATE_INVOKE_MISSING", wrongFinding.Code);

        var wrongMethodState = WithInvokes(new DelegateInvokeSite(0x20, "Demo.Runner+<OtherAsync>d__54", "callback", "System.Action"));
        Assert.Single(DelegateInvokeParity.Compare(WithInvokes(new DelegateInvokeSite(0x110, "Demo.Runner+<ExecuteAsync>d__18", "callback", "System.Action")), wrongMethodState, 0, pe, token));
    }
}

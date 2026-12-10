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
        var ctorBugFinding = Assert.Single(AlignedCallParity.Compare(nativeCtorLiteral, Read("CtorBug"), 0));
        Assert.Equal("STACK_BOOL_ARG_MISMATCH", ctorBugFinding.Code);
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
        var methodBugFinding = Assert.Single(AlignedCallParity.Compare(nativeMethodLiteral, Read("MethodStackBug"), 0));
        Assert.Equal("STACK_BOOL_ARG_MISMATCH", methodBugFinding.Code);
        Assert.Equal("HIGH", methodBugFinding.Severity);
        Assert.Contains("false (0)", methodBugFinding.Expected);
        Assert.Contains("UnityEngine.Object::op_Implicit(UnityEngine.Object)", methodBugFinding.Actual);

        Assert.Empty(AlignedCallParity.Compare(nativeMethodLiteral, Read("MethodStackLiteral"), 0));

        var guardedFinding = Assert.Single(AlignedCallParity.Compare(Read("GuardedStackLiteral"), Read("GuardedStackBug"), 0));
        Assert.Equal("STACK_BOOL_ARG_MISMATCH", guardedFinding.Code);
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
}

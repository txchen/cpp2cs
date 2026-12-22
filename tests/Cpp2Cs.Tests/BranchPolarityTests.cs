using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class BranchPolarityTests
{
    static readonly MetadataReference Core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);

    static PEReader Compile(string source, OptimizationLevel level = OptimizationLevel.Release, string image = "Example")
    {
        var compilation = CSharpCompilation.Create(
            image,
            [CSharpSyntaxTree.ParseText(source)],
            [Core],
            new(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: level));
        using var buffer = new MemoryStream();
        var emit = compilation.Emit(buffer);
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));
        return new(new MemoryStream(buffer.ToArray()));
    }

    static (MethodContract Contract, CilBody Decoded) ReadMethod(PEReader pe, string name)
    {
        var reader = pe.GetMetadataReader();
        var handle = reader.MethodDefinitions.Single(h => reader.StringComparer.Equals(reader.GetMethodDefinition(h).Name, name));
        var def = reader.GetMethodDefinition(handle);
        var decoded = CilBody.Read(pe.GetMethodBody(def.RelativeVirtualAddress), reader);
        return (CilContract.Read(pe, handle, decoded: decoded), decoded);
    }

    [CatalogTheory]
    [InlineData("BRANCH_POLARITY_MISMATCH")]
    public void DetectShortCircuitAndDirectBranchPolarityMismatches(string code)
    {
        const string source = """
            using System;
            class InputState
            {
                public bool IsAiming => false;
            }
            class Actor
            {
                public InputState Input;
                public bool Aiming;
                public bool Escaping;
                void DoAction() {}
                void DoOther() {}

                public bool GetterAnd(float x) => !Input.IsAiming && Math.Abs(x) > 0.5f;
                public bool GetterOr(float x) => Input.IsAiming || Math.Abs(x) > 0.5f;
                public bool GetterDeMorgan(float x) => !(Input.IsAiming || Math.Abs(x) <= 0.5f);

                public bool FieldAnd(float x) => !Aiming && Math.Abs(x) > 0.5f;
                public bool FieldOr(float x) => Aiming || Math.Abs(x) > 0.5f;
                public bool FieldDeMorgan(float x) => !(Aiming || Math.Abs(x) <= 0.5f);

                public void GetterIfEscapeAnd(float x)
                {
                    bool escape = !Input.IsAiming && Math.Abs(x) > 0.5f;
                    if (escape) DoAction();
                }
                public void GetterIfEscapeOr(float x)
                {
                    bool escape = Input.IsAiming || Math.Abs(x) > 0.5f;
                    if (escape) DoAction();
                }
                public void GetterIfEscapeDeMorgan(float x)
                {
                    if (!(Input.IsAiming || Math.Abs(x) <= 0.5f)) DoAction();
                }

                public void FieldStoreAnd(float x)
                {
                    Escaping = !Aiming && Math.Abs(x) > 0.5f;
                }
                public void FieldStoreOr(float x)
                {
                    Escaping = Aiming || Math.Abs(x) > 0.5f;
                }

                public void DirectGetterTrue() { if (Input.IsAiming) DoAction(); }
                public void DirectGetterFalse() { if (!Input.IsAiming) DoAction(); }
                public void DirectFieldTrue() { if (Aiming) DoAction(); }
                public void DirectFieldFalse() { if (!Aiming) DoAction(); }

                public void ReorderedIfElseA() { if (Aiming) DoAction(); else DoOther(); }
                public void ReorderedIfElseB() { if (!Aiming) DoOther(); else DoAction(); }

                public void MultiGetterA() { if (Input.IsAiming) DoAction(); if (Input.IsAiming) DoOther(); }
                public void MultiGetterB() { if (!Input.IsAiming) DoAction(); if (!Input.IsAiming) DoOther(); }
            }
            """;

        using var releasePe = Compile(source, OptimizationLevel.Release);
        using var debugPe = Compile(source, OptimizationLevel.Debug);

        // True positive: !input.IsAiming && Math.Abs(x) > 0.5f vs input.IsAiming || Math.Abs(x) > 0.5f
        var (getterAnd, _) = ReadMethod(releasePe, "GetterAnd");
        var (getterOr, getterOrCil) = ReadMethod(releasePe, "GetterOr");
        var (getterOrDbg, getterOrDbgCil) = ReadMethod(debugPe, "GetterOr");
        var (getterDeMorgan, getterDeMorganCil) = ReadMethod(releasePe, "GetterDeMorgan");
        Assert.Equal(code, Assert.Single(BranchPolarityParity.Compare(getterAnd, getterOr, getterOrCil, 0)).Code);
        Assert.Equal(code, Assert.Single(BranchPolarityParity.Compare(getterAnd, getterOrDbg, getterOrDbgCil, 0)).Code);
        Assert.Empty(BranchPolarityParity.Compare(getterAnd, getterAnd, ReadMethod(releasePe, "GetterAnd").Decoded, 0));
        Assert.Empty(BranchPolarityParity.Compare(getterAnd, getterDeMorgan, getterDeMorganCil, 0));

        // True positive: bool field !Aiming && Math.Abs(x) > 0.5f vs Aiming || Math.Abs(x) > 0.5f
        var (fieldAnd, fieldAndCil) = ReadMethod(releasePe, "FieldAnd");
        var (fieldOr, fieldOrCil) = ReadMethod(releasePe, "FieldOr");
        var (fieldDeMorgan, fieldDeMorganCil) = ReadMethod(releasePe, "FieldDeMorgan");
        Assert.Equal(code, Assert.Single(BranchPolarityParity.Compare(fieldAnd, fieldOr, fieldOrCil, 0)).Code);
        Assert.Empty(BranchPolarityParity.Compare(fieldAnd, fieldAnd, fieldAndCil, 0));
        Assert.Empty(BranchPolarityParity.Compare(fieldAnd, fieldDeMorgan, fieldDeMorganCil, 0));

        // True positive: bool escape = ...; if (escape) DoAction(); (both Release and Debug CIL)
        var (ifAnd, ifAndCil) = ReadMethod(releasePe, "GetterIfEscapeAnd");
        var (ifOr, ifOrCil) = ReadMethod(releasePe, "GetterIfEscapeOr");
        var (ifOrDbg, ifOrDbgCil) = ReadMethod(debugPe, "GetterIfEscapeOr");
        var (ifDeMorgan, ifDeMorganCil) = ReadMethod(releasePe, "GetterIfEscapeDeMorgan");
        Assert.Equal(code, Assert.Single(BranchPolarityParity.Compare(ifAnd, ifOr, ifOrCil, 0, originalCil: ifAndCil)).Code);
        Assert.Equal(code, Assert.Single(BranchPolarityParity.Compare(ifAnd, ifOrDbg, ifOrDbgCil, 0, originalCil: ifAndCil)).Code);
        Assert.Empty(BranchPolarityParity.Compare(ifAnd, ifAnd, ifAndCil, 0, originalCil: ifAndCil));
        Assert.Empty(BranchPolarityParity.Compare(ifAnd, ifDeMorgan, ifDeMorganCil, 0, originalCil: ifAndCil));

        // True positive: Escaping = !Aiming && ... vs Escaping = Aiming || ...
        var (storeAnd, storeAndCil) = ReadMethod(releasePe, "FieldStoreAnd");
        var (storeOr, storeOrCil) = ReadMethod(releasePe, "FieldStoreOr");
        Assert.Equal(code, Assert.Single(BranchPolarityParity.Compare(storeAnd, storeOr, storeOrCil, 0, originalCil: storeAndCil)).Code);

        // True positive: if (flag) DoAction(); vs if (!flag) DoAction(); (getter & bool field)
        var (directGetterTrue, directGetterTrueCil) = ReadMethod(releasePe, "DirectGetterTrue");
        var (directGetterFalse, directGetterFalseCil) = ReadMethod(releasePe, "DirectGetterFalse");
        Assert.Equal(code, Assert.Single(BranchPolarityParity.Compare(directGetterTrue, directGetterFalse, directGetterFalseCil, 0)).Code);
        Assert.Empty(BranchPolarityParity.Compare(directGetterTrue, directGetterTrue, directGetterTrueCil, 0));

        var (directFieldTrue, directFieldTrueCil) = ReadMethod(releasePe, "DirectFieldTrue");
        var (directFieldFalse, directFieldFalseCil) = ReadMethod(releasePe, "DirectFieldFalse");
        Assert.Equal(code, Assert.Single(BranchPolarityParity.Compare(directFieldTrue, directFieldFalse, directFieldFalseCil, 0)).Code);
        Assert.Empty(BranchPolarityParity.Compare(directFieldTrue, directFieldTrue, directFieldTrueCil, 0));

        // True negative: reordered if/else preserves guarded landmark polarity.
        var (ifElseA, _) = ReadMethod(releasePe, "ReorderedIfElseA");
        var (ifElseB, ifElseBCil) = ReadMethod(releasePe, "ReorderedIfElseB");
        Assert.Empty(BranchPolarityParity.Compare(ifElseA, ifElseB, ifElseBCil, 0));

        // True negative: multi-occurrence getters are excluded.
        var (multiA, _) = ReadMethod(releasePe, "MultiGetterA");
        var (multiB, multiBCil) = ReadMethod(releasePe, "MultiGetterB");
        Assert.Empty(BranchPolarityParity.Compare(multiA, multiB, multiBCil, 0));
    }

    [Fact]
    public void ExtractNativeX64BoolFieldAndGetterGuardsAgainstCompiledCil()
    {
        // Synthetic native x86-64 method on Sample with bool field Flag at offset 0x10 and void DoAction():
        //   cmp byte ptr [rcx+0x10], 0   ; 80 79 10 00
        //   je +5                        ; 74 05  (if Flag == false, skip DoAction -> ret)
        //   call DoAction (+0x100)       ; e8 f2 00 00 00
        //   ret                          ; c3
        var s = new BinarySample();
        s.Set(19, 0, s.Name("Sample"));
        s.Set(19, 28, 1);
        s.Tables[19][64] = 2;
        s.Tables[19][68] = 1;
        s.Set(5, 0, s.Name("Run"));
        s.Set(5, 24, 0x86);
        s.Data(272, 1 << 16); // void
        s.Tables[5].AddRange(s.Tables[5].ToArray());
        s.Set(5, 32, s.Name("DoAction"));
        s.Set(5, 52, 0x06000002);
        s.Set(5, 56, 0x86);
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Flag"), 3, 0x04000001));
        s.Word(48, 2);
        s.Pointer(56, 1600);
        s.Word(1600, BinarySample.Base + 4096); // Run at 0x1000
        s.Word(1608, BinarySample.Base + 4352); // DoAction at 0x1100
        s.Word(176, 4);
        s.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index())
            s.Pointer(800 + 8 * n, offset);
        s.Data(900, 0, 0, 2 << 16); // System.Boolean
        s.Pointer(216, 940);
        s.Pointer(940, 956);
        s.Data(956, 16); // Flag at offset 0x10
        // 0x1000: 80 79 10 00 (4B) | 0x1004: 74 05 (2B -> 0x100b) | 0x1006: e8 f5 00 00 00 (5B -> 0x1100) | 0x100b: c3
        Convert.FromHexString("807910007405e8f5000000c3").CopyTo(s.Image, 512);
        s.Image[768] = 0xc3; // DoAction: ret
        var nativeFieldGuard = s.Root();

        var guard = Assert.Single(nativeFieldGuard.BoolGuardBranches);
        Assert.Equal("field", guard.Kind);
        Assert.Equal("Sample::Flag", guard.Key);

        using var matchingPe = Compile("class Sample { bool Flag; void DoAction() {} public void Run() { if (Flag) DoAction(); } }", image: "Sample");
        using var invertedPe = Compile("class Sample { bool Flag; void DoAction() {} public void Run() { if (!Flag) DoAction(); } }", image: "Sample");

        var (matchCand, matchCil) = ReadMethod(matchingPe, "Run");
        var (invCand, invCil) = ReadMethod(invertedPe, "Run");

        Assert.Empty(BranchPolarityParity.Compare(nativeFieldGuard, matchCand, matchCil, BinarySample.Base));
        Assert.Equal("BRANCH_POLARITY_MISMATCH", Assert.Single(BranchPolarityParity.Compare(nativeFieldGuard, invCand, invCil, BinarySample.Base)).Code);
    }

    [Fact]
    public void IgnoreNullChecksAndOperatorCalls()
    {
        const string source = """
            namespace UnityEngine
            {
                public class Object
                {
                    public static implicit operator bool(Object o) => o != null;
                }
            }
            class Holder
            {
                UnityEngine.Object Target;
                void DoAction() {}
                public void CheckTrue() { if (Target) DoAction(); }
                public void CheckFalse() { if (!Target) DoAction(); }
            }
            """;
        using var pe = Compile(source);
        var (checkTrue, _) = ReadMethod(pe, "CheckTrue");
        var (checkFalse, checkFalseCil) = ReadMethod(pe, "CheckFalse");
        Assert.Empty(checkTrue.BoolGuardBranches);
        Assert.Empty(checkFalse.BoolGuardBranches);
        Assert.Empty(BranchPolarityParity.Compare(checkTrue, checkFalse, checkFalseCil, 0));
    }

    [Fact]
    public void IgnoreDistinctReceiverAndOverwrittenBypassBoolFieldStores()
    {
        const string source = """
            class Node
            {
                public bool Flag;
                public bool IsLeader;
                public bool IsJumping;
                void DoWork() {}

                public void DistinctA(Node other)
                {
                    if (Flag) DoWork();
                    else { this.IsLeader = false; other.IsLeader = true; }
                }
                public void DistinctB(Node other)
                {
                    if (Flag) DoWork();
                    else { other.IsLeader = true; this.IsLeader = false; }
                }

                public void OverwrittenA(bool jumpPressed)
                {
                    if (Flag) DoWork();
                    else { IsJumping = false; if (jumpPressed) IsJumping = true; }
                }
                public void OverwrittenB(bool jumpPressed)
                {
                    if (Flag) DoWork();
                    else { IsJumping = true; if (!jumpPressed) IsJumping = false; }
                }
            }
            """;

        using var pe = Compile(source);

        var (distinctA, distinctACil) = ReadMethod(pe, "DistinctA");
        var (distinctB, distinctBCil) = ReadMethod(pe, "DistinctB");
        Assert.Empty(BranchPolarityParity.Compare(distinctA, distinctB, distinctBCil, 0, originalCil: distinctACil));

        var (overwrittenA, overwrittenACil) = ReadMethod(pe, "OverwrittenA");
        var (overwrittenB, overwrittenBCil) = ReadMethod(pe, "OverwrittenB");
        Assert.Empty(BranchPolarityParity.Compare(overwrittenA, overwrittenB, overwrittenBCil, 0, originalCil: overwrittenACil));
    }

    [Fact]
    public void DetectNativeX64ShortCircuitWithSharedRetEpilogue()
    {
        // Case 1: bool getter with shared `ret` epilogue (IsAiming() || CheckThreshold()):
        //   0x1000: call IsAiming (0x1100)       ; e8 fb 00 00 00
        //   0x1005: test al, al                  ; 84 c0
        //   0x1007: jne 0x100e (shared ret)      ; 75 05  (AL is already 1)
        //   0x1009: call CheckThreshold (0x1140) ; e8 32 01 00 00
        //   0x100e: ret                          ; c3
        var getterSample = new BinarySample();
        getterSample.Set(19, 0, getterSample.Name("Sample"));
        getterSample.Set(19, 28, 1);
        getterSample.Tables[19][64] = 3;
        getterSample.Set(5, 0, getterSample.Name("Check"));
        getterSample.Set(5, 8, 3); // returns System.Boolean (type 3)
        getterSample.Set(5, 24, 0x86);
        var proto = getterSample.Tables[5].ToArray();
        getterSample.Tables[5].AddRange(proto);
        getterSample.Set(5, 32, getterSample.Name("IsAiming"));
        getterSample.Set(5, 52, 0x06000002);
        getterSample.Set(5, 56, 0x86);
        getterSample.Tables[5].AddRange(proto);
        getterSample.Set(5, 64, getterSample.Name("CheckThreshold"));
        getterSample.Set(5, 84, 0x06000003);
        getterSample.Set(5, 88, 0x86);
        getterSample.Word(48, 3);
        getterSample.Pointer(56, 1600);
        getterSample.Word(1600, BinarySample.Base + 4096); // Check at 0x1000
        getterSample.Word(1608, BinarySample.Base + 4352); // IsAiming at 0x1100
        getterSample.Word(1616, BinarySample.Base + 4416); // CheckThreshold at 0x1140
        getterSample.Word(176, 4);
        getterSample.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index())
            getterSample.Pointer(800 + 8 * n, offset);
        getterSample.Data(900, 0, 0, 2 << 16); // System.Boolean
        Convert.FromHexString("e8fb00000084c07505e832010000c3").CopyTo(getterSample.Image, 512);
        getterSample.Image[768] = 0xc3;
        getterSample.Image[832] = 0xc3;
        var nativeGetterOr = getterSample.Root();

        using var getterMatchPe = Compile("class Sample { bool IsAiming() => false; bool CheckThreshold() => false; public bool Check() => IsAiming() || CheckThreshold(); }", image: "Sample");
        using var getterFlipPe = Compile("class Sample { bool IsAiming() => false; bool CheckThreshold() => false; public bool Check() => !IsAiming() && CheckThreshold(); }", image: "Sample");

        var (gmCand, gmCil) = ReadMethod(getterMatchPe, "Check");
        var (gfCand, gfCil) = ReadMethod(getterFlipPe, "Check");
        Assert.Empty(BranchPolarityParity.Compare(nativeGetterOr, gmCand, gmCil, BinarySample.Base));
        Assert.Equal("BRANCH_POLARITY_MISMATCH", Assert.Single(BranchPolarityParity.Compare(nativeGetterOr, gfCand, gfCil, BinarySample.Base)).Code);

        // Case 2: preloaded `xor eax, eax` + memory bool field with shared `ret` (!Flag && CheckThreshold()):
        //   0x1000: xor eax, eax                 ; 31 c0
        //   0x1002: cmp byte ptr [rcx+0x10], 0   ; 80 79 10 00
        //   0x1006: jne 0x100d (shared ret)      ; 75 05  (EAX is already 0)
        //   0x1008: call CheckThreshold (0x1100) ; e8 f3 00 00 00
        //   0x100d: ret                          ; c3
        var fieldSample = new BinarySample();
        fieldSample.Set(19, 0, fieldSample.Name("Sample"));
        fieldSample.Set(19, 28, 1);
        fieldSample.Tables[19][64] = 2;
        fieldSample.Tables[19][68] = 1;
        fieldSample.Set(5, 0, fieldSample.Name("Check"));
        fieldSample.Set(5, 8, 3); // returns System.Boolean
        fieldSample.Set(5, 24, 0x86);
        fieldSample.Tables[5].AddRange(fieldSample.Tables[5].ToArray());
        fieldSample.Set(5, 32, fieldSample.Name("CheckThreshold"));
        fieldSample.Set(5, 52, 0x06000002);
        fieldSample.Set(5, 56, 0x86);
        fieldSample.Tables[11].AddRange(BinarySample.Words(fieldSample.Name("Flag"), 3, 0x04000001));
        fieldSample.Word(48, 2);
        fieldSample.Pointer(56, 1600);
        fieldSample.Word(1600, BinarySample.Base + 4096); // Check at 0x1000
        fieldSample.Word(1608, BinarySample.Base + 4352); // CheckThreshold at 0x1100
        fieldSample.Word(176, 4);
        fieldSample.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index())
            fieldSample.Pointer(800 + 8 * n, offset);
        fieldSample.Data(900, 0, 0, 2 << 16); // System.Boolean
        fieldSample.Pointer(216, 940);
        fieldSample.Pointer(940, 956);
        fieldSample.Data(956, 16); // Flag at offset 0x10
        Convert.FromHexString("31c0807910007505e8f3000000c3").CopyTo(fieldSample.Image, 512);
        fieldSample.Image[768] = 0xc3;
        var nativeFieldAnd = fieldSample.Root();

        using var fieldMatchPe = Compile("class Sample { bool Flag; bool CheckThreshold() => false; public bool Check() => !Flag && CheckThreshold(); }", image: "Sample");
        using var fieldFlipPe = Compile("class Sample { bool Flag; bool CheckThreshold() => false; public bool Check() => Flag || CheckThreshold(); }", image: "Sample");

        var (fmCand, fmCil) = ReadMethod(fieldMatchPe, "Check");
        var (ffCand, ffCil) = ReadMethod(fieldFlipPe, "Check");
        Assert.Empty(BranchPolarityParity.Compare(nativeFieldAnd, fmCand, fmCil, BinarySample.Base));
        Assert.Equal("BRANCH_POLARITY_MISMATCH", Assert.Single(BranchPolarityParity.Compare(nativeFieldAnd, ffCand, ffCil, BinarySample.Base)).Code);
    }
}

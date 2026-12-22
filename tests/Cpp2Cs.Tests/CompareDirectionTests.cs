using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace Cpp2Cs.Tests;

public class CompareDirectionTests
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

    static byte[] Assemble(ulong baseAddress, Action<Assembler> emit)
    {
        var asm = new Assembler(64);
        emit(asm);
        using var ms = new MemoryStream();
        asm.Assemble(new StreamCodeWriter(ms), baseAddress);
        return ms.ToArray();
    }

    [CatalogTheory]
    [InlineData("COMPARE_DIRECTION_MISMATCH")]
    public void DetectNumericCompareDirectionMismatchesAndAllowEquivalences(string code)
    {
        const string source = """
            using System;
            class BaseActor
            {
                protected float BaseHp;
            }
            class Actor : BaseActor
            {
                public float Hp;
                public float Timer;
                public float Duration;
                public int Count;
                public int Mode;
                public bool Ready;
                public bool Wins;
                void Die() {}
                void Trigger() {}
                void Other() {}

                // Float branch: x > 0.5f vs x < 0.5f, plus operand swap 0.5f < x
                public void FloatBranchGt(float x) { if (x > 0.5f) Trigger(); }
                public void FloatBranchLt(float x) { if (x < 0.5f) Trigger(); }
                public void FloatBranchSwapped(float x) { if (0.5f < x) Trigger(); }

                // Float bool return: x > 0.5f vs x < 0.5f
                public bool FloatReturnGt(float x) => x > 0.5f;
                public bool FloatReturnLt(float x) => x < 0.5f;
                public bool FloatReturnSwapped(float x) => 0.5f < x;

                // Untracked expression with unique float constant: Math.Abs(x) > 0.5f vs < 0.5f
                public void AbsGt(float x) { if (Math.Abs(x) > 0.5f) Trigger(); }
                public void AbsLt(float x) { if (Math.Abs(x) < 0.5f) Trigger(); }

                // Field vs zero float: hp <= 0f vs hp >= 0f (plus inherited field)
                public void HpLeZero() { if (Hp <= 0f) Die(); }
                public void HpGeZero() { if (Hp >= 0f) Die(); }
                public void BaseHpLeZero() { if (BaseHp <= 0f) Die(); }
                public void BaseHpGeZero() { if (BaseHp >= 0f) Die(); }

                // Post-dominating unconditional write after if (true negative: same > direction)
                public void GuardedResetA() { if (Hp > 0f) { Trigger(); Hp = 0f; } }
                public void GuardedResetB() { if (Hp > 0f) Trigger(); Hp = 0f; }

                // Field vs field: timer >= duration vs timer <= duration
                public void TimerGeDuration() { if (Timer >= Duration) Trigger(); }
                public void TimerLeDuration() { if (Timer <= Duration) Trigger(); }
                public void TimerSwapped() { if (Duration <= Timer) Trigger(); }

                // Integer relational: count >= 3 vs count <= 3, plus boundary equivalence count < 4 vs count <= 3
                public void CountGe3() { if (Count >= 3) Trigger(); }
                public void CountLe3() { if (Count <= 3) Trigger(); }
                public void CountLt4() { if (Count < 4) Trigger(); }

                // Integer boundary pair (true negative): < 3 / >= 4 vs <= 2 / > 3
                public void SplitA() { if (Count < 3) Die(); else if (Count >= 4) Trigger(); }
                public void SplitB() { if (Count <= 2) Die(); else if (Count > 3) Trigger(); }

                // Integer equality: mode == 2 vs mode != 2, plus reordered if/else
                public void ModeEq2() { if (Mode == 2) Trigger(); }
                public void ModeNe2() { if (Mode != 2) Trigger(); }
                public void ModeIfElseA() { if (Mode == 2) Trigger(); else Other(); }
                public void ModeIfElseB() { if (Mode != 2) Other(); else Trigger(); }

                // Negated operand equivalence: -x > 0.5f vs x < -0.5f
                public void NegGt(float x) { if (-x > 0.5f) Trigger(); }
                public void NegEquiv(float x) { if (x < -0.5f) Trigger(); }

                // De Morgan equivalence: !Ready && x > 0.5f vs !(Ready || x <= 0.5f)
                public bool DeMorganA(float x) => !Ready && x > 0.5f;
                public bool DeMorganB(float x) => !(Ready || x <= 0.5f);

                // Direct bool field store soundness: ternary join, multi-instance, overwritten, branchless vs branched
                public void TernaryJoinA(bool invert, float x) { Ready = invert ? (x <= 0.5f) : (x > 0.5f); }
                public void TernaryJoinB(bool invert, float x) { Ready = !invert ? (x > 0.5f) : (x <= 0.5f); }

                public void MultiInstanceA(Actor other, float x) { bool win = x > 0.5f; this.Wins = win; other.Wins = !win; }
                public void MultiInstanceB(Actor other, float x) { bool win = x > 0.5f; other.Wins = !win; this.Wins = win; }

                public void OverwrittenStoreA(float x) { Ready = !(x > 0.5f); Ready = !Ready; }
                public void OverwrittenStoreB(float x) { Ready = x > 0.5f; }

                public void StoreBranchlessGt(float x) { Ready = x > 0.5f; }
                public void StoreBranchedGt(float x) { if (x > 0.5f) Ready = true; else Ready = false; }
                public void StoreBranchedLt(float x) { if (x < 0.5f) Ready = true; else Ready = false; }

                // Compiler-generated iterator state field <>1__state is excluded (true negative)
                public System.Collections.IEnumerator IterA() { yield return null; Trigger(); yield return null; }
                public System.Collections.IEnumerator IterB() { Trigger(); yield return null; }
                // Non-unique repeated constant on untracked expressions (true negative)
                public void RepeatedA(float a, float b) { if (Math.Abs(a) > 0.5f) Trigger(); if (Math.Abs(b) > 0.5f) Other(); }
                public void RepeatedB(float a, float b) { if (Math.Abs(a) < 0.5f) Trigger(); if (Math.Abs(b) < 0.5f) Other(); }
            }
            """;

        using var releasePe = Compile(source, OptimizationLevel.Release);
        using var debugPe = Compile(source, OptimizationLevel.Debug);

        void AssertMismatch(string origName, string candName, PEReader? candPe = null)
        {
            var (o, oCil) = ReadMethod(releasePe, origName);
            var (c, cCil) = ReadMethod(candPe ?? releasePe, candName);
            Assert.Equal(code, Assert.Single(CompareDirectionParity.Compare(o, c, cCil, 0, originalCil: oCil)).Code);
        }

        void AssertClean(string origName, string candName, PEReader? candPe = null)
        {
            var (o, oCil) = ReadMethod(releasePe, origName);
            var (c, cCil) = ReadMethod(candPe ?? releasePe, candName);
            Assert.Empty(CompareDirectionParity.Compare(o, c, cCil, 0, originalCil: oCil));
        }

        // True positives
        AssertMismatch("FloatBranchGt", "FloatBranchLt");
        AssertMismatch("FloatBranchGt", "FloatBranchLt", debugPe);
        AssertMismatch("FloatReturnGt", "FloatReturnLt");
        AssertMismatch("FloatReturnGt", "FloatReturnLt", debugPe);
        AssertMismatch("AbsGt", "AbsLt");
        AssertMismatch("HpLeZero", "HpGeZero");
        AssertMismatch("BaseHpLeZero", "BaseHpGeZero");
        AssertMismatch("TimerGeDuration", "TimerLeDuration");
        AssertMismatch("CountGe3", "CountLe3");
        AssertMismatch("ModeEq2", "ModeNe2");
        AssertMismatch("StoreBranchlessGt", "StoreBranchedLt");
        AssertMismatch("StoreBranchlessGt", "StoreBranchedLt", debugPe);

        // True negatives
        AssertClean("FloatBranchGt", "FloatBranchGt");
        AssertClean("FloatBranchGt", "FloatBranchSwapped");
        AssertClean("FloatReturnGt", "FloatReturnSwapped");
        AssertClean("TimerGeDuration", "TimerSwapped");
        AssertClean("CountLt4", "CountLe3");
        AssertClean("SplitA", "SplitB");
        AssertClean("ModeIfElseA", "ModeIfElseB");
        AssertClean("NegGt", "NegEquiv");
        AssertClean("DeMorganA", "DeMorganB");
        AssertClean("GuardedResetA", "GuardedResetB");
        AssertClean("TernaryJoinA", "TernaryJoinB");
        AssertClean("MultiInstanceA", "MultiInstanceB");
        AssertClean("OverwrittenStoreA", "OverwrittenStoreB");
        AssertClean("StoreBranchlessGt", "StoreBranchedGt");
        AssertClean("RepeatedA", "RepeatedB");

        static (MethodContract Contract, CilBody Decoded) ReadMoveNext(PEReader pe, string iteratorName)
        {
            var reader = pe.GetMetadataReader();
            var handle = reader.MethodDefinitions.Single(h =>
                reader.StringComparer.Equals(reader.GetMethodDefinition(h).Name, "MoveNext") &&
                reader.GetString(reader.GetTypeDefinition(reader.GetMethodDefinition(h).GetDeclaringType()).Name).Contains(iteratorName, StringComparison.Ordinal));
            var def = reader.GetMethodDefinition(handle);
            var decoded = CilBody.Read(pe.GetMethodBody(def.RelativeVirtualAddress), reader);
            return (CilContract.Read(pe, handle, decoded: decoded), decoded);
        }
        var (iterA, iterACil) = ReadMoveNext(releasePe, "IterA");
        var (iterB, iterBCil) = ReadMoveNext(releasePe, "IterB");
        Assert.Empty(CompareDirectionParity.Compare(iterA, iterB, iterBCil, 0, originalCil: iterACil));
    }

    [Fact]
    public void ExtractNativeX64FloatAndIntComparesAgainstCompiledCil()
    {
        // Case 1: Native float field vs 0f (if (Hp <= 0f) Die();)
        //   xorps xmm0, xmm0
        //   ucomiss xmm0, dword ptr [rcx+0x10]  ; compares 0f vs Hp (operand swapped!)
        //   jb skip                              ; if 0f < Hp (i.e. Hp > 0f), skip Die
        //   call Die
        //   skip: ret
        var floatSample = new BinarySample();
        floatSample.Set(19, 0, floatSample.Name("Sample"));
        floatSample.Set(19, 28, 1);
        floatSample.Tables[19][64] = 2;
        floatSample.Tables[19][68] = 1;
        floatSample.Set(5, 0, floatSample.Name("Check"));
        floatSample.Set(5, 24, 0x86);
        floatSample.Data(272, 1 << 16); // void
        floatSample.Tables[5].AddRange(floatSample.Tables[5].ToArray());
        floatSample.Set(5, 32, floatSample.Name("Die"));
        floatSample.Set(5, 52, 0x06000002);
        floatSample.Set(5, 56, 0x86);
        floatSample.Tables[11].AddRange(BinarySample.Words(floatSample.Name("Hp"), 3, 0x04000001));
        floatSample.Word(48, 2);
        floatSample.Pointer(56, 1600);
        floatSample.Word(1600, BinarySample.Base + 4096); // Check at 0x1000
        floatSample.Word(1608, BinarySample.Base + 4352); // Die at 0x1100
        floatSample.Word(176, 4);
        floatSample.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index())
            floatSample.Pointer(800 + 8 * n, offset);
        floatSample.Data(900, 0, 0, 12 << 16); // System.Single
        floatSample.Pointer(216, 940);
        floatSample.Pointer(940, 956);
        floatSample.Data(956, 16); // Hp at offset 0x10
        byte[] floatCode = Assemble(BinarySample.Base + 4096, a =>
        {
            var skip = a.CreateLabel();
            a.xorps(xmm0, xmm0);
            a.ucomiss(xmm0, __dword_ptr[rcx + 0x10]);
            a.jb(skip);
            a.call(BinarySample.Base + 4352);
            a.Label(ref skip);
            a.ret();
        });
        floatCode.CopyTo(floatSample.Image, 512);
        floatSample.Image[768] = 0xc3;
        var nativeHpLeZero = floatSample.Root();

        using var hpMatchPe = Compile("class Sample { float Hp; void Die() {} public void Check() { if (Hp <= 0f) Die(); } }", image: "Sample");
        using var hpFlipPe = Compile("class Sample { float Hp; void Die() {} public void Check() { if (Hp >= 0f) Die(); } }", image: "Sample");
        var (hmCand, hmCil) = ReadMethod(hpMatchPe, "Check");
        var (hfCand, hfCil) = ReadMethod(hpFlipPe, "Check");

        Assert.Empty(CompareDirectionParity.Compare(nativeHpLeZero, hmCand, hmCil, BinarySample.Base));
        Assert.Equal("COMPARE_DIRECTION_MISMATCH", Assert.Single(CompareDirectionParity.Compare(nativeHpLeZero, hfCand, hfCil, BinarySample.Base)).Code);

        // Case 2: Native int field >= 3 (cmp dword ptr [rcx+0x10], 3; jl skip; call Trigger; ret)
        var intSample = new BinarySample();
        intSample.Set(19, 0, intSample.Name("Sample"));
        intSample.Set(19, 28, 1);
        intSample.Tables[19][64] = 2;
        intSample.Tables[19][68] = 1;
        intSample.Set(5, 0, intSample.Name("Check"));
        intSample.Set(5, 24, 0x86);
        intSample.Data(272, 1 << 16);
        intSample.Tables[5].AddRange(intSample.Tables[5].ToArray());
        intSample.Set(5, 32, intSample.Name("Trigger"));
        intSample.Set(5, 52, 0x06000002);
        intSample.Set(5, 56, 0x86);
        intSample.Tables[11].AddRange(BinarySample.Words(intSample.Name("Count"), 3, 0x04000001));
        intSample.Word(48, 2);
        intSample.Pointer(56, 1600);
        intSample.Word(1600, BinarySample.Base + 4096);
        intSample.Word(1608, BinarySample.Base + 4352);
        intSample.Word(176, 4);
        intSample.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index())
            intSample.Pointer(800 + 8 * n, offset);
        intSample.Data(900, 0, 0, 8 << 16); // System.Int32
        intSample.Pointer(216, 940);
        intSample.Pointer(940, 956);
        intSample.Data(956, 16); // Count at offset 0x10
        byte[] intCode = Assemble(BinarySample.Base + 4096, a =>
        {
            var skip = a.CreateLabel();
            a.cmp(__dword_ptr[rcx + 0x10], 3);
            a.jl(skip);
            a.call(BinarySample.Base + 4352);
            a.Label(ref skip);
            a.ret();
        });
        intCode.CopyTo(intSample.Image, 512);
        intSample.Image[768] = 0xc3;
        var nativeCountGe3 = intSample.Root();

        using var cntMatchPe = Compile("class Sample { int Count; void Trigger() {} public void Check() { if (Count >= 3) Trigger(); } }", image: "Sample");
        using var cntEquivPe = Compile("class Sample { int Count; void Trigger() {} public void Check() { if (Count > 2) Trigger(); } }", image: "Sample");
        using var cntFlipPe = Compile("class Sample { int Count; void Trigger() {} public void Check() { if (Count <= 3) Trigger(); } }", image: "Sample");
        var (cmCand, cmCil) = ReadMethod(cntMatchPe, "Check");
        var (ceCand, ceCil) = ReadMethod(cntEquivPe, "Check");
        var (cfCand, cfCil) = ReadMethod(cntFlipPe, "Check");

        Assert.Empty(CompareDirectionParity.Compare(nativeCountGe3, cmCand, cmCil, BinarySample.Base));
        Assert.Empty(CompareDirectionParity.Compare(nativeCountGe3, ceCand, ceCil, BinarySample.Base));
        Assert.Equal("COMPARE_DIRECTION_MISMATCH", Assert.Single(CompareDirectionParity.Compare(nativeCountGe3, cfCand, cfCil, BinarySample.Base)).Code);

        // Case 3: Native branchless float return (ucomiss xmm1, [rip+0.5f]; seta al; ret) vs CIL (return x < 0.5f;)
        var retSample = new BinarySample();
        retSample.Set(19, 0, retSample.Name("Sample"));
        retSample.Set(19, 28, 1);
        retSample.Tables[19][64] = 1;
        retSample.Set(5, 0, retSample.Name("Check"));
        retSample.Set(5, 8, 3); // returns System.Boolean
        retSample.Set(5, 24, 0x86);
        retSample.Set(5, 12, 0);
        retSample.Tables[5][^2] = 1; // 1 parameter (x: Single)
        retSample.Tables[10].AddRange(BinarySample.Words(retSample.Name("x"), 0x08000001, 4));
        retSample.Word(48, 1);
        retSample.Pointer(56, 1600);
        retSample.Word(1600, BinarySample.Base + 4096);
        retSample.Word(176, 5);
        retSample.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900, 920 }.Index())
            retSample.Pointer(800 + 8 * n, offset);
        retSample.Data(900, 0, 0, 2 << 16);  // type 3: System.Boolean
        retSample.Data(920, 0, 0, 12 << 16); // type 4: System.Single
        // Place 0.5f in .rdata at file offset 1024 + 500 (VA = Base + 0x2000 + 500)
        BinaryPrimitives.WriteSingleLittleEndian(retSample.Image.AsSpan(1024 + 500, 4), 0.5f);
        byte[] retCode = Assemble(BinarySample.Base + 4096, a =>
        {
            a.AddInstruction(Instruction.Create(Code.Ucomiss_xmm_xmmm32, Register.XMM1, new MemoryOperand(Register.RIP, (long)(BinarySample.Base + 8192 + 500))));
            a.seta(al);
            a.ret();
        });
        retCode.CopyTo(retSample.Image, 512);
        var nativeRetGt = retSample.Root();

        using var retMatchPe = Compile("class Sample { public bool Check(float x) => x > 0.5f; }", image: "Sample");
        using var retFlipPe = Compile("class Sample { public bool Check(float x) => x < 0.5f; }", image: "Sample");
        var (rmCand, rmCil) = ReadMethod(retMatchPe, "Check");
        var (rfCand, rfCil) = ReadMethod(retFlipPe, "Check");

        Assert.Empty(CompareDirectionParity.Compare(nativeRetGt, rmCand, rmCil, BinarySample.Base));
        Assert.Equal("COMPARE_DIRECTION_MISMATCH", Assert.Single(CompareDirectionParity.Compare(nativeRetGt, rfCand, rfCil, BinarySample.Base)).Code);
    }

    [Fact]
    public void ExtractNativeSetccMemoryStoreAndClangDoubleXorpsSignMasks()
    {
        // Case 1: Native `ucomiss xmm1, [0.5f]; seta byte ptr [rcx+0x10]; ret` (direct memory setcc bool field write)
        var memSetSample = new BinarySample();
        memSetSample.Set(19, 0, memSetSample.Name("Sample"));
        memSetSample.Set(19, 28, 1);
        memSetSample.Tables[19][64] = 1;
        memSetSample.Tables[19][68] = 1;
        memSetSample.Set(5, 0, memSetSample.Name("Store"));
        memSetSample.Set(5, 24, 0x86);
        memSetSample.Data(272, 1 << 16); // void
        memSetSample.Set(5, 12, 0);
        memSetSample.Tables[5][^2] = 1;
        memSetSample.Tables[10].AddRange(BinarySample.Words(memSetSample.Name("x"), 0x08000001, 4));
        memSetSample.Tables[11].AddRange(BinarySample.Words(memSetSample.Name("Ready"), 3, 0x04000001));
        memSetSample.Word(48, 1);
        memSetSample.Pointer(56, 1600);
        memSetSample.Word(1600, BinarySample.Base + 4096);
        memSetSample.Word(176, 5);
        memSetSample.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900, 920 }.Index())
            memSetSample.Pointer(800 + 8 * n, offset);
        memSetSample.Data(900, 0, 0, 2 << 16);  // type 3: System.Boolean
        memSetSample.Data(920, 0, 0, 12 << 16); // type 4: System.Single
        memSetSample.Pointer(216, 940);
        memSetSample.Pointer(940, 956);
        memSetSample.Data(956, 16); // Ready at offset 0x10
        BinaryPrimitives.WriteSingleLittleEndian(memSetSample.Image.AsSpan(1024 + 500, 4), 0.5f);
        byte[] memSetCode = Assemble(BinarySample.Base + 4096, a =>
        {
            a.AddInstruction(Instruction.Create(Code.Ucomiss_xmm_xmmm32, Register.XMM1, new MemoryOperand(Register.RIP, (long)(BinarySample.Base + 8192 + 500))));
            a.seta(__byte_ptr[rcx + 0x10]);
            a.ret();
        });
        memSetCode.CopyTo(memSetSample.Image, 512);
        var nativeMemSet = memSetSample.Root();

        using var storeMatchPe = Compile("class Sample { bool Ready; public void Store(float x) { Ready = x > 0.5f; } }", image: "Sample");
        using var storeFlipPe = Compile("class Sample { bool Ready; public void Store(float x) { Ready = x < 0.5f; } }", image: "Sample");
        using var storeBranchedFlipPe = Compile("class Sample { bool Ready; public void Store(float x) { if (x < 0.5f) Ready = true; else Ready = false; } }", image: "Sample");
        var (smCand, smCil) = ReadMethod(storeMatchPe, "Store");
        var (sfCand, sfCil) = ReadMethod(storeFlipPe, "Store");
        var (sbfCand, sbfCil) = ReadMethod(storeBranchedFlipPe, "Store");

        Assert.Empty(CompareDirectionParity.Compare(nativeMemSet, smCand, smCil, BinarySample.Base));
        Assert.Equal("COMPARE_DIRECTION_MISMATCH", Assert.Single(CompareDirectionParity.Compare(nativeMemSet, sfCand, sfCil, BinarySample.Base)).Code);
        Assert.Equal("COMPARE_DIRECTION_MISMATCH", Assert.Single(CompareDirectionParity.Compare(nativeMemSet, sbfCand, sbfCil, BinarySample.Base)).Code);

        // Case 2: Clang-style 3-byte `xorps` with 64-bit sign mask `[0x8000000000000000UL]` negating a `double`
        //   xorps xmm1, xmmword ptr [rip+sign64]
        //   ucomisd xmm1, qword ptr [rip+0.5d]
        //   seta al
        //   ret
        static MethodContract BuildXorpsDoubleMethod(ulong maskLow64)
        {
            var s = new BinarySample();
            s.Set(19, 0, s.Name("Sample"));
            s.Set(19, 28, 1);
            s.Tables[19][64] = 1;
            s.Set(5, 0, s.Name("Check"));
            s.Set(5, 8, 3); // returns System.Boolean
            s.Set(5, 24, 0x86);
            s.Set(5, 12, 0);
            s.Tables[5][^2] = 1;
            s.Tables[10].AddRange(BinarySample.Words(s.Name("x"), 0x08000001, 4));
            s.Word(48, 1);
            s.Pointer(56, 1600);
            s.Word(1600, BinarySample.Base + 4096);
            s.Word(176, 5);
            s.Pointer(184, 800);
            foreach (var (n, offset) in new[] { 264, 368, 384, 900, 920 }.Index())
                s.Pointer(800 + 8 * n, offset);
            s.Data(900, 0, 0, 2 << 16);  // type 3: System.Boolean
            s.Data(920, 0, 0, 13 << 16); // type 4: System.Double
            // Mask at .rdata + 512 (16-byte aligned), 0.5d at .rdata + 528
            BinaryPrimitives.WriteUInt64LittleEndian(s.Image.AsSpan(1024 + 512, 8), maskLow64);
            BinaryPrimitives.WriteUInt64LittleEndian(s.Image.AsSpan(1024 + 520, 8), 0);
            BinaryPrimitives.WriteDoubleLittleEndian(s.Image.AsSpan(1024 + 528, 8), 0.5d);
            byte[] code = Assemble(BinarySample.Base + 4096, a =>
            {
                a.AddInstruction(Instruction.Create(Code.Xorps_xmm_xmmm128, Register.XMM1, new MemoryOperand(Register.RIP, (long)(BinarySample.Base + 8192 + 512))));
                a.AddInstruction(Instruction.Create(Code.Ucomisd_xmm_xmmm64, Register.XMM1, new MemoryOperand(Register.RIP, (long)(BinarySample.Base + 8192 + 528))));
                a.seta(al);
                a.ret();
            });
            code.CopyTo(s.Image, 512);
            return s.Root();
        }

        var nativeClangNegDouble = BuildXorpsDoubleMethod(0x8000000000000000UL);
        using var dblEquivPe = Compile("class Sample { public bool Check(double x) => x < -0.5d; }", image: "Sample");
        using var dblFlipPe = Compile("class Sample { public bool Check(double x) => -x < 0.5d; }", image: "Sample");
        var (deCand, deCil) = ReadMethod(dblEquivPe, "Check");
        var (dfCand, dfCil) = ReadMethod(dblFlipPe, "Check");

        Assert.Empty(CompareDirectionParity.Compare(nativeClangNegDouble, deCand, deCil, BinarySample.Base));
        Assert.Equal("COMPARE_DIRECTION_MISMATCH", Assert.Single(CompareDirectionParity.Compare(nativeClangNegDouble, dfCand, dfCil, BinarySample.Base)).Code);

        // Case 3: Non-sign XOR mask (`0x0000000000000001UL`) is blocked and never treated as un-negated.
        var nativeNonSignXor = BuildXorpsDoubleMethod(0x0000000000000001UL);
        Assert.Empty(nativeNonSignXor.NumericCompares);
        Assert.Empty(CompareDirectionParity.Compare(nativeNonSignXor, dfCand, dfCil, BinarySample.Base));
    }
}

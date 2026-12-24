using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace Cpp2Cs.Tests;

public class ArithmeticOpTests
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

    static MethodContract ReadContract(PEReader pe, string name)
    {
        var reader = pe.GetMetadataReader();
        var handle = reader.MethodDefinitions.Single(h => reader.StringComparer.Equals(reader.GetMethodDefinition(h).Name, name));
        var def = reader.GetMethodDefinition(handle);
        var decoded = CilBody.Read(pe.GetMethodBody(def.RelativeVirtualAddress), reader);
        return CilContract.Read(pe, handle, decoded: decoded);
    }

    static byte[] Assemble(ulong baseAddress, Action<Assembler> emit)
    {
        var asm = new Assembler(64);
        emit(asm);
        using var ms = new MemoryStream();
        asm.Assemble(new StreamCodeWriter(ms), baseAddress);
        return ms.ToArray();
    }

    [Fact]
    public void ExcludeMaterializedConstantsButKeepArithmeticAfterOverwrite()
    {
        var sample = new BinarySample();
        Assemble(BinarySample.Base + 4096, a =>
        {
            a.xor(edx, edx);
            a.lea(r8d, __[rdx + 7]);
            a.add(edx, 5);
            a.xor(eax, eax);
            a.mov(eax, ecx);
            a.sub(eax, 9);
            a.ret();
        }).CopyTo(sample.Image, 512);
        var op = Assert.Single(sample.Root().ArithmeticOps);
        Assert.Equal(("sub", 9L), (op.Operator, op.IntConstant));
    }

    [CatalogTheory]
    [InlineData("ARITHMETIC_OP_MISMATCH")]
    public void DetectArithmeticOperatorFlipsAndAllowAlgebraicEquivalences(string code)
    {
        const string source = """
            class Calc
            {
                public float Speed;
                public float Offset;

                // Float + vs -
                public float Add15(float x) => x + 1.5f;
                public float Sub15(float x) => x - 1.5f;
                public float AddNeg15(float x) => x + (-1.5f);

                // Float * vs /
                public float Mul35(float x) => x * 3.5f;
                public float Div35(float x) => x / 3.5f;

                // Reciprocal float equivalence: x * 0.5f vs x / 2.0f
                public float MulHalf(float x) => x * 0.5f;
                public float DivTwo(float x) => x / 2.0f;

                // Int + vs -
                public int Add7(int count) => count + 7;
                public int Sub7(int count) => count - 7;
                public int AddNeg7(int count) => count + (-7);

                // Int strength reduction equivalence: x * 2 vs x + x vs x << 1
                public int MulTwo(int x) => x * 2;
                public int AddSelf(int x) => x + x;
                public int ShiftLeft(int x) => x << 1;

                // Field pair + vs -
                public float FieldAdd() => Speed + Offset;
                public float FieldSub() => Speed - Offset;

                // Algebraic sign/divisor equivalences (true negatives)
                public float SubGroupA(float a, float b) => a - (b + 2.5f);
                public float SubGroupB(float a, float b) => (a - b) - 2.5f;
                public float DivGroupA(float a, float b) => a / (b * 2.5f);
                public float DivGroupB(float a, float b) => (a / b) / 2.5f;
                public float ConstLeftSub(float x) => 2.5f - x;
                public float NegAdd(float x) => (-x) + 2.5f;

                // Repeated ambiguous constants on untracked expressions (true negative)
                public float RepeatedA(float a, float b) => (System.Math.Abs(a) + 1.5f) * (System.Math.Abs(b) + 1.5f);
                public float RepeatedB(float a, float b) => (System.Math.Abs(a) - 1.5f) * (System.Math.Abs(b) - 1.5f);
            }
            """;

        using var pe = Compile(source, OptimizationLevel.Release);

        void AssertMismatch(string origName, string candName)
        {
            var o = ReadContract(pe, origName);
            var c = ReadContract(pe, candName);
            Assert.Equal(code, Assert.Single(ArithmeticOpParity.Compare(o, c, 0)).Code);
        }

        void AssertClean(string origName, string candName)
        {
            var o = ReadContract(pe, origName);
            var c = ReadContract(pe, candName);
            Assert.Empty(ArithmeticOpParity.Compare(o, c, 0));
        }

        // True positives
        AssertMismatch("Add15", "Sub15");
        AssertMismatch("Mul35", "Div35");
        AssertMismatch("Add7", "Sub7");
        AssertMismatch("FieldAdd", "FieldSub");

        // True negatives
        AssertClean("Add15", "Add15");
        AssertClean("Sub15", "AddNeg15");
        AssertClean("Sub7", "AddNeg7");
        AssertClean("MulHalf", "DivTwo");
        AssertClean("MulTwo", "AddSelf");
        AssertClean("MulTwo", "ShiftLeft");
        AssertClean("SubGroupA", "SubGroupB");
        AssertClean("DivGroupA", "DivGroupB");
        AssertClean("ConstLeftSub", "NegAdd");
        AssertClean("RepeatedA", "RepeatedB");
    }

    [Fact]
    public void ExtractNativeX64FloatAndIntArithmeticAgainstCompiledCil()
    {
        // Case 1: Native float addss xmm0, [1.5f] (and mulss xmm0, [3.5f])
        static MethodContract BuildNativeFloatMethod(float constant, bool isMul, bool isSubOrDiv)
        {
            var s = new BinarySample();
            s.Set(19, 0, s.Name("Sample"));
            s.Set(19, 28, 1);
            s.Tables[19][64] = 1;
            s.Set(5, 0, s.Name("Compute"));
            s.Set(5, 8, 3);  // returns System.Single
            s.Set(5, 24, 0x86);
            s.Set(5, 12, 0);
            s.Tables[5][^2] = 1; // 1 param: float x
            s.Tables[10].AddRange(BinarySample.Words(s.Name("x"), 0x08000001, 3));
            s.Word(48, 1);
            s.Pointer(56, 1600);
            s.Word(1600, BinarySample.Base + 4096);
            s.Word(176, 4);
            s.Pointer(184, 800);
            foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index())
                s.Pointer(800 + 8 * n, offset);
            s.Data(900, 0, 0, 12 << 16); // type 3: System.Single
            BinaryPrimitives.WriteSingleLittleEndian(s.Image.AsSpan(1024 + 500, 4), constant);
            byte[] code = Assemble(BinarySample.Base + 4096, a =>
            {
                a.movaps(xmm0, xmm1);
                var lit = new MemoryOperand(Register.RIP, (long)(BinarySample.Base + 8192 + 500));
                var opCode = (isMul, isSubOrDiv) switch
                {
                    (true, true) => Code.Divss_xmm_xmmm32,
                    (true, false) => Code.Mulss_xmm_xmmm32,
                    (false, true) => Code.Subss_xmm_xmmm32,
                    (false, false) => Code.Addss_xmm_xmmm32,
                };
                a.AddInstruction(Instruction.Create(opCode, Register.XMM0, lit));
                a.ret();
            });
            code.CopyTo(s.Image, 512);
            return s.Root();
        }

        var nativeAdd15 = BuildNativeFloatMethod(1.5f, isMul: false, isSubOrDiv: false);
        var nativeMul35 = BuildNativeFloatMethod(3.5f, isMul: true, isSubOrDiv: false);
        var nativeMulHalf = BuildNativeFloatMethod(0.5f, isMul: true, isSubOrDiv: false);

        using var addPe = Compile("class Sample { public float Compute(float x) => x + 1.5f; }", image: "Sample");
        using var subPe = Compile("class Sample { public float Compute(float x) => x - 1.5f; }", image: "Sample");
        using var mulPe = Compile("class Sample { public float Compute(float x) => x * 3.5f; }", image: "Sample");
        using var divPe = Compile("class Sample { public float Compute(float x) => x / 3.5f; }", image: "Sample");
        using var divTwoPe = Compile("class Sample { public float Compute(float x) => x / 2.0f; }", image: "Sample");

        Assert.Empty(ArithmeticOpParity.Compare(nativeAdd15, ReadContract(addPe, "Compute"), BinarySample.Base));
        Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(ArithmeticOpParity.Compare(nativeAdd15, ReadContract(subPe, "Compute"), BinarySample.Base)).Code);

        Assert.Empty(ArithmeticOpParity.Compare(nativeMul35, ReadContract(mulPe, "Compute"), BinarySample.Base));
        Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(ArithmeticOpParity.Compare(nativeMul35, ReadContract(divPe, "Compute"), BinarySample.Base)).Code);

        // Reciprocal: native `mulss 0.5f` vs CIL `div 2.0f` -> 0 findings!
        Assert.Empty(ArithmeticOpParity.Compare(nativeMulHalf, ReadContract(divTwoPe, "Compute"), BinarySample.Base));

        // Case 2: Native integer `lea eax, [rdx - 7]; ret` (count - 7) vs `count + 7` and `count - 7`
        var intSample = new BinarySample();
        intSample.Set(19, 0, intSample.Name("Sample"));
        intSample.Set(19, 28, 1);
        intSample.Tables[19][64] = 1;
        intSample.Set(5, 0, intSample.Name("Step"));
        intSample.Set(5, 8, 3);  // returns System.Int32
        intSample.Set(5, 24, 0x86);
        intSample.Set(5, 12, 0);
        intSample.Tables[5][^2] = 1; // 1 param: int count (in edx)
        intSample.Tables[10].AddRange(BinarySample.Words(intSample.Name("count"), 0x08000001, 3));
        intSample.Word(48, 1);
        intSample.Pointer(56, 1600);
        intSample.Word(1600, BinarySample.Base + 4096);
        intSample.Word(176, 4);
        intSample.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index())
            intSample.Pointer(800 + 8 * n, offset);
        intSample.Data(900, 0, 0, 8 << 16); // type 3: System.Int32
        byte[] intCode = Assemble(BinarySample.Base + 4096, a =>
        {
            a.lea(eax, __[rdx - 7]);
            a.ret();
        });
        intCode.CopyTo(intSample.Image, 512);
        var nativeLeaSub7 = intSample.Root();

        using var intSub7Pe = Compile("class Sample { public int Step(int count) => count - 7; }", image: "Sample");
        using var intAdd7Pe = Compile("class Sample { public int Step(int count) => count + 7; }", image: "Sample");

        Assert.Empty(ArithmeticOpParity.Compare(nativeLeaSub7, ReadContract(intSub7Pe, "Step"), BinarySample.Base));
        Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(ArithmeticOpParity.Compare(nativeLeaSub7, ReadContract(intAdd7Pe, "Step"), BinarySample.Base)).Code);
    }

    [Fact]
    public void ExcludeCmovSignedDivisionBiasAndDetectNativeMemoryFieldIntOps()
    {
        // Case 1: Signed division-by-8 bias (`lea eax, [edx+7]; test edx, edx; cmovs edx, eax; sar edx, 3`)
        // and the alternate `cmovns eax, edx; sar eax, 3` ordering must NOT collide with `count - 7`.
        static MethodContract BuildDiv8BiasMethod(bool useCmovnsDest)
        {
            var s = new BinarySample();
            s.Set(19, 0, s.Name("Sample"));
            s.Set(19, 28, 1);
            s.Tables[19][64] = 1;
            s.Set(5, 0, s.Name("Compute"));
            s.Set(5, 8, 3); // System.Int32
            s.Set(5, 24, 0x86);
            s.Set(5, 12, 0);
            s.Tables[5][^2] = 1;
            s.Tables[10].AddRange(BinarySample.Words(s.Name("count"), 0x08000001, 3));
            s.Word(48, 1);
            s.Pointer(56, 1600);
            s.Word(1600, BinarySample.Base + 4096);
            s.Word(176, 4);
            s.Pointer(184, 800);
            foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index())
                s.Pointer(800 + 8 * n, offset);
            s.Data(900, 0, 0, 8 << 16); // System.Int32
            byte[] code = Assemble(BinarySample.Base + 4096, a =>
            {
                a.lea(eax, __[rdx + 7]);
                a.test(edx, edx);
                if (useCmovnsDest)
                {
                    a.cmovns(eax, edx);
                    a.sar(eax, 3);
                }
                else
                {
                    a.cmovs(edx, eax);
                    a.sar(edx, 3);
                    a.mov(eax, edx);
                }
                a.ret();
            });
            code.CopyTo(s.Image, 512);
            return s.Root();
        }

        var nativeBiasSrc = BuildDiv8BiasMethod(useCmovnsDest: false);
        var nativeBiasDst = BuildDiv8BiasMethod(useCmovnsDest: true);
        using var divAndSubPe = Compile("class Sample { public int Compute(int count) => (count / 8) + (count - 7 == 0 ? 1 : 0); }", image: "Sample");
        var candDivAndSub = ReadContract(divAndSubPe, "Compute");

        Assert.Empty(nativeBiasSrc.ArithmeticOps);
        Assert.Empty(nativeBiasDst.ArithmeticOps);
        Assert.Empty(ArithmeticOpParity.Compare(nativeBiasSrc, candDivAndSub, BinarySample.Base));
        Assert.Empty(ArithmeticOpParity.Compare(nativeBiasDst, candDivAndSub, BinarySample.Base));

        // Case 2: Native integer memory-field operands for Add, Imul, and Idiv (`A` at +0x10, `B` at +0x14).
        static MethodContract BuildTwoIntFieldMethod(Action<Assembler> emitBody)
        {
            var s = new BinarySample();
            s.Set(19, 0, s.Name("Sample"));
            s.Set(19, 28, 1);
            s.Tables[19][64] = 1;
            s.Tables[19][68] = 2;
            s.Set(5, 0, s.Name("Calc"));
            s.Set(5, 8, 3); // System.Int32
            s.Set(5, 24, 0x86);
            s.Tables[11].AddRange(BinarySample.Words(s.Name("A"), 3, 0x04000001));
            s.Tables[11].AddRange(BinarySample.Words(s.Name("B"), 3, 0x04000002));
            s.Word(48, 1);
            s.Pointer(56, 1600);
            s.Word(1600, BinarySample.Base + 4096);
            s.Word(176, 4);
            s.Pointer(184, 800);
            foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index())
                s.Pointer(800 + 8 * n, offset);
            s.Data(900, 0, 0, 8 << 16); // System.Int32
            s.Pointer(216, 940);
            s.Pointer(940, 956);
            s.Data(956, 16, 20); // A at +0x10, B at +0x14
            byte[] code = Assemble(BinarySample.Base + 4096, emitBody);
            code.CopyTo(s.Image, 512);
            return s.Root();
        }

        var nativeMemAdd = BuildTwoIntFieldMethod(a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.add(eax, __dword_ptr[rcx + 0x14]); a.ret(); });
        var nativeMemMul = BuildTwoIntFieldMethod(a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.imul(eax, __dword_ptr[rcx + 0x14]); a.ret(); });
        var nativeMemDiv = BuildTwoIntFieldMethod(a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.cdq(); a.idiv(__dword_ptr[rcx + 0x14]); a.ret(); });

        using var addPe = Compile("class Sample { int A; int B; public int Calc() => A + B; }", image: "Sample");
        using var subPe = Compile("class Sample { int A; int B; public int Calc() => A - B; }", image: "Sample");
        using var mulPe = Compile("class Sample { int A; int B; public int Calc() => A * B; }", image: "Sample");
        using var divPe = Compile("class Sample { int A; int B; public int Calc() => A / B; }", image: "Sample");

        Assert.Empty(ArithmeticOpParity.Compare(nativeMemAdd, ReadContract(addPe, "Calc"), BinarySample.Base));
        Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(ArithmeticOpParity.Compare(nativeMemAdd, ReadContract(subPe, "Calc"), BinarySample.Base)).Code);

        Assert.Empty(ArithmeticOpParity.Compare(nativeMemMul, ReadContract(mulPe, "Calc"), BinarySample.Base));
        Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(ArithmeticOpParity.Compare(nativeMemMul, ReadContract(divPe, "Calc"), BinarySample.Base)).Code);

        Assert.Empty(ArithmeticOpParity.Compare(nativeMemDiv, ReadContract(divPe, "Calc"), BinarySample.Base));
        Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(ArithmeticOpParity.Compare(nativeMemDiv, ReadContract(mulPe, "Calc"), BinarySample.Base)).Code);
    }
}

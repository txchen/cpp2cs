using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace Cpp2Cs.Tests;

public sealed class GenericSliceTests
{
    static void AssembleAt(byte[] image, uint rva, Action<Assembler> emit)
    {
        var asm = new Assembler(64);
        emit(asm);
        using var ms = new MemoryStream();
        asm.Assemble(new StreamCodeWriter(ms), BinarySample.Base + rva);
        ms.ToArray().CopyTo(image, 512 + (int)(rva - 0x1000));
    }

    static BinarySample BuildGenericSample(bool includeObjectSpec)
    {
        var s = new BinarySample();
        s.Generic(12, 88, false);
        s.Word(72, 0); // Generic MethodDef has no direct method pointer (shared via MethodSpec)
        // Assemble two distinct native implementations:
        //   0x1000 (value-type specialization): xor eax, eax; ret
        //   0x1040 (shared reference-type / <System.Object> specialization): mov eax, 7; ret
        AssembleAt(s.Image, 0x1000, a => { a.xor(eax, eax); a.ret(); });
        AssembleAt(s.Image, 0x1040, a => { a.mov(eax, 7); a.ret(); });

        // Put clean 3-entry genericInsts table at rdata+2000:
        //   inst 0: <System.Double> (rdata+264, value type)
        //   inst 1: <DoubleConstReturnSample> (rdata+368, reference type)
        //   inst 2: <System.Object> (rdata+384, canonical shared-generic type)
        s.Word(144, 3); // genericInstsCount = 3
        s.Pointer(152, 2000);
        s.Pointer(2000, 2032);
        s.Pointer(2008, 2056);
        s.Pointer(2016, 2080);

        s.Word(2032, 1); s.Pointer(2040, 2048); s.Pointer(2048, 264); // <System.Double>
        s.Word(2056, 1); s.Pointer(2064, 2072); s.Pointer(2072, 368); // <DoubleConstReturnSample>
        s.Word(2080, 1); s.Pointer(2088, 2096); s.Pointer(2096, 384); // <System.Object>

        // Generic method pointers table at rdata+1200 (count = 5):
        //   func 3 -> 0x1000 (value-type spec)
        //   func 4 -> 0x1040 (shared reference-type / Object spec)
        s.Word(1200 + 3 * 8, BinarySample.Base + 0x1000);
        s.Word(1200 + 4 * 8, BinarySample.Base + 0x1040);

        // MethodSpecs at rdata+2200 & GenericFunctions at rdata+2300:
        //   spec 0: (method 0, classInst 0=<System.Double>, methodInst 0=<System.Double>) -> func 3 (0x1000)
        //   spec 1: (method 0, classInst 1=<DoubleConstReturnSample>, methodInst 1=<DoubleConstReturnSample>) -> func 4 (0x1040)
        //   spec 2 (optional): (method 0, classInst 2=<System.Object>, methodInst 2=<System.Object>) -> func 4 (0x1040)
        int specCount = includeObjectSpec ? 3 : 2;
        s.Word(192, (ulong)specCount);
        s.Pointer(200, 2200);
        s.Data(2200, 0, 0, 0);
        s.Data(2212, 0, 1, 1);
        if (includeObjectSpec) s.Data(2224, 0, 2, 2);

        s.Word(160, (ulong)specCount);
        s.Pointer(168, 2300);
        s.Data(2300, 0, 3, 0);
        s.Data(2312, 1, 4, 1);
        if (includeObjectSpec) s.Data(2324, 2, 4, 2);

        return s;
    }

    static string SpecializedEvidence(BinarySample sample) => sample.Read((image, metadata) =>
    {
        var reg = Registrations.Find(image, metadata);
        var slicer = new Slice(image, metadata, reg, new(image, metadata, reg));
        var family = slicer.Extract(Small.Key, resolveGenericSpecialization: true, evidence: true);
        return ModelBody.Evidence(image.Base, Small.Key, family, slicer);
    });

    [Fact]
    public void SeedClosedFloatParameterInXmm0()
    {
        var sample = BuildGenericSample(false);
        sample.Set(10, 8, 3);
        sample.Data(2300, 0, -1, 0);
        sample.Data(2212, 0, 1, 0);
        sample.Data(272, 12 << 16);
        sample.Word(0, 0x40000000);
        Convert.FromHexString("F30F5905B80F0000C3").CopyTo(sample.Image, 576);
        Assert.Contains("arg0 mul 0x40000000 [4B]", SpecializedEvidence(sample));
    }

    [Fact]
    public void SeedClosedReferenceParameterAsReceiver()
    {
        var sample = BuildGenericSample(false);
        sample.Set(10, 8, 3);
        sample.Set(19, 68, 1);
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("amount"), 0, 0x04000001));
        sample.Pointer(280, 2464);
        sample.Data(2464, 16);
        Convert.FromHexString("F20F104110C3").CopyTo(sample.Image, 576);
        Assert.Contains("arg0.amount", SpecializedEvidence(sample));
    }

    [Fact]
    public void ResolveEnumComparisonFromClosedParameter()
    {
        var sample = BuildGenericSample(false);
        sample.Set(10, 8, 3);
        sample.Data(2300, 0, -1, 0);
        sample.Data(2212, 0, 0, 1);
        sample.Data(272, 8 << 16);
        sample.Pointer(2072, 2400);
        sample.Word(176, 7);
        sample.Pointer(1880, 2400);
        sample.Pointer(1888, 2416);
        sample.Data(2400, 1, 0, 0x110000);
        sample.Data(2416, 1, 0, 0x118056);
        sample.Tables[19].AddRange(BinarySample.Words(sample.Name("Mode"), 0, 5, -1, 2, 0, -1, 0x101,
            0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 3, 0x02000002));
        sample.Set(20, 12, 2);
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("Ready"), 6, 0x04000001));
        sample.Tables[7].AddRange(BinarySample.Words(0, 0, 0));
        sample.Tables[8].AddRange(BinarySample.Words(2));
        sample.Word(208, 2);
        sample.Pointer(216, 2448);
        sample.Pointer(2456, 2464);
        sample.Word(224, 2);
        sample.Pointer(232, 2480);
        sample.Pointer(2480, 304);
        sample.Pointer(2488, 2500);
        sample.Data(2500, 20);
        Convert.FromHexString("83F9027401C3C3").CopyTo(sample.Image, 576);
        string view = SpecializedEvidence(sample);
        Assert.Contains("if (arg0 == 2)", view);
        Assert.Contains("enum 2 = Mode.Ready", view);
    }

    [Fact]
    public void SlicePrefersSharedSystemObjectSpecializationOverValueAndOtherRefSpecs()
    {
        BuildGenericSample(includeObjectSpec: true).Files((pePath, metaPath) =>
        {
            using var peFile = new MappedFile(pePath);
            using var metaFile = new MappedFile(metaPath);
            var image = BinaryImages.Open(peFile);
            var metadata = new Metadata(metaFile);
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);

            // Direct MethodDef entry is 0 (generic method)
            Assert.Equal(0UL, reg.Entries[0]);

            // Default Extract (used by verify/lift) keeps "no native entry"
            var plain = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key));
            Assert.Equal(0UL, plain.Entry);
            Assert.Null(plain.Specialization);
            Assert.Contains(plain.Unknowns, u => u.Reason == "no native entry");

            // Slice with generic specialization resolution selects <System.Object> at 0x1040
            var resolved = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key, resolveGenericSpecialization: true));
            Assert.Equal(BinarySample.Base + 0x1040, resolved.Entry);
            Assert.NotNull(resolved.Specialization);
            Assert.Contains("<System.Object>", resolved.Specialization!.Signature);
            Assert.Equal(BinarySample.Base + 0x1040, resolved.Specialization.Entry);

            string rendered = Slice.Render(image, metadata, reg, runtime, Small.Key);
            Assert.Contains("specialization Sample.dll!DoubleConstReturnSample<System.Object>::Read<System.Object>(System.Object[])->System.Object at 0x00001040", rendered);
            Assert.Contains("block 0x00001040:", rendered);

            // CLI `cpp2cs slice --method KEY` emits the resolved specialization
            string outDir = Path.Combine(Path.GetDirectoryName(pePath)!, "slices");
            Assert.Equal(0, Program.Main(["slice", "--binary", pePath, "--metadata", metaPath, "--method", Small.Key, "--out", outDir]));
            string written = File.ReadAllText(Path.Combine(outDir, "Sample.dll", "0x06000001.txt"));
            Assert.Contains("specialization Sample.dll!DoubleConstReturnSample<System.Object>::Read<System.Object>(System.Object[])->System.Object at 0x00001040", written);
            Assert.Equal(0, Program.Main(["slice", "--binary", pePath, "--metadata", metaPath, "--method", Small.Key, "--context", "--out", outDir]));
            string context = File.ReadAllText(Path.Combine(outDir, "Sample.dll", "0x06000001.txt"));
            Assert.Contains("static object DoubleConstReturnSample<System.Object>.Read<System.Object>(object[]", context);
            Assert.DoesNotContain("pseudo-C", context);
            return 0;
        });
    }

    [Fact]
    public void SliceFallsBackToReferenceTypeSpecializationBeforeValueType()
    {
        BuildGenericSample(includeObjectSpec: false).Read((image, metadata) =>
        {
            var reg = Registrations.Find(image, metadata);
            var runtime = new RuntimeTypes(image, metadata, reg);

            var resolved = Assert.Single(Slice.Extract(image, metadata, reg, runtime, Small.Key, resolveGenericSpecialization: true));
            Assert.Equal(BinarySample.Base + 0x1040, resolved.Entry);
            Assert.NotNull(resolved.Specialization);
            Assert.Contains("<DoubleConstReturnSample>", resolved.Specialization!.Signature);
            return 0;
        });
    }
}

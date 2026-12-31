using System.Text.Json;
using Xunit;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public class DynamicTests
{
    const uint Ret = 0xd65f03c0;

    static JsonElement Row(JsonElement report) => report.GetProperty("methods")[0];

    [Fact]
    public void MissingLibraryDoesNotBlockClassification()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        sample.Code("89C8C3");
        string[] options = ["--unicorn", "missing-unicorn-library", "--method", Small.Key, "--assembly", "Sample.dll"];
        var prior = Console.Error;
        using var error = new StringWriter();
        try
        {
            Console.SetError(error);
            sample.Run(1, options);
            Assert.Contains("Install Unicorn 2", error.ToString());
        }
        finally { Console.SetError(prior); }
        var report = sample.Run(0, [.. options, "--classify-only", "--require-coverage"]);
        Assert.Equal(1, report.GetProperty("eligible").GetInt32());
        Assert.Equal(0, report.GetProperty("tested").GetInt32());
        Assert.Equal("eligible", Row(report).GetProperty("status").GetString());
        sample.Run(1, "--classify-only", "--max-instructions", "0");
        sample.Run(1, "--classify-only", "--float-epsilon", "NaN");
        sample.Run(1, "--classify-only", "--method", "Sample.dll!0x06000002");
    }

    [Fact]
    public void RejectUnprovenBodiesAndLayouts()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        void Skip(string reason)
        {
            var result = sample.Run(2, "--classify-only", "--require-coverage");
            Assert.Equal(1, result.GetProperty("skippedByReason").GetProperty(reason).GetInt32());
        }
        sample.Code("E800000000C3");
        Skip("external_call");
        sample.Code("0F05C3");
        Skip("unsupported_instruction");
        sample.Code("8B0500000000C3");
        Skip("global_access");
        sample.Code("89C8C3");
        sample.Native.Tables[5][24] = 0x86;
        Skip("unsupported_class");
        sample.Native.Tables[5][24] = 0x96;
        sample.Native.Image[1024 + 274] = 14;
        Skip("missing_candidate");
        sample.Native.Image[1024 + 274] = 8;
        sample.Native.Word(72, 0);
        Skip("missing_entry");
    }

    [Fact]
    public void StubAndWrongSignatureDoNotRun()
    {
        using var stub = new DynamicSample(8, "int", "=> throw new System.NotImplementedException();");
        stub.Code("89C8C3");
        Assert.Equal("skipped:managed_stub", Row(stub.Run(0, "--classify-only")).GetProperty("status").GetString());
        using var wrong = new DynamicSample(9, "int", "=> x;");
        wrong.Code("89C8C3");
        Assert.Equal("skipped:missing_candidate", Row(wrong.Run(0, "--classify-only")).GetProperty("status").GetString());
    }

    [Fact]
    public void DecodeBranchTargetsAndRejectNonLeafArmCode()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        foreach (var (op, reason) in new (uint, string)[]
        {
            (0x94000001, "external_call"), (0xd63f0000, "external_call"), (0xd4000001, "unsupported_instruction"),
            (0x90000000, "global_access"), (0x58000000, "global_access"), (0x14000100, "incomplete_extent"),
            (0xffffffff, "unsupported_instruction")
        })
        {
            sample.Arm(false, op, Ret);
            Assert.Equal("skipped:" + reason, Row(sample.Run(0, "--classify-only")).GetProperty("status").GetString());
        }
        sample.Arm(true, 0x34000040, 0x11000400, Ret);
        sample.Native.Files((path, _) =>
        {
            using var file = new MappedFile(path);
            Assert.Throws<InvalidDataException>(() => BinaryImages.OpenAmd64(file));
            return 0;
        });
        Assert.Equal(1, sample.Run(0, "--classify-only").GetProperty("eligible").GetInt32());
        BinarySample.Put(sample.Native.Image, 36, 8);
        sample.Run(1, "--classify-only");
    }

    [UnicornFact]
    public void CompareScalarsOnBothAbis()
    {
        foreach (var (code, type) in new[] { (2, "bool"), (4, "sbyte"), (5, "byte"), (6, "short"),
            (7, "ushort"), (8, "int"), (9, "uint"), (10, "long"), (11, "ulong"), (12, "float"), (13, "double"), (17, "Choice") })
        {
            using var sample = new DynamicSample(code, type, "=> x;", code == 17 ? "public enum Choice { A, B }" : "");
            bool floating = code is 12 or 13;
            sample.Code(floating ? "C3" : "4889C84801D0C3");
            AssertPassed(sample.Run(0, "--require-coverage"));
            foreach (bool mach in new[] { false, true })
            {
                sample.Arm(mach, floating ? 0xd503201f : 0x8b010000, Ret);
                AssertPassed(sample.Run(0, "--require-coverage"));
            }
        }
    }

    static void AssertPassed(JsonElement report)
    {
        Assert.Equal(1, report.GetProperty("passed").GetInt32());
        Assert.Equal(100, Row(report).GetProperty("cases").GetInt32());
    }

    [UnicornFact]
    public void PassAndReturnVectorLanes()
    {
        foreach (bool three in new[] { false, true })
        {
            string type = three ? "Vector3" : "Vector2";
            string declaration = $"public struct {type} {{ public float X, Y{(three ? ", Z" : "")}; }}";
            using var sample = new DynamicSample(17, type, "{ float t = x.X; x.X = x.Y; x.Y = t; return x; }", declaration);
            sample.Code(three ? "488B0248C1C0204889018B42084401C08941084889C8C3" : "4889C848C1C0204801D0C3");
            AssertPassed(sample.Run(0, "--in", "--require-coverage"));
            foreach (bool mach in new[] { false, true })
            {
                sample.Arm(mach, 0x1e204003, 0x1e204020, 0x1e204061, Ret);
                AssertPassed(sample.Run(0, "--require-coverage"));
            }
        }
    }

    [UnicornFact]
    public void DetectSignednessAndRepeatCounterexample()
    {
        using var sample = new DynamicSample(8, "int", "=> x >> 1;");
        sample.Code("89C8D1E8C3");
        string[] args = ["--seed", "93", "--method", Small.Key];
        var result = sample.Run(2, args);
        Assert.Equal(1, result.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(1, result.GetProperty("mismatched").GetInt32());
        var example = Row(result).GetProperty("counterexample");
        Assert.Equal(Small.Key, example.GetProperty("methodKey").GetString());
        Assert.Contains("Read(System.Int32)", example.GetProperty("signature").GetString());
        Assert.Equal(4096, example.GetProperty("rva").GetInt32());
        Assert.Equal(2, example.GetProperty("caseIndex").GetInt32());
        Assert.Equal("FFFFFFFF", example.GetProperty("inputs")[0].GetString());
        Assert.Equal("FFFFFF7F", example.GetProperty("nativeOutput").GetString());
        Assert.Equal("FFFFFFFF", example.GetProperty("managedOutput").GetString());
        Assert.Equal(result.GetRawText(), sample.Run(2, args).GetRawText());
    }

    [UnicornFact]
    public void ReduceSeededFailureWithoutChangingTheWitnessOutputs()
    {
        using var sample = new DynamicSample(9, "uint", "=> x is > 10 and < 2147483647 ? 0u : x;");
        sample.Code("89C8C3");
        var report = sample.Run(2, "--seed", "47");
        var example = Row(report).GetProperty("counterexample");
        Assert.True(example.GetProperty("caseIndex").GetInt32() >= 9);
        string reduced = example.GetProperty("inputs")[0].GetString()!;
        Assert.Equal(reduced, example.GetProperty("nativeOutput").GetString());
        Assert.Equal("00000000", example.GetProperty("managedOutput").GetString());
        Assert.Equal(11u, BitConverter.ToUInt32(Convert.FromHexString(reduced)));
        Assert.Equal(report.GetRawText(), sample.Run(2, "--seed", "47").GetRawText());
    }

    [UnicornFact]
    public void LoopOffByOneAndPrecisionAreObservable()
    {
        using var loop = new DynamicSample(8, "int", "{ int r = 0; for (int i = 0; i <= (x & 7); i++) r++; return r; }");
        loop.Code("83E10731C039C87D04FFC0EBF8C3");
        Assert.Equal(0, Row(loop.Run(2, "--in")).GetProperty("counterexample").GetProperty("caseIndex").GetInt32());
        using var precision = new DynamicSample(12, "float", "=> 1.0000001f;");
        precision.Code("B80000803F660F6EC0C3");
        Assert.Equal(1, precision.Run(2).GetProperty("mismatched").GetInt32());
        AssertPassed(precision.Run(0, "--float-ulp", "1"));
        AssertPassed(precision.Run(0, "--float-epsilon", "0.000001"));
    }

    [UnicornFact]
    public void RestoreStackAndRegistersAndReportManagedExceptions()
    {
        using var sample = new DynamicSample(8, "int", "=> 1;");
        sample.Code("03442408FF442408FFC0C3");
        AssertPassed(sample.Run(0, "--require-coverage"));
        using var failure = new DynamicSample(8, "int", "=> 1 / x;");
        failure.Code("89C8C3");
        var result = failure.Run(2);
        Assert.Equal("failed", Row(result).GetProperty("status").GetString());
        Assert.Equal(1, Row(result).GetProperty("cases").GetInt32());
    }

    [UnicornFact]
    public void CompareFloatingArithmetic()
    {
        using var sample = new DynamicSample(13, "double", "=> x + x;");
        sample.Code("F20F58C0C3");
        AssertPassed(sample.Run(0, "--require-coverage"));
        sample.Arm(true, 0x1e602800, Ret);
        AssertPassed(sample.Run(0, "--require-coverage"));
    }

    [UnicornFact]
    public void StopAtBudgetAndRejectUnmappedReads()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        void Failure(string expected)
        {
            var report = sample.Run(2, "--max-instructions", "8");
            Assert.Equal(1, report.GetProperty("failed").GetInt32());
            Assert.Contains(expected, Row(report).GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        }
        sample.Code("EBFE");
        Failure("budget");
        sample.Code("8B01C3");
        Failure("unmapped");
        sample.Arm(false, 0x14000000);
        Failure("budget");
        sample.Arm(true, 0xb9400000, Ret);
        Failure("unmapped");
    }
}

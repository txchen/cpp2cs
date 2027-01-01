using System.Reflection;
using Xunit;
using static Cpp2Cs.Tests.BinarySample;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public class InitializationTests
{
    const string Owner = "DoubleConstReturnSample";
    const string LoadClass = "488B05F9120000";

    static void Writable(DynamicSample sample)
    {
        ".data\0\0\0"u8.CopyTo(sample.Native.Image.AsSpan(432));
        Put(sample.Native.Image, 432 + 36, unchecked((int)0xc0000040));
    }

    static void Status(DynamicSample sample, string expected)
    {
        var report = sample.Run(expected == "passed" ? 0 : 2, "--require-coverage", "--cases", "12");
        Assert.Equal(expected, report.GetProperty("methods")[0].GetProperty("status").GetString());
    }

    [UnicornFact]
    public void IndexGuardRequiresKnownHelperAndSameFlagOnBothPolarities()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        Writable(sample);
        sample.Symbols("il2cpp_codegen_initialize_runtime_metadata");
        const string test = "803DF912000000";
        sample.Code(test + "7511B92A000000E8ED000000C605E61200000189C8C3");
        Status(sample, "passed");
        sample.Code("803DF9120000017411B92A000000E8ED000000C605E61200000189C8C3");
        Status(sample, "passed");
        sample.Code(test + "740389C8C3B92A000000E8EA000000C605E312000001EBEA");
        Status(sample, "passed");
        sample.Code(test + "7511B92A000000E8ED000000C605E71200000189C8C3");
        Status(sample, "skipped:global_access");
        sample.Code(test + "7511B92A000000E8FD000000C605E61200000189C8C3");
        Status(sample, "skipped:global_access");
    }

    [UnicornFact]
    public void KeepDescriptorAcrossMetadataGuardWithColdReload()
    {
        using var sample = new DynamicSample(8, "int", "", fullSource:
            $"public class {Owner} {{ public static int X; public static int Read(int x) => X; }}");
        sample.Owner(false, false, false);
        Writable(sample);
        sample.Native.Data(424, 0x80016);
        sample.Native.Data(512, 0);
        sample.Native.Word(768, 0x20000003);
        sample.Symbols("il2cpp_codegen_initialize_runtime_metadata", "il2cpp_class_get_static_field_data");
        Convert.FromHexString("488B4138C3").CopyTo(sample.Native.Image, 784);
        sample.Code(LoadClass + "803D0213000000751A488D0DE9120000E8E4000000488B05DD120000C605E612000001488B40388B00C3");
        Status(sample, "passed");
    }

    [UnicornFact]
    public void TrackClassGuardAcrossAnInterveningReturnButNotAnOverwrittenLoop()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        sample.Owner(false, false, false);
        Writable(sample);
        sample.Native.Word(768, 0x20000003);
        sample.Symbols("il2cpp_runtime_class_init");
        sample.Code(LoadClass + "85C9741383B8E400000000750D4889C1E8E4000000EB0389C8C3" +
            "83B8E40000000075084889C1E8CE00000089C8C3");
        Status(sample, "passed");
        sample.Code(LoadClass + "83B8E40000000075084889C1E8E800000031C074EB89C8C3");
        Status(sample, "skipped:runtime_metadata");
    }

    [UnicornFact]
    public void ClassGuardUsesReadOnlyDescriptorWithoutAnInstance()
    {
        foreach (int flags in new[] { 0x109, 0xA1, 0x181 })
        {
            using var sample = new DynamicSample(8, "int", "=> x;");
            sample.Owner(flags == 0x109, false, false);
            sample.Native.Set(19, 28, flags);
            Writable(sample);
            sample.Native.Word(768, 0x20000003);
            sample.Symbols("il2cpp_runtime_class_init");
            sample.Code(LoadClass + "F6803301000002741883B8E000000000750F4889C1E8DF000000488B05D812000089C8C3");
            Status(sample, "passed");
            sample.Code(LoadClass + "83B8E40000000075084889C1E8E800000089C8C3");
            Status(sample, "passed");
            sample.Code(LoadClass + "89481089C8C3");
            Status(sample, "skipped:unmodeled_access");
            sample.Code(LoadClass + "8B4010C3");
            Status(sample, "skipped:unmodeled_access");
        }
    }

    [UnicornFact]
    public void RejectUnexpectedSideEffectsDuringStaticInitialization()
    {
        foreach (bool unsafeConstructor in new[] { false, true })
        {
            using var sample = new DynamicSample(8, "int", "", fullSource: $$"""
                public class Box<T> {
                    public Box() { {{(unsafeConstructor ? "throw new System.Exception();" : "")}} }
                }
                public class {{Owner}} {
                    static Box<{{Owner}}> cache = new();
                    public static int Read(int x) => x;
                }
                """);
            sample.Code("89C8C3");
            Status(sample, unsafeConstructor ? "skipped:global_access" : "passed");
        }
    }

    [UnicornFact]
    public void NeverRunTheNativeExceptionPath()
    {
        using var sample = new DynamicSample(14, "string", "=> x;");
        sample.Symbols("il2cpp_codegen_raise_null_reference_exception");
        sample.Code("4885C974044889C8C3E8F2000000CC");
        Status(sample, "skipped:unmodeled_access");
    }

    [UnicornFact]
    public void ClassifyMethodMetadataSeparatelyFromUnknownGlobals()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        Writable(sample);
        sample.Native.Word(768, 0x60000001);
        sample.Code(LoadClass + "89C8C3");
        Status(sample, "skipped:runtime_metadata");
        using var call = new DynamicSample(8, "int", "=> Helper.Read(x);",
            "public class Helper { public static T Read<T>(T x) => x; }");
        call.Code("89C8C3");
        Status(call, "skipped:generic_method");
    }

    [UnicornFact]
    public void RejectUnknownGlobalWrite()
    {
        using var sample = new DynamicSample(8, "int", "=> x;");
        Writable(sample);
        sample.Code("890DFA12000089C8C3");
        Status(sample, "skipped:global_access");
    }

    static DynamicSample Singleton(bool generic, bool omitted)
    {
        string parent = generic ? " : Singleton<" + Owner + ">" : "";
        string declaration = generic ? "public class Singleton<T> { public static T Instance; }" : "";
        string field = generic ? "" : $"public static {Owner} Instance;";
        var sample = new DynamicSample(8, "int", "", fullSource: $$"""
            {{declaration}}
            public class {{Owner}}{{parent}} {
                {{field}}
                public int X;
                public static void Read(int x) { {{(omitted ? "" : "if (Instance != null) Instance.X += x;")}} }
            }
            """);
        sample.Owner(false, false, true);
        var data = sample.Native;
        data.Tables[11].AddRange(Words(data.Name("Instance"), 5, 0x04000002));
        data.Word(176, generic ? 8u : 6u);
        data.Pointer(680, 448);
        data.Data(448, 0, 0, generic ? 0x130016 : 0x120016);
        if (generic)
        {
            data.Set(19, 16, 7);
            data.Tables[19].AddRange(Words(data.Name("Singleton`1"), 0, 6, -1, 2, -1, 0, 1, 1, 1, 0, 0,
                0, 0, 0, 0, 0, 1, 0, 0, 0, 0x02000002));
            data.Tables[14].AddRange(Words(1, 1, 0, 0));
            data.Tables[12].AddRange(Words(0, data.Name("T"), 65535, 0));
            data.Set(20, 12, 2);
            data.Pointer(688, 464);
            data.Data(464, 1, 0, 0x120000);
            data.Pointer(696, 480);
            data.Pointer(480, 800);
            data.Data(488, 0x150000);
            data.Pointer(800, 464);
            data.Pointer(808, 832);
            data.Word(832, 1);
            data.Pointer(840, 848);
            data.Pointer(848, 368);
            data.Word(208, 2);
            data.Pointer(216, 720);
            data.Pointer(720, 512);
            data.Pointer(728, 516);
            data.Word(224, 2);
            data.Pointer(232, 736);
            data.Pointer(736, 304);
            data.Pointer(744, 304);
        }
        else data.Set(19, 68, 2);
        data.Data(516, 0);
        data.Word(768, generic ? 0x2000000fu : 0x20000003u);
        Writable(sample);
        sample.Symbols("il2cpp_class_get_static_field_data");
        Convert.FromHexString("488B4138C3").CopyTo(data.Image, 768);
        sample.Code(LoadClass + "488B4038488B004885C07403014810C3");
        return sample;
    }

    [UnicornFact]
    public void ProjectSingletonMutationEvenWhenManagedCodeOmitsTheAccess()
    {
        foreach (bool generic in new[] { false, true })
        foreach (bool omitted in new[] { false, true })
        {
            using var sample = Singleton(generic, omitted);
            var report = sample.Run(omitted ? 2 : 0, "--require-coverage", "--cases", "12");
            var row = report.GetProperty("methods")[0];
            Assert.Equal(omitted ? "mismatched" : "passed", row.GetProperty("status").GetString());
            if (omitted) Assert.EndsWith(".Instance.X", row.GetProperty("counterexample").GetProperty("path").GetString());
        }
    }

    public sealed class State { public int X; }
    public class Storage<T> { public static T? Instance; }
    public static int Number;

    static void Mutate()
    {
        Storage<State>.Instance!.X++;
        Number++;
        throw new ArithmeticException();
    }

    [Fact]
    public void RestoreAllStaticFieldsAfterSingletonMutationThrows()
    {
        ValueLayout integer = new("System.Int32", 4, 8, []), result = new("System.Void", 0, 1, []);
        ValueLayout state = new(typeof(State).FullName!, 8, 0x12, [new("X", 16, integer)], InstanceSize: 24);
        Leaf leaf = new([state, integer], result, Win64Call.Build([], result), false, [], [])
        {
            Statics = [new(typeof(Storage<State>).GetField("Instance")!, 1, 0, state),
                new(typeof(InitializationTests).GetField(nameof(Number))!, 2, 0, integer)]
        };
        ManagedMethod method = new(typeof(InitializationTests).GetMethod(nameof(Mutate), BindingFlags.Static | BindingFlags.NonPublic)!,
            [ValueCodec.Bind(typeof(State), state, false), ValueCodec.Bind(typeof(int), integer, false)],
            ValueCodec.Bind(typeof(void), result, false));
        var original = Storage<State>.Instance = new State { X = 42 };
        Number = 7;
        Assert.Throws<TargetInvocationException>(() => method.Run([new([], [new(new byte[4])]), new(new byte[4])], leaf));
        Assert.Same(original, Storage<State>.Instance);
        Assert.Equal(42, original.X);
        Assert.Equal(7, Number);
    }
}

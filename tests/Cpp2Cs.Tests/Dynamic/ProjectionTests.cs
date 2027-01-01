using System.Reflection;
using System.Text.Json;
using Xunit;
using static Cpp2Cs.Tests.BinarySample;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public class ProjectionTests
{
    const string Owner = "DoubleConstReturnSample";
    const uint Ret = 0xd65f03c0;

    static JsonElement Check(DynamicSample sample, string? path = null, params string[] options)
    {
        var report = sample.Run(path == null ? 0 : 2, ["--require-coverage", "--cases", "24", .. options]);
        var row = report.GetProperty("methods")[0];
        Assert.Equal(path == null ? "passed" : "mismatched", row.GetProperty("status").GetString());
        if (path != null) Assert.Equal(path, row.GetProperty("counterexample").GetProperty("path").GetString());
        return row;
    }

    static DynamicSample Derived(bool broken)
    {
        var sample = new DynamicSample(8, "int", "", fullSource: $$"""
            public class Behaviour { protected int X; public System.IntPtr Engine; }
            public class {{Owner}} : Behaviour {
                private void Add(int x) => X += x;
                public void Read(int x) => Add(x{{(broken ? " + 1" : "")}});
            }
            """);
        sample.Owner(false, true, true);
        var data = sample.Native;
        data.Set(19, 16, 5);
        data.Set(19, 68, 0);
        data.Tables[19].AddRange(Words(data.Name("Behaviour"), 0, 5, -1, 2, -1, -1, 1, 0, 1, 0, 0,
            0, 0, 0, 0, 0, 2, 0, 0, 0, 0x02000002));
        data.Set(20, 12, 2);
        data.Tables[11].AddRange(Words(data.Name("Engine"), 6, 0x04000002));
        data.Word(176, 7);
        data.Pointer(680, 448);
        data.Pointer(688, 464);
        data.Data(448, 1, 0, 0x120000);
        data.Data(464, 0, 0, 0x180006);
        data.Word(208, 2);
        data.Pointer(216, 720);
        data.Pointer(728, 512);
        data.Data(512, 16, 24);
        data.Word(224, 2);
        data.Pointer(232, 736);
        data.Pointer(736, 304);
        data.Pointer(744, 304);
        data.Data(304, 32);
        return sample;
    }

    [UnicornFact]
    public void ReadAndWriteInheritedFieldWithoutLoadingEnginePointer()
    {
        foreach (bool broken in new[] { false, true })
        {
            using var sample = Derived(broken);
            sample.Code("015110C3");
            var row = Check(sample, broken ? "this.X" : null);
            if (broken) Assert.Equal("{X:00000000}", row.GetProperty("counterexample").GetProperty("inputs")[0].GetString());
        }
    }

    [Theory]
    [InlineData("X")]
    [InlineData("Y")]
    public void RejectSelectedFieldsOnOrAboveGenericBase(string field)
    {
        using var sample = new DynamicSample(8, "int", "", fullSource: $$"""
            public class GrandBase { protected int X; }
            public class GenericBase<T> : GrandBase { protected int Y; }
            public class {{Owner}} : GenericBase<int> { public void Read(int x) => {{field}} = x; }
            """);
        sample.Owner(false, true, true);
        var data = sample.Native;
        data.Set(19, 16, 5);
        data.Set(19, 68, 0);
        data.Tables[19].AddRange(Words(data.Name("GenericBase`1"), 0, 5, -1, 6, -1, 0, 1, 0, 1, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0x02000002));
        data.Tables[19].AddRange(Words(data.Name("GrandBase"), 0, 6, -1, 2, -1, -1, 1, 0, 1, 0, 0,
            0, 0, 0, 0, 0, 1, 0, 0, 0, 0x02000003));
        data.Tables[14].AddRange(Words(1, 1, 0, 0));
        data.Tables[12].AddRange(Words(0, data.Name("T"), 65535, 0));
        data.Set(20, 12, 3);
        data.Word(176, 7);
        data.Pointer(680, 448);
        data.Pointer(688, 464);
        data.Data(448, 1, 0, 0x120000);
        data.Data(464, 2, 0, 0x120000);
        data.Word(208, 3);
        data.Pointer(216, 720);
        data.Pointer(736, 512);
        data.Word(224, 3);
        data.Pointer(232, 752);
        for (int i = 0; i < 3; i++) data.Pointer(752 + 8 * i, 304);
        sample.Code("C3");
        var report = sample.Run(2, "--classify-only", "--require-coverage");
        Assert.Equal("skipped:generic_method", report.GetProperty("methods")[0].GetProperty("status").GetString());
    }

    [Fact]
    public void RejectBackingAliasThatNamesAnotherNativeField()
    {
        using var sample = new DynamicSample(8, "int", "", fullSource:
            $"public class {Owner} {{ int X; public int Value {{ get => X; set => X = value; }} public void Read(int x) => Value = x; }}");
        sample.Owner(false, true, true);
        var data = sample.Native;
        data.Set(19, 68, 2);
        data.Tables[11].AddRange(Words(data.Name("<Value>k__BackingField"), 3, 0x04000002));
        data.Data(512, 16, 20);
        sample.Code("895114C3");
        var report = sample.Run(2, "--classify-only", "--require-coverage");
        Assert.Equal("skipped:unknown_layout", report.GetProperty("methods")[0].GetProperty("status").GetString());
    }

    [UnicornFact]
    public void TrapUnprojectedReadAndWriteThroughComputedAddress()
    {
        using var sample = Derived(true);
        foreach (string access in new[] { "8B00", "8910", "488B40F8" })
        {
            sample.Code("488D4118" + access + "C3");
            var report = sample.Run(2, "--require-coverage");
            Assert.Equal("skipped:unmodeled_access", report.GetProperty("methods")[0].GetProperty("status").GetString());
            Assert.Equal(0, report.GetProperty("tested").GetInt32());
        }
    }

    [UnicornFact]
    public void ConstructOnZeroedReceiverAndReportOmittedAssignment()
    {
        foreach (bool broken in new[] { false, true })
        {
            using var sample = new DynamicSample(8, "int", "", fullSource:
                $"public class {Owner} {{ public int X; public {Owner}(int x) {{ {(broken ? "" : "X += x;")} }} }}");
            sample.Owner(false, true, true);
            sample.Native.Set(5, 0, sample.Native.Name(".ctor"));
            sample.Code("895110C3");
            Check(sample, broken ? "this.X" : null);
        }
    }

    [UnicornFact]
    public void MapStaticFieldViaExportedClassOffset()
    {
        foreach (bool broken in new[] { false, true })
        {
            using var sample = new DynamicSample(8, "int", "", fullSource:
                $"public class {Owner} {{ public static int X; public static void Read(int x) => X += x{(broken ? " + 1" : "")}; }}");
            sample.Owner(false, false, true);
            sample.Native.Data(424, 0x80016);
            sample.Native.Data(512, 0);
            sample.Native.Word(768, 0x20000003);
            sample.Symbols("il2cpp_class_get_static_field_data");
            Convert.FromHexString("488B4138C3").CopyTo(sample.Native.Image, 768);
            sample.Code("488B05F9120000488B40380108C3");
            Check(sample, broken ? $"static.{Owner}.X" : null);
        }
    }

    [UnicornFact]
    public void SnapshotStaticStringsAndProjectedObjects()
    {
        foreach (bool text in new[] { true, false })
        {
            string type = text ? "string" : Owner;
            string change = text ? "X = x;" : "if (X != null) X.Number++;";
            using var sample = new DynamicSample(text ? 14 : 0x12, type, "", fullSource:
                $"public class {Owner} {{ public static {type} X; public int Number; public static void Read({type} x) {{ {change} }} }}");
            sample.Owner(false, false, true);
            var data = sample.Native;
            data.Data(424, text ? 0xe0016 : 0x120016);
            data.Set(19, 68, 2);
            data.Word(176, 6);
            data.Pointer(680, 448);
            data.Data(448, 0, 0, 0x80006);
            data.Tables[11].AddRange(Words(data.Name("Number"), 5, 0x04000002));
            data.Data(512, 0, 16);
            data.Word(768, 0x20000003);
            sample.Symbols("il2cpp_class_get_static_field_data");
            Convert.FromHexString("488B4138C3").CopyTo(data.Image, 768);
            sample.Code("488B05F9120000488B4038" + (text ? "488908C3" : "488B004885C07403FF4010C3"));
            Check(sample);
            sample.Code("488B05F9120000488B4038C3");
            Check(sample, $"static.{Owner}.X" + (text ? "" : ".Number"));
        }
    }

    public static string? Global;
    static void Change() { Global = "changed"; throw new ArithmeticException(); }

    [Fact]
    public void RestoreStaticReferenceAfterException()
    {
        var field = typeof(ProjectionTests).GetField(nameof(Global))!;
        ValueLayout text = new("System.String", 8, 14, []), result = new("System.Void", 0, 1, []);
        Leaf leaf = new([text], result, Win64Call.Build([], result), false, [], []) { Statics = [new(field, 0, 0, text)] };
        ManagedMethod method = new(typeof(ProjectionTests).GetMethod(nameof(Change), BindingFlags.NonPublic | BindingFlags.Static)!,
            [ValueCodec.Bind(typeof(string), text, false)], ValueCodec.Bind(typeof(void), result, false));
        Global = "original";
        Assert.Throws<TargetInvocationException>(() => method.Run([CaseValue.Text("input")], leaf));
        Assert.Equal("original", Global);
    }

    [UnicornFact]
    public void PassColorAndRectByAddressOrInFourFloatLanes()
    {
        foreach (string type in new[] { "Color", "Rect" })
        {
            string fields = type == "Color" ? "r,g,b,a" : "x,y,width,height";
            string last = fields.Split(',')[3];
            using var sample = new DynamicSample(17, type, "=> x;", $"public struct {type} {{ public float {fields}; }}");
            sample.Code("0F10020F11014889C8C3");
            Check(sample);
            sample.Arm(false, Ret);
            Check(sample);
            sample.Arm(true, 0x1e204003, Ret);
            Check(sample, "return." + last);
        }
        using var bytes = new DynamicSample(17, "Color32", "=> x;", "public struct Color32 { public byte r,g,b,a; }");
        bytes.Code("89C8C3");
        Check(bytes);
        bytes.Arm(false, Ret);
        Check(bytes);
    }

    [Fact]
    public void DarwinAlignsCompositeSpillsSeparatelyFromScalarsAndHfas()
    {
        ValueLayout scalar = new("System.Int32", 4, 8, []);
        ValueLayout pair = new("Pair", 8, 17, [new("X", 0, scalar), new("Y", 4, scalar)]);
        ValueLayout octet = new("System.Byte", 1, 5, []);
        ValueLayout color = new("Color32", 4, 17, [new("R", 0, octet), new("G", 1, octet), new("B", 2, octet), new("A", 3, octet)]);
        ValueLayout single = new("System.Single", 4, 12, []);
        ValueLayout vector = new("Vector2", 8, 17, [new("X", 0, single), new("Y", 4, single)]);
        var plan = Arm64Call.Build([.. Enumerable.Repeat(scalar, 8), .. Enumerable.Repeat(single, 8),
            scalar, pair, scalar, color, scalar, vector, scalar], scalar, true);
        ulong sp = plan.Inputs[16].Target.Address;
        Assert.Equal(new ulong[] { 0, 8, 16, 24, 32, 36, 44 }, plan.Inputs.Skip(16).Select(i => i.Target.Address - sp));
    }

    [UnicornFact]
    public void CompareVectorComponentWithTolerance()
    {
        using var sample = new DynamicSample(17, "Vector2", "{ x.Y = 1.0000001f; return x; }",
            "public struct Vector2 { public float X,Y; }");
        sample.Code("89C848BA000000000000803F4809D0C3");
        Check(sample, "return.Y");
        Check(sample, null, "--float-ulp", "1");
    }
}

using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

public class GateParityTests
{
    static readonly MetadataReference Core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
    static readonly CSharpCompilationOptions Options = new(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, metadataImportOptions: MetadataImportOptions.All);
    static byte[] Emit(string name, string source, params MetadataReference[] references)
    {
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], [Core, .. references], Options);
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        return stream.ToArray();
    }

    static INamedTypeSymbol Type(byte[] bytes, params MetadataReference[] references)
    {
        var reference = MetadataReference.CreateFromImage(bytes);
        var compilation = CSharpCompilation.Create("Reader", references: [Core, .. references, reference], options: Options);
        return ((IAssemblySymbol)compilation.GetAssemblyOrModuleSymbol(reference)!).GetTypeByMetadataName("Sample")!;
    }

    static MethodContract Body() => new(Small.Key, "", 128, new("Sample.dll", "Sample", 0x06000001, 0, null)) { CompleteExtent = true };
    static Finding[] Compare(MethodContract native, byte[] bytes, string method, ParityOptions? options = null, params MetadataReference[] references)
    {
        using var pe = new PEReader(new MemoryStream(bytes));
        var member = Type(bytes, references).GetMembers(method).OfType<IMethodSymbol>().Single();
        return MethodParity.Compare(native, 0, pe, member, null, options ?? Reports.Policy(null), null, (_, _) => false);
    }

    [Fact]
    public void VerifyRenamedDllWithRepeatedAliasesAndKeepOriginalKeys()
    {
        new BinarySample().Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            Small.Create(root);
            string output = Path.Combine(root, "work");
            var reference = MetadataReference.CreateFromFile(Path.Combine(root, "refs", "System.Runtime.dll"));
            var tree = CSharpSyntaxTree.ParseText("public static class DoubleConstReturnSample { public static double Read() => 2; }");
            var candidate = CSharpCompilation.Create("Game.Middleware", [tree], [reference], Options);
            Assert.True(candidate.Emit(Path.Combine(root, "Game.Middleware.dll")).Success);
            string[] args = ["verify", "--binary", binary, "--metadata", metadata, "--assemblies", root, "--out", output,
                "--dummy", Path.Combine(root, "dummy"), "--reference", Path.Combine(root, "refs"), "--assembly", "Sample.dll"];
            Assert.Equal(1, Program.Main([.. args, "--assembly-alias", "Bad"]));
            Assert.Equal(2, Program.Main([.. args, "--assembly-alias", "Sample=Game.Middleware", "--assembly-alias", "ExampleTools=Game.Middleware"]));
            var report = Reports.Load<Report>(Path.Combine(output, "needs-review.json"));
            Assert.Contains(report.Items, i => i.Method == Small.Key && i.Findings.Any(f => f.Code == "CONST_FLOAT_RETURN_MISMATCH"));
            return 0;
        });
    }

    [Fact]
    public void CompareVersionedAssembliesMergedIntoOneUnsignedAssembly()
    {
        const string source = "public class Sample { public First Value; public Second[] Items; }";
        const string versioned = """[assembly: System.Reflection.AssemblyVersion("1.9.1.0")] public class First {}""";
        var signed = CSharpCompilation.Create("A", [CSharpSyntaxTree.ParseText(versioned)], [Core],
            Options.WithCryptoPublicKey([.. typeof(object).Assembly.GetName().GetPublicKey()!]).WithPublicSign(true));
        using var stream = new MemoryStream();
        var result = signed.Emit(stream);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        var a = MetadataReference.CreateFromImage(stream.ToArray());
        var b = MetadataReference.CreateFromImage(Emit("B", """[assembly: System.Reflection.AssemblyVersion("2.4.0.0")] public class Second {}"""));
        var merged = MetadataReference.CreateFromImage(Emit("Merged", "public class First {} public class Second {}"));
        var before = Type(Emit("Sample", source, a, b), a, b);
        var after = Type(Emit("Sample", source, merged), merged);
        var aliases = AssemblyAliases.Parse(["A=Merged", "B=Merged"]);
        Assert.Empty(TypeParity.Compare("key", before, after, assemblyAliases: aliases));

        var changed = MetadataReference.CreateFromImage(Emit("B", "public class Second {}"));
        var unaliased = Type(Emit("Sample", source, a, changed), a, changed);
        var finding = Assert.Single(TypeParity.Compare("key", before, unaliased, assemblyAliases: AssemblyAliases.Parse(["Other=Merged"])));
        Assert.Equal("META_FIELD_TYPE", finding.Code);
        Assert.Contains("Version=2.4.0.0", finding.Expected);
    }

    [Fact]
    public void MapOnlyConfiguredAssemblyIdentitiesInFieldsAndCalls()
    {
        const string api = "public class State { public static void Tick() {} }";
        const string source = "public class Sample { public State[] States; public void Run() => State.Tick(); }";
        var old = MetadataReference.CreateFromImage(Emit("ExampleMiddleware", api));
        var merged = MetadataReference.CreateFromImage(Emit("Game.Middleware", api));
        var before = Type(Emit("Sample", source, old), old);
        var bytes = Emit("Sample", source, merged);
        var after = Type(bytes, merged);
        var aliases = AssemblyAliases.Parse(["ExampleMiddleware=Game.Middleware", "ExampleTools.dll=Game.Middleware.dll"]);
        var options = Reports.Policy(null) with { AssemblyAliases = aliases };
        Assert.NotEqual(Reports.Policy(null).Hash, options.Hash);
        Assert.Throws<InvalidDataException>(() => AssemblyAliases.Parse(["A=B", "A=C"]));
        Assert.Throws<InvalidDataException>(() => AssemblyAliases.Parse(["A="]));
        Assert.Equal("META_FIELD_TYPE", Assert.Single(TypeParity.Compare("key", before, after)).Code);
        Assert.Empty(TypeParity.Compare("key", before, after, assemblyAliases: aliases));
        var native = Body() with { Calls = [new(128, ["ExampleMiddleware.dll!State::Tick()->System.Void"]) { Result = new("System.Void", Register.None, false, null) }] };
        Assert.Contains(Compare(native, bytes, "Run", null, merged), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(Compare(native, bytes, "Run", options, merged), f => f.Code == "CALLEE_MISSING");
    }

    [Theory]
    [InlineData("Vector2", "zeroVector", "zero")]
    [InlineData("Vector2", "oneVector", "one")]
    [InlineData("Vector3", "zeroVector", "zero")]
    [InlineData("Vector3", "oneVector", "one")]
    [InlineData("Vector3", "rightVector", "right")]
    [InlineData("Vector3", "upVector", "up")]
    [InlineData("Vector3", "forwardVector", "forward")]
    [InlineData("Quaternion", "identityQuaternion", "identity")]
    [InlineData("Matrix4x4", "identityMatrix", "identity")]
    [InlineData("Color", "white", "white")]
    [InlineData("Color", "black", "black")]
    [InlineData("Color", "clear", "clear")]
    public void MatchOnlyTheCorrespondingStaticValue(string name, string field, string property)
    {
        string type = "UnityEngine." + name;
        var read = new FieldAccess(128, "static", field, type, OpAccess.Read, null) { DeclaringType = type };
        string Getter(string p) => $"UnityEngine.CoreModule.dll!{type}::get_{p}()->{type}";
        Assert.True(FieldParity.UnityValueGetter(read, Getter(property)));
        Assert.False(FieldParity.UnityValueGetter(read, Getter("other")));
        Assert.False(FieldParity.UnityValueGetter(read with { Receiver = "this" }, Getter(property)));
    }

    [Fact]
    public void AcceptUnityStaticInliningInBothDirections()
    {
        var engine = MetadataReference.CreateFromImage(Emit("UnityEngine.CoreModule", "namespace UnityEngine { public struct Vector3 { public static Vector3 zeroVector; public static Vector3 zero => zeroVector; public static Vector3 up => default; } }"));
        var bytes = Emit("Sample", "using UnityEngine; public class Sample { Vector3 Getter() => Vector3.zero; Vector3 Wrong() => Vector3.up; Vector3 Field() => Vector3.zeroVector; }", engine);
        const string type = "UnityEngine.Vector3";
        var native = Body() with { Fields = [new(128, "static", "zeroVector", type, OpAccess.Read, null) { DeclaringType = type }] };
        Assert.DoesNotContain(Compare(native, bytes, "Getter", null, engine), f => f.Code == "FIELD_MISSING");
        Assert.Contains(Compare(native, bytes, "Wrong", null, engine), f => f.Code == "FIELD_MISSING");
        native = Body() with { Calls = [new(128, ["UnityEngine.CoreModule.dll!UnityEngine.Vector3::get_zero()->UnityEngine.Vector3"]) { Result = new(type, Register.RAX, false, null) }] };
        Assert.DoesNotContain(Compare(native, bytes, "Field", null, engine), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(Compare(native, bytes, "Wrong", null, engine), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void DistinguishUnityDeclarationPatternsFromNullCoalescing()
    {
        var bytes = Emit("Sample", """
            namespace UnityEngine { public class Object {} public class Component : Object {} }
            public class ExampleBeam : UnityEngine.Component { public void Tick() {} }
            public class Sample {
                void Declare(UnityEngine.Component comp) {
                    if (comp is ExampleBeam beam) beam.Tick();
                }
                void Select(UnityEngine.Component comp) {
                    switch (comp) { case ExampleBeam b: b.Tick(); break; }
                }
                UnityEngine.Component Coalesce(UnityEngine.Component comp, UnityEngine.Component fallback) => comp ?? fallback;
            }
            """);
        const string code = "UNITY_OBJECT_NULL_COALESCING";
        Assert.DoesNotContain(Compare(Body(), bytes, "Declare"), f => f.Code == code);
        Assert.DoesNotContain(Compare(Body(), bytes, "Select"), f => f.Code == code);
        Assert.Contains(Compare(Body(), bytes, "Coalesce"), f => f.Code == code);
    }

    [CatalogTheory]
    [InlineData("UNITY_OBJECT_NULL_COALESCING")]
    public void DistinguishRawUnityNullFromOverloadedOperatorsAndPlainReferences(string code)
    {
        var engine = MetadataReference.CreateFromImage(Emit("UnityEngine.CoreModule", """
            namespace UnityEngine {
                public class Object {
                    public static bool operator ==(Object a, Object b) => true;
                    public static bool operator !=(Object a, Object b) => false;
                    public static implicit operator bool(Object a) => true;
                }
                public class Component : Object { public void Tick() {} }
            }
            """));
        var bytes = Emit("Sample", """
            public class ExampleBeam : UnityEngine.Component {}
            public class Sample {
                ExampleBeam beam;
                ExampleBeam Get() => beam;
                bool TryGetComponent(out ExampleBeam value) { value = beam; return value; }
                ExampleBeam Coalesce(ExampleBeam obj) => obj ?? Get();
                void Assign() => beam ??= Get();
                void Conditional() => Get()?.Tick();
                bool Raw(ExampleBeam obj) => obj is null;
                bool Equal(ExampleBeam obj) => obj == null;
                void Clean(ExampleBeam obj) { if (obj == null) return; obj.Tick(); }
                void Try() { if (TryGetComponent(out var c)) c.Tick(); }
                bool TypeTest(object obj) { if (obj is ExampleBeam) return true; return false; }
                Sample Plain(Sample obj) => obj ?? this;
            }
            """, engine);
        foreach (var method in new[] { "Coalesce", "Assign", "Conditional", "Raw" })
            Assert.Contains(Compare(Body(), bytes, method, null, engine), f => f.Code == code && f.Severity == "HIGH");
        foreach (var method in new[] { "Equal", "Clean", "Try", "Plain", "TypeTest" })
            Assert.Empty(Compare(Body(), bytes, method, null, engine));
    }

    static BinarySample Native(string method, string code)
    {
        var s = new BinarySample();
        s.Set(19, 0, s.Name("Sample")); s.Set(19, 28, 1);
        s.Set(5, 0, s.Name(method)); s.Set(5, 8, 3); s.Set(5, 24, method == ".ctor" ? 0x1886 : 0x86);
        s.Word(176, 6); s.Pointer(184, 1840);
        foreach (var (n, offset) in new[] { 264, 368, 384, 1904, 1920, 1936 }.Index()) s.Pointer(1840 + 8 * n, offset);
        s.Data(1904, 0, 0, 1 << 16); s.Data(1920, 0, 0, 2 << 16); s.Data(1936, 0, 0, 8 << 16);
        Convert.FromHexString(code).CopyTo(s.Image, 512);
        return s;
    }

    static void AddCall(BinarySample s, string name, int result)
    {
        s.Tables[19][64] = 2;
        s.Tables[5].AddRange(BinarySample.Words(s.Name(name), 0, result, 0, -1, 0x06000002, 0x86, 65535));
        s.Word(48, 2); s.Pointer(56, 2100); s.Word(2100, BinarySample.Base + 0x1000); s.Word(2108, BinarySample.Base + 0x1100);
        s.Image[768] = 0xc3;
    }

    [CatalogTheory]
    [InlineData("bool", 4, "84C0", "RETURN_VALUE_IGNORED")]
    [InlineData("int", 5, "83F801", "RETURN_VALUE_IGNORED")]
    public void CheckOnlyBranchedStatusReturns(string type, int result, string test, string code)
    {
        var s = Native("Run", "4883EC28E8F7000000" + test + "7401904883C428C3");
        AddCall(s, "Advance", result);
        var bytes = Emit("Sample", $$"""
            public class Sample {
                {{type}} Advance() => default;
                void Pop() { Advance(); }
                {{type}} Use() => Advance();
            }
            """);
        var original = s.Root();
        Assert.Contains(Compare(original, bytes, "Pop"), f => f.Code == code && f.Severity == "HIGH");
        Assert.DoesNotContain(Compare(original, bytes, "Use"), f => f.Code == code);
        Convert.FromHexString("31C04883C428C3").CopyTo(s.Image, 521);
        Assert.DoesNotContain(Compare(s.Root(), bytes, "Pop"), f => f.Code == code);
    }

    [CatalogTheory]
    [InlineData("CTOR_MISSING_INIT")]
    public void RequireAllocationAndNonzeroDefaultOnEntryReceiver(string code)
    {
        var s = Native(".ctor", "534883EC204889CB488B0DF1140000E8EC00000048894310C74318050000004883C4205BC3");
        SliceIdiomTests.WriteExports(s, ("il2cpp_object_new", 0x1100));
        s.Image[768] = 0xc3; s.Word(1280, 0x20000005);
        s.Tables[19][68] = 2;
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Items"), 2, 0x04000001, s.Name("Count"), 5, 0x04000002));
        s.Pointer(280, 2300); s.Data(2300, 16, 24);
        var native = s.Root();
        byte[] Candidate(string body) => Emit("Sample", "class Sample { object Items; int Count; Sample() { " + body + " } }");
        Assert.Equal(2, Compare(native, Candidate(""), ".ctor").Count(f => f.Code == code));
        Assert.DoesNotContain(Compare(native, Candidate("Items = new object(); Count = 5;"), ".ctor"), f => f.Code == code);
        Assert.Contains(Compare(native, Candidate("Items = null; Count = 5;"), ".ctor"), f => f.Code == code);
        var zero = native with { Fields = [.. native.Fields.Select(f => f with { Value = "0" })] };
        Assert.DoesNotContain(Compare(zero, Candidate(""), ".ctor"), f => f.Code == code);
        var statics = Body() with { Fields = [new(128, "static", "Items", "System.Int32[]", OpAccess.Write, "new:40") { DeclaringType = "Sample" }] };
        Assert.Equal(code, Assert.Single(FieldParity.MissingConstructor(statics, 0, true)).Code);
        Assert.Empty(FieldParity.MissingConstructor(statics, 0, false));
        Assert.Contains(Compare(statics, Emit("Sample", "class Sample { static int[] Items; static Sample() {} }"), ".cctor"), f => f.Code == code);
        Assert.DoesNotContain(Compare(statics, Emit("Sample", "class Sample { static int[] Items = new int[2]; }"), ".cctor"), f => f.Code == code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RequireWritesThroughResolvedReferences(bool getter)
    {
        var s = Native("Run", (getter ? "4883EC28E8F7000000" : "4883EC28488B4110") + "C74018010000004883C428C3");
        if (getter) AddCall(s, "Get", 1);
        s.Tables[19][68] = 2;
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Target"), 1, 0x04000001, s.Name("count"), 5, 0x04000002));
        s.Pointer(280, 2300); s.Data(2300, 16, 24);
        var native = s.Root();
        string receiver = getter ? "Get()" : "Target";
        var bytes = Emit("Sample", $$"""
            class Sample {
                Sample Target; Sample Get() => Target;
                int count; int Count { set => count = value; }
                int Read() => {{receiver}}.count;
                void Store() => {{receiver}}.count = 1;
                void Setter() => {{receiver}}.Count = 1;
            }
            """);
        Assert.Contains(Compare(native, bytes, "Read"), f => f.Code == "FIELD_MISSING" && f.Expected.Contains("::count"));
        foreach (string method in new[] { "Store", "Setter" })
            Assert.DoesNotContain(Compare(native, bytes, method), f => f.Code is "FIELD_MISSING" or "FIELD_WRITE_MISSING");
    }
}

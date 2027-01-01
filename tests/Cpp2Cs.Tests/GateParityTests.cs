using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class GateParityTests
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

    [Fact]
    public void BackingFieldsRequireMatchingAccessorsTypesAndSerialization()
    {
        const string attribute = "namespace UnityEngine { public class SerializeField : System.Attribute {} }";
        var expected = Type(Emit("Example", attribute + """
            public class Sample { [field: UnityEngine.SerializeField] public int Size { get; set; } }
            """));
        Finding[] Check(string fields, string type = "int", string setter = "size = value;")
        {
            var bytes = Emit("Example", attribute + $$"""
                public class Sample {
                    {{fields}}
                    public {{type}} Size { get => size; set { {{setter}} } }
                }
                """);
            using var pe = new PEReader(new MemoryStream(bytes));
            return TypeParity.Compare("test", expected, Type(bytes), candidate: pe);
        }
        const string storage = "[UnityEngine.SerializeField] private int size;";
        Assert.Empty(Check(storage));
        Assert.Equal("META_SERIALIZE_FIELD", Assert.Single(Check("private int size;")).Code);
        Assert.Equal("META_FIELD_TYPE", Assert.Single(Check("[UnityEngine.SerializeField] private long size;", "long")).Code);
        Assert.Contains(Check(storage + " private int other;", setter: "other = value;"), f => f.Code == "META_FIELD_TYPE");
        Assert.Contains(Check(storage, setter: ""), f => f.Code == "META_FIELD_TYPE");
    }

    [Fact]
    public void OnlyAliasTheSameUniversalRenderingType()
    {
        INamedTypeSymbol Build(string ns, string name) => Type(Emit("Example", $$"""
            namespace UnityEngine.{{ns}} { public class {{name}} {} }
            public class Sample { public UnityEngine.{{ns}}.{{name}}[] passes; }
            """));
        var expected = Build("Experimental.Rendering.Universal", "Pass");
        Assert.Empty(TypeParity.Compare("test", expected, Build("Rendering.Universal", "Pass")));
        Assert.Single(TypeParity.Compare("test", expected, Build("Rendering.Universal", "Other")));
        Assert.Single(TypeParity.Compare("test", expected, Build("Rendering", "Pass")));
    }

    static MethodContract Body() => new(Small.Key, "", 128, new("Sample.dll", "Sample", 0x06000001, 0, null)) { CompleteExtent = true };
    static Finding[] Compare(MethodContract native, byte[] bytes, string method, ParityOptions? options = null, params MetadataReference[] references)
    {
        using var pe = new PEReader(new MemoryStream(bytes));
        var member = Type(bytes, references).GetMembers(method).OfType<IMethodSymbol>().Single();
        return MethodParity.Compare(native, 0, pe, member, null, options ?? Reports.Policy(null), null, (_, _) => false);
    }

    [Theory]
    [InlineData("loop")]
    [InlineData("tail call")]
    [InlineData("throw")]
    [InlineData("true or throw")]
    [InlineData("normal")]
    public void ConstantFalseStubCannotReplaceSubstantialBooleanControlFlow(string exit)
    {
        var bytes = Emit("Sample", "public class Sample { public bool Check() => false; }");
        var native = Body() with
        {
            Predicates = [new(147, null, Mnemonic.Jne, 148, 149, [])],
            Flow = [
                new(128, [.. Enumerable.Range(128, 20).Select(n => (ulong)n)], [new("taken", 148, []), new("otherwise", 149, [])]),
                new(148, [148], []),
                new(149, [149], exit switch
                {
                    "loop" => [new("taken", 128, []), new("otherwise", 150, [])],
                    "tail call" => [new("tail call", 512, [])],
                    "throw" or "true or throw" => [new("taken", 151, []), new("otherwise", 150, [])],
                    _ => [new("goto", 150, [])]
                }),
                new(150, [150], []),
                new(151, [151], [])
            ],
            Returns = exit == "tail call" ? [new(148, "System.Boolean", "0")] :
                [new(148, "System.Boolean", exit == "true or throw" ? "1" : "0"), new(150, "System.Boolean", "1")]
        };
        var finding = Assert.Single(Compare(native, bytes, "Check"), f => f.Code == "BOOL_RETURN_MISMATCH");
        Assert.Equal(exit == "normal" ? "0, 1" : "computed return", finding.Expected);
    }

    [Theory]
    [InlineData("async System.Threading.Tasks.Task", "await System.Threading.Tasks.Task.Yield();", "System.Void")]
    [InlineData("System.Collections.IEnumerator", "yield return null;", "System.Boolean")]
    public void VerifyRenumberedMoveNextIndependentlyOfKickoff(string result, string suspend, string moveResult)
    {
        var native = Body() with
        {
            Identity = Body().Identity with { DeclaringType = "Sample+<Run>d__42" },
            Signature = $"Sample.dll!Sample+<Run>d__42::MoveNext()->{moveResult}",
            Calls = [new(128, ["Sample.dll!Sample::Notify(System.Single)->System.Void"]) { Result = new("System.Void", Register.None, false, null) }],
            Literals = [new(134, 4, BitConverter.SingleToUInt32Bits(0.2f), "0.2f")]
        };
        Finding[] Check(string action)
        {
            var bytes = Emit("Sample", $$"""
                class Sample {
                    static void Notify(float scale) {}
                    public static {{result}} Run() { {{suspend}} {{action}} }
                }
                """);
            using var pe = new PEReader(new MemoryStream(bytes));
            var family = CilFamilies.Read(pe).Single(f => f.Owner.Contains("::Run("));
            var kickoff = family.Bodies.Single(b => b.Identity.OwnerKey == null);
            var expected = CilFamilies.Describe(native, family.Owner, "state", "MoveNext", 0);
            var comparison = FamilyParity.Compare(kickoff, [native], [expected], family);
            var paired = comparison.Pairs[native.Key];
            Assert.NotEqual(native.Identity.DeclaringType, paired.Identity.DeclaringType);
            var type = Type(bytes).ContainingAssembly.GetTypeByMetadataName(paired.Identity.DeclaringType)!;
            var member = type.GetMembers("MoveNext").OfType<IMethodSymbol>().Single();
            return MethodParity.Compare(comparison.AlignCalls(native), 0, pe, member, null, Reports.Policy(null), comparison, (_, _) => false);
        }
        Assert.Empty(Check("Notify(0.2f);"));
        Assert.Contains(Check(""), f => f.Code == "CALLEE_MISSING" && f.Expected.Contains("::Notify("));
        Assert.Contains(Check("Notify(1f);"), f => f.Code == "CONST_FLOAT_MISSING");
    }

    [Fact]
    public void AlignIteratorSiblingCallsWithThePairedMoveNext()
    {
        static byte[] Iterator(string extra) => Emit("Sample", $$"""
            class Sample {
                {{extra}}
                public static System.Collections.Generic.IEnumerable<int> Items() {
                    try { yield return 1; } finally { Close(); }
                }
                public static System.Collections.Generic.IEnumerable<int> Items(int n) { yield return n; }
                static void Close() {}
            }
            """);
        var before = Iterator("");
        var after = Iterator("static void Extra() {}");
        using var originalPe = new PEReader(new MemoryStream(before));
        using var candidatePe = new PEReader(new MemoryStream(after));
        var original = CilFamilies.Read(originalPe);
        var candidates = CilFamilies.Read(candidatePe).ToDictionary(f => f.Owner);
        var comparisons = original.Where(f => f.Owner.Contains("::Items(")).ToDictionary(f => f.Owner, f =>
            FamilyParity.Compare(f.Bodies.Single(b => b.Identity.OwnerKey == null),
                [f.Bodies.Single(b => b.Identity.OwnerKey != null)], f.Generated, candidates[f.Owner]));
        var source = Type(before).ContainingAssembly;
        var assembly = Type(after).ContainingAssembly;
        var aliases = new BinarySample().Read((pe, metadata) => GeneratedAliases.Resolve(metadata.Images[0], metadata,
            new(pe, metadata, Registrations.Find(pe, metadata)), source, assembly, comparisons.Values, []));
        var family = original.Single(f => f.Owner.Contains("::Items()"));
        var kickoff = family.Bodies.Single(b => b.Identity.OwnerKey == null);
        var moveNext = family.Bodies.Single(b => b.Identity.OwnerKey != null);
        string owner = moveNext.Identity.DeclaringType;
        string targetName = aliases.Types[owner];
        var target = assembly.GetTypeByMetadataName(targetName)!;
        Assert.Contains(targetName, aliases.Types.Keys);
        var aligned = aliases.Align(kickoff, comparisons[family.Owner]);
        Assert.Contains(aligned.Calls, c => c.Candidates.Any(s => s.Contains($"{targetName}::.ctor(")));
        var methods = source.GetTypeByMetadataName(owner)!.GetMembers().OfType<IMethodSymbol>();
        foreach (string callee in new[] { ".ctor", "<>m__Finally1" })
        {
            var sibling = original.SelectMany(f => f.Bodies).Single(b => b.Identity.DeclaringType == owner &&
                b.Key != moveNext.Key && b.Calls.Any(c => c.Candidates.Any(s => s.Contains($"{owner}::{callee}("))));
            string name = methods.Single(m => m.MetadataToken == sibling.Identity.Token).MetadataName;
            var member = target.GetMembers(name).OfType<IMethodSymbol>().Single();
            var native = sibling with { CompleteExtent = true };
            var findings = MethodParity.Compare(aliases.Align(native), 0, candidatePe, member, null, Reports.Policy(null), null, (_, _) => false);
            Assert.DoesNotContain(findings, f => f.Code == "CALLEE_MISSING");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequireOneExplicitInterfaceStateMachineOwner(bool overloaded)
    {
        IAssemblySymbol Assembly(string extra) => Type(Emit("Sample", $$"""
            using System.Threading.Tasks;
            interface IRunner { Task Run(int n); {{(overloaded ? "Task Run(string s);" : "")}} }
            class Sample : IRunner {
                {{extra}}
                async Task IRunner.Run(int n) { await Task.Yield(); }
                {{(overloaded ? "Task IRunner.Run(string s) => Task.CompletedTask;" : "")}}
            }
            """)).ContainingAssembly;
        Dictionary<string, string> aliases = [];
        const string owner = "Sample+<IRunner-Run>d__0";
        GeneratedAliases.ResolveStateMachineAliases([owner], Assembly("static void Extra() {}"), aliases, Assembly(""));
        if (overloaded) Assert.Empty(aliases);
        else Assert.Equal("Sample+<IRunner-Run>d__1", aliases[owner]);
    }

    [Fact]
    public void RejectRenumberedMoveNextWhenTheOwnerParameterChanges()
    {
        static IAssemblySymbol Assembly(string parameter) => Type(Emit("Sample", $$"""
            using System.Threading.Tasks;
            class Sample {
                public static async Task Run({{parameter}}) { await Task.Yield(); }
            }
            """)).ContainingAssembly;
        Dictionary<string, string> aliases = [];
        GeneratedAliases.ResolveStateMachineAliases(["Sample+<Run>d__42"], Assembly("string s"), aliases, Assembly("int n"));
        Assert.Empty(aliases);
    }

    [Fact]
    public void DoNotAssignDriftedAsyncOverloadsByBodySimilarity()
    {
        var bytes = Emit("Sample", """
            using System.Threading.Tasks;
            class Sample {
                public static async Task Run(int n) { await Task.Yield(); }
                public static async Task Run(string s) { await Task.Yield(); }
            }
            """);
        Dictionary<string, string> aliases = [];
        var partial = Emit("Sample", """
            using System.Threading.Tasks;
            class Sample {
                public static Task Run(int n) => Task.CompletedTask;
                public static async Task Run(string s) { await Task.Yield(); }
            }
            """);
        GeneratedAliases.ResolveStateMachineAliases(["Sample+<Run>d__42"], Type(partial).ContainingAssembly, aliases, Type(bytes).ContainingAssembly);
        Assert.Empty(aliases);
        using var pe = new PEReader(new MemoryStream(bytes));
        var states = CilFamilies.Read(pe).SelectMany(f => f.Generated).Where(b => b.Kind == "state").ToArray();
        Assert.Equal(2, states.Length);
        var first = states[0];
        var other = states[1] with { Owner = first.Owner, Witnesses = ["field:other"] };
        Assert.Empty(GeneratedPairing.Match([first, other], [first with { Key = "candidate" }]));
    }

    [Fact]
    public void CompareScalarLoadsWithInlineAndReadonlySingles()
    {
        var sample = new BinarySample();
        sample.Image[512] = 0xf3;
        sample.Data(272, 12 << 16);
        sample.Data(0, BitConverter.SingleToInt32Bits(0.2f));
        var native = sample.Root();
        var bytes = Emit("Sample", """
            class Sample {
                static readonly float Scale = 0.2f;
                static readonly float Angle = 90f;
                public static float Read() => Scale;
                public static float Wrong() => Angle;
                public static float Near() => 0.20001f;
            }
            """);
        Assert.Empty(Compare(native, bytes, "Read"));
        Assert.Empty(Compare(native, bytes, "Near"));
        Assert.Contains(Compare(native, bytes, "Wrong"), f => f.Code == "CONST_FLOAT_MISSING" && f.Expected.Contains("0.2f"));
    }

    [Theory]
    [InlineData("public struct Sample { public int Value; }", "No MethodDef row")]
    [InlineData("public class Other {}", "No candidate type matches Sample.")]
    public void KeepConstructorsWithoutEmittedMatchesUnpaired(string source, string issue)
    {
        Native(".ctor", "C3").Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            string output = Path.Combine(root, "work");
            string refs = Path.Combine(AppContext.BaseDirectory, "reference");
            var reference = MetadataReference.CreateFromFile(Path.Combine(refs, "System.Runtime.dll"));
            var tree = CSharpSyntaxTree.ParseText(source);
            Assert.True(CSharpCompilation.Create("Sample", [tree], [reference], Options).Emit(Path.Combine(root, "Sample.dll")).Success);
            Assert.Equal(2, Program.Main(["verify", "--binary", binary, "--metadata", metadata, "--assemblies", root,
                "--reference", refs, "--out", output]));
            var report = Reports.Load<Report>(Path.Combine(output, "needs-review.json"));
            var item = Assert.Single(report.Items, i => i.Method == Small.Key);
            Assert.Contains(item.Unresolved, message => message.Contains(issue));
            Assert.Equal(0, report.Coverage!["paired"]);
            return 0;
        });
    }

    [CatalogTheory]
    [InlineData("class Sample : Component", "META_SERIALIZED_FIELD_ORDER")]
    [InlineData("class Sample : UnityEngine.ScriptableObject", "META_SERIALIZED_FIELD_ORDER")]
    [InlineData("[System.Serializable] struct Sample", "META_SERIALIZED_FIELD_ORDER")]
    public void CompareOnlyUnitySerializedFieldsInMetadataOrder(string declaration, string code)
    {
        const string first = "public int Z;";
        const string last = "[UnityEngine.SerializeField] private int A; [UnityEngine.SerializeReference] object Node;";
        const string ignored = """
            public static int Static; public readonly int ReadOnly; int Private;
            [System.NonSerialized] public int Runtime; public int[,] Grid; public System.Action Callback;
            public System.Collections.Generic.Dictionary<int, int> Map;
            """;
        INamedTypeSymbol Build(string fields, string? header = null) => Type(Emit("Sample", $$"""
            namespace UnityEngine {
                public class MonoBehaviour {} public class ScriptableObject {}
                public class SerializeField : System.Attribute {} public class SerializeReference : System.Attribute {}
            }
            class Component : UnityEngine.MonoBehaviour {}
            {{header ?? declaration}} { {{fields}} }
            """));
        var before = Build(first + ignored + last);
        Assert.Empty(TypeParity.Compare("key", before, Build(ignored + first + last)));
        var change = Assert.Single(TypeParity.Compare("key", before, Build(last + ignored + first)));
        Assert.Equal(code, change.Code);
        Assert.Equal("A, Node, Z", change.Actual);
        Assert.Empty(TypeParity.Compare("key", Build(first + last, "class Sample"), Build(last + first, "class Sample")));
    }

    [Theory]
    [InlineData("Vector3", "Color")]
    [InlineData("Vector3[]", "List<Color>")]
    public void CompareNativeUnityFieldsWithoutSerializableAttributes(string point, string tint)
    {
        INamedTypeSymbol Build(string fields) => Type(Emit("Sample", $$"""
            using System.Collections.Generic;
            using UnityEngine;
            namespace UnityEngine {
                public class MonoBehaviour {}
                public struct Vector3 {}
                public struct Color {}
            }
            class Sample : MonoBehaviour { {{fields}} }
            """));
        string position = $"public {point} Position;";
        string color = $"public {tint} Tint;";
        var change = Assert.Single(TypeParity.Compare("key", Build(position + color), Build(color + position)));
        Assert.Equal("META_SERIALIZED_FIELD_ORDER", change.Code);
        Assert.Equal("Tint, Position", change.Actual);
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
        Assert.Empty(TypeParity.Compare("key", before, unaliased));
    }

    [Fact]
    public void ReportOwnerAndFieldWithoutAssemblyQualifications()
    {
        const string attribute = "namespace UnityEngine { public class SerializeField : System.Attribute {} }";
        var before = Type(Emit("Sample", attribute + """
            [System.Serializable] public class Sample {
                [UnityEngine.SerializeField] public global::System.Collections.Generic.List<int[,]> Values;
                public string Title;
            }
            """));
        var after = Type(Emit("Sample", attribute + """
            public class Sample { public System.Collections.Generic.List<int[]> Values; }
            """));
        var findings = TypeParity.Compare("key", before, after);
        Assert.Contains(findings, f => f.Code == "META_FIELD_TYPE" && f.Expected == "Sample::Values: System.Collections.Generic.List`1<System.Int32[,]>");
        Assert.Contains(findings, f => f.Code == "META_FIELD_TYPE" && f.Expected == "Sample::Title: System.String" && f.Actual == "absent");
        Assert.Contains(findings, f => f.Code == "META_SERIALIZE_FIELD" && f.Expected.StartsWith("Sample::Values: "));
        Assert.Contains(findings, f => f.Code == "META_SERIALIZABLE" && f.Expected == "Sample: True");
    }

    [Fact]
    public void DistinguishNestedTypesFromNamespaceQualifiedTypes()
    {
        const string field = "public class Sample { public Group.Item Value; }";
        var nested = Type(Emit("Sample", "public class Group { public class Item {} }" + field));
        var qualified = Type(Emit("Sample", "namespace Group { public class Item {} }" + field));
        var finding = Assert.Single(TypeParity.Compare("key", nested, qualified));
        Assert.Equal("META_FIELD_TYPE", finding.Code);
        Assert.Equal("Sample::Value: Group+Item", finding.Expected);
        Assert.Equal("Group.Item", finding.Actual);
    }

    [Fact]
    public void IgnoreAssemblyQualificationsOnlyForFieldTypesNotCalls()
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
        Assert.Empty(TypeParity.Compare("key", before, after));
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

    [Fact]
    public void RequireMatchingRawNullEvidenceAndKeepUnsafeKeysHigh()
    {
        var bytes = Emit("Sample", """
            using System.Collections.Generic;
            namespace UnityEngine { public class Object { public string Key; } }
            public class Sample {
                Dictionary<string, int> map;
                HashSet<string> set;
                string Read(UnityEngine.Object item) => item?.Key;
                bool Contains(UnityEngine.Object item) => map.ContainsKey(item?.Key);
                int Lookup(UnityEngine.Object item) => map[item?.Key];
                void Write(UnityEngine.Object item) => map[item?.Key] = 1;
                string SaveKey(UnityEngine.Object item) { string key; map.TryGetValue(key = item?.Key, out _); return key; }
                int SaveValue(UnityEngine.Object item) { int last; map[item?.Key] = (last = 1); return last; }
                int Value() => 1;
                void Computed(UnityEngine.Object item) => map[item?.Key] = Value();
                bool Test(UnityEngine.Object item) => set.Contains(item?.Key);
                object Parse(UnityEngine.Object item) => System.Enum.Parse(typeof(System.DayOfWeek), item?.Key);
                bool Fallback(UnityEngine.Object item) => map.ContainsKey(item?.Key ?? "");
                bool Guarded(UnityEngine.Object item) { string key = item?.Key; return key != null && map.ContainsKey(key); }
                bool Other(UnityEngine.Object item) => map.ContainsValue(item?.Key == null ? 1 : 0);
            }
            """);
        const string code = "UNITY_OBJECT_NULL_COALESCING";
        var raw = Body() with { NullBranches = [new(128, "arg0", 130, 132)] };
        foreach (string name in new[] { "Read", "Fallback", "Guarded", "Other" })
            Assert.DoesNotContain(Compare(raw, bytes, name), f => f.Code == code);
        foreach (string name in new[] { "Contains", "Lookup", "Write", "Computed", "Test", "Parse", "SaveKey", "SaveValue" })
            Assert.Contains(Compare(raw, bytes, name), f => f.Code == code && f.Severity == "HIGH" && f.Expected.StartsWith("Non-null"));
        foreach (var op in new[] { "op_Equality", "op_Inequality", "op_Implicit" })
        {
            var aware = raw with { Calls = [new(129, [$"UnityEngine.CoreModule.dll!UnityEngine.Object::{op}(UnityEngine.Object)->System.Boolean"])] };
            Assert.Contains(Compare(aware, bytes, "Read"), f => f.Code == code && f.Severity == "HIGH");
        }
        var different = raw with { NullBranches = [new(128, "arg1", 130, 132)] };
        Assert.Contains(Compare(different, bytes, "Read"), f => f.Code == code && f.Severity == "HIGH");
        var test = new Amd64().Decode(Convert.FromHexString("4885D2"), 128);
        var uncertain = Body() with { Predicates = [new(131, test, Mnemonic.Je, 140, 133, [])] };
        Assert.Contains(Compare(uncertain, bytes, "Read"), f => f.Code == code && f.Severity == "MEDIUM");
        Assert.Contains(Compare(uncertain, bytes, "Contains"), f => f.Code == code && f.Severity == "HIGH");
    }

    [Fact]
    public void ResolveInheritedMembersInReferencedAssemblies()
    {
        var library = MetadataReference.CreateFromImage(Emit("Operations", """
            public class BaseOp { public void Cancel() {} }
            public class DerivedOp<T> : BaseOp {}
            """));
        var bytes = Emit("Sample", "class Sample { void Run(DerivedOp<int> op) => op.Cancel(); }", library);
        var native = Body() with { Calls = [new(128, ["Operations.dll!DerivedOp`1<System.Int32>::Cancel()->System.Void"]) {
            Result = new("System.Void", Register.None, false, null)
        }] };
        var options = Reports.Policy(null) with { CriticalCalls = ["Operations.dll!BaseOp::Cancel()->System.Void"] };
        Assert.DoesNotContain(Compare(native, bytes, "Run", options, library), f => f.Code is "CALLEE_MISSING" or "EXTRA_CRITICAL_CALL");
    }

    [Theory]
    [InlineData("Called", "cgt.un")]
    [InlineData("Merged", "ceq")]
    public void KeepUnityLifetimeChecksHighForUntrackedFieldReceivers(string method, string comparison)
    {
        var bytes = Emit("Sample", """
            namespace UnityEngine { public class Object {} }
            public class Sample {
                UnityEngine.Object left;
                Sample GetSelf() => this;
                bool Called() => (object)GetSelf().left != null;
                bool Merged(bool flag, Sample other) => (object)(flag ? this : other).left == null;
            }
            """);
        var test = new Amd64().Decode(Convert.FromHexString("4885D2"), 128);
        var raw = Body() with { Predicates = [new(131, test, Mnemonic.Je, 140, 133, [])] };
        var lifetime = raw with { Calls = [new(134, ["Sample.dll!UnityEngine.Object::op_Implicit(UnityEngine.Object)->System.Boolean"]) {
            Arguments = [new(0, "arg0", "UnityEngine.Object", new("receiver", "UnityEngine.Object", Origin: "this.left"))]
        }] };
        foreach (var native in new[] { lifetime, raw with { NullTraps = [new(134, "this.left")] } })
        {
            var finding = Assert.Single(Compare(native, bytes, method), f => f.Code == "UNITY_OBJECT_NULL_COALESCING");
            Assert.Equal("HIGH", finding.Severity);
            Assert.EndsWith(comparison, finding.Actual);
        }
        Assert.Contains(Compare(raw, bytes, method), f => f.Code == "UNITY_OBJECT_NULL_COALESCING" && f.Severity == "MEDIUM");
    }

    [Fact]
    public void MatchRawUnityBranchesByReceiverAndConsumeEachSiteOnce()
    {
        var bytes = Emit("Sample", """
            namespace UnityEngine { public class Object {
                public static implicit operator bool(Object value) => true;
            } }
            public class Sample {
                UnityEngine.Object left, up;
                UnityEngine.Object Pick() => up ? left ?? up : null;
                UnityEngine.Object Twice() => left ?? left ?? up;
                UnityEngine.Object RawOnly() => left ?? up;
                bool NotNull() => (object)left != null;
            }
            """);
        const string code = "UNITY_OBJECT_NULL_COALESCING";
        MethodContract Native(string field) => Body() with {
            NullBranches = [new(128, "this.left", 130, 132)],
            Calls = [new(134, ["Sample.dll!UnityEngine.Object::op_Implicit(UnityEngine.Object)->System.Boolean"]) {
                Arguments = [new(0, "arg0", "UnityEngine.Object", new("receiver", "UnityEngine.Object", Origin: "this." + field))]
            }]
        };
        Assert.DoesNotContain(Compare(Native("up"), bytes, "Pick"), f => f.Code == code);
        Assert.Contains(Compare(Native("left"), bytes, "Pick"), f => f.Code == code && f.Severity == "HIGH");
        Assert.DoesNotContain(Compare(Native("up"), bytes, "NotNull"), f => f.Code == code);
        var equality = Native("up") with { Calls = [new(134, ["Sample.dll!UnityEngine.Object::op_Equality(UnityEngine.Object,UnityEngine.Object)->System.Boolean"]) {
            Arguments = [new(0, "lhs", "UnityEngine.Object", new("receiver", "UnityEngine.Object", Origin: "this.up")),
                new(1, "rhs", "UnityEngine.Object", new("integer", "0"))]
        }] };
        Assert.DoesNotContain(Compare(equality, bytes, "RawOnly"), f => f.Code == code);
        var replaced = equality with { Calls = [equality.Calls[0] with { Arguments = [
            equality.Calls[0].Arguments[0] with { Value = new("receiver", "UnityEngine.Object", Origin: "this.left") },
            equality.Calls[0].Arguments[1]] }] };
        Assert.Contains(Compare(replaced, bytes, "RawOnly"), f => f.Code == code && f.Severity == "HIGH");
        Assert.Single(Compare(Native("up"), bytes, "Twice"), f => f.Code == code && f.Severity == "HIGH");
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

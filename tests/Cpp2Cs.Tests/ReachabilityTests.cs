using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public sealed class ReachabilityTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(dir, true);
    string Json => Path.Combine(dir, "gate.json");
    string Tsv => Path.Combine(dir, "gate.tsv");

    void Build(string name, string source)
    {
        var references = Directory.GetFiles(dir, "*.dll").Append(typeof(object).Assembly.Location).Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        var result = compilation.Emit(Path.Combine(dir, name + ".dll"));
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
    }

    int Run(params string[] options) => Program.Main(["check-reachability", "--dll-dir", dir, "--json", Json, "--tsv", Tsv, .. options]);
    JsonElement Report() => JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Json));

    string Trims(string text)
    {
        string path = Path.Combine(dir, "trims.json");
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void MatchExactKeysAndNamespaceSegmentsOnly()
    {
        const string owner = "Library.dll!Tools.Editor.Panel";
        const string method = owner + "::Show()->System.Void";
        var exact = new ScopeTrim(Method: method);
        Assert.True(exact.Matches(method, owner));
        Assert.False(exact.Matches(owner + "::Show(System.Int32)->System.Void", owner));
        var type = new ScopeTrim(Type: owner);
        Assert.True(type.Matches(method, owner));
        Assert.False(type.Matches("", owner + "+Nested"));
        var prefix = new ScopeTrim(NamespacePrefix: "Tools.Editor");
        Assert.True(prefix.Matches(method, owner));
        Assert.True(prefix.Matches("", "Library.dll!Tools.Editor.Windows.Panel"));
        Assert.False(prefix.Matches("", "Library.dll!Tools.EditorTools.Panel"));
    }

    [Fact]
    public void AcceptExactLocalFunctionStateMachineSelectors()
    {
        static ScopeTrims Load(string name)
        {
            string type = "Library.dll!Demo.Worker+" + name;
            return ScopeTrims.Load(JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                trims = new object[] { new { type }, new { method = type + "::MoveNext()->System.Void" } }
            }));
        }

        Assert.Equal(2, Load("<<RunAsync>g__Watch|0>d").Trims.Length);
        Assert.Equal(2, Load("<<RunAsync>g__Watch|1_0>d").Trims.Length);
        foreach (string local in new[] { "*|0", "Watch?|0", "Watch |0", "|0", "Watch|", "Watch|0_", "Watch|0|1" })
            Assert.Throws<InvalidDataException>(() => Load($"<<RunAsync>g__{local}>d"));
    }

    [Fact]
    public void KeepTrimmedWitnessesAndBlockUnmatchedOverloads()
    {
        Build("Library", """
            namespace Tools.Editor.Windows { public class View { void Open() => throw new System.NotSupportedException(); } }
            public class Widget { public static void Run() => throw new System.NotImplementedException(); }
            """);
        Build("Assembly-CSharp", """
            class Entry {
                void Start() => Widget.Run();
                void Run() => throw new System.NotImplementedException();
                void Run(int id) => throw new System.NotImplementedException();
            }
            """);
        Assert.Equal(2, Run());
        Assert.False(Report().TryGetProperty("scope_trimmed", out _));
        Assert.False(Report().GetProperty("counts").TryGetProperty("not_implemented_throws", out _));
        Assert.Equal("bucket\tmethod\tpath", File.ReadLines(Tsv).First());
        string path = Trims("""
            {"schemaVersion":1,"trims":[
              {"type":"Library.dll!Widget","reason":"Optional component"},
              {"namespacePrefix":"Tools.Editor"},
              {"method":"Assembly-CSharp.dll!Entry::Run()->System.Void"}
            ]}
            """);
        Assert.Equal(2, Run("--scope-trims", path));
        var report = Report();
        Assert.Equal(Reports.Hash(File.ReadAllBytes(path)), report.GetProperty("input").GetProperty("scopeTrimsSha256").GetString());
        Assert.Equal(3, report.GetProperty("counts").GetProperty("scope_trimmed").GetInt32());
        var blocked = Assert.Single(report.GetProperty("items").EnumerateArray());
        Assert.Equal("Assembly-CSharp.dll!Entry::Run(System.Int32)->System.Void", blocked.GetProperty("method").GetString());
        var trimmed = report.GetProperty("scope_trimmed").EnumerateArray().ToArray();
        Assert.Contains(trimmed, i => i.GetProperty("originalBucket").GetString() == "third_party_uncalled_roots");
        var widget = Assert.Single(trimmed, i => i.GetProperty("method").GetString()!.Contains("Widget::Run"));
        Assert.Equal("Optional component", widget.GetProperty("rule").GetProperty("reason").GetString());
        Assert.Equal(2, widget.GetProperty("path").GetArrayLength());
        Assert.Contains("scope_trimmed\tLibrary.dll!Widget::Run()", File.ReadAllText(Tsv));
        Assert.Contains("game_reachable_unrecovered\tOptional component", File.ReadAllText(Tsv));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"schemaVersion":2,"trims":[]}""")]
    [InlineData("""{"schemaVersion":1,"trims":[null]}""")]
    [InlineData("""{"schemaVersion":1,"trims":[{"typo":"Library.dll!View"}]}""")]
    [InlineData("""{"schemaVersion":1,"trims":[{"type":"Library.dll!View","namespacePrefix":"Tools"}]}""")]
    [InlineData("""{"schemaVersion":1,"trims":[{"namespacePrefix":""}]}""")]
    [InlineData("""{"schemaVersion":1,"trims":[{"method":"Run"}]}""")]
    [InlineData("""{"schemaVersion":1,"trims":[{"type":"Library.dll!View","reason":42}]}""")]
    public void RejectMalformedTrimRules(string manifest)
    {
        Build("Assembly-CSharp", "class Entry {}");
        Assert.Equal(1, Run("--scope-trims", Trims(manifest)));
        Assert.False(File.Exists(Json));
    }

    [Fact]
    public void RejectDuplicateSelectorsEvenWhenReasonsDiffer()
    {
        string path = Trims("""
            {"schemaVersion":1,"trims":[{"namespacePrefix":"Tools"},{"namespacePrefix":"Tools","reason":"Editor"}]}
            """);
        var error = Assert.Throws<InvalidDataException>(() => ScopeTrims.Load(File.ReadAllBytes(path)));
        Assert.Contains("Duplicate --scope-trims selector", error.Message);
        Assert.Equal(1, Run("--scope-trims", path));
    }

    [Theory]
    [InlineData("throw new NotImplementedException { Source = GetSource() };")]
    [InlineData("throw (flag ? (Exception)new NotSupportedException() : new NotImplementedException());")]
    [InlineData("throw new PendingFeature();")]
    [InlineData("throw new PendingFeature { Id = 3 };")]
    [InlineData("throw error;")]
    public void ZeroNieFollowsThrownObjectsAcrossBranchesInitializersAndBaseClasses(string statement)
    {
        Build("Support", """
            public class Unfinished : System.NotImplementedException {}
            public class PendingFeature : Unfinished { public int Id; }
            """);
        Build("Library", $$"""
            using System;
            class Worker {
                string GetSource() => "worker";
                void Run(bool flag, PendingFeature error) { {{statement}} }
            }
            """);
        Build("Assembly-CSharp", "class Entry {}");
        Assert.Equal(0, Run());
        var rows = File.ReadAllText(Tsv);
        Assert.Equal(2, Run("--zero-nie"));
        var method = Assert.Single(Report().GetProperty("not_implemented_throws").EnumerateArray());
        Assert.Contains("Worker::Run(", method.GetString());
        Assert.Equal(rows, File.ReadAllText(Tsv));
    }

    [Fact]
    public void ZeroNieSeparatesUnsupportedSubclassesAndInitializerArgumentsFromThrownObjects()
    {
        Build("Library", """
            using System;
            class Guard : NotSupportedException {}
            class PlatformGuard : PlatformNotSupportedException {}
            class Worker {
                void Read() => throw new Guard { Source = new NotImplementedException().Message };
                void Run() => throw new PlatformGuard();
            }
            """);
        Build("Assembly-CSharp", "class Entry {}");
        Assert.Equal(0, Run("--zero-nie"));
        Assert.Empty(Report().GetProperty("not_implemented_throws").EnumerateArray());
        Assert.Equal(2, Report().GetProperty("not_supported_throws").GetArrayLength());
    }

    [Fact]
    public void ZeroNieSkipsFrameworkAndEngineThrowsButChecksUncalledProjectLibraries()
    {
        const string source = "class Worker { void Run() => throw new System.NotImplementedException(); }";
        Build("Assembly-CSharp", "class Entry {}");
        Build("System.Fake", source);
        Build("UnityEngine.Fake", source);
        Assert.Equal(0, Run("--zero-nie"));
        Assert.Equal(2, Report().GetProperty("counts").GetProperty("third_party_uncalled_roots").GetInt32());

        Build("UnityTools", source);
        Assert.Equal(2, Run("--zero-nie"));
        var method = Assert.Single(Report().GetProperty("not_implemented_throws").EnumerateArray());
        Assert.Equal("UnityTools.dll!Worker::Run()->System.Void", method.GetString());
    }

    [Fact]
    public void ZeroNieCountsThrowsEvenOutsideTheGraphButNotConstructionOrUnsupportedGuards()
    {
        Build("Library", """
            using System;
            class Worker {
                void Read(NotImplementedException error) => throw error;
                void Run(bool ready) {
                    if (!ready) throw new NotImplementedException("pending");
                    throw new NotSupportedException();
                }
                Exception Make() => new NotImplementedException();
            }
            """);
        Build("Assembly-CSharp", "class Entry {}");
        Assert.Equal(0, Run());
        Assert.Equal(2, Run("--zero-nie"));
        var report = Report();
        Assert.Equal(2, report.GetProperty("counts").GetProperty("not_implemented_throws").GetInt32());
        Assert.DoesNotContain(report.GetProperty("not_implemented_throws").EnumerateArray(), m => m.GetString()!.Contains("Make"));
        Assert.Contains("::Run(", Assert.Single(report.GetProperty("not_supported_throws").EnumerateArray()).GetString());
    }

    [Fact]
    public void ZeroNieAcceptsANativeUnsupportedGuard()
    {
        Build("Sample", "public static class DoubleConstReturnSample { public static double Read() => throw new System.NotSupportedException(); }");
        Assert.Equal(0, NativeThrow("NotSupportedException", "always").Files((binary, metadata) =>
            Run("--binary", binary, "--metadata", metadata, "--game-assemblies", "Sample", "--zero-nie")));
        Assert.Equal(0, Report().GetProperty("counts").GetProperty("not_implemented_throws").GetInt32());
        Assert.Equal(1, Report().GetProperty("counts").GetProperty("native_intentional").GetInt32());
    }

    const string Guid = "abcdef1234567890abcdef1234567890";
    string Project => Path.Combine(dir, "Project");

    void Asset(string name, string text)
    {
        string path = Path.Combine(Project, "Assets", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void LabelEditorAndTestTargetsWithoutChangingTheGate()
    {
        Build("UnityEditor.Tools", "public class Tool { public static void Run() => throw new System.NotImplementedException(); }");
        Build("Framework", "namespace UnityEngine.TestTools { public class Test { public static void Run() => throw new System.NotImplementedException(); } }");
        Build("Assembly-CSharp", "class Sample { void Start() { Tool.Run(); UnityEngine.TestTools.Test.Run(); } }");
        var previous = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            Assert.Equal(2, Run());
        }
        finally { Console.SetOut(previous); }
        Assert.Equal(2, output.ToString().Split("[editor/test-framework]").Length - 1);
        Assert.Equal(2, Report().GetProperty("counts").GetProperty("game_reachable_unrecovered").GetInt32());
        Assert.DoesNotContain("editor/test-framework", File.ReadAllText(Tsv));
    }

    [Fact]
    public void PromoteOnlyMountedMiddlewareAndFollowInheritedCallbacks()
    {
        Build("Assembly-CSharp", "public class GameCore {}");
        Build("ExampleRuntime", """
            namespace UnityEngine { public class MonoBehaviour {} }
            public class BaseEffect : UnityEngine.MonoBehaviour {
                void OnDestroy() => throw new System.NotImplementedException();
                public virtual void Render() {}
            }
            """);
        const string script = """
            namespace Effects;
            public class ExampleExplosion : BaseEffect {
                void Awake() => Initialize();
                void Initialize() => throw new System.NotImplementedException();
                public override void Render() => throw new System.NotImplementedException();
                void Unused() => throw new System.NotImplementedException();
            }
            class OtherEffect { void Awake() => throw new System.NotImplementedException(); }
            """;
        Build("ExampleMiddleware", script);
        Build("ExampleOther", "namespace Effects; public class ExampleExplosion { void Start() => throw new System.NotImplementedException(); }");
        Asset("Effects/Effects.asmdef", """{"name":"ExampleMiddleware"}""");
        Asset("Effects/Scripts/ExampleExplosion.cs", script);
        Asset("Effects/Scripts/ExampleExplosion.cs.meta", $"guid: {Guid}");
        Asset("Effects/Example.prefab", $"MonoBehaviour:\n  m_Script: {{fileID: 11500000, guid: {Guid.ToUpperInvariant()}, type: 3}}");
        Assert.Equal(0, Run());
        Assert.Equal(6, Report().GetProperty("counts").GetProperty("third_party_uncalled_roots").GetInt32());
        Assert.Equal(2, Run("--project", Project));
        var reachable = Report().GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("bucket").GetString() == "game_reachable_unrecovered").ToArray();
        Assert.Equal(3, reachable.Length);
        Assert.All(reachable, i => Assert.Equal("asset:Assets/Effects/Example.prefab", i.GetProperty("path")[0].GetString()));
        var path = reachable.Single(i => i.GetProperty("method").GetString()!.Contains("::Initialize")).GetProperty("path");
        Assert.Contains("ExampleMiddleware.dll!Effects.ExampleExplosion::Awake()", path[1].GetString());
        Assert.Contains(reachable, i => i.GetProperty("method").GetString()!.Contains("ExampleRuntime.dll!BaseEffect::OnDestroy"));
        Assert.Contains(reachable, i => i.GetProperty("method").GetString()!.Contains("::Render"));
        Assert.Contains("asset:Assets/Effects/Example.prefab => ", File.ReadAllText(Tsv));
    }

    [Fact]
    public void MatchPluginByFileIdAndBindLocalPersistentCallByMode()
    {
        Build("Assembly-CSharp", "public class GameCore {}");
        Build("ExampleMiddleware", """
            namespace Example;
            public class ExampleTrack {
                void CreateTrackMixer() => throw new System.NotImplementedException();
                public void Play(int id) => throw new System.NotImplementedException();
                public void Play() => throw new System.NotImplementedException();
            }
            public class OtherTrack { void Awake() => throw new System.NotImplementedException(); }
            """);
        Asset("ExampleMiddleware.dll.meta", $"guid: {Guid}");
        int id = Assets.ScriptFileId.For("Example", "ExampleTrack");
        Asset("Example.playable", $$"""
            --- !u!114 &20
            MonoBehaviour:
              m_Script: {guid: {{Guid}}, fileID: {{id}}, type: 3}
            --- !u!114 &30
            MonoBehaviour:
              m_Event:
                m_PersistentCalls:
                  m_Calls:
                  - m_Target: {fileID: 20}
                    m_MethodName: Play
                    m_Mode: 3
                  - m_Target: {fileID: 20}
                    m_MethodName: Play
                    m_Mode: 0
            """);
        Assert.Equal(2, Run("--project", Project));
        var items = Report().GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("bucket").GetString() == "game_reachable_unrecovered");
        Assert.Single(Report().GetProperty("ambiguous_listeners").EnumerateArray());
        Assert.Equal(["CreateTrackMixer()", "Play(System.Int32)"], items.Select(i => i.GetProperty("method").GetString()!.Split("::")[1].Split("->")[0]));
    }

    [Fact]
    public void RequireAnUnambiguousScriptButAcceptAnAssemblyQualifiedListener()
    {
        Build("Assembly-CSharp", "public class GameCore {}");
        const string script = """
            public struct ExampleReceiver {
                void OnEnable() => throw new System.NotImplementedException();
                public static void Notify() => throw new System.NotImplementedException();
            }
            """;
        Build("ExampleFirst", script);
        Build("ExampleSecond", script);
        Asset("ExampleReceiver.cs", script);
        Asset("ExampleReceiver.cs.meta", $"guid: {Guid}");
        Asset("Example.asset", $$"""
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{Guid}}}
              m_Event:
                m_PersistentCalls:
                  m_Calls:
                  - m_Target: {fileID: 0}
                    m_TargetAssemblyTypeName: ExampleReceiver, ExampleSecond
                    m_MethodName: Notify
                    m_Mode: 1
            """);
        Assert.Equal(2, Run("--project", Project));
        var item = Assert.Single(Report().GetProperty("items").EnumerateArray(),
            i => i.GetProperty("bucket").GetString() == "game_reachable_unrecovered");
        Assert.Equal("ExampleSecond.dll!ExampleReceiver::Notify()->System.Void", item.GetProperty("method").GetString());
    }

    [Fact]
    public void IgnoreNullAndCommentedMountsThenSeedAssetConstructors()
    {
        Build("Assembly-CSharp", "public class GameCore {}");
        const string script = """
            public class ExampleData {
                public ExampleData() => throw new System.NotImplementedException();
                static ExampleData() => throw new System.NotImplementedException();
                void OnAfterDeserialize() => throw new System.NotImplementedException();
            }
            """;
        Build("ExampleMiddleware", script);
        Asset("ExampleData.cs", script);
        Asset("ExampleData.cs.meta", $"guid: {Guid}");
        Asset("Example.asset", $"m_Script: {{fileID: 0, guid: {Guid}}}\n# m_Script: {{fileID: 11500000, guid: {Guid}}}");
        Assert.Equal(0, Run("--project", Project));
        Asset("Example.asset", $"m_Script: {{fileID: 11500000, guid: {Guid}}}");
        Assert.Equal(2, Run("--project", Project));
        Assert.Equal(3, Report().GetProperty("counts").GetProperty("game_reachable_unrecovered").GetInt32());
        Assert.Equal(1, Run("--project", Path.Combine(Project, "Assets")));
    }

    [Theory]
    [InlineData("Items(3)", 0)]
    [InlineData("other", 2)]
    [InlineData("flag ? other : Items(3)", 2)]
    [InlineData("Maybe(flag, other)", 2)]
    public void NarrowOnlyProvenIteratorReceivers(string expression, int status)
    {
        Build("Collections", """
            using System.Collections;
            public class FakeCollection : IEnumerable {
                public IEnumerator GetEnumerator() => throw new System.NotImplementedException();
            }
            """);
        Build("GameCore", $$"""
            using System.Collections;
            class Runner {
                static IEnumerable Items(int count) { yield return count; }
                static IEnumerable Maybe(bool flag, IEnumerable other) => flag ? new object[0] : other;
                void Run(bool flag, IEnumerable other) {
                    foreach (object item in Items(1)) {}
                    foreach (object item in ({{expression}})) {}
                }
            }
            """);
        Assert.Equal(status, Run("--game-assemblies", "GameCore"));
        var stub = Assert.Single(Report().GetProperty("items").EnumerateArray());
        Assert.Equal(status == 0 ? "third_party_uncalled_roots" : "game_reachable_unrecovered", stub.GetProperty("bucket").GetString());
        Assert.Contains("FakeCollection::GetEnumerator", stub.GetProperty("method").GetString());
        Assert.Equal(2, Run("--game-assemblies", "GameCore,Collections"));
    }

    [Fact]
    public void KeepUnknownGameEnumerationAndOverridableFactories()
    {
        Build("Collections", """
            using System.Collections;
            public class FakeCollection : IEnumerable {
                public IEnumerator GetEnumerator() => throw new System.NotImplementedException();
            }
            public class Factory {
                public virtual IEnumerable Make() { yield return 0; }
            }
            """);
        Build("GameCore", """
            using System.Collections;
            class Runner : IEnumerable {
                public IEnumerator GetEnumerator() => throw new System.NotImplementedException();
                void Run(IEnumerable items) => items.GetEnumerator();
            }
            """);
        Build("Other", "class Worker { void Run(Factory f) => f.Make().GetEnumerator(); }");
        foreach (string game in new[] { "GameCore", "Other" })
        {
            Assert.Equal(2, Run("--game-assemblies", game));
            Assert.Equal(2, Report().GetProperty("counts").GetProperty("game_reachable_unrecovered").GetInt32());
        }
    }

    [Fact]
    public void KeepAllConcreteReturnTargetsIncludingExplicitImplementations()
    {
        Build("Collections", """
            public interface IWorker { void Run(); }
            class First : IWorker { public void Run() {} }
            class Second : IWorker { void IWorker.Run() => throw new System.NotImplementedException(); }
            class Other : IWorker { public void Run() => throw new System.NotImplementedException(); }
            public class Factory {
                public static IWorker Make(bool flag) {
                    if (flag) return new First();
                    return new Second();
                }
            }
            """);
        Build("GameCore", "class Runner { void Start(bool flag) => Factory.Make(flag).Run(); }");
        Assert.Equal(2, Run("--game-assemblies", "GameCore"));
        var item = Assert.Single(Report().GetProperty("items").EnumerateArray(), i => i.GetProperty("bucket").GetString() == "game_reachable_unrecovered");
        Assert.Contains("Second::IWorker.Run", item.GetProperty("method").GetString());
    }

    [Theory]
    [InlineData("UnityEngine.UI", "UnityEngine.UI.Collections", 0)]
    [InlineData("Unity.TextMeshPro", "TMPro", 0)]
    [InlineData("UnityEngine.UI", "Example", 2)]
    [InlineData("Collections", "UnityEngine.UI.Collections", 2)]
    public void RequireNativeAbsenceAndPackageIdentityForStockEnumerator(string assembly, string space, int status)
    {
        Build(assembly, $$"""
            using System.Collections;
            namespace {{space}};
            public class IndexedSet<T> : IEnumerable {
                public IEnumerator GetEnumerator() => throw new System.NotImplementedException();
            }
            """);
        Build("GameCore", "class Runner { void Run(System.Collections.IEnumerable items) => items.GetEnumerator(); }");
        Assert.Equal(2, Run("--game-assemblies", "GameCore"));
        new BinarySample().Files((binary, metadata) =>
        {
            string[] pair = ["--binary", binary, "--metadata", metadata];
            Assert.Equal(status, Run(["--game-assemblies", "GameCore", .. pair]));
            Assert.Equal(status == 0 ? 0 : 1, Report().GetProperty("items").GetArrayLength());
            Assert.Equal(2, Run(["--game-assemblies", "GameCore", "--strict-third-party", .. pair]));
            Assert.Equal(2, Run(["--game-assemblies", "GameCore," + assembly, .. pair]));
            return 0;
        });
    }

    [Fact]
    public void KeepModifiedPackageEnumerator()
    {
        Build("UnityEngine.UI", """
            using System.Collections;
            namespace UnityEngine.UI.Collections;
            public class IndexedSet<T> : IEnumerable {
                public IEnumerator GetEnumerator() => throw new System.NotImplementedException("modified");
            }
            """);
        Build("GameCore", "class Runner { void Run(System.Collections.IEnumerable items) => items.GetEnumerator(); }");
        new BinarySample().Files((binary, metadata) =>
        {
            Assert.Equal(2, Run("--game-assemblies", "GameCore", "--binary", binary, "--metadata", metadata));
            return 0;
        });
    }

    [Fact]
    public void TraverseCrossAssemblyCallsAndDispatchWithoutMergingOverloads()
    {
        Build("ExampleRuntime", """
            using System;
            public interface IAction { void Run(); }
            public abstract class BaseAction { public abstract void Apply(); }
            public class Decoder<T> {
                public static void Read(T value) => throw new NotImplementedException("missing");
                public static void Read() => throw new NotImplementedException();
            }
            """);
        Build("ExampleMiddleware", """
            using System;
            public class ExampleFsmAction : BaseAction, IAction {
                void IAction.Run() => throw new NotImplementedException();
                public override void Apply() => throw new NotImplementedException();
                public static void Dispatch() { Slow(); Decoder<int>.Read(42); }
                static void Slow() { Dispatch(); Decoder<int>.Read(0); }
                public static void Callback() => throw new NotImplementedException();
                public static void Ignored() => throw new NotSupportedException();
            }
            """);
        Build("GameCore", """
            public class Entry {
                void Start(IAction action, BaseAction other) { action.Run(); other.Apply(); ExampleFsmAction.Dispatch(); }
                System.Action Bind() => ExampleFsmAction.Callback;
            }
            """);
        Assert.Equal(2, Run("--game-assemblies", "GameCore.dll"));
        var report = Report();
        Assert.Equal(4, report.GetProperty("counts").GetProperty("game_reachable_unrecovered").GetInt32());
        var items = report.GetProperty("items").EnumerateArray().ToArray();
        var path = items.Single(i => i.GetProperty("method").GetString()!.Contains("::Read(!0)")).GetProperty("path");
        Assert.Equal(3, path.GetArrayLength());
        Assert.StartsWith("GameCore.dll!Entry::Start", path[0].GetString());
        Assert.Contains("::Dispatch", path[1].GetString());
        Assert.Contains("third_party_uncalled_roots\tExampleRuntime.dll!Decoder`1::Read()", File.ReadAllText(Tsv));
        Assert.Equal(2, Run("--game-assemblies", "GameCore,ExampleMiddleware", "--game-assemblies", "ExampleRuntime"));
        Assert.Equal(6, Report().GetProperty("counts").GetProperty("game_reachable_unrecovered").GetInt32());
    }

    [Fact]
    public void BlockRuntimeHooksAndKeepSecondaryRootsSeparate()
    {
        Build("Assembly-CSharp", "public class GameCore { }");
        Build("ExampleRuntime", """
            using System;
            namespace UnityEngine { class RuntimeInitializeOnLoadMethodAttribute : Attribute {} }
            public class Hooks {
                public Hooks() => throw new NotImplementedException();
                static Hooks() => throw new NotImplementedException();
                public virtual void OnEvent() => throw new NotImplementedException();
                void OnTriggerEnter() => Handler();
                void Handler() => throw new NotImplementedException();
                [UnityEngine.RuntimeInitializeOnLoadMethod] static void Boot() => throw new NotImplementedException();
                void Disconnected() => throw new NotImplementedException();
                void OnPointerEnter(NotImplementedException error) => throw error;
            }
            """);
        Assert.Equal(2, Run());
        var all = Report().GetProperty("items").EnumerateArray().ToArray();
        var items = all.Where(i => i.GetProperty("bucket").GetString() == "third_party_uncalled_roots").ToArray();
        Assert.Equal(5, items.Length);
        var blocking = all.Where(i => i.GetProperty("bucket").GetString() == "game_reachable_unrecovered");
        Assert.Equal([".cctor", "Boot"], blocking.Select(i => i.GetProperty("method").GetString()!.Split("::")[1].Split('(')[0]));
        Assert.Single(items, i => i.GetProperty("path").GetArrayLength() == 0);
        Assert.Contains("OnTriggerEnter", items.Single(i => i.GetProperty("path").GetArrayLength() == 2).GetProperty("path")[0].GetString());
        Assert.Equal(2, Run("--strict-third-party"));
        Assert.Equal(1, Run("--game-assemblies", "Missing"));
        Assert.Equal(1, Run("--binary", "image"));
        Assert.Equal(1, Program.Main(["check-reachability", "--dll-dir", dir, "--json", "--tsv", Tsv]));
    }

    [Theory]
    [InlineData("""
        switch (kind) {
            case 0: return value + 1;
            case 1: return value * 2;
            case 2: return value - 1;
            case 3: return -value;
            default: throw new System.NotImplementedException("unknown kind");
        }
        """)]
    [InlineData("""
        IEnumerable<int> values = new[] { value, kind };
        foreach (int item in values)
            if (item > 0) return item * 2;
        throw new System.NotImplementedException();
        """)]
    [InlineData("""
        IEnumerable<int> values = new[] { value, kind };
        int sum = 0;
        foreach (int item in values) {
            if (item < 0) throw new System.NotImplementedException();
            sum += item;
        }
        return sum;
        """)]
    [InlineData("""
        using (var stream = new System.IO.MemoryStream()) {
            if (kind != 0) throw new System.NotImplementedException();
            stream.WriteByte((byte)value);
            return (int)stream.Length;
        }
        """)]
    public void ExcludeOnlyImplementedThirdPartyFallbacksWithNativeInputs(string body)
    {
        Build("ThirdParty", $$"""
            using System.Collections.Generic;
            namespace Vendor;
            public static class Emitter {
                public static int Emit(int kind, int value) {
                    {{body}}
                }
            }
            """);
        Build("GameCore", "class Entry { int Run(int kind) => Vendor.Emitter.Emit(kind, 10); }");
        Assert.Equal(2, Run("--game-assemblies", "GameCore"));
        new BinarySample().Files((binary, metadata) =>
        {
            string[] pair = ["--binary", binary, "--metadata", metadata];
            var previous = Console.Out;
            using var output = new StringWriter();
            try
            {
                Console.SetOut(output);
                Assert.Equal(0, Run(["--game-assemblies", "GameCore", .. pair]));
            }
            finally { Console.SetOut(previous); }
            Assert.Contains("[third-party-defensive] GameCore.dll!Entry::Run(System.Int32)->System.Int32 => " +
                "ThirdParty.dll!Vendor.Emitter::Emit(System.Int32,System.Int32)->System.Int32", output.ToString().Split(Environment.NewLine));
            var report = Report();
            Assert.Empty(report.GetProperty("items").EnumerateArray());
            Assert.Single(report.GetProperty("third_party_defensive").EnumerateArray());
            Assert.Equal(0, report.GetProperty("counts").GetProperty("native_intentional").GetInt32());
            Assert.DoesNotContain("::Emit", File.ReadAllText(Tsv));

            Assert.Equal(2, Run(["--game-assemblies", "GameCore", "--strict-third-party", .. pair]));
            var item = Assert.Single(Report().GetProperty("items").EnumerateArray());
            Assert.Equal("game_reachable_unrecovered", item.GetProperty("bucket").GetString());
            Assert.Equal(2, item.GetProperty("path").GetArrayLength());

            Assert.Equal(2, Run(["--game-assemblies", "GameCore,ThirdParty", .. pair]));
            Assert.Equal("game_reachable_unrecovered", Report().GetProperty("items")[0].GetProperty("bucket").GetString());
            return 0;
        });
    }

    [Theory]
    [InlineData("int", "if (kind == 0) return 0;", 2)]
    [InlineData("int", "if (kind == 0) return 0; if (kind == 1) return 10;", 0)]
    [InlineData("int", "if (kind > 0) return kind.ToString().Length;", 0)]
    [InlineData("string", "if (kind == 0) return \"first\"; if (kind == 1) return \"second\";", 0)]
    public void DistinguishASingleGuardFromAResultMappingOrCall(string result, string cases, int status)
    {
        Build("ThirdParty", $$"""
            public class Emitter {
                public static {{result}} Emit(int kind) {
                    {{cases}}
                    throw new System.NotImplementedException();
                }
            }
            """);
        Build("Assembly-CSharp", $"class Entry {{ {result} Run(int kind) => Emitter.Emit(kind); }}");
        Assert.Equal(status, new BinarySample().Files((binary, metadata) => Run("--binary", binary, "--metadata", metadata)));
    }

    [Theory]
    [InlineData("throw new System.NotImplementedException();")]
    [InlineData("throw new System.NotImplementedException(\"missing\");")]
    [InlineData("if (value == null) return; throw new System.NotImplementedException();")]
    [InlineData("if (string.IsNullOrEmpty(value)) return; throw new System.NotImplementedException(value.Trim());")]
    [InlineData("if (value == null) throw new System.NotImplementedException(); if (value.Length > 0) { value.Trim(); return; } " +
        "try { value.ToString(); } catch (System.Exception) { return; }")]
    [InlineData("try { if (value == null) return; throw new System.NotImplementedException(); } finally { Cleanup(); }")]
    [InlineData("try { if (value == null) throw new System.NotImplementedException(); value.Trim(); } " +
        "finally { if (value == null) throw new System.NotImplementedException(); }")]
    [InlineData("try { if (value == null) throw new System.NotImplementedException(); value.Trim(); } " +
        "finally { throw new System.InvalidOperationException(); }")]
    [InlineData("foreach (var item in (System.Collections.Generic.IEnumerable<char>)value) throw new System.NotImplementedException();")]
    public void KeepThirdPartyStubsWithoutAnImplementedReturn(string body)
    {
        Build("ThirdParty", $$"""
            public class Emitter {
                static void Cleanup() {}
                public static void Emit(string value) { {{body}} }
            }
            """);
        Build("Assembly-CSharp", "class Entry { void Run(string value) => Emitter.Emit(value); }");
        Assert.Equal(2, new BinarySample().Files((binary, metadata) => Run("--binary", binary, "--metadata", metadata)));
        Assert.Equal("game_reachable_unrecovered", Assert.Single(Report().GetProperty("items").EnumerateArray()).GetProperty("bucket").GetString());
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void KeepAddedFallbackWhenMetadataHasTheMethodEvenWithoutAnEntry(bool hasEntry, bool genericType, bool genericMethod)
    {
        var sample = new BinarySample();
        bool generic = genericType || genericMethod;
        if (generic)
        {
            sample.Tables[14].AddRange(BinarySample.Words(0, 1, genericMethod ? 1 : 0, 0));
            sample.Tables[12].AddRange(BinarySample.Words(0, sample.Name("TValue"), 65535, 0));
            if (genericType)
            {
                sample.Set(19, 0, sample.Name("DoubleConstReturnSample`1"));
                sample.Set(19, 24, 0);
            }
            else sample.Set(5, 16, 0);
            sample.Data(264, 0, 0, (genericMethod ? 0x1e : 0x13) << 16);
            sample.Set(5, 12, 0);
            sample.Tables[5][30] = 1;
            sample.Tables[10].AddRange(BinarySample.Words(sample.Name("value"), 0x08000001, 0));
        }
        string declaration = genericMethod ? "T Read<T>(T value)" : genericType ? "T Read(T value)" : "double Read()";
        string call = genericMethod ? "Read<double>(1.0)" : genericType ? "Read(1.0)" : "Read()";
        string owner = genericType ? "DoubleConstReturnSample<double>" : "DoubleConstReturnSample";
        Build("Sample", $$"""
            public static class DoubleConstReturnSample{{(genericType ? "<T>" : "")}} {
                public static int Value;
                public static {{declaration}} {
                    if (Value > 0) { Value++; return default; }
                    throw new System.NotImplementedException();
                }
            }
            """);
        Build("Assembly-CSharp", $"class Entry {{ double Run() => {owner}.{call}; }}");
        if (!hasEntry) sample.Word(72, 0);
        Assert.Equal(2, sample.Files((binary, metadata) => Run("--binary", binary, "--metadata", metadata)));
        Assert.Equal("game_reachable_unrecovered", Assert.Single(Report().GetProperty("items").EnumerateArray()).GetProperty("bucket").GetString());
    }

    [Fact]
    public void ManifestRootsAndMissingAssembliesAreVisible()
    {
        Build("Absent", "public static class Data { public static void Read() {} }");
        Build("Library", "public class Events { void Fire() { Data.Read(); throw new System.PlatformNotSupportedException(); } }");
        Build("Assembly-CSharp", "public class Entry {}");
        File.Delete(Path.Combine(dir, "Absent.dll"));
        string manifest = Path.Combine(dir, "roots.txt");
        File.WriteAllText(manifest, "Library.dll!Events::Fire()->System.Void\nMissing");
        Assert.Equal(0, Run());
        Assert.Equal(2, Run("--roots-file", manifest));
        var report = Report();
        Assert.Equal("Missing", report.GetProperty("unresolved_roots")[0].GetString());
        Assert.Contains(report.GetProperty("missing_assembly_edges").EnumerateArray(), e => e.GetString()!.Contains("Absent.dll!Data::Read"));
        Assert.Equal(Reports.Hash(File.ReadAllBytes(manifest)), report.GetProperty("input").GetProperty("rootsSha256").GetString());
        Assert.Equal(Reports.Hash(File.ReadAllBytes(Path.Combine(dir, "Library.dll"))), report.GetProperty("candidateAssemblies").GetProperty("Library.dll").GetString());
    }

    [Theory]
    [InlineData("NotImplementedException", "always", "native_intentional")]
    [InlineData("NotImplementedException", "construct", "game_reachable_unrecovered")]
    [InlineData("NotSupportedException", "always", "game_reachable_unrecovered")]
    [InlineData("NotSupportedException", "always", "native_intentional", "NotSupportedException")]
    [InlineData("PlatformNotSupportedException", "always", "native_intentional", "PlatformNotSupportedException")]
    public void RequireMatchingNativeRaiseForThrowOnlyBodies(string exception, string shape, string bucket, string managed = "NotImplementedException")
    {
        Build("Sample", $"public static class DoubleConstReturnSample {{ public static double Read() => throw new System.{managed}(); }}");
        Assert.Equal(2, Run("--game-assemblies", "Sample"));
        Build("Assembly-CSharp", "public class GameCore {}");
        const string script = "public class ExampleEffect { void Awake() => DoubleConstReturnSample.Read(); }";
        Build("ExampleMiddleware", script);
        Asset("ExampleEffect.cs", script);
        Asset("ExampleEffect.cs.meta", $"guid: {Guid}");
        Asset("Example.prefab", $"m_Script: {{fileID: 11500000, guid: {Guid}}}");
        var s = NativeThrow(exception, shape);
        int status = bucket == "native_intentional" ? 0 : 2;
        Assert.Equal(status, s.Files((binary, metadata) => Run("--project", Project, "--binary", binary, "--metadata", metadata)));
        Assert.Equal(bucket, Report().GetProperty("items")[0].GetProperty("bucket").GetString());
        Assert.Equal("asset:Assets/Example.prefab", Report().GetProperty("items")[0].GetProperty("path")[0].GetString());
        Assert.Equal(status == 0 ? 1 : 0, Report().GetProperty("counts").GetProperty("native_intentional").GetInt32());
    }

    [Theory]
    [InlineData(true, true, "native_intentional", 0)]
    [InlineData(true, false, "native_conditional_throw", 2)]
    [InlineData(false, false, "third_party_uncalled_roots", 0)]
    public void ClassifyConditionalThrowsByImplementationAndReachability(bool reachable, bool recovered, string bucket, int exit)
    {
        string implementation = recovered ? "if (Enabled) return Math.Sqrt(Value);" : "";
        Build("Sample", $$"""
            using System;
            public static class DoubleConstReturnSample {
                public static bool Enabled;
                public static double Value;
                public static double Read() {
                    {{implementation}}
                    throw new NotImplementedException();
                }
            }
            """);
        Build("Assembly-CSharp", reachable ? "class Game { double Run() => DoubleConstReturnSample.Read(); }" : "class Game {}");
        NativeThrow("NotImplementedException", "conditional").Files((binary, metadata) =>
        {
            string[] pair = ["--binary", binary, "--metadata", metadata];
            Assert.Equal(exit, Run(pair));
            Assert.Equal(bucket, Assert.Single(Report().GetProperty("items").EnumerateArray()).GetProperty("bucket").GetString());
            if (!reachable)
            {
                Assert.Equal(2, Run([.. pair, "--strict-third-party"]));
                string empty = Trims("""{"schemaVersion":1,"trims":[]}""");
                Assert.Equal(2, Run([.. pair, "--strict-third-party", "--scope-trims", empty]));
                string matched = Trims("""{"schemaVersion":1,"trims":[{"type":"Sample.dll!DoubleConstReturnSample"}]}""");
                Assert.Equal(0, Run([.. pair, "--strict-third-party", "--scope-trims", matched]));
                Assert.Equal(bucket, Report().GetProperty("scope_trimmed")[0].GetProperty("originalBucket").GetString());
            }
            if (bucket == "native_conditional_throw")
            {
                string trims = Trims("""{"schemaVersion":1,"trims":[{"type":"Sample.dll!DoubleConstReturnSample"}]}""");
                Assert.Equal(0, Run([.. pair, "--scope-trims", trims]));
                Assert.Equal(bucket, Report().GetProperty("scope_trimmed")[0].GetProperty("originalBucket").GetString());
                Assert.Equal(2, Run([.. pair, "--scope-trims", trims, "--zero-nie"]));
            }
            return 0;
        });
    }

    static BinarySample NativeThrow(string exception, string shape)
    {
        var s = new BinarySample();
        s.Tables[19].AddRange(BinarySample.Words(s.Name(exception), s.Name("System"), 4, -1, 2, -1, -1, 1, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0x02000002));
        s.Set(20, 12, 2);
        s.Tables[5].AddRange(BinarySample.Words(s.Name(".ctor"), 1, 3, 0, -1, 0x06000002, 0x1886, 65535));
        s.Word(208, 2); s.Pointer(216, 2300); s.Pointer(2300, 2320); s.Pointer(2308, 2324);
        s.Word(224, 2); s.Pointer(232, 2360); s.Pointer(2360, 2376); s.Pointer(2368, 2392);
        s.Data(2376, 16, 0, 0, 0); s.Data(2392, 32, 0, 0, 0);
        s.Word(176, 5); s.Pointer(184, 1840);
        foreach (var (n, offset) in new[] { 264, 368, 384, 1904, 1920 }.Index()) s.Pointer(1840 + 8 * n, offset);
        s.Data(1904, 0, 0, 1 << 16); s.Data(1920, 1, 0, 0x12 << 16);
        s.Word(48, 2); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000); s.Word(2108, BinarySample.Base + 0x1020);
        if (shape == "construct")
        {
            Convert.FromHexString("4883EC28E817000000CC").CopyTo(s.Image, 512);
            s.Image[544] = 0xc3;
        }
        else
        {
            SliceIdiomTests.WriteExports(s, ("il2cpp_object_new", 0x1100), ("il2cpp_raise_exception", 0x1160));
            s.Word(1280, 0x20000009);
            s.Image[512 + 0x100] = 0xc3;
            s.Image[512 + 0x160] = 0xcc;
            string branch = shape == "conditional" ? "85C97515" : "90909090";
            Convert.FromHexString(branch + "488B0DF5140000E8F00000004889C1E848010000CCC3").CopyTo(s.Image, 512);
        }
        return s;
    }
}

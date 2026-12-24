using System.Text;
using System.Text.Json;
using Cpp2Cs.Assets;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed class CrossPlatformAuditTests : IDisposable
{
    readonly string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"cpp2cs-xplat-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(root, true);

    void Write(string relative, string content)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    AssetReport AuditReport(bool portability = false)
    {
        string reportPath = Path.Combine(root, "report.json");
        string projectDir = Path.Combine(root, "Project");
        Directory.CreateDirectory(Path.Combine(projectDir, "Assets"));
        AssetCommands.Run(projectDir, null, null, null, null, reportPath, portability: portability);
        return Reports.Load<AssetReport>(reportPath);
    }

    [Fact]
    public void DetectCultureDependentFloatingPointParseAndAllowInvariantCulture()
    {
        Write("Project/Assets/Editor/EditorParser.cs", """
            class EditorParser {
                float Load(string s) => float.Parse(s);
            }
            """);
        Write("Project/Assets/CustomSingle.cs", """
            namespace Demo {
                static class Single {
                    public static float Parse(string s) => 0f;
                }
                class LocalCaller {
                    float Run(string s) => Single.Parse(s);
                }
            }
            """);
        Write("Project/Assets/Parser.cs", """
            using System;
            using System.Globalization;

            class Parser
            {
                void Bad(string s, UnknownUiField ui)
                {
                    _ = float.Parse(s);
                    _ = double.Parse(s);
                    _ = decimal.Parse(s);
                    _ = Single.Parse(s, NumberStyles.Float);
                    _ = float.TryParse(s, out _);
                    _ = double.TryParse(s, out _);
                    _ = decimal.TryParse(s, out _);
                    _ = float.Parse(s, null);
                    _ = float.Parse(ui.text);
                }

                void Good(string s, UnknownUiField ui)
                {
                    _ = float.Parse(s, CultureInfo.InvariantCulture);
                    _ = double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
                    _ = decimal.Parse(s, provider: CultureInfo.InvariantCulture);
                    _ = double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
                    _ = float.TryParse(s, CultureInfo.InvariantCulture, out _);
                    _ = float.Parse(ui.text, CultureInfo.InvariantCulture);
                    _ = int.Parse(s);
                }
            }
            """);

        Assert.DoesNotContain(AuditReport(portability: false).Items, i => i.Code == "CULTURE_DEPENDENT_PARSE");

        var items = AuditReport(portability: true).Items.Where(i => i.Code == "CULTURE_DEPENDENT_PARSE").ToArray();
        Assert.Equal(9, items.Length);
        Assert.All(items, i => Assert.Equal("Assets/Parser.cs", i.Path));
        Assert.DoesNotContain(items, i => i.Detail.Contains("Line 20:", StringComparison.Ordinal));
    }

    static string EdgeColliderYaml(int fileId, int points, int adjStart = 0, int adjEnd = 0, int enabled = 1, int isTrigger = 0)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"--- !u!68 &{fileId}");
        sb.AppendLine("EdgeCollider2D:");
        sb.AppendLine("  serializedVersion: 3");
        sb.AppendLine($"  m_Enabled: {enabled}");
        sb.AppendLine($"  m_IsTrigger: {isTrigger}");
        sb.AppendLine("  m_Points:");
        for (int i = 0; i < points; i++)
            sb.AppendLine($"  - {{x: {i}, y: 0}}");
        sb.AppendLine($"  m_UseAdjacentStartPoint: {adjStart}");
        sb.AppendLine($"  m_UseAdjacentEndPoint: {adjEnd}");
        return sb.ToString();
    }

    [Fact]
    public void ReportSingleProjectSummaryForBareTwoPointEdgeColliderClusters()
    {
        // Clean case 1: below threshold (9 bare 2-point colliders) + non-bare / 3-point / trigger / disabled colliders.
        var cleanScene = new StringBuilder("%YAML 1.1\n");
        for (int i = 0; i < 9; i++)
            cleanScene.Append(EdgeColliderYaml(100 + i, points: 2));
        cleanScene.Append(EdgeColliderYaml(200, points: 3));
        cleanScene.Append(EdgeColliderYaml(201, points: 2, adjStart: 1));
        cleanScene.Append(EdgeColliderYaml(202, points: 2, adjEnd: 1));
        cleanScene.Append(EdgeColliderYaml(203, points: 2, isTrigger: 1));
        cleanScene.Append(EdgeColliderYaml(204, points: 2, enabled: 0));
        Write("Project/Assets/Scenes/ZoneA.unity", cleanScene.ToString());

        Assert.DoesNotContain(AuditReport().Items, i => i.Code == "PHYSICS2D_BARE_EDGE_SEAMS");

        // Positive case: add 4 bare 2-point colliders in a prefab -> total 13 >= 10 -> emit exactly ONE summary.
        var prefab = new StringBuilder("%YAML 1.1\n");
        for (int i = 0; i < 4; i++)
            prefab.Append(EdgeColliderYaml(300 + i, points: 2));
        Write("Project/Assets/Prefabs/WallSegment.prefab", prefab.ToString());

        var finding = Assert.Single(AuditReport().Items, i => i.Code == "PHYSICS2D_BARE_EDGE_SEAMS");
        Assert.Equal("Assets", finding.Path);
        Assert.Contains("13 bare 2-point EdgeCollider2D", finding.Detail);
        Assert.Contains("Assets/Scenes/ZoneA.unity (9)", finding.Detail);
        Assert.Contains("Assets/Prefabs/WallSegment.prefab (4)", finding.Detail);
        Assert.Contains("x64 -> arm64/Wasm", finding.Detail);
    }

    static string StringTableYaml(string locale, params string[] localizedEntries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("%YAML 1.1");
        sb.AppendLine("--- !u!114 &11400000");
        sb.AppendLine("MonoBehaviour:");
        sb.AppendLine("  m_LocaleId:");
        sb.AppendLine($"    m_Code: {locale}");
        sb.AppendLine("  m_TableData:");
        for (int i = 0; i < localizedEntries.Length; i++)
        {
            sb.AppendLine($"  - m_Id: {i + 1}");
            sb.AppendLine($"    m_Localized: {localizedEntries[i]}");
        }
        return sb.ToString();
    }

    static string TmpFontYaml(int atlasMode, string sourceGuid, params int[] unicodes)
    {
        var sb = new StringBuilder();
        sb.AppendLine("%YAML 1.1");
        sb.AppendLine("--- !u!114 &11400000");
        sb.AppendLine("MonoBehaviour:");
        sb.AppendLine($"  m_SourceFontFile: {{fileID: 12800000, guid: {sourceGuid}, type: 3}}");
        sb.AppendLine($"  m_AtlasPopulationMode: {atlasMode}");
        sb.AppendLine("  m_CharacterTable:");
        foreach (int cp in unicodes)
        {
            sb.AppendLine("  - m_ElementType: 1");
            sb.AppendLine($"    m_Unicode: {cp}");
        }
        return sb.ToString();
    }

    [Fact]
    public void DetectMissingNonAsciiGlyphsInStaticTmpFontsWithoutNoiseOnCleanProjects()
    {
        // Clean 1: StringTable present, no TMP_FontAsset -> 0 noise.
        Write("Project/Assets/Localization/Menu_en.asset", StringTableYaml("en", "Start Game", "Options"));
        Write("Project/Assets/Localization/Menu_ja.asset", StringTableYaml("ja", "\"\\u65E5\\u672C\\u8A9E\"", "開始"));
        Assert.DoesNotContain(AuditReport().Items, i => i.Code == "TMP_CJK_MISSING_GLYPHS");

        // Clean 2: Only a healthy dynamic TMP font with a resolvable source font file -> 0 noise.
        const string fontGuid = "11111111111111111111111111111111";
        Write("Project/Assets/Fonts/Dynamic.ttf", "fake-ttf");
        Write("Project/Assets/Fonts/Dynamic.ttf.meta", $"fileFormatVersion: 2\nguid: {fontGuid}\n");
        Write("Project/Assets/Fonts/DynamicFont.asset", TmpFontYaml(atlasMode: 1, sourceGuid: fontGuid, 0x0041));
        Assert.DoesNotContain(AuditReport().Items, i => i.Code == "TMP_CJK_MISSING_GLYPHS");

        // Clean 3: Static TMP font that covers all localized non-ASCII glyphs (日=65E5, 本=672C, 語=8A9E, 開=958B, 始=59CB).
        Write("Project/Assets/Fonts/StaticUi.asset", TmpFontYaml(atlasMode: 0, sourceGuid: "00000000000000000000000000000000",
            0x65E5, 0x672C, 0x8A9E, 0x958B, 0x59CB));
        Assert.DoesNotContain(AuditReport().Items, i => i.Code == "TMP_CJK_MISSING_GLYPHS");

        // Positive: Add zh locale with missing codepoints (中=4E2D, 文=6587) and an uncovered ja glyph (終=7D42).
        Write("Project/Assets/Localization/Menu_zh.asset", StringTableYaml("zh", "中文"));
        Write("Project/Assets/Localization/Dialog_ja.asset", StringTableYaml("ja", "\"\\u7D42\""));

        var findings = AuditReport().Items.Where(i => i.Code == "TMP_CJK_MISSING_GLYPHS").ToArray();
        Assert.Equal(2, findings.Length);

        var ja = Assert.Single(findings, f => f.Detail.Contains("Locale 'ja'", StringComparison.Ordinal));
        Assert.Contains("missing 1/6", ja.Detail);
        Assert.Contains("U+7D42", ja.Detail);

        var zh = Assert.Single(findings, f => f.Detail.Contains("Locale 'zh'", StringComparison.Ordinal));
        Assert.Contains("missing 2/2", zh.Detail);
        Assert.Contains("U+4E2D", zh.Detail);
        Assert.Contains("U+6587", zh.Detail);
    }

    [Fact]
    public void DetectUnguardedSingletonDereferenceInTeardownAndRespectNullGuards()
    {
        Write("Project/Assets/Editor/EditorTeardown.cs", """
            class EditorTeardown : UnityEngine.MonoBehaviour
            {
                void OnDisable() => SomeManager.Instance.Unregister(this);
            }
            """);

        Write("Project/Assets/Services.cs", """
            using System;
            using System.Collections.Generic;

            class SomeManager
            {
                public static SomeManager Instance { get; set; }
                public static bool HasInstance => Instance != null;
                public static bool Loaded => Instance != null;
                public static readonly List<object> Active = new List<object>();
                public bool IsReady => true;
                public void Unregister(object o) { }
            }

            class InputActions
            {
                public UiMap UI { get; } = new UiMap();
                public class UiMap { public ActionSlot Cancel { get; } = new ActionSlot(); }
                public class ActionSlot { public event Action performed; }
            }

            class InputManager
            {
                public static InputActions Actions { get; set; }
            }

            class AudioService
            {
                public static AudioService Current { get; set; }
                public void StopAll() { }
            }

            class SessionState
            {
                public static SessionState ActiveSession { get; set; }
                public void Clear() { }
            }
            """);

        Write("Project/Assets/BadTeardown.cs", """
            using UnityEngine;

            class BadTeardown : MonoBehaviour
            {
                void OnDisable()
                {
                    SomeManager.Instance.Unregister(this);
                    SomeManager.Instance.Unregister(this);
                    SessionState.ActiveSession.Clear();
                }

                void OnDestroy()
                {
                    InputManager.Actions.UI.Cancel.performed -= HandleCancel;
                    ExternalAudioManager.Instance.Mute();
                }

                void OnApplicationQuit()
                {
                    AudioService.Current.StopAll();
                }

                void HandleCancel() { }
            }
            """);

        Write("Project/Assets/SafeTeardown.cs", """
            using System;
            using System.Globalization;
            using UnityEngine;
            using UnityEngine.SceneManagement;
            using DG.Tweening;

            class SafeTeardown : MonoBehaviour
            {
                void Start()
                {
                    SomeManager.Instance.Unregister(this);
                }

                void OnDisable()
                {
                    SomeManager.Instance?.Unregister(this);
                    InputManager.Actions?.UI.Cancel.performed.ToString();
                    if (SomeManager.Instance != null)
                        SomeManager.Instance.Unregister(this);
                    if (SomeManager.Instance is not null)
                        SomeManager.Instance.Unregister(this);
                    if (!object.ReferenceEquals(SomeManager.Instance, null))
                        SomeManager.Instance.Unregister(this);
                    if (SomeManager.Instance != null && SomeManager.Instance.IsReady)
                        SomeManager.Instance.Unregister(this);
                    if (SomeManager.HasInstance)
                        SomeManager.Instance.Unregister(this);
                    if (SomeManager.Loaded)
                        SomeManager.Instance.Unregister(this);
                    if (SomeManager.Instance)
                        SomeManager.Instance.Unregister(this);

                    SomeManager.Active.Remove(this);
                    Debug.Log(Time.deltaTime.ToString(CultureInfo.InvariantCulture));
                    _ = Mathf.Abs(Vector3.zero.x);
                    _ = Application.isPlaying;
                    SceneManager.sceneLoaded -= HandleScene;
                    DOTween.Kill(this);
                }

                void OnDestroy()
                {
                    if (SomeManager.Instance == null) return;
                    SomeManager.Instance.Unregister(this);
                }

                void OnApplicationQuit()
                {
                    if (ReferenceEquals(AudioService.Current, null)) return;
                    AudioService.Current.StopAll();
                }

                void HandleScene(object a, object b) { }
            }
            """);

        Assert.DoesNotContain(AuditReport(portability: false).Items, i => i.Code == "UNITY_TEARDOWN_UNGUARDED_SINGLETON");

        var findings = AuditReport(portability: true).Items
            .Where(i => i.Code == "UNITY_TEARDOWN_UNGUARDED_SINGLETON").ToArray();
        Assert.Equal(5, findings.Length);
        Assert.All(findings, f => Assert.Equal("Assets/BadTeardown.cs", f.Path));
        Assert.Contains(findings, f => f.Detail.Contains("SomeManager.Instance", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Detail.Contains("SessionState.ActiveSession", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Detail.Contains("InputManager.Actions", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Detail.Contains("ExternalAudioManager.Instance", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Detail.Contains("AudioService.Current", StringComparison.Ordinal));
    }

    [Fact]
    public void DetectUnbalancedEventSubscriptionsAcrossPartialsAndRejectArithmetic()
    {
        Write("Project/Assets/Events.cs", """
            using System;

            static class GameEvents
            {
                public static event Action OnPaused;
                public static event Action OnResumed;
            }

            class EventHub
            {
                public static EventHub Instance { get; set; }
                public event Action OnChanged;
                public event Action OnReset;
            }

            class HealthComponent
            {
                public event Action OnDied;
            }

            class ActionSlot
            {
                public event Action performed;
            }

            class InputRig
            {
                public static InputRig Actions { get; set; }
                public ActionSlot Cancel { get; } = new ActionSlot();
            }

            class StatsBox
            {
                public float total;
                public string label;
            }
            """);

        Write("Project/Assets/LeakyBehaviour.cs", """
            using System;
            using UnityEngine;

            class LeakyBehaviour : MonoBehaviour
            {
                HealthComponent m_health;
                StatsBox m_stats;
                event Action OnLocalEvent;

                void Awake()
                {
                    EventHub.Instance.OnChanged += HandleChanged;
                }

                void Start()
                {
                    InputRig.Actions.Cancel.performed += HandleCancel;
                    OnLocalEvent += HandleLocal;
                    this.OnLocalEvent += HandleLocal;
                }

                void OnEnable()
                {
                    GameEvents.OnPaused += HandlePaused;
                    EventHub.Instance.OnReset += () => ResetState();
                    BindExternal();
                }

                void BindExternal()
                {
                    m_health.OnDied += HandleDied;
                }

                void Update()
                {
                    int score = 0;
                    int delta = 1;
                    score += delta;
                    score += 5;
                    float pos = 0f;
                    float offset = 2f;
                    pos += offset;
                    string text = "";
                    string suffix = "x";
                    text += suffix;
                    m_stats.total += offset;
                    m_stats.label += suffix;
                }

                void HandleChanged() { }
                void HandleCancel() { }
                void HandlePaused() { }
                void HandleDied() { }
                void HandleLocal() { }
                void ResetState() { }
            }
            """);

        Write("Project/Assets/BalancedPartial.Enable.cs", """
            using UnityEngine;

            partial class BalancedPartial : MonoBehaviour
            {
                void OnEnable()
                {
                    GameEvents.OnResumed += HandleResumed;
                    InputRig.Actions.Cancel.performed += HandleCancel;
                }

                void HandleResumed() { }
                void HandleCancel() { }
            }
            """);

        Write("Project/Assets/BalancedPartial.Disable.cs", """
            partial class BalancedPartial
            {
                void OnDisable()
                {
                    GameEvents.OnResumed -= HandleResumed;
                    InputRig.Actions.Cancel.performed -= HandleCancel;
                }
            }
            """);

        Write("Project/Assets/PersistentSingleton.cs", """
            using UnityEngine;

            class PersistentBase : MonoBehaviour
            {
                protected void Persist() => DontDestroyOnLoad(gameObject);
            }

            class PersistentSingleton : PersistentBase
            {
                void Awake()
                {
                    Persist();
                    GameEvents.OnPaused += HandlePaused;
                }

                void HandlePaused() { }
            }

            class DirectPersistent : MonoBehaviour
            {
                void Awake()
                {
                    DontDestroyOnLoad(gameObject);
                    EventHub.Instance.OnChanged += HandleChanged;
                }

                void HandleChanged() { }
            }

            class NonMonoListener
            {
                void Start() => GameEvents.OnPaused += HandlePaused;
                void HandlePaused() { }
            }
            """);

        Assert.DoesNotContain(AuditReport(portability: false).Items, i => i.Code == "UNITY_EVENT_SUBSCRIPTION_UNBALANCED");

        var findings = AuditReport(portability: true).Items
            .Where(i => i.Code == "UNITY_EVENT_SUBSCRIPTION_UNBALANCED").ToArray();
        Assert.Equal(5, findings.Length);
        Assert.All(findings, f => Assert.Equal("Assets/LeakyBehaviour.cs", f.Path));
        Assert.Contains(findings, f => f.Detail.Contains("EventHub.Instance.OnChanged", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Detail.Contains("InputRig.Actions.Cancel.performed", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Detail.Contains("GameEvents.OnPaused", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Detail.Contains("EventHub.Instance.OnReset", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Detail.Contains("m_health.OnDied", StringComparison.Ordinal));
    }

    [Fact]
    public void SkipUnbalancedEventSubscriptionsInGenericCrtpDontDestroyOnLoadSubclasses()
    {
        Write("Project/Assets/CrtpSingleton.cs", """
            using System;
            using UnityEngine;

            static class GlobalBus
            {
                public static event Action OnTick;
            }

            abstract class SingletonBehaviour<T> : MonoBehaviour where T : SingletonBehaviour<T>
            {
                protected virtual void Awake()
                {
                    DontDestroyOnLoad(gameObject);
                }
            }

            class AudioHub : SingletonBehaviour<AudioHub>
            {
                void OnEnable()
                {
                    GlobalBus.OnTick += HandleTick;
                }

                void HandleTick() { }
            }
            """);

        Assert.DoesNotContain(AuditReport(portability: true).Items, i => i.Code == "UNITY_EVENT_SUBSCRIPTION_UNBALANCED");
    }

    [Fact]
    public void InheritOnlyReachableTeardownForTheSameEventAndHandler()
    {
        Write("Project/Assets/Panel.cs", """
            using UnityEngine;
            static class Signals { public static event System.Action Changed, Reset; }
            class Panel<T> : MonoBehaviour
            {
                protected void Refresh() { }
                protected virtual void OnDisable() => Signals.Changed -= Refresh;
                protected void OnDestroy() => Signals.Reset -= Refresh;
            }
            class Middle : Panel<int> { }
            """);
        Write("Project/Assets/Views.cs", """
            class Inherited : Middle { void Awake() => Signals.Changed += Refresh; }
            class Forwarded : Middle
            {
                void OnEnable() => Signals.Changed += Refresh;
                protected override void OnDisable() => base.OnDisable();
            }
            class Blocked : Middle
            {
                void Start() { Signals.Changed += Refresh; Signals.Reset += Refresh; }
                protected override void OnDisable() { }
            }
            class Different : Middle
            {
                void OnEnable() => Signals.Changed += Other;
                void Other() { }
            }
            """);
        var findings = AuditReport(portability: true).Items.Where(i => i.Code == "UNITY_EVENT_SUBSCRIPTION_UNBALANCED").ToArray();
        Assert.Equal(2, findings.Length);
        Assert.Contains(findings, i => i.Detail.Contains("Blocked"));
        Assert.Contains(findings, i => i.Detail.Contains("Different"));
    }

    [Fact]
    public void MatchOnlyResolvedHandlersForAnExternalEvent()
    {
        Write("Project/Assets/Views.cs", """
            using UnityEngine;
            using UnityEngine.SceneManagement;
            class Panel : MonoBehaviour
            {
                private void Refresh(Scene scene, LoadSceneMode mode) { }
                void OnDisable() => SceneManager.sceneLoaded -= Refresh;
            }
            class Hidden : Panel
            {
                private void Refresh(Scene scene, LoadSceneMode mode) { }
                void OnEnable() => SceneManager.sceneLoaded += Refresh;
            }
            class View : MonoBehaviour
            {
                protected virtual void Refresh(Scene scene, LoadSceneMode mode) { }
                void OnDisable() => SceneManager.sceneLoaded -= Refresh;
            }
            class Inherited : View
            {
                void OnEnable() => SceneManager.sceneLoaded += Refresh;
            }
            class ListView : MonoBehaviour
            {
                protected void Refresh(Scene scene, LoadSceneMode mode) { }
                protected void Refresh() { }
                void OnDisable() => SceneManager.sceneLoaded -= Refresh;
            }
            class Overloaded : ListView
            {
                void OnEnable() => SceneManager.sceneLoaded += Refresh;
            }
            """);
        var findings = AuditReport(portability: true).Items.Where(i => i.Code == "UNITY_EVENT_SUBSCRIPTION_UNBALANCED").ToArray();
        Assert.Equal(2, findings.Length);
        Assert.Contains(findings, i => i.Detail.Contains("Hidden"));
        Assert.Contains(findings, i => i.Detail.Contains("Overloaded"));
    }

    [Fact]
    public void FindInheritedTeardownInTheImplementingPartialFile()
    {
        var declaration = CSharpSyntaxTree.ParseText("""
            using UnityEngine;
            static class Signals { public static event System.Action Changed; }
            partial class Panel : MonoBehaviour
            {
                protected void Refresh() { }
                partial void OnDisable();
            }
            class View : Panel { void OnEnable() => Signals.Changed += Refresh; }
            """);
        var implementation = CSharpSyntaxTree.ParseText("""
            partial class Panel { partial void OnDisable() => Signals.Changed -= Refresh; }
            """);
        SyntaxTree[] trees = [declaration, implementation];
        var player = CSharpCompilation.Create("Scripts", trees, [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        LifecycleAudit.Check(player, trees, (_, _, code, _) => Assert.NotEqual("UNITY_EVENT_SUBSCRIPTION_UNBALANCED", code));
    }

    [Fact]
    public void RequireEveryPrivateCallerToGuardTheSameDevice()
    {
        Write("Project/Assets/Devices.cs", """
            using UnityEngine.InputSystem;
            class Devices {
                void Update() {
                    if (Touchscreen.current == null) return;
                    First(); Mixed(); Wrong(); Escapes();
                }
                void First() => Second();
                void Second() => Touchscreen.current.Read();
                void Mixed() => Touchscreen.current.Read();
                void Wrong() => Mouse.current.Read();
                void Escapes() => Touchscreen.current.Read();
                void Other() { Mixed(); System.Action callback = Escapes; }
                public void Public() => Touchscreen.current.Read();
            }
            """);
        var items = AuditReport(portability: true).Items.Where(i => i.Code == "TOUCH_DEVICE_NULL").ToArray();
        Assert.Equal(4, items.Length);
        Assert.DoesNotContain(items, i => i.Detail.StartsWith("Line 8:"));
    }

    [Fact]
    public void RejectCleanupOutsideTheListenerLifetime()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            using System;
            using UnityEngine;
            namespace UnityEngine { class MonoBehaviour { protected void DontDestroyOnLoad(object o) {} } }
            class Service : IDisposable {
                public Action Changed, Updated;
                public void Dispose() => Changed = null;
                void OnDestroy() => Updated = null;
            }
            class Persistent : MonoBehaviour {
                public Action Changed;
                void Awake() => DontDestroyOnLoad(this);
                void OnDestroy() => Changed = null;
            }
            class Source : MonoBehaviour {
                public static Source Instance;
                public Action Changed, Closing, Other, Reset, Opened;
                void OnDisable() => Changed = null;
                void OnApplicationQuit() => Closing = null;
            }
            class Listener : MonoBehaviour, IDisposable {
                Service service;
                Persistent persistent;
                Source source;
                static Action shared;
                void Start() {
                    service.Changed += Tick;
                    service.Updated += Tick;
                    persistent.Changed += Tick;
                    Source.Instance.Changed += Tick;
                    source.Closing += Tick;
                    source.Other += Tick;
                    source.Reset += Tick;
                    source.Opened += Tick;
                    Listener.shared += Tick;
                }
                public void Dispose() => source.Other = null;
                void OnDisable(bool reset) => source.Reset = null;
                void OnDisable<T>() => source.Opened = null;
                static void OnDestroy() => Listener.shared = null;
                void Tick() {}
            }
            """);
        var player = CSharpCompilation.Create("Scripts", [tree], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        int findings = 0;
        LifecycleAudit.Check(player, [tree], (_, _, code, _) =>
        {
            if (code == "UNITY_EVENT_SUBSCRIPTION_UNBALANCED") findings++;
        });
        Assert.Equal(9, findings);
    }

    [Fact]
    public void MatchLifecycleClearsOnlyOnTheSubscribedEvent()
    {
        Write("Project/Assets/Listeners.cs", """
            using System;
            using UnityEngine;
            class Source : MonoBehaviour {
                public Action Changed, Shared, performed;
                void OnDestroy() { Changed = null; performed = null; }
            }
            class Listener : MonoBehaviour {
                Source first, second;
                UnityEngine.Events.UnityEvent local;
                void Start() {
                    first.Changed += Tick;
                    first.Shared += Tick;
                    second.Shared += Tick;
                    first.performed += Tick;
                    input.Click.AddListener(Tick);
                    other.Click.AddListener(Tick);
                    local.AddListener(Tick);
                }
                void OnDisable() {
                    first.Shared = null;
                    input.Click.RemoveAllListeners();
                    local.RemoveListener(Tick);
                }
                void Tick() {}
                Device input, other;
            }
            class Device { public UnityEngine.Events.UnityEvent Click; }
            namespace UnityEngine.Events {
                public class UnityEvent {
                    public void AddListener(Action handler) {}
                    public void RemoveListener(Action handler) {}
                    public void RemoveAllListeners() {}
                }
            }
            """);
        var items = AuditReport(portability: true).Items.Where(i => i.Code == "UNITY_EVENT_SUBSCRIPTION_UNBALANCED").ToArray();
        Assert.Equal(3, items.Length);
        Assert.Contains(items, i => i.Detail.Contains("second.Shared"));
        Assert.Contains(items, i => i.Detail.Contains("first.performed"));
        Assert.Contains(items, i => i.Detail.Contains("other.Click"));
    }

    [Fact]
    public void TrackEventUnsubscriptionByTargetAndHandlerWithoutCrossActionSuppression()
    {
        Write("Project/Assets/InputRig.cs", """
            using System;

            class ActionSlot
            {
                public event Action performed;
            }

            class InputRig
            {
                public static InputRig Actions { get; set; }
                public ActionSlot Jump { get; } = new ActionSlot();
                public ActionSlot Cancel { get; } = new ActionSlot();
                public ActionSlot Submit { get; } = new ActionSlot();
            }
            """);

        Write("Project/Assets/PartialUnsubscribe.cs", """
            using UnityEngine;

            class PartialUnsubscribe : MonoBehaviour
            {
                void OnEnable()
                {
                    InputRig.Actions.Jump.performed += OnJump;
                    InputRig.Actions.Cancel.performed += OnCancel;
                }

                void OnDisable()
                {
                    InputRig.Actions.Jump.performed -= OnJump;
                }

                void OnJump() { }
                void OnCancel() { }
            }
            """);

        Write("Project/Assets/LocalCachedUnsubscribe.cs", """
            using UnityEngine;

            class LocalCachedUnsubscribe : MonoBehaviour
            {
                void OnEnable()
                {
                    InputRig.Actions.Submit.performed += OnSubmit;
                }

                void OnDisable()
                {
                    var action = InputRig.Actions.Submit;
                    action.performed -= OnSubmit;
                }

                void OnSubmit() { }
            }
            """);

        var findings = AuditReport(portability: true).Items
            .Where(i => i.Code == "UNITY_EVENT_SUBSCRIPTION_UNBALANCED").ToArray();
        var item = Assert.Single(findings);
        Assert.Equal("Assets/PartialUnsubscribe.cs", item.Path);
        Assert.Contains("InputRig.Actions.Cancel.performed", item.Detail);
    }
}

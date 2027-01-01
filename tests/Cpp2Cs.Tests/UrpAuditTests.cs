using Xunit;
using static Cpp2Cs.Assets.UnityAssetAudit;

namespace Cpp2Cs.Tests;

public sealed partial class AssetMetadataAuditTests
{
    const string Universal = "com.unity.render-pipelines.universal";
    const string Urp = "Packages/" + Universal;
    const string Lights = "/Runtime/2D/Lights";
    const string RendererGuid = "11145981673336645838492a2d98e247";
    const string FeatureGuid = "0123456789abcdef0123456789abcdef";
    const string ResourceGuid = "1234567890abcdef0123456789abcdef";
    const string MissingGuid = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    const string Cookie = "{fileID: -231, guid: " + ResourceGuid + ", type: 3}";
    const string LegacyWrite = "m_LightCookieSprite = m_DeprecatedPointLightCookieSprite;";
    const string StockGuard = "m_ComponentVersion < ComponentVersions.Version_3 || IsAssigned(m_DeprecatedPointLightCookieSprite)";
    const string Tessellator = "UnityEngine.U2D.Common.UTess.ModuleHandle.Tessellate();";

    void Package(bool common = true, string guard = StockGuard, string write = LegacyWrite,
        string mesh = Tessellator, string shader = "position.xy += distance;", string package = Urp)
    {
        string dependency = common ? ", \"com.unity.2d.common\": \"15.0.0\"" : "";
        Write("Packages/manifest.json", "{\"dependencies\":{\"" + Universal + "\":\"17.6.0\"" + dependency + "}}");
        Write(package + "/package.json", "{\"name\":\"" + Universal + "\",\"version\":\"17.6.0\"}");
        Write(package + Lights + "/Light2D.cs.meta", $"guid: {Guid}\n");
        Write(package + Lights + "/Light2D.cs", $$"""
            partial class Light2D
            {
                void BoundsOnly() { bounds += m_ShapeLightFalloffOffset; }
                void OnAfterDeserialize()
                {
                    if (m_ComponentVersion < ComponentVersions.Version_4)
                    {
                        if (m_LightType == LightType.Point && ({{guard}})) { {{write}} }
                        m_DeprecatedPointLightCookieSprite = null;
                    }
                }
            }
            """);
        Write(package + "/Runtime/2D/Lights.asmdef", """
            {"versionDefines":[{"name":"com.unity.2d.common","expression":"13.0.0","define":"USING_2DCOMMON"}]}
            """);
        Write(package + Lights + "/LightUtility.cs", $$"""
            class LightUtility
            {
                void GenerateShapeMesh()
                {
            #if USING_2DCOMMON
                    {{mesh}}
            #endif
                }
            }
            """);
        Write(package + "/Shaders/2D/Light2D.shader", "float2 _FalloffOffset; // use _FalloffOffset\nvoid vert() { " + shader + " }");
    }

    static string Light(int id, int type, string fields, string script = Guid) => $$"""
        --- !u!114 &{{id}}
        MonoBehaviour:
          m_Script: {fileID: 11500000, guid: {{script}}, type: 3}
          m_LightType: {{type}}
          {{fields}}

        """;

    void Renderer(string entries, string features = "", string script = RendererGuid) =>
        Write("Assets/Pipeline.asset", $$"""
            --- !u!114 &1
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{script}}, type: 3}
              m_RendererFeatures:{{entries}}
              m_RendererFeatureMap: 0000000000000000
            {{features}}
            """);

    static string Feature(int id, string fields = "", int active = 1) => $$"""
        --- !u!114 &{{id}}
        MonoBehaviour:
          m_Script: {fileID: 11500000, guid: {{FeatureGuid}}, type: 3}
          m_Active: {{active}}
          settings:
            {{fields}}

        """;

    (string Code, string Detail)[] Migration(params string[] options) => [.. Audit(options).Where(i => i.Code.StartsWith("URP_"))];

    internal (string Code, string Detail)[] AuditLegacyUrpBindings()
    {
        Package(common: false);
        Write("Assets/Area.unity", Light(10, 1, "m_ShapeLightFalloffOffset: {x: 0, y: 0.62}") +
            Light(11, 3, "m_LightCookieSprite: " + Cookie));
        Renderer("\n  - {fileID: 11400000, guid: " + ResourceGuid + ", type: 2}");
        return Migration();
    }

    [Theory]
    [InlineData("{x: -3e-4, y: -0.0}", true)]
    [InlineData("{x: 0, y: 0.62}", true)]
    [InlineData("{x: 0,\n    y: 0.62}", true)]
    [InlineData("{x: 1, y: -1}", true)]
    [InlineData("\n    x: 0\n    y: -0.25", true)]
    [InlineData("{x: 0, y: 0} # x: 1", false)]
    public void CheckEitherAxisOnTheBoundFreeformOnly(string vector, bool ignored)
    {
        Package();
        string offset = "m_ShapeLightFalloffOffset: " + vector;
        Write("Assets/Area.prefab", Light(1, 1, offset) + Light(2, 3, offset) + Light(3, 1, offset, FeatureGuid) +
            Light(4, 1, "settings:\n    m_ShapeLightFalloffOffset: {x: 1, y: 1}"));
        if (ignored) Assert.Equal(OffsetIgnored, Assert.Single(Migration()).Code);
        else Assert.Empty(Migration());
    }

    [Theory]
    [InlineData("shader")]
    [InlineData("utility")]
    public void RestoredPackageWinsOverStaleCache(string fix)
    {
        Package(package: "Library/PackageCache/" + Universal + "@17.6.0");
        Package(guard: "IsAssigned(m_DeprecatedPointLightCookieSprite)",
            mesh: Tessellator + (fix == "utility" ? " vertex += light.shapeLightFalloffOffset;" : ""),
            shader: fix == "shader" ? "position.xy += (1 - alpha) * _L2D_FALLOFF_OFFSET;" : "");
        Write("Assets/Room.prefab", Light(1, 1, "m_ShapeLightFalloffOffset: {x: 1, y: 0}") + Light(2, 3, "m_LightCookieSprite: " + Cookie));
        Assert.Empty(Migration());
    }

    [Theory]
    [InlineData("12.0.0", true)]
    [InlineData("13.0.0-pre.1", true)]
    [InlineData("13.0.0+build.1", false)]
    [InlineData("13.0.1-pre.1", false)]
    [InlineData("13.0.0", false)]
    [InlineData("15.0.0", false)]
    public void UseTransitiveCommonAndTheRuntimeAssemblyThreshold(string version, bool disabled)
    {
        Package(common: false, package: "Library/PackageCache/" + Universal + "@17.6.0");
        Write("Packages/packages-lock.json", """
            {"dependencies":{"com.unity.render-pipelines.universal":{"version":"17.6.0"},
            "com.unity.2d.common":{"version":"VERSION","depth":1}}}
            """.Replace("VERSION", version));
        Write("Assets/Area.unity", Light(1, 1, ""));
        if (disabled) Assert.Equal(TessellationDisabled, Assert.Single(Migration()).Code);
        else Assert.Empty(Migration());
    }

    [Theory]
    [InlineData("com.unity.feature.2d", "15.0.0", false)]
    [InlineData("com.unity.2d.animation", "13.0.0", false)]
    [InlineData("com.unity.2d.animation", "13.0.0-pre.1", true)]
    [InlineData("com.unity.2d.spriteshape", null, false)]
    public void AccountForTransitiveCommonWithoutALock(string dependency, string? version, bool disabled)
    {
        Package(common: false);
        Write("Packages/manifest.json", $$$"""
            {"dependencies":{"com.unity.render-pipelines.universal":"17.6.0","{{{dependency}}}":"1.0.0"}}
            """);
        if (version != null)
            Write("Library/PackageCache/com.unity.2d.common@abc/package.json",
                $$"""{"name":"com.unity.2d.common","version":"{{version}}"}""");
        Write("Assets/Area.unity", Light(1, 1, ""));
        if (disabled) Assert.Equal(TessellationDisabled, Assert.Single(Migration()).Code);
        else Assert.Empty(Migration());
    }

    [Fact]
    public void IgnoreStaleCommonWhenTheLockExcludesIt()
    {
        Package(common: false);
        Write("Library/PackageCache/com.unity.2d.common@15.0.0/package.json", """{"name":"com.unity.2d.common","version":"15.0.0"}""");
        Write("Assets/Area.unity", Light(1, 1, ""));
        Assert.Empty(Migration());
        Write("Packages/packages-lock.json", """{"dependencies":{"com.unity.render-pipelines.universal":{"version":"17.6.0"}}}""");
        Assert.Equal(TessellationDisabled, Assert.Single(Migration()).Code);
    }

    [Fact]
    public void ComparePrereleaseIdentifiersInTheRuntimeDefine()
    {
        Package();
        Write(Urp + "/Runtime/2D/Lights.asmdef", """
            {"versionDefines":[{"name":"com.unity.2d.common","expression":"13.0.0-pre.10","define":"USING_2DCOMMON"}]}
            """);
        Write("Assets/Area.unity", Light(1, 1, ""));
        const string path = "Packages/com.unity.2d.common/package.json";
        Write(path, """{"name":"com.unity.2d.common","version":"13.0.0-pre.2"}""");
        Assert.Equal(TessellationDisabled, Assert.Single(Migration()).Code);
        Write(path, """{"name":"com.unity.2d.common","version":"13.0.0"}""");
        Assert.Empty(Migration());
    }

    [Theory]
    [InlineData("// " + Tessellator)]
    [InlineData("\n#if false\n" + Tessellator + "\n#endif")]
    [InlineData(Tessellator)]
    public void RequireActiveInteriorTessellation(string mesh)
    {
        Package(mesh: mesh);
        if (mesh == Tessellator) Write(Urp + "/Runtime/2D/Lights.asmdef", "{\"versionDefines\":[]}");
        Write("Assets/Area.unity", Light(1, 1, ""));
        Assert.Equal(TessellationDisabled, Assert.Single(Migration()).Code);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public void CheckThePointUpgradeBranchForEachComponentVersion(int version, bool lost)
    {
        Package();
        string fields = $"m_ComponentVersion: {version}\n  m_LightCookieSprite: {Cookie}";
        Write("Assets/Area.prefab", Light(1, 3, fields) + Light(2, 2, fields) + Light(3, 3, "m_LightCookieSprite: {fileID: 0}") +
            Light(4, 3, fields + "\n  m_DeprecatedPointLightCookieSprite: " + Cookie));
        if (lost) Assert.Equal(CookieLoss, Assert.Single(Migration()).Code);
        else Assert.Empty(Migration());
    }

    [Theory]
    [InlineData("m_LightCookieSprite == null", LegacyWrite, false)]
    [InlineData("m_DeprecatedPointLightCookieSprite != null", LegacyWrite, false)]
    [InlineData("m_ComponentVersion < 3", "m_LightCookieSprite = null;", true)]
    [InlineData("m_ComponentVersion < 3", "/* " + LegacyWrite + " */", false)]
    public void RequireADestructiveCookieWrite(string guard, string write, bool lost)
    {
        Package(guard: guard, write: write);
        Write("Assets/Room.unity", Light(2, 3, "m_LightCookieSprite: " + Cookie));
        if (lost) Assert.Equal(CookieLoss, Assert.Single(Migration()).Code);
        else Assert.Empty(Migration());
    }

    [Fact]
    public void CompareBothWrappedCookieGuidsAndBindWrappedScripts()
    {
        Package();
        string cookie = Cookie.Replace(", guid:", ",\n    guid:");
        string fields = "m_LightCookieSprite: " + cookie + "\n  m_DeprecatedPointLightCookieSprite: ";
        Write("Assets/Area.unity", (Light(1, 3, fields + cookie) +
            Light(2, 3, fields + cookie.Replace(ResourceGuid, FeatureGuid))).Replace("11500000, guid:", "11500000,\r\n    guid:"));
        Assert.Contains("Light2D &2 ", Assert.Single(Findings(CookieLoss)));
    }

    [Theory]
    [InlineData("manifest.json")]
    [InlineData("packages-lock.json")]
    public void KeepLocalSlotChecksWithoutPackageSource(string manifest)
    {
        Write("Packages/" + manifest, """{"dependencies":{"com.unity.render-pipelines.universal":"17.6.0"}}""");
        Renderer($"\n  - {{fileID: 7, guid: {ResourceGuid}, type: 2}}\n  - {{fileID: 2}}\n  - {{fileID: 0}}\n  - {{fileID: 9}}\n  - {{fileID: 3}}",
            Feature(2, $"shader: {{fileID: 4800000, guid: {ResourceGuid}, type: 3}}") +
            "--- !u!114 &3\nMonoBehaviour:\n  m_Script: {fileID: 0}\n");
        var issues = Findings(FeatureUnbound);
        Assert.Equal(3, issues.Length);
        foreach (int slot in new[] { 2, 3, 4 }) Assert.Contains(issues, issue => issue.Contains($"m_RendererFeatures[{slot}]"));
    }

    [Fact]
    public void ResolveEachPackageOnceAcrossOverlappingCaches()
    {
        const string local = "Library/PackageCache/";
        const string external = "External/";
        const string source = Universal + "@17.6.0";
        Package(package: external + source, shader: "position.xy += _FalloffOffset;");
        Package(package: local + source);
        foreach (string cache in new[] { local, external })
        {
            Write(cache + source + "/Filter.cs", "class Filter : ScriptableRendererFeature {}");
            Write(cache + source + "/Filter.cs.meta", "guid: " + FeatureGuid);
            Write(cache + "com.unity.2d.common@15.0.0/Effect.shader", "");
            Write(cache + "com.unity.2d.common@15.0.0/Effect.shader.meta", "guid: " + ResourceGuid);
        }
        Write(external + "com.unity.2d.common@15.0.0/Stale.mat", "");
        Write(external + "com.unity.2d.common@15.0.0/Stale.mat.meta", "guid: " + MissingGuid);
        Write("Assets/Area.unity", Light(1, 1, "m_ShapeLightFalloffOffset: {x: 1, y: 0}"));
        Renderer(" [{fileID: 2}]", Feature(2, $"shader: {{fileID: 4800000, guid: {ResourceGuid}, type: 3}}" +
            $"\n    material: {{fileID: 2100000, guid: {MissingGuid}, type: 2}}"));
        var issues = Migration("--package-cache", Path.Combine(Project, external));
        Assert.Equal(2, issues.Length);
        Assert.Contains(issues, i => i.Code == OffsetIgnored);
        Assert.Contains(issues, i => i.Code == FeatureUnbound && i.Detail.Contains("material GUID " + MissingGuid));
        Directory.Delete(Path.Combine(Project, local), true);
        Assert.Empty(Migration("--package-cache", Path.Combine(Project, external)));
    }

    [Fact]
    public void IdentifyBrokenSlotsAndScriptsByLocalFileId()
    {
        Package();
        Renderer("\n  - {fileID: 0}\n  - {fileID: -2}\n  - {fileID: 3}\n  - {fileID: 4}",
            Feature(3) + "--- !u!114 &4\nMonoBehaviour:\n  m_Script: {fileID: 0}\n");
        var results = Findings(FeatureUnbound);
        Assert.Equal(4, results.Length);
        for (int i = 0; i < 4; i++) Assert.Contains(results, d => d.StartsWith("HIGH:") && d.Contains($"m_RendererFeatures[{i}]"));
    }

    [Fact]
    public void FollowExternalFeaturesAndOnlyActiveShaderAndMaterialBindings()
    {
        Package();
        Write("Assets/Filter.cs", "class Filter : ScriptableRendererFeature { }");
        Write("Assets/Filter.cs.meta", "guid: " + FeatureGuid);
        Write("Assets/Effect.asset.meta", "guid: " + ResourceGuid);
        const string missing = "effect: {fileID: 4800000, guid: eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee, type: 3}";
        Write("Assets/Effect.asset", Feature(7, missing, 0) + Feature(8, missing + "\n    pass: {fileID: 2100000, guid: dddddddddddddddddddddddddddddddd, type: 2}") + Feature(9, missing));
        Renderer($"\n  - {{fileID: 7, guid: {ResourceGuid}, type: 2}}\n  - {{fileID: 8, guid: {ResourceGuid}, type: 2}}");
        var results = Findings(FeatureUnbound);
        Assert.Equal(2, results.Length);
        Assert.All(results, d => Assert.StartsWith("MEDIUM: Renderer &1 m_RendererFeatures[1] active feature &8", d));
        Write(Urp + "/Shaders/Example.shader", "");
        Write(Urp + "/Shaders/Example.shader.meta", "guid: eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee");
        Write("Assets/Example.mat", "");
        Write("Assets/Example.mat.meta", "guid: dddddddddddddddddddddddddddddddd");
        Assert.Empty(Migration());
    }

    [Theory]
    [InlineData("enabled ? _ShapeLightFalloffOffset.xy : 0")]
    [InlineData("enabled ? 0 : light.falloffOffset")]
    public void RecognizeFalloffInEitherShaderBranch(string expression)
    {
        Package(shader: $"position.xy += {expression};");
        Write("Assets/Area.unity", Light(1, 1, "m_ShapeLightFalloffOffset: {x: 1, y: 0}"));
        Assert.Empty(Migration());
    }

    [Fact]
    public void FollowWrappedRendererSlotsScriptsAndResources()
    {
        Package();
        Write("Assets/Effect.asset.meta", "guid: " + ResourceGuid);
        Write("Assets/Effect.asset", Feature(7,
            $"shader: {{fileID: 4800000,\n      guid: {MissingGuid}, type: 3}}\n    material: {{fileID: 2100000, guid:\n      {MissingGuid}, type: 2}}")
            .Replace("11500000, guid:", "11500000,\n    guid:"));
        Write("Assets/Filter.cs", "class Filter : ScriptableRendererFeature {}");
        Write("Assets/Filter.cs.meta", "guid: " + FeatureGuid);
        Write("Assets/Pipeline.asset", $$"""
            --- !u!114 &1
            MonoBehaviour:
              m_Script: {fileID: 11500000,
                guid: {{RendererGuid}}, type: 3}
              m_RendererFeatures: [{fileID: 7,
                guid: {{ResourceGuid}}, type: 2}]
            """);
        var issues = Findings(FeatureUnbound);
        Assert.Equal(2, issues.Length);
        Assert.Contains(issues, i => i.Contains("shader GUID " + MissingGuid));
        Assert.Contains(issues, i => i.Contains("material GUID " + MissingGuid));
    }

    [Fact]
    public void ResolveShaderIncludesAndIgnoreDisabledBranches()
    {
        Package();
        Write(Urp + "/Shaders/2D/Light2D.shader", """
            HLSLPROGRAM
            #include "Offset.hlsl"
            ENDHLSL
            """);
        Write("Assets/Area.prefab", Light(1, 1, "m_ShapeLightFalloffOffset: {x: 1, y: 0}"));
        const string use = "void vertex() { position.xy += _FalloffOffset.xy; }";
        Write(Urp + "/Shaders/2D/Offset.hlsl", "#if 0\n" + use + "\n#endif");
        Assert.Equal(OffsetIgnored, Assert.Single(Migration()).Code);
        Write(Urp + "/Shaders/2D/Offset.hlsl", use);
        Assert.Empty(Migration());
    }

    [Fact]
    public void UseTheUrpScriptIdentityWithoutInferringUnknownSourceBehavior()
    {
        Write("Packages/manifest.json", """{"dependencies":{"com.unity.render-pipelines.universal":"17.6.0"}}""");
        const string light = "073797afb82c5a1438f328866b10b3f0";
        Write("Assets/Room.prefab", Light(1, 1, "m_ShapeLightFalloffOffset: {x: 1, y: 0}", light) +
            Light(2, 3, "m_LightCookieSprite: " + Cookie, light));
        Assert.Equal(TessellationDisabled, Assert.Single(Migration()).Code);
    }

    [Theory]
    [InlineData("ScriptableRendererData")]
    [InlineData("Renderer2DData")]
    [InlineData("UniversalRendererData")]
    public void BindCustomRendererDataAndRejectANonFeatureScript(string parent)
    {
        Package();
        Write("Assets/ExampleRenderer.cs", $"class ExampleRenderer : {parent} {{ }}");
        Write("Assets/ExampleRenderer.cs.meta", "guid: " + ResourceGuid);
        Write("Assets/Example.cs", "class Example : MonoBehaviour { }");
        Write("Assets/Example.cs.meta", "guid: " + FeatureGuid);
        Renderer(" [{fileID: -12}]", Feature(-12, "shader: {fileID: 4800000, guid: 0000000000000000F000000000000000, type: 0}" +
            "\n    material: {fileID: 2100000, guid: 0000000000000000E000000000000000, type: 0}"), ResourceGuid);
        Assert.Contains("invalid script", Assert.Single(Findings(FeatureUnbound)));
        Write("Assets/Example.cs", "class Example : ScriptableRendererFeature { }");
        Assert.Empty(Migration());
    }

    [Fact]
    public void IgnoreUnrelatedProjectsAndLookalikeScripts()
    {
        Write("Assets/Area.unity", Light(1, 1, "m_ShapeLightFalloffOffset: {x: 0, y: 1}", FeatureGuid));
        Renderer(" [{fileID: 0}]", script: FeatureGuid);
        Assert.Empty(Migration());
        Package(common: false);
        Assert.Empty(Migration());
    }
}

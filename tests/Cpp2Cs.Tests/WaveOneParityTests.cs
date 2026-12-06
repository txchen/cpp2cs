using System.Reflection.Metadata;

using System.Reflection.Metadata.Ecma335;
using System.Text.Json;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Fact]
    public void IgnoreAnAppOwnedSetterInTheUnityNamespace()
    {
        using var pe = Compile("class Replacement { void Run() {} }", "Sample");
        var reader = pe.GetMetadataReader();
        var names = new CallNames(reader);
        const string target = "Sample.dll!UnityEngine.Extensions.Adapter::set_value(System.Int32)->System.Void";
        var original = Body(1) with { Calls = [new CallSite(128, [target]) { Result = new("System.Void", default, false, null) }] };
        Assert.Empty(ShimParity.Compare(original, true, pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Run") & 0xffffff),
            reader.MethodDefinitions.ToDictionary(handle => names.Method(handle)!), Reports.Policy(null)));
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("0L", false)]
    public void MatchIndexerSettersByTheirFullSignature(string index, bool matches)
    {
        string source = $$"""
            namespace UnityEngine {
                public struct Vector3 {
                    public float this[int index] { set {} }
                    public float this[long index] { set {} }
                }
            }
            class Adapter {
                void Run(UnityEngine.Vector3 target) => Apply(target);
                void Apply(UnityEngine.Vector3 target) { target[{{index}}] = 1f; }
            }
            """;
        using var pe = Compile(source, "UnityEngine.CoreModule");
        var reader = pe.GetMetadataReader();
        var names = new CallNames(reader);
        const string target = "UnityEngine.CoreModule.dll!UnityEngine.Vector3::set_Item(System.Int32,System.Single)->System.Void";
        var original = Body(1) with { Calls = [new CallSite(128, [target]) { Result = new("System.Void", default, false, null) }] };
        var findings = ShimParity.Compare(original, true, pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Run") & 0xffffff),
            reader.MethodDefinitions.ToDictionary(handle => names.Method(handle)!), Reports.Policy(null));
        if (matches) Assert.Empty(findings);
        else Assert.Equal("SHIM_UNITY_API_MISSING", Assert.Single(findings).Code);
    }

    [Theory]
    [InlineData("Direct", true)]
    [InlineData("One", true)]
    [InlineData("Two", false)]
    [InlineData("Virtual", false)]
    [InlineData("Foreign", false)]
    public void TraceOnlyOneSameTypeNonVirtualSetterHelper(string implementation, bool matches)
    {
        const string source = """
            namespace UnityEngine { public class Renderer { public int order { set {} } } }
            class Adapter {
                void Run(UnityEngine.Renderer target) => IMPLEMENTATION(target);
                void Direct(UnityEngine.Renderer target) { target.order = 1; }
                void One(UnityEngine.Renderer target) { target.order = 1; }
                void Two(UnityEngine.Renderer target) => One(target);
                virtual void Virtual(UnityEngine.Renderer target) { target.order = 1; }
            }
            class Foreign {
                public static void Apply(UnityEngine.Renderer target) { target.order = 1; }
            }
            """;
        string text = source.Replace("virtual void", "protected virtual void", StringComparison.Ordinal);
        text = implementation == "Direct"
            ? text.Replace("=> IMPLEMENTATION(target);", "{ target.order = 1; }", StringComparison.Ordinal)
            : text.Replace("IMPLEMENTATION", implementation == "Foreign" ? "Foreign.Apply" : implementation, StringComparison.Ordinal);
        using var pe = Compile(text, "UnityEngine.CoreModule");
        var reader = pe.GetMetadataReader();
        var names = new CallNames(reader);
        string target = "UnityEngine.CoreModule.dll!UnityEngine.Renderer::set_order(System.Int32)->System.Void";
        var original = Body(1) with { Calls = [new CallSite(128, [target]) { Result = new("System.Void", default, false, null) }] };
        var findings = ShimParity.Compare(original, true, pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Run") & 0xffffff),
            reader.MethodDefinitions.ToDictionary(handle => names.Method(handle)!), Reports.Policy(null));
        if (matches) Assert.Empty(findings);
        else Assert.Equal("SHIM_UNITY_API_MISSING", Assert.Single(findings).Code);
    }
}

public sealed class BaselineReasonTests : IDisposable
{
    readonly string path = Path.GetTempFileName();
    static readonly Input Sample = new(new string('a', 64), new string('b', 64), new string('c', 64));
    static readonly string Policy = new('d', 64);
    static readonly Entry FindingKey = new(Small.Key, "CONST_FLOAT_RETURN_MISMATCH", new string('e', 64));

    [Theory]
    [InlineData(null)]
    [InlineData("Reviewed against the reference.")]
    public void RoundTripReasonAndMatchTheFinding(string? reason)
    {
        Reports.Save(path, new Baseline(1, Sample, Policy, [FindingKey with { Reason = reason }]));
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.Equal(reason != null, json.RootElement.GetProperty("findings")[0].TryGetProperty("reason", out _));
        var baseline = Reports.BaselineFor(path, Sample, Policy, key => key == Small.Key);
        Assert.Equal(reason, Assert.Single(baseline.Findings).Reason);
        List<Review> items = [new(Small.Key, "parity", 0, null, [],
            [new(FindingKey.Code, "HIGH", null, "1", "0", FindingKey.Fingerprint, false)], [])];
        Reports.Triage(items, baseline.Findings.ToHashSet(), false, path, Sample, Policy, true, _ => true);
        Assert.True(Assert.Single(items[0].Findings).Baselined);
        Assert.Equal(reason, Assert.Single(Reports.BaselineFor(path, Sample, Policy, _ => true).Findings).Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    public void RejectBlankReason(string reason)
    {
        Reports.Save(path, new Baseline(1, Sample, Policy, [FindingKey with { Reason = reason }]));
        Assert.Throws<InvalidDataException>(() => Reports.BaselineFor(path, Sample, Policy, _ => true));
    }

    public void Dispose() => File.Delete(path);
}

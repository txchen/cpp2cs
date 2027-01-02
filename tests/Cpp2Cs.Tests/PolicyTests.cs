using Xunit;

namespace Cpp2Cs.Tests;

public class PolicyTests
{
    [Theory]
    [InlineData("Engine.Core.dll!Demo.Group`1<T>+Child::Copy<T>(T&,System.Int32[,])->T[]", true)]
    [InlineData("Engine.Core.dll!Demo.Group+<>c__DisplayClass2_0::<Read>b__1()->System.Void", true)]
    [InlineData("Engine.Core.dll!Demo.Group::.ctor()->System.Void", true)]
    [InlineData("Engine.Core.dll!Demo.Group::global::System.Collections.IEnumerator.Reset()->System.Void", true)]
    [InlineData("Engine.Core!Demo.Group::Copy()->System.Void", false)]
    [InlineData("Engine.Core.dll!Demo.Group::Copy`()->System.Void", false)]
    [InlineData("Engine.Core.dll!Demo.Group::Copy(List`1<System.Int32&>)->T", false)]
    [InlineData("Engine.Core.dll!Demo.Group::Copy(System.Void)->System.Void", false)]
    [InlineData("Engine.Core.dll!Demo.Group::Copy(List`1<System.Void>)->System.Void", false)]
    [InlineData("Engine.Core.dll!Demo.Group::Copy(System.Void*)->System.Void", true)]
    [InlineData("Engine.Core.dll!Demo.Group::Copy(T&&)->T", false)]
    [InlineData("Engine.Core.dll!Demo.Group::Copy(T)->T ignored", false)]
    public void ParseExactSelector(string value, bool valid) => Assert.Equal(valid, ManagedSelector.Method(value));

    [Fact]
    public void IncludeNormalizationRevisionInPolicyHash()
    {
        var policy = Reports.Policy(null);
        Assert.Equal(11, policy.NormalizationRevision);
        var revised = policy with { NormalizationRevision = policy.NormalizationRevision + 1 };
        Assert.NotEqual(policy.Hash, revised.Hash);
    }

    [Fact]
    public void HashResolvedPolicyAndStableFacts()
    {
        Assert.Equal("cpp2cs.m4.31", ParityOptions.PolicyVersion);
        string config = Path.GetTempFileName();
        try
        {
            File.WriteAllText(config, """{"schemaVersion":1,"includeDebug":true,"checkFloatMultiplicity":true,"extraGameCalls":true}""");
            Assert.Equal(Reports.Policy(config).Hash, Reports.Policy(null, true, true, true).Hash);
            Assert.NotEqual(Reports.Policy(config).Hash, Reports.Policy(null, true, false, true).Hash);
            Assert.NotEqual(Reports.Policy(config).Hash, Reports.Policy(null, true, true, false).Hash);
        }
        finally { File.Delete(config); }
        string Hash(string generated, string offset, string path, string detail) => Reports.Fingerprint(["Sample.dll!0x06000001", "DELEGATE_ORDER_MISMATCH", generated, offset, path, detail]);
        string first = Hash("<Owner>b__1_0", "IL_0012", "/tmp/run-a/tree.cs", "u32 -2, 3");
        string Next(string detail) => Hash("<Owner>b__8_6", "IL_0100", "/tmp/run-b/tree.cs", detail);
        Assert.Equal(first, Next("u32 -2, 3"));
        Assert.NotEqual(first, Next("u32 2, 3"));
        Assert.NotEqual(first, Next("u64 -2, 3"));
        Assert.NotEqual(first, Next("u32 3, -2"));
    }
}

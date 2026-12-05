using Microsoft.Extensions.AI;
using Xunit;

namespace Cpp2Cs.Tests;

public class RepairGuardTests
{
    [Fact]
    public void RequireEncryptedRemoteEndpoint()
    {
        Assert.Throws<InvalidDataException>(() => ChatProvider.Endpoint("http://example.org/v1"));
        Assert.Throws<InvalidDataException>(() => ChatProvider.Endpoint("http://localhost.example.org/v1"));
        Assert.Throws<InvalidDataException>(() => ChatProvider.Endpoint("https://user:secret@example.org/v1"));
        Assert.Equal("https", ChatProvider.Endpoint("https://example.org/v1").Scheme);
        foreach (var host in new[] { "localhost", "127.0.0.1", "[::1]" }) Assert.Equal("http", ChatProvider.Endpoint($"http://{host}:8000/v1").Scheme);
    }

    [Fact]
    public void CacheIdentityIncludesSelectedBytesSiblingsAndPublicConfiguration()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string adapter = Path.Combine(root, "Adapter.DLL"), sibling = Path.Combine(root, "Sibling.DLL");
            string Digest() => ChatProvider.AdapterDigest(adapter, "Factory");
            File.WriteAllBytes(adapter, [1]);
            File.WriteAllBytes(sibling, [2]);
            string first = Digest();
            File.WriteAllBytes(adapter, [3]);
            Assert.NotEqual(first, Digest());
            string second = Digest();
            File.WriteAllBytes(sibling, [4]);
            Assert.NotEqual(second, Digest());
            byte[] Key(string uri, string model)
            {
                using var provider = new ChatProvider(new ModelRepairTests.Script(_ => "", metadata: new("provider", new Uri(uri), model)), Digest());
                var session = new RepairSession(provider, "alias", "", 2, 1);
                return session.Key(new("a", "b", "c"), "policy", "method", "slice", "declaration", []);
            }
            var key = Key("https://example.org/one", "a");
            Assert.NotEqual(key, Key("https://example.org/two", "a"));
            Assert.NotEqual(key, Key("https://example.org/one", "b"));
            Assert.Equal(key, Key("https://user:secret@example.org/one?token=secret", "a"));
        }
        finally { Directory.Delete(root, true); }
    }

    public static class ConfiguredAdapter
    {
        public static IChatClient Create() => new ModelRepairTests.Script(_ => "");
        public static string SettingsFingerprint() => (string)AppContext.GetData("Cpp2Cs.Tests.AdapterSettings")!;
    }

    [Fact]
    public void AdapterSettingsChangeResponseKeys()
    {
        using var provider = ChatProvider.Load(typeof(ConfiguredAdapter).Assembly.Location + "#" + typeof(ConfiguredAdapter).FullName);
        byte[] Key(string settings)
        {
            AppContext.SetData("Cpp2Cs.Tests.AdapterSettings", settings);
            return new RepairSession(provider, "model", "", 2, 1).Key(new("a", "b", "c"), "policy", "method", "slice", "declaration", []);
        }
        try
        {
            var first = Key("temperature=0");
            Assert.NotEqual(first, Key("temperature=0.5"));
            Assert.Equal(first, Key("temperature=0"));
        }
        finally { AppContext.SetData("Cpp2Cs.Tests.AdapterSettings", null); }
    }

    [Fact]
    public void ReserveOwnershipAndCacheAgainstBaselineWrites()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            foreach (string file in new[] { "accepted-bodies.json", "CACHE.SQLITE" }) Assert.Throws<InvalidDataException>(() => Reports.CheckBaselineDestination(Path.Combine(root, file), root, null));
            Reports.CheckBaselineDestination(Path.Combine(root, "baseline.json"), root, null);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ReserveBaselinePathsThroughDirectoryAliases()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string real = Directory.CreateDirectory(Path.Combine(root, "real", "workspace")).FullName;
            string link = Path.Combine(root, "alias");
            Directory.CreateSymbolicLink(link, Path.GetDirectoryName(real)!);
            string alias = Path.Combine(link, "workspace");
            Directory.CreateDirectory(Path.Combine(real, "src", "nested"));
            foreach (var (workspace, destination) in new[] { (alias, real), (real, alias) })
            {
                foreach (string file in new[] { "accepted-bodies.json", "cache.sqlite", Path.Combine("src", "nested", "baseline.json") })
                    Assert.Throws<InvalidDataException>(() => Reports.CheckBaselineDestination(Path.Combine(destination, file), workspace, null));
                Reports.CheckBaselineDestination(Path.Combine(destination, "baseline.json"), workspace, null);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RejectLegacyBaseline()
    {
        string path = Path.GetTempFileName();
        try
        {
            var input = new Input("pe", "metadata", "references");
            Reports.Save(path, new Baseline(1, input, "2b5e39da1a0649ebbc977643c5d048fe34c8b1dfcfbd1bcaa7e4e57c525febbc", []));
            Assert.Throws<InvalidDataException>(() => Reports.BaselineFor(path, input, Reports.Policy(null).Hash, _ => true));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RepairParameterlessLoopWithoutPublishingOnProviderFailure()
    {
        var sample = new BinarySample();
        sample.Data(264, 0, 0, 8 << 16);
        byte[] loop = [0xb8, 3, 0, 0, 0, 0x83, 0xe8, 1, 0x83, 0xf8, 0, 0x7f, 0xf8, 0xc3];
        loop.CopyTo(sample.Image, 512);
        sample.Files((pe, metadata) =>
        {
            string workspace = Path.Combine(Path.GetDirectoryName(pe)!, "work");
            string[] args = ["lift", "--tier", "2", "--chat-client", "test", "--model", "script", "--binary", pe, "--metadata", metadata, "--out", workspace, "--reference", Path.Combine(AppContext.BaseDirectory, "reference")];
            const string passing = "{ int EAX = 3; Again: EAX -= 1; if (EAX > 0) goto Again; return EAX; }";
            int Run(ModelRepairTests.Script client) => Program.Execute(args, _ => new(client, "test"));
            string[] offline = ["lift", "--binary", pe, "--metadata", metadata, "--out", workspace, "--reference", Path.Combine(AppContext.BaseDirectory, "reference")];
            Assert.Equal(2, Program.Main(offline));
            string source = Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories).Single();
            string scaffold = File.ReadAllText(source), edited = scaffold.Replace("throw new global::System.NotImplementedException();", "return 1234567;");
            Assert.NotEqual(scaffold, edited);
            File.WriteAllText(source, edited);
            var blocked = new ModelRepairTests.Script(_ => passing);
            Assert.Equal(1, Run(blocked));
            Assert.Equal(0, blocked.Calls);
            Assert.Equal(1, Program.Main(offline));
            Assert.Equal(edited, File.ReadAllText(source));
            File.WriteAllText(source, scaffold);
            foreach (string finish in new[] { "content_filter", "length", "tool_calls" })
            {
                var choice = System.Text.Json.JsonSerializer.SerializeToElement(new { message = new { content = passing }, finish_reason = finish });
                var response = OpenAiClient.Decode(choice);
                Assert.Equal(finish, response.FinishReason?.Value);
                Assert.Equal(3, Run(new(_ => response.Text, response.FinishReason)));
                Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            }
            Assert.False(File.Exists(Path.Combine(workspace, "cache.sqlite")));
            var correct = new ModelRepairTests.Script(_ => passing);
            Assert.Equal(0, Run(correct));
            Assert.Equal(1, correct.Calls);
            Assert.True(Directory.Exists(Path.Combine(workspace, "verified")));
            using var cancel = new CancellationTokenSource();
            var interrupted = new ModelRepairTests.Script(_ => passing, close: cancel.Cancel);
            Assert.Equal(3, Program.Execute(args, _ => new(interrupted, "test"), cancel.Token));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal(0, Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Passed);
            var cleanup = new ModelRepairTests.Script(_ => passing, failDispose: true);
            Assert.Equal(3, Run(cleanup));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            var provider = new ChatProvider(cleanup, "test");
            Assert.Equal("Cannot close the chat provider.", Assert.Throws<IOException>(provider.Dispose).Message);
            return 0;
        });
    }
}

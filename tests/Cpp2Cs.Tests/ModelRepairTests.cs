using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.AI;
using Xunit;

namespace Cpp2Cs.Tests;

public class ModelRepairTests
{
    internal sealed class Script(Func<ChatMessage[], string> answer, ChatFinishReason? reason = null, bool failDispose = false, ChatClientMetadata? metadata = null, Action? close = null) : IChatClient
    {
        public int Calls;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer(messages.ToArray()))) { FinishReason = reason ?? ChatFinishReason.Stop });
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type type, object? key = null) => type == typeof(ChatClientMetadata) ? metadata : null;
        public void Dispose() { close?.Invoke(); if (failDispose) throw new InvalidOperationException("fixture-private-value"); }
    }

    [Fact]
    public void RejectChatOptionsBeforeOfflineRecovery()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Small.Create(root);
            string[] args = ["lift", "--binary", Path.Combine(root, "small.dll"), "--metadata", Path.Combine(root, "global-metadata.dat"), "--reference", Path.Combine(root, "refs"), "--out", Path.Combine(root, "work")];
            Assert.Equal(0, Program.Execute(args, _ => throw new InvalidOperationException()));
            foreach (string option in new[] { "--attempts", "--model", "--cache", "--chat-client" }) Assert.Equal(1, Program.Main([.. args, option, "2"]));
            Assert.Equal(1, Program.Main([.. args, "--tier", "1", "--model", "test"]));
            Assert.Equal(1, Program.Main([.. args, "--tier", "1", "--chat-client", "openai"]));
            Assert.Equal(1, Program.Main([.. args, "--tier", "2", "--attempts", "4", "--model", "test", "--chat-client", "openai"]));
            foreach (string selector in new[] { "absent.dll#Factory", typeof(Program).Assembly.Location + "#Missing", typeof(Program).Assembly.Location + "#Cpp2Cs.Program" }) Assert.Equal(1, Program.Main([.. args, "--tier", "1", "--model", "test", "--chat-client", selector]));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void KeyChangesWithEvidence()
    {
        using var provider = new ChatProvider(new Script(_ => ""), "adapter");
        var session = new RepairSession(provider, "model", "", 2, 1);
        var input = new Input("pe", "metadata", "dependencies");
        List<ChatMessage> request = [new(ChatRole.User, "body")];
        byte[] Key(RepairSession s, Input i, string policy, string slice) => s.Key(i, policy, Small.Key, slice, "int Read()", request);
        byte[] key = Key(session, input, "policy", "slice");
        Assert.Equal(32, key.Length);
        Assert.NotEqual(key, Key(session, input, "policy", "changed slice"));
        Assert.NotEqual(key, Key(session, input with { ReferencesSha256 = "changed" }, "policy", "slice"));
        Assert.NotEqual(key, Key(session, input, "changed policy", "slice"));
        Assert.NotEqual(key, Key(session with { Model = "changed model" }, input, "policy", "slice"));
        request.Add(new(ChatRole.Assistant, "prior candidate"));
        Assert.NotEqual(key, Key(session, input, "policy", "slice"));
    }

    [Theory]
    [InlineData(27,32)]
    [InlineData(29,32)]
    [InlineData(31,36)]
    [InlineData(31,36,true)]
    [InlineData(29,32,false,true)]
    [InlineData(27,32,false,false,true)]
    public void RecoverTwoBodies(int version, int stride, bool loop = false, bool table = false, bool renumber = false)
    {
        bool family = version == 27;
        const string familyBody = "{ return Local(); static int Local() => 31; }";
        string declarations = string.Join(" ", Enumerable.Range(0, 31).Select(n => $"public static int Read{n}({(n < 2 ? "int value" : "")}) " + (n == 0 ? "{ return Local(); static int Local() => -1; }" : "=> 0;")));
        var sample = new BinarySample(version, stride);
        sample.Word(48, 32); sample.Pointer(56, 1024);
        sample.Data(264, 0, 0, 8 << 16);
        sample.Set(19, 64, 32);
        sample.Set(19, 84, 0x02000002);
        var row = sample.Tables[5].ToArray(); sample.Tables[5].Clear();
        for (int n = 0; n < 32; n++)
        {
            sample.Tables[5].AddRange(row);
            sample.Set(5, n * stride, sample.Name(family && n == 31 ? renumber ? "<Read0>g__Local|8_0" : "<Read0>g__Local|0_0" : "Read" + n));
            sample.Set(5, (n + 1) * stride - 12, 0x06000001 + n);
            int entry = n < 2 ? n * 64 : 128 + 8 * (n - 2);
            sample.Word(1024 + 8 * n, BinarySample.Base + 4096 + (uint)entry);
            byte[] body = [0xb8, .. BinarySample.Words(n), 0xc3];
            if (n < 2)
            {
                sample.Set(5, (n + 1) * stride - 20, n);
                sample.Set(5, (n + 1) * stride - 4, 0x1ffff);
                sample.Tables[10].AddRange(BinarySample.Words(sample.Name("value"), 0x08000001 + n, 0));
                body = loop ? [0x89, 0xc8, 0x83, 0xf8, 0, 0x7e, 8, 0x83, 0xe8, 1, 0x83, 0xf8, 0, 0x7f, 0xf8, 0xc3] : [0x85, 0xc9, 0x74, 16, 0x83, 0xf9, 1, 0x74, 17, 0x83, 0xf9, 2, 0x74, 18, 0x89, 0xc8, 0x83, 0xc0, 1, 0xc3, 0xb8, 7, 0, 0, 0, 0xc3, 0xb8, 8, 0, 0, 0, 0xc3, 0xb8, 9, 0, 0, 0, 0xc3];
            }
            if (table && n < 2)
            {
                int rows = 2048 + n * 64;
                body = [0x89, 0xc8, 0x83, 0xf8, 2, 0x77, 25, 0x48, 0x8d, 0x15, .. BinarySample.Words(-0x100e - entry), 0x8b, 0x8c, 0x82, .. BinarySample.Words(8192 + rows), 0x48, 1, 0xd1, 0xff, 0xe1, 0, 0, 0, 0, 0, 0, 0xb8, 7, 0, 0, 0, 0xc3, 0xb8, 8, 0, 0, 0, 0xc3, 0xb8, 9, 0, 0, 0, 0xc3];
                sample.Data(rows, 4096 + entry + 38, 4096 + entry + 44, 4096 + entry + 38);
            }
            if (family && n == 31) sample.Set(5, (n + 1) * stride - 8, 0x93);
            if (family && n == 0) body = [0x48, 0x83, 0xec, 40, 0xe8, .. BinarySample.Words(128 + 8 * 29 - 9), 0x48, 0x83, 0xc4, 40, 0xc3];
            body.CopyTo(sample.Image, 512 + entry);
        }
        if (version == 27 && !renumber && Environment.GetEnvironmentVariable("CPP2CS_MODEL_FIXTURE") is string export)
        {
            if (Directory.EnumerateFileSystemEntries(export).Any()) throw new InvalidOperationException("Select an empty fixture directory.");
            Small.Create(Path.Combine(export, "small"));
            Small.Create(Path.Combine(export, "family"), declarations);
            File.WriteAllBytes(Path.Combine(export, "repair.dll"), sample.Image);
            File.WriteAllBytes(Path.Combine(export, "global-metadata.dat"), sample.Metadata());
        }
        sample.Files((pe, metadata) =>
        {
            string root = Path.GetDirectoryName(pe)!, workspace = Path.Combine(root, "work"), cache = Path.Combine(root, "cache.sqlite");
            string[] args = ["lift", "--tier", loop || family ? "2" : "1", "--model", "script", "--chat-client", "test", "--out", workspace, "--cache", cache, "--binary", pe, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference")];
            if (family)
            {
                Small.Create(Path.Combine(root, "family"), declarations);
                string dummy = Path.Combine(root, "family", "dummy");
                if (renumber)
                {
                    string file = Path.Combine(dummy, "Sample.dll");
                    byte[] image = File.ReadAllBytes(file);
                    int offset = image.AsSpan().IndexOf("<Read0>g__Local|0_0\0"u8);
                    Assert.True(offset >= 0);
                    "<Read0>g__Local|8_0\0"u8.CopyTo(image.AsSpan(offset));
                    File.WriteAllBytes(file, image);
                }
                args = [.. args, "--dummy", dummy];
            }
            int Run(Script client, params string[] extra) => Program.Execute([.. args, .. extra], _ => new(client, "script-v1"));
            string passing = loop ? "{ unchecked { int EAX = @value; if (EAX <= 0) goto Done; Again: EAX -= 1; if (EAX > 0) goto Again; Done: return EAX; } }" : "{ return @value == 0 ? 7 : @value == 1 ? 8 : @value == 2 ? 9 : @value + 1; }";
            if (table) passing = "{ switch (@value) { case 0: return 8; case 1: return 9; case 2: return 8; default: return 7; } }";
            if (family && !renumber)
            {
                string candidate = Path.Combine(root, "owner.cs"), target = Path.Combine(root, "direct");
                string[] apply = ["apply", "--binary", pe, "--metadata", metadata, "--reference", Path.Combine(AppContext.BaseDirectory, "reference"), "--dummy", Path.Combine(root, "family", "dummy"), "--out", target, "--method", Small.Key, "--candidate", candidate];
                File.WriteAllText(candidate, "{ return Local(); static int Local() => 0; }");
                Assert.Equal(2, Program.Main(apply));
                Assert.False(Directory.Exists(Path.Combine(target, "src")));
                File.WriteAllText(candidate, familyBody);
                Assert.Equal(0, Program.Main(["scaffold", .. apply[1..^4]]));
                string familySource = Directory.GetFiles(Path.Combine(target, "src"), "*.cs", SearchOption.AllDirectories).Single();
                string scaffold = File.ReadAllText(familySource);
                var syntax = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(scaffold).GetRoot();
                var childBody = syntax.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
                    .Single(m => m.Identifier.Text == Declarations.Id("<Read0>g__Local|0_0")).Body!.Span;
                string edited = scaffold[..childBody.Start] + "{ return 42; }" + scaffold[childBody.End..];
                File.WriteAllText(familySource, edited);
                Assert.Equal(1, Program.Main(apply));
                Assert.Equal(edited, File.ReadAllText(familySource));
                File.WriteAllText(familySource, scaffold);
                Assert.Equal(0, Program.Main(apply));
                Assert.Equal(2, Reports.Load<Report>(Path.Combine(target, "needs-review.json")).Passed);
                string accepted = File.ReadAllText(familySource);
                string modified = accepted.Replace("Local() => 31", "Local() => 42");
                Assert.NotEqual(accepted, modified);
                File.WriteAllText(familySource, modified);
                Assert.Equal(1, Program.Main(apply));
                Assert.Equal(modified, File.ReadAllText(familySource));
                File.WriteAllText(familySource, accepted);
                Assert.Equal(0, Program.Main(apply));
                Assert.False(Directory.Exists(Path.Combine(target, "verified")));
            }
            using var peers = new Barrier(2);
            var script = new Script(messages =>
            {
                if (family && !peers.SignalAndWait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                bool owner = messages[1].Text.Contains("generated child", StringComparison.Ordinal);
                return messages.Length switch
                {
                    2 => "{ return missing; }",
                    4 when messages[^1].Text.Contains("CS0103 [9,7]") => owner ? "{ return Local(); static int Local() => 0; }" : "{ return 0; }",
                    6 when owner && messages[^1].Text.Contains("CONST_INT_RETURN_MISMATCH") => familyBody,
                    6 when !owner && messages[^1].Text.Contains("expected", StringComparison.OrdinalIgnoreCase) => passing,
                    _ => throw new InvalidOperationException()
                };
            });
            var interrupted = new Script(_ => throw new OperationCanceledException());
            Assert.Equal(3, Run(interrupted));
            Assert.InRange(interrupted.Calls, 1, 2);
            Assert.False(File.Exists(cache));
            var exit = Run(script, "--attempts", "3");
            Assert.True(exit == 0, File.ReadAllText(Path.Combine(workspace, "needs-review.json")));
            Assert.Equal(6, script.Calls);
            string published = File.ReadAllText(Directory.GetFiles(Path.Combine(workspace, "verified"), "*.cs", SearchOption.AllDirectories).Single());
            Assert.Equal(family ? 1 : 2, published.Split(passing, StringSplitOptions.None).Length - 1);
            if (family)
            {
                Assert.Contains(familyBody, published);
                Assert.Equal(32, Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Passed);
                using var dll = new PEReader(File.OpenRead(Path.Combine(workspace, "verified", "Sample.dll")));
                var reader = dll.GetMetadataReader();
                Assert.Equal(32, reader.MethodDefinitions.Count);
                var child = reader.MethodDefinitions.Single(h => reader.StringComparer.Equals(reader.GetMethodDefinition(h).Name, "<Read0>g__Local|0_0"));
                var owner = reader.MethodDefinitions.Single(h => reader.StringComparer.Equals(reader.GetMethodDefinition(h).Name, "Read0"));
                var il = CilBody.Read(dll.GetMethodBody(reader.GetMethodDefinition(owner).RelativeVirtualAddress), reader);
                Assert.Equal(MetadataTokens.GetToken(child), MetadataTokens.GetToken(Assert.Single(il.Instructions, i => i.Op.Name == "call").Member));
            }
            Directory.Delete(workspace, true);
            Assert.Equal(0, Run(script, "--attempts", "3"));
            Assert.Equal(6, script.Calls);
            string source = Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories).Single();
            if (version == 31 && !loop)
            {
                string prior = File.ReadAllText(source);
                foreach (string attribute in new[] { "assembly: System.Reflection.AssemblyTitle(\"Changed\")", "assembly: System.Runtime.CompilerServices.CompilationRelaxations(0)", "module: System.CLSCompliant(false)", "assembly: System.Reflection.AssemblyVersion(\"9.0.0.0\")" })
                {
                    File.WriteAllText(source, $"[{attribute}]\n" + prior);
                    Assert.Equal(2, Program.Main(["verify", "--out", workspace, .. args.Skip(11)]));
                    Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
                }
                File.WriteAllText(source, prior);
            }
            if (family && !renumber)
            {
                string prior = File.ReadAllText(source);
                string edited = prior.Replace(passing, "{ return 1234567; }");
                string reset = edited.Replace("return 2;", "throw new global::System.NotImplementedException();");
                Assert.NotEqual(edited, reset);
                File.WriteAllText(source, reset);
                string ownership = Path.Combine(workspace, "accepted-bodies.json"), digests = File.ReadAllText(ownership);
                string[] offline = ["lift", "--out", workspace, .. args.Skip(11)];
                Assert.Equal(0, Program.Main([.. offline, "--method", "Sample.dll!0x06000003"]));
                Assert.Equal(edited, File.ReadAllText(source));
                Assert.Equal(digests, File.ReadAllText(ownership));
                Assert.Equal(1, Run(script, "--method", "Sample.dll!0x06000002"));
                Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
                Assert.Equal(1, Program.Main(offline));
                string withoutLocal = prior.Replace(familyBody, "{ return 1234567; }");
                File.WriteAllText(source, withoutLocal.Replace("return 2;", "throw new global::System.NotImplementedException();"));
                Assert.Equal(0, Program.Main([.. offline, "--method", "Sample.dll!0x06000003"]));
                Assert.Equal(withoutLocal, File.ReadAllText(source));
                Assert.Equal(digests, File.ReadAllText(ownership));
                Assert.Equal(1, Run(script, "--method", Small.Key));
                Assert.Equal(2, Program.Main(["verify", .. offline[1..]]));
                Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
                Assert.Equal(6, script.Calls);
            }
            Directory.Delete(workspace, true);
            File.Delete(cache);
            var wrong = new Script(messages => messages[1].Text.Contains(Small.Key, StringComparison.Ordinal) ? family ? familyBody : passing : "{ return 0; }");
            Assert.Equal(2, Run(wrong));
            Assert.Equal(3, wrong.Calls);
            Assert.Contains(family ? familyBody : passing, File.ReadAllText(source));
            Assert.Contains("NotImplementedException", File.ReadAllText(source));
            var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
            Assert.Equal(2, Assert.Single(report.Items).Attempts);
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            if (version == 27)
            {
                File.Delete(cache);
                var outside = new Script(_ => "{ return 0; } public static int Outside() => 0;");
                Assert.Equal(2, Run(outside, "--method", "Sample.dll!0x06000002", "--attempts", "3"));
                Assert.Equal(2, outside.Calls);
                Assert.DoesNotContain("Outside", File.ReadAllText(source));
            }
            return 0;
        });
    }
}

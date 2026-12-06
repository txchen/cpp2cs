using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tomlyn;
using Tomlyn.Model;
using Xunit;

namespace Cpp2Cs.Tests;

[Collection("Console")]
public class LocalClientTests
{
    [Fact]
    public async Task CloseDescendantPipesWhenTheProviderExits()
    {
        var start = new ProcessStartInfo(ProviderShim.Host) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(ProviderShim).Assembly.Location);
        start.ArgumentList.Add("spawn");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal("complete", await CliProcess.Run(start, "", timeout.Token));
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "Cpp2Cs.dll"), start.ArgumentList[0]);
    }

    static Task<string> Rotate(CodexSettings settings, string gate, CancellationToken token)
    {
        var start = new ProcessStartInfo(ProviderShim.Host) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in new[] { typeof(ProviderShim).Assembly.Location, "rotate", gate }) start.ArgumentList.Add(arg);
        return settings.Run(start, "", settings.Home, token);
    }

    [Fact]
    public async Task RecoverOnlyTheNewCredentialAfterALoginConflict()
    {
        var root = Directory.CreateTempSubdirectory();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            string auth = Path.Combine(root.FullName, "auth.json"), gate = Path.Combine(root.FullName, "release");
            File.WriteAllText(auth, """{"generation":0}""");
            var rotating = Rotate(new CodexSettings(root.FullName, ""), gate, stop.Token);
            try
            {
                Assert.True(SpinWait.SpinUntil(() => File.Exists(gate + ".ready"), TimeSpan.FromSeconds(5)));
                File.WriteAllText(auth, """{"generation":9}""");
            }
            finally { File.WriteAllText(gate, ""); }
            await Assert.ThrowsAsync<CodexLoginConflict>(() => rotating);
            Assert.Equal("""{"generation":9}""", File.ReadAllText(auth));
            Assert.Empty(root.GetDirectories(".cpp2cs-*"));
            var saved = Assert.Single(root.GetFiles("auth-recovery-*.json"));
            Assert.Equal("""{"generation":1}""", File.ReadAllText(saved.FullName));
            if (OperatingSystem.IsWindows())
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                var access = saved.GetAccessControl();
                Assert.True(access.AreAccessRulesProtected);
                var rule = Assert.Single(access.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>());
                Assert.Equal(identity.User, rule.IdentityReference);
            }
            else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, saved.UnixFileMode);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task SerializeLoginRotationAcrossCalls()
    {
        var root = Directory.CreateTempSubdirectory();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var settings = new CodexSettings(root.FullName, "");
            string auth = Path.Combine(root.FullName, "auth.json"), gate = Path.Combine(root.FullName, "release");
            File.WriteAllText(auth, """{"generation":0}""");
            var first = Rotate(settings, gate, stop.Token);
            try
            {
                Assert.True(SpinWait.SpinUntil(() => File.Exists(gate + ".ready"), TimeSpan.FromSeconds(5)));
                var next = Rotate(settings, "-", stop.Token);
                File.WriteAllText(gate, "");
                await next;
            }
            finally { File.WriteAllText(gate, ""); await first; }
            Assert.Equal("""{"generation":2}""", File.ReadAllText(auth));
            Assert.Empty(root.GetDirectories(".cpp2cs-*"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void FollowWindowsExecutableExtensionOrder()
    {
        Assert.Equal(["tool.cmd", "tool.exe"], CliClient.WindowsCandidates("tool", ".BaT;.CMD;.EXE;.ps1"));
        Assert.Equal(["tool.exe", "tool.cmd"], CliClient.WindowsCandidates("tool", null));
    }

    [Fact]
    public void SubmitOneScalarMethodFromStandardInput()
    {
        var root = Directory.CreateTempSubdirectory();
        var previous = Console.In;
        try
        {
            Small.Create(root.FullName);
            string workspace = Path.Combine(root.FullName, "work");
            string[] inputs = ["--binary", Path.Combine(root.FullName, "small.dll"), "--metadata", Path.Combine(root.FullName, "global-metadata.dat"), "--reference", Path.Combine(root.FullName, "refs"), "--out", workspace];
            int Apply(string text)
            {
                using var reader = new StringReader(text);
                Console.SetIn(reader);
                return Program.Main(["apply", .. inputs, "--method", Small.Key]);
            }
            string manifest = Path.Combine(root.FullName, "candidates.json");
            const string item = """{"method":"Sample.dll!0x06000001","code":"{}"}""";
            File.WriteAllText(manifest, "{\"schemaVersion\":2,\"items\":[" + item + "]}");
            Assert.Equal(1, Program.Main(["apply", .. inputs, "--candidates", manifest]));
            foreach (var entries in new[] { "", "null", item + "," + item,
                """{"method":"A","code":"{}","extra":1}""", """{"method":"A","code":"{}","code":"{}"}""",
                """{"method":"A","code":""}""", """{"method":"A","code":null}""" })
            {
                File.WriteAllText(manifest, "{\"schemaVersion\":1,\"items\":[" + entries + "]}");
                Assert.Equal(1, Program.Main(["apply", .. inputs, "--candidates", manifest]));
            }
            Assert.False(Directory.Exists(workspace));
            File.WriteAllText(manifest, System.Text.Json.JsonSerializer.Serialize(new { schemaVersion = 1, items = new[] {
                new { method = Small.Key, code = "{ return 1.000d; }" },
                new { method = "Missing.dll!0x06000001", code = "{ return 1d; }" }
            } }));
            Assert.Equal(1, Program.Main(["apply", .. inputs, "--candidates", manifest, "--method", Small.Key]));
            Assert.Equal(1, Program.Main(["apply", .. inputs, "--candidates", manifest, "--assembly", "Sample.dll"]));
            Assert.False(Directory.Exists(workspace));
            Assert.Equal(2, Program.Main(["apply", .. inputs, "--candidates", manifest]));
            Assert.Contains("1.000d", File.ReadAllText(Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories).Single()));
            Assert.Equal(1, Apply(""));
            Assert.Equal(0, Apply("```\npublic static double Read() { return 1.00; }\n```"));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal(0, Program.Main(["lift", .. inputs]));
            Assert.Equal(0, Program.Main(["verify", .. inputs]));
            string source = Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories).Single();
            Reports.Save(manifest, new CandidateList(1, [new("Sample.dll!0x06000009", "{}")]));
            string report = Path.Combine(workspace, "needs-review.json");
            File.Move(report, report + ".saved");
            Assert.Equal(1, Program.Main(["apply", .. inputs, "--candidates", manifest]));
            Assert.True(Directory.Exists(Path.Combine(workspace, "verified")));
            File.Move(report + ".saved", report);
            Assert.Equal(2, Program.Main(["apply", .. inputs, "--candidates", manifest]));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal(0, Reports.Load<Report>(report).Passed);
            Assert.Equal(0, Program.Main(["verify", .. inputs]));
            string accepted = File.ReadAllText(source);
            Assert.Contains("1.00", accepted);
            using var cancel = new CancellationTokenSource();
            string[] repair = ["lift", .. inputs, "--tier", "1", "--chat-client", "test", "--model", "fixture"];
            Assert.Equal(3, Program.Execute(repair, _ => new(new ModelRepairTests.Script(_ => "", close: cancel.Cancel), "fixture"), cancel.Token));
            Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            Assert.Equal(0, Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Passed);
            string build = Path.Combine(workspace, "build");
            Directory.Move(build, build + "-previous");
            File.WriteAllText(build, "blocked");
            Assert.Equal(3, Apply("{ return 1d; }"));
            Assert.Equal(0, Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Passed);
            File.Delete(build);
            Directory.Move(build + "-previous", build);
            foreach (string rejected in new[] { "{ return invalid; }", "{ return 0; }", "{ return 1; } public static void Extra() { }" })
            {
                Assert.Equal(2, Apply(rejected));
                Assert.Equal(accepted, File.ReadAllText(source));
                Assert.False(Directory.Exists(Path.Combine(workspace, "verified")));
            }
        }
        finally { Console.SetIn(previous); root.Delete(true); }
    }

    [Fact]
    public void SelectInstalledClientsAndCacheOnlyCompleteResponses()
    {
        var sample = new BinarySample();
        sample.Data(264, 0, 0, 8 << 16);
        byte[] loop = [0xb8, 3, 0, 0, 0, 0x83, 0xe8, 1, 0x83, 0xf8, 0, 0x7f, 0xf8, 0xc3];
        loop.CopyTo(sample.Image, 512);
        sample.Files((pe, metadata) =>
        {
            string root = Path.GetDirectoryName(pe)!, bin = Path.Combine(root, "bin"), cache = Path.Combine(root, "cache.sqlite");
            Directory.CreateDirectory(bin);
            string? prior = Environment.GetEnvironmentVariable("PATH");
            const string body = "{ int EAX = 3; Again: EAX -= 1; if (EAX > 0) goto Again; return EAX; }";
            string? priorHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            string home = Directory.CreateDirectory(Path.Combine(root, "user-home")).FullName;
            File.WriteAllText(Path.Combine(home, "auth.json"), "{}");
            File.WriteAllText(Path.Combine(home, "AGENTS.md"), "private instructions");
            File.WriteAllText(Path.Combine(home, "config.toml"), """
                model = "configured-model"
                model_provider = "local"
                [model_providers.local]
                name = "Local"
                base_url = "http://127.0.0.1:11434/v1"
                env_key = "LOCAL_KEY"
                wire_api = "responses"
                query_params = { deployment = "fixture" }
                http_headers = { X-Workspace = "sample" }
                [model_providers.local.env_http_headers]
                X-Region = "FIXTURE_REGION"
                [model_providers.unused]
                name = "private"
                [mcp_servers.private]
                command = "private"
                """);
            string ScriptPath(string name) => Path.Combine(bin, name + (OperatingSystem.IsWindows() ? ".cmd" : ""));
            void Script(string name, string[] arguments, string? response)
            {
                string path = Path.Combine(bin, name), file = ScriptPath(name);
                string assembly = typeof(ProviderShim).Assembly.Location;
                if (OperatingSystem.IsWindows())
                    File.WriteAllText(file, $"@\"{ProviderShim.Host}\" \"{assembly}\" \"%~dpn0\" %*\r\n@exit /b %errorlevel%\r\n");
                else
                {
                    static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
                    File.WriteAllText(file, $"#!/bin/sh\nexec {Quote(ProviderShim.Host)} {Quote(assembly)} \"$0\" \"$@\"\n");
                    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                File.WriteAllText(path + ".args", JsonSerializer.Serialize(arguments));
                if (response != null) File.WriteAllText(path + ".reply", response);
            }
            long Rows()
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = cache, Pooling = false }.ToString());
                db.Open();
                using var query = db.CreateCommand();
                query.CommandText = "SELECT count(*) FROM responses";
                return (long)query.ExecuteScalar()!;
            }
            int attempt = 0;
            int Run(params string[] options) => Program.Main(["lift", "--tier", "2", "--chat-client", "auto", "--binary", pe, "--metadata", metadata, "--out", Path.Combine(root, "work" + ++attempt), "--cache", cache, "--reference", Path.Combine(AppContext.BaseDirectory, "reference"), .. options]);
            try
            {
                Environment.SetEnvironmentVariable("PATH", bin);
                Environment.SetEnvironmentVariable("CODEX_HOME", home);
                Assert.Equal(1, Run());
                string[] codexArgs = ["exec", "--json", "--output-schema", "../schema.json", "--ephemeral", "--skip-git-repo-check", "--disable", "shell_tool", "--disable", "unified_exec", "--disable", "view_image", "--disable", "multi_agent", "-c", "web_search=\"disabled\"", "--disable", "apps", "--disable", "plugins", "--disable", "memories", "-s", "read-only", "--color", "never", "-"];
                string[] claudeArgs = ["-p", "--output-format", "json", "--no-session-persistence", "--tools", "", "--strict-mcp-config", "--mcp-config", """{"mcpServers":{}}"""];
                string[] piArgs = ["-p", "--mode", "json", "--no-session", "--no-tools", "--no-extensions", "--no-mcp", "--no-skills", "--no-prompt-templates", "--no-context-files", "--model", "model with spaces"];
                Script("pi", piArgs, null);
                Script("claude", claudeArgs, null);
                Script("codex", codexArgs, null);
                Assert.Equal(3, Run());
                Assert.False(File.Exists(cache));
                string Json(object item) => JsonSerializer.Serialize(item);
                string codex = Json(new { type = "item.completed", item = new { type = "agent_message", text = Json(new { code = body }) } }) + "\n";
                string done = Json(new { type = "turn.completed" });
                foreach (string bad in new[] { codex, codex + "{", codex + Json(new { type = "error" }) + "\n" + done, codex + Json(new { type = "turn.failed" }) + "\n" + done, Json(new { type = "item.started", item = new { type = "command_execution" } }) + "\n" + codex + done })
                {
                    Script("codex", codexArgs, bad);
                    Assert.Equal(3, Run());
                    Assert.False(File.Exists(cache));
                }
                File.Delete(ScriptPath("codex"));
                string Claude(string? stop) => Json(new { type = "result", subtype = "success", is_error = false, stop_reason = stop, result = body });
                foreach (string? stop in new[] { null, "max_tokens", "tool_use", "model_context_window_exceeded", "unknown" })
                {
                    Script("claude", claudeArgs, Claude(stop));
                    Assert.Equal(3, Run());
                    Assert.False(File.Exists(cache));
                }
                string file = Path.Combine(home, "config.toml");
                string original = File.ReadAllText(file);
                File.WriteAllText(file, original + "\n[model_providers.local.auth]\ncommand = 'unsupported'\n");
                Script("codex", codexArgs, null);
                Assert.Equal(1, Run());
                Assert.False(File.Exists(cache));
                File.WriteAllText(file, original);
                string warning = Json(new { type = "item.completed", item = new { type = "error", message = "Startup warning" } });
                Script("codex", codexArgs, warning + "\n" + codex + done);
                Assert.Equal(0, Run());
                var config = Toml.ToModel(File.ReadAllText(Path.Combine(bin, "codex.config")));
                Assert.Equal("configured-model", config["model"]);
                Assert.Equal("local", config["model_provider"]);
                Assert.Equal("disabled", config["web_search"]);
                Assert.Equal(0L, config["project_doc_max_bytes"]);
                Assert.False(config.ContainsKey("mcp_servers"));
                var providers = (TomlTable)config["model_providers"];
                Assert.Equal("local", Assert.Single(providers.Keys));
                Assert.Equal("http://127.0.0.1:11434/v1", ((TomlTable)providers["local"])["base_url"]);
                var connection = (TomlTable)providers["local"];
                Assert.Equal("fixture", ((TomlTable)connection["query_params"])["deployment"]);
                Assert.Equal("sample", ((TomlTable)connection["http_headers"])["X-Workspace"]);
                Assert.Equal("FIXTURE_REGION", ((TomlTable)connection["env_http_headers"])["X-Region"]);
                var features = (TomlTable)config["features"];
                foreach (string feature in new[] { "shell_tool", "unified_exec", "view_image", "image_generation", "multi_agent", "multi_agent_v2", "apps", "plugins", "memories", "skill_search", "goals" })
                    Assert.Equal(false, features[feature]);
                Assert.Equal(false, ((TomlTable)((TomlTable)config["tools"])["experimental_request_user_input"])["enabled"]);
                File.Delete(ScriptPath("codex"));
                Script("claude", claudeArgs, Claude("end_turn"));
                if (!OperatingSystem.IsWindows())
                {
                    string blocked = ScriptPath("codex");
                    Script("codex", codexArgs, null);
                    File.SetUnixFileMode(blocked, UnixFileMode.OtherExecute);
                    if (CliProcess.access(blocked, 1) == 0) File.Delete(blocked);
                }
                Assert.Equal(0, Run());
                File.Delete(ScriptPath("claude"));
                void Pi(string stop) => Script("pi", piArgs, Json(new { type = "message_end", message = new { role = "assistant", stopReason = stop, content = new[] { new { type = "text", text = body } } } }));
                foreach (string incomplete in new[] { "length", "error", "aborted" })
                {
                    Pi(incomplete);
                    Assert.Equal(3, Run("--model", "model with spaces"));
                }
                Assert.Equal(2, Rows());
                Pi("stop");
                Assert.Equal(0, Run("--model", "model with spaces"));
                Assert.Equal(3, Rows());
                if (!OperatingSystem.IsWindows())
                {
                    Script("pi", piArgs, "wait");
                    foreach (string signal in new[] { "-INT", "-TERM" })
                    {
                        string active = Path.Combine(bin, "pi.active");
                        var start = new ProcessStartInfo(ProviderShim.Host) { UseShellExecute = false };
                        foreach (string arg in new[] { typeof(Program).Assembly.Location, "lift", "--tier", "2", "--chat-client", "pi", "--model", "model with spaces", "--binary", pe, "--metadata", metadata, "--out", Path.Combine(root, signal), "--reference", Path.Combine(AppContext.BaseDirectory, "reference") })
                            start.ArgumentList.Add(arg);
                        using var cli = Process.Start(start)!;
                        try
                        {
                            Assert.True(SpinWait.SpinUntil(() => File.Exists(active) || cli.HasExited, TimeSpan.FromSeconds(10)));
                            string work = File.ReadAllText(active);
                            using var send = Process.Start(new ProcessStartInfo("/bin/kill") { ArgumentList = { signal, cli.Id.ToString() } })!;
                            send.WaitForExit();
                            Assert.True(cli.WaitForExit(5000));
                            Assert.Equal(3, cli.ExitCode);
                            Assert.False(Directory.Exists(work));
                            using var lease = File.Open(Path.Combine(bin, "pi.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                            Assert.False(File.Exists(Path.Combine(root, signal, "cache.sqlite")));
                        }
                        finally
                        {
                            if (!cli.HasExited) cli.Kill(true);
                            File.Delete(active);
                        }
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", prior);
                Environment.SetEnvironmentVariable("CODEX_HOME", priorHome);
            }
            return 0;
        });
    }
}

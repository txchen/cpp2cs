using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PublishedAdapter;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed class PublishedBinaryFactAttribute : FactAttribute
{
    public PublishedBinaryFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CPP2CS_PUBLISHED_BINARY")))
            Skip = "Set CPP2CS_PUBLISHED_BINARY to a host single-file executable.";
    }
}

public class PublishedBinaryTests
{
    [PublishedBinaryFact]
    public async Task RecoverWithoutInstalledTools()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            string binary = Path.Combine(root, "Cpp2Cs");
            File.Copy(Environment.GetEnvironmentVariable("CPP2CS_PUBLISHED_BINARY")!, binary);
            string extract = Path.Combine(root, "extract");
            async Task<string> Run(string[] args, string? url = null, int expectedExit = 0)
            {
                var start = new ProcessStartInfo(binary) { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (string arg in args) start.ArgumentList.Add(arg);
                start.Environment.Clear();
                start.Environment["TMPDIR"] = root;
                start.Environment["HOME"] = root;
                start.Environment["PATH"] = "";
                start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = extract;
                if (url != null)
                {
                    start.Environment["OPENAI_BASE_URL"] = url;
                    start.Environment["http_proxy"] = "http://127.0.0.1:1";
                }
                using var child = Process.Start(start)!;
                var stdout = child.StandardOutput.ReadToEndAsync();
                var stderr = child.StandardError.ReadToEndAsync();
                try { await child.WaitForExitAsync(timeout.Token); }
                finally
                {
                    if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
                }
                string output = await stdout, errors = await stderr;
                Assert.True(child.ExitCode == expectedExit, $"{args[0]} exited with {child.ExitCode}: {errors}\n{output}");
                return expectedExit == 0 ? output : errors;
            }
            Assert.Equal(typeof(Program).Assembly.GetName().Version!.ToString(3), (await Run(["--version"])).Trim());
            Small.Create(Path.Combine(root, "small"));
            string[] inputs = ["--binary", "small/small.dll", "--metadata", "small/global-metadata.dat", "--dummy", "small/dummy", "--reference", "small/refs", "--out", "small-work"];
            await Run(["lift", .. inputs]);
            await Run(["verify", .. inputs]);
            Assert.True(File.Exists(Path.Combine(root, "small-work", "verified", "Sample.dll")));

            File.WriteAllText(Path.Combine(root, "reviews.json"), """{"version":1,"entries":[]}""");
            await Run(["ledger", "validate", "--ledger", "reviews.json"]);
            Assert.Contains("UNREVIEWED 0", await Run(["verify", .. inputs, "--ledger", "reviews.json"]));
            Assert.True(File.Exists(Path.Combine(root, "small-work", "ledger-report.json")));

            string[] dynamicArgs = ["verify-dynamic", "--binary", "small/small.dll", "--metadata", "small/global-metadata.dat",
                "--assemblies", "small-work/verified", "--unicorn", "missing-library"];
            Assert.Contains("Install Unicorn 2", await Run(dynamicArgs, expectedExit: 1));
            Assert.Contains("Eligible:", await Run([.. dynamicArgs, "--classify-only"]));
            Assert.Empty(Directory.EnumerateFiles(extract, "*unicorn*", SearchOption.AllDirectories));

            var (sample, declarations) = RepairFixture.Create();
            File.WriteAllBytes(Path.Combine(root, "repair.dll"), sample.Image);
            File.WriteAllBytes(Path.Combine(root, "repair.dat"), sample.Metadata());
            Small.Create(Path.Combine(root, "family"), declarations);
            string[] repair = ["lift", "--binary", "repair.dll", "--metadata", "repair.dat", "--dummy", "family/dummy", "--reference", "small/refs", "--tier", "2", "--attempts", "3", "--model", "script", "--chat-client"];
            string folder = Directory.CreateDirectory(Path.Combine(root, "adapter")).FullName;
            string adapter = Path.Combine(folder, "PublishedAdapter.dll");
            File.Copy(typeof(ScriptedAdapter).Assembly.Location, adapter);
            string selector = adapter + "#" + typeof(ScriptedAdapter).FullName;
            foreach (var (workspace, calls) in new[] { ("cold", 6), ("warm", 0) })
            {
                string output = await Run([.. repair, selector, "--out", workspace, "--cache", "responses.sqlite"]);
                Assert.Equal(calls, output.Split("adapter request", StringSplitOptions.None).Length - 1);
                Assert.True(File.Exists(Path.Combine(root, workspace, "verified", "Sample.dll")));
            }
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "responses.sqlite"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                connection.Open();
                using var count = connection.CreateCommand();
                count.CommandText = "SELECT COUNT(*) FROM responses";
                Assert.Equal(6L, count.ExecuteScalar());
            }
            Assert.NotEmpty(Directory.EnumerateFiles(extract, "*e_sqlite3*", SearchOption.AllDirectories));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            string url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/v1";
            Task server = Serve(listener, timeout.Token);
            Task client = Run([.. repair, "openai", "--out", "http-work"], url);
            try { await await Task.WhenAny(server, client); }
            finally
            {
                if (server.IsFaulted || client.IsFaulted) timeout.Cancel();
                await Task.WhenAll(client, server);
            }
            Assert.True(File.Exists(Path.Combine(root, "http-work", "verified", "Sample.dll")));
        }
        finally { Directory.Delete(root, true); }
    }

    static async Task Serve(TcpListener listener, CancellationToken token)
    {
        List<int> histories = [];
        for (int i = 0; i < 6; i++)
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, Encoding.Latin1, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            Assert.Equal("POST /v1/chat/completions HTTP/1.1", await reader.ReadLineAsync(token));
            int length = 0;
            while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
            {
                Assert.False(header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase));
                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(header[15..]);
            }
            Assert.InRange(length, 1, 1024 * 1024);
            char[] data = new char[length];
            Assert.Equal(length, await reader.ReadBlockAsync(data, token));
            using var json = JsonDocument.Parse(Encoding.Latin1.GetBytes(data));
            Assert.Equal("script", json.RootElement.GetProperty("model").GetString());
            var messages = json.RootElement.GetProperty("messages");
            histories.Add(messages.GetArrayLength());
            string content = ScriptedAdapter.Body(messages.GetArrayLength(), messages[1].GetProperty("content").GetString()!.Contains("generated child", StringComparison.Ordinal));
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { choices = new[] { new { message = new { content }, finish_reason = "stop" } } });
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), token);
            await stream.WriteAsync(body, token);
        }
        Assert.Equal(new[] { 2, 2, 4, 4, 6, 6 }, histories.Order());
    }
}

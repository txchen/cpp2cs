using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Cpp2Cs;

sealed class CliClient(string name, string executable, CodexSettings? codex) : IChatClient
{
    public static ChatProvider Load(string selector)
    {
        foreach (string name in selector == "auto" ? new[] { "codex", "claude", "pi" } : [selector])
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string file = Path.GetFullPath(Path.Combine(dir, name));
            if (!File.Exists(file) || CliProcess.access(file, 1) != 0) continue;
            var settings = name == "codex" ? CodexSettings.Read() : null;
            return new(new CliClient(name, file, settings), Reports.Digest(new[] { name, file, settings?.Config }), settings?.SettingsFingerprint);
        }
        throw new InvalidDataException("Install the selected CLI on PATH. Auto checks codex, claude, then pi.");
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string work = Directory.CreateDirectory(Path.Combine(dir, "work")).FullName;
            if (name == "codex") await File.WriteAllTextAsync(Path.Combine(dir, "schema.json"), """{"type":"object","properties":{"code":{"type":"string"}},"required":["code"],"additionalProperties":false}""", token);
            var start = new ProcessStartInfo(executable) { WorkingDirectory = work, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
            string[] args = name switch
            {
                "codex" => ["exec", "--json", "--output-schema", "../schema.json", "--ephemeral", "--skip-git-repo-check", "--disable", "shell_tool", "--disable", "unified_exec", "--disable", "view_image", "--disable", "multi_agent", "-c", "web_search=\"disabled\"", "--disable", "apps", "--disable", "plugins", "--disable", "memories", "-s", "read-only", "--color", "never"],
                "pi" => ["-p", "--mode", "json", "--no-session", "--no-tools", "--no-extensions", "--no-mcp", "--no-skills", "--no-prompt-templates", "--no-context-files"],
                _ => ["-p", "--output-format", "json", "--no-session-persistence", "--tools", "", "--strict-mcp-config", "--mcp-config", """{"mcpServers":{}}"""]
            };
            foreach (string arg in args) start.ArgumentList.Add(arg);
            if (options?.ModelId is string model)
            {
                start.ArgumentList.Add(name == "codex" ? "-m" : "--model");
                start.ArgumentList.Add(model);
            }
            if (name == "codex") start.ArgumentList.Add("-");
            string prompt = string.Join("\n\n", messages.Select(m => m.Role.Value + ":\n" + m.Text));
            string output = codex == null ? await CliProcess.Run(start, prompt, token) : await codex.Run(start, prompt, dir, token);
            string response = name switch { "codex" => CodexResponse(output), "claude" => ClaudeResponse(output), _ => PiResponse(output) };
            if (string.IsNullOrWhiteSpace(response)) throw new IOException();
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, response)) { FinishReason = ChatFinishReason.Stop };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new IOException("Invalid CLI completion.");
        }
        finally { Directory.Delete(dir, true); }
    }

    static string ClaudeResponse(string output)
    {
        using var record = JsonDocument.Parse(output);
        var item = record.RootElement;
        if (item.GetProperty("type").GetString() != "result" || item.GetProperty("subtype").GetString() != "success" ||
            item.GetProperty("is_error").GetBoolean() || item.GetProperty("stop_reason").GetString() is not ("end_turn" or "stop_sequence")) throw new IOException();
        return item.GetProperty("result").GetString() ?? throw new IOException();
    }

    static string CodexResponse(string output)
    {
        bool complete = false;
        string? message = null;
        using var reader = new StringReader(output);
        while (reader.ReadLine() is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var record = JsonDocument.Parse(line);
            if (complete) throw new IOException();
            var item = record.RootElement;
            switch (item.GetProperty("type").GetString())
            {
                case "thread.started":
                case "turn.started":
                    break;
                case "item.started":
                case "item.updated":
                case "item.completed":
                    var content = item.GetProperty("item");
                    // Codex 0.166 reports startup warnings as completed error items, not failed turns.
                    if (message == null && item.GetProperty("type").GetString() == "item.completed" && content.GetProperty("type").GetString() == "error") break;
                    if (content.GetProperty("type").GetString() is not ("agent_message" or "reasoning")) throw new IOException();
                    if (item.GetProperty("type").GetString() == "item.completed" && content.GetProperty("type").GetString() == "agent_message")
                        message = content.GetProperty("text").GetString();
                    break;
                case "turn.completed":
                    complete = true;
                    break;
                default: throw new IOException();
            }
        }
        if (!complete || message == null) throw new IOException();
        using var answer = JsonDocument.Parse(message);
        if (answer.RootElement.EnumerateObject().ToArray() is not [{ Name: "code" } code]) throw new IOException();
        return code.Value.GetString() ?? throw new IOException();
    }

    static string PiResponse(string output)
    {
        string response = "";
        using var reader = new StringReader(output);
        while (reader.ReadLine() is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var record = JsonDocument.Parse(line);
            var item = record.RootElement;
            if (item.GetProperty("type").GetString() != "message_end") continue;
            var message = item.GetProperty("message");
            if (message.GetProperty("role").GetString() != "assistant") continue;
            if (message.GetProperty("stopReason").GetString() != "stop") throw new IOException();
            response = string.Concat(message.GetProperty("content").EnumerateArray().Where(c => c.GetProperty("type").GetString() == "text").Select(c => c.GetProperty("text").GetString()));
        }
        return response;
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

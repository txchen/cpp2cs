using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;

namespace Cpp2Cs;

sealed class CodexLoginConflict() : IOException("Codex auth.json changed during refresh. The current login was not replaced. Check the auth-recovery-*.json file in CODEX_HOME.");

sealed record CodexSettings(string Home, string Config, Func<string>? SettingsFingerprint = null)
{
    public static CodexSettings Read()
    {
        string home = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } path ? Path.GetFullPath(path) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        string file = Path.Combine(home, "config.toml");
        TomlTable source;
        try { source = File.Exists(file) ? Toml.ToModel(File.ReadAllText(file)) : new(); }
        catch (TomlException) { throw new InvalidDataException("Invalid Codex configuration."); }
        static TomlTable Strings(TomlTable table, params string[] keys)
        {
            var result = new TomlTable();
            foreach (string key in keys)
                if (table.TryGetValue(key, out var value)) result.Add(key, value as string ?? throw new InvalidDataException("Invalid Codex connection setting."));
            return result;
        }
        var config = Strings(source, "model", "model_provider", "oss_provider", "openai_base_url", "chatgpt_base_url");
        config.Add("web_search", "disabled");
        config.Add("project_doc_max_bytes", 0L);
        Func<string>? fingerprint = null;
        string selected = config.TryGetValue("model_provider", out var modelProvider) ? (string)modelProvider : "openai";
        if (source.TryGetValue("model_providers", out var entries))
        {
            if (entries is not TomlTable providers) throw new InvalidDataException("Invalid Codex provider table.");
            if (providers.TryGetValue(selected, out var entry))
            {
                if (entry is not TomlTable provider) throw new InvalidDataException("Invalid selected Codex provider.");
                foreach (var (key, value) in provider)
                {
                    bool supported = key switch
                    {
                        "name" or "base_url" or "env_key" or "wire_api" or "model_catalog_url" or "location" or "project_id" => value is string,
                        "requires_openai_auth" or "supports_websockets" => value is bool,
                        "request_max_retries" or "stream_max_retries" or "stream_idle_timeout_ms" or "websocket_connect_timeout_ms" => value is long and >= 0,
                        "query_params" or "http_headers" or "env_http_headers" => value is TomlTable map && map.Values.All(v => v is string),
                        _ => false
                    };
                    if (!supported) throw new InvalidDataException("Unsupported connection setting in the selected Codex provider.");
                }
                if (provider.TryGetValue("env_http_headers", out var routing) && routing is TomlTable headers)
                    fingerprint = () => Reports.Digest(headers.OrderBy(h => h.Key, StringComparer.Ordinal).Select(h =>
                        Reports.Hash(Encoding.UTF8.GetBytes("cpp2cs.env-header.v1\0" + h.Key + "\0" + (Environment.GetEnvironmentVariable((string)h.Value) is string value ? "1\0" + value : "0\0")))));
                config.Add("model_providers", new TomlTable { [selected] = provider });
            }
        }
        config.Add("skills", new TomlTable { ["include_instructions"] = false, ["bundled"] = new TomlTable { ["enabled"] = false } });
        config.Add("tools", new TomlTable { ["experimental_request_user_input"] = new TomlTable { ["enabled"] = false } });
        var features = new TomlTable();
        foreach (string feature in new[] { "shell_tool", "unified_exec", "view_image", "image_generation", "multi_agent", "multi_agent_v2", "apps", "plugins", "memories", "skill_search", "goals" }) features.Add(feature, false);
        config.Add("features", features);
        return new(home, Toml.FromModel(config), fingerprint);
    }

    async Task<FileStream> LockAuth(CancellationToken token)
    {
        string path = Path.Combine(Home, "auth.lock");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // Codex uses flock on Unix and a byte-range lock on Windows.
                if (!OperatingSystem.IsWindows()) return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var file = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                try { file.Lock(0, 1); return file; }
                catch { file.Dispose(); throw; }
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 35 or 32 or 33) { await Task.Delay(50, token); }
        }
    }

    public async Task<string> Run(ProcessStartInfo start, string prompt, string dir, CancellationToken token)
    {
        string auth = Path.Combine(Home, "auth.json");
        using var lease = File.Exists(auth) ? await LockAuth(token) : null;
        // Stage the login on its own volume so a rotated token can replace it atomically.
        string local = lease == null ? Path.Combine(dir, "codex-home") : Path.Combine(Home, ".cpp2cs-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(local);
        else Directory.CreateDirectory(local, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string staged = Path.Combine(local, "auth.json");
        try
        {
            string? initial = null;
            if (lease != null && File.Exists(auth))
            {
                File.Copy(auth, staged);
                initial = Reports.Hash(File.ReadAllBytes(staged));
            }
            File.WriteAllText(Path.Combine(local, "config.toml"), Config);
            start.Environment["CODEX_HOME"] = local;
            string profile = Directory.CreateDirectory(Path.Combine(dir, "profile")).FullName;
            start.Environment["HOME"] = profile;
            start.Environment["USERPROFILE"] = profile;
            try { return await CliProcess.Run(start, prompt, token); }
            finally
            {
                if (initial != null && File.Exists(staged))
                {
                    byte[] bytes = File.ReadAllBytes(staged);
                    if (Reports.Hash(bytes) != initial)
                    {
                        using var updated = JsonDocument.Parse(bytes);
                        if (updated.RootElement.ValueKind != JsonValueKind.Object) throw new IOException("Invalid refreshed Codex login.");
                        if (OperatingSystem.IsWindows())
                        {
                            using var identity = WindowsIdentity.GetCurrent();
                            var access = new FileSecurity();
                            access.SetAccessRuleProtection(true, false);
                            access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
                            new FileInfo(staged).SetAccessControl(access);
                        }
                        else File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        string recovery = Path.Combine(Home, $"auth-recovery-{Guid.NewGuid():N}.json");
                        File.Move(staged, recovery);
                        if (!File.Exists(auth) || Reports.Hash(File.ReadAllBytes(auth)) != initial) throw new CodexLoginConflict();
                        if (OperatingSystem.IsWindows()) File.Replace(recovery, auth, null);
                        else File.Move(recovery, auth, overwrite: true);
                    }
                }
            }
        }
        finally { Directory.Delete(local, true); }
    }
}

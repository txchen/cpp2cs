using System.Net.Http.Headers;
using System.Text;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Cpp2Cs;

sealed record ChatProvider(IChatClient Client, string Digest, Func<string>? SettingsFingerprint = null) : IDisposable
{
    bool disposed;
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { Client.Dispose(); }
        catch (Exception) { throw new IOException("Cannot close the chat provider."); }
    }

    public string Configuration()
    {
        try
        {
            var metadata = Client.GetService<ChatClientMetadata>();
            string? endpoint = metadata?.ProviderUri is { IsAbsoluteUri: true } uri ? uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped) : null;
            string settings = SettingsFingerprint == null ? "provider-default" : SettingsFingerprint();
            if (string.IsNullOrWhiteSpace(settings)) throw new IOException();
            return Reports.Digest(new { Digest, metadata?.ProviderName, endpoint, metadata?.DefaultModelId, settings });
        }
        catch (Exception) { throw new IOException("Cannot read the chat provider configuration."); }
    }

    internal static bool Loopback(Uri uri) => uri.Host is "localhost" or "127.0.0.1" or "[::1]";

    internal static Uri Endpoint(string url)
    {
        if (!Uri.TryCreate(url.TrimEnd('/') + "/chat/completions", UriKind.Absolute, out var endpoint) || endpoint.UserInfo.Length + endpoint.Query.Length + endpoint.Fragment.Length != 0 || !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.Host is "localhost" or "127.0.0.1" or "[::1]")) throw new InvalidDataException("Invalid OpenAI base URL.");
        return endpoint;
    }

    internal static string AdapterDigest(string path, string type)
    {
        var dependencies = Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Where(f => f != path && Path.GetExtension(f).Equals(".dll", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).Select(f => new[] { Path.GetFileName(f), Reports.Hash(File.ReadAllBytes(f)) });
        return Reports.Digest(new { assembly = Path.GetFileName(path), hash = Reports.Hash(File.ReadAllBytes(path)), type, dependencies });
    }

    sealed class AdapterContext(string folder) : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == typeof(IChatClient).Assembly.GetName().Name) return typeof(IChatClient).Assembly;
            string path = Path.Combine(folder, name.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }

    public static ChatProvider Load(string selector)
    {
        if (selector is "auto" or "codex" or "pi" or "claude") return CliClient.Load(selector);
        if (selector == "ollama")
        {
            string host = (Environment.GetEnvironmentVariable("OLLAMA_HOST") ?? "http://127.0.0.1:11434").TrimEnd('/');
            if (!host.Contains("://")) host = "http://" + host;
            var local = Endpoint(host.EndsWith("/v1", StringComparison.Ordinal) ? host : host + "/v1");
            if (!Loopback(local)) throw new InvalidDataException("Select a loopback Ollama host.");
            return new(new OpenAiClient(local, false), Reports.Digest(new[] { selector, local.AbsoluteUri }));
        }
        if (selector == "openai")
        {
            var url = Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1";
            var endpoint = Endpoint(url);
            return new(new OpenAiClient(endpoint), Reports.Digest(new[] { "openai-v1", endpoint.AbsoluteUri }));
        }
        if (selector.Split('#') is not [string file, string type] || !File.Exists(file)) throw new InvalidDataException("Select an adapter file and type.");
        MethodInfo? factory;
        MethodInfo[] hooks;
        string path = Path.GetFullPath(file), folder = Path.GetDirectoryName(path)!;
        try
        {
            var adapter = new AdapterContext(folder).LoadFromAssemblyPath(path);
            var providerType = adapter.GetType(type);
            factory = providerType?.GetMethod("Create", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
            hooks = providerType?.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == "SettingsFingerprint").ToArray() ?? [];
        }
        catch (Exception) { throw new InvalidDataException("Cannot load the adapter type."); }
        if (factory?.ReturnType != typeof(IChatClient) || factory.ContainsGenericParameters) throw new InvalidDataException("The adapter must expose public static IChatClient Create().");
        if (hooks.Length != 0 && (hooks.Length != 1 || hooks[0].ContainsGenericParameters || hooks[0].ReturnType != typeof(string) || hooks[0].GetParameters().Length != 0)) throw new InvalidDataException("Use public static string SettingsFingerprint() for adapter settings.");
        var settings = hooks.SingleOrDefault()?.CreateDelegate<Func<string>>();
        string digest = AdapterDigest(path, type);
        try { return new((IChatClient?)factory.Invoke(null, null) ?? throw new IOException(), digest, settings); }
        catch (Exception) { throw new IOException("Cannot initialize the chat provider."); }
    }
}

sealed class OpenAiClient(Uri endpoint, bool useKey = true) : IChatClient
{
    readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = !ChatProvider.Loopback(endpoint) });
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var key = useKey ? Environment.GetEnvironmentVariable("OPENAI_API_KEY") : null;
        if (!ChatProvider.Loopback(endpoint) && string.IsNullOrWhiteSpace(key)) throw new IOException("Set OPENAI_API_KEY before calling the provider.");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = new StringContent(JsonSerializer.Serialize(new { model = options?.ModelId, messages = messages.Select(m => new { role = m.Role.Value, content = m.Text }) }), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return Decode(json.RootElement.GetProperty("choices")[0]);
    }
    internal static ChatResponse Decode(JsonElement choice)
    {
        string content = choice.GetProperty("message").GetProperty("content").GetString() ?? throw new IOException("Missing chat content.");
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, content)) { FinishReason = new ChatFinishReason(choice.GetProperty("finish_reason").GetString() ?? throw new IOException("Missing finish reason.")) };
    }
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey == null && serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() => http.Dispose();
}

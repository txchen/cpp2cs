using Microsoft.Extensions.AI;

namespace PublishedAdapter;

public sealed class ScriptedAdapter : IChatClient
{
    public static IChatClient Create() => new ScriptedAdapter();

    public static string Body(int messages, bool owner) => messages switch
    {
        2 => "{ return missing; }",
        4 when owner => "{ return Local(); static int Local() => 0; }",
        4 => "{ return 0; }",
        6 when owner => "{ return Local(); static int Local() => 31; }",
        6 => "{ return @value == 0 ? 7 : @value == 1 ? 8 : @value == 2 ? 9 : @value + 1; }",
        _ => throw new InvalidDataException("Unexpected repair history.")
    };

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Console.WriteLine("adapter request");
        var history = messages.ToArray();
        string body = Body(history.Length, history[1].Text.Contains("generated child", StringComparison.Ordinal));
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, body)) { FinishReason = ChatFinishReason.Stop });
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace Cpp2Cs;

sealed record RepairSession(ChatProvider Provider, string? Model, string Cache, int Limit, int Tier, CancellationToken Cancellation = default)
{
    readonly string configuration = Provider.Configuration();
    internal byte[] Key(Input input, string policy, string method, string slice, string declaration, List<ChatMessage> messages, string references = "") => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { tool = typeof(RepairSession).Module.ModuleVersionId, revisions = "ir1/rules2/prompt2", input, policy, method, slice, declaration, references, configuration, Model = Model ?? "cli-default", defaultModel = Model == null, messages = messages.Select(m => new[] { m.Role.Value, m.Text }) }));

    readonly object cacheGate = new();

    string? Stored(byte[] key, string? response)
    {
        if (response == null && !File.Exists(Cache)) return null;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Cache, Mode = response == null ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        long version = (long)command.ExecuteScalar()!;
        if (version is not (0 or 1)) throw new IOException("Unsupported cache schema.");
        if (version == 0 && response == null) return null;
        if (version == 0)
        {
            using var setup = db.BeginTransaction();
            command.Transaction = setup;
            command.CommandText = "CREATE TABLE IF NOT EXISTS responses (key BLOB PRIMARY KEY NOT NULL CHECK(length(key)=32), response TEXT NOT NULL); PRAGMA user_version = 1;";
            command.ExecuteNonQuery();
            setup.Commit();
            command.Transaction = null;
        }
        const string lookup = "SELECT response FROM responses WHERE key = $key";
        command.CommandText = lookup;
        command.Parameters.AddWithValue("$key", key);
        if (command.ExecuteScalar() is string cached) return cached;
        if (response == null) return null;
        using var insert = db.BeginTransaction();
        command.Transaction = insert;
        command.CommandText = "INSERT OR IGNORE INTO responses(key,response) VALUES($key,$response)";
        command.Parameters.AddWithValue("$response", response);
        command.ExecuteNonQuery();
        command.CommandText = lookup;
        string winner = (string)command.ExecuteScalar()!;
        insert.Commit();
        return winner;
    }

    string Response(byte[] key, List<ChatMessage> messages)
    {
        Cancellation.ThrowIfCancellationRequested();
        lock (cacheGate) if (Stored(key, null) is string cached) return cached;
        string response;
        try
        {
            var result = Provider.Client.GetResponseAsync(messages, new() { ModelId = Model }, Cancellation).GetAwaiter().GetResult();
            if (result.FinishReason != ChatFinishReason.Stop || string.IsNullOrWhiteSpace(result.Text)) throw new IOException();
            response = result.Text;
        }
        catch (CodexLoginConflict) { throw; }
        catch (Exception) { throw new IOException("The chat request failed."); }
        Cancellation.ThrowIfCancellationRequested();
        lock (cacheGate) return Stored(key, response)!;
    }

    internal const string SystemPrompt = "Return only one C# block for the selected body. Preserve all native behavior. Match native null handling faithfully. Do not turn a [null-trap] dereference into a speculative `!= null &&` guard inside an `if (...) ... else ...` condition, and do not add silent `?.` or default fallbacks in setters or constructors that allow partial state mutation. Preserve what happens on null, including any writes before the return or throw.";

    static List<ChatMessage> Initial(string declaration, string slice) => [new(ChatRole.System, SystemPrompt), new(ChatRole.User, declaration + "\n" + slice)];

    public (Action Fetch, Func<bool> Check) Request(Input input, string policy, string method, string slice, string declaration, string references, Func<string, (Review? Review, object? Sites)> check, Action<Review> reject)
    {
        var messages = Initial(declaration, slice);
        string digest = Reports.Digest(slice), response = "";
        string? previous = null, failure = null;
        int attempt = 0;
        void Fetch() => response = Response(Key(input, policy, method, digest, declaration, messages, references), messages);
        bool Check()
        {
            attempt++;
            var (review, sites) = check(response);
            if (review == null) return true;
            string evidence = JsonSerializer.Serialize(new { review.Diagnostics, review.Findings, review.Unresolved, sites });
            if (attempt == Limit || previous == response && evidence == failure || review.Unresolved.Any(u => u is ModelBody.MissingProof or ModelBody.MissingPeer))
            {
                reject(review with { Attempts = attempt });
                return true;
            }
            messages.Add(new(ChatRole.Assistant, response));
            messages.Add(new(ChatRole.User, evidence));
            previous = response;
            failure = evidence;
            return false;
        }
        return (Fetch, Check);
    }
}

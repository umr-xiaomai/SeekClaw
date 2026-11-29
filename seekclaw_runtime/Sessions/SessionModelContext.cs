using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Agents;

namespace SeekClaw.Runtime.Sessions;

/// <summary>Metadata for reproducing a session's model request projection.</summary>
public sealed record SessionModelContext(ContextInputTokenAnchor? Anchor, IReadOnlyList<ContextToolResultFold> Folds)
{
    public static SessionModelContext Empty { get; } = new(null, []);

    /// <summary>The latest single main-model request, or the estimated projection after manual compaction.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ContextUsage? ContextUsage { get; init; }

    internal bool IsEmpty => Anchor is null && Folds.Count == 0 && ContextUsage is null;

    // Snapshot a caller-owned list and keep only well-formed metadata. The digests currently use SHA-256.
    internal SessionModelContext Snapshot()
    {
        var anchor = Anchor;
        if (anchor is not { Version: > 0, PrefixMessageCount: >= 0, RealInputTokens: > 0 }
            || !IsDigest(anchor.RequestShapeDigest) || !IsDigest(anchor.PrefixDigest))
            anchor = null;

        var folds = Folds?.Where(fold => fold is { Version: > 0 } && IsDigest(fold.SourceDigest)).ToArray() ?? [];
        var usage = ContextUsage is { ContextWindow: > 0, UsedTokens: >= 0, ModelRef: { Length: > 0 } }
            ? ContextUsage : null;
        return anchor is null && folds.Length == 0 && usage is null
            ? Empty : new(anchor, Array.AsReadOnly(folds)) { ContextUsage = usage };
    }

    private static bool IsDigest(string? digest) => digest is { Length: 64 } && digest.All(Uri.IsHexDigit);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SessionModelContext))]
internal sealed partial class SessionModelContextJsonContext : JsonSerializerContext;

public sealed partial class SessionStore
{
    public SessionModelContext ReadModelContext(AgentSession session)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT projection_json FROM session_model_context
            WHERE scope = $scope AND session_id = $sessionId;
            """;
        command.Parameters.AddWithValue("$scope", session.Scope);
        command.Parameters.AddWithValue("$sessionId", session.Header.Id);
        if (command.ExecuteScalar() is not string payload) return SessionModelContext.Empty;

        try
        {
            return JsonSerializer.Deserialize(payload, SessionModelContextJsonContext.Default.SessionModelContext)
                ?.Snapshot() ?? SessionModelContext.Empty;
        }
        catch (JsonException)
        {
            // An unreadable projection can be regenerated from the original transcript.
            return SessionModelContext.Empty;
        }
    }

    public void SaveModelContext(AgentSession session, SessionModelContext state)
    {
        var snapshot = state.Snapshot();
        using var gate = GateFor(session.Scope, session.Header.Id);
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            if (!HasCurrentTranscriptEnd(connection, transaction, session)) return;

            if (snapshot.IsEmpty)
            {
                ClearModelContext(connection, transaction, session.Scope, session.Header.Id);
            }
            else
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO session_model_context(scope, session_id, projection_json)
                    VALUES ($scope, $sessionId, $projection)
                    ON CONFLICT(scope, session_id) DO UPDATE SET projection_json = excluded.projection_json;
                    """;
                command.Parameters.AddWithValue("$scope", session.Scope);
                command.Parameters.AddWithValue("$sessionId", session.Header.Id);
                command.Parameters.AddWithValue("$projection", JsonSerializer.Serialize(snapshot,
                    SessionModelContextJsonContext.Default.SessionModelContext));
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    private static bool HasCurrentTranscriptEnd(SqliteConnection connection, SqliteTransaction transaction,
        AgentSession session)
    {
        if (session.MessageIds.Count != session.Messages.Count) return false;

        // Appends and history rewrites change the tail because message IDs are never reused.
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COALESCE((
                SELECT id FROM messages WHERE scope = $scope AND session_id = $sessionId
                ORDER BY id DESC LIMIT 1
            ), 0)
            FROM sessions WHERE scope = $scope AND id = $sessionId;
            """;
        command.Parameters.AddWithValue("$scope", session.Scope);
        command.Parameters.AddWithValue("$sessionId", session.Header.Id);
        return command.ExecuteScalar() is long storedEnd && storedEnd == session.MessageIds.LastOrDefault();
    }

    private static void ClearModelContext(SqliteConnection connection, SqliteTransaction transaction,
        string scope, string sessionId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM session_model_context WHERE scope = $scope AND session_id = $sessionId;";
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.ExecuteNonQuery();
    }
}

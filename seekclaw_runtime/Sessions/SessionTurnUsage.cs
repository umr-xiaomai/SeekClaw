using System.Text.Json;
using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Sessions;

/// <summary>Combined metrics for the recorded main requests in one conversation turn.</summary>
public sealed record SessionTurnUsage(long? TotalInputTokens, long? OutputTokens, long? CachedInputTokens,
    long? CacheCreationInputTokens, long? ReasoningTokens, double ElapsedMs)
{
    public double? TtftMs { get; init; }
    public double? OutputElapsedMs { get; init; }

    internal static SessionTurnUsage Add(SessionTurnUsage? previous, MainRequestUsage request)
    {
        return new(
            Sum(previous?.TotalInputTokens, request.TotalInputTokens),
            Sum(previous?.OutputTokens, request.OutputTokens),
            Sum(previous?.CachedInputTokens, request.CachedInputTokens),
            Sum(previous?.CacheCreationInputTokens, request.CacheCreationInputTokens),
            Sum(previous?.ReasoningTokens, request.ReasoningTokens),
            (previous?.ElapsedMs ?? 0) + request.ElapsedMs)
        {
            TtftMs = previous is null ? request.TtftMs : previous.TtftMs,
            OutputElapsedMs = previous is null ? request.OutputElapsedMs : previous.OutputElapsedMs + request.OutputElapsedMs,
        };

        // A metric is only a turn-wide total if each counted step reported it.
        long? Sum(long? earlier, long? next)
        {
            if (next is not >= 0 || (previous is not null && earlier is null)) return null;
            var current = earlier ?? 0;
            return current <= long.MaxValue - next.Value ? current + next.Value : null;
        }
    }
}

public sealed partial class SessionStore
{
    private static bool HasCurrentTurnPrefix(SqliteConnection connection, SqliteTransaction transaction,
        AgentSession session, int turnStartIndex)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id FROM messages
            WHERE scope = $scope AND session_id = $sessionId AND id >= $startId
            ORDER BY id;
            """;
        command.Parameters.AddWithValue("$scope", session.Scope);
        command.Parameters.AddWithValue("$sessionId", session.Header.Id);
        command.Parameters.AddWithValue("$startId", session.MessageIds[turnStartIndex]);
        // A truncate and subsequent appends can restore the same message count and tail.
        // Compare the entire current turn to ensure its earlier recorded steps still exist.
        using var reader = command.ExecuteReader();
        for (var index = turnStartIndex; index < session.MessageIds.Count; index++)
        {
            if (!reader.Read() || reader.GetInt64(0) != session.MessageIds[index]) return false;
        }
        return !reader.Read();
    }

    private static void WriteTurnUsage(SqliteConnection connection, SqliteTransaction transaction,
        AgentSession session, long startId, long throughId, SessionTurnUsage usage)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO session_turn_usage(scope, session_id, start_id, through_id, usage_json)
            VALUES ($scope, $sessionId, $startId, $throughId, $usage)
            ON CONFLICT(scope, session_id, start_id) DO UPDATE SET
                through_id = excluded.through_id, usage_json = excluded.usage_json;
            """;
        command.Parameters.AddWithValue("$scope", session.Scope);
        command.Parameters.AddWithValue("$sessionId", session.Header.Id);
        command.Parameters.AddWithValue("$startId", startId);
        command.Parameters.AddWithValue("$throughId", throughId);
        command.Parameters.AddWithValue("$usage", JsonSerializer.Serialize(usage, SeekClawJsonContext.Compact.SessionTurnUsage));
        command.ExecuteNonQuery();
    }

    private static SessionTurnUsage? ReadLatestTurnUsage(SqliteConnection connection, SqliteTransaction transaction,
        AgentSession session)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT start_id, through_id, usage_json FROM session_turn_usage
            WHERE scope = $scope AND session_id = $sessionId ORDER BY start_id DESC;
            """;
        command.Parameters.AddWithValue("$scope", session.Scope);
        command.Parameters.AddWithValue("$sessionId", session.Header.Id);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            // The transcript loader skips unreadable messages. Do not return orphaned metrics.
            if (session.MessageIds.BinarySearch(reader.GetInt64(0)) < 0
                || session.MessageIds.BinarySearch(reader.GetInt64(1)) < 0) continue;
            try
            {
                var usage = JsonSerializer.Deserialize(reader.GetString(2), SeekClawJsonContext.Compact.SessionTurnUsage);
                if (usage is { ElapsedMs: >= 0 } && double.IsFinite(usage.ElapsedMs)) return usage;
            }
            catch (JsonException) { }
        }
        return null;
    }

    private static void CopyTurnUsage(SqliteConnection connection, SqliteTransaction transaction,
        string scope, string sourceId, string destinationId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // The fork inserts a prefix of messages in source order. Map both endpoints
        // by position so later truncation of either branch affects only that branch.
        command.CommandText = """
            WITH source AS (
                SELECT id, row_number() OVER (ORDER BY id) AS position FROM messages
                WHERE scope = $scope AND session_id = $sourceId
            ), destination AS (
                SELECT id, row_number() OVER (ORDER BY id) AS position FROM messages
                WHERE scope = $scope AND session_id = $destinationId
            )
            INSERT INTO session_turn_usage(scope, session_id, start_id, through_id, usage_json)
            SELECT $scope, $destinationId, ds.id, de.id, usage.usage_json
            FROM session_turn_usage AS usage
            JOIN source AS ss ON ss.id = usage.start_id
            JOIN source AS se ON se.id = usage.through_id
            JOIN destination AS ds ON ds.position = ss.position
            JOIN destination AS de ON de.position = se.position
            WHERE usage.scope = $scope AND usage.session_id = $sourceId;
            """;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$sourceId", sourceId);
        command.Parameters.AddWithValue("$destinationId", destinationId);
        command.ExecuteNonQuery();
    }
}

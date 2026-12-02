using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace SeekClaw.Runtime.Sessions;

public sealed partial class SessionStore
{
    SessionHistoryPage ISessionHistoryReader.ReadHistory(string sessionId, SessionHistoryCursor? cursor, int byteBudget,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        string scope;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT scope FROM sessions WHERE id = $id LIMIT 2;";
            command.Parameters.AddWithValue("$id", sessionId);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return new(SessionHistoryStatus.NotFound, []);
            scope = reader.GetString(0);
            if (reader.Read()) return new(SessionHistoryStatus.Ambiguous, []);
        }

        using var messages = connection.CreateCommand();
        messages.Transaction = transaction;
        messages.CommandText = """
            WITH projected AS (
                SELECT id, json_extract(payload_json, '$.role') AS role,
                    CASE WHEN json_type(payload_json, '$.text') = 'text'
                         THEN json_extract(payload_json, '$.text') END AS text
                FROM messages
                WHERE scope = $scope AND session_id = $id AND id >= $start
                    AND json_valid(payload_json)
            )
            SELECT id, role,
                substr(CAST(text AS BLOB), CASE WHEN id = $start THEN $offset + 1 ELSE 1 END, $sliceBytes),
                length(CAST(text AS BLOB))
            FROM projected
            WHERE role IN ('user', 'assistant') AND length(CAST(text AS BLOB)) > 0
                AND (role <> 'user' OR NOT EXISTS (
                    SELECT 1 FROM json_each($internalPrefixes)
                    WHERE instr(ltrim(text, char(9, 10, 11, 12, 13, 32)), value) = 1
                ))
            ORDER BY id LIMIT $limit;
            """;
        messages.Parameters.AddWithValue("$scope", scope);
        messages.Parameters.AddWithValue("$id", sessionId);
        messages.Parameters.AddWithValue("$start", cursor?.MessageId ?? 0);
        messages.Parameters.AddWithValue("$offset", cursor?.ByteOffset ?? 0);
        messages.Parameters.AddWithValue("$sliceBytes", byteBudget + 1);
        messages.Parameters.AddWithValue("$limit", SessionHistory.PageEntries + 1);
        messages.Parameters.AddWithValue("$internalPrefixes", InternalUserPrefixesJson);
        using var rows = messages.ExecuteReader();
        return SessionHistory.BuildPage(ReadRows(rows, ct), cursor, byteBudget);
    }

    private static readonly string InternalUserPrefixesJson = new JsonArray(
        SessionHistory.InternalUserPrefixes.Select(prefix => (JsonNode?)JsonValue.Create(prefix)).ToArray()).ToJsonString();

    private static IEnumerable<SessionHistory.Row> ReadRows(SqliteDataReader reader, CancellationToken ct)
    {
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return new(reader.GetInt64(0), reader.GetString(1), reader.GetFieldValue<byte[]>(2), reader.GetInt32(3));
        }
    }
}

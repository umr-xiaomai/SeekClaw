using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Sessions;

internal sealed record DesktopHistoryMessage(long Id, int Index, ChatMessage Message);
internal sealed record DesktopHistoryPrompt(long Id, string Text, DateTimeOffset Timestamp, bool HasImages, bool HasFiles);
internal readonly record struct DesktopHistoryAnchor(long Row, int Index);

internal sealed record DesktopHistoryPage(
    AgentSession Session,
    string? ModelRef,
    IReadOnlyList<DesktopHistoryMessage> Messages,
    DesktopHistoryTokens Tokens,
    long Tail,
    DesktopHistoryAnchor? Before,
    DesktopHistoryAnchor After,
    bool HasMoreAfter,
    bool Reset,
    IReadOnlyList<DesktopHistoryPrompt>? EarlierTurns)
{
    internal static string Excerpt(string text)
    {
        const int length = 256;
        if (text.Length <= length) return text;
        var end = char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
        return text[..end] + "\u2026";
    }
}

// The row id is immutable for the life of a message. Truncation removes a suffix
// and replacement creates new ids, so finding an anchor also proves its prefix
// still exists. The signature binds it to the session and its original scope.
internal sealed class DesktopHistoryTokens(string identity)
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    public string Write(string kind, long row, int index = 0)
    {
        var id = FormattableString.Invariant($"{row}:{index}");
        return id + "." + Convert.ToHexString(Sign(kind, id));
    }

    public bool TryRead(string kind, string token, out DesktopHistoryAnchor anchor)
    {
        anchor = default;
        var separator = token.IndexOf('.');
        if (separator is < 3 or > 30 || token.Length != separator + 65) return false;
        var id = token.AsSpan(0, separator);
        var colon = id.IndexOf(':');
        if (colon < 1
            || !long.TryParse(id[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out var row)
            || !int.TryParse(id[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(token[(separator + 1)..]),
                Encoding.ASCII.GetBytes(Convert.ToHexString(Sign(kind, token[..separator])))))
            return false;
        anchor = new(row, index);
        return true;
    }

    private byte[] Sign(string kind, string id) =>
        HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes(identity + "\0" + kind + "\0" + id));
}

public sealed partial class SessionStore
{
    internal DesktopHistoryPage? ReadDesktopHistory(WorkspaceInfo workspace, string sessionId, int limit,
        string? before, string? after, string? version, bool includeTimeline = false)
    {
        ValidateSessionId(sessionId);
        EnsureLegacyImported(workspace);
        var scope = SeekClawDatabase.ScopeKey(workspace);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var header = ReadHeader(connection, scope, sessionId, transaction);
        if (header is null) return null;

        var session = NewSession(header, scope);
        var tokens = DesktopTokens(session);
        using var command = DesktopCommand(connection, transaction, session);
        command.CommandText = """
            SELECT COALESCE(MAX(id), 0) FROM messages WHERE scope = $scope AND session_id = $sessionId;
            """;
        var tail = (long)command.ExecuteScalar()!;
        bool Check(string kind, string? cursor, out DesktopHistoryAnchor anchor)
        {
            anchor = default;
            if (cursor is null) return true;
            if (!tokens.TryRead(kind, cursor, out anchor)) return false;
            if (anchor.Row == 0) return kind != "before";
            command.CommandText = """
                SELECT 1 FROM messages WHERE scope = $scope AND session_id = $sessionId AND id = $anchor;
                """;
            command.Parameters.Clear();
            BindDesktopSession(command, session);
            command.Parameters.AddWithValue("$anchor", anchor.Row);
            return command.ExecuteScalar() is not null;
        }

        var reset = !Check("version", version, out _);
        reset |= !Check("before", before, out var beforeAnchor);
        reset |= !Check("after", after, out var afterAnchor);
        var forward = !reset && before is null && after is not null;
        var older = !reset && before is not null;
        var boundary = forward ? afterAnchor.Row : older ? beforeAnchor.Row : 0;
        var order = forward ? "ASC" : "DESC";
        var condition = forward ? "AND id > $boundary" : older ? "AND id < $boundary" : "";
        command.Parameters.Clear();
        BindDesktopSession(command, session);
        command.Parameters.AddWithValue("$boundary", boundary);
        command.Parameters.AddWithValue("$limit", limit);
        command.CommandText = $"""
            SELECT id, payload_json
            FROM messages WHERE scope = $scope AND session_id = $sessionId {condition}
            ORDER BY id {order} LIMIT $limit;
            """;
        var rows = new List<(long Id, ChatMessage? Message)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                rows.Add((reader.GetInt64(0), ReadDesktopMessage(reader.GetString(1))));
        }
        if (!forward) rows.Reverse();
        var index = forward ? afterAnchor.Index : older ? beforeAnchor.Index - rows.Count : 0;
        if (!forward && !older && rows.Count > 0)
        {
            command.CommandText = """
                SELECT COUNT(*) FROM messages WHERE scope = $scope AND session_id = $sessionId AND id < $first;
                """;
            command.Parameters.AddWithValue("$first", rows[0].Id);
            index = checked((int)(long)command.ExecuteScalar()!);
        }
        var page = rows.Select((row, offset) => (row, Index: index + offset))
            .Where(item => item.row.Message is not null)
            .Select(item => new DesktopHistoryMessage(item.row.Id, item.Index, item.row.Message!)).ToArray();

        session.LatestTurnUsage = ReadDesktopTurnUsage(command);
        var modelRef = header.ModelRef ?? ReadDesktopModelRef(command);
        DesktopHistoryAnchor? previous = rows.Count > 0 && index > 0 ? new(rows[0].Id, index) : null;
        var next = rows.Count > 0 ? new(rows[^1].Id, index + rows.Count) : forward ? afterAnchor : default;
        // The prefix and the latest page must describe the same snapshot. Subsequent
        // pages already have the prefix unless the old cursor was invalidated.
        var earlier = includeTimeline && !forward && !older && previous is { } first
            ? ReadEarlierPrompts(connection, transaction, session, first.Row) : null;
        return new(session, modelRef, page, tokens, tail, previous, next, forward && next.Row < tail, reset, earlier);
    }

    private static List<DesktopHistoryPrompt> ReadEarlierPrompts(SqliteConnection connection, SqliteTransaction transaction,
        AgentSession session, long firstRow)
    {
        using var command = DesktopCommand(connection, transaction, session);
        command.Parameters.AddWithValue("$first", firstRow);
        command.CommandText = """
            SELECT id, timestamp, json_extract(payload_json, '$.text'), json_array_length(payload_json, '$.images')
            FROM messages
            WHERE scope = $scope AND session_id = $sessionId AND id < $first
              AND CASE WHEN json_valid(payload_json) THEN json_extract(payload_json, '$.role') = 'user' END
            ORDER BY id;
            """;
        var prompts = new List<DesktopHistoryPrompt>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var raw = reader.IsDBNull(2) ? "" : reader.GetString(2);
            var text = SessionTitleGenerator.GetUserText(raw);
            var timestamp = DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var saved) ? saved : session.Header.CreatedAt;
            prompts.Add(new(reader.GetInt64(0), DesktopHistoryPage.Excerpt(text.Trim()), timestamp,
                !reader.IsDBNull(3) && reader.GetInt32(3) > 0, text != raw));
        }
        return prompts;
    }

    internal ChatMessage? ReadDesktopHistoryDetail(WorkspaceInfo workspace, string sessionId, string reference)
    {
        ValidateSessionId(sessionId);
        EnsureLegacyImported(workspace);
        var scope = SeekClawDatabase.ScopeKey(workspace);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var header = ReadHeader(connection, scope, sessionId, transaction);
        if (header is null) return null;
        var session = NewSession(header, scope);
        if (!DesktopTokens(session).TryRead("message", reference, out var anchor) || anchor.Row <= 0) return null;
        using var command = DesktopCommand(connection, transaction, session);
        command.CommandText = """
            SELECT payload_json FROM messages
            WHERE scope = $scope AND session_id = $sessionId AND id = $row;
            """;
        command.Parameters.AddWithValue("$row", anchor.Row);
        return command.ExecuteScalar() is string payload ? ReadDesktopMessage(payload) : null;
    }

    private DesktopHistoryTokens DesktopTokens(AgentSession session) =>
        new(FormattableString.Invariant($"{_database.FilePath}\0{session.Scope}\0{session.Header.Id}\0{session.Header.CreatedAt:O}"));

    private static ChatMessage? ReadDesktopMessage(string payload)
    {
        try
        {
            var record = JsonSerializer.Deserialize(payload, SeekClawJsonContext.Compact.SessionMessage);
            return record is null ? null : ToMessage(record);
        }
        catch (JsonException) { return null; }
    }

    private static SqliteCommand DesktopCommand(SqliteConnection connection, SqliteTransaction transaction, AgentSession session)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        BindDesktopSession(command, session);
        return command;
    }

    private static void BindDesktopSession(SqliteCommand command, AgentSession session)
    {
        command.Parameters.AddWithValue("$scope", session.Scope);
        command.Parameters.AddWithValue("$sessionId", session.Header.Id);
    }

    private static SessionTurnUsage? ReadDesktopTurnUsage(SqliteCommand command)
    {
        command.CommandText = """
            SELECT usage_json FROM session_turn_usage AS usage
            JOIN messages AS first ON first.id = usage.start_id
            JOIN messages AS last ON last.id = usage.through_id
            WHERE usage.scope = $scope AND usage.session_id = $sessionId
            ORDER BY usage.start_id DESC;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            try
            {
                var usage = JsonSerializer.Deserialize(reader.GetString(0), SeekClawJsonContext.Compact.SessionTurnUsage);
                if (usage is { ElapsedMs: >= 0 } && double.IsFinite(usage.ElapsedMs)) return usage;
            }
            catch (JsonException) { }
        }
        return null;
    }

    private static string? ReadDesktopModelRef(SqliteCommand command)
    {
        command.CommandText = """
            SELECT json_extract(payload_json, '$.modelRef') FROM messages
            WHERE scope = $scope AND session_id = $sessionId AND CASE WHEN json_valid(payload_json) THEN
                json_extract(payload_json, '$.role') = 'assistant'
                AND length(trim(json_extract(payload_json, '$.modelRef'))) > 0 END
            ORDER BY id DESC LIMIT 1;
            """;
        return command.ExecuteScalar() as string;
    }
}

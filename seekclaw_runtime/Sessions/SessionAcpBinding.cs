using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Sessions;

internal sealed record AcpSessionBinding(string RemoteId, string WorkingDirectory, long ThroughMessageId);

public sealed partial class SessionStore
{
    internal AcpSessionBinding? ReadAcpBinding(AgentSession session)
    {
        using var connection = _database.OpenConnection();
        EnsureAcpTable(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT remote_id, working_directory, through_message_id
            FROM session_acp_bindings WHERE scope=$scope AND session_id=$id;
            """;
        BindAcpSession(command, session);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)) : null;
    }

    // Once a prompt can reach the remote agent, the old cursor can no longer be trusted.
    // Delete it and persist the user turn together. A successful response creates the new cursor.
    internal void BeginAcpTurn(AgentSession session, ChatMessage user) =>
        AppendAcpMessage(session, user, null);

    internal void CompleteAcpTurn(AgentSession session, ChatMessage assistant, string remoteId, string cwd) =>
        AppendAcpMessage(session, assistant, new(remoteId, cwd, 0));

    private void AppendAcpMessage(AgentSession session, ChatMessage message, AcpSessionBinding? binding) =>
        AppendCore(session, message, false, -1, null,
            (connection, transaction) => EnsureAcpHistoryCurrent(connection, transaction, session),
            (connection, transaction, messageId) => WriteAcpBinding(connection, transaction, session, binding, messageId));

    // Old ACP versions could save a later prompt as the input title of a file-only conversation.
    internal bool TryClearAcpInputTitle(AgentSession session)
    {
        using var gate = GateFor(session.Scope, session.Header.Id);
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE sessions SET title = NULL, title_source = 'pending'
                WHERE scope = $scope AND id = $id AND title_source = 'input';
                """;
            BindAcpSession(command, session);
            return command.ExecuteNonQuery() != 0;
        }
    }

    private static void EnsureAcpHistoryCurrent(SqliteConnection connection, SqliteTransaction transaction, AgentSession session)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(id),0) FROM messages WHERE scope=$scope AND session_id=$id;";
        BindAcpSession(command, session);
        if (command.ExecuteScalar() is not long latest || latest != session.MessageIds.LastOrDefault())
            throw new InvalidOperationException("The conversation changed while Antigravity was working.");
    }

    private static void WriteAcpBinding(SqliteConnection connection, SqliteTransaction transaction,
        AgentSession session, AcpSessionBinding? binding, long messageId)
    {
        EnsureAcpTable(connection, transaction);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        BindAcpSession(command, session);
        if (binding is null)
            command.CommandText = "DELETE FROM session_acp_bindings WHERE scope=$scope AND session_id=$id;";
        else
        {
            command.CommandText = """
                INSERT INTO session_acp_bindings(scope,session_id,remote_id,working_directory,through_message_id)
                VALUES($scope,$id,$remote,$cwd,$through)
                ON CONFLICT(scope,session_id) DO UPDATE SET remote_id=$remote,working_directory=$cwd,through_message_id=$through;
                """;
            command.Parameters.AddWithValue("$remote", binding.RemoteId);
            command.Parameters.AddWithValue("$cwd", binding.WorkingDirectory);
            command.Parameters.AddWithValue("$through", messageId);
        }
        command.ExecuteNonQuery();
    }

    private static void EnsureAcpTable(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS session_acp_bindings (
                scope TEXT NOT NULL,
                session_id TEXT NOT NULL,
                remote_id TEXT NOT NULL,
                working_directory TEXT NOT NULL,
                through_message_id INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                PRIMARY KEY (scope, session_id),
                FOREIGN KEY (scope, session_id) REFERENCES sessions(scope, id) ON DELETE CASCADE
            );
            """;
        command.ExecuteNonQuery();
    }

    private static void BindAcpSession(SqliteCommand command, AgentSession session)
    {
        command.Parameters.AddWithValue("$scope", session.Scope);
        command.Parameters.AddWithValue("$id", session.Header.Id);
    }
}

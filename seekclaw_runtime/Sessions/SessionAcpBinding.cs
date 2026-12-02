using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Sessions;

internal sealed record AcpSessionBinding(string RemoteId, string WorkingDirectory, long ThroughMessageId, string? ReplayDigest = null);
internal sealed record AcpInterruptedTurn(string RemoteId, string WorkingDirectory, long UserMessageId,
    long? PartialMessageId, string? PromptDigest, string Status);
internal sealed record AcpResumeState(AcpSessionBinding? Binding, AcpInterruptedTurn? Interrupted, bool BindingUnavailable);

public sealed partial class SessionStore
{
    internal AcpSessionBinding? ReadAcpBinding(AgentSession session) => ReadAcpResumeState(session).Binding;

    internal AcpResumeState ReadAcpResumeState(AgentSession session)
    {
        using var connection = _database.OpenConnection();
        EnsureAcpTable(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT b.remote_id, b.working_directory, b.through_message_id, s.replay_digest,
                   s.pending_remote_id, s.pending_directory, s.pending_user_id, s.partial_message_id,
                   s.prompt_digest, s.pending_status, s.unavailable_through_id
            FROM sessions AS local LEFT JOIN session_acp_bindings AS b ON b.scope=local.scope AND b.session_id=local.id
            LEFT JOIN session_acp_recovery AS s ON s.scope=local.scope AND s.session_id=local.id
            WHERE local.scope=$scope AND local.id=$id;
            """;
        BindAcpSession(command, session);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return new(null, null, false);
        var binding = reader.IsDBNull(0) ? null : new AcpSessionBinding(reader.GetString(0), reader.GetString(1),
            reader.GetInt64(2), ReadOptionalString(reader, 3));
        var interrupted = reader.IsDBNull(6) ? null : new AcpInterruptedTurn(reader.GetString(4), reader.GetString(5),
            reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetInt64(7), ReadOptionalString(reader, 8), reader.GetString(9));
        return new(binding, interrupted, binding is not null && !reader.IsDBNull(10) && reader.GetInt64(10) == binding.ThroughMessageId);
    }

    private static string? ReadOptionalString(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetString(index);

    internal void BeginAcpTurn(AgentSession session, ChatMessage user, string remoteId, string cwd, string? promptDigest) =>
        AppendAcpMessage(session, user, (command, messageId) =>
        {
            command.CommandText = """
                INSERT INTO session_acp_recovery(scope,session_id,pending_remote_id,pending_directory,pending_user_id,prompt_digest,pending_status)
                VALUES($scope,$id,$remote,$cwd,$message,$digest,'pending')
                ON CONFLICT(scope,session_id) DO UPDATE SET pending_remote_id=$remote,pending_directory=$cwd,
                    pending_user_id=$message,partial_message_id=NULL,prompt_digest=$digest,pending_status='pending';
                """;
            command.Parameters.AddWithValue("$remote", remoteId);
            command.Parameters.AddWithValue("$cwd", cwd);
            command.Parameters.AddWithValue("$digest", (object?)promptDigest ?? DBNull.Value);
        });

    internal void CompleteAcpTurn(AgentSession session, ChatMessage assistant, string remoteId, string cwd, string? replayDigest = null) =>
        AppendAcpMessage(session, assistant, (command, messageId) =>
        {
            command.CommandText = """
                INSERT INTO session_acp_bindings(scope,session_id,remote_id,working_directory,through_message_id)
                VALUES($scope,$id,$remote,$cwd,$message)
                ON CONFLICT(scope,session_id) DO UPDATE SET remote_id=$remote,working_directory=$cwd,through_message_id=$message;
                INSERT INTO session_acp_recovery(scope,session_id,replay_digest) VALUES($scope,$id,$digest)
                ON CONFLICT(scope,session_id) DO UPDATE SET replay_digest=$digest,unavailable_through_id=NULL,
                    pending_remote_id=NULL,pending_directory=NULL,pending_user_id=NULL,partial_message_id=NULL,prompt_digest=NULL,pending_status=NULL;
                """;
            command.Parameters.AddWithValue("$remote", remoteId);
            command.Parameters.AddWithValue("$cwd", cwd);
            command.Parameters.AddWithValue("$digest", (object?)replayDigest ?? DBNull.Value);
        });

    internal void InterruptAcpTurn(AgentSession session, long userId, ChatMessage? partial, string status)
    {
        void SetInterrupted(SqliteCommand command, long? partialId)
        {
            command.CommandText = """
                UPDATE session_acp_recovery SET partial_message_id=$partial,pending_status=$status
                WHERE scope=$scope AND session_id=$id AND pending_user_id=$user;
                """;
            command.Parameters.AddWithValue("$user", userId);
            command.Parameters.AddWithValue("$partial", (object?)partialId ?? DBNull.Value);
            command.Parameters.AddWithValue("$status", status);
        }
        if (partial is null) WriteAcpState(session, command => SetInterrupted(command, null));
        else AppendAcpMessage(session, partial, (command, id) => SetInterrupted(command, id));
    }

    internal void MarkAcpBindingUnavailable(AgentSession session, AcpSessionBinding binding) => WriteAcpState(session, command =>
    {
        command.CommandText = """
            INSERT INTO session_acp_recovery(scope,session_id,unavailable_through_id) VALUES($scope,$id,$through)
            ON CONFLICT(scope,session_id) DO UPDATE SET unavailable_through_id=$through;
            """;
        command.Parameters.AddWithValue("$through", binding.ThroughMessageId);
    });

    private void WriteAcpState(AgentSession session, Action<SqliteCommand> configure)
    {
        using var gate = GateFor(session.Scope, session.Header.Id);
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            EnsureAcpHistoryCurrent(connection, transaction, session);
            EnsureAcpTable(connection, transaction);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            BindAcpSession(command, session);
            configure(command);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    private void AppendAcpMessage(AgentSession session, ChatMessage message, Action<SqliteCommand, long> configure) =>
        AppendCore(session, message, false, -1, null,
            (connection, transaction) => EnsureAcpHistoryCurrent(connection, transaction, session),
            (connection, transaction, messageId) =>
            {
                EnsureAcpTable(connection, transaction);
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                BindAcpSession(command, session);
                command.Parameters.AddWithValue("$message", messageId);
                configure(command, messageId);
                command.ExecuteNonQuery();
            });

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
            -- Keep the interrupted marker after a local truncate: the remote side may still have that turn.
            CREATE TABLE IF NOT EXISTS session_acp_recovery (
                scope TEXT NOT NULL,
                session_id TEXT NOT NULL,
                replay_digest TEXT,
                pending_remote_id TEXT,
                pending_directory TEXT,
                pending_user_id INTEGER,
                partial_message_id INTEGER,
                prompt_digest TEXT,
                pending_status TEXT,
                unavailable_through_id INTEGER,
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

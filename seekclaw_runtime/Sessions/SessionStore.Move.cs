using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Sessions;

public sealed partial class SessionStore
{
    internal HashSet<string> MoveGroup(WorkspaceInfo workspace, string id)
    {
        ValidateSessionId(id);
        EnsureLegacyImported(workspace);
        using var connection = _database.OpenConnection();
        return ReadMoveGroup(connection, SeekClawDatabase.ScopeKey(workspace), id);
    }

    private static HashSet<string> ReadMoveGroup(SqliteConnection connection, string scope, string id,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            WITH RECURSIVE family(id) AS (
                SELECT id FROM sessions
                WHERE scope=$scope AND id=$id AND parent_session_id IS NULL AND archived=0
                UNION
                SELECT s.id FROM sessions s JOIN family f ON s.parent_session_id=f.id WHERE s.scope=$scope
            )
            SELECT id FROM family;
            """;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) ids.Add(reader.GetString(0));
        if (ids.Count == 0) throw new InvalidOperationException("找不到可移动的会话，请刷新任务列表。");
        return ids;
    }

    internal void Move(WorkspaceInfo source, WorkspaceInfo destination, string id, IReadOnlySet<string> checkedIds)
    {
        EnsureLegacyImported(destination);
        var from = SeekClawDatabase.ScopeKey(source);
        var to = SeekClawDatabase.ScopeKey(destination);
        using var gate = GateFor(from, id);
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            var ids = ReadMoveGroup(connection, from, id, transaction);
            if (!ids.SetEquals(checkedIds)) throw new InvalidOperationException("子任务已变化，请重新移动。");
            EnsureAcpTable(connection, transaction);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // Keep message IDs intact for history cursors, compaction checkpoints and turn usage.
            // All scoped foreign keys must resolve again at commit.
            command.CommandText = """
                PRAGMA defer_foreign_keys=ON;
                UPDATE sessions SET scope=$to, workspace=$workspace WHERE scope=$from AND id=$id;
                UPDATE messages SET scope=$to WHERE scope=$from AND session_id=$id;
                UPDATE turn_receipts SET scope=$to WHERE scope=$from AND session_id=$id;
                UPDATE steer_receipts SET scope=$to WHERE scope=$from AND session_id=$id;
                UPDATE session_context_checkpoints SET scope=$to WHERE scope=$from AND session_id=$id;
                UPDATE session_model_context SET scope=$to WHERE scope=$from AND session_id=$id;
                UPDATE session_turn_usage SET scope=$to WHERE scope=$from AND session_id=$id;
                UPDATE session_goals SET scope=$to WHERE scope=$from AND session_id=$id;
                UPDATE session_acp_bindings SET scope=$to WHERE scope=$from AND session_id=$id;
                UPDATE session_acp_recovery SET scope=$to WHERE scope=$from AND session_id=$id;
                UPDATE execution_records SET payload_json=json_set(payload_json,
                    '$.workspace',$root,'$.sessionWorkspace',$root,'$.sessionGlobal',json($global),'$.executionWorkspace',$root)
                WHERE kind='subagent' AND owner=$parent AND json_extract(payload_json,'$.sessionId')=$id;
                """;
            command.Parameters.AddWithValue("$from", from);
            command.Parameters.AddWithValue("$to", to);
            command.Parameters.AddWithValue("$workspace", destination.IsGlobal ? DBNull.Value : destination.Root);
            command.Parameters.AddWithValue("$root", destination.Root);
            command.Parameters.AddWithValue("$global", destination.IsGlobal ? "true" : "false");
            var moving = command.Parameters.Add("$id", SqliteType.Text);
            var parent = command.Parameters.Add("$parent", SqliteType.Text);
            foreach (var sessionId in ids)
            {
                if (ReadHeader(connection, to, sessionId, transaction) is not null)
                    throw new InvalidOperationException("目标工作区已有相同 ID 的会话。");
                moving.Value = sessionId;
                parent.Value = (object?)ReadHeader(connection, from, sessionId, transaction)?.ParentSessionId ?? DBNull.Value;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }
}

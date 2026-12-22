using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Data;

/// <summary>Shared SQLite storage for durable user data. Configuration remains file based.</summary>
public sealed class SeekClawDatabase
{
    private static readonly object InitializationGate = new();
    private static readonly HashSet<string> InitializedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _connectionString;

    public SeekClawDatabase(string? filePath = null)
    {
        FilePath = Path.GetFullPath(filePath ?? SeekClawPaths.DatabaseFile);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = 10,
        }.ToString();
        EnsureInitialized();
    }

    public string FilePath { get; }

    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=10000;";
        command.ExecuteNonQuery();
        return connection;
    }

    /// <summary>
    /// Drops and recreates all durable tables in place. Existing store objects keep
    /// pointing at the same database file, so the daemon can continue using the same
    /// runtime after a factory reset without restarting.
    /// </summary>
    public void Rebuild()
    {
        lock (InitializationGate)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            SqliteConnection.ClearPool(connection);
            DropSchema(connection);
            InitializeSchema(connection);
            SqliteConnection.ClearPool(connection);
            InitializedFiles.Add(FilePath);
        }
    }

    public static string ScopeKey(WorkspaceInfo workspace) =>
        (workspace.IsGlobal ? "global|" : "workspace|") + PathKey(workspace.Root);

    public static string PathKey(string path)
    {
        if (SeekClaw.Runtime.Ssh.SshPath.TryParse(path, out var connId, out var remotePath))
            return SeekClaw.Runtime.Ssh.SshPath.Format(connId, remotePath);
        var fullPath = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;
    }

    private void EnsureInitialized()
    {
        lock (InitializationGate)
        {
            if (InitializedFiles.Contains(FilePath) && File.Exists(FilePath)) return;

            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            InitializeSchema(connection);
            InitializedFiles.Add(FilePath);
        }
    }

    private static void DropSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys=OFF;
            PRAGMA busy_timeout=10000;

            DROP TABLE IF EXISTS session_context_checkpoints;
            DROP TABLE IF EXISTS steer_receipts;
            DROP TABLE IF EXISTS turn_receipts;
            DROP TABLE IF EXISTS session_turn_usage;
            DROP TABLE IF EXISTS session_model_context;
            DROP TABLE IF EXISTS messages;
            DROP TABLE IF EXISTS session_goals;
            DROP TABLE IF EXISTS execution_records;
            DROP TABLE IF EXISTS cross_session_memories;
            DROP TABLE IF EXISTS sessions;
            DROP TABLE IF EXISTS projects;
            DROP TABLE IF EXISTS scheduled_tasks;
            DROP TABLE IF EXISTS migrations;
            """;
        command.ExecuteNonQuery();
    }

    private static void InitializeSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA foreign_keys=ON;
            PRAGMA busy_timeout=10000;

            CREATE TABLE IF NOT EXISTS projects (
                id TEXT NOT NULL PRIMARY KEY,
                path TEXT NOT NULL,
                path_key TEXT NOT NULL UNIQUE,
                name TEXT NOT NULL,
                workspace_folders TEXT NOT NULL DEFAULT '[]',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS execution_records (
                kind TEXT NOT NULL,
                id TEXT NOT NULL,
                owner TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (kind, id)
            );
            CREATE INDEX IF NOT EXISTS ix_execution_records_owner ON execution_records(kind, owner);

            CREATE TABLE IF NOT EXISTS sessions (
                scope TEXT NOT NULL,
                id TEXT NOT NULL,
                workspace TEXT NULL,
                parent_session_id TEXT NULL,
                title TEXT NULL,
                title_source TEXT NOT NULL DEFAULT 'manual',
                archived INTEGER NOT NULL DEFAULT 0,
                reasoning_level INTEGER NOT NULL,
                model_ref TEXT NULL,
                network_enabled INTEGER NOT NULL DEFAULT 1,
                approval_mode TEXT NULL,
                llm_rounds INTEGER NOT NULL DEFAULT 0,
                execution_steps INTEGER NOT NULL DEFAULT 0,
                input_tokens INTEGER NOT NULL DEFAULT 0,
                total_input_tokens INTEGER NOT NULL DEFAULT 0,
                cached_input_tokens INTEGER NOT NULL DEFAULT 0,
                output_tokens INTEGER NOT NULL DEFAULT 0,
                output_elapsed_ms INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (scope, id)
            );

            CREATE INDEX IF NOT EXISTS ix_sessions_scope_updated
                ON sessions(scope, archived, updated_at DESC);

            CREATE INDEX IF NOT EXISTS ix_sessions_id ON sessions(id);

            CREATE TABLE IF NOT EXISTS turn_receipts (
                scope TEXT NOT NULL,
                session_id TEXT NOT NULL,
                client_turn_id TEXT NOT NULL,
                status TEXT NOT NULL,
                input_stored INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (scope, session_id, client_turn_id),
                FOREIGN KEY (scope, session_id) REFERENCES sessions(scope, id) ON DELETE CASCADE
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS steer_receipts (
                scope TEXT NOT NULL,
                session_id TEXT NOT NULL,
                client_turn_id TEXT NOT NULL,
                steer_id TEXT NOT NULL,
                accepted INTEGER NOT NULL,
                PRIMARY KEY (scope, session_id, client_turn_id, steer_id),
                FOREIGN KEY (scope, session_id)
                    REFERENCES sessions(scope, id) ON DELETE CASCADE
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS messages (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                scope TEXT NOT NULL,
                session_id TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                timestamp TEXT NOT NULL,
                FOREIGN KEY (scope, session_id)
                    REFERENCES sessions(scope, id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS ix_messages_session
                ON messages(scope, session_id, id);

            CREATE TABLE IF NOT EXISTS session_context_checkpoints (
                scope TEXT NOT NULL,
                session_id TEXT NOT NULL,
                covered_through_id INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                summary TEXT NOT NULL,
                PRIMARY KEY (scope, session_id),
                FOREIGN KEY (scope, session_id) REFERENCES sessions(scope, id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS ix_session_context_checkpoints_message
                ON session_context_checkpoints(covered_through_id);

            CREATE TABLE IF NOT EXISTS session_model_context (
                scope TEXT NOT NULL,
                session_id TEXT NOT NULL,
                projection_json TEXT NOT NULL,
                PRIMARY KEY (scope, session_id),
                FOREIGN KEY (scope, session_id) REFERENCES sessions(scope, id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS session_turn_usage (
                scope TEXT NOT NULL,
                session_id TEXT NOT NULL,
                start_id INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                through_id INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                usage_json TEXT NOT NULL,
                PRIMARY KEY (scope, session_id, start_id),
                FOREIGN KEY (scope, session_id) REFERENCES sessions(scope, id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS ix_session_turn_usage_start ON session_turn_usage(start_id);
            CREATE INDEX IF NOT EXISTS ix_session_turn_usage_through ON session_turn_usage(through_id);

            CREATE TABLE IF NOT EXISTS session_goals (
                scope TEXT NOT NULL,
                session_id TEXT NOT NULL,
                id TEXT NOT NULL,
                objective TEXT NOT NULL,
                criteria TEXT NOT NULL,
                status TEXT NOT NULL CHECK(status IN ('active', 'paused', 'complete')),
                progress TEXT NULL,
                pause_reason TEXT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (scope, session_id),
                FOREIGN KEY (scope, session_id)
                    REFERENCES sessions(scope, id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS cross_session_memories (
                id TEXT NOT NULL PRIMARY KEY,
                content TEXT NOT NULL,
                content_key TEXT NOT NULL UNIQUE,
                source_workspace TEXT NULL,
                source_session_id TEXT NULL,
                created_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_cross_session_memories_created
                ON cross_session_memories(created_at DESC);

            CREATE INDEX IF NOT EXISTS ix_cross_session_memories_workspace
                ON cross_session_memories(source_workspace);

            CREATE TABLE IF NOT EXISTS scheduled_tasks (
                id TEXT NOT NULL PRIMARY KEY,
                name TEXT NOT NULL,
                workspace TEXT NULL,
                prompt TEXT NOT NULL,
                cron TEXT NOT NULL,
                enabled INTEGER NOT NULL DEFAULT 1,
                last_run_at TEXT NULL,
                next_run_at TEXT NULL,
                last_status TEXT NULL,
                last_error TEXT NULL,
                last_output TEXT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_scheduled_tasks_enabled
                ON scheduled_tasks(enabled, next_run_at);

            CREATE TABLE IF NOT EXISTS migrations (
                scope TEXT NOT NULL PRIMARY KEY,
                source_dir TEXT NOT NULL,
                imported_at TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();

        EnsureColumn(connection, "sessions", "network_enabled", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn(connection, "turn_receipts", "input_stored", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "sessions", "approval_mode", "TEXT NULL");
        EnsureColumn(connection, "sessions", "model_ref", "TEXT NULL");
        EnsureColumn(connection, "sessions", "parent_session_id", "TEXT NULL");
        EnsureColumn(connection, "sessions", "title_source", "TEXT NOT NULL DEFAULT 'manual'");
        EnsureColumn(connection, "sessions", "llm_rounds", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "sessions", "execution_steps", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "sessions", "input_tokens", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "sessions", "total_input_tokens", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "sessions", "cached_input_tokens", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "sessions", "output_tokens", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "sessions", "output_elapsed_ms", "INTEGER NOT NULL DEFAULT 0");
        if (EnsureColumn(connection, "sessions", "has_started", "INTEGER NOT NULL DEFAULT 0"))
        {
            using var backfill = connection.CreateCommand();
            backfill.CommandText = """
                UPDATE sessions SET has_started = 1
                WHERE llm_rounds > 0 OR execution_steps > 0 OR EXISTS (
                    SELECT 1 FROM messages WHERE messages.scope = sessions.scope
                        AND messages.session_id = sessions.id
                        AND json_valid(payload_json) AND json_extract(payload_json, '$.role') = 'user');
                """;
            backfill.ExecuteNonQuery();
        }
        EnsureColumn(connection, "scheduled_tasks", "session_id", "TEXT NULL");
        EnsureColumn(connection, "scheduled_tasks", "run_in_worktree", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "scheduled_tasks", "notification_policy", "TEXT NOT NULL DEFAULT 'always'");
        EnsureColumn(connection, "projects", "workspace_folders", "TEXT NOT NULL DEFAULT '[]'");
    }

    private static bool EnsureColumn(
        SqliteConnection connection,
        string table,
        string column,
        string definition)
    {
        using var check = connection.CreateCommand();
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}';";
        if (Convert.ToInt64(check.ExecuteScalar()) != 0) return false;

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
        return true;
    }
}

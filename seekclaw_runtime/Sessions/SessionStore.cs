using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Goals;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Sessions;

/// <summary>A live conversation persisted in the central SeekClaw SQLite database.</summary>
public sealed class AgentSession
{
    public required SessionHeader Header { get; init; }
    public List<ChatMessage> Messages { get; } = [];
    public required string FilePath { get; init; }
    internal string Scope { get; init; } = "";
    internal List<long> MessageIds { get; } = [];
    internal string? PendingTurnReceipt { get; set; }
    internal SessionContextCheckpoint? ContextCheckpoint { get; set; }
    internal SessionModelContext ModelContext { get; set; } = SessionModelContext.Empty;
    internal SessionTurnUsage? LatestTurnUsage { get; set; }
    private TurnApprovalOverride? _approvalOverride;

    /// <summary>Sets an approval mode for the next turn. Dispose after that turn.</summary>
    public IDisposable OverrideApprovalModeForTurn(AgentMode mode)
    {
        lock (this)
        {
            if (_approvalOverride is not null)
                throw new InvalidOperationException("An approval mode override is already in use for this conversation.");
            return _approvalOverride = new TurnApprovalOverride(this, mode.ToModeString());
        }
    }

    internal void ApplyTurnApprovalModeOverride()
    {
        lock (this) _approvalOverride?.Apply();
    }

    private sealed class TurnApprovalOverride(AgentSession session, string mode) : IDisposable
    {
        private string? _original;
        private bool _applied;

        public void Apply()
        {
            if (_applied) return;
            _original = session.Header.ApprovalMode;
            session.Header.ApprovalMode = mode;
            _applied = true;
        }

        public void Dispose()
        {
            lock (session)
            {
                if (!ReferenceEquals(session._approvalOverride, this)) return;
                if (_applied && session.Header.ApprovalMode == mode)
                    session.Header.ApprovalMode = _original;
                session._approvalOverride = null;
            }
        }
    }
}

internal sealed record SessionContextCheckpoint(int CoveredMessageCount, string Summary);

public interface ISessionStore
{
    AgentSession Create(
        WorkspaceInfo workspace,
        ReasoningLevel reasoningLevel = ReasoningLevel.High,
        bool networkEnabled = true,
        string? parentSessionId = null,
        string? modelRef = null,
        string? approvalMode = null);
    AgentSession Fork(
        WorkspaceInfo workspace,
        string sourceSessionId,
        int keepMessageCount = 0,
        string? title = null);
    AgentSession? Load(WorkspaceInfo workspace, string sessionId);
    SessionHeader? GetHeader(WorkspaceInfo workspace, string sessionId) => Load(workspace, sessionId)?.Header;
    AgentSession? LoadLatest(WorkspaceInfo workspace);
    IReadOnlySet<string> ObservedModelRefs();
    IReadOnlyList<SessionHeader> List(WorkspaceInfo workspace, bool includeArchived = false);
    void Append(AgentSession session, ChatMessage message, bool suggestInputTitle = true);
    /// <summary>Appends a completed main response and its updated turn usage together.</summary>
    void AppendWithTurnUsage(AgentSession session, ChatMessage message, int turnStartIndex, SessionTurnUsage usage) =>
        Append(session, message);
    /// <summary>Saves model context for a prefix whose last message still matches the transcript.</summary>
    bool TrySaveContextCheckpoint(AgentSession session, int coveredMessageCount, ChatMessage coveredThrough, string summary);
    /// <summary>Reads the saved request projection metadata for this session.</summary>
    SessionModelContext ReadModelContext(AgentSession session);
    /// <summary>Replaces the saved request projection metadata for this session.</summary>
    void SaveModelContext(AgentSession session, SessionModelContext state);
    /// <summary>Explicitly replaces the transcript and invalidates its saved model context.</summary>
    void ReplaceHistory(AgentSession session, IReadOnlyList<ChatMessage> messages);
    /// <summary>Drops persisted messages after the first N (used by "regenerate").</summary>
    void Truncate(WorkspaceInfo workspace, string sessionId, int keepMessageCount);
    SessionHeader UpdateMetadata(
        WorkspaceInfo workspace,
        string sessionId,
        string? title = null,
        bool? archived = null,
        ReasoningLevel? reasoningLevel = null,
        bool? networkEnabled = null,
        string? modelRef = null,
        bool clearModelRef = false,
        bool setModelRefIfMissing = false,
        bool markStarted = false,
        bool setReasoningLevelOnlyWhenBinding = false,
        string? approvalMode = null);
    SessionHeader RecordUsage(WorkspaceInfo workspace, string sessionId, SessionUsage usage);
    /// <summary>Sets an automatic title only while the session has not been manually named.</summary>
    SessionHeader? TrySetGeneratedTitle(WorkspaceInfo workspace, string sessionId, string title);
    void Delete(WorkspaceInfo workspace, string sessionId);
    void DeleteAll(WorkspaceInfo workspace);
}

public sealed partial class SessionStore : ISessionStore, ISessionHistoryReader
{
    private static readonly GateTable SessionGates = new();
    private static readonly GateTable MigrationGates = new();
    private const string LegacyGlobalModePrefix = "legacy-approval-mode|";
    private readonly SeekClawDatabase _database;
    private readonly IConfigStore? _configStore;

    public SessionStore() : this(new SeekClawDatabase()) { }

    public SessionStore(string databaseFile) : this(new SeekClawDatabase(databaseFile)) { }

    public SessionStore(SeekClawDatabase database) => _database = database;

    public SessionStore(SeekClawDatabase database, IConfigStore configStore, IWorkspaceManager workspaces) : this(database)
    {
        _configStore = configStore;
        MigrateApprovalModes(workspaces);
    }

    private string ApprovalModeFor(WorkspaceInfo workspace, string? mode = null) =>
        AgentModeExtensions.ResolveApprovalMode(mode, workspace.Config?.Mode, _configStore?.Config.Agent.Mode).ToModeString();

    private void MigrateApprovalModes(IWorkspaceManager workspaces)
    {
        using var connection = _database.OpenConnection();
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT DISTINCT scope FROM sessions WHERE approval_mode IS NULL;";
        var scopes = new List<string>();
        using (var reader = select.ExecuteReader())
            while (reader.Read()) scopes.Add(reader.GetString(0));
        if (scopes.Count == 0) return;

        var stateRoot = workspaces.CreateGlobal().Root;
        var globalDefault = _configStore?.Config.Agent.Mode;
        using var transaction = connection.BeginTransaction(deferred: false);
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE sessions SET approval_mode = $mode WHERE scope = $scope AND approval_mode IS NULL;";
        var mode = update.Parameters.Add("$mode", SqliteType.Text);
        var scope = update.Parameters.Add("$scope", SqliteType.Text);
        foreach (var key in scopes)
        {
            string? workspaceMode = null;
            const string prefix = "workspace|";
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                var configFile = Path.Combine(WorkspaceManager.GetStateDirectory(stateRoot, key[prefix.Length..]), "config.json");
                try
                {
                    if (File.Exists(configFile))
                        workspaceMode = JsonSerializer.Deserialize(File.ReadAllText(configFile),
                            SeekClawJsonContext.Default.WorkspaceConfig)?.Mode;
                }
                catch (JsonException) { workspaceMode = "readonly"; }
                catch (IOException) { workspaceMode = "readonly"; }
                catch (UnauthorizedAccessException) { workspaceMode = "readonly"; }
            }
            scope.Value = key;
            mode.Value = AgentModeExtensions.ResolveApprovalMode(null, workspaceMode, globalDefault).ToModeString();
            update.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal void PreserveLegacyApprovalModes(WorkspaceInfo workspace, bool changingGlobalDefault, bool changingWorkspaceDefault)
    {
        if (changingWorkspaceDefault) EnsureLegacyImported(workspace);
        if (!changingGlobalDefault) return;

        // Keep the first pre-change default for JSONL scopes that are still on disk.
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO migrations(scope, source_dir, imported_at)
            SELECT $scope, $source, $now
            WHERE NOT EXISTS (SELECT 1 FROM migrations WHERE scope GLOB $pattern);
            """;
        var globalMode = AgentModeExtensions.ResolveApprovalMode(null, null, _configStore?.Config.Agent.Mode);
        command.Parameters.AddWithValue("$scope", LegacyGlobalModePrefix + globalMode.ToModeString());
        command.Parameters.AddWithValue("$source", workspace.SessionsDir);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$pattern", LegacyGlobalModePrefix + "*");
        command.ExecuteNonQuery();
    }

    public AgentSession Create(
        WorkspaceInfo workspace,
        ReasoningLevel reasoningLevel = ReasoningLevel.High,
        bool networkEnabled = true,
        string? parentSessionId = null,
        string? modelRef = null,
        string? approvalMode = null)
    {
        EnsureLegacyImported(workspace);
        var id = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        var now = DateTimeOffset.UtcNow;
        var header = new SessionHeader
        {
            Id = id,
            Workspace = workspace.IsGlobal ? null : Path.GetFullPath(workspace.Root),
            ParentSessionId = string.IsNullOrWhiteSpace(parentSessionId) ? null : parentSessionId,
            ModelRef = modelRef,
            ReasoningLevel = reasoningLevel.NormalizeUserSelection(),
            NetworkEnabled = networkEnabled,
            ApprovalMode = ApprovalModeFor(workspace, approvalMode),
            CreatedAt = now,
            UpdatedAt = now,
        };
        var scope = SeekClawDatabase.ScopeKey(workspace);

        using var connection = _database.OpenConnection();
        InsertSession(connection, null, scope, header);
        return NewSession(header, scope);
    }

    public AgentSession Fork(
        WorkspaceInfo workspace,
        string sourceSessionId,
        int keepMessageCount = 0,
        string? title = null)
    {
        ValidateSessionId(sourceSessionId);
        EnsureLegacyImported(workspace);
        var scope = SeekClawDatabase.ScopeKey(workspace);

        using var gate = GateFor(scope, sourceSessionId);
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            var sourceHeader = ReadHeader(connection, scope, sourceSessionId, transaction)
                ?? throw new FileNotFoundException($"Session not found: {sourceSessionId}", _database.FilePath);

            var newId = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
            var now = DateTimeOffset.UtcNow;
            var branchTitle = string.IsNullOrWhiteSpace(title)
                ? (sourceHeader.Title != null ? $"{sourceHeader.Title} (分支)" : "分支任务")
                : title;

            var newHeader = new SessionHeader
            {
                Id = newId,
                Workspace = sourceHeader.Workspace,
                Title = branchTitle,
                TitleSource = "manual",
                Archived = false,
                ModelRef = sourceHeader.ModelRef,
                HasStarted = sourceHeader.HasStarted,
                ReasoningLevel = sourceHeader.ReasoningLevel,
                NetworkEnabled = sourceHeader.NetworkEnabled,
                ApprovalMode = ApprovalModeFor(workspace, sourceHeader.ApprovalMode),
                CreatedAt = now,
                UpdatedAt = now,
            };

            InsertSession(connection, transaction, scope, newHeader);

            using (var copyCmd = connection.CreateCommand())
            {
                copyCmd.Transaction = transaction;
                if (keepMessageCount > 0)
                {
                    copyCmd.CommandText = """
                        INSERT INTO messages(scope, session_id, payload_json, timestamp)
                        SELECT $scope, $newSessionId, payload_json, timestamp
                        FROM messages
                        WHERE scope = $scope AND session_id = $sourceSessionId
                        ORDER BY id
                        LIMIT $limit;
                        """;
                    copyCmd.Parameters.AddWithValue("$limit", keepMessageCount);
                }
                else
                {
                    copyCmd.CommandText = """
                        INSERT INTO messages(scope, session_id, payload_json, timestamp)
                        SELECT $scope, $newSessionId, payload_json, timestamp
                        FROM messages
                        WHERE scope = $scope AND session_id = $sourceSessionId
                        ORDER BY id;
                        """;
                }
                copyCmd.Parameters.AddWithValue("$scope", scope);
                copyCmd.Parameters.AddWithValue("$sourceSessionId", sourceSessionId);
                copyCmd.Parameters.AddWithValue("$newSessionId", newId);
                copyCmd.ExecuteNonQuery();
            }

            CopyContextCheckpoint(connection, transaction, scope, sourceSessionId, newId);
            CopyTurnUsage(connection, transaction, scope, sourceSessionId, newId);
            // Projection metadata is local to the source transcript's message IDs.
            var session = ReadTranscript(connection, transaction, newHeader, scope);
            transaction.Commit();
            return session;
        }
    }

    public AgentSession? Load(WorkspaceInfo workspace, string sessionId)
    {
        ValidateSessionId(sessionId);
        EnsureLegacyImported(workspace);
        var scope = SeekClawDatabase.ScopeKey(workspace);
        using (var gate = GateFor(scope, sessionId))
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var header = ReadHeader(connection, scope, sessionId, transaction);
            if (header is null) return null;

            return ReadTranscript(connection, transaction, header, scope);
        }
    }

    public AgentSession? LoadLatest(WorkspaceInfo workspace)
    {
        var latest = List(workspace).FirstOrDefault();
        return latest is null ? null : Load(workspace, latest.Id);
    }

    public SessionHeader? GetHeader(WorkspaceInfo workspace, string sessionId)
    {
        ValidateSessionId(sessionId);
        EnsureLegacyImported(workspace);
        using var connection = _database.OpenConnection();
        return ReadHeader(connection, SeekClawDatabase.ScopeKey(workspace), sessionId);
    }

    public IReadOnlySet<string> ObservedModelRefs()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT model_ref FROM sessions WHERE has_started = 1 AND model_ref IS NOT NULL;";
        using var reader = command.ExecuteReader();
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) references.Add(reader.GetString(0));
        return references;
    }

    public IReadOnlyList<SessionHeader> List(WorkspaceInfo workspace, bool includeArchived = false)
    {
        EnsureLegacyImported(workspace);
        var scope = SeekClawDatabase.ScopeKey(workspace);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        // Older child sessions predate parent_session_id. Recover their explicit
        // relationship from durable task records, scoped to the original workspace.
        // The uncorrelated NOT IN subquery is evaluated once, rather than scanning
        // all task records for every listed conversation.
        const string safePayload = "CASE WHEN json_valid(payload_json) THEN payload_json ELSE '{}' END";
        var recordWorkspace = $"rtrim(replace(json_extract({safePayload}, '$.workspace'), char(92), '/'), '/')";
        if (OperatingSystem.IsWindows()) recordWorkspace = $"lower({recordWorkspace})";
        command.CommandText = $"""
            SELECT id, title, workspace, archived, reasoning_level, network_enabled,
                   llm_rounds, execution_steps, input_tokens, total_input_tokens,
                   cached_input_tokens, output_tokens, output_elapsed_ms,
                   created_at, updated_at, parent_session_id, title_source, model_ref, has_started, approval_mode
            FROM sessions
            WHERE scope = $scope {(includeArchived ? "" : "AND archived = 0")}
              AND parent_session_id IS NULL
              AND id NOT IN (
                  SELECT json_extract({safePayload}, '$.sessionId')
                  FROM execution_records
                  WHERE kind = 'subagent'
                    AND json_type({safePayload}, '$.sessionId') = 'text'
                    AND {recordWorkspace} = $workspaceKey
              )
            ORDER BY updated_at DESC;
            """;
        command.Parameters.AddWithValue("$scope", scope);
        var workspaceKey = SeekClawDatabase.PathKey(workspace.Root).Replace('\\', '/');
        command.Parameters.AddWithValue("$workspaceKey", OperatingSystem.IsWindows() ? workspaceKey.ToLowerInvariant() : workspaceKey);
        using var reader = command.ExecuteReader();
        var headers = new List<SessionHeader>();
        while (reader.Read()) headers.Add(ReadHeader(reader));
        return headers;
    }

    public void Append(AgentSession session, ChatMessage message, bool suggestInputTitle = true) =>
        AppendCore(session, message, suggestInputTitle, -1, null);

    public void AppendWithTurnUsage(AgentSession session, ChatMessage message, int turnStartIndex, SessionTurnUsage usage) =>
        AppendCore(session, message, true, turnStartIndex, usage);

    private void AppendCore(AgentSession session, ChatMessage message, bool suggestInputTitle,
        int turnStartIndex, SessionTurnUsage? usage,
        Action<SqliteConnection, SqliteTransaction>? beforeInsert = null,
        Action<SqliteConnection, SqliteTransaction, long>? afterInsert = null)
    {
        var record = ToRecord(message);
        var payload = JsonSerializer.Serialize(record, SeekClawJsonContext.Compact.SessionMessage);
        var now = DateTimeOffset.UtcNow;
        var titleInput = suggestInputTitle && record.Role == "user" && record.Text is { } text
            ? SessionTitleGenerator.GetUserText(text)
            : null;
        var suggestedTitle = string.IsNullOrWhiteSpace(titleInput) ? null : TitleFrom(titleInput);

        using (var gate = GateFor(session.Scope, session.Header.Id))
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            // Check before inserting: an intervening truncate/replace must not attach
            // this request's usage to the retained or rewritten transcript.
            var saveUsage = usage is not null && session.MessageIds.Count == session.Messages.Count
                && turnStartIndex >= 0 && turnStartIndex < session.Messages.Count && session.Messages[turnStartIndex].StartsTurn
                && HasCurrentTurnPrefix(connection, transaction, session, turnStartIndex);
            beforeInsert?.Invoke(connection, transaction);
            var messageId = InsertMessage(connection, transaction, session, record, payload);
            afterInsert?.Invoke(connection, transaction, messageId);
            // A client may disconnect before the turn acquires its lock. Confirm
            // delivery only in the transaction that saves the originating input.
            var receipt = message.StartsTurn && message.Role == ChatRole.User ? session.PendingTurnReceipt : null;
            if (receipt is not null)
            {
                using var delivered = connection.CreateCommand();
                delivered.Transaction = transaction;
                delivered.CommandText = """
                    UPDATE turn_receipts SET input_stored = 1
                    WHERE scope = $scope AND session_id = $session AND client_turn_id = $turn
                    """;
                delivered.Parameters.AddWithValue("$scope", session.Scope);
                delivered.Parameters.AddWithValue("$session", session.Header.Id);
                delivered.Parameters.AddWithValue("$turn", receipt);
                if (delivered.ExecuteNonQuery() != 1) throw new InvalidOperationException("Missing turn receipt.");
            }
            if (saveUsage)
                WriteTurnUsage(connection, transaction, session, session.MessageIds[turnStartIndex], messageId, usage!);
            using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE sessions SET
                        updated_at = $updatedAt,
                        has_started = MAX(has_started, $isUser),
                        title_source = CASE WHEN title IS NULL AND title_source = 'pending' AND $suggestedTitle IS NOT NULL
                            THEN 'input' ELSE title_source END,
                        title = CASE WHEN title IS NULL AND title_source = 'pending' AND $suggestedTitle IS NOT NULL
                            THEN $suggestedTitle ELSE title END
                    WHERE scope = $scope AND id = $sessionId;
                    """;
                update.Parameters.AddWithValue("$updatedAt", now.ToString("O"));
                update.Parameters.AddWithValue("$isUser", record.Role == "user" ? 1 : 0);
                update.Parameters.AddWithValue("$suggestedTitle", (object?)suggestedTitle ?? DBNull.Value);
                update.Parameters.AddWithValue("$scope", session.Scope);
                update.Parameters.AddWithValue("$sessionId", session.Header.Id);
                if (update.ExecuteNonQuery() == 0)
                    throw new FileNotFoundException($"Session not found: {session.Header.Id}", _database.FilePath);
            }
            transaction.Commit();
            if (receipt is not null) session.PendingTurnReceipt = null;
            session.Messages.Add(message);
            if (record.Role == "user") session.Header.HasStarted = true;
            session.MessageIds.Add(messageId);
            session.Header.UpdatedAt = now;
            if (session.Header.Title is null && session.Header.TitleSource == "pending" && suggestedTitle is not null)
            {
                session.Header.Title = suggestedTitle;
                session.Header.TitleSource = "input";
            }
        }
    }

    public void Truncate(WorkspaceInfo workspace, string sessionId, int keepMessageCount) =>
        Truncate(workspace, sessionId, keepMessageCount, null);

    internal void Truncate(WorkspaceInfo workspace, string sessionId, int keepMessageCount, string? expectedMessageId)
    {
        ValidateSessionId(sessionId);
        EnsureLegacyImported(workspace);
        var scope = SeekClawDatabase.ScopeKey(workspace);
        using (var gate = GateFor(scope, sessionId))
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            if (expectedMessageId is not null)
            {
                var header = ReadHeader(connection, scope, sessionId, transaction);
                if (header is null || !DesktopTokens(NewSession(header, scope)).TryRead("message", expectedMessageId, out var target)
                    || ReadMessageIdAt(connection, transaction, scope, sessionId, keepMessageCount) != target.Row)
                    throw new InvalidOperationException("Session history has changed. Reload the conversation and try again.");
            }
            var keepId = keepMessageCount <= 0
                ? 0
                : ReadMessageIdAt(connection, transaction, scope, sessionId, keepMessageCount - 1);
            if (keepId is null) return;

            int removed;
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM messages WHERE scope = $scope AND session_id = $sessionId AND id > $keepId;";
                delete.Parameters.AddWithValue("$scope", scope);
                delete.Parameters.AddWithValue("$sessionId", sessionId);
                delete.Parameters.AddWithValue("$keepId", keepId.Value);
                removed = delete.ExecuteNonQuery();
            }
            if (removed == 0) return;

            ClearModelContext(connection, transaction, scope, sessionId);

            PauseRewoundGoal(connection, transaction, scope, sessionId);
            using (var touch = connection.CreateCommand())
            {
                touch.Transaction = transaction;
                touch.CommandText = "UPDATE sessions SET updated_at = $updatedAt WHERE scope = $scope AND id = $sessionId;";
                touch.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
                touch.Parameters.AddWithValue("$scope", scope);
                touch.Parameters.AddWithValue("$sessionId", sessionId);
                touch.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public bool TrySaveContextCheckpoint(AgentSession session, int coveredMessageCount, ChatMessage coveredThrough, string summary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(summary);
        using var gate = GateFor(session.Scope, session.Header.Id);
        lock (gate.Lock)
        {
            var offset = coveredMessageCount - 1;
            if (offset < 0 || offset >= session.Messages.Count || offset >= session.MessageIds.Count
                || !ReferenceEquals(session.Messages[offset], coveredThrough)) return false;

            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            if (!WriteContextCheckpoint(connection, transaction, session.Scope, session.Header.Id,
                    session.MessageIds[offset], summary)) return false;
            transaction.Commit();
            session.ContextCheckpoint = new(coveredMessageCount, summary);
            return true;
        }
    }

    public void ReplaceHistory(AgentSession session, IReadOnlyList<ChatMessage> messages)
    {
        // Snapshot before touching session.Messages: callers may pass the session's own
        // list, and the in-memory replacement below must not alias the DB payload source.
        var snapshot = messages.ToList();
        using (var gate = GateFor(session.Scope, session.Header.Id))
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = """
                    DELETE FROM messages WHERE scope = $scope AND session_id = $sessionId;
                    """;
                delete.Parameters.AddWithValue("$scope", session.Scope);
                delete.Parameters.AddWithValue("$sessionId", session.Header.Id);
                delete.ExecuteNonQuery();
            }

            var ids = new List<long>(snapshot.Count);
            foreach (var message in snapshot)
            {
                var record = ToRecord(message);
                var payload = JsonSerializer.Serialize(record, SeekClawJsonContext.Compact.SessionMessage);
                ids.Add(InsertMessage(connection, transaction, session, record, payload));
            }

            ClearModelContext(connection, transaction, session.Scope, session.Header.Id);
            transaction.Commit();

            // Keep DB and the live in-memory history under the same per-session lock.
            // Concurrent append/compaction can otherwise observe a half-rewritten list.
            session.Messages.Clear();
            session.Messages.AddRange(snapshot);
            session.MessageIds.Clear();
            session.MessageIds.AddRange(ids);
            session.ContextCheckpoint = null;
        }
    }

    public SessionHeader UpdateMetadata(
        WorkspaceInfo workspace,
        string sessionId,
        string? title = null,
        bool? archived = null,
        ReasoningLevel? reasoningLevel = null,
        bool? networkEnabled = null,
        string? modelRef = null,
        bool clearModelRef = false,
        bool setModelRefIfMissing = false,
        bool markStarted = false,
        bool setReasoningLevelOnlyWhenBinding = false,
        string? approvalMode = null)
    {
        ValidateSessionId(sessionId);
        EnsureLegacyImported(workspace);
        var scope = SeekClawDatabase.ScopeKey(workspace);
        using (var gate = GateFor(scope, sessionId))
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            var assignments = new List<string> { "updated_at = $updatedAt" };
            if (markStarted) assignments.Add("has_started = 1");
            using var command = connection.CreateCommand();
            command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
            if (title is not null)
            {
                assignments.Add("title = $title");
                assignments.Add("title_source = 'manual'");
                command.Parameters.AddWithValue("$title",
                    string.IsNullOrWhiteSpace(title) ? DBNull.Value : title.Trim());
            }
            if (archived is not null)
            {
                assignments.Add("archived = $archived");
                command.Parameters.AddWithValue("$archived", archived.Value ? 1 : 0);
            }
            if (reasoningLevel is not null && (!setReasoningLevelOnlyWhenBinding || modelRef is not null))
            {
                assignments.Add(setReasoningLevelOnlyWhenBinding
                    ? "reasoning_level = CASE WHEN model_ref IS NULL THEN $reasoningLevel ELSE reasoning_level END"
                    : "reasoning_level = $reasoningLevel");
                command.Parameters.AddWithValue("$reasoningLevel", (int)reasoningLevel.Value.NormalizeUserSelection());
            }
            if (networkEnabled is not null)
            {
                assignments.Add("network_enabled = $networkEnabled");
                command.Parameters.AddWithValue("$networkEnabled", networkEnabled.Value ? 1 : 0);
            }
            if (approvalMode is not null)
            {
                assignments.Add("approval_mode = $approvalMode");
                command.Parameters.AddWithValue("$approvalMode", ApprovalModeFor(workspace, approvalMode));
            }
            if (modelRef is not null || clearModelRef)
            {
                assignments.Add(setModelRefIfMissing ? "model_ref = COALESCE(model_ref, $modelRef)" : "model_ref = $modelRef");
                command.Parameters.AddWithValue("$modelRef", (object?)modelRef ?? DBNull.Value);
            }
            command.CommandText = $"""
                UPDATE sessions SET {string.Join(", ", assignments)}
                WHERE scope = $scope AND id = $sessionId;
                """;
            command.Parameters.AddWithValue("$scope", scope);
            command.Parameters.AddWithValue("$sessionId", sessionId);
            if (command.ExecuteNonQuery() == 0)
                throw new FileNotFoundException($"Session not found: {sessionId}", _database.FilePath);
            return ReadHeader(connection, scope, sessionId)
                ?? throw new FileNotFoundException($"Session not found: {sessionId}", _database.FilePath);
        }
    }

    public SessionHeader? TrySetGeneratedTitle(WorkspaceInfo workspace, string sessionId, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ValidateSessionId(sessionId);
        var scope = SeekClawDatabase.ScopeKey(workspace);
        using var gate = GateFor(scope, sessionId);
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var command = connection.CreateCommand();
            // A late background summary must never overwrite a manual rename or
            // resurrect a deleted conversation. Naming does not reorder the sidebar.
            command.CommandText = """
                UPDATE sessions SET title = $title, title_source = 'generated'
                WHERE scope = $scope AND id = $sessionId AND title_source IN ('pending', 'input');
                """;
            command.Parameters.AddWithValue("$title", title.Trim());
            command.Parameters.AddWithValue("$scope", scope);
            command.Parameters.AddWithValue("$sessionId", sessionId);
            return command.ExecuteNonQuery() == 0 ? null : ReadHeader(connection, scope, sessionId);
        }
    }

    public SessionHeader RecordUsage(WorkspaceInfo workspace, string sessionId, SessionUsage usage)
    {
        ValidateSessionId(sessionId);
        EnsureLegacyImported(workspace);
        var scope = SeekClawDatabase.ScopeKey(workspace);
        using (var gate = GateFor(scope, sessionId))
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE sessions SET
                    llm_rounds = llm_rounds + $llmRounds,
                    execution_steps = execution_steps + $executionSteps,
                    input_tokens = input_tokens + $inputTokens,
                    total_input_tokens = total_input_tokens + $totalInputTokens,
                    cached_input_tokens = cached_input_tokens + $cachedInputTokens,
                    output_tokens = output_tokens + $outputTokens,
                    output_elapsed_ms = output_elapsed_ms + $outputElapsedMs,
                    updated_at = $updatedAt
                WHERE scope = $scope AND id = $sessionId;
                """;
            command.Parameters.AddWithValue("$llmRounds", usage.LlmRounds);
            command.Parameters.AddWithValue("$executionSteps", usage.ExecutionSteps);
            command.Parameters.AddWithValue("$inputTokens", usage.InputTokens);
            command.Parameters.AddWithValue("$totalInputTokens", usage.TotalInputTokens);
            command.Parameters.AddWithValue("$cachedInputTokens", usage.CachedInputTokens);
            command.Parameters.AddWithValue("$outputTokens", usage.OutputTokens);
            command.Parameters.AddWithValue("$outputElapsedMs", usage.OutputElapsedMs);
            command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$scope", scope);
            command.Parameters.AddWithValue("$sessionId", sessionId);
            if (command.ExecuteNonQuery() == 0)
                throw new FileNotFoundException($"Session not found: {sessionId}", _database.FilePath);
            return ReadHeader(connection, scope, sessionId)
                ?? throw new FileNotFoundException($"Session not found: {sessionId}", _database.FilePath);
        }
    }

    public void Delete(WorkspaceInfo workspace, string sessionId) =>
        Delete(workspace, sessionId, requireArchived: false, removedWorktreeIds: []);

    internal IReadOnlySet<string> ArchivedTaskChildren(WorkspaceInfo workspace, string sessionId)
    {
        var header = GetHeader(workspace, sessionId)
            ?? throw new FileNotFoundException($"Session not found: {sessionId}", _database.FilePath);
        if (!header.Archived) throw new InvalidOperationException("该任务已恢复，已跳过删除。");

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM sessions WHERE scope = $scope AND parent_session_id = $sessionId;";
        command.Parameters.AddWithValue("$scope", SeekClawDatabase.ScopeKey(workspace));
        command.Parameters.AddWithValue("$sessionId", sessionId);
        using var reader = command.ExecuteReader();
        var children = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) children.Add(reader.GetString(0));
        return children;
    }

    internal void Delete(WorkspaceInfo workspace, string sessionId, bool requireArchived,
        IReadOnlyList<string> removedWorktreeIds)
    {
        ValidateSessionId(sessionId);
        EnsureLegacyImported(workspace);
        var scope = SeekClawDatabase.ScopeKey(workspace);
        using (var gate = GateFor(scope, sessionId))
        lock (gate.Lock)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            // A different client may have restored the task since the archive list was read.
            if (requireArchived && ReadHeader(connection, scope, sessionId, transaction) is { Archived: false })
                throw new InvalidOperationException("该任务已恢复，已跳过删除。");
            if (removedWorktreeIds.Count > 0)
            {
                using var remove = connection.CreateCommand();
                remove.Transaction = transaction;
                remove.CommandText = "DELETE FROM execution_records WHERE kind = 'worktree' AND id = $id;";
                var id = remove.Parameters.Add("$id", SqliteType.Text);
                foreach (var worktreeId in removedWorktreeIds)
                {
                    id.Value = worktreeId;
                    remove.ExecuteNonQuery();
                }
            }
            using (var deleteRecords = connection.CreateCommand())
            {
                deleteRecords.Transaction = transaction;
                deleteRecords.CommandText = "DELETE FROM execution_records WHERE kind = 'subagent' AND owner = $sessionId;";
                deleteRecords.Parameters.AddWithValue("$sessionId", sessionId);
                deleteRecords.ExecuteNonQuery();
            }
            using (var deleteChildren = connection.CreateCommand())
            {
                deleteChildren.Transaction = transaction;
                deleteChildren.CommandText = "DELETE FROM sessions WHERE scope = $scope AND parent_session_id = $sessionId;";
                deleteChildren.Parameters.AddWithValue("$scope", scope);
                deleteChildren.Parameters.AddWithValue("$sessionId", sessionId);
                deleteChildren.ExecuteNonQuery();
            }
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM sessions WHERE scope = $scope AND id = $sessionId;";
                command.Parameters.AddWithValue("$scope", scope);
                command.Parameters.AddWithValue("$sessionId", sessionId);
                if (command.ExecuteNonQuery() == 0)
                    throw new FileNotFoundException($"Session not found: {sessionId}", _database.FilePath);
            }
            transaction.Commit();
            DeleteLegacyFile(workspace, sessionId);
        }
    }

    public void DeleteAll(WorkspaceInfo workspace)
    {
        EnsureLegacyImported(workspace);
        var scope = SeekClawDatabase.ScopeKey(workspace);
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM sessions WHERE scope = $scope;";
            command.Parameters.AddWithValue("$scope", scope);
            command.ExecuteNonQuery();
        }

        if (!Directory.Exists(workspace.SessionsDir)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(workspace.SessionsDir, "*.jsonl"))
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private AgentSession ReadTranscript(SqliteConnection connection, SqliteTransaction transaction, SessionHeader header, string scope)
    {
        var session = NewSession(header, scope);
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT id, payload_json FROM messages
                WHERE scope = $scope AND session_id = $sessionId ORDER BY id;
                """;
            command.Parameters.AddWithValue("$scope", scope);
            command.Parameters.AddWithValue("$sessionId", header.Id);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    var record = JsonSerializer.Deserialize(reader.GetString(1), SeekClawJsonContext.Compact.SessionMessage);
                    if (record is null) continue;
                    session.Messages.Add(ToMessage(record));
                    session.MessageIds.Add(reader.GetInt64(0));
                }
                catch (JsonException) { }
            }
        }
        if (ReadContextCheckpoint(connection, transaction, scope, header.Id) is { } checkpoint
            && session.MessageIds.BinarySearch(checkpoint.ThroughId) is >= 0 and var index)
            session.ContextCheckpoint = new(index + 1, checkpoint.Summary);
        session.LatestTurnUsage = ReadLatestTurnUsage(connection, transaction, session);
        return session;
    }

    private static (long ThroughId, string Summary)? ReadContextCheckpoint(
        SqliteConnection connection, SqliteTransaction transaction, string scope, string sessionId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT covered_through_id, summary FROM session_context_checkpoints
            WHERE scope = $scope AND session_id = $sessionId;
            """;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0), reader.GetString(1)) : null;
    }

    private static long? ReadMessageIdAt(
        SqliteConnection connection, SqliteTransaction transaction, string scope, string sessionId, int index)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id FROM messages WHERE scope = $scope AND session_id = $sessionId ORDER BY id LIMIT 1 OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.Parameters.AddWithValue("$offset", index);
        return command.ExecuteScalar() is long id ? id : null;
    }

    private static void CopyContextCheckpoint(
        SqliteConnection connection, SqliteTransaction transaction, string scope, string sourceSessionId, string destinationSessionId)
    {
        if (ReadContextCheckpoint(connection, transaction, scope, sourceSessionId) is not { } checkpoint) return;

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*) FROM messages WHERE scope = $scope AND session_id = $sessionId AND id <= $throughId;
            """;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$sessionId", sourceSessionId);
        command.Parameters.AddWithValue("$throughId", checkpoint.ThroughId);
        var offset = Convert.ToInt32(command.ExecuteScalar()) - 1;
        if (offset >= 0 && ReadMessageIdAt(connection, transaction, scope, destinationSessionId, offset) is { } throughId)
            WriteContextCheckpoint(connection, transaction, scope, destinationSessionId, throughId, checkpoint.Summary);
    }

    private static bool WriteContextCheckpoint(
        SqliteConnection connection, SqliteTransaction transaction, string scope, string sessionId, long throughId, string summary)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO session_context_checkpoints(scope, session_id, covered_through_id, summary)
            SELECT scope, session_id, id, $summary FROM messages
            WHERE scope = $scope AND session_id = $sessionId AND id = $throughId
            ON CONFLICT(scope, session_id) DO UPDATE SET covered_through_id = excluded.covered_through_id,
                summary = excluded.summary
            WHERE excluded.covered_through_id > session_context_checkpoints.covered_through_id;
            """;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.Parameters.AddWithValue("$throughId", throughId);
        command.Parameters.AddWithValue("$summary", summary);
        return command.ExecuteNonQuery() > 0;
    }

    private static long InsertMessage(SqliteConnection connection, SqliteTransaction transaction, AgentSession session,
        SessionMessage record, string payload)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO messages(scope, session_id, payload_json, timestamp)
            VALUES($scope, $sessionId, $payload, $timestamp) RETURNING id;
            """;
        command.Parameters.AddWithValue("$scope", session.Scope);
        command.Parameters.AddWithValue("$sessionId", session.Header.Id);
        command.Parameters.AddWithValue("$payload", payload);
        command.Parameters.AddWithValue("$timestamp", record.Timestamp.ToString("O"));
        return (long)command.ExecuteScalar()!;
    }

    private static void PauseRewoundGoal(SqliteConnection connection, SqliteTransaction transaction, string scope, string sessionId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE session_goals SET status = $paused, progress = NULL, pause_reason = $reason, updated_at = $updatedAt
            WHERE scope = $scope AND session_id = $sessionId AND (status <> $paused OR progress IS NOT NULL);
            """;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.Parameters.AddWithValue("$paused", SessionGoal.Paused);
        command.Parameters.AddWithValue("$reason", "Conversation was rewound. Review the retained history before resuming the goal.");
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    private AgentSession NewSession(SessionHeader header, string scope) => new()
    {
        Header = header,
        FilePath = _database.FilePath,
        Scope = scope,
    };

    private void EnsureLegacyImported(WorkspaceInfo workspace)
    {
        var scope = SeekClawDatabase.ScopeKey(workspace);
        using var migrationGate = MigrationGates.Enter(_database.FilePath + "|" + scope);
        lock (migrationGate.Lock)
        {
            using var connection = _database.OpenConnection();
            using (var check = connection.CreateCommand())
            {
                check.CommandText = "SELECT 1 FROM migrations WHERE scope = $scope;";
                check.Parameters.AddWithValue("$scope", scope);
                if (check.ExecuteScalar() is not null) return;
            }

            using var transaction = connection.BeginTransaction(deferred: false);
            if (Directory.Exists(workspace.SessionsDir))
            {
                using var snapshot = connection.CreateCommand();
                snapshot.Transaction = transaction;
                snapshot.CommandText = "SELECT scope FROM migrations WHERE scope GLOB $pattern;";
                snapshot.Parameters.AddWithValue("$pattern", LegacyGlobalModePrefix + "*");
                var globalMode = snapshot.ExecuteScalar() is string marker
                    ? marker[LegacyGlobalModePrefix.Length..] : _configStore?.Config.Agent.Mode;
                foreach (var file in Directory.EnumerateFiles(workspace.SessionsDir, "*.jsonl"))
                    ImportLegacyFile(connection, transaction, workspace, scope, file, globalMode);
            }
            using (var mark = connection.CreateCommand())
            {
                mark.Transaction = transaction;
                mark.CommandText = """
                    INSERT OR REPLACE INTO migrations(scope, source_dir, imported_at)
                    VALUES($scope, $sourceDir, $importedAt);
                    """;
                mark.Parameters.AddWithValue("$scope", scope);
                mark.Parameters.AddWithValue("$sourceDir", Path.GetFullPath(workspace.SessionsDir));
                mark.Parameters.AddWithValue("$importedAt", DateTimeOffset.UtcNow.ToString("O"));
                mark.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    private void ImportLegacyFile(
        SqliteConnection connection,
        SqliteTransaction transaction,
        WorkspaceInfo workspace,
        string scope,
        string file,
        string? globalMode)
    {
        try
        {
            using var lines = File.ReadLines(file).GetEnumerator();
            if (!lines.MoveNext()) return;
            var header = JsonSerializer.Deserialize(lines.Current, SeekClawJsonContext.Compact.SessionHeader);
            if (header is null || string.IsNullOrWhiteSpace(header.Id)) return;
            header.Workspace = workspace.IsGlobal ? null : workspace.IsSsh ? workspace.Root : Path.GetFullPath(workspace.Root);
            header.ApprovalMode = AgentModeExtensions.ResolveApprovalMode(header.ApprovalMode, workspace.Config?.Mode, globalMode).ToModeString();
            header.UpdatedAt = File.GetLastWriteTimeUtc(file);

            var records = new List<SessionMessage>();
            while (lines.MoveNext())
            {
                if (string.IsNullOrWhiteSpace(lines.Current)) continue;
                try
                {
                    var record = JsonSerializer.Deserialize(
                        lines.Current, SeekClawJsonContext.Compact.SessionMessage);
                    if (record is not null) records.Add(record);
                }
                catch (JsonException) { }
            }
            if (string.IsNullOrWhiteSpace(header.Title))
            {
                var firstUserText = records.FirstOrDefault(record =>
                    record.Role == "user" && !string.IsNullOrWhiteSpace(record.Text))?.Text;
                if (firstUserText is not null) header.Title = TitleFrom(firstUserText);
            }

            header.HasStarted |= header.LlmRounds > 0 || header.ExecutionSteps > 0 || records.Any(record => record.Role == "user");
            if (!InsertSession(connection, transaction, scope, header, ignoreConflict: true)) return;
            foreach (var record in records)
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO messages(scope, session_id, payload_json, timestamp)
                    VALUES($scope, $sessionId, $payload, $timestamp);
                    """;
                insert.Parameters.AddWithValue("$scope", scope);
                insert.Parameters.AddWithValue("$sessionId", header.Id);
                insert.Parameters.AddWithValue("$payload",
                    JsonSerializer.Serialize(record, SeekClawJsonContext.Compact.SessionMessage));
                insert.Parameters.AddWithValue("$timestamp", record.Timestamp.ToString("O"));
                insert.ExecuteNonQuery();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private static bool InsertSession(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string scope,
        SessionHeader header,
        bool ignoreConflict = false)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            INSERT {(ignoreConflict ? "OR IGNORE" : "")} INTO sessions(
                scope, id, workspace, title, archived, reasoning_level, network_enabled,
                llm_rounds, execution_steps, input_tokens, total_input_tokens,
                cached_input_tokens, output_tokens, output_elapsed_ms, created_at, updated_at, parent_session_id, title_source, model_ref, has_started, approval_mode)
            VALUES($scope, $id, $workspace, $title, $archived, $reasoningLevel, $networkEnabled,
                   $llmRounds, $executionSteps, $inputTokens, $totalInputTokens,
                   $cachedInputTokens, $outputTokens, $outputElapsedMs, $createdAt, $updatedAt, $parentSessionId, $titleSource, $modelRef, $hasStarted, $approvalMode);
            """;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$id", header.Id);
        command.Parameters.AddWithValue("$workspace", (object?)header.Workspace ?? DBNull.Value);
        command.Parameters.AddWithValue("$parentSessionId", (object?)header.ParentSessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("$title", (object?)header.Title ?? DBNull.Value);
        command.Parameters.AddWithValue("$modelRef", (object?)header.ModelRef ?? DBNull.Value);
        command.Parameters.AddWithValue("$approvalMode", (object?)header.ApprovalMode ?? DBNull.Value);
        command.Parameters.AddWithValue("$titleSource", header.Title is not null && header.TitleSource == "pending" ? "manual" : header.TitleSource);
        command.Parameters.AddWithValue("$archived", header.Archived ? 1 : 0);
        command.Parameters.AddWithValue("$reasoningLevel", (int)header.ReasoningLevel);
        command.Parameters.AddWithValue("$hasStarted", header.HasStarted ? 1 : 0);
        command.Parameters.AddWithValue("$networkEnabled", header.NetworkEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$llmRounds", header.LlmRounds);
        command.Parameters.AddWithValue("$executionSteps", header.ExecutionSteps);
        command.Parameters.AddWithValue("$inputTokens", header.InputTokens);
        command.Parameters.AddWithValue("$totalInputTokens", header.TotalInputTokens);
        command.Parameters.AddWithValue("$cachedInputTokens", header.CachedInputTokens);
        command.Parameters.AddWithValue("$outputTokens", header.OutputTokens);
        command.Parameters.AddWithValue("$outputElapsedMs", header.OutputElapsedMs);
        command.Parameters.AddWithValue("$createdAt", header.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", header.UpdatedAt.ToString("O"));
        return command.ExecuteNonQuery() > 0;
    }

    private static SessionHeader? ReadHeader(SqliteConnection connection, string scope, string sessionId, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, title, workspace, archived, reasoning_level, network_enabled,
                   llm_rounds, execution_steps, input_tokens, total_input_tokens,
                   cached_input_tokens, output_tokens, output_elapsed_ms,
                   created_at, updated_at, parent_session_id, title_source, model_ref, has_started, approval_mode
            FROM sessions WHERE scope = $scope AND id = $sessionId;
            """;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadHeader(reader) : null;
    }

    private static SessionHeader ReadHeader(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        Title = reader.IsDBNull(1) ? null : reader.GetString(1),
        Workspace = reader.IsDBNull(2) ? null : reader.GetString(2),
        Archived = reader.GetInt64(3) != 0,
        ReasoningLevel = ((ReasoningLevel)reader.GetInt32(4)).NormalizeUserSelection(),
        NetworkEnabled = reader.GetInt64(5) != 0,
        LlmRounds = reader.GetInt64(6),
        ExecutionSteps = reader.GetInt64(7),
        InputTokens = reader.GetInt64(8),
        TotalInputTokens = reader.GetInt64(9),
        CachedInputTokens = reader.GetInt64(10),
        OutputTokens = reader.GetInt64(11),
        OutputElapsedMs = reader.GetInt64(12),
        CreatedAt = DateTimeOffset.Parse(reader.GetString(13)),
        UpdatedAt = DateTimeOffset.Parse(reader.GetString(14)),
        ParentSessionId = reader.IsDBNull(15) ? null : reader.GetString(15),
        TitleSource = reader.GetString(16),
        ModelRef = reader.IsDBNull(17) ? null : reader.GetString(17),
        HasStarted = reader.GetInt64(18) != 0,
        ApprovalMode = reader.IsDBNull(19) ? null : AgentModeExtensions.ResolveApprovalMode(reader.GetString(19), null, null).ToModeString(),
    };

    private static string TitleFrom(string text) =>
        text.Length > 42 ? text[..42] + "…" : text;

    private static void ValidateSessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)
            || sessionId.Length > 128
            || !string.Equals(Path.GetFileName(sessionId), sessionId, StringComparison.Ordinal))
            throw new ArgumentException("Invalid session id.", nameof(sessionId));
    }

    private static void DeleteLegacyFile(WorkspaceInfo workspace, string sessionId)
    {
        var file = Path.Combine(workspace.SessionsDir, sessionId + ".jsonl");
        if (File.Exists(file)) File.Delete(file);
    }

    private GateTable.GateLease GateFor(string scope, string sessionId) =>
        SessionGates.Enter(_database.FilePath + "|" + scope + "|" + sessionId);

    private sealed class GateTable
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

        public GateLease Enter(string key)
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue(key, out var entry))
                {
                    entry = new Entry();
                    _entries[key] = entry;
                }
                entry.References++;
                return new GateLease(this, key, entry);
            }
        }

        private void Exit(string key, Entry entry)
        {
            lock (_gate)
            {
                if (--entry.References > 0) return;
                if (_entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                    _entries.Remove(key);
            }
        }

        public sealed class Entry
        {
            public Lock Lock { get; } = new();
            public int References { get; set; }
        }

        public sealed class GateLease(GateTable owner, string key, Entry entry) : IDisposable
        {
            private int _disposed;
            public Lock Lock => entry.Lock;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    owner.Exit(key, entry);
            }
        }
    }

    private static SessionMessage ToRecord(ChatMessage message) => new()
    {
        Role = message.Role.ToString().ToLowerInvariant(),
        StartsTurn = message.Role == ChatRole.User && message.StartsTurn,
        Text = message.Text.Length > 0 ? message.Text : null,
        Images = message.Images?.Select(image => new SessionImage
        {
            Id = image.Id,
            Name = image.Name,
            MediaType = image.MediaType,
            Data = image.Data,
            SizeBytes = image.SizeBytes,
        }).ToList(),
        Thinking = message.Thinking,
        ThinkingSignature = message.StoredThinkingSignature,
        ModelRef = message.ModelRef,
        FinishReason = message.FinishReason,
        ErrorMessage = message.ErrorMessage,
        ContextCompacted = message.ContextCompacted,
        ViewedImages = message.ViewedImages?.Select(image => new SessionImageReference
        {
            Id = image.Id,
            Name = image.Name,
        }).ToList(),
        ToolCalls = message.ToolCalls?.Select(call => new SessionToolCall
        {
            Id = call.Id,
            Name = call.Name,
            ArgumentsJson = call.ArgumentsJson,
        }).ToList(),
        ToolBatchId = message.ToolBatchId,
        SubAgentRunId = message.SubAgentRunId,
        ToolCallId = message.ToolCallId,
        ToolName = message.ToolName,
        ToolSuccess = message.Role == ChatRole.Tool ? message.ToolSuccess : null,
        ToolDiff = message.ToolDiff,
        ToolFilePath = message.ToolFilePath,
        ToolContent = message.ToolContent, ToolStructuredContent = message.ToolStructuredContent, ToolMetadata = message.ToolMetadata,
        ToolWidgets = message.ToolWidgets,
        Timestamp = message.Timestamp ?? DateTimeOffset.UtcNow,
    };

    private static ChatMessage ToMessage(SessionMessage record)
    {
        var role = record.Role switch
        {
            "assistant" => ChatRole.Assistant,
            "tool" => ChatRole.Tool,
            _ => ChatRole.User,
        };
        return new ChatMessage
        {
            Role = role,
            StartsTurn = record.Role == "user" && record.StartsTurn,
            Text = record.Text ?? "",
            Timestamp = record.Timestamp,
            Images = record.Images?.Select(image => new ChatImageAttachment(
                image.Id, image.Name, image.MediaType, image.Data, image.SizeBytes)).ToList(),
            Thinking = record.Thinking,
            ThinkingSignature = record.ThinkingSignature,
            ModelRef = record.ModelRef,
            FinishReason = record.FinishReason,
            ErrorMessage = record.ErrorMessage,
            ContextCompacted = record.ContextCompacted,
            ViewedImages = record.ViewedImages?.Select(image => new ChatImageReference(
                image.Id, image.Name)).ToList(),
            ToolCalls = record.ToolCalls?.Select(call =>
                new ToolCallRequest(call.Id, call.Name, call.ArgumentsJson)).ToList(),
            ToolBatchId = record.ToolBatchId,
            SubAgentRunId = record.SubAgentRunId,
            ToolCallId = record.ToolCallId,
            ToolName = record.ToolName,
            ToolSuccess = record.ToolSuccess ?? true,
            ToolDiff = record.ToolDiff,
            ToolFilePath = record.ToolFilePath,
            ToolContent = record.ToolContent, ToolStructuredContent = record.ToolStructuredContent, ToolMetadata = record.ToolMetadata,
            ToolWidgets = record.ToolWidgets,
        };
    }
}

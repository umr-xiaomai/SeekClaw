using System.Collections.Concurrent;
using System.Text;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Sessions;

/// <summary>
/// Fast in-memory session store used by sub-agents. Avoids SQLite disk I/O
/// and prevents transient sub-agent runs from cluttering user session lists.
/// </summary>
public sealed class InMemorySessionStore(IConfigStore? configStore = null) : ISessionStore, ISessionHistoryReader
{
    private readonly ConcurrentDictionary<string, AgentSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private long _nextMessageId;

    SessionHistoryPage ISessionHistoryReader.ReadHistory(string sessionId, SessionHistoryCursor? cursor, int byteBudget,
        CancellationToken ct)
    {
        if (!_sessions.TryGetValue(sessionId, out var session) || session.Header.Id != sessionId)
            return new(SessionHistoryStatus.NotFound, []);
        lock (session)
        {
            if (!Owns(session)) return new(SessionHistoryStatus.NotFound, []);
            return SessionHistory.BuildPage(ReadRows(), cursor, byteBudget);
        }

        IEnumerable<SessionHistory.Row> ReadRows()
        {
            for (var i = 0; i < session.MessageIds.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var id = session.MessageIds[i];
                if (id < cursor?.MessageId) continue;
                var message = session.Messages[i];
                if (message.Text.Length == 0 || message.Role is not (ChatRole.User or ChatRole.Assistant)
                    || (message.Role == ChatRole.User && SessionHistory.IsDirective(message.Text))) continue;
                var role = message.Role == ChatRole.User ? "user" : "assistant";
                var bytes = Encoding.UTF8.GetBytes(message.Text);
                var offset = cursor is { } start && id == start.MessageId ? start.ByteOffset : 0;
                var length = Math.Min(byteBudget + 1, bytes.Length - offset);
                yield return new(id, role, length > 0 ? bytes.AsSpan(offset, length).ToArray() : [], bytes.Length);
            }
        }
    }

    public AgentSession Create(
        WorkspaceInfo workspace,
        ReasoningLevel reasoningLevel = ReasoningLevel.High,
        bool networkEnabled = true,
        string? parentSessionId = null,
        string? modelRef = null,
        string? approvalMode = null)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var header = new SessionHeader
        {
            Id = id,
            Workspace = workspace.Root,
            ParentSessionId = string.IsNullOrWhiteSpace(parentSessionId) ? null : parentSessionId,
            ModelRef = modelRef,
            ReasoningLevel = reasoningLevel.NormalizeUserSelection(),
            NetworkEnabled = networkEnabled,
            ApprovalMode = AgentModeExtensions.ResolveApprovalMode(approvalMode, workspace.Config?.Mode, configStore?.Config.Agent.Mode).ToModeString(),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        var session = new AgentSession
        {
            Header = header,
            FilePath = ":memory:",
            Scope = SeekClawDatabase.ScopeKey(workspace),
        };
        _sessions[id] = session;
        return session;
    }

    public void Append(AgentSession session, ChatMessage message, bool suggestInputTitle = true)
    {
        lock (session)
        {
            session.Messages.Add(message);
            session.MessageIds.Add(Interlocked.Increment(ref _nextMessageId));
            if (message.Role == ChatRole.User) session.Header.HasStarted = true;
            session.Header.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    public bool TrySaveContextCheckpoint(AgentSession session, int coveredMessageCount, ChatMessage coveredThrough, string summary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(summary);
        lock (session)
        {
            if (coveredMessageCount <= (session.ContextCheckpoint?.CoveredMessageCount ?? 0)
                || coveredMessageCount > session.Messages.Count
                || !ReferenceEquals(session.Messages[coveredMessageCount - 1], coveredThrough)) return false;
            session.ContextCheckpoint = new(coveredMessageCount, summary);
            return true;
        }
    }

    public SessionModelContext ReadModelContext(AgentSession session)
    {
        lock (session)
            return Owns(session) ? session.ModelContext : SessionModelContext.Empty;
    }

    public void SaveModelContext(AgentSession session, SessionModelContext state)
    {
        var snapshot = state.Snapshot();
        lock (session)
        {
            if (Owns(session)) session.ModelContext = snapshot;
        }
    }

    private bool Owns(AgentSession session) => ReferenceEquals(_sessions.GetValueOrDefault(session.Header.Id), session);

    public void ReplaceHistory(AgentSession session, IReadOnlyList<ChatMessage> messages)
    {
        lock (session)
        {
            var snapshot = messages.ToArray();
            session.Messages.Clear();
            session.Messages.AddRange(snapshot);
            session.MessageIds.Clear();
            for (var index = 0; index < snapshot.Length; index++)
                session.MessageIds.Add(Interlocked.Increment(ref _nextMessageId));
            session.ModelContext = SessionModelContext.Empty;
            session.ContextCheckpoint = null;
            session.Header.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    public AgentSession Fork(WorkspaceInfo workspace, string sourceSessionId, int keepMessageCount = 0, string? title = null)
    {
        var source = Load(workspace, sourceSessionId)
            ?? throw new KeyNotFoundException($"Session {sourceSessionId} not found.");
        lock (source)
        {
            var forked = Create(workspace, source.Header.ReasoningLevel, source.Header.NetworkEnabled,
                modelRef: source.Header.ModelRef, approvalMode: source.Header.ApprovalMode);
            forked.Header.HasStarted = source.Header.HasStarted;
            forked.Header.Title = title ?? source.Header.Title;
            forked.Header.TitleSource = "manual";
            var count = keepMessageCount > 0 ? Math.Min(keepMessageCount, source.Messages.Count) : source.Messages.Count;
            forked.Messages.AddRange(source.Messages.Take(count));
            for (var index = 0; index < count; index++)
                forked.MessageIds.Add(Interlocked.Increment(ref _nextMessageId));
            if (source.ContextCheckpoint is { } checkpoint && checkpoint.CoveredMessageCount <= count)
                forked.ContextCheckpoint = checkpoint;
            return forked;
        }
    }

    public AgentSession? Load(WorkspaceInfo workspace, string sessionId)
        => _sessions.GetValueOrDefault(sessionId) is { } session && session.Scope == SeekClawDatabase.ScopeKey(workspace)
            ? session : null;

    public AgentSession? LoadLatest(WorkspaceInfo workspace)
        => _sessions.Values.Where(s => s.Scope == SeekClawDatabase.ScopeKey(workspace)
            && s.Header.ParentSessionId is null).MaxBy(s => s.Header.UpdatedAt);

    public IReadOnlySet<string> ObservedModelRefs() => _sessions.Values.Select(session => session.Header)
        .Where(header => header.HasStarted).Select(header => header.ModelRef).OfType<string>()
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<SessionHeader> List(WorkspaceInfo workspace, bool includeArchived = false)
        => _sessions.Values
            .Where(s => s.Scope == SeekClawDatabase.ScopeKey(workspace)
                && s.Header.ParentSessionId is null && (includeArchived || !s.Header.Archived))
            .Select(s => s.Header)
            .ToList();

    public void Truncate(WorkspaceInfo workspace, string sessionId, int keepMessageCount)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return;
        lock (session)
        {
            var count = Math.Max(0, keepMessageCount);
            if (count >= session.Messages.Count) return;
            session.Messages.RemoveRange(count, session.Messages.Count - count);
            if (count < session.MessageIds.Count)
                session.MessageIds.RemoveRange(count, session.MessageIds.Count - count);
            session.ModelContext = SessionModelContext.Empty;
            if (session.ContextCheckpoint is { } checkpoint && checkpoint.CoveredMessageCount > count)
                session.ContextCheckpoint = null;
            session.Header.UpdatedAt = DateTimeOffset.UtcNow;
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
        var session = Load(workspace, sessionId)
            ?? throw new FileNotFoundException($"Session {sessionId} not found.");
        if (title is not null)
        {
            session.Header.Title = title;
            session.Header.TitleSource = "manual";
        }
        if (archived.HasValue) session.Header.Archived = archived.Value;
        if (markStarted) session.Header.HasStarted = true;
        if (networkEnabled.HasValue) session.Header.NetworkEnabled = networkEnabled.Value;
        lock (session)
        {
            if (approvalMode is not null)
                session.Header.ApprovalMode = AgentModeExtensions.ResolveApprovalMode(approvalMode, null, null).ToModeString();
            var bindingNewModel = modelRef is not null && session.Header.ModelRef is null;
            if (reasoningLevel.HasValue && (!setReasoningLevelOnlyWhenBinding || bindingNewModel))
                session.Header.ReasoningLevel = reasoningLevel.Value.NormalizeUserSelection();
            if ((modelRef is not null || clearModelRef) && (!setModelRefIfMissing || session.Header.ModelRef is null))
                session.Header.ModelRef = modelRef;
        }
        return session.Header;
    }

    public SessionHeader? TrySetGeneratedTitle(WorkspaceInfo workspace, string sessionId, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (!_sessions.TryGetValue(sessionId, out var session)) return null;
        lock (session)
        {
            if (session.Header.TitleSource is not ("pending" or "input")) return null;
            session.Header.Title = title.Trim();
            session.Header.TitleSource = "generated";
            return session.Header;
        }
    }

    public SessionHeader RecordUsage(WorkspaceInfo workspace, string sessionId, SessionUsage usage)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            return new SessionHeader { Id = sessionId };
        session.Header.LlmRounds += usage.LlmRounds;
        session.Header.ExecutionSteps += usage.ExecutionSteps;
        session.Header.InputTokens += usage.InputTokens;
        session.Header.TotalInputTokens += usage.TotalInputTokens;
        session.Header.CachedInputTokens += usage.CachedInputTokens;
        session.Header.OutputTokens += usage.OutputTokens;
        session.Header.OutputElapsedMs += usage.OutputElapsedMs;
        return session.Header;
    }

    public void Delete(WorkspaceInfo workspace, string sessionId) => _sessions.TryRemove(sessionId, out _);
    public void DeleteAll(WorkspaceInfo workspace) => _sessions.Clear();
}

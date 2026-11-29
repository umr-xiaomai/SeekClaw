using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class SessionModelContextTests
{
    private const string PrivatePrompt = "private prompt content";
    private const string PrivateArgument = "private-file.txt";
    private const string PrivateToolOutput = "private tool output";

    [Fact]
    public void Sqlite_ReloadsFoldAndAnchor_AndReusesThemAfterAppend()
    {
        using var disk = new TestDatabase();
        ISessionStore store = new SessionStore(disk.Database);
        var session = Seed(store, disk.Workspace);
        var expected = BuildContext(session);
        store.SaveModelContext(session, expected);
        Assert.Equal(1L, disk.MetadataCount());

        using (var connection = disk.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT projection_json FROM session_model_context;";
            var payload = Assert.IsType<string>(command.ExecuteScalar());
            Assert.DoesNotContain(PrivatePrompt, payload);
            Assert.DoesNotContain(PrivateArgument, payload);
            Assert.DoesNotContain(PrivateToolOutput, payload);
            SqliteConnection.ClearPool(connection);
        }

        store = new SessionStore(disk.Database.FilePath);
        var reloaded = Assert.IsType<AgentSession>(store.Load(disk.Workspace, session.Header.Id));
        store.Append(reloaded, ChatMessage.User("next prompt"));
        var saved = store.ReadModelContext(reloaded);
        Assert.Equal(expected.Anchor, saved.Anchor);
        Assert.Equal(expected.Folds.ToArray(), saved.Folds.ToArray());
        Assert.Contains(PrivateToolOutput, reloaded.Messages[2].Text);
        var replay = ContextToolResultFolding.Project(Transcript(reloaded), saved.Folds, newSavingsTarget: 0);
        Assert.Equal(Assert.Single(saved.Folds), Assert.Single(replay.AppliedFolds));
        Assert.Empty(replay.NewFolds);
        Assert.DoesNotContain(PrivateToolOutput, replay.Messages[2].Text);
        var estimate = ContextRequestBudget.Estimate(Request(replay.Messages), saved.Anchor);
        Assert.True(estimate.UsedAnchor);
        Assert.True(estimate.EstimatedInputTokens > saved.Anchor!.RealInputTokens);
    }

    [Fact]
    public void Sqlite_InvalidatesProjectionOnHistoryRewrite_AndIgnoresStaleSave()
    {
        using var disk = new TestDatabase();
        ISessionStore store = new SessionStore(disk.Database);
        var session = Seed(store, disk.Workspace);
        var expected = BuildContext(session);
        store.SaveModelContext(session, expected);
        store.Truncate(disk.Workspace, session.Header.Id, session.Messages.Count);
        Assert.Equal(expected.Anchor, store.ReadModelContext(session).Anchor);

        var fork = store.Fork(disk.Workspace, session.Header.Id);
        Assert.Equal(session.Messages.Count, fork.Messages.Count);
        Assert.Empty(session.MessageIds.Intersect(fork.MessageIds));
        AssertEmpty(store.ReadModelContext(fork));
        Assert.Equal(expected.Anchor, store.ReadModelContext(session).Anchor);

        store.Truncate(disk.Workspace, session.Header.Id, session.Messages.Count - 1);
        AssertEmpty(store.ReadModelContext(session));
        store.SaveModelContext(session, expected);
        AssertEmpty(store.ReadModelContext(session));

        var current = Assert.IsType<AgentSession>(store.Load(disk.Workspace, session.Header.Id));
        store.Append(current, ChatMessage.User("new last round"));
        store.SaveModelContext(current, BuildContext(current));
        Assert.Equal(1L, disk.MetadataCount());
        var originalIds = current.MessageIds.ToArray();
        store.ReplaceHistory(current, current.Messages);
        Assert.Empty(originalIds.Intersect(current.MessageIds));
        AssertEmpty(store.ReadModelContext(current));
        var reloaded = Assert.IsType<AgentSession>(store.Load(disk.Workspace, session.Header.Id));
        AssertEmpty(store.ReadModelContext(reloaded));
        Assert.Equal(0L, disk.MetadataCount());
    }

    [Fact]
    public void Sqlite_ReplacesFullState_AndCascadesOnlyWithinDeletedScope()
    {
        using var disk = new TestDatabase();
        ISessionStore store = new SessionStore(disk.Database);
        var first = Seed(store, disk.Workspace);
        var second = Seed(store, disk.Workspace);
        var otherWorkspace = new WorkspaceInfo { Root = Path.Combine(disk.Workspace.Root, "other"), ProjectKinds = [], IsGlobal = true };
        var other = Seed(store, otherWorkspace);
        foreach (var session in new[] { first, second, other })
            store.SaveModelContext(session, BuildContext(session));
        Assert.Equal(3L, disk.MetadataCount());

        var anchor = store.ReadModelContext(first).Anchor;
        store.SaveModelContext(first, new SessionModelContext(anchor, []));
        Assert.Equal(anchor, store.ReadModelContext(first).Anchor);
        Assert.Empty(store.ReadModelContext(first).Folds);
        store.SaveModelContext(first, SessionModelContext.Empty);
        Assert.Equal(2L, disk.MetadataCount());
        store.SaveModelContext(first, BuildContext(first));

        store.Delete(disk.Workspace, first.Header.Id);
        store.SaveModelContext(first, BuildContext(first));
        AssertEmpty(store.ReadModelContext(first));
        Assert.Equal(2L, disk.MetadataCount());
        store.DeleteAll(disk.Workspace);
        AssertEmpty(store.ReadModelContext(second));
        Assert.Single(store.ReadModelContext(other).Folds);
        Assert.Equal(1L, disk.MetadataCount());
    }

    [Fact]
    public void Sqlite_SkipsOldOrMalformedProjectionRows_AndInitializesExistingDatabase()
    {
        using var disk = new TestDatabase();
        ISessionStore store = new SessionStore(disk.Database);
        var session = Seed(store, disk.Workspace);
        store.SaveModelContext(session, new SessionModelContext(
            new ContextInputTokenAnchor(1, PrivatePrompt, 1, PrivatePrompt, 99),
            [new ContextToolResultFold(1, 1, 2, PrivateToolOutput)]));
        AssertEmpty(store.ReadModelContext(session));
        Assert.Equal(0L, disk.MetadataCount());

        store.SaveModelContext(session, BuildContext(session));
        using var connection = disk.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE session_model_context SET projection_json = 'invalid-json';";
        command.ExecuteNonQuery();
        AssertEmpty(store.ReadModelContext(session));

        command.CommandText = "DROP TABLE session_model_context; VACUUM INTO $legacyFile;";
        var legacyFile = Path.Combine(disk.Workspace.Root, "legacy.db");
        command.Parameters.AddWithValue("$legacyFile", legacyFile);
        command.ExecuteNonQuery();
        var migratedStore = new SessionStore(legacyFile);
        var migrated = Assert.IsType<AgentSession>(migratedStore.Load(disk.Workspace, session.Header.Id));
        AssertEmpty(migratedStore.ReadModelContext(migrated));
        migratedStore.SaveModelContext(migrated, BuildContext(migrated));
        Assert.Single(migratedStore.ReadModelContext(migrated).Folds);
        using var legacyConnection = new SeekClawDatabase(legacyFile).OpenConnection();
        SqliteConnection.ClearPool(legacyConnection);
    }

    [Fact]
    public void InMemory_SnapshotsAndReplacesProjection_ThenClearsOnHistoryChangesAndDelete()
    {
        ISessionStore store = new InMemorySessionStore();
        var workspace = new WorkspaceInfo { Root = Path.GetTempPath(), ProjectKinds = [], IsGlobal = true };
        var session = Seed(store, workspace);
        var expected = BuildContext(session);
        var callerOwnedList = expected.Folds.ToList();
        store.SaveModelContext(session, expected with { Folds = callerOwnedList });
        callerOwnedList.Clear();
        var loaded = Assert.IsType<AgentSession>(store.Load(workspace, session.Header.Id));
        Assert.Equal(expected.Anchor, store.ReadModelContext(loaded).Anchor);
        Assert.Equal(Assert.Single(expected.Folds), Assert.Single(store.ReadModelContext(loaded).Folds));

        store.SaveModelContext(session, new SessionModelContext(null, expected.Folds));
        Assert.Null(store.ReadModelContext(loaded).Anchor);
        Assert.Single(store.ReadModelContext(loaded).Folds);
        var fork = store.Fork(workspace, session.Header.Id);
        Assert.Empty(session.MessageIds.Intersect(fork.MessageIds));
        AssertEmpty(store.ReadModelContext(fork));

        store.Truncate(workspace, session.Header.Id, session.Messages.Count - 1);
        AssertEmpty(store.ReadModelContext(session));
        store.Append(session, ChatMessage.User("replacement final prompt"));
        store.SaveModelContext(session, BuildContext(session));
        store.ReplaceHistory(session, session.Messages);
        AssertEmpty(store.ReadModelContext(session));

        store.SaveModelContext(session, BuildContext(session));
        store.Delete(workspace, session.Header.Id);
        store.SaveModelContext(session, BuildContext(session));
        AssertEmpty(store.ReadModelContext(session));
    }

    private static AgentSession Seed(ISessionStore store, WorkspaceInfo workspace)
    {
        var session = store.Create(workspace);
        store.Append(session, ChatMessage.User(PrivatePrompt));
        store.Append(session, new ChatMessage
        {
            Role = ChatRole.Assistant,
            ToolCalls = [new("call", "read_file", "{\"path\":\"" + PrivateArgument + "\"}")],
        });
        store.Append(session, ChatMessage.ToolResult("call", "read_file", PrivateToolOutput + new string('x', 20_000), true));
        store.Append(session, ChatMessage.User("recent prompt"));
        store.Append(session, ChatMessage.User("last prompt"));
        return session;
    }

    private static ContextTranscriptMessage[] Transcript(AgentSession session) => session.Messages
        .Select((message, index) => new ContextTranscriptMessage(session.MessageIds[index], message)).ToArray();

    private static SessionModelContext BuildContext(AgentSession session)
    {
        var projection = ContextToolResultFolding.Project(Transcript(session));
        Assert.Single(projection.NewFolds);
        var anchor = ContextRequestBudget.CaptureAnchor(Request(projection.Messages), new TokenUsage(400, 10));
        return new SessionModelContext(Assert.IsType<ContextInputTokenAnchor>(anchor), projection.NewFolds);
    }

    private static LlmRequest Request(IReadOnlyList<ChatMessage> messages) => new()
    {
        Provider = new ProviderConfig { Id = "test" },
        Model = new ModelConfig { Id = "test-model" },
        Messages = messages,
    };

    private static void AssertEmpty(SessionModelContext state)
    {
        Assert.Null(state.Anchor);
        Assert.Empty(state.Folds);
    }

    private sealed class TestDatabase : IDisposable
    {
        public WorkspaceInfo Workspace { get; } = new() { Root = Path.Combine(Path.GetTempPath(), "seekclaw-projection-" + Guid.NewGuid()), ProjectKinds = [], IsGlobal = true };
        public SeekClawDatabase Database { get; }

        public TestDatabase() => Database = new SeekClawDatabase(Path.Combine(Workspace.Root, "state.db"));

        public long MetadataCount()
        {
            using var connection = Database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM session_model_context;";
            return Assert.IsType<long>(command.ExecuteScalar());
        }

        public void Dispose()
        {
            using (var connection = Database.OpenConnection()) SqliteConnection.ClearPool(connection);
            Directory.Delete(Workspace.Root, recursive: true);
        }
    }
}

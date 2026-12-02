using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.SubAgents;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class ReadSessionTests
{
    [Theory]
    [InlineData("读取会话{id}的内容", true)]
    [InlineData("读取会话`{id}`的内容", true)]
    [InlineData("Read {id}.", true)]
    [InlineData("读取会话{id}-extra的内容", false)]
    [InlineData("读取会话prefix_{id}的内容", false)]
    [InlineData("读取会话{id}.extra的内容", false)]
    [InlineData("读取会话prefix.{id}的内容", false)]
    public async Task CopiedId_WorksThroughNativeChatAcrossWorkspaces(string userInput, bool allowed)
    {
        using var test = new TestStorage();
        var target = test.Sessions.Create(test.Other);
        test.Sessions.Append(target, ChatMessage.User("saved question"));
        test.Sessions.Append(target, ChatMessage.Assistant("saved answer"));
        test.Sessions.UpdateMetadata(test.Other, target.Header.Id, archived: true);

        var client = new ScriptedReadClient(target.Header.Id);
        await using var runtime = test.CreateRuntime(client);
        var source = runtime.Sessions.Create(test.Current, networkEnabled: false);
        var input = userInput.Replace("{id}", target.Header.Id, StringComparison.Ordinal);
        var result = await runtime.Agent.RunTurnAsync(source, test.Current, input, CancellationToken.None,
            captureCrossSessionMemory: false);

        Assert.Null(result.Error);
        var first = Assert.Single(client.Results);
        Assert.Equal(allowed, first.ToolSuccess);
        if (!allowed)
        {
            Assert.Contains("not supplied", first.Text);
            Assert.DoesNotContain("saved answer", first.Text);
            return;
        }
        var entries = JsonNode.Parse(first.Text)!["messages"]!.AsArray();
        Assert.Equal("saved question", entries[0]!["text"]!.GetValue<string>());
        Assert.Equal("saved answer", entries[1]!["text"]!.GetValue<string>());

        // Reload from SQLite on the next turn. The user does not have to paste the ID again.
        var reloaded = Assert.IsType<AgentSession>(runtime.Sessions.Load(test.Current, source.Header.Id));
        var followUp = await runtime.Agent.RunTurnAsync(reloaded, test.Current, "继续阅读上一条引用", CancellationToken.None,
            captureCrossSessionMemory: false);
        Assert.Null(followUp.Error);
        Assert.Equal(2, client.Results.Count);
        Assert.True(client.Results[1].ToolSuccess);
    }

    [Fact]
    public async Task DelegatedReaderUsesCentralStoreAndInheritedAccess()
    {
        using var test = new TestStorage();
        var authorized = test.Sessions.Create(test.Other);
        test.Sessions.Append(authorized, ChatMessage.Assistant("authorized body"));
        var unauthorized = test.Sessions.Create(test.Other);
        test.Sessions.Append(unauthorized, ChatMessage.Assistant("unauthorized body"));
        var parent = test.Sessions.Create(test.Current);
        test.Sessions.Append(parent, ChatMessage.User($"Read `{authorized.Header.Id}`", null, startsTurn: true));
        var scope = new SubAgentScope(1) { CanReadSession = SessionHistory.CreateAccess(parent) };
        var client = new ScriptedReadClient(authorized.Header.Id) { ForgedId = unauthorized.Header.Id };
        await using var runtime = test.CreateRuntime(client, new InMemorySessionStore(), scope);
        var source = runtime.Sessions.Create(test.Current);

        await runtime.Agent.RunTurnAsync(source, test.Current,
            $"Please read {authorized.Header.Id} and {unauthorized.Header.Id}", CancellationToken.None,
            captureCrossSessionMemory: false);

        Assert.Collection(client.Results,
            allowed => { Assert.True(allowed.ToolSuccess); Assert.Contains("authorized body", allowed.Text); },
            denied => { Assert.False(denied.ToolSuccess); Assert.Contains("not supplied", denied.Text); });
    }

    [Fact]
    public void SqlitePagesVisibleOriginalTextWithoutMetadataOrAttachmentPayloads()
    {
        using var test = new TestStorage();
        var target = test.Sessions.Create(test.Global);
        var first = ChatMessage.User("earliest input", [new("image", "photo.png", "image/png", "PRIVATE_IMAGE_DATA", 6)]);
        test.Sessions.Append(target, first);
        test.Sessions.Append(target, new ChatMessage { Role = ChatRole.System, Text = "PRIVATE_SYSTEM" });
        test.Sessions.Append(target, ChatMessage.User(">>> [System Directive: PRIVATE_DIRECTIVE]"));
        test.Sessions.Append(target, ChatMessage.User("\n>>> [Context compaction] PRIVATE_LEGACY_SUMMARY"));
        test.Sessions.Append(target, ChatMessage.User("The automatic verification step reported errors:\nPRIVATE_VERIFY_LOG"));
        test.Sessions.Append(target, ChatMessage.ToolResult("c", "read_file", "PRIVATE_RESULT", true));
        test.Sessions.Append(target, new ChatMessage
        {
            Role = ChatRole.Assistant,
            Thinking = "PRIVATE_THINKING",
            ToolCalls = [new("c", "read_file", "PRIVATE_ARGUMENT")],
        });
        var longAnswer = string.Concat(Enumerable.Repeat("汉字🙂\0", 150));
        test.Sessions.Append(target, new ChatMessage { Role = ChatRole.Assistant, Text = longAnswer, Thinking = "PRIVATE_THINKING" });
        test.Sessions.Append(target, ChatMessage.User("last input"));
        Assert.True(test.Sessions.TrySaveContextCheckpoint(target, 1, first, "PRIVATE_CHECKPOINT"));

        var reader = (ISessionHistoryReader)test.Sessions;
        SessionHistoryCursor? cursor = null;
        var messages = new List<SessionHistoryEntry>();
        var pages = 0;
        do
        {
            Assert.InRange(++pages, 1, 40);
            var page = reader.ReadHistory(target.Header.Id, cursor, 91, CancellationToken.None);
            Assert.Equal(SessionHistoryStatus.Found, page.Status);
            Assert.InRange(page.Messages.Sum(message => System.Text.Encoding.UTF8.GetByteCount(message.Text)), 1, 91);
            messages.AddRange(page.Messages);
            cursor = page.NextCursor;
        } while (cursor.HasValue);

        Assert.Equal(new SessionHistoryEntry("user", "earliest input", false), messages[0]);
        Assert.Equal(new SessionHistoryEntry("user", "last input", false), messages[^1]);
        Assert.All(messages.Skip(2).SkipLast(1), message => Assert.True(message.Continued));
        Assert.False(messages[1].Continued);
        Assert.Equal(longAnswer, string.Concat(messages.Where(m => m.Role == "assistant").Select(m => m.Text)));
        Assert.DoesNotContain(messages, message => message.Text.Contains("PRIVATE_", StringComparison.Ordinal));
    }

    [Fact]
    public void ImportedLegacyArchiveAmbiguityAndDeletionHaveDistinctOutcomes()
    {
        using var test = new TestStorage();
        const string id = "20231117-010203-legacy";
        WriteLegacy(test.Other, id, "legacy question");
        Assert.True(Assert.Single(test.Sessions.List(test.Other, includeArchived: true)).Archived);
        var reader = (ISessionHistoryReader)test.Sessions;
        SessionHistoryPage Read() => reader.ReadHistory(id, null, 1024, CancellationToken.None);
        Assert.Equal("legacy question", Assert.Single(Read().Messages).Text);

        WriteLegacy(test.Current, id, "other scope collision");
        Assert.Single(test.Sessions.List(test.Current, includeArchived: true));
        Assert.Equal(SessionHistoryStatus.Ambiguous, Read().Status);
        test.Sessions.Delete(test.Current, id);
        Assert.Equal(SessionHistoryStatus.Found, Read().Status);
        test.Sessions.Delete(test.Other, id);
        Assert.Equal(SessionHistoryStatus.NotFound, Read().Status);
    }

    [Fact]
    public void CursorIsScopedToItsMessageAndFailsAfterHistoryIsReplaced()
    {
        using var test = new TestStorage();
        var target = test.Sessions.Create(test.Other);
        test.Sessions.Append(target, ChatMessage.User(new string('x', 256)));
        var unrelated = test.Sessions.Create(test.Current);
        test.Sessions.Append(unrelated, ChatMessage.User("unrelated"));
        var reader = (ISessionHistoryReader)test.Sessions;
        var cursor = Assert.IsType<SessionHistoryCursor>(reader.ReadHistory(target.Header.Id, null, 32, CancellationToken.None).NextCursor);
        Assert.Equal(SessionHistoryStatus.InvalidCursor,
            reader.ReadHistory(unrelated.Header.Id, cursor, 32, CancellationToken.None).Status);
        test.Sessions.ReplaceHistory(target, [ChatMessage.User("replacement")]);
        Assert.Equal(SessionHistoryStatus.InvalidCursor,
            reader.ReadHistory(target.Header.Id, cursor, 32, CancellationToken.None).Status);
    }

    private static void WriteLegacy(WorkspaceInfo workspace, string id, string text)
    {
        Directory.CreateDirectory(workspace.SessionsDir);
        File.WriteAllLines(Path.Combine(workspace.SessionsDir, id + ".jsonl"),
        [
            JsonSerializer.Serialize(new SessionHeader { Id = id, Archived = true }, SeekClawJsonContext.Compact.SessionHeader),
            JsonSerializer.Serialize(new SessionMessage { Role = "user", Text = text }, SeekClawJsonContext.Compact.SessionMessage),
        ]);
    }

    private sealed class ScriptedReadClient(string sessionId) : ILlmClientFactory, ILlmClient
    {
        private int _requests;
        public List<ChatMessage> Results { get; } = [];
        public string? ForgedId { get; init; }
        public string Kind => "openai";
        public ILlmClient GetClient(string kind) => this;

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var step = _requests++;
            if (step % 2 == 0)
            {
                Assert.Contains(request.Tools, tool => tool.Name == "read_session");
                yield return new LlmCompleted(new LlmCompletion
                {
                    FinishReason = "tool_calls",
                    ToolCalls = ForgedId is { } forged ? [Call(sessionId, step, "authorized"), Call(forged, step, "forged")] : [Call(sessionId, step, "read")],
                });
            }
            else
            {
                Results.AddRange(request.Messages.Where(message => message.Role == ChatRole.Tool
                    && message.ToolName == "read_session" && !Results.Any(previous => previous.ToolCallId == message.ToolCallId)).ToArray());
                yield return new LlmCompleted(new LlmCompletion { Text = "读取结束。", FinishReason = "stop" });
            }
        }

        private static ToolCallRequest Call(string id, int step, string label) =>
            new($"{label}-{step}", "read_session", new JsonObject { ["session_id"] = id }.ToJsonString());
    }

    private sealed class TestStorage : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "seekclaw-read-session-" + Guid.NewGuid().ToString("N"));
        public WorkspaceInfo Current { get; }
        public WorkspaceInfo Other { get; }
        public WorkspaceInfo Global { get; }
        public SeekClawDatabase Database { get; }
        public SessionStore Sessions { get; }

        public TestStorage()
        {
            Current = Workspace("current");
            Other = Workspace("other");
            Global = Workspace("global", global: true);
            Database = new SeekClawDatabase(Path.Combine(_root, "state.db"));
            Sessions = new SessionStore(Database);
        }

        private WorkspaceInfo Workspace(string name, bool global = false)
        {
            var root = Path.Combine(_root, name);
            Directory.CreateDirectory(root);
            return new() { Root = root, ProjectKinds = [], IsGlobal = global, ProjectStateDirectory = Path.Combine(root, "state") };
        }

        public SeekClawRuntime CreateRuntime(ScriptedReadClient client, ISessionStore? store = null, SubAgentScope? scope = null)
        {
            var config = new ConfigStore(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json"));
            config.Config.Providers = [new ProviderConfig
            {
                Id = "test", Kind = "openai", BaseUrl = "https://example.invalid/v1",
                Models = [new ModelConfig { Id = "model", ContextWindow = 16_000, MaxOutput = 256 }],
            }];
            config.Config.Provider = "test";
            config.Config.Model = "model";
            config.Config.Agent.Mode = "readonly";
            config.Config.Routing.DeepSeekOptimizationEnabled = false;
            return SeekClawRuntime.CreateIsolated(Current, subAgentScope: scope, configureServices: services => services
                .AddSingleton<IConfigStore>(config)
                .AddSingleton(Database)
                .AddSingleton(store ?? Sessions)
                .AddSingleton<ILlmClientFactory>(client)
                .AddSingleton<IUsageTracker>(provider => new UsageTracker(provider.GetRequiredService<IEventBus>(), Path.Combine(_root, "usage.jsonl"))));
        }

        public void Dispose()
        {
            using (var connection = Database.OpenConnection()) SqliteConnection.ClearPool(connection);
            Directory.Delete(_root, recursive: true);
        }
    }
}

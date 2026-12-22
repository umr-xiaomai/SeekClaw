using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Coordination;
using SeekClaw.Runtime.Daemon;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Goals;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class ContextCompactionTests
{
    private static string TempDir() => Path.Combine(
        Path.GetTempPath(), "seekclaw-compaction-tests", Guid.NewGuid().ToString("N"));

    // ---------------------------------------------------------------- split logic

    [Fact]
    public void SplitForCompaction_SplitsOversizedHistoryIntoOldAndRecent()
    {
        var model = new ModelConfig { Id = "m", ContextWindow = 2_000, MaxOutput = 256 };
        var messages = new List<ChatMessage>();
        for (var i = 0; i < 40; i++)
            messages.Add(ChatMessage.User($"Message {i}: " + new string('x', 80)));

        var (old, recent) = ContextPlanner.SplitForCompaction(messages, model, "x");

        Assert.True(old.Count > 0, "expected an old part to summarize");
        Assert.True(recent.Count > 0, "expected a recent tail to keep");
        Assert.Equal(messages.Count, old.Count + recent.Count);
        Assert.Equal(messages, old.Concat(recent).ToList());
        Assert.NotEqual(ChatRole.Tool, recent[0].Role);
    }

    [Fact]
    public void SplitForCompaction_NeverOpensRecentTailWithAnOrphanedToolResult()
    {
        var model = new ModelConfig { Id = "m", ContextWindow = 2_000, MaxOutput = 256 };
        var messages = new List<ChatMessage>();
        for (var i = 0; i < 25; i++)
        {
            messages.Add(ChatMessage.User($"User {i}: " + new string('x', 60)));
            messages.Add(new ChatMessage
            {
                Role = ChatRole.Assistant,
                ToolCalls = [new ToolCallRequest($"c{i}", "read_file", "{}")],
            });
            messages.Add(ChatMessage.ToolResult($"c{i}", "read_file", new string('y', 60), true));
        }

        var (old, recent) = ContextPlanner.SplitForCompaction(messages, model, "x");

        Assert.Equal(messages.Count, old.Count + recent.Count);
        Assert.Equal(messages, old.Concat(recent).ToList());
        // The tail must never open with an orphaned tool result; leading results are
        // folded back into the summarized old part where their assistant turn lives.
        Assert.NotEqual(ChatRole.Tool, recent[0].Role);
    }

    [Fact]
    public void FitToWindow_KeepsCheckpointAndRecentToolExchangeWhenAnOutputExceedsTheBudget()
    {
        var model = new ModelConfig { ContextWindow = 2_000, MaxOutput = 256 };
        const string priorSummary = ">>> [Context compaction] Keep SQLite and retain src/schema.sql.";
        const string currentRequest = "Run both read-only inspections before editing.";
        const string firstLine = "First line ";
        var originalOutput = firstLine + new string('x', 20_000) + " Last line";
        var messages = new[]
        {
            ChatMessage.User(priorSummary),
            ChatMessage.User(new string('d', 4_000)),
            ChatMessage.User(currentRequest),
            new ChatMessage
            {
                Role = ChatRole.Assistant,
                ToolCalls = [new ToolCallRequest("first", "read_file", "{}"), new ToolCallRequest("second", "read_file", "{}")],
            },
            ChatMessage.ToolResult("first", "read_file", originalOutput, true),
            ChatMessage.ToolResult("second", "read_file", "Second file", true),
        };

        var fitted = ContextPlanner.FitToWindow(messages, model, "system");

        Assert.Equal(priorSummary, fitted[0].Text);
        Assert.Contains(fitted, message => message.Text == currentRequest);
        var exchanged = fitted.TakeLast(3).ToArray();
        Assert.Equal(exchanged[0].ToolCalls!.Select(c => c.Id), exchanged.Skip(1).Select(m => m.ToolCallId));
        Assert.StartsWith(firstLine, exchanged[1].Text);
        Assert.EndsWith(" Last line", exchanged[1].Text);
        Assert.Equal("Second file", exchanged[2].Text);
        Assert.Equal(originalOutput, messages[^2].Text);
        Assert.True(fitted.Sum(ContextPlanner.EstimateTokens) <= ContextPlanner.WindowBudget(model, "system"));
    }

    // ---------------------------------------------------------------- agent turn

    [Fact]
    public async Task AgentTurn_CompactsOversizedHistory_AndKeepsRunning()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            store.Config.Providers.Clear();
            store.Config.Providers.Add(new ProviderConfig
            {
                Id = "openai",
                Kind = "openai",
                BaseUrl = "https://test.local/v1",
                Models =
                [
                    new ModelConfig
                    {
                        Id = "small",
                        ContextWindow = 32_000,
                        MaxOutput = 256,
                        Capabilities = new ModelCapabilities { ToolCalling = true },
                    },
                ],
            });
            store.Config.Provider = "openai";
            store.Config.Model = "small";
            store.Config.Routing.Fallback = ["openai/small"];

            var capture = new RecordingClientFactory();
            var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            await using var runtime = SeekClawRuntime.CreateIsolated(globalWorkspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
                services.AddSingleton<ILlmHttpFactory>(new LlmHttpFactory());
                services.AddSingleton<ILlmClientFactory>(capture);
                services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
            });

            var session = runtime.Sessions.Create(globalWorkspace);
            runtime.Sessions.Append(session, ChatMessage.User("Keep SQLite and retain the schema at src/schema.sql."));
            const string toolId = "schema-tool";
            runtime.Sessions.Append(session, new ChatMessage
            {
                Role = ChatRole.Assistant,
                ToolCalls = [new ToolCallRequest(toolId, "read_file", "{\"path\":\"src/schema.sql\"}")],
            });
            const string toolOutput = "CREATE TABLE users (id INTEGER PRIMARY KEY);";
            runtime.Sessions.Append(session, ChatMessage.ToolResult(toolId, "read_file", toolOutput, true));
            runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = "The SQLite schema is in place." });
            for (var i = 0; i < 30; i++)
            {
                runtime.Sessions.Append(session, ChatMessage.User($"Message {i}: " + new string('x', 4_000)));
                runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = $"Reply {i}" });
            }
            var before = session.Messages.ToArray();

            var result = await runtime.Agent.RunTurnAsync(session, globalWorkspace, "continue", CancellationToken.None);

            Assert.Null(result.Error);
            var summaryRequest = capture.Requests[0];
            Assert.Contains("memory compaction", summaryRequest.System);
            Assert.Empty(summaryRequest.Tools);
            Assert.Contains(summaryRequest.Messages, m => m.Text == before[0].Text);
            var toolCallIndex = summaryRequest.Messages.ToList().FindIndex(m => m.ToolCalls?.Any(c => c.Id == toolId) == true);
            Assert.True(toolCallIndex >= 0);
            Assert.Equal(toolId, summaryRequest.Messages[toolCallIndex + 1].ToolCallId);

            var effectiveHistory = capture.Requests[^1].Messages;
            Assert.StartsWith(">>> [Context compaction]", effectiveHistory[0].Text);
            Assert.DoesNotContain(effectiveHistory, m => m.ToolCallId == toolId || m.Text == before[0].Text);
            Assert.Equal("continue", effectiveHistory[^1].Text);
            Assert.Equal(before.Length + 2, session.Messages.Count);
            Assert.Equal(before.Select(m => (m.Role, m.Text, m.ToolCallId)),
                session.Messages.Take(before.Length).Select(m => (m.Role, m.Text, m.ToolCallId)));

            var disk = new SessionStore(Path.Combine(dir, "state.db"));
            var reloaded = disk.Load(globalWorkspace, session.Header.Id)!;
            Assert.Equal(session.Messages.Select(m => m.Text), reloaded.Messages.Select(m => m.Text));
            Assert.Same(reloaded.Messages[^1], Assert.Single(reloaded.Messages, message => message.ContextCompacted));
            Assert.Equal(ChatRole.Assistant, reloaded.Messages[^1].Role);
            Assert.Equal(toolOutput, Assert.Single(reloaded.Messages, m => m.ToolCallId == toolId).Text);

            var api = new DaemonAdminApi(runtime, globalWorkspace, new FileLockCoordinator());
            var saved = JsonNode.Parse(api.GetSession(new JsonObject { ["id"] = session.Header.Id }))!["messages"]!.AsArray();
            Assert.Equal(reloaded.Messages.Count, saved.Count);
            var compacted = Assert.Single(saved, item => item?["contextCompacted"] is not null);
            Assert.Same(saved[^1], compacted);
            Assert.True(compacted!["contextCompacted"]!.GetValue<bool>());

            var fullBranch = disk.Fork(globalWorkspace, session.Header.Id);
            var beforeBoundary = disk.Fork(globalWorkspace, session.Header.Id, keepMessageCount: 3);
            var requestsBeforeBranch = capture.Requests.Count;
            var branchResult = await runtime.Agent.RunTurnAsync(fullBranch, globalWorkspace, "continue from the branch", CancellationToken.None);
            Assert.Null(branchResult.Error);
            Assert.Contains(Assert.Single(capture.Requests.Skip(requestsBeforeBranch)).Messages,
                m => m.Text.StartsWith(">>> [Context compaction]"));
            Assert.Equal(toolOutput, Assert.Single(fullBranch.Messages, m => m.ToolCallId == toolId).Text);

            var branchBeforeBoundaryResult = await runtime.Agent.RunTurnAsync(beforeBoundary, globalWorkspace, "continue from the beginning", CancellationToken.None);
            Assert.Null(branchBeforeBoundaryResult.Error);
            Assert.DoesNotContain(capture.Requests[^1].Messages, m => m.Text.StartsWith(">>> [Context compaction]"));
            Assert.Contains(capture.Requests[^1].Messages, m => m.ToolCallId == toolId);

            var goals = new SessionGoalStore(new SeekClawDatabase(Path.Combine(dir, "state.db")));
            var goal = goals.Create(globalWorkspace, session.Header.Id, "Update the schema", "Run migration tests")!;
            goals.RecordProgress(globalWorkspace, session.Header.Id, goal.Id, "Used a later decision in the conversation");
            disk.Truncate(globalWorkspace, session.Header.Id, keepMessageCount: reloaded.Messages.Count);
            Assert.Equal(SessionGoal.Active, goals.Get(globalWorkspace, session.Header.Id)?.Status);
            disk.Truncate(globalWorkspace, session.Header.Id, keepMessageCount: 3);
            var paused = goals.Get(globalWorkspace, session.Header.Id)!;
            Assert.Equal(SessionGoal.Paused, paused.Status);
            Assert.Null(paused.Progress);

            // Resume from an instance loaded before the rewind. The turn lease refreshes
            // the checkpoint and the transcript before using either for the next request.
            var recovered = await runtime.Agent.RunTurnAsync(reloaded, globalWorkspace, "continue with retained messages", CancellationToken.None);
            Assert.Null(recovered.Error);
            Assert.Equal(5, reloaded.Messages.Count);
            Assert.DoesNotContain(capture.Requests[^1].Messages, m => m.Text.StartsWith(">>> [Context compaction]"));
            Assert.Contains(capture.Requests[^1].Messages, m => m.ToolCallId == toolId);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AgentTurn_AutoCompactionPublishesReducedContextUsageBeforeMainResponse()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            store.Config.Providers.Clear();
            store.Config.Providers.Add(new ProviderConfig
            {
                Id = "openai",
                Kind = "openai",
                BaseUrl = "https://test.local/v1",
                Models =
                [
                    new ModelConfig
                    {
                        Id = "small",
                        ContextWindow = 32_000,
                        MaxOutput = 256,
                        Capabilities = new ModelCapabilities { ToolCalling = true },
                    },
                ],
            });
            store.Config.Provider = "openai";
            store.Config.Model = "small";
            store.Config.Routing.Fallback = ["openai/small"];

            var mainStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseMain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var capture = new SequenceClientFactory
            {
                RespondAsync = async (request, token) =>
                {
                    if (request.Purpose == "compaction")
                        return new LlmCompletion { Text = "summary", FinishReason = "stop" };
                    mainStarted.TrySetResult();
                    await releaseMain.Task.WaitAsync(token);
                    return new LlmCompletion
                    {
                        Text = "answer",
                        FinishReason = "stop",
                        Usage = new TokenUsage(100, 10) { Reported = new(100, 10) },
                    };
                },
            };
            var workspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            await using var runtime = SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
                services.AddSingleton<ILlmClientFactory>(capture);
                services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
            });
            var session = runtime.Sessions.Create(workspace);
            for (var i = 0; i < 30; i++)
            {
                runtime.Sessions.Append(session, ChatMessage.User($"Old {i}: " + new string('x', 4_000),
                    images: null, startsTurn: true));
                runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = $"Reply {i}" });
            }
            using var subscription = runtime.Events.Subscribe();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var turn = runtime.Agent.RunTurnAsync(session, workspace, "continue", CancellationToken.None,
                captureCrossSessionMemory: false);
            try
            {
                await mainStarted.Task.WaitAsync(deadline.Token);
                ContextUsageUpdatedEvent? updated = null;
                while (updated is null)
                {
                    var evt = await subscription.Reader.ReadAsync(deadline.Token);
                    if (evt is ContextUsageUpdatedEvent usageEvent) updated = usageEvent;
                }

                var usage = updated.ContextUsage;
                Assert.True(usage.Estimated);
                Assert.Equal(32_000, usage.ContextWindow);
                Assert.Equal(256, usage.OutputReserve);
                Assert.Equal(32_000 - 256 - 1_500, usage.SafeInputBudget);
                Assert.InRange(usage.UsedTokens, 1, usage.SafeInputBudget!.Value - 1);
                Assert.NotNull(session.ContextCheckpoint);
                Assert.Equal(usage, runtime.Sessions.ReadModelContext(session).ContextUsage);
            }
            finally
            {
                releaseMain.TrySetResult();
            }

            Assert.Null((await turn).Error);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ManualCompaction_RaisesSummaryBudgetAndRetriesATruncatedBatchWithSmallerInput()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            var model = new ModelConfig
            {
                Id = "large", ContextWindow = 1_000_000, MaxOutput = 384_000,
                MaxOutputAuto = true, DetectedMaxOutput = 384_000,
            };
            var provider = new ProviderConfig { Id = "openai", Kind = "openai", BaseUrl = "https://test.local/v1", Models = [model] };
            store.Config.Providers = [provider];
            store.Config.Provider = provider.Id;
            store.Config.Model = model.Id;
            var capture = new SequenceClientFactory(
                new LlmCompletion { Text = "partial summary", FinishReason = "length" },
                new LlmCompletion { Text = "complete compact summary", FinishReason = "stop" },
                new LlmCompletion { Text = "complete compact summary", FinishReason = "stop" });
            var workspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            await using var runtime = SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
                services.AddSingleton<ILlmClientFactory>(capture);
                services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
            });
            var session = runtime.Sessions.Create(workspace);
            for (var i = 0; i < 100; i++)
            {
                runtime.Sessions.Append(session, ChatMessage.User($"Round {i}: " + new string('x', 8_000),
                    images: null, startsTurn: true));
                runtime.Sessions.Append(session, ChatMessage.Assistant("Acknowledged."));
            }

            var result = await runtime.Agent.CompactSessionAsync(session, workspace, CancellationToken.None);

            Assert.Equal("compacted", result.Status);
            Assert.True(capture.Requests.Count >= 2);
            Assert.All(capture.Requests, request =>
            {
                Assert.Equal("compaction", request.Purpose);
                Assert.Equal(16_384, request.MaxTokens);
            });
            Assert.True(capture.Requests[1].Messages.Count < capture.Requests[0].Messages.Count,
                "A truncated summary must retry with a smaller input batch.");
            Assert.NotNull(session.ContextCheckpoint);
            Assert.True(result.InputTokens < result.SafeInputBudget * 40 / 100);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentTurn_AfterCapacityShrink_CompactsWithProviderDefaultReasoning(bool manualLevelsIncludeNone)
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            var model = new ModelConfig
            {
                Id = "custom-reasoning-model",
                ContextWindow = 1_000_000,
                MaxOutput = 8_192,
                CatalogCapabilities = new()
                {
                    Protocol = "openai",
                    SupportedReasoningLevels = [ReasoningLevel.Low, ReasoningLevel.High],
                    DefaultReasoningLevel = ReasoningLevel.Low,
                },
            };
            if (manualLevelsIncludeNone)
                model.Capabilities.SupportedReasoningLevels = [ReasoningLevel.None, ReasoningLevel.Low, ReasoningLevel.High];
            var provider = new ProviderConfig
            {
                Id = "custom-gateway",
                Kind = "openai",
                BaseUrl = "https://test.local/v1",
                Models = [model],
            };
            var modelRef = $"{provider.Id}/{model.Id}";
            store.Config.Providers = [provider];
            store.Config.Provider = provider.Id;
            store.Config.Model = model.Id;
            store.Config.Routing.Fallback = [modelRef];
            store.Config.ReasoningPreferences[modelRef] = ReasoningLevel.High;

            var capture = new RecordingClientFactory();
            var workspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            await using var runtime = SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
                services.AddSingleton<ILlmClientFactory>(capture);
                services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
            });
            var session = runtime.Sessions.Create(workspace);
            var history = new string('x', 88_000);
            for (var i = 0; i < 24; i++)
            {
                runtime.Sessions.Append(session, ChatMessage.User($"History {i}: {history}", images: null, startsTurn: true));
                runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = $"Reply {i}" });
            }

            var first = await runtime.Agent.RunTurnAsync(session, workspace, "continue at 1M", CancellationToken.None,
                captureCrossSessionMemory: false, pinSessionModel: true);
            Assert.Null(first.Error);
            var original = Assert.Single(capture.Requests);
            Assert.Null(original.Purpose);
            Assert.Equal(1_000_000, original.Model.EffectiveContextWindow);
            Assert.Equal("high", OpenAiCompatibleClient.BuildBody(original)["reasoning_effort"]?.GetValue<string>());
            Assert.Null(session.ContextCheckpoint);

            var api = new DaemonAdminApi(runtime, workspace, new FileLockCoordinator());
            api.UpdateModel(new JsonObject { ["provider"] = provider.Id, ["id"] = model.Id, ["contextWindow"] = 512_000 });
            Assert.Single(capture.Requests);

            var smallSession = runtime.Sessions.Create(workspace);
            var small = await runtime.Agent.RunTurnAsync(smallSession, workspace, "new conversation", CancellationToken.None,
                captureCrossSessionMemory: false);
            Assert.Null(small.Error);
            var smallRequest = Assert.Single(capture.Requests.Skip(1));
            Assert.Null(smallRequest.Purpose);
            Assert.Equal(512_000, smallRequest.Model.EffectiveContextWindow);

            var next = await runtime.Agent.RunTurnAsync(session, workspace, "continue at 512K", CancellationToken.None,
                captureCrossSessionMemory: false, pinSessionModel: true);
            Assert.Null(next.Error);
            var compactedRequests = capture.Requests.Skip(2).ToArray();
            Assert.True(compactedRequests.Length >= 2);
            Assert.All(compactedRequests[..^1], summary =>
            {
                Assert.Equal("compaction", summary.Purpose);
                Assert.Equal(512_000, summary.Model.EffectiveContextWindow);
                Assert.Equal(ReasoningLevel.Auto, summary.ReasoningLevel);
                Assert.False(OpenAiCompatibleClient.BuildBody(summary).ContainsKey("reasoning_effort"));
            });
            var main = compactedRequests[^1];
            Assert.Null(main.Purpose);
            Assert.Equal("high", OpenAiCompatibleClient.BuildBody(main)["reasoning_effort"]?.GetValue<string>());
            Assert.StartsWith(">>> [Context compaction]", main.Messages[0].Text);
            Assert.Equal("continue at 512K", main.Messages[^1].Text);
            Assert.NotNull(session.ContextCheckpoint);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AgentTurn_CompactionReplayPreservesLiveInstructionsAndToolResultsInOrder()
    {
        var directory = Directory.CreateTempSubdirectory("seekclaw-live-compaction-order-");
        var dir = directory.FullName;
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            var model = new ModelConfig { Id = "small", ContextWindow = 64_000, MaxOutput = 512 };
            store.Config.Providers =
            [
                new ProviderConfig { Id = "openai", Kind = "openai", BaseUrl = "https://test.invalid/v1", Models = [model] },
            ];
            store.Config.Provider = "openai";
            store.Config.Model = "small";
            store.Config.Routing.Fallback = ["openai/small"];
            store.Config.Agent.EnableContextCompaction = false;

            const string currentRequest = "Audit the index without editing any files.";
            const string firstGuidance = "Use the release ledger.";
            const string secondGuidance = "Report the discrepancy without fixing it.";
            var firstOutput = "INDEX: " + new string('i', 4_000);
            const string secondOutput = "LEDGER: one discrepancy";
            var steering = new AgentSteeringQueue();
            var mainRequests = 0;
            var capture = new SequenceClientFactory
            {
                Respond = request =>
                {
                    if (request.Purpose == "compaction")
                        return new LlmCompletion { Text = "Summary of the older audit.", FinishReason = "stop" };
                    switch (++mainRequests)
                    {
                        case 1:
                            return new LlmCompletion { ToolCalls = [new ToolCallRequest("question", "ask_user", """{"question":"Which release?","options":["Amber","Blue"]}""")] };
                        case 2:
                            Assert.True(steering.TryEnqueue(ChatMessage.User(secondGuidance)));
                            return new LlmCompletion
                            {
                                ToolCalls =
                                [
                                    new ToolCallRequest("index", CompactionProbe.NameValue, """{"probe":"early"}"""),
                                    new ToolCallRequest("ledger", CompactionProbe.NameValue, """{"probe":"latest"}"""),
                                ],
                            };
                        case 3:
                            throw new LlmException("Provider input rejected", 400, retryable: false) { ErrorCode = "context_length_exceeded" };
                        default:
                            return new LlmCompletion { Text = "Audit complete.", FinishReason = "stop" };
                    }
                },
            };
            var workspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            var databasePath = Path.Combine(dir, "state.db");
            await using var runtime = SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(databasePath));
                services.AddSingleton<ILlmClientFactory>(capture);
                services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
            });
            using var registration = runtime.Tools.Register(new CompactionProbe(firstOutput, secondOutput));
            var session = runtime.Sessions.Create(workspace);
            const string recentQuestion = "What is the current audit policy?";
            const string recentAnswer = "Keep the source files unchanged.";
            runtime.Sessions.Append(session, ChatMessage.User("Older audit: " + new string('o', 24_000), images: null, startsTurn: true));
            runtime.Sessions.Append(session, ChatMessage.Assistant("Older audit complete."));
            runtime.Sessions.Append(session, ChatMessage.User(recentQuestion, images: null, startsTurn: true));
            runtime.Sessions.Append(session, ChatMessage.Assistant(recentAnswer));

            var result = await runtime.Agent.RunTurnAsync(session, workspace, currentRequest, CancellationToken.None,
                steering: steering, askUser: (_, _, _) =>
                {
                    Assert.True(steering.TryEnqueue(ChatMessage.User(firstGuidance)));
                    return Task.FromResult("Amber");
                }, captureCrossSessionMemory: false);

            Assert.Null(result.Error);
            Assert.Equal("Audit complete.", result.Text);
            Assert.Equal(5, capture.Requests.Count);
            var summary = Assert.Single(capture.Requests, request => request.Purpose == "compaction");
            Assert.Same(summary, capture.Requests[3]);
            Assert.Contains(summary.Messages, message => message.Text == "Older audit complete.");
            Assert.DoesNotContain(summary.Messages, message => message.Text == recentQuestion || message.Text == currentRequest
                || message.Text == firstGuidance || message.Text == secondGuidance || message.Role == ChatRole.Tool);

            var replay = capture.Requests[4].Messages;
            Assert.True(replay[0].IsContextSummary);
            Assert.Equal(capture.Requests[2].Messages.Skip(2).Select(Shape), replay.Skip(1).Select(Shape));
            Assert.Collection(replay.Skip(1),
                message => Assert.Equal((ChatRole.User, recentQuestion), (message.Role, message.Text)),
                message => Assert.Equal((ChatRole.Assistant, recentAnswer), (message.Role, message.Text)),
                message => Assert.Equal((ChatRole.User, currentRequest), (message.Role, message.Text)),
                message => Assert.Equal("question", Assert.Single(message.ToolCalls!).Id),
                message =>
                {
                    Assert.Equal("question", message.ToolCallId);
                    Assert.Contains("Amber", message.Text);
                },
                message => Assert.Equal(firstGuidance, message.Text),
                message => Assert.Equal(new[] { "index", "ledger" }, message.ToolCalls!.Select(call => call.Id)),
                message => Assert.Equal(("index", firstOutput), (message.ToolCallId, message.Text)),
                message => Assert.Equal(("ledger", secondOutput), (message.ToolCallId, message.Text)),
                message => Assert.Equal(secondGuidance, message.Text));

            var persisted = new SessionStore(databasePath).Load(workspace, session.Header.Id)!;
            Assert.Equal(2, persisted.ContextCheckpoint?.CoveredMessageCount);
            Assert.Equal(replay.Skip(1).Select(Shape), persisted.Messages.Skip(2).SkipLast(1).Select(Shape));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }

        static (ChatRole Role, string Text, string? ToolCallId, string Calls) Shape(ChatMessage message) =>
            (message.Role, message.Text, message.ToolCallId, string.Join(",", message.ToolCalls?.Select(call => call.Id) ?? []));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("overflow")]
    [InlineData("vision-overflow")]
    [InlineData("vision-pinned-overflow")]
    [InlineData("vision-pinned")]
    [InlineData("vision")]
    [InlineData("vision-after-rate-limit")]
    [InlineData("vision-body-limit")]
    [InlineData("input-budget")]
    public async Task AgentTurn_SteeringDuringCompactionRebuildsTheNextMainRequest(string scenario)
    {
        var directory = Directory.CreateTempSubdirectory("seekclaw-compaction-steering-");
        var dir = directory.FullName;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cancellation.Token;
        var summaryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSummary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overflow = scenario is "overflow" or "vision-overflow" or "vision-pinned-overflow";
        var pinned = scenario is "vision-pinned" or "vision-pinned-overflow";
        var image = scenario switch
        {
            "vision" or "vision-after-rate-limit" or "vision-overflow" or "vision-pinned" or "vision-pinned-overflow" =>
                new ChatImageAttachment("late", "late.png", "image/png", "AQID", 3),
            "vision-body-limit" => new ChatImageAttachment("late", "late.png", "image/png", new string('A', 16_384), 12_288),
            _ => null,
        };
        const string original = "Review the latest index.";
        const string first = "Use the release ledger.";
        var second = scenario == "input-budget" ? new string('x', 180_000) : "Report the discrepancy.";
        var mainRequests = 0;
        var capture = new SequenceClientFactory
        {
            RespondAsync = async (request, token) =>
            {
                if (request.Purpose == "compaction")
                {
                    summaryStarted.TrySetResult();
                    await releaseSummary.Task.WaitAsync(token);
                    if (scenario == "vision-after-rate-limit" && request.Provider.Id == "text")
                        throw new LlmException("Server busy.", 429) { RetryAfter = TimeSpan.FromSeconds(90) };
                    return new LlmCompletion { Text = "Earlier release work was reviewed.", FinishReason = "stop" };
                }
                if (++mainRequests == 1 && overflow)
                    throw new LlmException("Provider input rejected", 400, retryable: false) { ErrorCode = "context_length_exceeded" };
                return new LlmCompletion { Text = "Audit complete.", FinishReason = "stop" };
            },
        };
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            store.Config.Providers =
            [
                Provider("text", supportsImages: false),
                Provider("other-text", supportsImages: false),
                Provider("vision", supportsImages: true),
            ];
            if (scenario == "vision-body-limit") store.Config.Providers[2].MaxVisionRequestBytes = 8_192;
            store.Config.Provider = "text";
            store.Config.Model = "small";
            store.Config.Routing.Fallback = ["other-text/small", "vision/small"];
            store.Config.Agent.EnableContextCompaction = !overflow;
            var workspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            await using var runtime = SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
                services.AddSingleton<ILlmClientFactory>(capture);
            });
            using var subscription = runtime.Events.Subscribe();
            var session = runtime.Sessions.Create(workspace);
            if (pinned)
            {
                runtime.Sessions.UpdateMetadata(workspace, session.Header.Id, modelRef: "text/small");
                session = runtime.Sessions.Load(workspace, session.Header.Id)!;
            }
            for (var i = 0; i < 30; i++)
            {
                runtime.Sessions.Append(session, ChatMessage.User($"Old turn {i}: " + new string('x', 4_000),
                    images: null, startsTurn: true));
                runtime.Sessions.Append(session, ChatMessage.Assistant($"Old answer {i}"));
            }

            var steering = new AgentSteeringQueue();
            var pending = runtime.Agent.RunTurnAsync(session, workspace, original, ct, steering: steering,
                captureCrossSessionMemory: false, pinSessionModel: pinned);
            try
            {
                await summaryStarted.Task.WaitAsync(ct);
                Assert.True(steering.TryEnqueue(ChatMessage.User(first)));
                Assert.True(steering.TryEnqueue(ChatMessage.User(second, image is null ? null : [image])));
            }
            finally
            {
                releaseSummary.TrySetResult();
            }

            var result = await pending;
            var summaries = capture.Requests.Where(request => request.Purpose == "compaction").ToArray();
            Assert.NotEmpty(summaries);
            Assert.DoesNotContain(capture.Requests, request => request.Provider.Id == "other-text");
            Assert.All(summaries, request =>
            {
                Assert.DoesNotContain(request.Messages, message => message.Text == first || message.Text == second);
            });
            if (scenario == "vision-after-rate-limit")
            {
                Assert.Single(summaries, request => request.Provider.Id == "text");
                Assert.Contains(summaries, request => request.Provider.Id == "vision");
            }
            else Assert.All(summaries, request => Assert.Equal("text", request.Provider.Id));
            var requests = capture.Requests.Where(request => request.Purpose != "compaction").ToArray();
            if (pinned || scenario is "input-budget" or "vision-body-limit")
            {
                if (overflow) Assert.Equal("text", Assert.Single(requests).Provider.Id);
                else Assert.Empty(requests);
                Assert.Contains(scenario switch
                {
                    "input-budget" => "安全输入预算",
                    "vision-body-limit" => "请求体限制",
                    _ => "无法发送追加的图片",
                }, result.Error);
            }
            else
            {
                Assert.Null(result.Error);
                Assert.Equal(overflow ? 2 : 1, requests.Length);
                var request = requests[^1];
                Assert.Equal(overflow, request.SingleSend);
                Assert.Equal(image is null ? "text" : "vision", request.Provider.Id);
                Assert.True(request.Messages[0].IsContextSummary);
                Assert.Equal(new[] { original, first, second }, request.Messages.TakeLast(3).Select(message => message.Text));
                Assert.Single(request.Messages, message => message.Text == first);
                Assert.Single(request.Messages, message => message.Text == second);
                Assert.False(ContextRequestBudget.Estimate(request).ExceedsSafeBudget);
                if (image is not null) Assert.Equal(image, Assert.Single(request.Messages[^1].Images!));
            }

            var saved = runtime.Sessions.Load(workspace, session.Header.Id)!;
            Assert.NotNull(saved.ContextCheckpoint);
            Assert.Equal(new[] { first, second }, saved.Messages.Where(message => message.Text == first || message.Text == second)
                .Select(message => message.Text));
            var steerEvents = new List<string>();
            while (subscription.Reader.TryRead(out var evt))
                if (evt is UserSteerEvent guidance) steerEvents.Add(guidance.Instruction);
            Assert.Equal(new[] { first, second }, steerEvents);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }

        static ProviderConfig Provider(string id, bool supportsImages) => new()
        {
            Id = id,
            Kind = "openai",
            BaseUrl = "https://test.invalid/v1",
            Models = [new ModelConfig { Id = "small", ContextWindow = 32_000, MaxOutput = 256,
                Capabilities = new ModelCapabilities { ToolCalling = true, ImageInputSupported = supportsImages } }],
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AgentTurn_PersistsAcceptedSteeringAfterInterruptedCompaction(bool cancelled)
    {
        var directory = Directory.CreateTempSubdirectory("seekclaw-interrupted-compaction-");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cancellation.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new SequenceClientFactory
        {
            RespondAsync = async (request, token) =>
            {
                if (request.Purpose != "compaction")
                    return new LlmCompletion { Text = "Continued.", FinishReason = "stop" };
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                throw new LlmException("Summary rate limited", 429) { RetryAfter = TimeSpan.FromMinutes(2) };
            },
        };
        var dir = directory.FullName;
        var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
        store.Config.Providers = [new ProviderConfig
        {
            Id = "test", Kind = "openai", BaseUrl = "https://test.invalid/v1",
            Models = [new ModelConfig { Id = "small", ContextWindow = 32_000, MaxOutput = 256,
                Capabilities = new ModelCapabilities { ImageInputSupported = true } }],
        }];
        store.Config.Provider = "test";
        store.Config.Model = "small";
        store.Config.Agent.EnableContextCompaction = true;
        var workspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
        try
        {
            await using var runtime = SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
                services.AddSingleton<ILlmClientFactory>(capture);
            });
            using var subscription = runtime.Events.Subscribe();
            var session = runtime.Sessions.Create(workspace);
            for (var i = 0; i < 30; i++)
            {
                runtime.Sessions.Append(session, ChatMessage.User($"Old turn {i}: " + new string('x', 4_000),
                    images: null, startsTurn: true));
                runtime.Sessions.Append(session, ChatMessage.Assistant($"Old answer {i}"));
            }
            var steering = new AgentSteeringQueue();
            var pending = runtime.Agent.RunTurnAsync(session, workspace, "Inspect the index.", ct, steering: steering,
                captureCrossSessionMemory: false);
            await started.Task.WaitAsync(ct);
            var image = new ChatImageAttachment("interrupted", "interrupted.png", "image/png", "AQID", 3);
            const string guidance = "Read the notes in the screenshot.";
            Assert.True(steering.TryEnqueue(ChatMessage.User(guidance, [image])));
            if (cancelled) await cancellation.CancelAsync();
            else release.TrySetResult();

            var result = await pending;
            Assert.Equal(cancelled, result.Cancelled);
            if (!cancelled) Assert.Contains("Summary rate limited", result.Error);
            Assert.False(steering.TryEnqueue(ChatMessage.User("too late")));
            var saved = runtime.Sessions.Load(workspace, session.Header.Id)!;
            var message = Assert.Single(saved.Messages, message => message.Text == guidance);
            Assert.Equal(image, Assert.Single(message.Images!));
            var published = new List<UserSteerEvent>();
            while (subscription.Reader.TryRead(out var evt))
                if (evt is UserSteerEvent steer) published.Add(steer);
            Assert.Equal(guidance, Assert.Single(published).Instruction);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AgentTurn_RejectsOversizedCurrentToolResultWithoutSummarizingIt()
    {
        var directory = Directory.CreateTempSubdirectory("seekclaw-live-compaction-");
        var dir = directory.FullName;
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            var model = new ModelConfig { Id = "small", ContextWindow = 32_000, MaxOutput = 512 };
            store.Config.Providers =
            [
                new ProviderConfig { Id = "openai", Kind = "openai", BaseUrl = "https://test.local/v1", Models = [model] },
            ];
            store.Config.Provider = "openai";
            store.Config.Model = "small";
            store.Config.Routing.Fallback = ["openai/small"];

            const string userRequest = "Use the attached diagram to audit the index. Keep every file unchanged.";
            const string guidance = "Use the audit ledger as the source of truth.";
            const string oldFinding = "Early probe: the index is online.";
            var earlyOutput = oldFinding + "\n" + new string('x', 140_000) + "\nEnd of early probe.";
            var image = new ChatImageAttachment("diagram", "diagram.png", "image/png", "AQID", 3);
            var steering = new AgentSteeringQueue();
            var capture = new SequenceClientFactory(
                new LlmCompletion { ToolCalls = [new ToolCallRequest("approval", "ask_user", """{"question":"Which release?","options":["Amber","Blue"]}""")] },
                new LlmCompletion { ToolCalls = [new ToolCallRequest("early", CompactionProbe.NameValue, """{"probe":"early"}""")] },
                new LlmCompletion { Text = "This response must never be requested." });
            var workspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            var databasePath = Path.Combine(dir, "state.db");
            await using var runtime = SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(databasePath));
                services.AddSingleton<ILlmClientFactory>(capture);
                services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
            });
            using var registration = runtime.Tools.Register(new CompactionProbe(earlyOutput, "Unexpected tool output"));
            var session = runtime.Sessions.Create(workspace);

            var result = await runtime.Agent.RunTurnAsync(session, workspace, userRequest, CancellationToken.None,
                images: [image], steering: steering, askUser: (_, _, _) =>
                {
                    Assert.True(steering.TryEnqueue(ChatMessage.User(guidance)));
                    return Task.FromResult("Amber");
                });

            Assert.Contains("请缩短输入", result.Error);
            Assert.Equal(2, capture.Requests.Count);
            Assert.DoesNotContain(capture.Requests, request => request.Purpose == "compaction");
            var history = capture.Requests[^1].Messages;
            Assert.Equal(image, Assert.Single(Assert.Single(history, message => message.Text == userRequest).Images!));
            var answerCall = Array.FindIndex(history.ToArray(), message => message.ToolCalls?.Any(call => call.Id == "approval") == true);
            Assert.True(answerCall >= 0);
            Assert.Equal("approval", history[answerCall + 1].ToolCallId);
            Assert.Contains("Amber", history[answerCall + 1].Text);
            Assert.Contains(history, message => message.Text == guidance);

            var persisted = new SessionStore(databasePath).Load(workspace, session.Header.Id)!;
            Assert.Null(persisted.ContextCheckpoint);
            Assert.Equal(earlyOutput, Assert.Single(persisted.Messages, message => message.ToolCallId == "early").Text);
            Assert.Equal("early", Assert.Single(persisted.Messages[^2].ToolCalls!).Id);
            Assert.Equal("early", persisted.Messages[^1].ToolCallId);
            Assert.DoesNotContain(persisted.Messages, message => message.ContextCompacted);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AgentTurn_FailedSummaryRejectsOversizedHistoryWithoutSilentlyDroppingMessages()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            store.Config.Providers.Clear();
            store.Config.Providers.Add(new ProviderConfig
            {
                Id = "openai",
                Kind = "openai",
                BaseUrl = "https://test.local/v1",
                Models =
                [
                    new ModelConfig
                    {
                        Id = "small",
                        ContextWindow = 32_000,
                        MaxOutput = 256,
                        Capabilities = new ModelCapabilities { ToolCalling = true },
                    },
                ],
            });
            store.Config.Provider = "openai";
            store.Config.Model = "small";
            store.Config.Routing.Fallback = ["openai/small"];

            var capture = new FailingCompactionClientFactory();
            var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            await using var runtime = SeekClawRuntime.CreateIsolated(globalWorkspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
                services.AddSingleton<ILlmHttpFactory>(new LlmHttpFactory());
                services.AddSingleton<ILlmClientFactory>(capture);
                services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
            });

            var session = runtime.Sessions.Create(globalWorkspace);
            for (var i = 0; i < 30; i++)
            {
                runtime.Sessions.Append(session, ChatMessage.User($"Message {i}: " + new string('x', 4_000)));
                runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = $"Reply {i}" });
            }

            var result = await runtime.Agent.RunTurnAsync(session, globalWorkspace, "continue", CancellationToken.None);

            Assert.Contains("请缩短输入", result.Error);
            Assert.All(capture.Requests, request => Assert.Equal("compaction", request.Purpose));
            Assert.NotEmpty(capture.Requests);
            Assert.Equal(61, session.Messages.Count);
            Assert.Equal("continue", session.Messages[^1].Text);
            Assert.Null(session.ContextCheckpoint);
            Assert.DoesNotContain(session.Messages, message => message.ContextCompacted);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AgentTurn_TruncatedOutput_AutoContinuesWithoutUserPrompt()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            store.Config.Providers.Clear();
            store.Config.Providers.Add(new ProviderConfig
            {
                Id = "deepseek",
                Kind = "openai",
                BaseUrl = "https://api.deepseek.com",
                Models =
                [
                    new ModelConfig
                    {
                        Id = "reasoner",
                        ContextWindow = 32_000,
                        MaxOutput = 256,
                        Capabilities = new ModelCapabilities { ToolCalling = true },
                    },
                ],
            });
            store.Config.Provider = "deepseek";
            store.Config.Model = "reasoner";
            store.Config.Routing.Fallback = ["deepseek/reasoner"];

            var capture = new SequenceClientFactory(
                new LlmCompletion { Text = "", Thinking = "long thinking that exceeded max output", FinishReason = "length" },
                new LlmCompletion { Text = "finished answer", FinishReason = "stop" });
            var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            await using var runtime = SeekClawRuntime.CreateIsolated(globalWorkspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
                services.AddSingleton<ILlmHttpFactory>(new LlmHttpFactory());
                services.AddSingleton<ILlmClientFactory>(capture);
                services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
            });

            var session = runtime.Sessions.Create(globalWorkspace);
            var result = await runtime.Agent.RunTurnAsync(session, globalWorkspace, "build the game", CancellationToken.None);

            // The truncated "thinking-only" completion must not end the turn; the agent
            // continues automatically and finishes once the model produces real output.
            Assert.Null(result.Error);
            Assert.Equal("finished answer", result.Text);
            Assert.Equal(2, capture.Requests.Count);
            Assert.Contains(session.Messages, message =>
                message.Role == ChatRole.User && message.Text.Contains("[output truncated]"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AgentTurn_TruncatedTextOutput_AutoContinuesAndAccumulatesFinalText()
    {
        var dir = Path.Combine(Path.GetTempPath(), "seekclaw_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            store.Config.Providers.Clear();
            store.Config.Providers.Add(new ProviderConfig
            {
                Id = "deepseek",
                Kind = "openai",
                BaseUrl = "https://api.deepseek.com",
                Models =
                [
                    new ModelConfig
                    {
                        Id = "coder",
                        ContextWindow = 64_000,
                        MaxOutput = 4000,
                        Capabilities = new ModelCapabilities { ToolCalling = true },
                    },
                ],
            });
            store.Config.Provider = "deepseek";
            store.Config.Model = "coder";
            store.Config.Routing.Fallback = ["deepseek/coder"];

            var capture = new SequenceClientFactory(
                new LlmCompletion { Text = "public class Calculator {\n", FinishReason = "length" },
                new LlmCompletion { Text = "    public int Add(int a, int b) => a + b;\n}", FinishReason = "stop" });
            var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            await using var runtime = SeekClawRuntime.CreateIsolated(globalWorkspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
                services.AddSingleton<ILlmHttpFactory>(new LlmHttpFactory());
                services.AddSingleton<ILlmClientFactory>(capture);
                services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
            });

            var session = runtime.Sessions.Create(globalWorkspace);
            var result = await runtime.Agent.RunTurnAsync(session, globalWorkspace, "write calculator", CancellationToken.None);

            Assert.Null(result.Error);
            Assert.Equal("public class Calculator {\n    public int Add(int a, int b) => a + b;\n}", result.Text);
            Assert.Equal(2, capture.Requests.Count);
            Assert.Contains(session.Messages, message =>
                message.Role == ChatRole.User && message.Text.Contains("[output truncated]"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AgentTurn_AutoExtendsSteps_CompletesMultiStepTaskWithoutStopping()
    {
        var dir = Path.Combine(Path.GetTempPath(), "seekclaw_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            store.Config.Providers.Clear();
            store.Config.Providers.Add(new ProviderConfig
            {
                Id = "deepseek",
                Kind = "openai",
                BaseUrl = "https://api.deepseek.com",
                Models =
                [
                    new ModelConfig
                    {
                        Id = "coder",
                        ContextWindow = 64_000,
                        MaxOutput = 4000,
                        Capabilities = new ModelCapabilities { ToolCalling = true },
                    },
                ],
            });
            store.Config.Provider = "deepseek";
            store.Config.Model = "coder";
            store.Config.Routing.Fallback = ["deepseek/coder"];
            store.Config.Agent.MaxSteps = 2;
            store.Config.Agent.MaxRepairAttempts = 0;
            store.Config.Agent.AutoExtendSteps = true;
            store.Config.Agent.MaxTotalSteps = 10;

            var capture = new SequenceClientFactory(
                new LlmCompletion { ToolCalls = [new ToolCallRequest("c1", "list_files", "{}")] },
                new LlmCompletion { ToolCalls = [new ToolCallRequest("c2", "list_files", "{}")] },
                new LlmCompletion { ToolCalls = [new ToolCallRequest("c3", "list_files", "{}")] },
                new LlmCompletion { Text = "All files reviewed and done.", FinishReason = "stop" });

            var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            await using var runtime = SeekClawRuntime.CreateIsolated(globalWorkspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
                services.AddSingleton<ILlmHttpFactory>(new LlmHttpFactory());
                services.AddSingleton<ILlmClientFactory>(capture);
                services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
            });

            var session = runtime.Sessions.Create(globalWorkspace);
            var result = await runtime.Agent.RunTurnAsync(session, globalWorkspace, "review files", CancellationToken.None);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal("All files reviewed and done.", result.Text);
            Assert.Equal(4, capture.Requests.Count);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AgentTurn_HitsMaxTotalSteps_GracefullyWrapsUpWithSummary()
    {
        var dir = Path.Combine(Path.GetTempPath(), "seekclaw_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
            store.Config.Providers.Clear();
            store.Config.Providers.Add(new ProviderConfig
            {
                Id = "deepseek",
                Kind = "openai",
                BaseUrl = "https://api.deepseek.com",
                Models =
                [
                    new ModelConfig
                    {
                        Id = "coder",
                        ContextWindow = 64_000,
                        MaxOutput = 4000,
                        Capabilities = new ModelCapabilities { ToolCalling = true },
                    },
                ],
            });
            store.Config.Provider = "deepseek";
            store.Config.Model = "coder";
            store.Config.Routing.Fallback = ["deepseek/coder"];
            store.Config.Agent.MaxSteps = 2;
            store.Config.Agent.MaxRepairAttempts = 0;
            store.Config.Agent.AutoExtendSteps = false;

            var capture = new SequenceClientFactory(
                new LlmCompletion { ToolCalls = [new ToolCallRequest("c1", "list_files", "{}")] },
                new LlmCompletion { ToolCalls = [new ToolCallRequest("c2", "list_files", "{}")] },
                new LlmCompletion { Text = "Completed 2 steps summary.", FinishReason = "stop" });

            var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            await using var runtime = SeekClawRuntime.CreateIsolated(globalWorkspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(store);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
                services.AddSingleton<ILlmHttpFactory>(new LlmHttpFactory());
                services.AddSingleton<ILlmClientFactory>(capture);
                services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
            });

            var session = runtime.Sessions.Create(globalWorkspace);
            var result = await runtime.Agent.RunTurnAsync(session, globalWorkspace, "review files", CancellationToken.None);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal("Completed 2 steps summary.", result.Text);
            Assert.Equal(3, capture.Requests.Count);
            Assert.Empty(capture.Requests[^1].Tools);
            Assert.Equal(ChatRole.Assistant, session.Messages[^1].Role);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    // ---------------------------------------------------------------- helpers

    private sealed class CompactionProbe(string earlyOutput, string latestOutput) : ITool
    {
        public const string NameValue = "compaction_probe";
        public string Name => NameValue;
        public string Description => "Read the audit probe.";
        public JsonObject ParameterSchema => new() { ["type"] = "object" };
        public bool Mutating => false;
        public bool RequiresWorkspace => false;
        public string StatusLabel => "Reading the audit probe";

        public Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok(arguments["probe"]?.GetValue<string>() == "early" ? earlyOutput : latestOutput));
    }

    private sealed class SequenceClientFactory(params LlmCompletion[] completions) : ILlmClientFactory
    {
        public List<LlmRequest> Requests { get; } = [];
        public Func<LlmRequest, LlmCompletion?>? Respond { get; init; }
        public Func<LlmRequest, CancellationToken, Task<LlmCompletion>>? RespondAsync { get; init; }
        private readonly Queue<LlmCompletion> _completions = new(completions);

        public ILlmClient GetClient(string kind) => new SequenceClient(this);

        private sealed class SequenceClient(SequenceClientFactory owner) : ILlmClient
        {
            public string Kind => "openai";

            public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
                LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
            {
                owner.Requests.Add(request);
                await Task.Yield();
                var next = owner.RespondAsync is { } respondAsync
                    ? await respondAsync(request, ct)
                    : owner.Respond?.Invoke(request) ?? (owner._completions.Count > 0
                        ? owner._completions.Dequeue()
                        : new LlmCompletion { Text = "done", FinishReason = "stop" });
                yield return new LlmCompleted(next);
            }
        }
    }

    private sealed class RecordingClientFactory : ILlmClientFactory
    {
        public List<LlmRequest> Requests { get; } = [];

        public ILlmClient GetClient(string kind) => new RecordingClient(this);

        private sealed class RecordingClient(RecordingClientFactory owner) : ILlmClient
        {
            public string Kind => "openai";

            public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
                LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
            {
                owner.Requests.Add(request);
                await Task.Yield();
                yield return new LlmCompleted(new LlmCompletion { Text = "summary-or-answer" });
            }
        }
    }

    private sealed class FailingCompactionClientFactory : ILlmClientFactory
    {
        public List<LlmRequest> Requests { get; } = [];

        public ILlmClient GetClient(string kind) => new FailingClient(this);

        private sealed class FailingClient(FailingCompactionClientFactory owner) : ILlmClient
        {
            public string Kind => "openai";

            public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
                LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
            {
                owner.Requests.Add(request);
                await Task.Yield();
                if (request.Purpose == "compaction")
                    throw new LlmException("simulated compaction failure", retryable: false);
                yield return new LlmCompleted(new LlmCompletion { Text = "done" });
            }
        }
    }
}

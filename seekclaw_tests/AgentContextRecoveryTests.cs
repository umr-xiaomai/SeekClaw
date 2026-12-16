using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Goals;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class AgentContextRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("seekclaw-context-recovery-");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { _root.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("overflow-on-replay")]
    [InlineData("overflow-after-replay")]
    [InlineData("transport-on-replay")]
    public async Task OverflowAfterTool_ResendsActualRouteOnceWithoutRepeatingSideEffects(string outcome)
    {
        var config = Config();
        config.Config.Agent.EnableContextCompaction = false;
        config.Config.Routing.Retry.MaxAttempts = 3;
        config.Config.Providers[1].Models[0].MaxOutput = 2_048;
        config.Config.Routing.Retry.BaseDelaySeconds = 0;
        var completedRequests = 0;
        var factory = new ScriptedClientFactory(request =>
        {
            if (request.Model.Id == "preferred") throw new LlmException("Preferred route refused connection", 503);
            return ++completedRequests switch
            {
                1 => [new LlmCompleted(new LlmCompletion
                {
                    ToolCalls = [new ToolCallRequest("accepted-call", CounterTool.ToolName, "{}")],
                    Usage = new TokenUsage(817, 4) { TotalInputTokens = 3_817 },
                })],
                2 => [new LlmThinkingDelta("temporary thinking"), new LlmTextDelta("temporary answer"),
                    new LlmToolCallStarted("uncommitted-call", CounterTool.ToolName)],
                3 when outcome is "overflow-on-replay" or "transport-on-replay" => [],
                3 => [new LlmCompleted(new LlmCompletion
                {
                    Text = "Recovered response.", FinishReason = outcome == "overflow-after-replay" ? "length" : "stop",
                    Usage = new TokenUsage(2_101, 25) { TotalInputTokens = 7_101 },
                })],
                _ => [],
            };
        }, afterEvents: _ => completedRequests switch
        {
            2 or 4 => Overflow(),
            3 when outcome == "overflow-on-replay" => Overflow(),
            3 when outcome == "transport-on-replay" => new LlmException("Retry transport failed", 503),
            _ => null,
        });
        await using var runtime = CreateRuntime(config, factory);
        var counter = new CounterTool();
        using var registration = runtime.Tools.Register(counter);
        using var subscription = runtime.Events.Subscribe();
        var session = runtime.Sessions.Create(runtime.Workspace);
        var oldOutput = SeedOldToolExchange(runtime, session, 40_000);

        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Inspect the current index.", CancellationToken.None);

        Assert.Equal(1, counter.Executions);
        Assert.Equal(outcome == "complete", result.Error is null);
        if (outcome == "complete") Assert.Equal("Recovered response.", result.Text);
        var actual = factory.Requests.Where(request => request.Model.Id == "actual").ToArray();
        Assert.Equal(outcome == "overflow-after-replay" ? 4 : 3, actual.Length);
        var replay = Assert.Single(actual, request => request.SingleSend);
        Assert.Equal("fallback", replay.Provider.Id);
        Assert.All(actual, request => Assert.Equal(2_048, request.MaxTokens));
        Assert.Contains("fallback/actual", replay.System);
        Assert.Equal("counter output 1", Assert.Single(replay.Messages, message => message.ToolCallId == "accepted-call").Text);
        Assert.Contains(replay.Messages, message => message.ToolCalls?.Any(call => call.Id == "accepted-call") == true);
        Assert.Equal(oldOutput, Assert.Single(actual[1].Messages, message => message.ToolCallId == "old-call").Text);
        Assert.NotEqual(oldOutput, Assert.Single(replay.Messages, message => message.ToolCallId == "old-call").Text);
        Assert.DoesNotContain(factory.Requests, request => request.Purpose == "compaction");

        var events = new List<RuntimeEvent>();
        while (subscription.Reader.TryRead(out var item)) events.Add(item);
        var reset = Assert.Single(events.OfType<AssistantStreamResetEvent>(), item => item.ContextCompactionRetry);
        Assert.Equal("fallback/actual", reset.ModelRef);
        Assert.Equal("temporary answer".Length, reset.TextLength);
        Assert.Equal("temporary thinking".Length, reset.ThinkingLength);
        Assert.DoesNotContain(session.Messages, message => message.Text == "temporary answer"
            || message.ToolCalls?.Any(call => call.Id == "uncommitted-call") == true);
        Assert.Equal(oldOutput, Assert.Single(session.Messages, message => message.ToolCallId == "old-call").Text);
        var context = runtime.Sessions.ReadModelContext(session);
        Assert.Single(context.Folds);
        Assert.Equal(outcome is "complete" or "overflow-after-replay" ? 7_101 : 3_817, context.Anchor!.RealInputTokens);
    }

    [Fact]
    public async Task OverflowBeforeAnyDeltas_PublishesRecoveryResetAndSkipsUselessReplay()
    {
        var config = Config();
        config.Config.Provider = "fallback";
        config.Config.Model = "actual";
        var factory = new ScriptedClientFactory(_ => [], _ => Overflow());
        await using var runtime = CreateRuntime(config, factory);
        using var subscription = runtime.Events.Subscribe();
        var session = runtime.Sessions.Create(runtime.Workspace);

        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Current question", CancellationToken.None);

        Assert.Contains("请缩短输入", result.Error);
        Assert.Single(factory.Requests);
        var events = new List<RuntimeEvent>();
        while (subscription.Reader.TryRead(out var item)) events.Add(item);
        var reset = Assert.Single(events.OfType<AssistantStreamResetEvent>());
        Assert.True(reset.ContextCompactionRetry);
        Assert.Equal(0, reset.TextLength);
        Assert.Equal(0, reset.ThinkingLength);
        Assert.Single(session.Messages);
        Assert.Null(runtime.Sessions.ReadModelContext(session).Anchor);
    }

    [Theory]
    [InlineData("temporary", 2)]
    [InlineData("minute-quota", 2)]
    [InlineData("quota", 1)]
    [InlineData("failover", 2)]
    [InlineData("replay", 2)]
    [InlineData("compaction", 1)]
    [InlineData("compaction-failover", 2)]
    public async Task TerminalRateLimit_PersistsLocalizedErrorAndUsesOnlyProviderRetryBudget(string scenario, int expectedCalls)
    {
        var config = Config();
        var compacting = scenario is "compaction" or "compaction-failover";
        var failover = scenario is "failover" or "compaction-failover";
        config.Config.Agent.EnableContextCompaction = compacting;
        config.Config.Routing.FailoverEnabled = failover;
        config.Config.Routing.Retry.MaxAttempts = 2;
        config.Config.Providers[0].Models[0].ContextWindow = 32_000;
        var quota = scenario == "quota";
        var retryAfter = failover || compacting || scenario == "replay"
            ? TimeSpan.FromSeconds(90) : TimeSpan.FromMilliseconds(20);
        var body = scenario switch
        {
            "quota" => """{"error":{"code":"insufficient_quota","message":"Check billing."}}""",
            "minute-quota" => "Per-minute quota exceeded.",
            _ => """{"error":{"code":"rate_limit_exceeded","message":"Server busy."}}""",
        };
        var error = LlmApiErrors.FromBody("first", 429, body, retryAfter);
        var factory = new ScriptedClientFactory(_ => [], request =>
        {
            if (request.Provider.Id == "fallback") return new LlmException("Fallback unavailable.", 503, retryable: false);
            return scenario == "replay" && !request.SingleSend ? Overflow() : error;
        });
        await using var runtime = CreateRuntime(config, factory);
        using var subscription = runtime.Events.Subscribe();
        var workspace = runtime.Workspace;
        var session = runtime.Sessions.Create(workspace);
        if (scenario == "replay")
            SeedOldToolExchange(runtime, session, 40_000);
        else if (compacting)
        {
            for (var i = 0; i < 30; i++)
            {
                runtime.Sessions.Append(session, ChatMessage.User($"Old request {i}: " + new string('x', 4_000),
                    images: null, startsTurn: true));
                runtime.Sessions.Append(session, ChatMessage.Assistant($"Old answer {i}"));
            }
        }
        runtime.Goals.Create(workspace, session.Header.Id, "Review sources", "Save verified progress");

        var result = await runtime.Agent.RunTurnAsync(session, workspace, "Inspect the current index.", CancellationToken.None);

        Assert.Equal(retryAfter, error.RetryAfter);
        var retryTime = error.RetryAt!.Value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        Assert.False(result.Paused);
        Assert.Null(result.StopReason);
        Assert.Contains(quota ? "额度已耗尽" : "暂时限流", result.Error);
        Assert.Contains(retryTime, result.Error);
        Assert.Contains(quota ? "Check billing." : scenario == "minute-quota" ? body : "Server busy.", result.Error);
        Assert.Equal(expectedCalls, factory.Requests.Count);
        if (scenario == "replay") Assert.True(factory.Requests[^1].SingleSend);
        if (compacting)
        {
            var first = Assert.Single(factory.Requests, request => request.Provider.Id == "first");
            Assert.Equal("compaction", first.Purpose);
        }
        if (failover) Assert.Contains("Fallback unavailable.", result.Error);
        var saved = runtime.Sessions.Load(workspace, session.Header.Id)!;
        Assert.Equal(result.Error, saved.Messages[^1].ErrorMessage);
        var goal = runtime.Goals.Get(workspace, session.Header.Id)!;
        Assert.Equal(SessionGoal.Paused, goal.Status);
        Assert.Contains(retryTime, goal.PauseReason);
        var events = new List<RuntimeEvent>();
        while (subscription.Reader.TryRead(out var evt)) events.Add(evt);
        Assert.Equal(scenario is "temporary" or "minute-quota" ? 1 : 0, events.OfType<ProviderRetryEvent>().Count());
        Assert.Equal(result.Error, Assert.Single(events.OfType<ErrorEvent>()).Detail);
        Assert.Equal(result.Error, Assert.Single(events.OfType<TurnCompletedEvent>()).Error);
    }

    [Fact]
    public void GatewayRateLimit_KeepsRetryAfterWithoutTreatingMinuteQuotaAsExhausted()
    {
        var payload = JsonNode.Parse("""{"error":{"code":"rate_limit_exceeded","message":"Per-minute quota exceeded."}}""");
        var retryAfter = TimeSpan.FromSeconds(12);
        var error = LlmApiErrors.FromResponsePayload(new ProviderConfig { BaseUrl = "https://test.invalid/v1" },
            "Stream error", payload, 200, retryable: true, new LlmRetryTiming(retryAfter, null));

        Assert.Equal(retryAfter, error.RetryAfter);
        Assert.NotNull(error.RetryAt);
        Assert.True(error.Retryable);
        Assert.False(LlmApiErrors.IsQuotaExhaustion(error));
        Assert.Contains("暂时限流", LlmApiErrors.UserMessage(error));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentImageCountsTowardFixedBudgetAndAnOversizedRequestKeepsTheTranscript(bool attachImage)
    {
        var config = Config();
        config.Config.Providers[0].Models[0].ContextWindow = 32_000;
        var factory = new ScriptedClientFactory(_ => [new LlmCompleted(new LlmCompletion { Text = "Done", FinishReason = "stop" })]);
        await using var runtime = CreateRuntime(config, factory);
        var probe = runtime.Sessions.Create(runtime.Workspace);
        Assert.Null((await runtime.Agent.RunTurnAsync(probe, runtime.Workspace, "Probe", CancellationToken.None)).Error);
        var probeRequest = Assert.Single(factory.Requests);
        var estimate = ContextRequestBudget.Estimate(probeRequest with { Messages = [ChatMessage.User("")] });
        var available = estimate.SafeInputBudget - estimate.EstimatedInputTokens;
        // The text alone leaves about 600 tokens. The attachment must push it over budget.
        var text = new string('x', checked((int)(available - 600) * 4));
        var attachment = new ChatImageAttachment("fixture", "fixture.png", "image/png", "AQID", 3);
        var session = runtime.Sessions.Create(runtime.Workspace);

        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, text, CancellationToken.None,
            images: attachImage ? [attachment] : null);

        if (attachImage)
        {
            Assert.Contains("请缩短输入", result.Error);
            Assert.Single(factory.Requests);
            var current = Assert.Single(session.Messages);
            Assert.Equal(text, current.Text);
            Assert.Equal(attachment, Assert.Single(current.Images!));
            var saved = runtime.Sessions.Load(runtime.Workspace, session.Header.Id)!;
            Assert.Equal(text, Assert.Single(saved.Messages).Text);
            Assert.Equal(attachment, Assert.Single(saved.Messages[0].Images!));
            Assert.Null(saved.ContextCheckpoint);
        }
        else
        {
            Assert.Null(result.Error);
            var request = Assert.Single(factory.Requests.Skip(1));
            var sent = ContextRequestBudget.Estimate(request);
            Assert.InRange(sent.EstimatedInputTokens, sent.TriggerLine, sent.SafeInputBudget);
            Assert.Equal(text, Assert.Single(request.Messages).Text);
        }
        Assert.DoesNotContain(factory.Requests, request => request.Purpose == "compaction");
    }

    [Fact]
    public async Task ManualCompaction_UsesTurnLeaseAndStoresFoldsWithoutStartingAChat()
    {
        var config = Config();
        config.Config.Agent.EnableContextCompaction = false;
        config.Config.Providers[0].Models[0].ContextWindow = 32_000;
        var factory = new ScriptedClientFactory(_ => throw new InvalidOperationException("Unexpected completion"));
        await using var runtime = CreateRuntime(config, factory);
        var session = runtime.Sessions.Create(runtime.Workspace);
        var original = SeedOldToolExchange(runtime, session, 140_000, includeOldText: false);
        runtime.Sessions.Append(session, ChatMessage.User("Second protected round"));
        runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = "Second protected reply" });
        var key = session.FilePath + "|" + session.Scope + "|" + session.Header.Id;
        using (await runtime.Turns.AcquireAsync(key, CancellationToken.None))
        {
            var busy = await runtime.Agent.CompactSessionAsync(session, runtime.Workspace, CancellationToken.None);
            Assert.Equal("busy", busy.Status);
        }

        var compacted = await runtime.Agent.CompactSessionAsync(session, runtime.Workspace, CancellationToken.None);

        Assert.Equal("compacted", compacted.Status);
        Assert.True(compacted.InputTokens * 100 <= compacted.SafeInputBudget * 65);
        Assert.Empty(factory.Requests);
        Assert.Single(runtime.Sessions.ReadModelContext(session).Folds);
        Assert.Equal(original, Assert.Single(session.Messages, message => message.ToolCallId == "old-call").Text);
        Assert.Equal("noop", (await runtime.Agent.CompactSessionAsync(session, runtime.Workspace, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task ManualCompaction_FoldsAndSummarizesShortOldRoundsBelowTargetOnlyOnce()
    {
        var config = Config();
        config.Config.Agent.EnableContextCompaction = false;
        var factory = new ScriptedClientFactory(_ => [new LlmCompleted(new LlmCompletion { Text = "Old work completed." })]);
        await using var runtime = CreateRuntime(config, factory);
        var session = runtime.Sessions.Create(runtime.Workspace);
        var first = ChatMessage.User("First old round " + new string('a', 440), null, startsTurn: true);
        var second = ChatMessage.User("Second old round " + new string('b', 440), null, startsTurn: true);
        var recent = ChatMessage.User("Recent round", null, startsTurn: true);
        var latest = ChatMessage.User("Latest round", null, startsTurn: true);
        var firstResult = ChatMessage.ToolResult("first-call", "read_file", new string('x', 9_000), true);
        var secondResult = ChatMessage.ToolResult("second-call", "read_file", new string('y', 9_000), true);
        ChatMessage[] transcript =
        [
            first,
            new ChatMessage { Role = ChatRole.Assistant, ToolCalls = [new ToolCallRequest("first-call", "read_file", "{}")] },
            firstResult, ChatMessage.Assistant("First complete."),
            second,
            new ChatMessage { Role = ChatRole.Assistant, ToolCalls = [new ToolCallRequest("second-call", "read_file", "{}")] },
            secondResult, ChatMessage.Assistant("Second complete."),
            recent, ChatMessage.Assistant("Recent response."), latest, ChatMessage.Assistant("Latest response."),
        ];

        // The same entry point reports occupancy without any old history yet.
        foreach (var message in transcript.Take(8)) runtime.Sessions.Append(session, message);
        var before = await runtime.Agent.CompactSessionAsync(session, runtime.Workspace, default);
        Assert.Equal("noop", before.Status);
        Assert.Empty(factory.Requests);
        foreach (var message in transcript.Skip(8)) runtime.Sessions.Append(session, message);

        var compacted = await runtime.Agent.CompactSessionAsync(session, runtime.Workspace, default);

        Assert.Equal("compacted", compacted.Status);
        Assert.True(before.InputTokens * 100 < before.SafeInputBudget * 60);
        Assert.True(compacted.InputTokens < before.InputTokens);
        var summary = Assert.Single(factory.Requests);
        Assert.Equal("compaction", summary.Purpose);
        Assert.Contains(summary.Messages, message => message.Text == first.Text);
        Assert.Contains(summary.Messages, message => message.Text == second.Text);
        Assert.DoesNotContain(summary.Messages, message => message.Text == recent.Text || message.Text == latest.Text);
        foreach (var callId in new[] { "first-call", "second-call" })
        {
            Assert.Contains(summary.Messages, message => message.ToolCalls?.Any(call => call.Id == callId) == true);
            var result = Assert.Single(summary.Messages, message => message.ToolCallId == callId);
            Assert.True(ContextToolResultFolding.IsFoldedPlaceholder(result));
        }
        var saved = Assert.IsType<AgentSession>(runtime.Sessions.Load(runtime.Workspace, session.Header.Id));
        Assert.Equal(transcript.Select(message => message.Text), saved.Messages.Select(message => message.Text));
        Assert.Equal(8, Assert.IsType<SessionContextCheckpoint>(saved.ContextCheckpoint).CoveredMessageCount);
        Assert.Equal(transcript.Skip(8).Select(message => message.Text),
            Agent.BuildContextCompactionSource(saved, includeImages: false).Messages.Skip(1).Select(message => message.Text));

        var repeated = await runtime.Agent.CompactSessionAsync(session, runtime.Workspace, default);
        Assert.Equal("noop", repeated.Status);
        Assert.Single(factory.Requests);
    }

    [Fact]
    public async Task ManualCompaction_WithOnlyProtectedRoundsDoesNotCallModel()
    {
        var factory = new ScriptedClientFactory(_ => throw new InvalidOperationException("Unexpected completion"));
        await using var runtime = CreateRuntime(Config(), factory);
        var session = runtime.Sessions.Create(runtime.Workspace);
        SeedOldToolExchange(runtime, session, 340_000);

        var result = await runtime.Agent.CompactSessionAsync(session, runtime.Workspace, default);

        Assert.Equal("noop", result.Status);
        Assert.Equal("当前会话没有可压缩的历史。", result.Detail);
        Assert.True(result.InputTokens * 100 > result.SafeInputBudget * 65);
        Assert.True(result.InputTokens <= result.SafeInputBudget);
        Assert.Empty(factory.Requests);
        Assert.Null(session.ContextCheckpoint);
        Assert.Empty(runtime.Sessions.ReadModelContext(session).Folds);
    }

    private static LlmException Overflow() => new("Request exceeds the model context window", 400, retryable: false)
    {
        ErrorCode = "context_length_exceeded",
    };

    private ConfigStore Config()
    {
        var config = new ConfigStore(Path.Combine(_root.FullName, "config.json"), Path.Combine(_root.FullName, "state.json"));
        config.Config.Providers = [Model("first", "preferred"), Model("fallback", "actual")];
        config.Config.Provider = "first";
        config.Config.Model = "preferred";
        config.Config.Routing.Fallback = ["fallback/actual"];
        config.Config.Agent.Mode = "auto";
        config.Config.Agent.EnableCrossSessionMemory = false;
        config.Config.Agent.AutoVerify = false;
        return config;
    }

    private static ProviderConfig Model(string provider, string id) => new()
    {
        Id = provider, Kind = "openai", BaseUrl = $"https://{provider}.invalid/v1",
        Models = [new ModelConfig { Id = id, ContextWindow = 128_000, MaxOutput = 1_024 }],
    };

    private SeekClawRuntime CreateRuntime(IConfigStore config, ILlmClientFactory factory)
    {
        return SeekClawRuntime.CreateIsolated(new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] },
            configureServices: services =>
            {
                services.AddSingleton(config);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(_root.FullName, "recovery.db")));
                services.AddSingleton(factory);
            });
    }

    private static string SeedOldToolExchange(SeekClawRuntime runtime, AgentSession session, int outputLength, bool includeOldText = true)
    {
        var original = new string('a', outputLength);
        runtime.Sessions.Append(session, ChatMessage.User(includeOldText ? "Earlier inspection" : ""));
        runtime.Sessions.Append(session, new ChatMessage
        {
            Role = ChatRole.Assistant,
            ToolCalls = [new ToolCallRequest("old-call", CounterTool.ToolName, "{}")],
        });
        runtime.Sessions.Append(session, ChatMessage.ToolResult("old-call", CounterTool.ToolName, original, true));
        runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = includeOldText ? "Earlier report" : "" });
        runtime.Sessions.Append(session, ChatMessage.User("Recent protected question"));
        runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = "Recent protected answer" });
        return original;
    }

    private sealed class CounterTool : ITool
    {
        public const string ToolName = "context_recovery_counter";
        public int Executions { get; private set; }
        public string Name => ToolName;
        public string Description => "Test-only counter.";
        public JsonObject ParameterSchema => ToolSchema.Object();
        public bool Mutating => false;
        public string StatusLabel => "Counting";
        public Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok($"counter output {++Executions}"));
    }

    private sealed class ScriptedClientFactory(Func<LlmRequest, IReadOnlyList<LlmStreamEvent>> build,
        Func<LlmRequest, LlmException?>? afterEvents = null) : ILlmClientFactory, ILlmClient
    {
        public List<LlmRequest> Requests { get; } = [];
        public string Kind => "openai";
        public ILlmClient GetClient(string kind) => this;
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            Requests.Add(request);
            foreach (var item in build(request)) yield return item;
            if (afterEvents?.Invoke(request) is { } error) throw error;
        }
    }
}

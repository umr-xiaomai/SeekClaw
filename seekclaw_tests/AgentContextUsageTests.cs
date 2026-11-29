using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Daemon;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class AgentContextUsageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("seekclaw-context-usage-");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { _root.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task LatestMainSampleUsesReportedTotalsAndSurvivesReload_AuxiliaryUsageDoesNotReplaceIt()
    {
        var calls = 0;
        await using var runtime = CreateRuntime(request => new LlmCompletion
        {
            Text = "Answer",
            FinishReason = "stop",
            Usage = request.Purpose is not null ? new TokenUsage(20, 4) : ++calls == 1
                ? new TokenUsage(300, 125) { TotalInputTokens = 1200, Reported = new(1200, 125, 900, 0, 35) }
                : new TokenUsage(800, 10) { Reported = new(800, 10) },
        });
        using var subscription = runtime.Events.Subscribe();
        var session = runtime.Sessions.Create(runtime.Workspace);
        Assert.Null(runtime.Sessions.ReadModelContext(session).ContextUsage);

        Assert.Null((await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "First request", default)).Error);
        var first = Snapshot(runtime, session);
        Assert.Equal(("first/preferred", 65_536, 1325L, false), (first.ModelRef, first.ContextWindow, first.UsedTokens, first.Estimated));
        var firstEvent = Assert.Single(DrainUsage(subscription.Reader), entry => entry.ContextUsage is not null);
        Assert.Equal(first, firstEvent.ContextUsage);
        Assert.NotNull(firstEvent.RequestUsage);
        Assert.Equal((1200L, 125L, 900L, 0L, 35L), (firstEvent.RequestUsage.TotalInputTokens, firstEvent.RequestUsage.OutputTokens,
            firstEvent.RequestUsage.CachedInputTokens, firstEvent.RequestUsage.CacheCreationInputTokens, firstEvent.RequestUsage.ReasoningTokens));
        Assert.True(firstEvent.RequestUsage.ElapsedMs >= 0);

        Assert.Null((await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Second request", default)).Error);
        var latest = Snapshot(runtime, session);
        Assert.Equal(810, latest.UsedTokens);
        var secondEvent = Assert.Single(DrainUsage(subscription.Reader), entry => entry.ContextUsage is not null);
        Assert.Equal(latest, secondEvent.ContextUsage);
        Assert.NotNull(secondEvent.RequestUsage);
        Assert.Null(secondEvent.RequestUsage.CachedInputTokens);
        Assert.Null(secondEvent.RequestUsage.ReasoningTokens);

        await foreach (var _ in runtime.Providers.StreamAsync(model => new LlmRequest
        {
            Model = model.Model, Provider = model.Provider, Messages = [ChatMessage.User("Auxiliary request")], Purpose = "compaction",
        }, runtime.Workspace.Config, default)) { }
        var auxiliary = Assert.Single(DrainUsage(subscription.Reader));
        Assert.Null(auxiliary.ContextUsage);
        Assert.Null(auxiliary.RequestUsage);
        Assert.Equal(latest, Snapshot(runtime, session));
    }

    [Fact]
    public async Task OverflowRetrySnapshotUsesFallbackWindowAndFoldedProjection_WithEmptyUsage()
    {
        var requests = new List<LlmRequest>();
        await using var runtime = CreateRuntime(request =>
        {
            requests.Add(request);
            if (request.Model.Id == "preferred") throw new LlmException("Preferred unavailable", 503);
            if (!request.SingleSend)
                throw new LlmException("Request exceeds the context window", 400) { ErrorCode = "context_length_exceeded" };
            return new LlmCompletion { Text = "Recovered", FinishReason = "stop" };
        });
        using var subscription = runtime.Events.Subscribe();
        var session = runtime.Sessions.Create(runtime.Workspace);
        var original = SeedOldToolExchange(runtime, session);

        Assert.Null((await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "New question", default)).Error);

        var sent = Assert.Single(requests, request => request.SingleSend);
        var failed = Assert.Single(requests, request => request.Model.Id == "actual" && !request.SingleSend);
        Assert.Equal(original, Assert.Single(failed.Messages, message => message.ToolCallId == "old-call").Text);
        var folded = Assert.Single(sent.Messages, message => message.ToolCallId == "old-call");
        Assert.True(folded.Text.Length < original.Length);
        Assert.Equal(original, Assert.Single(session.Messages, message => message.ToolCallId == "old-call").Text);
        var snapshot = Snapshot(runtime, session);
        Assert.Equal("fallback/actual", snapshot.ModelRef);
        Assert.Equal("first/preferred", snapshot.BoundModelRef);
        Assert.Equal(128_000, snapshot.ContextWindow);
        Assert.True(snapshot.Estimated);
        Assert.Equal(ContextRequestBudget.Estimate(sent).EstimatedInputTokens, snapshot.UsedTokens);
        Assert.NotNull(snapshot.ToolContext);
        Assert.Equal(sent.Tools.Count, snapshot.ToolContext.ToolCount);
        Assert.Equal(1, snapshot.ToolContext.CallCount);
        Assert.Equal(sent.Tools.Sum(ContextRequestBudget.EstimateToolDefinition) + ContextRequestBudget.EstimateToolResult(folded)
            + 8 + ContextRequestBudget.TextTokens("old-call") + ContextRequestBudget.TextTokens("read_file")
            + ContextRequestBudget.TextTokens("{}"), snapshot.ToolContext.Tokens);
        var usage = Assert.Single(DrainUsage(subscription.Reader), entry => entry.ContextUsage is not null);
        Assert.Equal(snapshot, usage.ContextUsage);
        Assert.NotNull(usage.RequestUsage);
        Assert.Null(usage.RequestUsage.TotalInputTokens);
        Assert.Null(usage.RequestUsage.OutputTokens);
    }

    [Fact]
    public async Task ManualCompactionPersistsProjectedEstimateInsteadOfLastReportedOccupancy()
    {
        await using var runtime = CreateRuntime(_ => new LlmCompletion { Text = "Unexpected model answer" });
        var session = runtime.Sessions.Create(runtime.Workspace);
        SeedOldToolExchange(runtime, session, 200_000);
        runtime.Sessions.Append(session, ChatMessage.User("Latest question", null, startsTurn: true));
        runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = "Latest answer" });
        runtime.Sessions.SaveModelContext(session, SessionModelContext.Empty with
        {
            ContextUsage = new("first/preferred", 65_536, 50_000, false),
        });

        var result = await runtime.Agent.CompactSessionAsync(session, runtime.Workspace, default);

        Assert.Equal("compacted", result.Status);
        var estimate = Assert.IsType<ContextUsage>(result.ContextUsage);
        Assert.True(estimate.Estimated);
        Assert.Equal(result.InputTokens, estimate.UsedTokens);
        Assert.Equal(estimate, Snapshot(runtime, session));
        Assert.Single(runtime.Sessions.ReadModelContext(session).Folds);
    }

    [Fact]
    public void ProviderCountersPreserveZeroAndOmission_AndWindowEstimateUsesPartialReportedUsage()
    {
        var openai = OpenAiCompatibleClient.ParseCompletion(JsonNode.Parse("""
            {"choices":[{"message":{"content":"answer"},"finish_reason":"stop"}],"usage":{"prompt_tokens":0,"completion_tokens_details":{"reasoning_tokens":0}}}
            """), "test").Usage;
        Assert.Equal(new ReportedTokenUsage(TotalInputTokens: 0, ReasoningTokens: 0), openai.Reported);
        var anthropic = AnthropicClient.ParseCompletion(JsonNode.Parse("""
            {"content":[],"usage":{"input_tokens":15,"output_tokens":0,"cache_read_input_tokens":4,"cache_creation_input_tokens":6}}
            """), "test").Usage;
        Assert.Equal(new ReportedTokenUsage(25, 0, 4, 6), anthropic.Reported);

        var provider = Model("first", "preferred", 65_536);
        var request = new LlmRequest { Provider = provider, Model = provider.Models[0], Messages = [ChatMessage.User("Hello")] };
        var estimate = ContextRequestBudget.Estimate(request);
        var outputOnly = ContextRequestBudget.CaptureUsage("first/preferred", request, estimate, new(OutputTokens: 8));
        Assert.True(outputOnly.Estimated);
        Assert.Equal(estimate.EstimatedInputTokens + 8, outputOnly.UsedTokens);
        var inputOnly = ContextRequestBudget.CaptureUsage("first/preferred", request, estimate, openai.Reported);
        Assert.True(inputOnly.Estimated);
        Assert.Equal(0, inputOnly.UsedTokens);
        var both = ContextRequestBudget.CaptureUsage("first/preferred", request, estimate, anthropic.Reported);
        Assert.False(both.Estimated);
        Assert.Equal(25, both.UsedTokens);
    }

    [Fact]
    public async Task DaemonUsageSessionGetAndCompactShareTheContextUsageContract()
    {
        await using var runtime = CreateRuntime(_ => new LlmCompletion
        {
            Text = "Answer", FinishReason = "stop",
            Usage = new TokenUsage(700, 25) { Reported = new(700, 25, CachedInputTokens: 0, ReasoningTokens: 11) },
        });
        var workspace = runtime.Workspace;
        var session = runtime.Sessions.Create(workspace);
        runtime.Sessions.UpdateMetadata(workspace, session.Header.Id, title: "Usage contract");
        await using var daemon = new DaemonServer(runtime, null,
            new WorkspaceManager().CreateGlobal(Path.Combine(_root.FullName, "global")), isolateTurns: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var pipeName = $"seekclaw-usage-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var listening = server.WaitForConnectionAsync(ct);
        await client.ConnectAsync(ct);
        await listening;
        var serving = daemon.HandleConnectionAsync(server, ct);
        using var reader = new StreamReader(client, leaveOpen: true);
        await using var writer = new StreamWriter(client, leaveOpen: true) { AutoFlush = true };

        async Task Send(int id, string method, JsonObject parameters)
        {
            parameters["workspace"] = workspace.Root;
            var request = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters };
            await writer.WriteLineAsync(request.ToJsonString().AsMemory(), ct);
        }

        async Task<JsonObject> ReadEvent(int id, string name)
        {
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                var item = JsonNode.Parse(line)!.AsObject();
                if (item["id"]?.GetValue<int>() != id) continue;
                var eventName = item["event"]?.GetValue<string>();
                Assert.NotEqual("error", eventName);
                if (eventName == name) return item;
                Assert.NotEqual("done", eventName);
            }
            throw new EndOfStreamException();
        }

        static JsonObject Payload(JsonObject envelope) => JsonNode.Parse(envelope["data"]!.GetValue<string>())!.AsObject();
        JsonObject SessionParams() => new() { ["id"] = session.Header.Id };
        try
        {
            await Send(1, "session.get", SessionParams());
            var old = Payload(await ReadEvent(1, "result"));
            Assert.True(old.ContainsKey("contextUsage"));
            Assert.Null(old["contextUsage"]);

            await Send(2, "chat", new JsonObject { ["sessionId"] = session.Header.Id, ["message"] = "Hello" });
            var details = (await ReadEvent(2, "usage"))["details"]!.AsObject();
            var snapshot = details["contextUsage"]!.AsObject();
            var request = details["requestUsage"]!.AsObject();
            Assert.Equal("first/preferred", snapshot["modelRef"]!.GetValue<string>());
            Assert.Equal("first/preferred", snapshot["boundModelRef"]!.GetValue<string>());
            Assert.Equal(65_536, snapshot["contextWindow"]!.GetValue<int>());
            Assert.Equal(725, snapshot["usedTokens"]!.GetValue<long>());
            Assert.False(snapshot["estimated"]!.GetValue<bool>());
            Assert.Equal(700, request["totalInputTokens"]!.GetValue<long>());
            Assert.Equal(0, request["cachedInputTokens"]!.GetValue<long>());
            Assert.Equal(11, request["reasoningTokens"]!.GetValue<long>());
            Assert.False(request.ContainsKey("cacheCreationInputTokens"));
            await ReadEvent(2, "done");

            runtime.Sessions.UpdateMetadata(workspace, session.Header.Id, modelRef: "fallback/actual");
            await Send(3, "session.get", SessionParams());
            var reloaded = Payload(await ReadEvent(3, "result"));
            Assert.Equal("fallback/actual", reloaded["modelRef"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(snapshot, reloaded["contextUsage"]));

            await Send(4, "session.compact", SessionParams());
            var compact = Payload(await ReadEvent(4, "result"));
            var projection = compact["contextUsage"]!;
            Assert.True(projection["estimated"]!.GetValue<bool>());
            Assert.Equal("fallback/actual", projection["boundModelRef"]!.GetValue<string>());
            Assert.Equal(compact["inputTokens"]!.GetValue<long>(), projection["usedTokens"]!.GetValue<long>());
            await Send(5, "session.get", SessionParams());
            Assert.True(JsonNode.DeepEquals(projection, Payload(await ReadEvent(5, "result"))["contextUsage"]));
        }
        finally
        {
            await timeout.CancelAsync();
            try { await serving; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    private static List<UsageRecordedEvent> DrainUsage(System.Threading.Channels.ChannelReader<RuntimeEvent> reader)
    {
        var usage = new List<UsageRecordedEvent>();
        while (reader.TryRead(out var item))
            if (item is UsageRecordedEvent entry) usage.Add(entry);
        return usage;
    }

    private static ContextUsage Snapshot(SeekClawRuntime runtime, AgentSession session) => Assert.IsType<ContextUsage>(
        runtime.Sessions.ReadModelContext(runtime.Sessions.Load(runtime.Workspace, session.Header.Id)!).ContextUsage);

    private static string SeedOldToolExchange(SeekClawRuntime runtime, AgentSession session, int outputLength = 40_000)
    {
        var original = new string('a', outputLength);
        runtime.Sessions.Append(session, ChatMessage.User("Earlier inspection", null, startsTurn: true));
        runtime.Sessions.Append(session, new ChatMessage
        {
            Role = ChatRole.Assistant,
            ToolCalls = [new ToolCallRequest("old-call", "read_file", "{}")],
        });
        runtime.Sessions.Append(session, ChatMessage.ToolResult("old-call", "read_file", original, true));
        runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = "Earlier report" });
        runtime.Sessions.Append(session, ChatMessage.User("Recent question", null, startsTurn: true));
        runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = "Recent answer" });
        return original;
    }

    private SeekClawRuntime CreateRuntime(Func<LlmRequest, LlmCompletion> completion)
    {
        var config = new ConfigStore(Path.Combine(_root.FullName, "config.json"), Path.Combine(_root.FullName, "state.json"));
        config.Config.Providers = [Model("first", "preferred", 65_536), Model("fallback", "actual", 128_000)];
        config.Config.Provider = "first";
        config.Config.Model = "preferred";
        config.Config.Routing.Fallback = ["fallback/actual"];
        config.Config.Routing.Retry.MaxAttempts = 1;
        config.Config.Agent.Mode = "auto";
        config.Config.Agent.EnableContextCompaction = false;
        config.Config.Agent.EnableCrossSessionMemory = false;
        config.Config.Agent.AutoVerify = false;
        return SeekClawRuntime.CreateIsolated(new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] },
            configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(config);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(_root.FullName, "session.db")));
                services.AddSingleton<ILlmClientFactory>(new LlmClientFactory([new TestClient(completion)]));
                services.AddSingleton<IUsageTracker>(sp => new UsageTracker(sp.GetRequiredService<IEventBus>(), Path.Combine(_root.FullName, "usage.jsonl")));
            });
    }

    private static ProviderConfig Model(string provider, string id, int window) => new()
    {
        Id = provider, Kind = "openai", BaseUrl = $"https://{provider}.invalid/v1",
        Models = [new ModelConfig { Id = id, ContextWindow = window, MaxOutput = 1_024 }],
    };

    private sealed class TestClient(Func<LlmRequest, LlmCompletion> build) : ILlmClient
    {
        public string Kind => "openai";

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new LlmCompleted(build(request));
        }
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class NativeContextRequestTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("seekclaw-context-wire-");

    [Fact]
    public async Task ReopenAndSwitchModel_ProjectsImagesOnActualRouteAndPersistsRealHistoryCounts()
    {
        await using var server = new Loopback();
        var settings = Config(server);
        var image = Image("first", "AQID");
        string id;
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] };
        await using (var runtime = Runtime(settings, workspace))
        {
            var session = runtime.Sessions.Create(workspace);
            id = session.Header.Id;
            Assert.Null((await runtime.Agent.RunTurnAsync(session, workspace, "Initial marker", server.Token, images: [image])).Error);
        }
        await using (var runtime = Runtime(settings, workspace))
        {
            var session = Assert.IsType<AgentSession>(runtime.Sessions.Load(workspace, id));
            Assert.Null((await runtime.Agent.RunTurnAsync(session, workspace, "Follow-up marker", server.Token)).Error);
            var second = server.Requests.ToArray()[1];
            Assert.False(second["stream"]!.GetValue<bool>());
            Assert.Equal([Url(image)], ImageUrls(second));
            Assert.Contains("Initial marker", second.ToJsonString());
            Assert.Contains("offline answer", second.ToJsonString());
            var usage = runtime.Sessions.ReadModelContext(session).ContextUsage!;
            Assert.Equal(3, usage.History!.OriginalMessages);
            Assert.Equal(1, usage.History.Images);
            Assert.Empty(usage.History.ImageOmissions);
            Assert.Equal(112, usage.UsedTokens);

            settings.Config.Model = "text";
            Assert.Null((await runtime.Agent.RunTurnAsync(session, workspace, "Text-only marker", server.Token)).Error);
            var third = server.Requests.ToArray()[2];
            Assert.True(third["stream"]!.GetValue<bool>());
            Assert.Empty(ImageUrls(third));
            Assert.Contains("first.png", third.ToJsonString());
            var textUsage = runtime.Sessions.ReadModelContext(session).ContextUsage!;
            Assert.Equal("local/text", textUsage.ModelRef);
            Assert.Equal(0, textUsage.History!.Images);
            Assert.Equal(new ContextImageOmission("model", 1), Assert.Single(textUsage.History.ImageOmissions));
            Assert.Equal(textUsage, runtime.Sessions.ReadModelContext(runtime.Sessions.Load(workspace, id)!).ContextUsage);
        }
        Assert.Equal(3, server.Requests.Count);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task CurrentImage_RespectsPinnedModelAndProjectsForEachFallback(bool pinned, bool visionUnavailable)
    {
        await using var server = new Loopback((request, index) =>
            visionUnavailable && request["model"]!.GetValue<string>() == "vision"
                ? (503, "application/json", """{"error":{"message":"vision temporarily unavailable"}}""")
                : Loopback.DefaultReply(request, index));
        var settings = Config(server);
        settings.Config.Model = "text";
        settings.Config.Routing.FailoverEnabled = true;
        settings.Config.Routing.Fallback = ["local/vision"];
        settings.Config.Routing.Retry.MaxAttempts = 1;
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] };
        await using var runtime = Runtime(settings, workspace);
        var session = runtime.Sessions.Create(workspace, modelRef: pinned ? "local/text" : null);
        using var subscription = runtime.Events.Subscribe();
        var current = Image("current", "AQID");

        var result = await runtime.Agent.RunTurnAsync(session, workspace, "Inspect this image", server.Token,
            images: [current], pinSessionModel: pinned);

        Assert.Null(result.Error);
        var requests = server.Requests.ToArray();
        Assert.Equal(pinned ? ["text"] : visionUnavailable ? ["vision", "text"] : new[] { "vision" },
            requests.Select(request => request["model"]!.GetValue<string>()));
        if (!pinned) Assert.Equal([Url(current)], ImageUrls(requests[0]));
        var warnings = new List<WarningEvent>();
        while (subscription.Reader.TryRead(out var evt))
            if (evt is WarningEvent warning) warnings.Add(warning);
        if (pinned || visionUnavailable)
        {
            Assert.Empty(ImageUrls(requests[^1]));
            Assert.Contains(MessageTexts(requests[^1]), text => text.Contains("current.png", StringComparison.Ordinal));
            Assert.Contains("local/text", Assert.Single(warnings).Message);
        }
        else
        {
            Assert.Empty(warnings);
        }
        Assert.Equal("local/text", runtime.Sessions.ReadModelContext(session).ContextUsage!.BoundModelRef);
    }

    [Fact]
    public async Task Images_RespectCompletedRoundsOrderAndExplicitReferenceAcrossCheckpoint()
    {
        await using var server = new Loopback();
        var settings = Config(server);
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] };
        await using var runtime = Runtime(settings, workspace);
        var session = runtime.Sessions.Create(workspace);
        var old = Image("old", "AAAA");
        var first = Image("first", "AQID");
        var second = Image("second", "BAUG");
        var failed = Image("failed", "BwgJ");
        SeedRound(runtime, session, "Old image", [old]);
        SeedRound(runtime, session, "Recent images", [first, second]);
        SeedRound(runtime, session, "Failed attempt", [failed], "cancelled");
        SeedRound(runtime, session, "Latest chat", []);
        Assert.True(runtime.Sessions.TrySaveContextCheckpoint(session, 2, session.Messages[1], "Earlier material."));
        var current = Image("current", "CgsM");
        Assert.Null((await runtime.Agent.RunTurnAsync(session, workspace, "Compare old.png with this new image.", server.Token,
            images: [current])).Error);
        Assert.Equal([Url(first), Url(second), Url(current), Url(old)], ImageUrls(Assert.Single(server.Requests)));
        var history = runtime.Sessions.ReadModelContext(session).ContextUsage!.History!;
        Assert.Equal(4, history.Images);
        Assert.Equal(1, history.Summaries);
        Assert.Equal(7, history.OriginalMessages);
        Assert.Equal(new ContextImageOmission("recency", 1), Assert.Single(history.ImageOmissions));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NearLimits_RejectsOptionalHistoryBeforeCurrentImage(bool byteLimit)
    {
        await using var server = new Loopback((request, count) =>
        {
            var (status, media, body) = Loopback.DefaultReply(request, count);
            return (status, media, body.Replace("\"prompt_tokens\":110,\"completion_tokens\":2", "", StringComparison.Ordinal));
        });
        var settings = Config(server);
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] };
        await using var runtime = Runtime(settings, workspace);
        var session = runtime.Sessions.Create(workspace);
        var first = Image("history", byteLimit ? new string('A', 70_000) : "AQID");
        var current = Image("current", "CgsM");
        SeedRound(runtime, session, "Prior text", [first]);
        if (byteLimit) settings.Config.Providers[0].MaxVisionRequestBytes = 60_000;
        else
        {
            // Use the real fixed request size instead of a hard-coded prompt size.
            var probe = runtime.Sessions.Create(workspace);
            Assert.Null((await runtime.Agent.RunTurnAsync(probe, workspace, "Next", server.Token, images: [current])).Error);
            var probeUsage = runtime.Sessions.ReadModelContext(probe).ContextUsage!;
            Assert.True(probeUsage.Estimated);
            settings.Config.Providers[0].Models[0].ContextWindow = checked((int)(probeUsage.UsedTokens + 1_150));
        }
        Assert.Null((await runtime.Agent.RunTurnAsync(session, workspace, "Next", server.Token, images: [current])).Error);
        Assert.Equal([Url(current)], ImageUrls(server.Requests.Last()));
        var history = runtime.Sessions.ReadModelContext(session).ContextUsage!.History!;
        Assert.Equal(new ContextImageOmission("budget", 1), Assert.Single(history.ImageOmissions));
    }

    [Fact]
    public void WireEncodingPreservesQuotedToolArgumentsAndUsesUtf8ForNonAsciiText()
    {
        var body = new JsonObject { ["content"] = "中文项目与工具调用", ["arguments"] = "{\"path\":\"文档\\\\说明.md\"}" };
        var bytes = LlmJsonBody.Encode(body);
        Assert.True(JsonNode.DeepEquals(body, JsonNode.Parse(bytes)));
        Assert.True(bytes.Length < Encoding.UTF8.GetByteCount(body.ToJsonString()));
    }

    [Fact]
    public void OpenCodeVisionDefaultsToStreamingUnlessExplicitlyDisabled()
    {
        var model = new ModelConfig { Id = "vision" };
        var request = new LlmRequest
        {
            Model = model,
            Provider = new ProviderConfig { Id = "go", BaseUrl = "https://opencode.ai/inference/go/openai/v1" },
            Messages = [ChatMessage.User("Look", [Image("first", "AQID")]), ChatMessage.Assistant("ok"), ChatMessage.User("More")],
        };
        Assert.True(request.StreamResponse);
        model.Capabilities.VisionStreaming = false;
        Assert.False(request.StreamResponse);
    }

    [Theory]
    [InlineData("Streaming is not supported with images", true)]
    [InlineData("Invalid image data", false)]
    public async Task VisionOnlyReplaysExplicitStreamingRejections(string reason, bool fallback)
    {
        await using var server = new Loopback((request, _) => request["stream"]!.GetValue<bool>()
            ? (400, "application/json", new JsonObject { ["error"] = new JsonObject { ["message"] = reason } }.ToJsonString())
            : Loopback.DefaultReply(request, 0));
        var settings = Config(server);
        settings.Config.Providers[0].Models[0].Capabilities.VisionStreaming = true;
        settings.Config.Routing.Retry.MaxAttempts = 1;
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] };
        await using var runtime = Runtime(settings, workspace);
        var session = runtime.Sessions.Create(workspace);
        var result = await runtime.Agent.RunTurnAsync(session, workspace, "Inspect", server.Token, images: [Image("first", "AQID")]);
        if (fallback)
        {
            Assert.Null(result.Error);
            Assert.Null((await runtime.Agent.RunTurnAsync(session, workspace, "Follow up", server.Token)).Error);
            Assert.Equal(new[] { true, false, false }, server.Requests.Select(request => request["stream"]!.GetValue<bool>()));
            Assert.Null(runtime.Sessions.Load(workspace, session.Header.Id)!.LatestTurnUsage!.OutputElapsedMs);
        }
        else
        {
            Assert.NotNull(result.Error);
            Assert.Single(server.Requests);
        }
    }

    [Fact]
    public async Task VisualSse_StopsAfterFirstFrameWhenNoCompletionIsReceived()
    {
        await using var server = new Loopback((_, _) => (200, "text/event-stream", "data: {\"choices\":[]}\n\n"));
        var settings = Config(server);
        settings.Config.Providers[0].Models[0].Capabilities.VisionStreaming = true;
        settings.Config.Routing.Retry.MaxAttempts = 3;
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] };
        await using var runtime = Runtime(settings, workspace);
        var session = runtime.Sessions.Create(workspace);
        Assert.NotNull((await runtime.Agent.RunTurnAsync(session, workspace, "Read it", server.Token,
            images: [Image("first", "AQID")])).Error);
        Assert.True(Assert.Single(server.Requests)["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ManualSummaryBatches_SendFullRoundsAndReloadTheSameCheckpoint()
    {
        await using var server = new Loopback((request, index) =>
        {
            var (status, media, body) = Loopback.DefaultReply(request, index);
            return (status, media, body.Replace("offline answer", $"checkpoint batch {index}", StringComparison.Ordinal));
        });
        var settings = Config(server);
        var provider = settings.Config.Providers[0];
        var model = provider.Models[0];
        model.ContextWindow = 29_000;
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] };
        var rounds = Enumerable.Range(1, 3).Select(n => $"Round {n} :HEAD:{new string((char)('a' + n), 53_000)}:MID:{n}:TAIL:").ToArray();
        string id;
        await using (var runtime = Runtime(settings, workspace))
        {
            var session = runtime.Sessions.Create(workspace);
            id = session.Header.Id;
            foreach (var round in rounds) SeedRound(runtime, session, round, []);
            SeedRound(runtime, session, "Protected recent one", []);
            SeedRound(runtime, session, "Protected recent two", []);
            Assert.Equal("compacted", (await runtime.Agent.CompactSessionAsync(session, workspace, server.Token)).Status);
            Assert.Equal(6, session.ContextCheckpoint!.CoveredMessageCount);
            Assert.Equal(rounds, session.Messages.Where(message => message.Role == ChatRole.User).Take(3).Select(message => message.Text));
        }
        var summaryBatches = server.Requests.ToArray();
        Assert.True(summaryBatches.Length >= 2);
        Assert.Equal(rounds, summaryBatches.SelectMany(MessageTexts).Where(rounds.Contains));
        for (var index = 0; index < summaryBatches.Length; index++)
        {
            var batch = summaryBatches[index];
            var texts = MessageTexts(batch).ToArray();
            Assert.Contains(texts, rounds.Contains);
            Assert.DoesNotContain("Protected recent one", texts);
            Assert.DoesNotContain("Protected recent two", texts);
            if (index > 0)
                Assert.Contains(texts, text => text.Contains($"checkpoint batch {index}", StringComparison.Ordinal));
            Assert.False(ContextRequestBudget.Estimate(new LlmRequest
            {
                Provider = provider,
                Model = model,
                System = texts[0],
                Messages = texts.Skip(1).Select(text => ChatMessage.User(text)).ToArray(),
                MaxTokens = batch["max_tokens"]!.GetValue<int>(),
            }).ExceedsSafeBudget);
        }
        await using (var runtime = Runtime(settings, workspace))
        {
            var restored = runtime.Sessions.Load(workspace, id)!;
            Assert.Equal(6, restored.ContextCheckpoint!.CoveredMessageCount);
            Assert.Null((await runtime.Agent.RunTurnAsync(restored, workspace, "Resume after reopen", server.Token)).Error);
            var sent = server.Requests.Last();
            Assert.DoesNotContain(rounds[0], MessageTexts(sent));
            Assert.Contains("Protected recent one", MessageTexts(sent));
            Assert.Contains("Protected recent two", MessageTexts(sent));
            Assert.Equal(1, runtime.Sessions.ReadModelContext(restored).ContextUsage!.History!.Summaries);
        }
    }

    [Fact]
    public async Task UnfitRound_RemainsInTailWithoutASecondSummaryAttempt()
    {
        await using var server = new Loopback();
        var settings = Config(server);
        settings.Config.Providers[0].Models[0].ContextWindow = 29_000;
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] };
        await using var runtime = Runtime(settings, workspace);
        var session = runtime.Sessions.Create(workspace);
        SeedRound(runtime, session, "Short old round " + new string('a', 600), []);
        var huge = "Head " + new string('b', 50_000) + " Middle " + new string('c', 75_000) + " Tail";
        SeedRound(runtime, session, huge, []);
        SeedRound(runtime, session, "Protected recent one", []);
        SeedRound(runtime, session, "Protected recent two", []);
        Assert.Equal("failed", (await runtime.Agent.CompactSessionAsync(session, workspace, server.Token)).Status);
        Assert.Equal(2, session.ContextCheckpoint!.CoveredMessageCount);
        Assert.Equal(huge, session.Messages[2].Text);
        Assert.DoesNotContain(MessageTexts(Assert.Single(server.Requests)), text => text.StartsWith("Head ", StringComparison.Ordinal));
        Assert.Equal("failed", (await runtime.Agent.CompactSessionAsync(session, workspace, server.Token)).Status);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ActualOverflow_FoldsOldToolAndReplaysCurrentResultOnce()
    {
        await using var server = new Loopback((request, count) => count switch
        {
            1 => (200, "text/event-stream", """
                data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"new-call","function":{"name":"wire_test_counter","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}

                data: [DONE]

                """),
            2 => (200, "text/event-stream", """
                data: {"choices":[{"index":0,"delta":{"content":"temporary output"},"finish_reason":null}]}

                event: error
                data: {"error":{"code":"context_length_exceeded","message":"context window exceeded"}}

                """),
            _ => Loopback.DefaultReply(request, count),
        });
        var settings = Config(server);
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] };
        await using var runtime = Runtime(settings, workspace);
        var session = runtime.Sessions.Create(workspace);
        var tool = new Counter();
        using var registered = runtime.Tools.Register(tool);
        using var subscription = runtime.Events.Subscribe();
        runtime.Sessions.Append(session, ChatMessage.User("Old turn", null, startsTurn: true));
        runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, ToolCalls = [new ToolCallRequest("old-call", tool.Name, "{}") ] });
        var old = new string('x', 40_000);
        runtime.Sessions.Append(session, ChatMessage.ToolResult("old-call", tool.Name, old, true));
        runtime.Sessions.Append(session, ChatMessage.Assistant("Old answer"));
        SeedRound(runtime, session, "Protected round", []);

        Assert.Null((await runtime.Agent.RunTurnAsync(session, workspace, "Inspect with the counter", server.Token)).Error);
        var requests = server.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.Equal(1, tool.Invocations);
        Assert.Equal(old, ToolContent(requests[1], "old-call"));
        Assert.NotEqual(old, ToolContent(requests[2], "old-call"));
        Assert.Equal("counter ran 1", ToolContent(requests[1], "new-call"));
        Assert.Equal("counter ran 1", ToolContent(requests[2], "new-call"));
        Assert.DoesNotContain("temporary output", MessageTexts(requests[2]));
        Assert.Equal(old, session.Messages[2].Text);
        var resets = new List<AssistantStreamResetEvent>();
        while (subscription.Reader.TryRead(out var item))
            if (item is AssistantStreamResetEvent reset) resets.Add(reset);
        Assert.True(Assert.Single(resets).ContextCompactionRetry);
    }

    private static IEnumerable<string> MessageTexts(JsonObject request) => request["messages"]!.AsArray()
        .Select(message => message?["content"]).OfType<JsonValue>()
        .Select(value => value.TryGetValue<string>(out var text) ? text : "");

    private static string? ToolContent(JsonObject request, string id) => request["messages"]!.AsArray()
        .Single(message => message?["tool_call_id"]?.GetValue<string>() == id)?["content"]?.GetValue<string>();

    private sealed class Counter : ITool
    {
        public int Invocations { get; private set; }
        public string Name => "wire_test_counter";
        public string Description => "Test counter.";
        public JsonObject ParameterSchema => ToolSchema.Object();
        public bool Mutating => false;
        public string StatusLabel => "Counting";
        public Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok($"counter ran {++Invocations}"));
    }

    private ConfigStore Config(Loopback server)
    {
        var store = new ConfigStore(Path.Combine(_root.FullName, "config.json"), Path.Combine(_root.FullName, "state.json"));
        store.Config.Providers = [new ProviderConfig
        {
            Id = "local", BaseUrl = server.Url,
            Models = [new ModelConfig { Id = "vision", ContextWindow = 128_000, MaxOutput = 128 },
                new ModelConfig { Id = "text", Capabilities = new ModelCapabilities { ImageInputSupported = false } }],
        }];
        store.Config.Provider = "local";
        store.Config.Model = "vision";
        store.Config.Agent.EnableCrossSessionMemory = false;
        store.Config.Agent.AutoVerify = false;
        store.Config.Agent.EnableContextCompaction = false;
        store.Config.Routing.FailoverEnabled = false;
        return store;
    }

    private SeekClawRuntime Runtime(ConfigStore settings, WorkspaceInfo workspace) => SeekClawRuntime.CreateIsolated(workspace,
        configureServices: services =>
        {
            services.AddSingleton<IConfigStore>(settings);
            services.AddSingleton(new SeekClawDatabase(Path.Combine(_root.FullName, "sessions.db")));
        });

    private static void SeedRound(SeekClawRuntime runtime, AgentSession session, string text,
        ChatImageAttachment[] images, string finishReason = "stop")
    {
        runtime.Sessions.Append(session, ChatMessage.User(text, images, startsTurn: true));
        runtime.Sessions.Append(session, new ChatMessage { Role = ChatRole.Assistant, Text = "Seeded reply", FinishReason = finishReason });
    }

    private static ChatImageAttachment Image(string id, string data) =>
        new(id, $"{id}.png", "image/png", data, data.Length / 4 * 3);
    private static string Url(ChatImageAttachment image) => $"data:{image.MediaType};base64,{image.Data}";
    private static string[] ImageUrls(JsonObject request) => request["messages"]!.AsArray()
        .SelectMany(message => message?["content"] as JsonArray ?? [])
        .Where(part => part?["type"]?.GetValue<string>() == "image_url")
        .Select(part => part!["image_url"]!["url"]!.GetValue<string>()).ToArray();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { _root.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Loopback : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(20));
        private readonly Task _runner;
        internal CancellationToken Token => _stop.Token;
        internal string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1";
        internal ConcurrentQueue<JsonObject> Requests { get; } = new();

        public Loopback(Func<JsonObject, int, (int Status, string MediaType, string Body)>? respond = null)
        {
            _listener.Start();
            _runner = RunAsync(respond ?? DefaultReply);
        }

        private async Task RunAsync(Func<JsonObject, int, (int Status, string MediaType, string Body)> respond)
        {
            while (!Token.IsCancellationRequested)
            {
                using var socket = await _listener.AcceptTcpClientAsync(Token);
                await using var stream = socket.GetStream();
                // Content-Length counts bytes. Preserve one byte per character until the JSON decoder.
                using var reader = new StreamReader(stream, Encoding.Latin1, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(Token);
                if (requestLine is null) continue;
                Assert.StartsWith("POST /v1/chat/completions ", requestLine);
                var length = 0;
                while (await reader.ReadLineAsync(Token) is { Length: > 0 } header)
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(header.AsSpan("Content-Length:".Length));
                var input = new char[length];
                Assert.Equal(length, await reader.ReadBlockAsync(input, Token));
                var request = JsonNode.Parse(Encoding.Latin1.GetBytes(input))!.AsObject();
                Requests.Enqueue(request);
                var (status, mediaType, body) = respond(request, Requests.Count);
                var payload = Encoding.UTF8.GetBytes(body);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Test\r\nContent-Type: {mediaType}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n"), Token);
                await stream.WriteAsync(payload, Token);
            }
        }

        internal static (int, string, string) DefaultReply(JsonObject request, int _)
        {
            if (!request["stream"]!.GetValue<bool>())
                return (200, "application/json", """
                    {"choices":[{"message":{"content":"offline answer"},"finish_reason":"stop"}],"usage":{"prompt_tokens":110,"completion_tokens":2}}
                    """);
            return (200, "text/event-stream", """
                data: {"choices":[{"index":0,"delta":{"content":"offline answer"},"finish_reason":"stop"}],"usage":{"prompt_tokens":110,"completion_tokens":2}}

                data: [DONE]

                """);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _runner; } catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
            finally { _listener.Stop(); _stop.Dispose(); }
        }
    }
}
